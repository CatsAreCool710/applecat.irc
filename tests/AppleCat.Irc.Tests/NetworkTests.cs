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

using System.Collections.Concurrent;
using System.Globalization;
using System.Text;
using System.Threading.Channels;
using AppleCat.Irc.Net;
using AppleCat.Irc.Protocol;
using AppleCat.Irc.Session;
using Microsoft.Extensions.Time.Testing;

namespace AppleCat.Irc.Tests;

/// <summary>One pretend connection, from the server's side.</summary>
internal sealed class PretendConnection(TransportOptions options) : ITransport
{
    private readonly Channel<byte[]> _toClient = Channel.CreateUnbounded<byte[]>();
    private readonly Channel<string> _fromClient = Channel.CreateUnbounded<string>();

    public TransportOptions Options { get; } = options;

    public bool IsVouchedFor => Options.UseTls;

    private readonly TaskCompletionSource _closed = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public Task Closed => _closed.Task;

    public bool IsClosed => Closed.IsCompleted;

    public System.Net.IPAddress? OwnAddress { get; init; }

    /// <summary>What the line last expected was labeled with. It is given without it.</summary>
    public string? LastLabel { get; private set; }

    public async ValueTask<byte[]?> ReadLineAsync(CancellationToken cancellation) =>
        await _toClient.Reader.WaitToReadAsync(cancellation) && _toClient.Reader.TryRead(out var line) ? line : null;

    /// <summary>Everything that was ever sent here, whoever read it meanwhile.</summary>
    public ConcurrentQueue<string> Transcript { get; } = new();

    /// <summary>What was sent, before we read it as text.</summary>
    public ConcurrentQueue<byte[]> SentBytes { get; } = new();

    /// <summary>What writing fails with, once it does.</summary>
    public Exception? WritingFails { get; set; }

    public ValueTask WriteLineAsync(ReadOnlyMemory<byte> line, CancellationToken cancellation)
    {
        if (WritingFails is { } failure)
        {
            throw failure;
        }

        SentBytes.Enqueue(line.ToArray());
        Transcript.Enqueue(Encoding.UTF8.GetString(line.Span));
        return _fromClient.Writer.WriteAsync(Encoding.UTF8.GetString(line.Span), cancellation);
    }

    public ValueTask DisposeAsync()
    {
        _closed.TrySetResult();
        return ValueTask.CompletedTask;
    }

    public void Send(params string[] lines) => Array.ForEach(lines, l => _toClient.Writer.TryWrite(Encoding.UTF8.GetBytes(l)));

    public void Hang() => _toClient.Writer.TryComplete();

    /// <summary>Breaks the connection in some other way.</summary>
    public void Break(Exception how) => _toClient.Writer.TryComplete(how);

    /// <summary>How many lines were sent that nobody has read.</summary>
    public int Unread => _toClient.Reader.Count;

    public async Task<string> Expect(string start)
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        while (true)
        {
            var line = await _fromClient.Reader.ReadAsync(limit.Token);
            LastLabel = line.StartsWith("@label=", StringComparison.Ordinal) ? line["@label=".Length..line.IndexOf(' ', StringComparison.Ordinal)] : null;
            line = LastLabel is null ? line : line[(line.IndexOf(' ', StringComparison.Ordinal) + 1)..];
            if (line.StartsWith(start, StringComparison.Ordinal))
            {
                return line;
            }
        }
    }

    public List<string> Received()
    {
        var lines = new List<string>();
        while (_fromClient.Reader.TryRead(out var line))
        {
            lines.Add(line);
        }

        return lines;
    }
}

/// <summary>A network with a pretend server and clock.</summary>
internal sealed class Pretend : ITransportFactory, IAsyncDisposable
{
    private readonly Channel<PretendConnection> _connections = Channel.CreateUnbounded<PretendConnection>();

    public Pretend(NetworkSettings? settings = null, ISecurePromiseStore? promises = null, ConnectionTurns? turns = null, TimeProvider? clock = null) =>
        Network = new IrcNetwork(settings ?? Settings(), promises, this, clock ?? Clock, new Random(1), turns);

    public FakeTimeProvider Clock { get; } = new(new DateTimeOffset(2026, 12, 26, 12, 0, 0, TimeSpan.Zero));

    public IrcNetwork Network { get; }

    public ConcurrentQueue<Exception> Refusals { get; } = new();

    /// <summary>What connections come from.</summary>
    public System.Net.IPAddress? OwnAddress { get; set; }

    public List<IrcEvent> Seen { get; } = [];

    public static NetworkSettings Settings(params string[] channels) =>
        new() { Host = "irc.test", Nick = "me", Channels = [.. channels.Select(c => new ChannelToJoin(c))] };

    public Func<CancellationToken, Task>? BeforeOpening { get; set; }

    public async Task<ITransport> ConnectAsync(TransportOptions options, CancellationToken cancellation)
    {
        if (Refusals.TryDequeue(out var refusal))
        {
            throw refusal;
        }

        var connection = new PretendConnection(options) { OwnAddress = OwnAddress };
        var wait = BeforeOpening?.Invoke(cancellation);
        _connections.Writer.TryWrite(connection);
        if (wait is not null)
        {
            await wait;
        }

        return connection;
    }

    public async Task<PretendConnection> Accept()
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        return await _connections.Reader.ReadAsync(limit.Token);
    }

    /// <summary>Passes time until the next connection.</summary>
    public async Task<PretendConnection> AcceptLater()
    {
        for (var i = 0; i < 400 && !HasNewConnection; i++)
        {
            Clock.Advance(TimeSpan.FromSeconds(1));
            await Task.Delay(2);
        }

        return await Accept();
    }

    public bool HasNewConnection => _connections.Reader.Count > 0;

    public async Task<PretendConnection> Arrive(string capabilities = "")
    {
        var connection = await Accept();
        await connection.Expect("USER");
        connection.Send($":s CAP * LS :{capabilities}", ":s 001 me :Welcome me!u@h", ":s 005 me CHANTYPES=# :ok", ":s 376 me :End");
        await Next<ReadyEvent>();
        return connection;
    }

    public async Task<T> Next<T>(Func<T, bool>? where = null, TimeSpan? within = null) where T : IrcEvent
    {
        using var limit = new CancellationTokenSource(within ?? TimeSpan.FromSeconds(10));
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

    /// <summary>Lets everything already asked for finish.</summary>
    public async Task Settle()
    {
        for (var i = 0; i < 5; i++)
        {
            await Network.GetChannelAsync("#none");
            await Task.Delay(5);
        }
    }

    /// <summary>Passes time a second at a time, as it would.</summary>
    public async Task Pass(double seconds)
    {
        for (var i = 0; i < seconds; i++)
        {
            Clock.Advance(TimeSpan.FromSeconds(1));
            await Network.GetChannelAsync("#none");
            await Task.Yield();
        }

        await Settle();
    }

    public ValueTask DisposeAsync() => Network.DisposeAsync();
}

public sealed class NetworkTests
{
    [Fact]
    public async Task A_channel_closed_before_its_refusal_stays_closed_after_login()
    {
        await using var p = new Pretend(Pretend.Settings("#Cats[1]", "#dogs") with { Pace = SendPace.None });
        p.Network.Connect();
        var server = await p.Arrive();
        await server.Expect("JOIN");
        p.Network.Forget("#cats{1}");
        await p.Network.GetChannelAsync("#none");
        server.Send(":s 477 me #Cats[1] :Log in", ":s 477 me #dogs :Log in", ":s 900 me me!u@h acc :In");
        Assert.Equal("JOIN #dogs", await server.Expect("JOIN"));
    }

    [Fact]
    public async Task Leaves_a_channel_that_was_closed_while_joining_it()
    {
        await using var p = new Pretend(Pretend.Settings("#keep") with { Pace = SendPace.None });
        p.Network.Connect();
        var server = await p.Arrive();
        await server.Expect("JOIN #keep");
        await p.Network.JoinAsync("#a");
        await server.Expect("JOIN #a");
        p.Network.Forget("#A");
        await p.Network.GetChannelAsync("#none");
        server.Send(":me!u@h JOIN #a");
        Assert.True((await p.Next<JoinedEvent>()).IsUnwanted);
        Assert.Equal("PART #a", await server.Expect("PART"));

        server.Hang();
        await p.Next<DisconnectedEvent>();
        await p.Pass(7);
        server = await p.Arrive();
        Assert.Equal("JOIN #keep", await server.Expect("JOIN"));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Can_ask_again_for_a_channel_closed_while_joining(bool raw)
    {
        await using var p = new Pretend();
        p.Network.Connect();
        var server = await p.Arrive();
        await p.Network.JoinAsync("#a");
        p.Network.Forget("#a");
        if (raw)
        {
            await p.Network.SendAsync(new IrcMessage("JOIN", "#A,#b"));
        }
        else
        {
            await p.Network.JoinAsync("#A");
        }

        await server.Expect("JOIN #A");
        server.Send(":me!u@h JOIN #a");
        Assert.False((await p.Next<JoinedEvent>()).IsUnwanted);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Closing_a_channel_also_cancels_a_forward_to_another_unless_wanted(bool wanted)
    {
        await using var p = new Pretend(Pretend.Settings("#keep") with { Pace = SendPace.None });
        p.Network.Connect();
        var server = await p.Arrive();
        await server.Expect("JOIN #keep");
        await p.Network.JoinAsync("#from");
        await server.Expect("JOIN #from");
        p.Network.Forget("#from");
        if (wanted)
        {
            await p.Network.JoinAsync("#to");
            await server.Expect("JOIN #to");
        }

        await p.Network.GetChannelAsync("#none");
        server.Send(":s 470 me #FROM #to :Forwarded", ":me!u@h JOIN #to");
        Assert.Equal(!wanted, (await p.Next<JoinedEvent>()).IsUnwanted);
        if (!wanted)
        {
            Assert.Equal("PART #to", await server.Expect("PART"));
        }

        server.Hang();
        await p.Next<DisconnectedEvent>();
        await p.Pass(7);
        server = await p.Arrive();
        Assert.Equal(wanted ? "JOIN #keep,#to" : "JOIN #keep", await server.Expect("JOIN"));
    }

    [Theory]
    [InlineData(RejoinKind.All, false, "JOIN #b,#a")]
    [InlineData(RejoinKind.None, false, null)]
    [InlineData(RejoinKind.None, true, "JOIN #a")]
    public async Task A_channel_that_was_left_can_be_wanted_again_before_the_next_connection(RejoinKind rejoins, bool isAskedFor, string? line)
    {
        var settings = Pretend.Settings("#a", "#b") with { Pace = SendPace.None, Rejoins = rejoins };
        await using var p = new Pretend(settings);
        p.Network.Connect();
        var server = await p.Arrive();
        Assert.Equal("JOIN #a,#b", await server.Expect("JOIN"));
        server.Send(":me!u@h JOIN #a", ":me!u@h JOIN #b", ":me!u@h PART #a");
        await p.Next<PartedEvent>();
        server.Hang();
        await p.Next<DisconnectedEvent>();

        // The settings had it all the time, so they don't say anything new.
        p.Network.UpdateSettings(settings);
        p.Network.JoinAgain(new("#A"), isAskedFor);
        await p.Pass(7);
        server = await p.Arrive();
        await p.Settle();
        Assert.Equal(line?.ToUpperInvariant(), server.Transcript.FirstOrDefault(l => l.StartsWith("JOIN", StringComparison.Ordinal))?.ToUpperInvariant());
    }

    [Fact]
    public async Task A_channel_that_refused_us_is_tried_after_logging_in_but_not_at_the_next_connection()
    {
        await using var p = new Pretend(Pretend.Settings("#a", "#b") with { Pace = SendPace.None });
        p.Network.Connect();
        var server = await p.Arrive();
        await server.Expect("JOIN");
        server.Send(":me!u@h JOIN #b", ":s 477 me #a :Log in");
        await p.Next<JoinFailedEvent>();
        p.Network.DontJoinAgain("#A");
        await p.Network.GetChannelAsync("#none");
        server.Send(":s 900 me me!u@h acc :In");
        Assert.Equal("JOIN #a", await server.Expect("JOIN"));
        server.Hang();
        await p.Next<DisconnectedEvent>();
        await p.Pass(7);
        server = await p.Arrive();
        Assert.Equal("JOIN #b", await server.Expect("JOIN"));
    }

    [Fact]
    public async Task Adding_a_channel_back_to_settings_keeps_its_pending_join()
    {
        await using var p = new Pretend(Pretend.Settings() with { Pace = SendPace.None });
        p.Network.Connect();
        var server = await p.Arrive();
        await p.Network.JoinAsync("#a");
        await server.Expect("JOIN #a");
        p.Network.Forget("#a");
        p.Network.UpdateSettings(Pretend.Settings("#A") with { Pace = SendPace.None });
        await p.Network.GetChannelAsync("#none");
        server.Send(":me!u@h JOIN #a");
        Assert.False((await p.Next<JoinedEvent>()).IsUnwanted);
        await p.Network.SendAsync(new IrcMessage("TIME"));
        await server.Expect("TIME");
        Assert.Single(server.Transcript, l => l.StartsWith("JOIN ", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Only_retries_channels_that_were_asked_for()
    {
        await using var p = new Pretend(Pretend.Settings("#saved") with { Pace = SendPace.None });
        p.Network.Connect();
        var server = await p.Arrive();
        await server.Expect("JOIN #saved");
        await p.Network.JoinAsync("#a,#b");
        await p.Network.SendAsync(new IrcMessage("JOIN", "#c,#d"));
        await p.Network.JoinAsync("#from");
        await p.Network.SendAsync(new IrcMessage("MODE", "#other"));
        await server.Expect("MODE #other");
        server.Send(":s 470 me #from #to :Forwarded");
        server.Send([.. new[] { "#other", "#from", "#saved", "#a", "#b", "#c", "#d" }.Select(c => $":s 477 me {c} :Log in")]);
        server.Send(":s 900 me me!u@h acc :In");
        Assert.Equal("JOIN #saved,#a,#b,#c,#d", await server.Expect("JOIN"));
    }

    [Fact]
    public async Task Connects_and_joins_its_channels_together()
    {
        await using var p = new Pretend(new NetworkSettings
        {
            Host = "irc.test",
            Nick = "me",
            CommandsOnConnect = ["MODE me +x"],
            Channels = [new("#a"), new("#b", "key"), new("#c")],
        });
        p.Network.Connect();
        var server = await p.Arrive();
        Assert.Equal("MODE me +x", await server.Expect("MODE"));
        Assert.Equal("JOIN #b,#a,#c key", await server.Expect("JOIN"));
        Assert.Equal(ConnectionState.Connected, p.Network.State);
        Assert.True(server.Options.UseTls);
    }

    [Theory]
    [InlineData("442")]
    [InlineData("403")]
    [InlineData("")]
    public async Task A_channel_the_server_put_us_in_is_wanted_after_a_failed_part(string code)
    {
        await using var p = new Pretend(Pretend.Settings("#keep"));
        p.Network.Connect();
        var server = await p.Arrive();
        await server.Expect("JOIN #keep");
        await p.Network.PartAsync("#a");
        await server.Expect("PART #a");
        if (code.Length > 0)
        {
            server.Send($":s {code} me #a :Not there");
        }

        server.Send(":me!u@h JOIN #A");
        await p.Next<JoinedEvent>();
        server.Hang();
        await p.Next<DisconnectedEvent>();
        await p.Pass(7);
        server = await p.Arrive();
        Assert.Equal("JOIN #keep,#A", await server.Expect("JOIN"));
    }

    [Fact]
    public async Task A_part_without_an_answer_still_takes_effect()
    {
        await using var p = new Pretend(Pretend.Settings("#keep", "#left"));
        p.Network.Connect();
        var server = await p.Arrive();
        await server.Expect("JOIN");
        server.Send(":me!u@h JOIN #left");
        await p.Next<JoinedEvent>();
        await p.Network.PartAsync("#left");
        await server.Expect("PART #left");
        server.Hang();
        await p.Next<DisconnectedEvent>();
        await p.Pass(7);
        server = await p.Arrive();
        Assert.Equal("JOIN #keep", await server.Expect("JOIN"));
    }

    [Theory]
    [InlineData("ON", true, "JOIN #new")]
    [InlineData("ON", false, "JOIN #a,#b,#new")]
    [InlineData("OFF", true, "JOIN #a,#b,#new")]
    public async Task Follows_the_servers_channel_list_when_it_keeps_us_connected(string status, bool restored, string expected)
    {
        await using var p = new Pretend(Pretend.Settings() with
        {
            Channels = [new("#a") { WasJoined = true }, new("#b") { WasJoined = true }, new("#new")],
            Pace = SendPace.None,
        });
        p.Network.Connect();
        var server = await p.Accept();
        await server.Expect("USER");
        server.Send(":s CAP * LS :", ":s 001 me :Hi", $":s PERSISTENCE STATUS DEFAULT {status}", ":s 376 me :End");
        await p.Next<ReadyEvent>();
        if (status == "ON")
        {
            var ping = await server.Expect("PING ");
            server.Send(":s PONG :other");
            if (restored)
            {
                server.Send(":me!u@h JOIN #B");
            }

            server.Send("PING :mark");
            await server.Expect("PONG mark");
            Assert.DoesNotContain(server.Transcript, l => l.StartsWith("JOIN ", StringComparison.Ordinal));
            server.Send(":s PONG :" + ping[5..]);
        }

        Assert.Equal(expected, await server.Expect("JOIN"));
        if (status == "ON" && restored)
        {
            Assert.Equal(["#a"], (await p.Next<ChannelsNotRestoredEvent>()).Channels);
        }
    }

    [Fact]
    public async Task Follows_the_server_after_a_lost_connection_too()
    {
        await using var p = new Pretend(Pretend.Settings("#a", "#b") with { Pace = SendPace.None });
        p.Network.Connect();
        var server = await p.Arrive();
        await server.Expect("JOIN");
        server.Send(":me!u@h JOIN #a", ":me!u@h JOIN #b");
        await p.Next<JoinedEvent>(e => e.Channel == "#b");
        server.Hang();
        await p.Next<DisconnectedEvent>();
        await p.Pass(7);
        server = await p.Accept();
        await server.Expect("USER");
        server.Send(":s CAP * LS :", ":s 001 me :Hi", ":s PERSISTENCE STATUS DEFAULT ON", ":s 376 me :End");
        var ping = await server.Expect("PING ");
        server.Send(":me!u@h JOIN #b", ":s PONG :" + ping[5..]);
        Assert.Equal(["#a"], (await p.Next<ChannelsNotRestoredEvent>()).Channels);
        p.Network.UpdateSettings(Pretend.Settings("#a", "#b", "#new") with { Pace = SendPace.None });
        Assert.Equal("JOIN #new", await server.Expect("JOIN"));
        Assert.Single(server.Transcript, l => l.StartsWith("JOIN ", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_join_while_waiting_for_the_servers_list_is_sent_just_once()
    {
        await using var p = new Pretend(Pretend.Settings() with
        {
            Channels = [new("#a") { WasJoined = true }, new("#new")],
            Pace = SendPace.None,
        });
        p.Network.Connect();
        var server = await p.Accept();
        await server.Expect("USER");
        server.Send(":s CAP * LS :", ":s 001 me :Hi", ":s PERSISTENCE STATUS DEFAULT ON", ":s 376 me :End");
        var ping = await server.Expect("PING ");
        await p.Network.JoinAsync("#a");
        await server.Expect("JOIN #a");
        server.Send(":me!u@h JOIN #b", ":s PONG :" + ping[5..]);
        Assert.Equal("JOIN #new", await server.Expect("JOIN"));
        Assert.Equal(["JOIN #a", "JOIN #new"], server.Transcript.Where(l => l.StartsWith("JOIN ", StringComparison.Ordinal)));
    }

    [Theory]
    [InlineData("forget")]
    [InlineData("part")]
    [InlineData("settings")]
    public async Task A_channel_added_back_offline_is_joined_even_if_the_server_left_it_out(string how)
    {
        var settings = Pretend.Settings() with
        {
            Channels = [new("#Cats[1]") { WasJoined = true }, new("#dogs") { WasJoined = true }],
            Pace = SendPace.None,
        };
        await using var p = new Pretend(settings);
        p.Network.Connect();
        var server = await p.Arrive();
        await server.Expect("JOIN");
        server.Send(":me!u@h JOIN #Cats[1]", ":me!u@h JOIN #dogs");
        await p.Next<JoinedEvent>(e => e.Channel == "#dogs");
        if (how == "part")
        {
            await p.Network.PartAsync("#cats{1}");
            await server.Expect("PART");
        }

        server.Hang();
        await p.Next<DisconnectedEvent>();
        if (how == "forget")
        {
            p.Network.Forget("#cats{1}");
        }

        p.Network.UpdateSettings(settings with { Channels = [new("#dogs") { WasJoined = true }] });
        p.Network.UpdateSettings(settings with { Channels = [new("#dogs") { WasJoined = true }, new("#cats{1}"), new("#new")] });
        await p.Pass(7);
        server = await p.Accept();
        await server.Expect("USER");
        server.Send(":s CAP * LS :", ":s 001 me :Hi", ":s PERSISTENCE STATUS DEFAULT ON", ":s 376 me :End");
        var ping = await server.Expect("PING ");
        server.Send(":me!u@h JOIN #dogs", ":s PONG :" + ping[5..]);
        var channels = (await server.Expect("JOIN"))[5..].Split(',');
        Assert.Equal(2, channels.Length);
        Assert.Contains("#new", channels);
        Assert.Contains(channels, c => p.Network.Rules.CaseMapping.Equals(c, "#cats{1}"));
    }

    [Theory]
    [InlineData(20, 4)]
    [InlineData(5, 8)]
    public async Task Joins_a_list_in_groups_the_server_accepts(int limit, int count)
    {
        await using var p = new Pretend(Pretend.Settings() with { Pace = SendPace.None });
        p.Network.Connect();
        var server = await p.Arrive();
        server.Send($":s 005 me TARGMAX=JOIN:{limit} :ok", "PING :ready");
        await server.Expect("PONG ready");
        var channels = Enumerable.Range(0, 40).Select(i => new ChannelToJoin($"#x{i}", i is 1 or 20 or 33 ? $"k{i}" : null)).ToArray();
        await p.Network.JoinAsync(channels);
        p.Network.UpdateSettings(Pretend.Settings("#last") with { Pace = SendPace.None });
        await server.Expect("JOIN #last");
        var joins = server.Transcript.Where(l => l.StartsWith("JOIN #x", StringComparison.Ordinal)).ToArray();
        Assert.Equal(count, joins.Length);
        var names = joins.SelectMany(l => l.Split(' ')[1].Split(','));
        Assert.Equal(channels.OrderBy(c => c.Key is null).Select(c => c.Name), names);
        Assert.Equal("k1,k20,k33", joins[0].Split(' ')[2]);
        Assert.All(joins.Skip(1), l => Assert.Equal(2, l.Split(' ').Length));
    }

    [Fact]
    public async Task A_list_of_long_channel_names_fits_the_servers_lines()
    {
        await using var p = new Pretend(Pretend.Settings() with { Pace = SendPace.None });
        p.Network.Connect();
        var server = await p.Arrive();
        var names = Enumerable.Range(0, 10).Select(i => $"#x{i}" + new string('ä', 35)).ToArray();
        await p.Network.JoinAsync([.. names.Select(name => new ChannelToJoin(name))]);
        await p.Network.SayAsync("#x", "done");
        await server.Expect("PRIVMSG #x");
        var joins = server.Transcript.Where(l => l.StartsWith("JOIN ", StringComparison.Ordinal)).ToArray();
        Assert.All(joins, line => Assert.True(Encoding.UTF8.GetByteCount(line) <= 510));
        Assert.Equal(names, joins.SelectMany(l => l[5..].Split(',')));
    }

    [Fact]
    public async Task Channels_joined_together_keep_their_keys_for_the_next_connection()
    {
        await using var p = new Pretend(Pretend.Settings());
        p.Network.Connect();
        var server = await p.Arrive();
        await p.Network.JoinAsync([new("#a"), new("#b", "secret")]);
        Assert.Equal("JOIN #b,#a secret", await server.Expect("JOIN"));
        server.Send(":me!u@h JOIN #a", ":me!u@h JOIN #b");
        await p.Next<JoinedEvent>();
        await p.Next<JoinedEvent>();
        server.Hang();
        await p.Next<DisconnectedEvent>();
        await p.Pass(7);
        server = await p.Arrive();
        Assert.Equal("JOIN #b,#a secret", await server.Expect("JOIN"));
    }

    [Fact]
    public async Task Comes_back_to_where_it_was()
    {
        await using var p = new Pretend(Pretend.Settings("#a", "#b"));
        p.Network.Connect();
        var server = await p.Arrive();
        await server.Expect("JOIN");
        await p.Network.JoinAsync("#c", "secret");
        await server.Expect("JOIN");
        server.Send(":me!u@h JOIN #a", ":me!u@h JOIN #b", ":me!u@h JOIN #c", ":me!u@h PART #b");
        await p.Next<PartedEvent>();
        server.Hang();
        var lost = await p.Next<DisconnectedEvent>();
        Assert.Equal(DisconnectReason.Lost, lost.Reason);
        Assert.InRange(lost.RetryIn!.Value.TotalSeconds, 4, 6);
        Assert.False(p.HasNewConnection);
        await p.Pass(7);
        server = await p.Arrive();
        Assert.Equal("JOIN #c,#a secret", await server.Expect("JOIN"));
    }

    [Fact]
    public async Task Waits_longer_each_time_and_starts_over_after_a_good_connection()
    {
        await using var p = new Pretend();
        for (var i = 0; i < 8; i++)
        {
            p.Refusals.Enqueue(new IOException("no"));
        }

        p.Network.Connect();
        var waits = new List<double>();
        for (var i = 0; i < 8; i++)
        {
            var failed = await p.Next<DisconnectedEvent>();
            Assert.Equal(DisconnectReason.Unreachable, failed.Reason);
            waits.Add(failed.RetryIn!.Value.TotalSeconds);
            await p.Pass(failed.RetryIn.Value.TotalSeconds + 1);
        }

        Assert.InRange(waits[3], 32, 48);
        Assert.All(waits, w => Assert.InRange(w, 4, 300));
        Assert.True(waits[7] >= 240);
        var server = await p.Arrive();
        for (var i = 0; i < 5; i++)
        {
            await p.Pass(15);
            server.Send(":s NOTICE me :still here");
        }

        server.Hang();
        Assert.InRange((await p.Next<DisconnectedEvent>()).RetryIn!.Value.TotalSeconds, 4, 6);
    }

    [Fact]
    public async Task Connecting_during_quit_still_reports_the_old_connection_ending()
    {
        await using var p = new Pretend();
        p.Network.Connect();
        await p.Arrive();
        p.Seen.Clear();
        var leaving = p.Network.DisconnectAsync("bye");
        p.Network.Connect();
        await leaving.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);
        await p.Arrive();

        var ended = Assert.Single(p.Seen.OfType<DisconnectedEvent>());
        Assert.Equal(DisconnectReason.Requested, ended.Reason);
        Assert.Null(ended.RetryIn);
        Assert.True(p.Seen.IndexOf(ended) < p.Seen.FindIndex(e => e is ConnectionStateEvent { State: ConnectionState.Connecting }));
    }

    [Fact]
    public async Task Disconnecting_wins_over_reconnecting()
    {
        await using var p = new Pretend();
        p.Refusals.Enqueue(new IOException("no"));
        p.Network.Connect();
        await p.Next<DisconnectedEvent>();
        await p.Network.DisconnectAsync();
        Assert.Equal(ConnectionState.Disconnected, p.Network.State);
        await p.Pass(60);
        Assert.False(p.HasNewConnection);
    }

    [Fact]
    public async Task Turning_off_reconnecting_stops_the_countdown()
    {
        await using var p = new Pretend();
        p.Refusals.Enqueue(new IOException("no"));
        p.Network.Connect();
        await p.Next<DisconnectedEvent>();
        p.Network.UpdateSettings(new NetworkSettings { Host = "irc.test", Nick = "me", ReconnectsAutomatically = false });
        await p.Next<ConnectionStateEvent>(e => e.State == ConnectionState.Disconnected);
        await p.Pass(60);
        Assert.False(p.HasNewConnection);
    }

    [Fact]
    public async Task Quitting_reports_the_messages_that_did_not_go_and_sends_nothing_more()
    {
        await using var p = new Pretend();
        p.Network.Connect();
        var server = await p.Arrive();
        List<long> ids = [];
        for (var i = 0; i < 10; i++)
        {
            ids.Add(Assert.Single(await p.Network.SayAsync("#a", "line " + i)));
        }

        await p.Network.SendAsync(new IrcMessage("TIME"));
        var leaving = p.Network.DisconnectAsync("bye");
        await server.Expect("QUIT");
        await p.Next<ConnectionStateEvent>(e => e.State == ConnectionState.Disconnecting);
        var cancelled = p.Seen.OfType<SendFailedEvent>().ToList();

        // Even an answer to a ping must not go out after QUIT.
        p.Network.UpdateSettings(Pretend.Settings() with { Pace = SendPace.None });
        server.Send("PING :later", ":s 900 me me!u@h acc :In");
        await p.Next<OwnAccountChangedEvent>();
        await p.Pass(4);
        await leaving.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);
        await server.Closed.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);
        await p.Next<DisconnectedEvent>();

        var sent = server.Transcript.Where(l => l.StartsWith("PRIVMSG ", StringComparison.Ordinal)).ToList();
        Assert.InRange(sent.Count, 1, ids.Count - 1);
        Assert.Equal("QUIT bye", server.Transcript.Last());
        Assert.Equal(ids.Take(sent.Count), p.Seen.OfType<MessageEvent>().Select(e => e.SendId!.Value));
        Assert.Equal(ids.Skip(sent.Count), cancelled.Select(e => e.SendId));
        Assert.Equal(cancelled, p.Seen.OfType<SendFailedEvent>());
        Assert.All(cancelled, e => Assert.False(e.MayHaveArrived));
    }

    [Fact]
    public async Task Read_positions_follow_the_servers_case_mapping()
    {
        await using var p = new Pretend(Pretend.Settings() with { Pace = SendPace.None });
        p.Network.Connect();
        var server = await p.Accept();
        await server.Expect("USER");
        server.Send(":s CAP * LS :draft/read-marker", ":s CAP * ACK :draft/read-marker", ":s 001 me :Hi",
            ":s 005 me CASEMAPPING=ascii :ok", ":s 376 me :End");
        await p.Next<ReadyEvent>();
        var time = p.Clock.GetUtcNow();
        p.Network.MarkRead("#Ä", time);
        p.Network.MarkRead("#ä", time.AddSeconds(1));
        p.Network.MarkRead("#a", time.AddSeconds(3));
        p.Network.MarkRead("#A", time.AddSeconds(2));
        var leaving = p.Network.DisconnectAsync();
        await server.Expect("QUIT");
        server.Hang();
        await leaving.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);
        var sent = server.Transcript.Where(l => l.StartsWith("MARKREAD ", StringComparison.Ordinal)).ToArray();
        Assert.Equal(3, sent.Length);
        Assert.Contains("MARKREAD #Ä timestamp=2026-12-26T12:00:00.000Z", sent);
        Assert.Contains("MARKREAD #ä timestamp=2026-12-26T12:00:01.000Z", sent);
        Assert.Contains("MARKREAD #a timestamp=2026-12-26T12:00:03.000Z", sent);
    }

    [Fact]
    public async Task Channels_that_need_an_account_follow_the_servers_case_mapping()
    {
        await using var p = new Pretend(Pretend.Settings() with { Pace = SendPace.None });
        p.Network.Connect();
        var server = await p.Arrive();
        server.Send(":s 005 me CASEMAPPING=ascii :ok", "PING :ready");
        await server.Expect("PONG ready");
        await p.Network.JoinAsync("#Ä,#ä,#a");
        await server.Expect("JOIN");
        server.Send(":s 477 me #Ä :Log in", ":s 477 me #ä :Log in", ":s 477 me #a :Log in");
        await p.Next<JoinFailedEvent>(e => e.Channel == "#a");
        await p.Network.JoinAsync("#A");
        await server.Expect("JOIN");
        server.Send(":s 477 me #A :Log in", ":s 900 me me!u@h acc :In");
        Assert.Equal("JOIN #Ä,#ä,#a", await server.Expect("JOIN"));
    }

    [Fact]
    public async Task Says_goodbye_and_waits_for_the_server()
    {
        await using var p = new Pretend();
        p.Network.Connect();
        var server = await p.Arrive();
        var leaving = p.Network.DisconnectAsync("bye now");
        Assert.Equal("QUIT :bye now", await server.Expect("QUIT"));
        Assert.False(leaving.IsCompleted);
        server.Send("ERROR :Closing link");
        server.Hang();
        await leaving.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);
        Assert.Equal((DisconnectReason.Requested, null), ((await p.Next<DisconnectedEvent>()) is var d ? (d.Reason, d.RetryIn) : default));

        // The connection is let go of just after that.
        for (var i = 0; i < 500 && !server.IsClosed; i++)
        {
            await Task.Delay(10, TestContext.Current.CancellationToken);
        }

        Assert.True(server.IsClosed);
    }

    [Fact]
    public async Task Does_not_wait_forever_for_a_goodbye()
    {
        await using var p = new Pretend();
        p.Network.Connect();
        var server = await p.Arrive();
        var leaving = p.Network.DisconnectAsync();
        await server.Expect("QUIT");
        await p.Pass(4);
        await leaving.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);
    }

    [Fact]
    public async Task Notices_a_dead_connection()
    {
        await using var p = new Pretend();
        p.Network.Connect();
        var server = await p.Arrive();
        await p.Pass(61);
        var ping = await server.Expect("PING");
        server.Send(":s PONG s " + ping[5..]);
        await p.Next<LagEvent>();
        await p.Pass(61);
        await server.Expect("PING");
        await p.Pass(46);
        Assert.Equal(DisconnectReason.TimedOut, (await p.Next<DisconnectedEvent>()).Reason);
    }

    [Fact]
    public async Task Gives_up_on_a_server_that_never_lets_us_in()
    {
        await using var p = new Pretend();
        p.Network.Connect();
        var server = await p.Accept();
        await server.Expect("USER");
        await p.Pass(61);
        Assert.Equal(DisconnectReason.TimedOut, (await p.Next<DisconnectedEvent>()).Reason);
    }

    [Fact]
    public async Task Goes_on_without_the_end_of_the_greeting()
    {
        await using var p = new Pretend(Pretend.Settings("#a"));
        p.Network.Connect();
        var server = await p.Accept();
        server.Send(":s 001 me :Hi");
        await p.Next<RegisteredEvent>();
        await p.Pass(11);
        await server.Expect("JOIN #a");
    }

    [Fact]
    public async Task Paces_a_flood_and_can_take_it_back()
    {
        await using var p = new Pretend();
        p.Network.Connect();
        var server = await p.Arrive();
        server.Received();
        for (var i = 0; i < 30; i++)
        {
            await p.Network.SayAsync("#a", "line " + i);
        }

        await p.Settle();
        var first = server.Received().Count;
        Assert.InRange(first, 3, 6);
        await p.Pass(10);
        Assert.InRange(server.Received().Count, 3, 6);
        server.Send("PING :x");
        await server.Expect("PONG x");
        Assert.InRange(await p.Network.CancelQueuedMessagesAsync(), 15, 25);
        await p.Pass(20);
        Assert.DoesNotContain(server.Received(), l => l.StartsWith("PRIVMSG", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Does_not_pace_or_join_for_a_bouncer()
    {
        await using var p = new Pretend(Pretend.Settings("#a"));
        p.Network.Connect();
        var server = await p.Arrive("soju.im/bouncer-networks");
        for (var i = 0; i < 30; i++)
        {
            await p.Network.SayAsync("#a", "line " + i);
        }

        // The clock stands still, so none of them waited for it.
        await server.Expect("PRIVMSG #a :line 29");
        Assert.Equal(30, server.Transcript.Count(l => l.StartsWith("PRIVMSG", StringComparison.Ordinal)));
        Assert.DoesNotContain(server.Transcript, l => l.StartsWith("JOIN", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData(":s 465 me :You are banned", DisconnectReason.Banned)]
    [InlineData(":s 464 me :Password incorrect", DisconnectReason.ServerPasswordRefused)]
    public async Task Stops_where_trying_again_would_hurt(string line, DisconnectReason reason)
    {
        await using var p = new Pretend();
        p.Network.Connect();
        var server = await p.Accept();
        server.Send(line);
        var ended = await p.Next<DisconnectedEvent>();
        Assert.Equal((reason, null), (ended.Reason, ended.RetryIn));
        await p.Pass(400);
        Assert.False(p.HasNewConnection);
    }

    [Theory]
    [InlineData(false, false, 0)]
    [InlineData(false, true, 0)]
    [InlineData(true, false, 0)]
    [InlineData(true, true, 0)]
    [InlineData(true, true, 2)]
    public async Task A_return_while_reconnecting_does_not_repeat_the_away_message(bool timed, bool early, int left)
    {
        await using var p = new Pretend();
        p.Network.Connect();
        var first = await p.Arrive();
        await p.Network.SendAsync(new IrcMessage("AWAY", "lunch"));
        await first.Expect("AWAY lunch");
        if (timed)
        {
            p.Network.StopRestoringAway(p.Clock.GetUtcNow().AddSeconds(2 + left));
        }

        first.Hang();
        await p.Next<DisconnectedEvent>();
        p.Network.CheckNow();
        var next = await p.Accept();
        await next.Expect("USER");
        if (timed)
        {
            await p.Pass(2);
        }
        else
        {
            p.Network.StopRestoringAway();
        }

        next.Send(early ? ":s CAP * LS :draft/pre-away" : ":s CAP * LS :");
        if (early)
        {
            await next.Expect("CAP REQ");
            next.Send(":s CAP * ACK :draft/pre-away");
        }

        await next.Expect("CAP END");
        next.Send(":s 001 me :Welcome", ":s 422 me :No greeting");
        await p.Next<ReadyEvent>();
        await p.Network.SendAsync(new IrcMessage("END"));
        await next.Expect("END");
        Assert.Equal(left == 0 ? [] : new[] { "AWAY lunch" }, next.Transcript.Where(l => l.StartsWith("AWAY", StringComparison.Ordinal)));
    }

    [Fact]
    public async Task A_return_after_an_early_away_is_sent_once_login_finishes()
    {
        await using var p = new Pretend();
        p.Network.Connect();
        var first = await p.Arrive();
        await p.Network.SendAsync(new IrcMessage("AWAY", "lunch"));
        await first.Expect("AWAY lunch");
        first.Hang();
        await p.Next<DisconnectedEvent>();
        p.Network.CheckNow();
        var next = await p.Accept();
        await next.Expect("USER");
        next.Send(":s CAP * LS :draft/pre-away");
        await next.Expect("CAP REQ");
        next.Send(":s CAP * ACK :draft/pre-away");
        await next.Expect("AWAY lunch");
        await next.Expect("CAP END");
        p.Network.StopRestoringAway();
        next.Send(":s 001 me :Welcome", ":s 422 me :No greeting");
        await p.Next<ReadyEvent>();
        await p.Network.SendAsync(new IrcMessage("END"));
        await next.Expect("END");
        Assert.Equal(["AWAY lunch", "AWAY"], next.Transcript.Where(l => l.StartsWith("AWAY", StringComparison.Ordinal)));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_new_choice_during_the_greeting_is_not_sent_twice(bool comesBack)
    {
        await using var p = new Pretend();
        p.Network.Connect();
        var first = await p.Arrive();
        await p.Network.SendAsync(new IrcMessage("AWAY", "lunch"));
        await first.Expect("AWAY lunch");
        first.Hang();
        await p.Next<DisconnectedEvent>();
        p.Network.CheckNow();
        var next = await p.Accept();
        await next.Expect("USER");
        next.Send(comesBack ? ":s CAP * LS :draft/pre-away" : ":s CAP * LS :");
        if (comesBack)
        {
            await next.Expect("CAP REQ");
            next.Send(":s CAP * ACK :draft/pre-away");
            await next.Expect("AWAY lunch");
        }

        await next.Expect("CAP END");
        next.Send(":s 001 me :Welcome");
        await p.Next<RegisteredEvent>();
        await p.Network.SendAsync(comesBack ? new IrcMessage("AWAY") : new IrcMessage("AWAY", "dinner"));
        await next.Expect("AWAY");
        next.Send(":s 422 me :No greeting");
        await p.Next<ReadyEvent>();
        await p.Network.SendAsync(new IrcMessage("END"));
        await next.Expect("END");
        string[] expected = comesBack ? ["AWAY lunch", "AWAY"] : ["AWAY dinner"];
        Assert.Equal(expected, next.Transcript.Where(l => l.StartsWith("AWAY", StringComparison.Ordinal)));
    }

    [Fact]
    public async Task Stays_away_longer_when_told_it_comes_too_often()
    {
        await using var p = new Pretend();
        p.Network.Connect();
        var server = await p.Accept();
        server.Send("ERROR :Closing Link: (Throttled: Reconnecting too fast)");
        server.Hang();
        Assert.True((await p.Next<DisconnectedEvent>()).RetryIn > TimeSpan.FromSeconds(60));

        // Another network at this end changes nothing about that. The user can still insist.
        p.Network.CheckNow();
        await p.Pass(20);
        Assert.False(p.HasNewConnection);
        p.Network.Connect();
        await p.Accept();
    }

    [Fact]
    public async Task Stays_with_a_bouncer_whose_network_banned_it()
    {
        await using var p = new Pretend();
        p.Network.Connect();
        var server = await p.Arrive("znc.in/playback");
        server.Send(":irc.example 465 me :You are banned from this server");
        var told = await p.Next<ServerReplyEvent>(r => r.Code == "465");
        Assert.Equal(ReplySeverity.Error, told.Severity);
        server.Send(":ann!u@h PRIVMSG me :still here?");
        await p.Next<MessageEvent>();
        Assert.Equal(ConnectionState.Connected, p.Network.State);
    }

    [Fact]
    public async Task Tells_when_the_bouncer_is_on_its_network_again()
    {
        await using var p = new Pretend();
        p.Network.Connect();
        var server = await p.Arrive("znc.in/playback");
        server.Send(":other 001 me :Welcome");
        await p.Next<BouncerReturnedEvent>();
        Assert.Equal(ConnectionState.Connected, p.Network.State);
    }

    [Fact]
    public async Task Knows_what_a_notice_to_operators_is_about()
    {
        await using var p = new Pretend();
        p.Network.Connect();
        var server = await p.Accept();
        server.Send(":s CAP * LS :message-tags unrealircd.org/json-log");
        await server.Expect("CAP REQ");
        Assert.Contains(server.Transcript, l => l.StartsWith("CAP REQ", StringComparison.Ordinal) && l.Contains("unrealircd.org/json-log", StringComparison.Ordinal));
        server.Send(
            ":s CAP * ACK :message-tags unrealircd.org/json-log", ":s 001 me :Welcome me!u@h", ":s 376 me :End",
            """@unrealircd.org/json-log={"level":"info","event_id":"TKL_ADD","msg":"a\sban"} :s NOTICE me :*** a ban""",
            "@unrealircd.org/json-log={oops :s NOTICE me :*** broken",
            """@unrealircd.org/json-log={"event_id":"TKL_ADD"} :ann!u@h NOTICE me :not from the server""");
        Assert.Equal("TKL_ADD", (await p.Next<MessageEvent>()).LogEvent);
        Assert.Null((await p.Next<MessageEvent>()).LogEvent);
        Assert.Null((await p.Next<MessageEvent>()).LogEvent);
    }

    [Fact]
    public async Task Waits_longer_each_time_for_a_link_that_keeps_breaking()
    {
        await using var p = new Pretend(Pretend.Settings() with { PingEvery = TimeSpan.FromMinutes(10) });
        p.Network.Connect();
        var server = await p.Arrive();
        var waits = new List<double>();
        for (var i = 0; i < 5; i++)
        {
            await p.Pass(120);
            server.Hang();
            var ended = await p.Next<DisconnectedEvent>();
            Assert.Equal(DisconnectReason.Lost, ended.Reason);
            waits.Add(ended.RetryIn!.Value.TotalSeconds);
            await p.Pass(waits[^1] + 1);
            server = await p.Arrive();
        }

        Assert.InRange(waits[0], 4, 6);
        Assert.InRange(waits[4], 64, 96);
    }

    [Fact]
    public async Task Follows_a_server_to_its_secure_port_and_never_goes_back()
    {
        var promises = new MemorySecurePromiseStore();
        var settings = new NetworkSettings { Host = "irc.test", Port = 6667, UseTls = false, Nick = "me" };
        await using (var p = new Pretend(settings, promises))
        {
            p.Network.Connect();
            var plain = await p.Accept();
            Assert.False(plain.Options.UseTls);
            plain.Send(":s CAP * LS :sts=port=6697");
            var secure = await p.Arrive("sts=duration=1000");
            Assert.Equal((6697, true, true), (secure.Options.Port, secure.Options.UseTls, secure.Options.MustBeVouchedFor));
            Assert.Equal(6697, promises.Find("IRC.test")!.Port);
            await p.Pass(50);
            p.Refusals.Enqueue(new IOException("no"));
            secure.Hang();
            Assert.True((await p.AcceptLater()).Options.UseTls);
            Assert.True(promises.Find("irc.test")!.ExpiresAt > p.Clock.GetUtcNow() + TimeSpan.FromSeconds(900));
        }

        // The promise holds in a later run, whose clock starts over here.
        await using var later = new Pretend(settings, promises);
        later.Network.Connect();
        Assert.Equal((6697, true), (await later.Accept() is var c ? (c.Options.Port, c.Options.UseTls) : default));
    }

    [Fact]
    public async Task Checks_or_retries_at_once_after_waking_up()
    {
        await using var p = new Pretend();
        p.Refusals.Enqueue(new IOException("no"));
        p.Network.Connect();
        await p.Next<DisconnectedEvent>();
        p.Network.CheckNow();
        var server = await p.Arrive();
        p.Network.CheckNow();
        await server.Expect("PING");
    }

    [Fact]
    public async Task Measures_the_lag_when_asked()
    {
        await using var p = new Pretend();
        p.Network.Connect();
        var server = await p.Arrive();
        p.Network.MeasureLag();
        var ping = await server.Expect("PING");
        server.Send(":s PONG s " + ping[5..]);
        await p.Next<LagEvent>();
    }

    [Fact]
    public async Task Refuses_to_send_when_not_connected()
    {
        await using var p = new Pretend();
        await Assert.ThrowsAsync<NotConnectedException>(() => p.Network.SayAsync("#a", "hi"));
        await Assert.ThrowsAsync<FormatException>(() => p.Network.SendAsync(new IrcMessage("PRIVMSG", "#a", "a\nb")));
        await p.Network.DisposeAsync();
        await Assert.ThrowsAsync<ObjectDisposedException>(() => p.Network.SayAsync("#a", "hi"));
        await p.Network.DisconnectAsync().WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
    }

    private static string Stamp(DateTimeOffset time) => time.UtcDateTime.ToString("yyyy-MM-ddTHH:mm:ss.fff'Z'", CultureInfo.InvariantCulture);

    [Theory]
    [InlineData("PONG")]
    [InlineData("pOnG")]
    public async Task The_lag_event_already_knows_the_servers_time(string command)
    {
        await using var p = new Pretend();
        p.Network.Connect();
        var server = await p.Arrive();
        p.Network.MeasureLag();
        var ping = await server.Expect("PING ");
        var there = p.Clock.GetUtcNow().AddHours(1);
        server.Send($"@time={Stamp(there)} :s {command} s :{ping[5..]}");
        var lag = await p.Next<LagEvent>();
        Assert.Equal(there, lag.Time);
        Assert.Equal(there, p.Network.Now);
        Assert.Equal(there, p.Network.ServerTime);
    }

    private sealed class AdjustableClock : TimeProvider
    {
        public TimeSpan Elapsed { get; set; }
        public TimeSpan Correction { get; set; }
        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
        public override long GetTimestamp() => Elapsed.Ticks;
        public override DateTimeOffset GetUtcNow() => new DateTimeOffset(2026, 12, 26, 12, 0, 0, TimeSpan.Zero) + Elapsed + Correction;
    }

    [Fact]
    public async Task Changing_the_computers_clock_does_not_change_the_servers()
    {
        var clock = new AdjustableClock();
        await using var p = new Pretend(clock: clock);
        p.Network.Connect();
        var server = await p.Arrive();
        var there = clock.GetUtcNow().AddHours(1);
        server.Send($"@time={Stamp(there)} pInG :here");
        await server.Expect("PONG here");
        Assert.Equal(there, p.Network.Now);

        clock.Correction = TimeSpan.FromHours(-2);
        clock.Elapsed = TimeSpan.FromSeconds(3);
        p.Network.CheckNow();
        var ping = await server.Expect("PING ");
        Assert.Equal(there.AddSeconds(3), p.Network.Now);
        server.Send($":s PONG s :{ping[5..]}");
        Assert.Equal(there.AddSeconds(3), (await p.Next<LagEvent>()).Time);
        Assert.Equal(there.AddSeconds(3), p.Network.ServerTime);

        clock.Correction = TimeSpan.Zero;
        clock.Elapsed = TimeSpan.FromSeconds(9);
        await p.Network.GetChannelAsync("#none");
        await p.Network.GetChannelAsync("#none");
        Assert.Equal(there.AddSeconds(9), p.Network.Now);
    }

    [Fact]
    public async Task Knows_what_time_it_is_for_the_server()
    {
        await using var p = new Pretend();
        p.Network.Connect();
        var connection = await p.Arrive("server-time message-tags");
        var there = p.Clock.GetUtcNow().AddMinutes(12);
        connection.Send($"@time={Stamp(there)} :ann!u@h PRIVMSG me :hi");
        await p.Next<MessageEvent>();
        Assert.InRange((p.Network.ServerTime - there).Duration(), TimeSpan.Zero, TimeSpan.FromMinutes(1));
    }

    [Theory]
    [InlineData(6)]
    [InlineData(-6)]
    [InlineData(-7200)]
    public async Task Lines_without_a_time_get_the_servers(int seconds)
    {
        await using var p = new Pretend();
        p.Network.Connect();
        var connection = await p.Arrive("server-time message-tags");
        var there = p.Clock.GetUtcNow().AddSeconds(seconds);

        // What a line says of its own time can be from long ago, so it isn't sure.
        connection.Send($"@time={Stamp(there)} :ann!u@h PRIVMSG me :hi", ":ann!u@h PRIVMSG me :one");
        await p.Next<MessageEvent>();
        Assert.InRange(((await p.Next<MessageEvent>()).Time - p.Clock.GetUtcNow()).Duration(), TimeSpan.Zero, TimeSpan.FromSeconds(1));
        Assert.InRange((p.Network.Now - p.Clock.GetUtcNow()).Duration(), TimeSpan.Zero, TimeSpan.FromSeconds(1));
        connection.Send($"@time={Stamp(there)} PING :x", ":ann!u@h PRIVMSG me :two");
        Assert.InRange(((await p.Next<MessageEvent>()).Time - there).Duration(), TimeSpan.Zero, TimeSpan.FromSeconds(1));
        Assert.InRange((p.Network.Now - there).Duration(), TimeSpan.Zero, TimeSpan.FromSeconds(1));
    }

    [Fact]
    public async Task Counts_what_went_over_the_connection()
    {
        await using var p = new Pretend();
        Assert.Equal(default, p.Network.Traffic);
        p.Network.ReportsRawLines = true;
        p.Network.Connect();
        await p.Arrive();

        if (!p.Seen.OfType<RawLineEvent>().Any(l => l.Line == "CAP END"))
        {
            await p.Next<RawLineEvent>(l => l.Line == "CAP END");
        }

        var (sent, received) = (p.Seen.OfType<RawLineEvent>().Where(l => !l.IsFromServer).ToList(), p.Seen.OfType<RawLineEvent>().Where(l => l.IsFromServer).ToList());
        var traffic = p.Network.Traffic;
        Assert.Equal((received.Count, received.Sum(l => l.Line.Length + 2)), (traffic.LinesReceived, traffic.BytesReceived));
        Assert.Equal((sent.Count, sent.Sum(l => l.Line.Length + 2)), (traffic.LinesSent, traffic.BytesSent));
        Assert.True(sent.Count > 1 && received.Count > 1);
    }

    [Fact]
    public async Task Raw_lines_hide_secrets()
    {
        await using var p = new Pretend(new NetworkSettings { Host = "irc.test", Nick = "me", ServerPassword = "hunter2" });
        p.Network.ReportsRawLines = true;
        p.Network.Connect();
        await p.Arrive();
        var lines = p.Seen.OfType<RawLineEvent>().Select(l => l.Line).ToList();
        Assert.Contains(lines, l => l.StartsWith("PASS", StringComparison.Ordinal));
        Assert.DoesNotContain(lines, l => l.Contains("hunter2", StringComparison.Ordinal));
    }
}
