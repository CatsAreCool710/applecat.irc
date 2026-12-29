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

using AppleCat.Irc.Dcc;
using AppleCat.Irc.Net;
using AppleCat.Irc.Protocol;
using AppleCat.Irc.Session;

namespace AppleCat.Irc.Tests;

/// <summary>What the audit of December 28, 2026 found.</summary>
public sealed class FourthAuditTests
{
    private static CancellationToken Stop => TestContext.Current.CancellationToken;

    // ---- Channels that need an account.

    [Theory]
    [InlineData("forget")]
    [InlineData("part")]
    [InlineData("part before the refusal")]
    [InlineData("join")]
    public async Task A_channel_that_is_not_wanted_any_more_is_not_joined_after_logging_in(string how)
    {
        await using var p = new Pretend(Pretend.Settings("#Cats[1]", "#dogs"));
        p.Network.Connect();
        var server = await p.Arrive();
        await server.Expect("JOIN");
        if (how == "part before the refusal")
        {
            await p.Network.PartAsync("#cats{1}");
        }

        server.Send(":s 477 me #Cats[1] :Log in", ":s 477 me #dogs :Log in");
        await p.Next<JoinFailedEvent>(e => e.Channel == "#dogs");
        switch (how)
        {
            case "forget":
                p.Network.Forget("#cats{1}");
                break;
            case "part":
                await p.Network.PartAsync("#cats{1}");
                break;
            case "join":
                server.Send(":me!u@h JOIN #cats{1}");
                await p.Next<JoinedEvent>();
                break;
        }

        await p.Settle();
        server.Send(":s 900 me me!u@h acc :In");
        Assert.Equal("JOIN #dogs", await server.Expect("JOIN"));
    }

    // ---- Nicks.

    [Fact]
    public void Each_nick_asked_for_has_an_answer_of_its_own()
    {
        var t = Tester.Ready();
        t.Do(t.Session.ChangeNick("Ann"));
        t.Do(t.Session.ChangeNick("Bob"));
        t.Server(":s 433 me Ann :in use");
        Assert.Equal("Ann", t.One<NickRefusedEvent>().Nick);
        t.Server(":me!u@h NICK Bob");
        Assert.Equal(("Bob", "Bob"), (t.Session.Nick, t.Session.GrantedNick));

        // The other way around: the first works, and the second doesn't.
        t.Clear();
        t.Do(t.Session.ChangeNick("Cat"));
        t.Do(t.Session.ChangeNick("Dan"));
        t.Server(":Bob!u@h NICK Cat", ":s 433 Cat Dan :in use");
        Assert.Equal("Dan", t.One<NickRefusedEvent>().Nick);
        t.Clear();

        // Cat is the one to keep, so nobody tries for another one.
        t.Server(":Cat!u@h JOIN #a", ":Dan!x@y JOIN #a", ":Dan!x@y QUIT :bye", ":Bob!x@y JOIN #a", ":Bob!x@y QUIT :bye");
        Assert.Empty(t.Sent);

        // An old answer is about none of them.
        t.Server(":s 433 Cat Dan :in use");
        Assert.Empty(t.Events.OfType<NickRefusedEvent>());
    }

    [Fact]
    public void Refusals_without_a_nick_come_in_order()
    {
        var t = Tester.Ready();
        t.Do(t.Session.ChangeNick("Ann"));
        t.Do(t.Session.ChangeNick("Bob"));
        t.Server(":s 447 me :Not while on #a", ":s 438 me :Too fast");
        Assert.Equal(["Ann", "Bob"], t.Events.OfType<NickRefusedEvent>().Select(e => e.Nick));

        // However many are asked for, only the last few are remembered.
        for (var i = 0; i < 1000; i++)
        {
            t.Do(t.Session.ChangeNick("n" + i));
        }

        t.Clear();
        t.Server([.. Enumerable.Repeat(":s 438 me :Too fast", 1000)]);
        Assert.InRange(t.Events.OfType<NickRefusedEvent>().Count(), 1, 20);
    }

    [Fact]
    public async Task Comes_back_with_the_nick_that_was_given_before_one_was_refused()
    {
        await using var p = new Pretend();
        p.Network.Connect();
        var server = await p.Arrive();
        await p.Network.ChangeNickAsync("Ann");
        await p.Network.ChangeNickAsync("Bob");
        server.Send(":me!u@h NICK Ann", ":s 433 Ann Bob :in use");
        Assert.Equal("Bob", (await p.Next<NickRefusedEvent>()).Nick);
        server.Hang();
        Assert.Equal("NICK Ann", await (await p.AcceptLater()).Expect("NICK"));
    }

    // ---- ZNC's playback.

    private const string Znc = "batch znc.in/playback";

    private static Tester OnZnc(bool clears, string password = "ann@phone/net:pw", string capabilities = Znc)
    {
        var t = Tester.For(new IrcSession(new SessionOptions { Nick = "me", IsSecure = true, IsPrivate = true, ServerPassword = password, ClearsPlayback = clears }));
        t.Server($":s CAP * LS :{capabilities}", $":s CAP * ACK :{capabilities}", ":s 001 me :Hi", ":s 376 me :End");
        t.Clear();
        return t;
    }

    [Theory]
    [InlineData("phone buffer limit: -", true)]
    [InlineData("phone buffer limit: 1", false)]
    [InlineData(null, false)]
    public void Znc_forgets_only_when_it_played_without_a_limit(string? answer, bool isCleared)
    {
        var t = OnZnc(clears: true);
        t.Do(t.Session.AskPlayback(null));
        Assert.Equal(["ZNC *playback PLAY * 0", "ZNC *playback LIMIT phone", "PING applecat-played"], t.Sent);
        t.Clear();
        t.Server(":s BATCH +1 znc.in/playback #a", "@batch=1 :bob!u@h PRIVMSG #a :newest", ":s BATCH -1");
        if (answer is not null)
        {
            t.Server(":*playback!playback@znc.in PRIVMSG me :" + answer);
        }

        t.Server(":s PONG s applecat-played");
        Assert.Equal(isCleared ? ["ZNC *playback CLEAR #a"] : [], t.Sent);

        // The user didn't ask for it, so they don't see it. What they ask for themself they do.
        Assert.Equal("newest", t.One<MessageEvent>().Text);
        t.Server(":*playback!playback@znc.in PRIVMSG me :phone buffer limit: 1");
        Assert.Equal(2, t.Events.OfType<MessageEvent>().Count());
    }

    [Theory]
    [InlineData("ann/net:pw@home")]
    [InlineData("ann@example.org/net:pw")]
    [InlineData("pw")]
    public void A_device_without_a_name_has_no_limit_on_znc(string password)
    {
        var t = OnZnc(clears: true, password);
        t.Do(t.Session.AskPlayback(null));
        t.Server(":bob!u@h PRIVMSG #a :hi", ":s PONG s applecat-played");
        Assert.Equal(["ZNC *playback PLAY * 0", "PING applecat-played", "ZNC *playback CLEAR #a"], t.Sent);
    }

    [Fact]
    public void Names_are_kept_only_while_znc_plays()
    {
        // Nothing was asked for, so what is said by then isn't something that was played.
        var t = OnZnc(clears: true, "pw");
        t.Server(":bob!u@h PRIVMSG #before :hi");
        t.Do(t.Session.AskPlayback(null));
        t.Clear();
        t.Server(":bob!u@h PRIVMSG #played :hi", ":s PONG s applecat-played");
        Assert.Equal(["ZNC *playback CLEAR #played"], t.Sent);
    }

    // ---- Friends.

    [Fact]
    public void Every_friend_has_a_turn_where_the_server_can_only_be_asked()
    {
        var t = Tester.Ready();
        var friends = Enumerable.Range(0, 250).Select(i => "n" + i).ToList();
        HashSet<string> Asked() => [.. t.Sent.Where(l => l.StartsWith("ISON ", StringComparison.Ordinal)).SelectMany(l => l["ISON ".Length..].TrimStart(':').Split(' '))];
        void Answer(string online)
        {
            foreach (var line in t.Sent.Where(l => l.StartsWith("ISON ", StringComparison.Ordinal)).ToList())
            {
                t.Server(":s 303 me :" + string.Join(' ', line["ISON ".Length..].TrimStart(':').Split(' ').Where(n => n == online)));
            }
        }

        t.Do(t.Session.WatchFor([.. friends]));
        var all = Asked();
        Assert.Equal(100, all.Count);
        Answer("n5");
        Assert.True(t.Events.OfType<PresenceEvent>().Single(e => e.Nick == "n5").IsOnline);
        for (var i = 0; i < 2; i++)
        {
            t.Clear();
            t.Clock.Advance(TimeSpan.FromMinutes(2));
            t.Do(t.Session.Tick());
            Assert.InRange(Asked().Count, 1, 100);
            all.UnionWith(Asked());

            // Of someone who wasn't asked about nothing is said.
            Assert.DoesNotContain("n5", i == 0 ? Asked() : []);
            Answer("n5");
            Assert.DoesNotContain(t.Events.OfType<PresenceEvent>(), e => e.Nick == "n5" && !e.IsOnline);
        }

        Assert.Equal(friends.Order(), all.Order());

        // Someone new comes first, and someone who was taken out isn't asked about.
        t.Clear();
        t.Do(t.Session.WatchFor([.. friends.Skip(1), "new"]));
        Assert.Contains("new", Asked());
        Assert.DoesNotContain("n0", Asked());
    }

    [Fact]
    public void A_nick_to_get_back_is_asked_about_each_time()
    {
        var t = new Tester(otherNicks: ["me2"]);
        t.Server(":s 433 * me :in use", ":s 001 me2 :Hi", ":s 376 me2 :End");
        t.Do(t.Session.WatchFor([.. Enumerable.Range(0, 250).Select(i => "n" + i)]));
        for (var i = 0; i < 3; i++)
        {
            t.Clear();
            t.Clock.Advance(TimeSpan.FromMinutes(2));
            t.Do(t.Session.Tick());
            Assert.Contains(t.Sent, l => l.StartsWith("ISON :me ", StringComparison.Ordinal));
        }
    }

    // ---- What is too long.

    [Fact]
    public async Task Tags_and_searches_that_are_too_long_are_refused()
    {
        await using var p = new Pretend(Pretend.Settings() with { Pace = SendPace.None });
        p.Network.Connect();
        var server = await p.Accept();
        await server.Expect("USER");
        const string Caps = "batch message-tags soju.im/search draft/chathistory draft/metadata-2";
        server.Send($":s CAP * LS :{Caps}", $":s CAP * ACK :{Caps}", ":s 001 me :Hi", ":s 376 me :End");
        await p.Next<ReadyEvent>();

        // 4094 bytes of tags, as they are written on the line: a space is two there.
        IrcMessage Tagged(int spaces) => new IrcMessage("TAGMSG", "#a").WithTag("+example/x", new string(' ', spaces));
        await Assert.ThrowsAsync<ArgumentException>(() => p.Network.SendAsync(Tagged(5000)));
        await Assert.ThrowsAsync<ArgumentException>(() => p.Network.SendAsync(Tagged(2042)));
        await p.Network.SendAsync(Tagged(2041));
        await server.Expect("@+example/x=");

        async Task IsRefused(Func<Task> ask) =>
            Assert.Equal("TOO_LONG", (await Assert.ThrowsAsync<RequestFailedException>(() => ask().WaitAsync(TimeSpan.FromSeconds(10), Stop))).Code);
        var many = new string('x', 600);
        await IsRefused(() => p.Network.SearchAsync(many));
        await IsRefused(() => p.Network.SearchAsync(new string('\u00e9', 300)));
        await IsRefused(() => p.Network.SendTagAsync("#" + many, "example/x", "1"));
        await IsRefused(() => p.Network.SetMetadataAsync("*", "example/x", many));
        await IsRefused(() => p.Network.SayAsync("#a", "hi", replyTo: new string('x', 5000)));

        // Nothing of it is left to hold up the next one.
        var searching = p.Network.SearchAsync("short");
        await p.Pass(1);
        Assert.Contains("text=short", await server.Expect("SEARCH"), StringComparison.Ordinal);
        server.Send(":s BATCH +1 soju.im/search", ":s BATCH -1");
        Assert.Empty(await searching.WaitAsync(TimeSpan.FromSeconds(10), Stop));
        Assert.DoesNotContain(server.Transcript, l => l.Contains(many, StringComparison.Ordinal));
    }

    // ---- Files.

    [Theory]
    [InlineData(new byte[] { 5, 0, 0, 0 }, true)]
    [InlineData(new byte[] { 2, 0, 0, 0, 3, 0, 0, 0, 5, 0, 0, 0 }, true)]
    [InlineData(new byte[] { 0, 0, 0, 5 }, true)]
    [InlineData(new byte[] { 0, 0, 0, 0, 0, 0, 0, 5 }, true)]
    [InlineData(new byte[] { 4, 0, 0, 0 }, false)]
    [InlineData(new byte[] { 0, 0, 0, 4 }, false)]
    public async Task One_answer_the_other_way_around_is_enough(byte[] told, bool isEverything)
    {
        var sending = DccConnection.SendAsync(new Answers(told), new MemoryStream(new byte[5]), null, Stop);
        if (isEverything)
        {
            await sending;
        }
        else
        {
            await Assert.ThrowsAsync<IOException>(() => sending);
        }
    }

    /// <summary>Someone who takes a small file, answers, and hangs up.</summary>
    private sealed class Answers(byte[] told) : MemoryStream
    {
        private readonly TaskCompletionSource _isSent = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly MemoryStream _told = new(told);

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            await _isSent.Task.WaitAsync(cancellationToken);
            return await _told.ReadAsync(buffer, cancellationToken);
        }

        public override ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
        {
            _isSent.TrySetResult();
            return ValueTask.CompletedTask;
        }
    }
}
