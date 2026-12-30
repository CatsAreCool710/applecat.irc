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
using System.Net;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Text;
using AppleCat.Irc.Dcc;
using AppleCat.Irc.Net;
using AppleCat.Irc.Protocol;
using AppleCat.Irc.Session;
using AppleCat.Irc.Text;

namespace AppleCat.Irc.Tests;

/// <summary>What looking the whole library over again brought up.</summary>
public sealed class AuditTests
{
    private const string Caps = "batch message-tags server-time labeled-response draft/chathistory";

    private static CancellationToken Stop => TestContext.Current.CancellationToken;

    private static LoginDetails Login(bool optional = false) => new() { Account = "acc", Password = "pw", IsOptional = optional };

    private static SessionEnd End(Tester t) => Assert.IsType<EndEffect>(Assert.Single(t.Others)).Reason;

    private static async Task<PretendConnection> Arrive(Pretend p, string capabilities = Caps, string rules = "CHANTYPES=#")
    {
        var server = await p.Accept();
        await server.Expect("USER");
        server.Send($":s CAP * LS :{capabilities}", $":s CAP * ACK :{capabilities}", ":s 001 me :Hi", $":s 005 me {rules} :ok", ":s 376 me :End");
        await p.Next<ReadyEvent>();
        return server;
    }

    // ---- Logging in.

    [Theory]
    [InlineData(":s 906 * :SASL authentication aborted")]
    [InlineData(":s 904 * :SASL authentication failed: login server is currently disconnected")]
    [InlineData(":s 904 * :SASL authentication timed out")]
    public void Services_that_are_away_say_nothing_about_the_password(string reply)
    {
        var t = new Tester(Login());
        t.Server(":s CAP * LS :sasl=PLAIN", ":s CAP * ACK :sasl", reply);
        Assert.Equal(LoginFailure.Unavailable, t.One<LoginFailedEvent>().Failure);
        Assert.Equal(SessionEnd.LoginUnavailable, End(t));

        t = new Tester(Login(optional: true));
        t.Server(":s CAP * LS :sasl=PLAIN", ":s CAP * ACK :sasl", reply);
        Assert.Contains("CAP END", t.Sent);
    }

    private static string Encode(string text) => "AUTHENTICATE " + Convert.ToBase64String(Encoding.UTF8.GetBytes(text));

    private static string Nonce(Tester t)
    {
        var first = Encoding.UTF8.GetString(Convert.FromBase64String(t.Sent[^1]["AUTHENTICATE ".Length..]));
        return first[(first.IndexOf("r=", StringComparison.Ordinal) + 2)..];
    }

    [Fact]
    public void Goes_on_without_an_optional_login_that_went_wrong()
    {
        var t = new Tester(Login(optional: true));
        t.Server(":s CAP * LS :sasl=SCRAM-SHA-256", ":s CAP * ACK :sasl", "AUTHENTICATE +", Encode("nonsense"));
        Assert.Equal(LoginFailure.ServerNotProven, t.One<LoginFailedEvent>().Failure);
        Assert.Equal(["AUTHENTICATE *", "CAP END"], t.Sent[^2..]);

        t = new Tester(Login(optional: true));
        t.Server(":s CAP * LS :sasl=SCRAM-SHA-256", ":s CAP * ACK :sasl", "AUTHENTICATE +", ":s 903 * :ok");
        Assert.Equal("CAP END", t.Sent[^1]);
    }

    [Fact]
    public void Tries_the_next_method_when_the_server_refuses_inside_the_exchange()
    {
        var t = new Tester(Login());
        t.Server(":s CAP * LS :sasl=SCRAM-SHA-256,PLAIN", ":s CAP * ACK :sasl", "AUTHENTICATE +");
        t.Server(Encode($"r={Nonce(t)}more,s=c2FsdHNhbHQ=,i=4096"), Encode("e=unknown-user"));
        Assert.Equal(["AUTHENTICATE *", "AUTHENTICATE PLAIN"], t.Sent[^2..]);

        // The end of the first one must not end the second.
        t.Server(":s 906 * :aborted", "AUTHENTICATE +", ":s 904 * :failed");
        Assert.Equal(LoginFailure.Refused, t.One<LoginFailedEvent>().Failure);

        t = new Tester(Login());
        t.Server(":s CAP * LS :sasl=SCRAM-SHA-256", ":s CAP * ACK :sasl", "AUTHENTICATE +");
        t.Server(Encode($"r={Nonce(t)}more,s=c2FsdHNhbHQ=,i=4096"), Encode("e=invalid-proof"));
        Assert.Equal(LoginFailure.Refused, t.One<LoginFailedEvent>().Failure);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_login_that_is_never_answered_does_not_hang(bool optional)
    {
        await using var p = new Pretend(new NetworkSettings { Host = "irc.test", Nick = "me", Login = Login(optional) });
        p.Network.Connect();
        var server = await p.Accept();
        await server.Expect("USER");
        server.Send(":s CAP * LS :sasl=PLAIN", ":s CAP * ACK :sasl");
        await server.Expect("AUTHENTICATE PLAIN");
        await p.Pass(25);
        Assert.DoesNotContain("AUTHENTICATE *", server.Received());
        await p.Pass(12);
        if (optional)
        {
            await server.Expect("CAP END");
        }
        else
        {
            var lost = await p.Next<DisconnectedEvent>();
            Assert.Equal(DisconnectReason.LoginUnavailable, lost.Reason);
            Assert.NotNull(lost.RetryIn);
        }
    }

    // ---- The server's password.

    private static NetworkSettings Open(string host = "irc.test") =>
        new() { Host = host, Nick = "me", UseTls = false, Port = 6667, ServerPassword = "secret" };

    [Fact]
    public async Task Holds_the_server_password_until_no_secure_port_is_named()
    {
        await using var p = new Pretend(Open());
        p.Network.Connect();
        var server = await p.Accept();
        await server.Expect("CAP LS");
        await p.Settle();
        Assert.Empty(server.Received());
        server.Send(":s CAP * LS :sts=port=6697");
        var secure = await p.Accept();
        Assert.Equal((6697, true), (secure.Options.Port, secure.Options.UseTls));
        Assert.Equal("PASS secret", await secure.Expect("PASS"));
        Assert.DoesNotContain("PASS secret", server.Received());
    }

    [Fact]
    public async Task A_server_does_not_bring_back_someone_who_quit()
    {
        await using var p = new Pretend(Pretend.Settings() with { UseTls = false, Port = 6667 });
        p.Network.Connect();
        var server = await p.Arrive();
        var leaving = p.Network.DisconnectAsync();
        await server.Expect("QUIT");
        server.Send(":s CAP me NEW :sts=port=6697");
        Assert.Equal(DisconnectReason.Requested, (await p.Next<DisconnectedEvent>()).Reason);
        await p.Settle();
        await leaving;
        Assert.Equal(ConnectionState.Disconnected, p.Network.State);
    }

    [Fact]
    public async Task Channels_that_need_an_account_are_not_kept_without_end()
    {
        var settings = Pretend.Settings() with { Pace = SendPace.None };
        await using var p = new Pretend(settings);
        p.Network.Connect();
        var server = await p.Arrive();
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        for (var i = 0; i < 1500; i++)
        {
            await p.Network.JoinAsync($"#x{i}").WaitAsync(limit.Token);
        }

        await server.Expect("JOIN #x1499");
        var sent = server.Transcript.Count;
        server.Send([.. Enumerable.Range(0, 1500).Select(i => $":s 477 me #x{i} :Log in")]);
        server.Send(":s 900 me me!u@h acc :You are now logged in");
        await p.Next<OwnAccountChangedEvent>();

        // Another automatic join goes at the end of the same queue.
        p.Network.UpdateSettings(settings with { Channels = [new("#last")] });
        await server.Expect("JOIN #last");
        var again = server.Transcript.Skip(sent).Where(l => l.StartsWith("JOIN #x", StringComparison.Ordinal)).SelectMany(l => l[5..].Split(',')).ToList();
        Assert.Equal(1000, again.Count);
        Assert.Contains("#x999", again);
        Assert.DoesNotContain("#x1000", again);
    }

    [Theory]
    [InlineData(":s CAP * LS :batch", 0)]
    [InlineData(":s 421 * CAP :Unknown command", 0)]
    [InlineData("PING :1", 11)]
    public async Task Sends_the_server_password_where_there_is_no_secure_port(string answer, int seconds)
    {
        await using var p = new Pretend(Open());
        p.Network.Connect();
        var server = await p.Accept();
        await server.Expect("CAP LS");
        server.Send(answer);
        await p.Pass(seconds);
        Assert.Equal("PASS secret", await server.Expect("PASS"));
        await server.Expect("NICK me");
        await server.Expect("USER");
    }

    [Fact]
    public async Task Sends_the_server_password_at_once_on_this_computer()
    {
        await using var p = new Pretend(Open("127.0.0.1"));
        p.Network.Connect();
        await (await p.Accept()).Expect("PASS secret");
    }

    // ---- Nicks and accounts.

    [Theory]
    [InlineData(":s 433 me2 cat :in use")]
    [InlineData(":s 400 me2 NICK :You must use your account name as your nickname")]
    [InlineData(":s FAIL NICK NICKNAME_RESERVED cat :Reserved")]
    public void A_nick_that_was_refused_is_not_wanted_later(string refusal)
    {
        var t = new Tester(otherNicks: ["me2"]);
        t.Server(":s 433 * me :in use", ":s 001 me2 :Hi", ":s 376 me2 :End", ":me2!u@h JOIN #a", ":me!x@y JOIN #a", ":cat!x@y JOIN #a");
        t.Do(t.Session.ChangeNick("dog"));
        t.Do(t.Session.ChangeNick("cat"));
        t.Server(":s 433 me2 dog :in use", refusal);
        Assert.Equal("cat", t.Events.OfType<NickRefusedEvent>().Last().Nick);
        t.Clear();
        t.Server(":cat!x@y QUIT :bye");
        Assert.Empty(t.Sent);

        // The one from before is still wanted.
        t.Server(":me!x@y QUIT :bye");
        Assert.Equal(["NICK me"], t.Sent);
    }

    [Fact]
    public void Hears_of_our_own_account_like_anyone_elses()
    {
        var t = Tester.Ready("account-notify extended-join");
        t.Server(":me!u@h JOIN #a acc :Me");
        Assert.Equal("acc", t.One<OwnAccountChangedEvent>().Account);
        t.Server(":me!u@h ACCOUNT *", ":me!u@h ACCOUNT other");
        Assert.Equal(["acc", null, "other"], t.Events.OfType<OwnAccountChangedEvent>().Select(a => a.Account));
    }

    // ---- What we say.

    [Fact]
    public void Our_own_message_to_operators_is_in_the_channel()
    {
        var t = Tester.Ready("", "STATUSMSG=@+");
        t.Server(":me!u@h JOIN #A");
        t.Say("@#a", "hello");
        Assert.Equal(("#A", "@"), (t.One<MessageQueuedEvent>().Conversation, t.One<MessageQueuedEvent>().OnlyFor));
        Assert.Equal(("#A", "@"), (t.One<MessageEvent>().Conversation, t.One<MessageEvent>().OnlyFor));
        t.Server(":s 404 me #a :Cannot send");
        t.One<SendFailedEvent>();
    }

    // ---- Answers.

    [Fact]
    public void An_answer_to_whowas_is_no_whois()
    {
        var t = Tester.Ready();
        t.Server(
            ":s 314 me ann u h * :Ann", ":s 312 me ann s.net :yesterday", ":s 330 me ann acc :was logged in as", ":s 369 me ann :End",
            ":s 301 me ann :lunch");
        Assert.Equal(["314", "312", "330", "369"], t.Events.OfType<ServerReplyEvent>().Select(r => r.Code));
        Assert.Equal("lunch", t.One<AwayReplyEvent>().Reason);
        t.Server(":s 311 me ann u h * :Ann", ":s 312 me ann s.net :here", ":s 301 me ann :lunch", ":s 318 me ann :End");
        Assert.Equal(("s.net", "lunch"), (t.One<WhoisEvent>().Server, t.One<WhoisEvent>().AwayReason));
    }

    [Fact]
    public void Says_who_sent_a_wallops()
    {
        var t = Tester.Ready();
        t.Server(":oper!o@h WALLOPS :Restarting soon", ":s.net GLOBOPS");
        var told = t.Events.OfType<ServerReplyEvent>().ToList();
        Assert.Equal(("WALLOPS", "oper", "Restarting soon"), (told[0].Code, told[0].Source!.Name, told[0].Text));
        Assert.Empty(told[0].Context);
    }

    [Fact]
    public void A_list_of_names_without_us_does_not_take_us_out()
    {
        var t = Tester.Ready();
        t.Server(":me!u@h JOIN #a", ":bob!u@h JOIN #a", ":s 353 me = #a :ann", ":s 366 me #a :End");
        Assert.Equal(["ann", "me"], t.Session.Snapshot("#a")!.Members.Select(m => m.User.Nick).Order());
    }

    [Theory]
    [InlineData("448")]
    [InlineData("500")]
    [InlineData("524")]
    public void More_ways_to_be_kept_out(string code)
    {
        var t = Tester.Ready();
        t.Server($":s {code} me #a :No");
        Assert.Equal((code, "#a"), (t.One<JoinFailedEvent>().Code, t.One<JoinFailedEvent>().Channel));
    }

    [Fact]
    public void Says_where_a_channel_sent_us()
    {
        var t = Tester.Ready();
        t.Server(":s 470 me #a ##a :Forwarding to another channel");
        Assert.Equal(("#a", "##a"), (t.One<ChannelForwardedEvent>().Channel, t.One<ChannelForwardedEvent>().To));
        Assert.Empty(t.Events.OfType<JoinFailedEvent>());
    }

    [Fact]
    public void Marks_those_who_come_back_after_a_split()
    {
        var t = Tester.Ready("batch");
        t.Server(
            ":me!u@h JOIN #a", ":s BATCH +1 netjoin a.net b.net", "@batch=1 :ann!u@h JOIN #a", ":s BATCH -1", ":bob!u@h JOIN #a");
        Assert.Equal([false, true, false], t.Events.OfType<JoinedEvent>().Select(j => j.IsNetjoin));
    }

    [Fact]
    public void Asks_about_those_the_server_has_no_room_to_watch()
    {
        var t = Tester.Ready("", "MONITOR=5");
        t.Do(t.Session.WatchFor(["ann", "bob", "cat"]));
        t.Clear();
        t.Server(":s 734 me 5 bob,cat :Monitor list is full.");
        Assert.Equal(["ISON :bob cat"], t.Sent);
        t.Server(":s 303 me :bob");
        Assert.Equal([("bob", true), ("cat", false)], t.Events.OfType<PresenceEvent>().Select(p => (p.Nick, p.IsOnline)));
        t.Clear();
        t.Clock.Advance(TimeSpan.FromMinutes(2));
        t.Do(t.Session.Tick());

        // Bob is there, and only asking tells whether they are away.
        Assert.Equal(["ISON :bob cat", "WHOIS bob"], t.Sent);
        Assert.Empty(t.Events);

        // One that the user asked for themself is theirs to hear of.
        t.Server(":s 734 me 5 dog :Monitor list is full.");
        t.One<ServerReplyEvent>();

        t = Tester.Ready("", "WATCH=5");
        t.Do(t.Session.WatchFor(["ann"]));
        t.Server(":s 512 me ann :Maximum size for WATCH-list is 5 entries");
        Assert.Equal("ISON ann", t.Sent[^1]);
    }

    [Fact]
    public void Friends_are_asked_about_where_the_server_does_not_tell_who_is_away()
    {
        var t = Tester.Ready("", "MONITOR=50");
        t.Do(t.Session.WatchFor(["ann", "bob"]));
        t.Server(":s 730 me :ann!u@h,bob!u@h");
        t.Clear();
        t.Do(t.Session.Tick());
        t.Do(t.Session.Tick());
        Assert.Equal(["WHOIS ann"], t.Sent);

        // Away before we asked, which is no news. Nothing of the answer itself is told.
        t.Server(":s 311 me ann u h * :Ann", ":s 301 me ann :lunch", ":s 399 me ann :something odd", ":s 318 me ann :End");
        var first = Assert.IsType<UserChangedEvent>(Assert.Single(t.Events, e => e is not PresenceEvent));
        Assert.Equal(("lunch", false), (first.After.Away!.Reason, first.After.Away.IsExact));
        t.Clear();
        t.Do(t.Session.Tick());
        Assert.Equal(["WHOIS bob"], t.Sent);
        t.Server(":s 401 me bob :No such nick", ":s 318 me bob :End");
        Assert.Empty(t.Events);

        // Five minutes later one is back, and then away again.
        t.Clear();
        t.Clock.Advance(TimeSpan.FromMinutes(4));
        t.Do(t.Session.Tick());
        Assert.Empty(t.Sent);
        t.Clock.Advance(TimeSpan.FromMinutes(1));
        t.Do(t.Session.Tick());
        t.Server(":s 311 me ann u h * :Ann", ":s 318 me ann :End");
        Assert.Null(Assert.Single(t.Events.OfType<UserChangedEvent>()).After.Away);

        // What the user asks for is told.
        t.Clear();
        t.Server(":s 311 me ann u h * :Ann", ":s 318 me ann :End");
        t.One<WhoisEvent>();
    }

    [Theory]
    [InlineData("extended-monitor away-notify", true)]
    [InlineData("draft/extended-monitor away-notify", true)]
    [InlineData("extended-monitor", false)]
    public void Friends_are_not_asked_about_where_the_server_tells(string capabilities, bool tells)
    {
        var t = Tester.Ready(capabilities, "MONITOR=50");
        t.Do(t.Session.WatchFor(["ann"]));
        t.Server(":s 730 me :ann!u@h");
        t.Clear();
        t.Do(t.Session.Tick());
        Assert.Equal(tells ? [] : ["WHOIS ann"], t.Sent);
    }

    [Fact]
    public void All_of_that_is_asked_through_ZNC_too()
    {
        var t = Tester.Ready("znc.in/self-message away-notify", "MONITOR=50 WHOX");
        t.Do(t.Session.WatchFor(["bob"]));
        t.Server(":s 730 me :bob!u@h", ":me!u@h JOIN #a", ":s 353 me = #a :me ann", ":s 366 me #a :End", ":cat!u@h JOIN #a");
        t.Do(t.Session.Tick());
        Assert.Contains("WHO #a %tcuhnfar,717", t.Sent);
        Assert.Contains("WHO cat %tna,718", t.Sent);
        Assert.Contains("WHOIS bob", t.Sent);
    }

    [Fact]
    public void The_account_of_someone_who_joins_is_looked_up()
    {
        var t = Tester.Ready("", "WHOX");
        t.Server(":me!u@h JOIN #a", ":s 353 me = #a :me", ":s 366 me #a :End");
        t.Clear();
        t.Server(":ann!u@h JOIN #a");
        Assert.Equal(["WHO ann %tna,718"], t.Sent);
        t.Clear();
        t.Server(":s 354 me 718 ann annie", ":s 315 me ann :End");
        var changed = t.One<UserChangedEvent>();
        Assert.Equal((null, "annie", true), (changed.Before.Account, changed.After.Account, changed.IsLookedUp));
        Assert.DoesNotContain(t.Events, e => e is ServerReplyEvent);

        // Not for more than ten at once, and not where the server says it.
        t.Clear();
        t.Server([.. Enumerable.Range(0, 15).Select(i => $":n{i}!u@h JOIN #a")]);
        Assert.Equal(10, t.Sent.Count(l => l.StartsWith("WHO ", StringComparison.Ordinal)));
        t = Tester.Ready("extended-join", "WHOX");
        t.Server(":me!u@h JOIN #a * :Me", ":s 366 me #a :End");
        t.Clear();
        t.Server(":ann!u@h JOIN #a annie :Ann");
        Assert.Empty(t.Sent);
    }

    [Fact]
    public void Asks_again_for_facts_when_the_server_is_less_busy()
    {
        var t = Tester.Ready("batch draft/metadata-2");
        t.Server(":s 774 me #big 4", ":s 774 me #other");
        t.Do(t.Session.Tick());
        Assert.Empty(t.Sent);
        t.Clock.Advance(TimeSpan.FromSeconds(5));
        t.Do(t.Session.Tick());
        Assert.Equal(["METADATA #big SYNC"], t.Sent);
        t.Clock.Advance(TimeSpan.FromSeconds(6));
        t.Do(t.Session.Tick());
        t.Do(t.Session.Tick());
        Assert.Equal(["METADATA #big SYNC", "METADATA #other SYNC"], t.Sent);
    }

    // ---- History.

    [Fact]
    public void A_late_answer_is_not_the_next_ones()
    {
        var t = Tester.Ready(Caps);
        t.Do(t.Session.AskHistory("#a", HistoryRange.Latest, null, 10).Effects);
        t.Clock.Advance(TimeSpan.FromSeconds(61));
        t.Do(t.Session.Tick());
        t.Clear();
        t.Do(t.Session.AskHistory("#a", HistoryRange.Latest, null, 20).Effects);
        Assert.Equal("@label=q2 CHATHISTORY LATEST #a * 20", Assert.Single(t.Sent));
        t.Server("@label=q1 :s BATCH +1 chathistory #a", ":s BATCH -1", "@label=q1 :s FAIL CHATHISTORY MESSAGE_ERROR #a :No");
        Assert.Empty(t.Others);
        t.Server(
            "@label=q2 :s BATCH +2 labeled-response", "@batch=2 :s BATCH +3 chathistory #a",
            "@batch=3;time=2026-12-25T10:00:00.000Z :ann!u@h PRIVMSG #a :old", "@batch=2 :s BATCH -3", ":s BATCH -2");
        var answer = Assert.IsType<AnswerEffect>(Assert.Single(t.Others));
        Assert.Equal((2, "old", false), (answer.Id, Assert.IsType<MessageEvent>(Assert.Single(answer.Events)).Text, answer.IsEnd));
    }

    private static string Old(string time, string text) => $"@batch=1;time=2026-12-25T{time}Z :ann!u@h PRIVMSG #a :{text}";

    private static async Task<HistoryPage> Before(string time, params string[][] pages)
    {
        await using var p = new Pretend();
        p.Network.Connect();
        var server = await Arrive(p);
        var point = new HistoryPoint(DateTimeOffset.Parse($"2026-12-25T{time}Z", System.Globalization.CultureInfo.InvariantCulture));
        var asked = p.Network.GetHistoryAsync("#a", HistoryRange.Before, point, 10);
        foreach (var page in pages)
        {
            Assert.EndsWith($"timestamp=2026-12-25T{page[0]}Z 10", await server.Expect("CHATHISTORY BEFORE #a"));
            server.Send([$"@label={server.LastLabel} :s BATCH +1 chathistory #a", .. page[1..], ":s BATCH -1"]);
        }

        var found = await asked.WaitAsync(TimeSpan.FromSeconds(5), Stop);
        Assert.Empty(server.Received());
        return found;
    }

    private static string[] Texts(HistoryPage page) => [.. page.Events.OfType<MessageEvent>().Select(m => m.Text)];

    [Fact]
    public async Task History_before_a_time_loses_nothing_of_that_second()
    {
        // This server keeps whole seconds, so the line from the same second may be an earlier one.
        var page = await Before("10:00:05.000", ["10:00:06.000", Old("10:00:04.000", "a"), Old("10:00:05.000", "b")]);
        Assert.Equal(["a", "b"], Texts(page));
        Assert.False(page.IsEnd);

        page = await Before("10:00:05.250", ["10:00:06.000", Old("10:00:05.100", "a"), Old("10:00:05.250", "b"), Old("10:00:05.900", "c")]);
        Assert.Equal(["a"], Texts(page));
    }

    [Fact]
    public async Task History_before_a_time_comes_to_an_end()
    {
        // Nothing gets older, so asking again from the oldest would never stop.
        var same = Old("10:00:05.000", "b");
        var page = await Before("10:00:05.000", ["10:00:06.000", same], ["10:00:05.000"]);
        Assert.Equal((1, true), (page.Events.Length, page.IsEnd));

        // Unless that second was only too full for one page.
        page = await Before("10:00:05.250", ["10:00:06.000", Old("10:00:05.900", "c")], ["10:00:05.250", Old("10:00:03.000", "a")]);
        Assert.Equal(["a"], Texts(page));
        Assert.False(page.IsEnd);
    }

    // ---- Channels and keys.

    [Fact]
    public void Tells_of_a_channels_key()
    {
        var t = Tester.Ready();
        t.Server(
            ":me!u@h JOIN #a", ":s 324 me #a +ntk *", ":s 324 me #a +kl 5", ":s 324 me #a +nk one", ":s 324 me #a +nk one",
            ":ann!u@h MODE #a +ok bob two", ":ann!u@h MODE #a -k two", ":s 324 me #other +k three");
        Assert.Equal(["one", "two", null], t.Events.OfType<ChannelKeyChangedEvent>().Select(k => k.Key));
    }

    [Fact]
    public async Task Comes_back_with_the_new_key()
    {
        await using var p = new Pretend(new NetworkSettings { Host = "irc.test", Nick = "me", Channels = [new("#a", "one")] });
        p.Network.Connect();
        var server = await p.Arrive();
        await server.Expect("JOIN #a one");
        server.Send(":me!u@h JOIN #a", ":ann!u@h MODE #a -k one", ":ann!u@h MODE #a +k two");
        await p.Next<ChannelKeyChangedEvent>(k => k.Key == "two");
        server.Hang();
        await p.AcceptLater().ContinueWith(async c =>
        {
            var again = await c;
            await again.Expect("USER");
            again.Send(":s CAP * LS :", ":s 001 me :Hi", ":s 376 me :End");
            Assert.Equal("JOIN #a two", await again.Expect("JOIN"));
        }, Stop, TaskContinuationOptions.None, TaskScheduler.Default).Unwrap();
    }

    [Fact]
    public async Task Tries_once_more_after_logging_in()
    {
        await using var p = new Pretend(Pretend.Settings("#a", "#b"));
        p.Network.Connect();
        var server = await p.Arrive();
        await server.Expect("JOIN #a,#b");
        server.Send(":s 477 me #a :You need to be identified", ":me!u@h JOIN #b", ":s 900 me me!u@h acc :You are now logged in");
        Assert.Equal("JOIN #a", await server.Expect("JOIN"));
        server.Send(":s 477 me #a :You need to be identified", ":s 901 me me!u@h :Out", ":s 900 me me!u@h acc :In");
        await p.Next<OwnAccountChangedEvent>(a => a.Account is null);
        await p.Next<OwnAccountChangedEvent>();
        await p.Settle();
        Assert.Empty(server.Received());
    }

    // ---- soju.

    [Fact]
    public async Task Tells_older_sojus_what_was_read()
    {
        await using var p = new Pretend();
        p.Network.Connect();
        var server = await Arrive(p, "soju.im/read");
        p.Network.MarkRead("#a", new DateTimeOffset(2026, 12, 25, 10, 0, 0, TimeSpan.Zero));
        await p.Pass(6);
        Assert.Equal("READ #a timestamp=2026-12-25T10:00:00.000Z", await server.Expect("READ"));
        await p.Network.AskReadMarkerAsync("ann");
        Assert.Equal("READ ann", await server.Expect("READ"));
        server.Send(":s READ ann timestamp=2026-12-25T10:00:00.000Z");
        Assert.Equal(10, (await p.Next<ReadMarkerEvent>()).ReadUpTo!.Value.Hour);

        var both = new Tester();
        both.Server(":s CAP * LS :draft/read-marker soju.im/read");
        Assert.DoesNotContain(both.Sent, l => l.Contains("soju.im/read", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Has_soju_take_a_certificate_as_a_login()
    {
        await using var p = new Pretend();
        p.Network.Connect();
        var server = await Arrive(p, "batch soju.im/client-cert");
        var pinning = p.Network.PinCertificateAsync("My PC");
        Assert.Equal("CLIENTCERT CREATE :My PC", await server.Expect("CLIENTCERT"));
        server.Send(":s CLIENTCERT CREATE");
        await pinning.WaitAsync(TimeSpan.FromSeconds(5), Stop);
        await p.Next<CertificatePinnedEvent>();

        var listing = p.Network.ListPinnedCertificatesAsync();
        await server.Expect("CLIENTCERT LIST");
        server.Send(
            ":s BATCH +1 soju.im/client-cert", @"@batch=1 :s CLIENTCERT LIST ABCD name=My\sPC time=2026-12-25T10:00:00.000Z ip=127.0.0.1",
            "@batch=1 :s CLIENTCERT LIST EF01", ":s BATCH -1");
        Assert.Equal(
            [new PinnedCertificate("ABCD", "My PC", new DateTimeOffset(2026, 12, 25, 10, 0, 0, TimeSpan.Zero), "127.0.0.1"), new("EF01", null, null, null)],
            await listing.WaitAsync(TimeSpan.FromSeconds(5), Stop));

        var dropping = p.Network.UnpinCertificateAsync("ABCD");
        await server.Expect("CLIENTCERT DELETE ABCD");
        server.Send(":s CLIENTCERT DELETE ABCD");
        await dropping.WaitAsync(TimeSpan.FromSeconds(5), Stop);
        Assert.Equal("ABCD", (await p.Next<CertificateUnpinnedEvent>()).Fingerprint);

        pinning = p.Network.PinCertificateAsync("My PC");
        await server.Expect("CLIENTCERT CREATE");
        server.Send(":s FAIL CLIENTCERT NOCERT CREATE :There is no certificate");
        Assert.Equal("NOCERT", (await Assert.ThrowsAsync<RequestFailedException>(() => pinning)).Code);
    }

    // ---- Servers that mean harm.

    [Fact]
    public void Batches_inside_batches_have_a_limit()
    {
        var t = Tester.Ready("batch");
        t.Server(":me!u@h JOIN #a", ":s BATCH +0 x");
        for (var i = 1; i < 100_000; i++)
        {
            t.Server($"@batch={i - 1} :s BATCH +{i} x");
        }

        t.Server("@batch=99999 :ann!u@h PRIVMSG #a :deep", ":s BATCH -0");
        Assert.Equal("deep", t.One<MessageEvent>().Text);
    }

    [Fact]
    public void Batches_that_never_end_are_let_go_of()
    {
        var t = Tester.Ready("batch");
        t.Server(":me!u@h JOIN #a");
        for (var i = 0; i < 1000; i++)
        {
            t.Server($":s BATCH +{i} x", $"@batch={i} :ann!u@h PRIVMSG #a :{i}");
        }

        // The oldest had to make room, and nothing in them was lost.
        Assert.Equal(Enumerable.Range(0, 800).Select(i => i.ToString(System.Globalization.CultureInfo.InvariantCulture)), t.Events.OfType<MessageEvent>().Select(m => m.Text));
        t.Clock.Advance(TimeSpan.FromSeconds(31));
        t.Do(t.Session.Tick());
        Assert.Equal(1000, t.Events.OfType<MessageEvent>().Count());

        // The same name twice loses nothing either.
        t.Clear();
        t.Server(":s BATCH +same x", "@batch=same :ann!u@h PRIVMSG #a :one", ":s BATCH +same x", "@batch=same :ann!u@h PRIVMSG #a :two", ":s BATCH -same");
        Assert.Equal(["one", "two"], t.Events.OfType<MessageEvent>().Select(m => m.Text));
    }

    [Fact]
    public void Gathered_lists_have_a_limit()
    {
        var t = Tester.Ready();
        for (var i = 0; i < 30_000; i++)
        {
            t.Server(":s 372 me :line", $":s 367 me #a mask{i}", $":s 367 me #{i} mask", $":s 311 me nick{i} u h * :x");
        }

        t.Server(":s 376 me :End", ":s 368 me #a :End");
        Assert.Equal(5000, t.One<MessageOfTheDayEvent>().Lines.Length);
        Assert.InRange(t.One<ChannelListEvent>().Entries.Length, 0, 20_000);
    }

    /// <summary>Only for what would never come. A slow computer may take its time.</summary>
    private static readonly TimeSpan NeverWithin = TimeSpan.FromMinutes(5);

    [Fact]
    public async Task A_flood_has_to_wait_for_whoever_reads()
    {
        await using var p = new Pretend();
        p.Network.Connect();
        var server = await p.Arrive();
        const int Lines = 60_000;
        server.Send([.. Enumerable.Range(0, Lines).Select(i => $":ann!u@h PRIVMSG me :{i}")]);

        // Until it holds the rest back, and leaves it with the server. From then on it takes nothing
        // more, as nobody reads, but some of what it took may still be on its way to the events.
        using (var never = CancellationTokenSource.CreateLinkedTokenSource(Stop))
        {
            never.CancelAfter(NeverWithin);
            while (!p.Network.IsHeldBack)
            {
                await Task.Delay(10, never.Token);
            }
        }

        var left = server.Unread;
        Assert.InRange(left, 5000, 10_000);
        await p.Settle();
        Assert.Equal(left, server.Unread);
        Assert.InRange(p.Network.Events.Count, 50_000, 53_000);

        // Waiting is no reason to think that the server is gone.
        await p.Pass(200);
        Assert.Equal(ConnectionState.Connected, p.Network.State);
        await p.Next<MessageEvent>(m => m.Text == "59999", NeverWithin);
        Assert.Equal(Lines, p.Seen.OfType<MessageEvent>().Count());
    }

    [Fact]
    public async Task Closing_during_a_flood_does_not_hang()
    {
        var p = new Pretend();
        p.Network.Connect();
        var server = await p.Arrive();
        server.Send([.. Enumerable.Range(0, 60_000).Select(i => $":ann!u@h PRIVMSG me :{i}")]);

        // Some of it has arrived, and nobody reads it, so the flood is still going on.
        await p.Next<MessageEvent>(within: NeverWithin);
        Assert.NotEqual(0, server.Unread);
        await p.DisposeAsync().AsTask().WaitAsync(NeverWithin, Stop);
    }

    [Fact]
    public async Task Any_end_of_the_connection_is_noticed()
    {
        await using var p = new Pretend();
        p.Network.Connect();
        var server = await p.Arrive();
        server.Break(new AuthenticationException("The certificate was taken back."));
        var lost = await p.Next<DisconnectedEvent>();
        Assert.Equal((DisconnectReason.Lost, "The certificate was taken back."), (lost.Reason, lost.Detail));
        Assert.NotNull(lost.RetryIn);
    }

    [Fact]
    public async Task A_command_on_connecting_that_cannot_be_sent_does_not_end_the_connection()
    {
        await using var p = new Pretend(Pretend.Settings("#a") with { CommandsOnConnect = ["#cats", "PRIVMSG bob :hi"] });
        p.Network.Connect();
        var server = await p.Arrive();
        await p.Next<LineSkippedEvent>(e => e.Command == "#cats");
        await server.Expect("PRIVMSG bob hi");
        await server.Expect("JOIN #a");
        server.Send(":ann!u@h PRIVMSG me :still here");
        await p.Next<MessageEvent>(m => m.Text == "still here");
        Assert.DoesNotContain(p.Seen, e => e is DisconnectedEvent);
    }

    [Fact]
    public async Task Odd_names_are_left_out_and_not_sent()
    {
        await using var p = new Pretend();
        p.Network.MarkRead("two words", DateTimeOffset.UtcNow);
        p.Network.MarkRead("", DateTimeOffset.UtcNow);
        p.Network.WatchFor(["a,b", "", ":x", "ann"]);
        p.Network.Connect();
        var server = await p.Arrive("soju.im/read");
        await server.Expect("ISON ann");
        await p.Network.SendAsync(new IrcMessage("TIME"));
        await server.Expect("TIME");
        Assert.DoesNotContain(p.Seen, e => e is DisconnectedEvent);
    }

    [Fact]
    public async Task Comes_back_with_the_nick_that_the_user_took()
    {
        await using var p = new Pretend();
        p.Network.Connect();
        var server = await p.Arrive();
        await p.Network.ChangeNickAsync("ann");
        await server.Expect("NICK ann");
        server.Send(":me!u@h NICK ann");
        await p.Next<NickChangedEvent>();
        server.Hang();
        server = await p.AcceptLater();
        await server.Expect("NICK ann");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Changing_the_port_keeps_channels_but_new_ones_wait_for_the_new_port(bool duringGreeting)
    {
        var settings = Pretend.Settings("#saved") with { Pace = SendPace.None };
        await using var p = new Pretend(settings);
        p.Network.Connect();
        var server = await p.Arrive();
        await server.Expect("JOIN #saved");
        await p.Network.JoinAsync("#mine");
        await server.Expect("JOIN #mine");
        server.Send(":me!u@h JOIN #mine");
        await p.Next<JoinedEvent>();
        if (duringGreeting)
        {
            server.Hang();
            await p.Next<DisconnectedEvent>();
            await p.Pass(7);
            server = await p.Accept();
            await server.Expect("USER");
        }

        p.Network.UpdateSettings(settings with { Port = 7000, Channels = [new("#saved"), new("#new")] });
        if (duringGreeting)
        {
            server.Send(":s CAP * LS :", ":s 001 me :Welcome", ":s 376 me :End");
            Assert.Equal("JOIN #saved,#mine", await server.Expect("JOIN"));
        }

        await p.Network.SendAsync(new IrcMessage("TIME"));
        await server.Expect("TIME");
        Assert.DoesNotContain(server.Transcript, l => l.Contains("#new", StringComparison.Ordinal));

        server.Hang();
        var lost = await p.Next<DisconnectedEvent>();
        await p.Pass(lost.RetryIn!.Value.TotalSeconds + 1);
        server = await p.Arrive();
        Assert.Equal(7000, server.Options.Port);
        Assert.Equal("JOIN #saved,#mine,#new", await server.Expect("JOIN"));
    }

    [Fact]
    public async Task What_was_meant_for_another_server_does_not_go_to_this_one()
    {
        await using var p = new Pretend(Pretend.Settings("#a"));
        p.Network.Connect();
        var server = await p.Accept();
        await server.Expect("USER");
        p.Network.UpdateSettings(Pretend.Settings("#a", "#secret") with { Host = "other.test", CommandsOnConnect = ["PRIVMSG NickServ :IDENTIFY hunter2"] });
        server.Send(":s CAP * LS :", ":s 001 me :Welcome me!u@h", ":s 005 me CHANTYPES=# :ok", ":s 376 me :End");
        Assert.Equal("JOIN #a", await server.Expect("JOIN"));
        await p.Network.SendAsync(new IrcMessage("TIME"));
        await server.Expect("TIME");
        Assert.DoesNotContain(server.Transcript, l => l.Contains("hunter2", StringComparison.Ordinal) || l.Contains("#secret", StringComparison.Ordinal));

        // The other one gets them.
        server.Hang();
        var other = await p.AcceptLater();
        Assert.Equal("other.test", other.Options.Host);
        await other.Expect("USER");
        other.Send(":s CAP * LS :", ":s 001 me :Welcome me!u@h", ":s 005 me CHANTYPES=# :ok", ":s 376 me :End");
        Assert.Contains("hunter2", await other.Expect("PRIVMSG NickServ"), StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_server_that_talks_but_never_answers_is_given_up()
    {
        await using var p = new Pretend();
        p.Network.Connect();
        var server = await p.Arrive();
        for (var i = 0; i < 40; i++)
        {
            p.Clock.Advance(TimeSpan.FromSeconds(20));
            server.Send(":s NOTICE me :still here");
            await p.Settle();
            if (p.Network.State != ConnectionState.Connected)
            {
                break;
            }
        }

        Assert.Equal(DisconnectReason.TimedOut, (await p.Next<DisconnectedEvent>()).Reason);
    }

    [Fact]
    public async Task Goes_past_a_second_that_fills_a_page()
    {
        await using var p = new Pretend();
        p.Network.Connect();
        var server = await p.Arrive("batch server-time message-tags draft/chathistory");
        await server.Expect("CAP REQ");
        server.Send(":s CAP me ACK :batch server-time message-tags draft/chathistory");
        await p.Settle();
        var asked = p.Network.GetHistoryAsync("#a", HistoryRange.After, new HistoryPoint(new DateTimeOffset(2026, 12, 26, 11, 0, 5, 500, TimeSpan.Zero)), 2);
        foreach (var (from, time) in new[] { ("11:00:04.999", "11:00:05.100"), ("11:00:05.500", "11:00:05.000"), ("11:00:05.999", "11:00:06.000") })
        {
            Assert.Equal($"CHATHISTORY AFTER #a timestamp=2026-12-26T{from}Z 2", await server.Expect("CHATHISTORY"));
            server.Send(":s BATCH +1 chathistory #a", $"@batch=1;time=2026-12-26T{time}Z;msgid=a{time} :ann!u@h PRIVMSG #a :one",
                $"@batch=1;time=2026-12-26T{time}Z;msgid=b{time} :ann!u@h PRIVMSG #a :two", ":s BATCH -1");
        }

        var page = await asked;
        Assert.False(page.IsEnd);
        Assert.Equal(6, page.Events[^1].Time.Second);
    }

    [Theory]
    [InlineData("0001-01-01T00:00:00.000Z", false)]
    [InlineData("9999-12-31T23:59:59.999Z", false)]
    [InlineData("2020-01-01T00:00:00.000Z", true)]
    public void A_time_that_cannot_be_is_not_believed(string time, bool isBelieved)
    {
        var t = Tester.Ready("server-time message-tags");
        t.Server($"@time={time} :ann!u@h PRIVMSG me :hello");
        Assert.Equal(isBelieved, t.One<MessageEvent>().Time.Year == 2020);
    }

    [Fact]
    public void A_bouncer_that_is_slow_with_a_long_paste_has_not_lost_it()
    {
        var t = Tester.Ready("echo-message soju.im/bouncer-networks", "SOJU.IM/SAFERATE");
        t.Say("#a", "one");
        t.Say("#a", "two");
        t.Clock.Advance(TimeSpan.FromSeconds(50));
        t.Server(":me!u@h PRIVMSG #a :one");
        t.Clock.Advance(TimeSpan.FromSeconds(50));
        t.Do(t.Session.Tick());
        Assert.Empty(t.Events.OfType<SendFailedEvent>());
        t.Clock.Advance(TimeSpan.FromSeconds(50));
        t.Do(t.Session.Tick());
        Assert.Equal("two", t.One<SendFailedEvent>().Text);
    }

    [Fact]
    public void Takes_only_what_it_asked_for_and_only_so_much()
    {
        var t = new Tester();
        t.Server(":s CAP * LS :server-time odd/thing", ":s CAP * ACK :server-time odd/thing", ":s 001 me :Hi");
        Assert.True(t.Session.Has("server-time"));
        Assert.False(t.Session.Has("odd/thing"));
        for (var i = 0; i < 200; i++)
        {
            t.Server($":s 005 me {string.Join(' ', Enumerable.Range(i * 12, 12).Select(n => $"T{n}=x"))} :ok");
        }

        Assert.True(t.Session.Rules.Tokens.Count <= 1000);
    }

    [Fact]
    public void A_line_from_the_future_does_not_make_the_rest_old()
    {
        var t = Tester.Ready("server-time");
        t.Server("@time=9999-12-31T23:59:59.999Z :ann!u@h PRIVMSG #a :late", "@time=2030-01-01T00:00:00Z :ann!u@h PRIVMSG #a :later",
            "@time=2026-12-26T12:00:00Z :ann!u@h PRIVMSG #a :now", "@time=9999-12-31T23:59:59.999Z :s PONG s x");
        t.Clock.Advance(TimeSpan.FromMinutes(5));
        t.Do(t.Session.Tick());
        t.Server("@time=2026-12-26T12:05:00Z :ann!u@h PRIVMSG #a :still");
        Assert.All(t.Events.OfType<MessageEvent>(), m => Assert.False(m.IsHistory));
        Assert.All(t.Events.OfType<MessageEvent>(), m => Assert.Equal(2026, m.Time.Year));
    }

    [Fact]
    public void Friends_past_the_servers_limit_are_asked_about()
    {
        var t = Tester.Ready("", "MONITOR=2");
        t.Do(t.Session.WatchFor(["ann", "bob", "cat", "dan"]));
        Assert.Equal(["MONITOR + ann,bob", "ISON :cat dan"], t.Sent);
        t.Server(":s 303 me :dan");
        Assert.Contains(t.Events.OfType<PresenceEvent>(), e => e is { Nick: "dan", IsOnline: true });
        t.Clear();
        t.Do(t.Session.WatchFor(["bob", "cat", "eve"]));
        Assert.Equal(["MONITOR - ann,dan", "MONITOR + eve"], t.Sent);
    }

    [Fact]
    public void Knows_since_when_someone_is_away()
    {
        var t = Tester.Ready("away-notify", "WHOX");
        t.Server(":me!u@h JOIN #a", ":s 353 me = #a :me ann bob", ":s 366 me #a :End",
            ":s 354 me 717 #a u h ann G 0 :Ann", ":s 354 me 717 #a u h bob H 0 :Bob", ":s 315 me #a :End");
        UserInfo Info(string nick) => t.Session.Snapshot("#a")!.Members.Single(m => m.User.Nick == nick).User;
        var start = t.Clock.GetUtcNow();
        Assert.Equal(new AwayInfo(null, start, IsExact: false), Info("ann").Away);
        Assert.Null(Info("bob").Away);

        t.Clock.Advance(TimeSpan.FromMinutes(10));
        t.Server(":bob!u@h AWAY :Lunch");
        t.Clock.Advance(TimeSpan.FromMinutes(5));
        t.Server(":bob!u@h AWAY :Long lunch", ":s 301 me ann :Bed");
        Assert.Equal(new AwayInfo("Long lunch", start.AddMinutes(10), IsExact: true), Info("bob").Away);
        Assert.Equal(new AwayInfo("Bed", start, IsExact: false), t.One<AwayReplyEvent>().Away);
        Assert.Equal("Bed", Info("ann").Away!.Reason);
        t.Server(":s 311 me bob u h * :Bob", ":s 301 me bob :Long lunch", ":s 318 me bob :End");
        Assert.Equal(start.AddMinutes(10), t.One<WhoisEvent>().User.Away!.Since);

        t.Clear();
        t.Server(":bob!u@h AWAY");
        var back = t.One<UserChangedEvent>();
        Assert.Equal(start.AddMinutes(10), back.Before.Away!.Since);
        Assert.Null(back.After.Away);

        // Those who come in away have been so for longer.
        t.Server(":cat!u@h JOIN #a", ":cat!u@h AWAY :Out");
        Assert.False(Info("cat").Away!.IsExact);
    }

    // ---- Direct connections.

    [Fact]
    public async Task Only_the_one_we_wait_for_gets_in()
    {
        Assert.SkipWhen(OperatingSystem.IsMacOS(), "Macs have only one address of their own.");
        using var listener = DccListener.Open(0, 0);
        var expected = IPAddress.Parse("127.0.0.2");
        var accepting = listener.AcceptAsync(expected.MapToIPv6(), Stop);
        using var stranger = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        await stranger.ConnectAsync(IPAddress.Loopback, listener.Port, Stop);
        Assert.Equal(0, await Receive(stranger));
        Assert.False(accepting.IsCompleted);
        using var friend = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        friend.Bind(new IPEndPoint(expected, 0));
        await friend.ConnectAsync(IPAddress.Loopback, listener.Port, Stop);
        await using var connection = await accepting.WaitAsync(TimeSpan.FromSeconds(5), Stop);
        await connection.WriteAsync((byte[])[1], Stop);
        Assert.Equal(1, await Receive(friend));

        static async Task<int> Receive(Socket socket)
        {
            try
            {
                return await socket.ReceiveAsync(new byte[1], Stop);
            }
            catch (SocketException)
            {
                return 0;
            }
        }
    }

    // ---- What programs can use.

    [Theory]
    [InlineData("MODE #a +k hunter2")]
    [InlineData("@label=1 MODE #a +ok ann hunter2")]
    [InlineData("MODE #a +o ann +k hunter2")]
    [InlineData("MODE #a -k :hunter2")]
    [InlineData(":s 324 me #a +ntk hunter2")]
    [InlineData(":ann!u@h MODE #a +k hunter2")]
    [InlineData("VHOST ann hunter2")]
    [InlineData("AUTH ann hunter2")]
    [InlineData("auth ann:hunter2")]
    [InlineData("OPERSERV LOGIN hunter2")]
    [InlineData("PRIVMSG NickServ,bob :identify hunter2")]
    [InlineData("PRIVMSG bob,NickServ :identify hunter2")]
    [InlineData("privmsg bob,Q@CServe.quakenet.org,ann :auth me hunter2")]
    [InlineData("@label=1;+x=y :me!u@h PRIVMSG NickServ,bob :identify hunter2")]
    [InlineData("PRIVMSG  NickServ,bob  :identify hunter2")]
    [InlineData("PRIVMSG NickServ identify hunter2")]
    public void Keys_stay_out_of_logs(string line)
    {
        Assert.DoesNotContain("hunter2", LineRedactor.Redact(line));
        Assert.True(LineRedactor.HasSecret(line));
    }

    [Theory]
    [InlineData("MODE #a +o kate")]
    [InlineData("MODE #a +b k!*@*")]
    [InlineData("MODE #a +K x")]
    [InlineData("MODE me +ik")]
    [InlineData(":s 324 me #a +nt")]
    [InlineData("PRIVMSG #a :mode +k is for keys")]
    [InlineData("PRIVMSG bob,ann :identify yourself")]
    [InlineData(":s NOTICE AUTH :*** Looking up your hostname")]
    public void Other_modes_can_be_read_in_logs(string line)
    {
        Assert.Equal(line, LineRedactor.Redact(line));
        Assert.False(LineRedactor.HasSecret(line));
    }

    [Theory]
    [InlineData("NickServ", "IDENTIFY hunter2", "IDENTIFY [hidden]")]
    [InlineData("NickServ@services.dal.net", "SET PASSWORD hunter2", "SET PASSWORD [hidden]")]
    [InlineData("*status", "AddServer irc.x hunter2", "AddServer [hidden]")]
    [InlineData("BouncerServ", "network create -addr x -pass hunter2", "network create [hidden]")]
    [InlineData("x@channels.undernet.org", "login ann hunter2", "login [hidden]")]
    [InlineData("q", "newpass old hunter2 hunter2", "newpass [hidden]")]
    [InlineData("NickServ", "GROUP ann hunter2", "GROUP [hidden]")]
    [InlineData("NickServ", "HELP", "HELP")]
    [InlineData("X3", "auth me secret", "auth [hidden]")]
    [InlineData("ann", "identify hunter2", "identify hunter2")]
    public void Shows_what_was_said_to_a_service_without_its_password(string target, string text, string shown)
    {
        Assert.Equal(shown, LineRedactor.RedactMessage(target, text));
        Assert.Equal(shown != text, LineRedactor.HasSecret($"PRIVMSG {target} :{text}"));
    }

    [Theory]
    [InlineData("identify hunter2", "identify")]
    [InlineData("ident -force hunter2", "ident")]
    [InlineData("\"identify\" hunter2", "\"identify\"")]
    [InlineData("REGISTER hunter2", "REGISTER")]
    [InlineData("drop hunter2", "drop")]
    [InlineData("account add jabber ann@example.org hunter2", "account add")]
    [InlineData("acc a jabber ann@example.org hunter2", "acc a")]
    [InlineData("account 0 set password hunter2", "account 0 set password")]
    [InlineData("account \"my work\" set password hunter2", "account \"my work\" set password")]
    [InlineData("account set 0/password hunter2", "account set 0/password")]
    [InlineData("account 0 password hunter2", "account 0 password")]
    [InlineData("channel 2 set password hunter2", "channel 2 set password")]
    [InlineData("set password hunter2", "set password")]
    public void What_BitlBee_is_told_is_shown_without_its_password(string text, string shown)
    {
        foreach (var to in new[] { "root", "ROOT", "&bitlbee", "root,ann" })
        {
            Assert.Equal(shown + " [hidden]", LineRedactor.RedactMessage(to, text, true));
            Assert.Equal(text, LineRedactor.RedactMessage(to, text));
            Assert.DoesNotContain("hunter2", LineRedactor.Redact($"PRIVMSG {to} :{text}", null, true), StringComparison.Ordinal);
            Assert.Equal($"PRIVMSG {to} :{text}", LineRedactor.Redact($"PRIVMSG {to} :{text}"));
            Assert.True(LineRedactor.HasSecret($"PRIVMSG {to} :{text}", null, true));
            Assert.False(LineRedactor.HasSecret($"PRIVMSG {to} :{text}", null));
        }

        Assert.Equal($"root: {shown} [hidden]", LineRedactor.RedactMessage("&bitlbee", $"root: {text}", true));
        Assert.Equal($"Root,{shown} [hidden]", LineRedactor.RedactMessage("&bitlbee", $"Root,{text}", true));
        Assert.DoesNotContain("hunter2", LineRedactor.Redact("BITLBEE " + text), StringComparison.Ordinal);
        Assert.True(LineRedactor.HasSecret("BITLBEE " + text));
    }

    [Theory]
    [InlineData("root", "help identify")]
    [InlineData("root", "account list")]
    [InlineData("root", "account 0 set password")]
    [InlineData("root", "set charset utf-8")]
    [InlineData("root", "blist all")]
    [InlineData("&bitlbee", "ann: idk my password was wrong")]
    [InlineData("ann", "identify hunter2")]
    [InlineData("#friends", "set password hunter2")]
    public void The_rest_that_BitlBee_is_told_stays_as_it_is(string to, string text)
    {
        Assert.Equal(text, LineRedactor.RedactMessage(to, text, true));
        Assert.False(LineRedactor.HasSecret($"PRIVMSG {to} :{text}", null, true));
    }

    [Fact]
    public async Task Raw_lines_hide_what_BitlBee_is_told()
    {
        await using var p = new Pretend(Pretend.Settings());
        p.Network.ReportsRawLines = true;
        p.Network.Connect();
        var server = await p.Arrive();
        Assert.False(p.Network.IsBitlBee);
        server.Send(":s 005 me NETWORK=BitlBee :are supported");
        await p.Next<ServerSupportEvent>(s => s.Tokens.Contains("NETWORK=BitlBee"));
        await p.Settle();
        Assert.True(p.Network.IsBitlBee);
        await p.Network.SayAsync("root", "account add jabber ann@example.org hunter2");
        await server.Expect("PRIVMSG root");
        Assert.Equal("PRIVMSG root [hidden]", (await p.Next<RawLineEvent>(l => l.Line.StartsWith("PRIVMSG", StringComparison.Ordinal))).Line);
        server.Send(":me!u@h PRIVMSG &bitlbee :identify hunter2");
        Assert.Equal(":me!u@h PRIVMSG &bitlbee [hidden]", (await p.Next<RawLineEvent>(l => l.Line.Contains("&bitlbee", StringComparison.Ordinal))).Line);
    }

    private static ServerRules Rules(params string[] tokens) => ServerRules.Default.With(tokens);

    [Theory]
    [InlineData(BanKind.Host, "a.b.example.com", "*!*@a.b.example.com")]
    [InlineData(BanKind.Nick, null, "ann!*@*")]
    [InlineData(BanKind.User, "example.com", "*!*login@example.com")]
    [InlineData(BanKind.Domain, "a.b.example.com", "*!*@*.b.example.com")]
    [InlineData(BanKind.Domain, "example.com", "*!*@example.com")]
    [InlineData(BanKind.Domain, "user/ann", "*!*@user/ann")]
    [InlineData(BanKind.Domain, "192.0.2.7", "*!*@192.0.2.*")]
    [InlineData(BanKind.Domain, "2001:db8:1:2:3:4:5:6", "*!*@2001:db8:1:2:*")]
    [InlineData(BanKind.Domain, "2001:db8::7", "*!*@2001:db8::*")]
    [InlineData(BanKind.Host, null, null)]
    [InlineData(BanKind.Normal, "a.b.example.com", "*!*login@*.b.example.com")]
    [InlineData(BanKind.Normal, null, null)]
    [InlineData(BanKind.Custom, "a.b.example.com", "*!*@a.b.example.com")]
    [InlineData(BanKind.Custom, "a.b.example.com", "ann!*@*.b.example.com", BanParts.Nick | BanParts.Domain)]
    [InlineData(BanKind.Custom, "a.b.example.com", "ann!*login@a.b.example.com", BanParts.Nick | BanParts.User | BanParts.Host | BanParts.Domain)]
    [InlineData(BanKind.Custom, null, "ann!*login@*", BanParts.Nick | BanParts.User)]
    [InlineData(BanKind.Account, "example.com", null)]
    public void Makes_ban_masks(BanKind kind, string? host, string? mask, BanParts parts = BanParts.None) =>
        Assert.Equal(mask, ServerRules.Default.BanMask(new UserInfo("ann", "~login", host, "acc"), kind, parts: parts));

    [Theory]
    [InlineData("EXTBAN=$,ajrxz", "$a:acc")]
    [InlineData("EXTBAN=~,acnq", "~a:acc")]
    [InlineData("EXTBAN=,ACNOQRSTUacjmnrswz", "R:acc")]
    [InlineData("EXTBANS=~,ajq", "~a:acc")]
    [InlineData("EXTBAN=~,x ACCOUNTEXTBAN=account,a", "~account:acc")]
    [InlineData("EXTBAN=,m", null)]
    public void Makes_ban_masks_by_account(string tokens, string? mask)
    {
        var rules = Rules(tokens.Split(' '));
        Assert.Equal(mask, rules.BanMask(new UserInfo("ann", Account: "acc"), BanKind.Account));
        Assert.Null(rules.BanMask(new UserInfo("ann"), BanKind.Account));
    }

    [Theory]
    [InlineData("CHANMODES=eIbq,k,flj,CFL EXTBAN=$,ajrxz", 'q', "*!*@h")]
    [InlineData("PREFIX=(qaohv)~&@%+ CHANMODES=beI,k,l,m EXTBAN=~,acmnq", 'b', "~q:*!*@h")]
    [InlineData("EXTBAN=,ACm", 'b', "m:*!*@h")]
    [InlineData("CHANMODES=b,k,l,m", null, null)]
    public void Knows_how_to_quiet(string tokens, char? mode, string? value)
    {
        var quiet = Rules(tokens.Split(' ')).QuietFor("*!*@h");
        Assert.Equal((mode, value), (quiet?.Mode, quiet?.Value));
    }

    [Fact]
    public void Knows_more_of_the_servers_limits()
    {
        var rules = Rules("MODES=4", "KICKLEN=200", "AWAYLEN=300", "BOT=B", "ELIST=cmnTU", "TARGMAX=PRIVMSG:4,NOTICE:3,JOIN:", "CHANLIMIT=#&:20,+:");
        Assert.Equal((4, 200, 300, 'B', "CMNTU"), (rules.ModesPerLine, rules.KickLength, rules.AwayLength, rules.BotMode, rules.ListFilters));
        Assert.Equal((4, null, null), (rules.TargetLimit("privmsg"), rules.TargetLimit("JOIN"), rules.TargetLimit("KICK")));
        Assert.Equal((20, 20, null, null), (rules.ChannelLimit('#'), rules.ChannelLimit('&'), rules.ChannelLimit('+'), rules.ChannelLimit('!')));
        Assert.Equal((3, 20, 20), (ServerRules.Default.ModesPerLine, Rules("MODES").ModesPerLine, Rules("MODES=100").ModesPerLine));
        Assert.Equal((null, "", null), (ServerRules.Default.BotMode, ServerRules.Default.ListFilters, ServerRules.Default.KickLength));
    }

    [Theory]
    [InlineData("cats", "#cats")]
    [InlineData(" #cats ", "#cats")]
    [InlineData("&local", "&local")]
    [InlineData("+cats", "#+cats")]
    [InlineData("#", null)]
    [InlineData("", null)]
    [InlineData("two words", null)]
    [InlineData("#a,#b", null)]
    public void Reads_channel_names(string text, string? name) => Assert.Equal(name, ServerRules.Default.ReadChannelName(text));

    [Fact]
    public void Reads_channel_names_by_the_servers_types()
    {
        Assert.Equal(("+cats", "#&local"), (Rules("CHANTYPES=#+").ReadChannelName("+cats"), Rules("CHANTYPES=#").ReadChannelName("&local")));
        Assert.Equal((null, "!x"), (Rules("CHANTYPES=").ReadChannelName("#cats"), Rules("CHANTYPES=!").ReadChannelName("x")));
    }

    [Theory]
    [InlineData("<ann> hello", "ann", "hello")]
    [InlineData("[chat] <ann> hello > you", "ann", "hello > you")]
    [InlineData("\u0002<\u000304a\u200Bnn\u0003>\u0002 hello", "ann", "\u0002 hello")]
    [InlineData("hello <ann>", null, null)]
    [InlineData("<> hello", null, null)]
    [InlineData("hello", null, null)]
    public void Reads_who_a_bridge_speaks_for(string text, string? sender, string? said)
    {
        var read = RelayedText.Read(text);
        Assert.Equal((sender, said), (read?.Sender, read?.Text));
    }

    [Fact]
    public void Reads_links()
    {
        Assert.Equal(new IrcLink("irc.example.org", 6697, true, "#cats", "key"), IrcLink.Parse("ircs://irc.example.org/#cats?key"));
        Assert.Equal(new IrcLink("irc.example.org", 6667, false, "#cats", null), IrcLink.Parse("irc://irc.example.org:6667/cats"));
        Assert.Equal(new IrcLink("irc.example.org", 6697, true, "##cats", null), IrcLink.Parse("irc://irc.example.org/##cats,isnick"));
        Assert.Equal(new IrcLink("irc.example.org", 6697, true, null, null), IrcLink.Parse("irc://irc.example.org"));
        Assert.Null(IrcLink.Parse("irc://irc.example.org/a%0D%0AQUIT"));
        Assert.Null(IrcLink.Parse("https://example.org"));
        Assert.Null(IrcLink.Parse("cats"));
        Assert.DoesNotContain("key", IrcLink.Parse("ircs://irc.example.org/#cats?key")!.ToString());
    }
}
