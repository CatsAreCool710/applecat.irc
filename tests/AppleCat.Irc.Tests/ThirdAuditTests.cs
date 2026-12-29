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

using System.Text;
using AppleCat.Irc.Dcc;
using AppleCat.Irc.Net;
using AppleCat.Irc.Protocol;
using AppleCat.Irc.Session;
using AppleCat.Irc.Text;

namespace AppleCat.Irc.Tests;

/// <summary>What the later audit of December 28, 2026 found.</summary>
public sealed class ThirdAuditTests
{
    private const string Later = "2026-12-26T12:";

    private static readonly CancellationToken Stop = TestContext.Current.CancellationToken;

    private static async Task<Pretend> LessPrivate(NetworkSettings settings)
    {
        var p = new Pretend(settings with { UseTls = true, OtherServers = [new("two.test", 6667, false)] });
        p.Refusals.Enqueue(new IOException("no"));
        p.Network.Connect();
        await Task.CompletedTask;
        return p;
    }

    [Fact]
    public async Task A_changed_key_is_the_one_to_come_back_with()
    {
        await using var p = new Pretend(Pretend.Settings() with { Channels = [new("#a", "old"), new("#b", "same")] });
        p.Network.Connect();
        var server = await p.Arrive();
        await server.Expect("JOIN");
        server.Send(":me!u@h JOIN #a", ":me!u@h JOIN #b", ":s 324 me #b +k newer");
        await p.Settle();
        p.Network.UpdateSettings(Pretend.Settings() with { Channels = [new("#a", "new"), new("#b", "same")] });
        server.Hang();
        server = await p.AcceptLater();
        await server.Expect("USER");
        server.Send(":s 001 me :Hi", ":s 376 me :End");
        Assert.Equal("JOIN #a,#b new,newer", await server.Expect("JOIN"));
    }

    [Fact]
    public async Task A_channel_we_were_leaving_as_the_connection_broke_is_not_joined_again()
    {
        await using var p = new Pretend(Pretend.Settings("#a", "#b"));
        p.Network.Connect();
        var server = await p.Arrive();
        await server.Expect("JOIN");
        server.Send(":me!u@h JOIN #a", ":me!u@h JOIN #b");
        await p.Settle();
        await p.Network.SendAsync(new IrcMessage("PART", "#a"));
        await server.Expect("PART");
        server.Hang();
        server = await p.AcceptLater();
        await server.Expect("USER");
        server.Send(":s 001 me :Hi", ":s 376 me :End");
        Assert.Equal("JOIN #b", await server.Expect("JOIN"));
    }

    [Fact]
    public async Task Keys_and_passwords_for_any_service_stay_away_from_a_server_without_encryption()
    {
        await using var p = await LessPrivate(Pretend.Settings() with
        {
            Channels = [new("#a", "secret"), new("#b")],
            LoginService = "Accounts",
            CommandsOnConnect = ["PRIVMSG Accounts :IDENTIFY ann secret", "MODE me +x"],
        });
        var server = await p.AcceptLater();
        await server.Expect("USER");
        server.Send(":s 001 me :Hi", ":s 376 me :End");
        Assert.Equal("JOIN #b", await server.Expect("JOIN"));
        await p.Next<LineSkippedEvent>(e => e.Command == "JOIN" && e.Detail.Contains("#a", StringComparison.Ordinal));
        Assert.DoesNotContain(server.Transcript, l => l.Contains("secret", StringComparison.Ordinal));
        Assert.Equal(2, p.Seen.OfType<LineSkippedEvent>().Count());
        Assert.DoesNotContain(p.Seen, e => e.ToString()!.Contains("secret", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("PRIVMSG Accounts :IDENTIFY ann secret", "Accounts")]
    [InlineData("PRIVMSG accounts@services.test :login secret", "Accounts")]
    [InlineData("privmsg Accounts :identify ann secret", "Accounts")]
    [InlineData("@label=1 PRIVMSG Accounts :secret", "Accounts@services.test")]
    public void What_a_service_with_another_name_is_told_is_hidden(string line, string service)
    {
        Assert.DoesNotContain("secret", LineRedactor.Redact(line, service), StringComparison.Ordinal);
        Assert.Contains("Accounts", LineRedactor.Redact(line, service), StringComparison.OrdinalIgnoreCase);
        Assert.Equal("PRIVMSG bob :secret", LineRedactor.Redact("PRIVMSG bob :secret", service));
    }

    [Fact]
    public async Task A_key_for_another_server_does_not_go_to_the_one_before()
    {
        await using var p = new Pretend(Pretend.Settings("#a"));
        p.Network.Connect();
        var server = await p.Arrive();
        await server.Expect("JOIN");
        server.Send(":s 477 me #a :You need to log in");
        await p.Next<JoinFailedEvent>();
        p.Network.UpdateSettings(Pretend.Settings() with { Host = "other.test", Channels = [new("#a", "secret")] });
        server.Send(":s 900 me me!u@h ann :You are logged in");
        await p.Settle();
        Assert.DoesNotContain(server.Transcript, l => l.Contains("secret", StringComparison.Ordinal));
    }

    [Fact]
    public void Long_messages_keep_to_what_the_server_takes()
    {
        static Tester With(int bytes)
        {
            var t = new Tester();
            t.Server(
                $":s CAP * LS :batch message-tags draft/multiline=max-bytes={bytes},max-lines=5", ":s CAP * ACK :batch message-tags draft/multiline",
                ":s 001 me :Hi", ":s 376 me :End");
            t.Clear();
            return t;
        }

        var t = With(100);
        t.Do(t.Session.Say("#a", string.Join('\n', Enumerable.Repeat(new string('x', 33), 3)), MessageKind.Message).Effects);

        // Three times 33 and two ends of lines are 101.
        Assert.Equal(2, t.Sent.Count(l => l.StartsWith("BATCH +", StringComparison.Ordinal)));
        t = With(int.MaxValue);
        t.Do(t.Session.Say("#a", "one\ntwo", MessageKind.Message).Effects);
        Assert.Single(t.Sent, l => l.StartsWith("BATCH +", StringComparison.Ordinal));
        Assert.Equal(2, t.Sent.Count(l => l.Contains("PRIVMSG", StringComparison.Ordinal)));
    }

    [Fact]
    public async Task What_is_too_long_is_refused_and_not_cut()
    {
        await using var p = new Pretend(Pretend.Settings() with { CommandsOnConnect = ["MODE me :" + new string('x', 600), "MODE me +x"] });
        p.Network.Connect();
        var server = await p.Arrive();
        await server.Expect("MODE me +x");
        Assert.Equal("MODE", (await p.Next<LineSkippedEvent>()).Command);
        await Assert.ThrowsAsync<ArgumentException>(() => p.Network.JoinAsync("#a", new string('k', 600)));
        await Assert.ThrowsAsync<ArgumentException>(() => p.Network.SendAsync(new IrcMessage("TOPIC", "#a", new string('x', 600))));
        var t = Tester.Ready("message-tags");
        Assert.Equal("TOO_LONG", Assert.Throws<RequestFailedException>(() => t.Session.Tag("#a", "example/x", new string('x', 5000))).Code);
    }

    [Fact]
    public void Every_friend_has_a_turn_and_is_remembered_when_the_list_changes()
    {
        var t = Tester.For(new IrcSession(new SessionOptions { Nick = "me", AskAboutFriendsEvery = () => TimeSpan.Zero + TimeSpan.FromTicks(1) }));
        t.Server(":s CAP * LS :", ":s 001 me :Hi", ":s 005 me MONITOR=100 :are supported", ":s 376 me :End");
        t.Do(t.Session.WatchFor(["ann", "bob", "cat"]));
        t.Server(":s 730 me :ann!u@h,bob!u@h,cat!u@h");
        t.Clear();
        for (var i = 0; i < 3; i++)
        {
            t.Do(t.Session.Tick());
            var nick = t.Sent[^1].Split(' ')[1];
            t.Server($":s 311 me {nick} u h * :x", $":s 301 me {nick} :lunch", $":s 318 me {nick} :End");
        }

        Assert.Equal(["WHOIS ann", "WHOIS bob", "WHOIS cat"], t.Sent.Order(StringComparer.Ordinal));
        t.Clear();
        t.Do(t.Session.WatchFor(["ann", "bob"]));
        t.Server(":s 311 me ann u h * :x", ":s 318 me ann :End");
        Assert.NotNull(t.Session.WhoIsAway().People["ann"]);
        Assert.False(t.Session.WhoIsAway().People.ContainsKey("cat"));
    }

    [Theory]
    [InlineData("Closing Link: Throttled", 0)]
    [InlineData("Trying to reconnect too fast.", 0)]
    [InlineData("You have attempted to connect too many times within a short duration. Wait a while, and you will be able to connect.", 0)]
    [InlineData("Please wait 90 seconds before you reconnect", 90)]
    [InlineData("Try again in 9999 minutes", 900)]
    [InlineData("Ping timeout: 240 seconds", null)]
    [InlineData("Lost terminal", null)]
    public void Hears_that_it_comes_back_too_often(string reason, int? seconds) =>
        Assert.Equal(seconds is { } s ? TimeSpan.FromSeconds(s) : null, ReconnectDelay.AskedFor(reason));

    [Fact]
    public async Task An_unknown_size_is_only_complete_when_they_say_so()
    {
        await Assert.ThrowsAsync<IOException>(() => DccConnection.ReceiveAsync(new Breaking(100), new MemoryStream(), null, 100, true, null, Stop));
        using var stop = new CancellationTokenSource();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            DccConnection.ReceiveAsync(new Breaking(100, stop), new MemoryStream(), null, 100, true, null, stop.Token));
    }

    [Fact]
    public async Task A_little_that_arrived_is_not_taken_for_everything()
    {
        // 256 is 65536 when read the wrong way around.
        var told = new Pipe([0, 0, 1, 0]);
        await Assert.ThrowsAsync<IOException>(() => DccConnection.SendAsync(told, new MemoryStream(new byte[65536]), null, Stop));
        await DccConnection.SendAsync(new Pipe([0, 1, 0, 0]), new MemoryStream(new byte[65536]), null, Stop);
        await DccConnection.SendAsync(new Pipe([0, 0, 0, 0, 0, 0, 0, 9, 0, 0, 0, 0, 0, 1, 0, 0]), new MemoryStream(new byte[65536]), null, Stop);

        // Some have the bytes the other way around, which shows with the first that can't be right.
        await DccConnection.SendAsync(new Pipe([5, 0, 0, 0, 0, 0, 1, 0]), new MemoryStream(new byte[65536]), null, Stop);
    }

    [Theory]
    [InlineData("CASEMAPPING=ascii UTF8MAPPING=rfc8265", "#\u00c4pfel", "#\u00e4pfel", true)]
    [InlineData("CASEMAPPING=ascii UTF8MAPPING=rfc8265", "#A\u0308pfel", "#\u00e4pfel", true)]
    [InlineData("CASEMAPPING=ascii UTF8MAPPING=rfc8265", "#\uff21b", "#ab", true)]
    [InlineData("CASEMAPPING=ascii UTF8MAPPING=rfc8265", "#[a]", "#{a}", false)]
    [InlineData("CASEMAPPING=ascii", "#\u00c4pfel", "#\u00e4pfel", false)]
    public void Names_in_any_script_are_compared_as_the_server_does(string rules, string one, string other, bool isSame)
    {
        var mapping = ServerRules.Default.With(rules.Split(' ')).CaseMapping;
        Assert.Equal(isSame, mapping.Equals(one, other));
        Assert.Equal(isSame, mapping.Fold(one) == mapping.Fold(other));
        Assert.True(!isSame || mapping.GetHashCode(one) == mapping.GetHashCode(other));
        Assert.Equal(isSame, CaseMapping.FromName(mapping.Name).Equals(one, other));
        Assert.True(mapping.Equals("#half\ud800", "#HALF\ud800"));
    }

    [Fact]
    public async Task What_was_read_is_told_again_when_it_never_left()
    {
        await using var p = new Pretend();
        p.Network.Connect();
        var server = await p.Accept();
        await server.Expect("USER");
        server.Send(":s CAP * LS :draft/read-marker", ":s CAP * ACK :draft/read-marker", ":s 001 me :Hi", ":s 376 me :End");
        await p.Next<ReadyEvent>();

        // So much waits that this has no turn.
        for (var i = 0; i < 40; i++)
        {
            await p.Network.SendAsync(new IrcMessage("PRIVMSG", "#a", new string('x', 300)));
        }

        p.Network.MarkRead("#a", new DateTimeOffset(2026, 12, 25, 10, 0, 0, TimeSpan.Zero));
        await p.Pass(8);
        Assert.DoesNotContain(server.Transcript, l => l.StartsWith("MARKREAD", StringComparison.Ordinal));
        server.Hang();
        server = await p.AcceptLater();
        await server.Expect("USER");
        server.Send(":s CAP * LS :draft/read-marker", ":s CAP * ACK :draft/read-marker", ":s 001 me :Hi", ":s 376 me :End");
        await p.Next<ReadyEvent>();
        for (var i = 0; i < 20 && !server.Transcript.Any(l => l.StartsWith("MARKREAD", StringComparison.Ordinal)); i++)
        {
            await p.Pass(1);
        }

        Assert.Contains("MARKREAD #a timestamp=2026-12-25T10:00:00.000Z", server.Transcript);
    }

    [Fact]
    public void Splitting_a_very_long_text_takes_no_time()
    {
        var text = string.Concat(Enumerable.Repeat("word ", 400_000));
        var watch = System.Diagnostics.Stopwatch.StartNew();
        Assert.Equal(text.Length, MessageSplitter.Split(text, 400, null, new SplitMarks(">", "")).Sum(p => p.TrimEnd('>').Length));
        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(20), $"It took {watch.Elapsed}");
    }

    [Fact]
    public void Old_messages_say_nothing_about_our_address()
    {
        var t = Tester.Ready("server-time echo-message");
        t.Server($"@time={Later}30:00.000Z PING :x", $"@time={Later}00:00.000Z :me!old@old.test PRIVMSG #a :before");
        Assert.False(t.One<MessageEvent>().SendId.HasValue);
        t.Server($"@time={Later}30:01.000Z :me!new@new.test PRIVMSG #a :now");
        t.Clear();
        t.Do(t.Session.Say("#a", new string('x', 900), MessageKind.Message).Effects);
        Assert.Equal(512 - 2 - ":me!new@new.test ".Length, t.Sent[0].Length + (t.Sent[0].Contains(" :", StringComparison.Ordinal) ? 0 : 1));
    }

    [Theory]
    [InlineData(new byte[] { 0xC3, 0xA9, 0xE0, 0x80 }, false)]
    [InlineData(new byte[] { 0xC3, 0xA9, 0xE2, 0x82 }, true)]
    public void Only_a_possible_beginning_counts_as_cut(byte[] line, bool isCut) =>
        Assert.Equal(isCut, TextEncodings.Decode(line, Encoding.Latin1) == "\u00e9");

    [Fact]
    public async Task A_page_says_how_far_it_goes_when_nothing_in_it_is_shown()
    {
        await using var p = new Pretend();
        p.Network.Connect();
        var server = await p.Accept();
        const string Caps = "batch message-tags server-time draft/chathistory";
        await server.Expect("USER");
        server.Send($":s CAP * LS :{Caps}", $":s CAP * ACK :{Caps}", ":s 001 me :Hi", ":s 005 me MSGREFTYPES=msgid,timestamp :ok", ":s 376 me :End");
        await p.Next<ReadyEvent>();
        var asking = p.Network.GetHistoryAsync("#a", HistoryRange.After, new HistoryPoint(p.Clock.GetUtcNow().AddHours(-1), "m0"));
        await server.Expect("CHATHISTORY");
        server.Send(
            ":s BATCH +1 chathistory #a", "@batch=1;time=2026-12-26T11:10:00.000Z;msgid=m1 :ann!u@h PRIVMSG #a : ",
            "@batch=1;time=2026-12-26T11:15:00.000Z;msgid=m2;draft/chathistory-context;+draft/reply=m1;+draft/react=x :ann!u@h TAGMSG #a", ":s BATCH -1");
        var page = await asking.WaitAsync(TimeSpan.FromSeconds(5), Stop);
        Assert.False(page.IsEnd);
        Assert.Equal(("m1", 10), (page.Newest!.MessageId, page.Newest.Time.Minute));
    }

    [Fact]
    public void The_login_for_files_ends_with_the_login()
    {
        var t = new Tester(new LoginDetails { Account = "ann", Password = "pw" });
        t.Server(":s CAP * LS :sasl=PLAIN", ":s CAP * ACK :sasl", "AUTHENTICATE +", ":s 900 me me!u@h ann :In", ":s 903 me :Done", ":s 001 me :Hi", ":s 376 me :End");
        Assert.False(t.Session.IsLoginOver);
        t.Server(":s 901 me me!u@h :Out");
        Assert.True(t.Session.IsLoginOver);
        t.Server(":s 900 me me!u@h bob :In");
        Assert.True(t.Session.IsLoginOver);
        t.Server(":s 900 me me!u@h ann :In");
        Assert.False(t.Session.IsLoginOver);
    }

    [Fact]
    public async Task What_is_not_wanted_by_now_is_not_taken_when_it_is_offered_later()
    {
        await using var p = new Pretend();
        p.Network.Connect();
        var server = await p.Arrive();
        p.Network.UpdateSettings(Pretend.Settings() with { UnwantedCapabilities = ["echo-message"] });
        server.Send(":s CAP me NEW :echo-message away-notify");
        Assert.Equal("CAP REQ away-notify", (await server.Expect("CAP REQ")).Replace(":", "", StringComparison.Ordinal));
        await p.Settle();
        Assert.DoesNotContain(server.Transcript, l => l.Contains("echo-message", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData(5, "lunch", true)]
    [InlineData(5, "shopping", false)]
    [InlineData(700, "lunch", false)]
    public async Task How_long_someone_is_away_goes_on_after_a_short_break(int seconds, string reason, bool goesOn)
    {
        await using var p = new Pretend(Pretend.Settings("#a"));
        async Task Arrive(PretendConnection server, string why)
        {
            await server.Expect("USER");
            server.Send(":s CAP * LS :away-notify", ":s CAP * ACK :away-notify", ":s 001 me :Hi", ":s 376 me :End");
            await server.Expect("JOIN");
            server.Send(":me!u@h JOIN #a", ":s 353 me = #a :me ann", ":s 366 me #a :End", ":ann!u@h AWAY :" + why);
            await p.Next<UserChangedEvent>();
        }

        p.Network.Connect();
        var server = await p.Accept();
        await Arrive(server, "lunch");
        var since = p.Clock.GetUtcNow();
        await p.Pass(20);
        var memory = await p.Network.WhoIsAwayAsync();
        Assert.Equal("ann", Assert.Single(memory!.People).Key);
        var leaving = p.Network.DisconnectAsync();
        await server.Expect("QUIT");
        server.Hang();
        await leaving.WaitAsync(TimeSpan.FromSeconds(5), Stop);
        p.Clock.Advance(TimeSpan.FromSeconds(seconds));
        p.Network.Connect();
        await Arrive(await p.Accept(), reason);
        var away = p.Seen.OfType<UserChangedEvent>().Last().After.Away!;
        Assert.False(away.IsExact);
        Assert.Equal(goesOn, away.Since < since.AddSeconds(10));
    }

    /// <summary>Gives so many bytes, and then breaks, or has the user stop it.</summary>
    private sealed class Breaking(int bytes, CancellationTokenSource? stop = null) : MemoryStream
    {
        private int _left = bytes;

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (_left == 0)
            {
                if (stop is null)
                {
                    throw new IOException("reset");
                }

                await stop.CancelAsync();
                cancellationToken.ThrowIfCancellationRequested();
            }

            var count = Math.Min(_left, buffer.Length);
            _left -= count;
            return count;
        }
    }

    /// <summary>Someone who takes everything, says so much about it, and hangs up.</summary>
    private sealed class Pipe(byte[] told) : Stream
    {
        private readonly TaskCompletionSource _all = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private long _taken;
        private int _said;

        public override bool CanRead => true;

        public override bool CanSeek => false;

        public override bool CanWrite => true;

        public override long Length => throw new NotSupportedException();

        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            await _all.Task.WaitAsync(cancellationToken);
            var count = Math.Min(buffer.Length, told.Length - _said);
            told.AsSpan(_said, count).CopyTo(buffer.Span);
            _said += count;
            return count;
        }

        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if ((_taken += buffer.Length) >= 65536)
            {
                _all.TrySetResult();
            }

            return ValueTask.CompletedTask;
        }

        public override void Flush()
        {
        }

        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}
