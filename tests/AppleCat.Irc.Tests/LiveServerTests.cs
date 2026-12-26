// AppleCat.Irc, an IRC library for .NET
// Copyright (C) 2026 Jeremiah Ticket
//
// This program is free software: you can redistribute it and/or modify it under
// the terms of the GNU General Public License as published by the Free Software
// Foundation, either version 3 of the License, or (at your option) any later
// version.
//
// This program is distributed in the hope that it will be useful, but WITHOUT ANY
// WARRANTY; without even the implied warranty of MERCHANTABILITY or FITNESS FOR A
// PARTICULAR PURPOSE. See the GNU General Public License for more details.
//
// You should have received a copy of the GNU General Public License along with
// this program. If not, see <https://www.gnu.org/licenses/>.
//
// SPDX-License-Identifier: GPL-3.0-or-later

using System.Collections.Immutable;
using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using AppleCat.Irc.Net;
using AppleCat.Irc.Protocol;
using AppleCat.Irc.Session;
using AppleCat.Irc.Text;

namespace AppleCat.Irc.Tests;

/// <summary>
/// A real Ergo server that only this computer can reach. Used when APPLECAT_ERGO holds the path
/// of its program; without it these tests are skipped.
/// </summary>
public sealed class ErgoServer : IAsyncLifetime
{
    private readonly string _folder = Directory.CreateTempSubdirectory("applecat-ergo-").FullName;
    private Process? _process;

    public static string Program { get; } = Environment.GetEnvironmentVariable("APPLECAT_ERGO") ?? "";

    public static bool IsHere => File.Exists(Program);

    public int Port { get; } = FreePort();

    public int SecurePort { get; } = FreePort();

    public string Fingerprint { get; private set; } = "";

    public async ValueTask InitializeAsync()
    {
        if (!IsHere)
        {
            return;
        }

        var home = Path.GetDirectoryName(Path.GetFullPath(Program))!;
        var config = await File.ReadAllTextAsync(Path.Combine(home, "default.yaml"));
        foreach (var (from, to) in new[]
        {
            ("\"127.0.0.1:6667\":", $"\"127.0.0.1:{Port}\":"),
            ("\"[::1]:6667\":", "#"),
            ("\":6697\":", $"\"127.0.0.1:{SecurePort}\":"),
            ("path: languages", "path: '" + Path.Combine(home, "languages") + "'"),
            ("motd: ergo.motd", "motd: '" + Path.Combine(home, "ergo.motd") + "'"),
            ("allow-individual-delete: false", "allow-individual-delete: true"),
        })
        {
            Assert.Contains(from, config, StringComparison.Ordinal);
            config = config.Replace(from, to, StringComparison.Ordinal);
        }

        await File.WriteAllTextAsync(Path.Combine(_folder, "ircd.yaml"), config);
        foreach (var step in new[] { "mkcerts", "initdb" })
        {
            using var process = Run(step);
            await process.WaitForExitAsync();
            Assert.Equal(0, process.ExitCode);
        }

        using (var certificate = X509Certificate2.CreateFromPem(await File.ReadAllTextAsync(Path.Combine(_folder, "fullchain.pem"))))
        {
            Fingerprint = certificate.GetCertHashString(HashAlgorithmName.SHA256);
        }

        await StartAsync();
    }

    public async Task StartAsync()
    {
        _process = Run("run");
        for (var i = 0; ; i++)
        {
            try
            {
                using var probe = new TcpClient();
                await probe.ConnectAsync(IPAddress.Loopback, Port);
                return;
            }
            catch (SocketException) when (i < 100 && !_process.HasExited)
            {
                await Task.Delay(100);
            }
        }
    }

    public async Task StopAsync()
    {
        if (_process is { } process)
        {
            _process = null;
            process.Kill(entireProcessTree: true);
            await process.WaitForExitAsync();
            process.Dispose();
        }
    }

    public async ValueTask DisposeAsync()
    {
        await StopAsync();
        Directory.Delete(_folder, recursive: true);
    }

    private Process Run(string command)
    {
        var start = new ProcessStartInfo(Program, [command, "--conf", "ircd.yaml", "--quiet"])
        {
            WorkingDirectory = _folder,
            CreateNoWindow = true,
            RedirectStandardError = true,
            RedirectStandardOutput = true,
        };
        var process = Process.Start(start)!;
        process.OutputDataReceived += static (_, _) => { };
        process.ErrorDataReceived += static (_, _) => { };
        process.BeginOutputReadLine();
        process.BeginErrorReadLine();
        return process;
    }

    private static int FreePort()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        return ((IPEndPoint)listener.LocalEndpoint).Port;
    }
}

/// <summary>One person on the real server.</summary>
internal sealed class Person(NetworkSettings settings) : IAsyncDisposable
{
    public IrcNetwork Network { get; } = new(settings);

    public List<IrcEvent> Seen { get; } = [];

    public static async Task<Person> Arrive(NetworkSettings settings)
    {
        var person = new Person(settings);
        person.Network.Connect();
        await person.Next<ReadyEvent>();
        return person;
    }

    public async Task<T> Next<T>(Func<T, bool>? where = null, int seconds = 15) where T : IrcEvent
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(seconds));
        try
        {
            while (true)
            {
                var happened = await Network.Events.ReadAsync(limit.Token);
                Seen.Add(happened);
                if (happened is T found && where?.Invoke(found) != false)
                {
                    return found;
                }
            }
        }
        catch (OperationCanceledException)
        {
            throw new TimeoutException($"No {typeof(T).Name}. Last: " + string.Join("\n", Seen.TakeLast(12)));
        }
    }

    public ValueTask DisposeAsync() => Network.DisposeAsync();
}

public sealed class LiveServerTests(ErgoServer server) : IClassFixture<ErgoServer>
{
    private const string Why = "APPLECAT_ERGO doesn't hold the path of an Ergo server.";

    private NetworkSettings Plain(string nick, params string[] channels) => new()
    {
        Host = "127.0.0.1",
        Port = server.Port,
        UseTls = false,
        Nick = nick,
        Channels = [.. channels.Select(c => new ChannelToJoin(c))],
        Pace = SendPace.None,
    };

    private NetworkSettings Secure(string nick, string? password, params string[] channels) => new()
    {
        Host = "127.0.0.1",
        Port = server.SecurePort,
        Nick = nick,
        AcceptedCertificates = [server.Fingerprint],
        Login = password is null ? null : new LoginDetails { Account = nick, Password = password, Device = "test" },
        Channels = [.. channels.Select(c => new ChannelToJoin(c))],
    };

    private async Task MakeAccount(string nick, string password)
    {
        await using var person = await Person.Arrive(Secure(nick, null));
        await person.Network.SendAsync(new IrcMessage("REGISTER", "*", "*", password));
        var made = await person.Next<AccountCreatedEvent>();
        Assert.False(made.NeedsVerification);
        await person.Network.DisconnectAsync();
    }

    [Fact(Skip = Why, SkipUnless = nameof(ErgoServer.IsHere), SkipType = typeof(ErgoServer))]
    public async Task An_unknown_certificate_is_refused_and_can_be_accepted()
    {
        await using var person = new Person(new NetworkSettings { Host = "127.0.0.1", Port = server.SecurePort, Nick = "ann" });
        person.Network.Connect();
        var refused = await person.Next<DisconnectedEvent>();
        Assert.Equal(DisconnectReason.CertificateRefused, refused.Reason);
        Assert.Null(refused.RetryIn);
        Assert.NotNull(refused.Certificate);

        await using var trusting = await Person.Arrive(Secure("ann", null));
        Assert.Equal(ConnectionState.Connected, trusting.Network.State);
    }

    [Fact(Skip = Why, SkipUnless = nameof(ErgoServer.IsHere), SkipType = typeof(ErgoServer))]
    public async Task Makes_an_account_logs_in_and_notices_a_wrong_password()
    {
        var password = Guid.NewGuid().ToString("N");
        await MakeAccount("beth", password);
        await using (var right = await Person.Arrive(Secure("beth", password)))
        {
            Assert.Contains(right.Seen, e => e is OwnAccountChangedEvent { Account: "beth" });
            await right.Network.SendAsync(new IrcMessage("PERSISTENCE", "GET"));
            await right.Next<AlwaysOnEvent>();
        }

        await using var wrong = new Person(Secure("beth", "not it"));
        wrong.Network.Connect();
        var ended = await wrong.Next<DisconnectedEvent>();
        Assert.Equal(DisconnectReason.LoginFailed, ended.Reason);
        Assert.Null(ended.RetryIn);
    }

    [Fact(Skip = Why, SkipUnless = nameof(ErgoServer.IsHere), SkipType = typeof(ErgoServer))]
    public async Task Two_people_talk_reply_react_type_and_delete()
    {
        await using var cat = await Person.Arrive(Plain("cat", "#talk"));
        await cat.Next<MembersEvent>();
        await using var dan = await Person.Arrive(Plain("dan", "#talk"));
        await dan.Next<MembersEvent>();
        await cat.Next<JoinedEvent>(j => j.User.Nick == "dan");

        var id = Assert.Single(await cat.Network.SayAsync("#talk", "hello \u0002there\u0002 é 🐈"));
        await cat.Next<MessageQueuedEvent>(m => m.SendId == id);
        var own = await cat.Next<MessageEvent>(m => m.IsOwn);
        Assert.Equal(id, own.SendId);
        var heard = await dan.Next<MessageEvent>(m => m.Conversation == "#talk");
        Assert.Equal("hello \u0002there\u0002 é 🐈", heard.Text);
        Assert.Equal(own.MessageId, heard.MessageId);
        Assert.NotNull(heard.MessageId);

        await dan.Network.SetTypingAsync("#talk", TypingState.Active);
        await cat.Next<TypingEvent>(t => t.Sender.Name == "dan" && t.State == TypingState.Active);
        await dan.Network.SayAsync("#talk", "waves", MessageKind.Action, heard.MessageId);
        var reply = await cat.Next<MessageEvent>(m => !m.IsOwn);
        Assert.Equal((MessageKind.Action, "waves", own.MessageId), (reply.Kind, reply.Text, reply.ReplyTo));

        await dan.Network.ReactAsync("#talk", heard.MessageId!, "👍");
        var reaction = await cat.Next<ReactionEvent>();
        Assert.Equal((heard.MessageId, "👍", true, false), (reaction.MessageId, reaction.Reaction, reaction.IsAdded, reaction.IsOwn));

        await cat.Network.RedactAsync("#talk", own.MessageId!, "typo");
        var deleted = await dan.Next<RedactedEvent>();
        Assert.Equal((own.MessageId, "typo"), (deleted.MessageId, deleted.Reason));

        await cat.Network.SayAsync("dan", "psst");
        var whisper = await dan.Next<MessageEvent>(m => m.Conversation == "cat");
        Assert.Equal("psst", whisper.Text);
        Assert.Equal("dan", (await cat.Next<MessageEvent>(m => m.Text == "psst")).Conversation);

        await cat.Network.SayAsync("nobody-here", "hello?");
        await cat.Next<SendFailedEvent>(f => f.Target == "nobody-here");
    }

    [Fact(Skip = Why, SkipUnless = nameof(ErgoServer.IsHere), SkipType = typeof(ErgoServer))]
    public async Task Long_and_many_lined_messages_arrive_whole()
    {
        await using var eve = await Person.Arrive(Plain("eve", "#long"));
        await eve.Next<MembersEvent>();
        await using var fay = await Person.Arrive(Plain("fay", "#long"));
        await fay.Next<MembersEvent>();

        var poem = "one\n\nthree " + string.Concat(Enumerable.Repeat("é🐈 ", 200)) + "end";
        await eve.Network.SayAsync("#long", poem);
        var text = new StringBuilder();
        while (!text.ToString().EndsWith("end", StringComparison.Ordinal))
        {
            text.Append((await fay.Next<MessageEvent>(m => m.Conversation == "#long")).Text);
        }

        Assert.Equal(poem, text.ToString());
    }

    [Fact(Skip = Why, SkipUnless = nameof(ErgoServer.IsHere), SkipType = typeof(ErgoServer))]
    public async Task History_pages_back_to_the_start_and_forward_again()
    {
        await using var gil = await Person.Arrive(Plain("gil", "#past"));
        await gil.Next<MembersEvent>();
        for (var i = 0; i < 25; i++)
        {
            await gil.Network.SayAsync("#past", i.ToString(CultureInfo.InvariantCulture));
        }

        await gil.Next<MessageEvent>(m => m.Text == "24", 40);
        await using var hal = await Person.Arrive(Plain("hal", "#past"));
        await hal.Next<MembersEvent>();
        var found = new List<MessageEvent>();
        var page = await hal.Network.GetHistoryAsync("#past", limit: 7);
        for (var i = 0; i < 20; i++)
        {
            Assert.All(page.Events, e => Assert.True(e.IsHistory));
            found.InsertRange(0, page.Events.OfType<MessageEvent>());
            if (page.IsEnd)
            {
                break;
            }

            var oldest = page.Events[0];
            page = await hal.Network.GetHistoryAsync(
                "#past", HistoryRange.Before, new HistoryPoint(oldest.Time, (oldest as MessageEvent)?.MessageId), 7);
        }

        Assert.True(page.IsEnd);
        Assert.Equal(
            Enumerable.Range(0, 25).Select(i => i.ToString(CultureInfo.InvariantCulture)),
            found.DistinctBy(m => m.MessageId).Select(m => m.Text));

        var after = await hal.Network.GetHistoryAsync("#past", HistoryRange.After, new HistoryPoint(found[19].Time, found[19].MessageId), 50);
        Assert.Equal(["20", "21", "22", "23", "24"], after.Events.OfType<MessageEvent>().Select(m => m.Text));
    }

    [Fact(Skip = Why, SkipUnless = nameof(ErgoServer.IsHere), SkipType = typeof(ErgoServer))]
    public async Task Channels_have_topics_modes_kicks_and_lists()
    {
        await using var ida = await Person.Arrive(Plain("ida", "#rule"));
        var members = await ida.Next<MembersEvent>();
        Assert.Contains("@", Assert.Single(members.Members).Status, StringComparison.Ordinal);
        await using var jon = await Person.Arrive(Plain("jon", "#rule"));
        await jon.Next<MembersEvent>();

        await ida.Network.SendAsync(new IrcMessage("TOPIC", "#rule", "cats: only"));
        Assert.Equal(("cats: only", "ida"), await jon.Next<TopicEvent>(t => t.IsNew) is var topic ? (topic.Topic, topic.By) : default);
        await ida.Network.SendAsync(new IrcMessage("MODE", "#rule", "+v", "jon"));
        var mode = await jon.Next<ChannelModeChangedEvent>(m => !m.Members.IsEmpty);
        Assert.Equal("+", Assert.Single(mode.Members).Status);
        await ida.Network.SendAsync(new IrcMessage("MODE", "#rule"));
        await ida.Next<ChannelModesEvent>();

        await ida.Network.SendAsync(new IrcMessage("WHOIS", "jon"));
        var who = await ida.Next<WhoisEvent>();
        Assert.Equal("jon", who.User.Nick);
        Assert.Contains(who.Channels, c => c.EndsWith("#rule", StringComparison.Ordinal));

        await ida.Network.SendAsync(new IrcMessage("LIST"));
        await ida.Next<ListedChannelEvent>(l => l.Channel == "#rule" && l.Users == 2);
        await ida.Next<ListEndedEvent>();

        await jon.Network.ChangeNickAsync("jonah");
        await ida.Next<NickChangedEvent>(n => n.NewNick == "jonah");
        await ida.Network.SendAsync(new IrcMessage("KICK", "#rule", "jonah", "bye"));
        Assert.Equal("bye", (await jon.Next<KickedEvent>(k => k.IsSelf)).Reason);
        await jon.Network.SayAsync("#rule", "still here?");
        await jon.Next<SendFailedEvent>();
        await jon.Network.JoinAsync("#rule");
        await jon.Next<JoinedEvent>(j => j.IsSelf);
        await ida.Network.SendAsync(new IrcMessage("MODE", "#rule", "+k", "secret"));
        await jon.Next<ChannelModeChangedEvent>(m => m.Changes.Any(c => c.Mode == 'k'));
        await jon.Network.PartAsync("#rule", "off");
        await jon.Next<PartedEvent>();
        await jon.Network.JoinAsync("#rule");
        await jon.Next<JoinFailedEvent>();
    }

    [Fact(Skip = Why, SkipUnless = nameof(ErgoServer.IsHere), SkipType = typeof(ErgoServer))]
    public async Task Friends_nicks_and_read_positions()
    {
        var password = Guid.NewGuid().ToString("N");
        await MakeAccount("kim", password);
        await using var kim = await Person.Arrive(Secure("kim", password, "#k"));
        await kim.Next<MembersEvent>();
        kim.Network.WatchFor(["lee"]);
        await kim.Next<PresenceEvent>(p => p is { Nick: "lee", IsOnline: false });
        await using (var lee = await Person.Arrive(Plain("lee")))
        {
            await kim.Next<PresenceEvent>(p => p is { Nick: "lee", IsOnline: true });
            await using var other = await Person.Arrive(Plain("lee") is var s
                ? new NetworkSettings { Host = s.Host, Port = s.Port, UseTls = false, Nick = "lee", OtherNicks = ["lee2"] } : null!);
            Assert.Equal("lee2", other.Network.Nick);
        }

        await kim.Next<PresenceEvent>(p => p is { Nick: "lee", IsOnline: false });
        await kim.Network.SayAsync("#k", "mine");
        var mine = await kim.Next<MessageEvent>(m => m.IsOwn);
        await kim.Network.MarkReadAsync("#k", mine.Time);
        var marker = await kim.Next<ReadMarkerEvent>(m => m.ReadUpTo is not null);
        Assert.InRange((marker.ReadUpTo!.Value - mine.Time).TotalMilliseconds, -1, 1);
    }
}

/// <summary>Has a server to itself, because it stops it.</summary>
public sealed class LiveReconnectTests(ErgoServer server) : IClassFixture<ErgoServer>
{
    [Fact(Skip = "APPLECAT_ERGO doesn't hold the path of an Ergo server.", SkipUnless = nameof(ErgoServer.IsHere), SkipType = typeof(ErgoServer))]
    public async Task Comes_back_when_the_server_does()
    {
        await using var person = await Person.Arrive(new NetworkSettings
        {
            Host = "127.0.0.1",
            Port = server.Port,
            UseTls = false,
            Nick = "max",
            Channels = [new("#back")],
        });
        await person.Next<MembersEvent>();
        await person.Network.JoinAsync("#later");
        await person.Next<MembersEvent>();
        await server.StopAsync();
        Assert.NotNull((await person.Next<DisconnectedEvent>()).RetryIn);
        await server.StartAsync();
        await person.Next<ReadyEvent>(seconds: 40);
        var back = new[] { (await person.Next<MembersEvent>()).Channel, (await person.Next<MembersEvent>()).Channel };
        Assert.Equal(["#back", "#later"], back.Order());
        await person.Network.DisconnectAsync("bye");
        Assert.Equal(ConnectionState.Disconnected, person.Network.State);
    }
}
