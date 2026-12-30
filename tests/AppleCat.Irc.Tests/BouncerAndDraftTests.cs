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
using AppleCat.Irc.Net;
using AppleCat.Irc.Protocol;
using AppleCat.Irc.Session;

namespace AppleCat.Irc.Tests;

/// <summary>Bouncers, history and the newer parts of IRCv3, as their servers really behave.</summary>
public sealed class BouncerAndDraftTests
{
    private const string Modern =
        "batch message-tags server-time echo-message labeled-response draft/chathistory draft/event-playback draft/read-marker";

    // ---- Telling them apart, and logging in.

    [Theory]
    [InlineData("znc.in/self-message batch echo-message", BouncerKind.Znc)]
    [InlineData("soju.im/bouncer-networks draft/chathistory labeled-response", BouncerKind.Soju)]
    [InlineData("batch znc.in/playback znc.in/self-message draft/chathistory labeled-response soju.im/webpush", BouncerKind.None)]
    [InlineData("batch sasl=PLAIN", BouncerKind.None)]
    public void Tells_bouncers_from_servers(string capabilities, BouncerKind kind)
    {
        var t = new Tester();
        t.Server(":s CAP * LS :" + capabilities);
        Assert.Equal(kind, t.Session.Bouncer);
        Assert.Equal(kind == BouncerKind.Znc, string.Join(' ', t.Sent).Contains("znc.in/", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("znc.in/playback draft/chathistory labeled-response", BouncerKind.None)]
    [InlineData("soju.im/bouncer-networks", BouncerKind.Soju)]
    public void Knows_the_server_even_when_its_capabilities_are_unwanted(string offered, BouncerKind kind)
    {
        var t = Tester.For(new IrcSession(new SessionOptions
        {
            Nick = "me",
            UnwantedCapabilities = ["draft/chathistory", "labeled-response", "soju.im/bouncer-networks"],
        }));
        t.Server(":s CAP * LS :" + offered);
        Assert.Equal(kind, t.Session.Bouncer);
    }

    [Fact]
    public void Uses_the_limits_it_heard_before_multiline_was_wanted()
    {
        var t = Tester.For(new IrcSession(new SessionOptions { Nick = "me", UnwantedCapabilities = ["draft/multiline"] }));
        t.Server(":s CAP * LS :batch message-tags draft/multiline=max-bytes=4096,max-lines=3",
            ":s CAP * ACK :message-tags batch", ":s 001 me :Hi", ":s 376 me :End");
        t.Session.DoWithout([]);
        t.Do(t.Session.RequestCapabilities(["draft/multiline"]));
        t.Server(":s CAP me ACK :draft/multiline");
        t.Clear();
        Assert.Single(t.Say("#a", new string('x', 700)));
        Assert.Equal("BATCH +m1 draft/multiline #a", t.Sent[0]);
        Assert.Equal("BATCH -m1", t.Sent[^1]);
    }

    [Fact]
    public void An_unwanted_soju_list_still_tells_us_about_profiles_and_names()
    {
        var t = Tester.For(new IrcSession(new SessionOptions { Nick = "me", UnwantedCapabilities = ["soju.im/bouncer-networks"] }));
        t.Server(":s CAP * LS :batch soju.im/bouncer-networks draft/metadata-2 no-implicit-names");
        Assert.Contains("CAP REQ :batch draft/metadata-2 no-implicit-names", t.Sent);
        t.Server(":s CAP * ACK :batch draft/metadata-2 no-implicit-names");
        Assert.False(t.Session.KeepsProfiles);
    }

    [Theory]
    [InlineData("")]
    [InlineData("batch ")]
    public void Leaves_other_playback_available_when_batches_are_missing_or_unwanted(string offer)
    {
        var t = Tester.For(new IrcSession(new SessionOptions { Nick = "me", UnwantedCapabilities = ["batch"] }));
        t.Server(":s CAP * LS :" + offer + "znc.in/playback znc.in/self-message draft/chathistory labeled-response soju.im/webpush");
        Assert.Equal(BouncerKind.None, t.Session.Bouncer);
        Assert.Equal("CAP REQ :znc.in/self-message znc.in/playback", Assert.Single(t.Sent, l => l.StartsWith("CAP REQ", StringComparison.Ordinal)));
    }

    [Fact]
    public void Skips_everything_that_needs_batches_if_they_are_turned_off()
    {
        var t = Tester.For(new IrcSession(new SessionOptions { Nick = "me", UnwantedCapabilities = ["batch"] }));
        t.Server(":s CAP * LS :batch draft/chathistory draft/event-playback soju.im/search draft/multiline labeled-response draft/metadata-2 server-time");
        Assert.Equal("CAP REQ server-time", Assert.Single(t.Sent, l => l.StartsWith("CAP REQ", StringComparison.Ordinal)));
    }

    [Theory]
    [InlineData("DEL :batch")]
    [InlineData("ACK :-batch")]
    public void Stops_asking_for_history_when_batches_go_away(string change)
    {
        var t = new Tester();
        t.Server(":s CAP * LS :batch draft/chathistory");
        Assert.Contains("CAP REQ :batch draft/chathistory", t.Sent);
        t.Server(":s CAP * ACK :batch draft/chathistory", ":s 001 me :Hi", ":s 376 me :End");
        t.Clear();
        t.Server(":s CAP me " + change, ":s CAP me " + change);
        Assert.Equal(["CAP REQ -draft/chathistory"], t.Sent);
        t.Server(":s CAP me ACK :-draft/chathistory");
        Assert.False(t.Session.Has("draft/chathistory"));
    }

    [Theory]
    [InlineData("ACK")]
    [InlineData("NAK")]
    public void Tries_batches_first_if_the_server_refuses_the_whole_request(string answer)
    {
        var t = new Tester();
        t.Server(":s CAP * LS :batch draft/chathistory znc.in/playback");
        t.Clear();
        t.Server(":s CAP * NAK :batch draft/chathistory");
        Assert.Equal(["CAP REQ batch"], t.Sent);
        t.Server($":s CAP * {answer} :batch");
        var wanted = answer == "ACK" ? "draft/chathistory" : "znc.in/playback";
        Assert.Equal("CAP REQ " + wanted, t.Sent[^1]);
        t.Server(":s CAP * ACK :" + wanted);
        Assert.Single(t.Sent, "CAP END");
    }

    [Fact]
    public void Asks_for_the_network_even_when_the_list_is_turned_off()
    {
        var t = Tester.For(new IrcSession(new SessionOptions
        {
            Nick = "me",
            BouncerNetworkId = "42",
            UnwantedCapabilities = ["soju.im/bouncer-networks"],
        }));
        t.Clear();
        t.Server(":s CAP * LS :soju.im/bouncer-networks", ":s CAP * ACK :soju.im/bouncer-networks");
        Assert.Equal(["CAP REQ soju.im/bouncer-networks", "BOUNCER BIND 42", "CAP END"], t.Sent);
    }

    [Theory]
    [InlineData(":s CAP * LS :soju.im/bouncer-networks", ":s CAP * NAK :soju.im/bouncer-networks")]
    [InlineData(":s CAP * LS :", "")]
    [InlineData(":s 421 me CAP :Unknown command", ":s 001 me :Hi")]
    public void Says_when_it_cannot_reach_the_chosen_network(string first, string second)
    {
        var t = Tester.For(new IrcSession(new SessionOptions
        {
            Nick = "me",
            BouncerNetworkId = "42",
            Login = new LoginDetails { Account = "ann", IsOptional = true },
        }));
        t.Server(first, second);
        var failed = t.One<LoginFailedEvent>();
        Assert.Equal(LoginFailure.NotOffered, failed.Failure);
        Assert.Contains("network", failed.Detail, StringComparison.Ordinal);
        Assert.Equal(SessionEnd.LoginUnavailable, Assert.IsType<EndEffect>(Assert.Single(t.Others)).Reason);
        Assert.DoesNotContain("CAP END", t.Sent);
        Assert.False(t.Session.IsRegistered);
    }

    [Fact]
    public void Waits_for_the_whole_answer_before_starting_the_login()
    {
        var t = new Tester(new LoginDetails { Account = "ann", Password = "pw" });
        t.Server(":s CAP * LS :batch sasl=PLAIN");
        Assert.Contains("CAP REQ :batch sasl", t.Sent);
        t.Server(":s CAP * ACK :sasl");
        Assert.DoesNotContain("AUTHENTICATE PLAIN", t.Sent);
        Assert.False(t.Session.Has("sasl"));
        t.Server(":s CAP * ACK :batch");
        Assert.True(t.Session.Has("sasl"));
        Assert.True(t.Session.Has("batch"));
        Assert.Single(t.Sent, "AUTHENTICATE PLAIN");
    }

    [Fact]
    public void A_feature_taken_back_halfway_through_an_answer_stays_off()
    {
        var t = new Tester();
        t.Server(":s CAP * LS :batch draft/extended-isupport", ":s CAP * ACK :draft/extended-isupport");
        Assert.DoesNotContain("ISUPPORT", t.Sent);
        t.Server(":s CAP * DEL :draft/extended-isupport", ":s CAP * ACK :batch");
        Assert.False(t.Session.Has("draft/extended-isupport"));
        Assert.DoesNotContain("ISUPPORT", t.Sent);
        Assert.Single(t.Sent, "CAP END");
    }

    [Fact]
    public void Keeps_capital_letters_in_the_servers_names_and_matches_what_people_type()
    {
        var t = Tester.For(new IrcSession(new SessionOptions
        {
            Nick = "me",
            UnwantedCapabilities = ["ECHO-MESSAGE", "example.org/Test"],
            WantsCapability = _ => true,
        }));
        t.Server(":s CAP * LS :echo-message example.org/test example.org/Test");
        Assert.Equal("CAP REQ example.org/test", Assert.Single(t.Sent, l => l.StartsWith("CAP REQ", StringComparison.Ordinal)));
        t.Server(":s CAP * ACK :example.org/test", ":s 001 me :Hi", ":s 376 me :End");
        Assert.True(t.Session.Has("example.org/test"));
        Assert.False(t.Session.Has("example.org/Test"));
        t.Session.DoWithout([]);
        t.Do(t.Session.RequestCapabilities(["ECHO-MESSAGE", "example.org/Test"]));
        Assert.Contains("CAP REQ echo-message", t.Sent);
        Assert.Contains("CAP REQ example.org/Test", t.Sent);
        t.Server(":s CAP me ACK :echo-message example.org/Test");
        var enabled = t.Events.OfType<CapabilitiesChangedEvent>().Last();
        Assert.Contains("example.org/Test", enabled.Enabled);
        Assert.Contains("example.org/test", enabled.Enabled);
        t.Server(":s CAP me DEL :example.org/Test");
        var now = t.Events.OfType<CapabilitiesChangedEvent>().Last();
        Assert.True(now.Offered.ContainsKey("example.org/test"));
        Assert.False(now.Offered.ContainsKey("example.org/Test"));
        Assert.Equal(["example.org/Test"], now.Withdrawn);
        Assert.True(t.Session.Has("example.org/test"));
    }

    [Theory]
    [InlineData("connected", null)]
    [InlineData("disconnected", "operation was canceled")]
    public void A_connected_network_has_no_error(string state, string? error)
    {
        var network = new BouncerNetwork("1", ImmutableSortedDictionary<string, string>.Empty.Add("state", state).Add("error", "operation was canceled"));
        Assert.Equal(error, network.Error);
    }

    [Fact]
    public async Task Logs_in_to_znc_with_everything_in_the_password()
    {
        await using var p = new Pretend(new NetworkSettings
        {
            Host = "irc.test",
            Nick = "me",
            ServerPassword = "unused",
            Bouncer = new BouncerLogin { Kind = BouncerKind.Znc, User = "ann", Password = "pw", Network = "libera", Device = "pc" },
        });
        p.Network.Connect();
        Assert.Equal("PASS ann@pc/libera:pw", await (await p.Accept()).Expect("PASS"));
    }

    [Fact]
    public async Task Logs_in_to_soju_and_binds_to_its_network()
    {
        await using var p = new Pretend(new NetworkSettings
        {
            Host = "irc.test",
            Nick = "me",
            Bouncer = new BouncerLogin { Kind = BouncerKind.Soju, User = "ann", Password = "pw", NetworkId = "42", Device = "pc" },
        });
        p.Network.Connect();
        var server = await p.Accept();
        server.Send(":s CAP * LS :sasl=PLAIN soju.im/bouncer-networks", ":s CAP * ACK :soju.im/bouncer-networks sasl", "AUTHENTICATE +");
        Assert.Equal("AUTHENTICATE PLAIN", await server.Expect("AUTH"));
        Assert.Equal("AUTHENTICATE " + Convert.ToBase64String("ann@pc\0ann@pc\0pw"u8), await server.Expect("AUTH"));
        server.Send(":s 903 * :ok");
        Assert.Equal("BOUNCER BIND 42", await server.Expect("BOUNCER"));
        await server.Expect("CAP END");
    }

    [Theory]
    [InlineData(BouncerKind.Soju, true, "libera", null, "pc", "ann/libera@pc")]
    [InlineData(BouncerKind.Soju, true, "libera", "42", "pc", "ann@pc")]
    [InlineData(BouncerKind.Soju, true, "libera", null, null, "ann/libera")]
    [InlineData(BouncerKind.Soju, true, "my net", null, "", "ann/mynet")]
    [InlineData(BouncerKind.Soju, true, null, null, null, "ann")]
    [InlineData(BouncerKind.Soju, false, "libera", null, "pc", "cat")]
    [InlineData(BouncerKind.Znc, true, "libera", null, "pc", "cat")]
    public async Task With_a_certificate_soju_is_told_the_network_in_the_user_name(BouncerKind kind, bool useCertificate, string? network, string? id, string? device, string user)
    {
        await using var p = new Pretend(new NetworkSettings
        {
            Host = "irc.test",
            Nick = "me",
            UserName = "cat",
            Bouncer = new BouncerLogin { Kind = kind, User = "ann", Password = "pw", UseClientCertificate = useCertificate, Network = network, NetworkId = id, Device = device },
        });
        p.Network.Connect();
        var server = await p.Accept();
        Assert.StartsWith($"USER {user} 0 * ", await server.Expect("USER"), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("draft/persistence sasl=PLAIN,SCRAM-SHA-256", "acc@pc")]
    [InlineData("sasl=PLAIN", "acc")]
    public void Names_the_device_only_where_it_is_understood(string capabilities, string account)
    {
        var t = new Tester(new LoginDetails { Account = "acc", Password = "pw", Device = "pc" });
        t.Server(":s CAP * LS :" + capabilities, ":s CAP * ACK :sasl " + (capabilities.StartsWith('d') ? "draft/persistence" : ""), "AUTHENTICATE +");
        Assert.Equal("AUTHENTICATE " + Convert.ToBase64String(System.Text.Encoding.UTF8.GetBytes($"{account}\0{account}\0pw")), t.Sent[^1]);
    }

    [Fact]
    public void A_bouncer_that_reconnects_does_not_start_us_over()
    {
        var t = Tester.Ready("znc.in/self-message", "CASEMAPPING=ascii WATCH=5");
        t.Server(":me!u@h JOIN #a", ":s 353 me = #a :me ann", ":s 366 me #a :End");
        t.Clear();
        t.Server(":s 001 me9 :Welcome", ":s 005 me9 CHANTYPES=#& :ok", ":s 376 me9 :End", ":me9!u@h JOIN #a");
        Assert.Empty(t.Sent);
        Assert.Empty(t.Events.OfType<JoinedEvent>());
        Assert.Equal("me9", t.One<NickChangedEvent>().NewNick);
        Assert.Equal(("rfc1459", false), (t.Session.Rules.CaseMapping.Name, t.Session.Rules.HasWatch));
        t.Server(":s 353 me9 = #a :me9 bob", ":s 366 me9 #a :End");
        Assert.Equal(["bob", "me9"], t.Session.Snapshot("#a")!.Members.Select(m => m.User.Nick).Order());
    }

    [Fact]
    public void Keeps_the_list_of_a_bouncers_networks()
    {
        var t = Tester.Ready("batch soju.im/bouncer-networks soju.im/bouncer-networks-notify");
        t.Server(
            ":s BATCH +1 soju.im/bouncer-networks", @"@batch=1 :s BOUNCER NETWORK 42 name=My\sNet;state=connecting;error=slow", ":s BATCH -1",
            ":s BOUNCER NETWORK 42 state=connected;error", ":s BOUNCER NETWORK 42 *");
        var events = t.Events.OfType<BouncerNetworkEvent>().ToList();
        Assert.Equal(("My Net", "connecting", "slow"), (events[0].Network.Name, events[0].Network.State, events[0].Network.Error));
        Assert.Equal(("My Net", "connected", null), (events[1].Network.Name, events[1].Network.State, events[1].Network.Error));
        Assert.True(events[2].IsRemoved);
    }

    // ---- ZNC's playback.

    [Fact]
    public async Task Asks_znc_for_what_was_missed_and_counts_it_only_when_complete()
    {
        await using var p = new Pretend(new NetworkSettings
        {
            Host = "irc.test",
            Nick = "me",
            SeenUpTo = DateTimeOffset.FromUnixTimeMilliseconds(1_000_500),
        });
        p.Network.Connect();
        const string Caps = "batch server-time znc.in/playback";
        async Task<PretendConnection> Arrive(PretendConnection server)
        {
            await server.Expect("USER");
            server.Send($":s CAP * LS :{Caps}", $":s CAP * ACK :{Caps}", ":s 001 me :Hi", ":s 376 me :End");
            return server;
        }

        var server = await Arrive(await p.Accept());
        Assert.Equal("ZNC *playback PLAY * 1000.499999", await server.Expect("ZNC"));

        // Something new arrives, then the connection breaks before the rest was played.
        server.Send("@time=2026-12-26T12:00:00.000Z :ann!u@h PRIVMSG #a :new");
        server.Hang();
        await p.Next<DisconnectedEvent>();
        server = await Arrive(await p.AcceptLater());
        Assert.Equal("ZNC *playback PLAY * 1000.499999", await server.Expect("ZNC"));
        var mark = await server.Expect("PING");
        server.Send(
            ":s BATCH +1 znc.in/playback #a", "@batch=1;time=2026-12-26T12:00:00.000Z :ann!u@h PRIVMSG #a :new", ":s BATCH -1",
            ":irc.znc.in PONG irc.znc.in " + mark[5..]);
        await p.Next<PlaybackEndedEvent>();
        Assert.Single(p.Seen.OfType<MessageEvent>(), m => m.IsHistory);
        server.Hang();
        await p.Next<DisconnectedEvent>();
        server = await Arrive(await p.AcceptLater());
        Assert.Equal("ZNC *playback PLAY * 1798286399.999999", await server.Expect("ZNC"));
    }

    [Fact]
    public void Turns_zncs_sentences_back_into_events()
    {
        var t = Tester.Ready("batch server-time znc.in/playback");
        t.Server(":me!u@h JOIN #a", ":ann!u@h JOIN #a", ":s BATCH +1 znc.in/playback #a");
        t.Clear();
        t.Server([.. new[]
        {
            "ann!u@h joined", "ann!u@h parted: off", "ann!u@h quit: a.net b.net", "ann!u@h is now known as eve",
            "ann!u@h set mode: +o bob", "ann!u@h changed the topic to: New one", "ann!u@h kicked bob with reason: out you go",
            "ann!u@h ist beigetreten",
        }.Select(s => "@batch=1 :*buffextras!buffextras@znc.in PRIVMSG #a :" + s), ":s BATCH -1"]);
        Assert.All(t.Events, e => Assert.True(e.IsHistory));
        Assert.Equal("ann", t.One<JoinedEvent>().User.Nick);
        Assert.Equal("off", t.One<PartedEvent>().Reason);
        Assert.Equal((true, "#a"), (t.One<QuitEvent>().IsNetsplit, t.One<QuitEvent>().Channels[0]));
        Assert.Equal("eve", t.One<NickChangedEvent>().NewNick);
        Assert.Equal("bob", t.One<ChannelModeChangedEvent>().Changes[0].Value);
        Assert.Equal("New one", t.One<TopicEvent>().Topic);
        Assert.Equal(("bob", "out you go"), (t.One<KickedEvent>().Nick, t.One<KickedEvent>().Reason));
        t.One<MessageEvent>();
        Assert.Equal(2, t.Session.Snapshot("#a")!.Members.Length);
        Assert.Null(t.Session.Snapshot("#a")!.Topic);
    }

    // ---- History.

    [Fact]
    public async Task Gets_history_one_request_at_a_time()
    {
        await using var p = new Pretend();
        p.Network.Connect();
        var server = await p.Accept();
        await server.Expect("USER");
        server.Send($":s CAP * LS :{Modern}", $":s CAP * ACK :{Modern}", ":s 001 me :Hi", ":s 005 me CHATHISTORY=50 :ok", ":s 376 me :End");
        await p.Next<ReadyEvent>();
        var point = new HistoryPoint(new DateTimeOffset(2026, 12, 25, 10, 0, 5, 250, TimeSpan.Zero), "abc");
        var first = p.Network.GetHistoryAsync("#a", HistoryRange.Before, point);
        var second = p.Network.GetHistoryAsync("ann");
        Assert.Equal("CHATHISTORY BEFORE #a msgid=abc 50", await server.Expect("CHATHISTORY"));
        await p.Settle();
        Assert.Empty(server.Received());
        server.Send(
            ":s BATCH +1 chathistory #a", "@batch=1;msgid=x;time=2026-12-25T10:00:00.000Z :ann!u@h PRIVMSG #a :old",
            "@batch=1;time=2026-12-25T10:00:01.000Z :bob!u@h JOIN #a", ":s BATCH -1");
        var page = await first;
        Assert.False(page.IsEnd);
        Assert.Equal([typeof(MessageEvent), typeof(JoinedEvent)], page.Events.Select(e => e.GetType()));
        Assert.Equal("CHATHISTORY LATEST ann * 50", await server.Expect("CHATHISTORY"));

        // From before Ann changed nick, but it is still the conversation with Ann.
        server.Send(
            "@draft/chathistory-end :s BATCH +2 chathistory ann", "@batch=2;time=2026-12-25T10:00:00.000Z :annie!u@h PRIVMSG me :hi", ":s BATCH -2");
        page = await second;
        Assert.True(page.IsEnd);
        Assert.Equal("ann", Assert.IsType<MessageEvent>(Assert.Single(page.Events)).Conversation);
        Assert.Empty(p.Seen.OfType<MessageEvent>());

        var refused = p.Network.GetHistoryAsync("#b");
        await server.Expect("CHATHISTORY");
        server.Send(":s FAIL CHATHISTORY INVALID_TARGET LATEST #b :No");
        Assert.Equal("INVALID_TARGET", (await Assert.ThrowsAsync<RequestFailedException>(() => refused)).Code);

        var lost = p.Network.GetHistoryAsync("#b");
        await server.Expect("CHATHISTORY");
        server.Hang();
        Assert.Equal("DISCONNECTED", (await Assert.ThrowsAsync<RequestFailedException>(() => lost)).Code);
    }

    [Fact]
    public async Task Lists_conversations_newest_first()
    {
        await using var p = new Pretend();
        p.Network.Connect();
        var server = await p.Accept();
        server.Send($":s CAP * LS :{Modern}", $":s CAP * ACK :{Modern}", ":s 001 me :Hi", ":s 376 me :End");
        await p.Next<ReadyEvent>();
        var asked = p.Network.GetConversationsAsync(
            new DateTimeOffset(2026, 12, 1, 0, 0, 0, TimeSpan.Zero), new DateTimeOffset(2026, 12, 2, 0, 0, 0, TimeSpan.Zero));
        Assert.Equal(
            "CHATHISTORY TARGETS timestamp=2026-12-02T00:00:00.000Z timestamp=2026-12-01T00:00:00.000Z 100", await server.Expect("CHATHISTORY"));
        server.Send(":s BATCH +1 draft/chathistory-targets", "@batch=1 :s CHATHISTORY TARGETS ann 2026-12-01T10:00:00.000Z", ":s BATCH -1");
        var found = Assert.Single(await asked);
        Assert.Equal(("ann", 10), (found.Conversation, found.LastMessageAt.Hour));
    }

    [Fact]
    public void Counts_history_by_time_where_identifiers_are_refused()
    {
        var t = Tester.Ready(Modern, "MSGREFTYPES=timestamp CHATHISTORY=1000");
        var point = new HistoryPoint(new DateTimeOffset(2026, 12, 25, 10, 0, 5, 250, TimeSpan.Zero), "abc");
        t.Do(t.Session.AskHistory("#a", HistoryRange.After, point, 10).Effects);

        // From the start of the second, for a store that keeps no smaller part of it.
        Assert.Equal("@label=q1 CHATHISTORY AFTER #a timestamp=2026-12-25T10:00:04.999Z 10", t.Sent[^1]);
        t.Clock.Advance(TimeSpan.FromSeconds(61));
        t.Do(t.Session.Tick());
        Assert.Equal("TIMEOUT", Assert.IsType<AnswerEffect>(Assert.Single(t.Others)).Code);
    }

    [Fact]
    public void History_needs_a_server_that_has_it() =>
        Assert.Throws<RequestFailedException>(() => Tester.Ready().Session.AskHistory("#a", HistoryRange.Latest, null, 10));

    // ---- What goes with messages.

    [Fact]
    public void Hears_of_typing_reactions_deleting_and_reading()
    {
        var t = Tester.Ready(Modern + " draft/message-redaction");
        t.Server(
            "@+typing=active :ann!u@h TAGMSG me", "@+typing=active :me!u@h TAGMSG ann",
            "@+draft/reply=m1;+draft/react=👍 :ann!u@h TAGMSG #a", "@+reply=m1;+draft/unreact=👍 :ann!u@h TAGMSG #a",
            ":ann!u@h REDACT #a m1 :oops", ":s MARKREAD ann timestamp=2026-12-25T10:00:00.000Z", ":s MARKREAD #a *",
            "@+reply=m1;bot :ann!u@h PRIVMSG #a :yes");
        Assert.Equal(("ann", TypingState.Active), (t.One<TypingEvent>().Conversation, t.One<TypingEvent>().State));
        Assert.Equal([true, false], t.Events.OfType<ReactionEvent>().Select(r => r.IsAdded));
        Assert.Equal(("#a", "m1", "oops"), (t.One<RedactedEvent>().Conversation, t.One<RedactedEvent>().MessageId, t.One<RedactedEvent>().Reason));
        Assert.Equal([10, null], t.Events.OfType<ReadMarkerEvent>().Select(r => r.ReadUpTo?.Hour));
        Assert.Equal(("m1", true), (t.One<MessageEvent>().ReplyTo, t.One<MessageEvent>().IsFromBot));
    }

    [Theory]
    [InlineData("draft/relaymsg")]
    [InlineData("relaymsg")]
    public void Says_who_passed_a_message_on(string tag)
    {
        var t = Tester.Ready(Modern + " draft/relaymsg");
        t.Server(":s CAP me DEL :draft/relaymsg", ":s CAP me NEW :draft/relaymsg");
        Assert.Contains("CAP REQ draft/relaymsg", t.Sent.Select(l => l.Replace(":", "", StringComparison.Ordinal).TrimEnd()));
        t.Server($"@{tag}=bridge :ann/chat!relay@h PRIVMSG #a :hi", ":ann!u@h PRIVMSG #a :hi");
        Assert.Equal(["bridge", null], t.Events.OfType<MessageEvent>().Select(m => m.RelayedBy));
    }

    [Fact]
    public void Recognizes_our_message_when_the_server_changed_the_text()
    {
        var t = Tester.Ready("echo-message");
        var id = Assert.Single(t.Say("#a", "hi"));
        t.Server(":me!u@h PRIVMSG #a :hi (filtered)");
        t.Clock.Advance(TimeSpan.FromSeconds(61));
        t.Do(t.Session.Tick());
        var heard = t.One<MessageEvent>();
        Assert.Equal(id, heard.SendId);
        Assert.Equal("hi (filtered)", heard.Text);
        Assert.Empty(t.Events.OfType<SendFailedEvent>());
    }

    [Theory]
    [InlineData("echo-message", "hi (filtered)")]
    [InlineData("echo-message batch labeled-response message-tags", "hi (filtered)")]
    [InlineData("echo-message", "hi")]
    public void A_changed_message_to_ourselves_is_still_only_one(string capabilities, string secondCopy)
    {
        var t = Tester.Ready(capabilities);
        var id = Assert.Single(t.Say("me", "hi"));
        var label = t.Session.Has("labeled-response") ? $"@label=s{id} " : "";
        t.Server($"{label}:me!u@h PRIVMSG me :hi (filtered)", $":me!u@h PRIVMSG me :{secondCopy}");
        var heard = t.One<MessageEvent>();
        Assert.Equal(id, heard.SendId);
        Assert.Equal("hi (filtered)", heard.Text);

        t.Server($":me!u@h PRIVMSG me :{secondCopy}");
        Assert.Equal(2, t.Events.OfType<MessageEvent>().Count());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Does_not_guess_which_message_changed_or_who_sent_it(bool throughBouncer)
    {
        var t = Tester.Ready(throughBouncer ? "echo-message soju.im/bouncer-networks" : "echo-message");
        t.Say("#a", "hi");
        if (!throughBouncer)
        {
            t.Say("#a", "hey");
        }

        t.Server(":me!u@h PRIVMSG #a :hi (filtered)");
        Assert.Null(t.One<MessageEvent>().SendId);
    }

    [Fact]
    public void Refusing_typing_does_not_refuse_the_message_we_labelled()
    {
        var t = Tester.Ready("echo-message batch message-tags labeled-response");
        t.Do(t.Session.Type("#a", TypingState.Active));
        var id = Assert.Single(t.Say("#a", "hi"));
        t.Server(":s 404 me #a :Cannot send", $"@label=s{id} :me!u@h PRIVMSG #a :hi");
        Assert.Empty(t.Events.OfType<SendFailedEvent>());
        Assert.Empty(t.Events.OfType<ServerReplyEvent>());
        Assert.Equal(id, t.One<MessageEvent>().SendId);
    }

    [Fact]
    public void Waits_to_say_we_stopped_typing_and_says_only_the_latest()
    {
        var t = Tester.Ready("message-tags");
        t.Do(t.Session.Type("#a", TypingState.Active));
        t.Do(t.Session.Type("#a", TypingState.Paused));
        t.Do(t.Session.Type("#a", TypingState.Done));
        t.Clock.Advance(TimeSpan.FromSeconds(2));
        t.Do(t.Session.Tick());
        Assert.Equal(["@+typing=active TAGMSG #a"], t.Sent);
        t.Clock.Advance(TimeSpan.FromSeconds(1));
        t.Do(t.Session.Tick());
        Assert.Equal(["@+typing=active TAGMSG #a", "@+typing=done TAGMSG #a"], t.Sent);
    }

    [Fact]
    public void Changing_channels_does_not_repeat_typing()
    {
        var t = Tester.Ready("message-tags");
        t.Do(t.Session.Type("#a", TypingState.Active));
        t.Do(t.Session.Type("#a", TypingState.Done));
        t.Do(t.Session.Type("#b", TypingState.Active));
        t.Do(t.Session.Type("#A", TypingState.Active));
        t.Clock.Advance(TimeSpan.FromSeconds(3));
        t.Do(t.Session.Tick());
        Assert.Equal(["@+typing=active TAGMSG #a", "@+typing=active TAGMSG #b"], t.Sent);
    }

    [Fact]
    public void A_message_finishes_typing_only_where_it_was_sent()
    {
        var t = Tester.Ready("message-tags");
        foreach (var target in new[] { "#a", "#b" })
        {
            t.Do(t.Session.Type(target, TypingState.Active));
            t.Do(t.Session.Type(target, TypingState.Paused));
        }

        t.Say("#A", "hello");
        t.Clear();
        t.Clock.Advance(TimeSpan.FromSeconds(3));
        t.Do(t.Session.Tick());
        Assert.Equal(["@+typing=paused TAGMSG #b"], t.Sent);
    }

    [Fact]
    public void A_reply_about_each_person_is_kept_while_typing_to_both()
    {
        var t = Tester.Ready("message-tags");
        t.Do(t.Session.Type("ann", TypingState.Active));
        t.Do(t.Session.Type("bob", TypingState.Active));
        t.Server(":s 401 me ann :No such nick", ":s 401 me bob :No such nick");
        Assert.Empty(t.Events);
        t.Server(":s 318 me ann,bob :End");
        Assert.Equal(["ann", "bob"], t.Events.OfType<ServerReplyEvent>().Select(e => e.Context[0]));
    }

    [Fact]
    public void Says_typing_no_more_than_it_should()
    {
        var t = Tester.Ready("message-tags");
        void Type(TypingState state) => t.Do(t.Session.Type("#a", state));
        Type(TypingState.Done);
        Type(TypingState.Active);
        Type(TypingState.Active);
        t.Clock.Advance(TimeSpan.FromSeconds(3));
        Type(TypingState.Active);
        t.Clock.Advance(TimeSpan.FromSeconds(3));
        Type(TypingState.Paused);
        Type(TypingState.Paused);
        t.Clock.Advance(TimeSpan.FromSeconds(3));
        Type(TypingState.Done);
        Type(TypingState.Done);
        Assert.Equal(
            ["active", "active", "paused", "done"], t.Sent.Select(l => l["@+typing=".Length..l.IndexOf(' ', StringComparison.Ordinal)]));
        t.Say("#a", "hi");
        t.Clear();
        Type(TypingState.Done);
        Assert.Empty(t.Sent);

        var denied = Tester.Ready("message-tags", "CLIENTTAGDENY=*,-draft/react");
        Assert.False(denied.Session.Rules.AllowsReactions);
        denied.Do(denied.Session.Type("#a", TypingState.Active));
        Assert.Empty(denied.Sent);
        Assert.Equal("UNSUPPORTED", Assert.Throws<RequestFailedException>(() => denied.Session.React("#a", "m1", "x", isAdded: true)).Code);
        Assert.Empty(denied.Sent);
    }

    [Theory]
    [InlineData("reply")]
    [InlineData("draft/reply")]
    public void Reactions_need_a_reply_and_a_way_to_take_them_back(string reply)
    {
        var t = Tester.Ready("message-tags", "CLIENTTAGDENY=*,-draft/react,-" + reply);
        Assert.True(t.Session.Rules.AllowsReactions);
        t.Do(t.Session.React("#a", "m1", "x", isAdded: true));
        Assert.True(IrcMessage.TryParse(Assert.Single(t.Sent), out var line));
        Assert.Equal("m1", line.Tags["+" + reply]);
        Assert.Equal("x", line.Tags["+draft/react"]);
        Assert.Equal(2, line.Tags.Count);

        t.Clear();
        Assert.Equal("UNSUPPORTED", Assert.Throws<RequestFailedException>(() => t.Session.React("#a", "m1", "x", isAdded: false)).Code);
        Assert.Empty(t.Sent);
    }

    [Theory]
    [InlineData("draft/unreact", false, true)]
    [InlineData("draft/react-removed", true, false)]
    [InlineData("", true, true)]
    public void Taking_back_a_reaction_uses_only_the_tags_that_get_through(string denied, bool current, bool old)
    {
        var t = Tester.Ready("message-tags", "CLIENTTAGDENY=" + denied);
        t.Do(t.Session.React("#a", "m1", "x", isAdded: false));
        Assert.True(IrcMessage.TryParse(Assert.Single(t.Sent), out var line));
        Assert.Equal("m1", line.Tags["+reply"]);
        Assert.Equal(current, line.Tags.ContainsKey("+draft/unreact"));
        Assert.Equal(old, line.Tags.ContainsKey("+draft/react-removed"));
    }

    [Fact]
    public void Replies_name_the_message_once()
    {
        var t = Tester.Ready("message-tags");
        t.Do(t.Session.Say("#a", "one\ntwo", MessageKind.Message, "m1").Effects);
        Assert.Equal(["@+draft/reply=m1;+reply=m1 PRIVMSG #a one", "PRIVMSG #a two"], t.Sent);
    }

    [Fact]
    public void A_bots_private_answer_shows_in_the_channel_it_is_about()
    {
        var t = Tester.Ready("message-tags");
        t.Server(":me!u@h JOIN #a", ":bot!u@h JOIN #a", "@+channel-context=#a :bot!u@h NOTICE me :help", "@+channel-context=#a :eve!u@h NOTICE me :spam");
        Assert.Equal([("#a", true), ("eve", false)], t.Events.OfType<MessageEvent>().Select(m => (m.Conversation, m.IsPrivateInChannel)));
    }

    [Fact]
    public void Sends_and_receives_several_lines_as_one_message()
    {
        var t = new Tester();
        t.Server(
            ":s CAP * LS :batch message-tags echo-message labeled-response draft/multiline=max-bytes=4096,max-lines=20",
            ":s CAP * ACK :batch message-tags echo-message labeled-response draft/multiline", ":s 001 me :Hi", ":s 376 me :End");
        t.Clear();
        var text = "first\n\n" + new string('x', 600);
        var id = Assert.Single(t.Say("#a", text));
        Assert.Equal($"@label=s{id} BATCH +m1 draft/multiline #a", t.Sent[0]);
        Assert.Equal(["@batch=m1 PRIVMSG #a first", "@batch=m1 PRIVMSG #a :"], t.Sent[1..3]);
        Assert.StartsWith("@batch=m1;draft/multiline-concat PRIVMSG #a xxx", t.Sent[4], StringComparison.Ordinal);
        Assert.Equal("BATCH -m1", t.Sent[^1]);
        t.Server($"@label=s{id};msgid=q :me!u@h BATCH +9 draft/multiline #a");
        t.Server([.. t.Sent[1..^1].Select(l => l.Replace("batch=m1", "batch=9", StringComparison.Ordinal).Replace(" PRIVMSG", " :me!u@h PRIVMSG", StringComparison.Ordinal))]);
        Assert.Empty(t.Events.OfType<MessageEvent>());
        t.Server(":me!u@h BATCH -9");
        var message = t.One<MessageEvent>();
        Assert.Equal((id, "q", text), (message.SendId, message.MessageId, message.Text));

        t.Clear();
        t.Say("#a", string.Join('\n', Enumerable.Repeat("line", 45)));
        Assert.Equal(3, t.Sent.Count(l => l.Contains("BATCH +", StringComparison.Ordinal)));
        t.Clear();
        t.Say("#a", "short");
        Assert.DoesNotContain(t.Sent, l => l.Contains("BATCH", StringComparison.Ordinal));
    }

    [Fact]
    public void Follows_a_channel_to_its_new_name()
    {
        var t = Tester.Ready("draft/channel-rename");
        t.Server(":me!u@h JOIN #old", ":ann!u@h JOIN #old", ":ann!u@h RENAME #old #new :Better");
        Assert.Null(t.Session.Snapshot("#old"));
        Assert.Equal(2, t.Session.Snapshot("#new")!.Members.Length);
        Assert.Equal("Better", t.One<ChannelRenamedEvent>().Reason);
    }

    // ---- Who is around.

    [Theory]
    [InlineData("MONITOR=100", "MONITOR + ann,bob", ":s 730 me :ann!u@h", ":s 731 me :bob", ":s 731 me :ann")]
    [InlineData("WATCH=128", "WATCH +ann +bob", ":s 604 me ann u h 1 :is online", ":s 605 me bob * * 0 :is offline", ":s 601 me ann u h 1 :logged off")]
    [InlineData("", "ISON :ann bob", ":s 303 me :Ann", "", ":s 303 me :")]
    public void Watches_people_however_the_server_can(string rules, string request, string first, string second, string later)
    {
        var t = Tester.Ready("", rules);
        t.Do(t.Session.WatchFor(["ann", "bob"]));
        Assert.Equal([request], t.Sent);
        t.Server(first, second);
        t.Clock.Advance(TimeSpan.FromSeconds(61));
        t.Do(t.Session.Tick());
        t.Server(later, later.Contains("303", StringComparison.Ordinal) ? later : "");
        Assert.Equal(
            [("ann", true), ("bob", false), ("ann", false)], t.Events.OfType<PresenceEvent>().Select(p => (p.Nick, p.IsOnline)));
    }

    [Theory]
    [InlineData("WHOX", "WHO #a %tcuhnfar,717", ":s 354 me 717 #a u2 h2 ann G*B@ annacc :Ann Real")]
    [InlineData("", "WHO #a", ":s 352 me #a u2 h2 s ann G*B@ :0 Ann Real")]
    public void Learns_who_is_away_when_joining(string rules, string request, string line)
    {
        var t = Tester.Ready("away-notify", (rules + " BOT=B").Trim());
        t.Server(":me!u@h JOIN #a", ":s 353 me = #a :me @ann", ":s 366 me #a :End");
        Assert.Equal([request], t.Sent);
        t.Server(line, ":s 315 me #a :End");
        Assert.Empty(t.Events.OfType<ServerReplyEvent>());
        var ann = t.Session.Snapshot("#a")!.Members.Single(m => m.User.Nick == "ann").User;
        Assert.Equal((true, "h2", "Ann Real"), (ann.IsAway, ann.Host, ann.RealName));
        Assert.Equal((true, true), (ann.IsServerOperator, ann.IsBot));
        t.Server(line);
        Assert.Equal(rules == "WHOX" ? 0 : 1, t.Events.OfType<ServerReplyEvent>().Count());
    }

    // ---- Things particular servers do.

    [Fact]
    public void Topics_in_the_channel_list_lose_the_modes_some_servers_add()
    {
        var t = Tester.Ready();
        t.Session.Leaving([new IrcMessage("LIST")], null);
        t.Server(":s 322 me #a 5 :[+ntl 50] Real topic", ":s 322 me #b 5 :[not modes] topic");
        Assert.Equal(["Real topic", "[not modes] topic"], t.Events.OfType<ListedChannelEvent>().Select(c => c.Topic));
    }

    [Fact]
    public void An_old_refusal_after_getting_in_is_nothing_but_ours_is_told()
    {
        var t = Tester.Ready();
        t.Server(":s 433 me other :in use");
        Assert.Empty(t.Events);
        t.Do(t.Session.ChangeNick("taken"));
        t.Server(":s 447 me :Can not change nickname while on #a (+N)");
        Assert.Equal("taken", t.One<NickRefusedEvent>().Nick);
    }

    [Fact]
    public void An_unlabelled_copy_of_a_labelled_message_is_another_devices()
    {
        var t = Tester.Ready("echo-message batch labeled-response message-tags");
        var id = Assert.Single(t.Say("#a", "hi"));
        t.Server(":me!u@h PRIVMSG #a :hi", $"@label=s{id} :me!u@h PRIVMSG #a :hi");
        Assert.Equal([null, id], t.Events.OfType<MessageEvent>().Select(m => m.SendId));
    }

    [Theory]
    [InlineData("BOUNCER ADDNETWORK host=x;pass=hunter2;name=y")]
    [InlineData("ZNC *controlpanel Set Password ann hunter2")]
    [InlineData("REGISTER * * hunter2")]
    public void Secrets_of_bouncers_and_accounts_stay_out_of_logs(string line) =>
        Assert.DoesNotContain("hunter2", LineRedactor.Redact(line), StringComparison.Ordinal);

    [Fact]
    public async Task Refuses_a_line_the_server_would_cut()
    {
        await using var p = new Pretend();
        p.Network.Connect();
        await p.Arrive();
        await Assert.ThrowsAsync<ArgumentException>(() => p.Network.SendAsync(new IrcMessage("TOPIC", "#a", new string('x', 600))));
    }

    // ---- Found by reading the code again.

    [Fact]
    public void Watches_again_after_a_bouncer_finds_another_server()
    {
        var t = Tester.Ready("znc.in/self-message", "MONITOR=100");
        t.Do(t.Session.WatchFor(["ann"]));
        t.Clear();
        t.Server(":s 001 me :Welcome");
        Assert.Empty(t.Sent);
        t.Server(":s 005 me WATCH=100 :ok", ":s 376 me :End");
        Assert.Equal(["WATCH +ann"], t.Sent);
    }

    [Fact]
    public void Wants_no_more_of_a_nick_than_the_server_allows()
    {
        var t = new Tester();
        t.Do(t.Session.ChangeNick("abcdefghijkl"));
        t.Server(":s 001 abcdefghi :Hi", ":s 005 abcdefghi NICKLEN=9 :ok", ":s 376 abcdefghi :End");
        t.Clear();
        t.Clock.Advance(TimeSpan.FromSeconds(61));
        t.Do(t.Session.Tick());
        Assert.Empty(t.Sent);
    }

    [Fact]
    public void Keeps_quiet_when_only_typing_was_refused()
    {
        var t = Tester.Ready("message-tags");
        t.Do(t.Session.Type("#a", TypingState.Active));
        t.Server(":s 404 me #a :Cannot send to channel");
        Assert.Empty(t.Events);
        t.Say("#a", "hi");
        t.Clear();
        t.Server(":s 404 me #a :Cannot send to channel");
        t.One<SendFailedEvent>();
        t.Server(":s 404 me #a :Cannot send to channel");
        t.One<ServerReplyEvent>();
    }

    [Fact]
    public void Says_at_once_that_a_long_message_was_refused()
    {
        var t = new Tester();
        t.Server(
            ":s CAP * LS :batch message-tags draft/multiline=max-bytes=4096", ":s CAP * ACK :batch message-tags draft/multiline",
            ":s 001 me :Hi", ":s 376 me :End");
        t.Clear();
        var id = Assert.Single(t.Say("#a", "one\ntwo"));
        t.Server(":s FAIL BATCH MULTILINE_INVALID :Too long");
        Assert.Empty(t.Events.OfType<ServerReplyEvent>());

        // Shown when sent, as nothing would confirm it, and now known not to have arrived.
        Assert.Equal((id, "Too long"), (t.One<SendFailedEvent>().SendId, t.One<SendFailedEvent>().Detail));
    }

    [Fact]
    public void Gives_up_on_details_the_server_is_too_busy_for()
    {
        var t = Tester.Ready("away-notify");
        t.Server(":me!u@h JOIN #a", ":s 353 me = #a :me @ann", ":s 366 me #a :End", ":s 263 me WHO :Try again");
        t.Clear();
        t.Server(":s 352 me #a u2 h2 s ann G@ :0 Ann Real");
        t.One<ServerReplyEvent>();
    }

    [Fact]
    public async Task A_raw_nick_change_is_followed_up_like_any_other()
    {
        await using var p = new Pretend();
        p.Network.Connect();
        var server = await p.Arrive();
        await p.Network.SendAsync(new IrcMessage("nick", "taken"));
        await server.Expect("NICK taken");
        server.Send(":s 433 me taken :in use");
        Assert.Equal("taken", (await p.Next<NickRefusedEvent>()).Nick);
    }

    [Fact]
    public async Task Typing_is_not_said_late()
    {
        await using var p = new Pretend();
        p.Network.Connect();
        var server = await p.Accept();
        server.Send(":s CAP * LS :message-tags", ":s CAP * ACK :message-tags", ":s 001 me :Hi", ":s 376 me :End");
        await p.Next<ReadyEvent>();
        await p.Network.SetTypingAsync("#a", TypingState.Active);
        Assert.Contains("+typing=active", await server.Expect("@+typing"), StringComparison.Ordinal);
        await p.Network.SayAsync("#a", string.Join('\n', Enumerable.Repeat("x", 12)));
        await p.Network.SetTypingAsync("#a", TypingState.Active);
        await p.Settle();
        for (var i = 0; i < 12; i++)
        {
            await p.Pass(3);
        }

        var sent = server.Received();
        Assert.Equal(12, sent.Count(l => l.StartsWith("PRIVMSG", StringComparison.Ordinal)));
        Assert.DoesNotContain(sent, l => l.Contains("typing", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Our_own_clock_does_not_decide_what_was_missed()
    {
        await using var p = new Pretend();
        p.Network.Connect();
        const string Caps = "batch server-time znc.in/playback";
        async Task Arrive(PretendConnection server)
        {
            await server.Expect("USER");
            server.Send($":s CAP * LS :{Caps}", $":s CAP * ACK :{Caps}", ":s 001 me :Hi", ":s 376 me :End");
        }

        var server = await p.Accept();
        await Arrive(server);
        server.Send(":z PONG z " + (await server.Expect("PING"))[5..], "@time=2026-01-01T00:00:00.000Z :ann!u@h PRIVMSG me :hi");
        await p.Next<MessageEvent>();
        await p.Network.SayAsync("ann", "hello");
        await p.Next<MessageEvent>();
        server.Hang();
        await p.Next<DisconnectedEvent>();
        server = await p.AcceptLater();
        await Arrive(server);
        Assert.Equal("ZNC *playback PLAY * 1767225599.999999", await server.Expect("ZNC"));
    }

    [Fact]
    public void A_device_login_never_sends_the_password_unencrypted()
    {
        var t = new Tester(new LoginDetails { Account = "acc", Password = "pw", Device = "pc" }, isSecure: false);
        t.Server(":s CAP * LS :draft/persistence sasl=PLAIN", ":s CAP * ACK :draft/persistence sasl", "AUTHENTICATE +");
        Assert.DoesNotContain(t.Sent, l => l.StartsWith("AUTHENTICATE", StringComparison.Ordinal));
        Assert.Equal(LoginFailure.NotSafe, t.One<LoginFailedEvent>().Failure);
    }

    [Fact]
    public void History_before_a_time_starts_at_that_time()
    {
        var t = Tester.Ready(Modern);
        t.Do(t.Session.AskHistory("#a", HistoryRange.Before, new HistoryPoint(new DateTimeOffset(2026, 12, 25, 10, 0, 5, 250, TimeSpan.Zero)), 10).Effects);
        Assert.Equal("@label=q1 CHATHISTORY BEFORE #a timestamp=2026-12-25T10:00:05.250Z 10", t.Sent[^1]);
    }

    [Fact]
    public void Another_channels_history_is_not_the_answer()
    {
        var t = Tester.Ready(Modern);
        t.Do(t.Session.AskHistory("#a", HistoryRange.Latest, null, 10).Effects);
        t.Server(":s BATCH +1 chathistory #b", "@batch=1 :me!u@h PART #b :gone", ":s BATCH -1");
        Assert.Empty(t.Others);
        Assert.Equal((true, true, "#b"), (t.One<PartedEvent>().IsHistory, t.One<PartedEvent>().IsSelf, t.One<PartedEvent>().Channel));
        t.Server(":s BATCH +2 chathistory #A", ":s BATCH -2");
        Assert.IsType<AnswerEffect>(Assert.Single(t.Others));
    }

    [Fact]
    public async Task A_promise_of_encryption_ends_when_it_expires()
    {
        var promises = new MemorySecurePromiseStore();
        promises.Keep("irc.test", new SecurePromise(7000, TimeSpan.FromDays(1), new DateTimeOffset(2026, 12, 26, 11, 0, 0, TimeSpan.Zero)));
        await using var p = new Pretend(new NetworkSettings { Host = "irc.test", Nick = "me", UseTls = false, Port = 6667 }, promises);
        p.Network.Connect();
        var server = await p.Accept();
        Assert.Equal((6667, false), (server.Options.Port, server.Options.UseTls));
        Assert.Null(promises.Find("irc.test"));
    }

    [Fact]
    public async Task An_answer_that_cannot_be_written_does_not_end_the_connection()
    {
        await using var p = new Pretend(new NetworkSettings { Host = "irc.test", Nick = "me", CtcpReply = q => q.Argument });
        p.Network.Connect();
        var server = await p.Arrive();
        server.Send("::odd!u@h PRIVMSG me :\x01PING 1\x01", ":ann!u@h PRIVMSG me :still here");
        Assert.Equal("still here", (await p.Next<MessageEvent>()).Text);
        Assert.Contains(p.Seen, e => e is LineSkippedEvent);
        Assert.Single(await p.Network.SayAsync("#a", "a\0b"));
        Assert.Equal("PRIVMSG #a ab", await server.Expect("PRIVMSG"));
    }

    // ---- From the notes on how real servers differ.

    [Theory]
    [InlineData("439", "ann")]
    [InlineData("707", "ann")]
    [InlineData("477", "#elsewhere")]
    public void Tells_when_a_server_would_not_pass_a_message_on(string code, string target)
    {
        var t = Tester.Ready();
        var id = Assert.Single(t.Say(target, "hi"));
        t.Clear();
        t.Server($":s {code} me {target} :No");
        Assert.Equal(id, t.One<SendFailedEvent>().SendId);
        Assert.Single(t.Events);
        t.Server($":s {code} me #other :No");
        Assert.Equal(code == "707" ? 0 : 1, t.Events.OfType<JoinFailedEvent>().Count());
    }

    [Fact]
    public void A_label_ties_any_refusal_to_its_message()
    {
        var t = Tester.Ready("batch labeled-response echo-message message-tags");
        var id = Assert.Single(t.Say("#a", "hi"));
        t.Server($"@label=s{id} :s 599 me something odd :No");
        Assert.Equal((id, "No"), (t.One<SendFailedEvent>().SendId, t.One<SendFailedEvent>().Detail));
        t.Server("@label=other :s 599 me something odd :No");
        t.One<ServerReplyEvent>();
    }

    [Fact]
    public void A_name_soju_refuses_is_a_failed_login()
    {
        var t = new Tester();
        t.Server(":s CAP * LS :soju.im/bouncer-networks");
        t.Clear();
        t.Server(":s 432 * me :Names differ");
        Assert.Empty(t.Sent);
        Assert.Equal(SessionEnd.LoginFailed, Assert.IsType<EndEffect>(Assert.Single(t.Others)).Reason);
    }

    [Fact]
    public void Being_logged_in_already_is_no_failure_but_proves_nothing_before()
    {
        var details = new LoginDetails { Account = "acc", Password = "pw", IsOptional = true };
        var t = new Tester(details);
        t.Server(":s CAP * LS :cap-notify", ":s 001 me :Hi", ":s 376 me :End");
        t.Clear();
        t.Server(":s CAP me NEW :sasl=PLAIN", ":s CAP me ACK :sasl", ":s 907 me :Already");
        Assert.Empty(t.Events.OfType<LoginFailedEvent>());
        t.One<ServerReplyEvent>();

        t = new Tester(details);
        t.Server(":s CAP * LS :sasl=PLAIN", ":s CAP * ACK :sasl", ":s 907 * :Already");
        t.One<LoginFailedEvent>();
        Assert.Null(t.Session.Account);
    }

    [Fact]
    public void Copes_with_a_split_list_of_capabilities_that_does_not_say_so()
    {
        var t = new Tester();
        t.Server(":s CAP * LS :multi-prefix", ":s CAP * LS :extended-join", ":s CAP * ACK :multi-prefix");
        Assert.DoesNotContain("CAP END", t.Sent);
        t.Server(":s CAP * ACK :extended-join");
        Assert.Single(t.Sent, "CAP END");
    }

    [Fact]
    public async Task Asks_by_time_when_the_server_forgot_the_message()
    {
        await using var p = new Pretend();
        p.Network.Connect();
        var server = await p.Accept();
        server.Send($":s CAP * LS :{Modern}", $":s CAP * ACK :{Modern}", ":s 001 me :Hi", ":s 376 me :End");
        await p.Next<ReadyEvent>();
        var point = new HistoryPoint(new DateTimeOffset(2026, 12, 25, 10, 0, 5, 250, TimeSpan.Zero), "gone");
        async Task<HistoryPage> Get(params string[] lines)
        {
            var asked = p.Network.GetHistoryAsync("#a", HistoryRange.After, point);
            Assert.Equal("CHATHISTORY AFTER #a msgid=gone 100", await server.Expect("CHATHISTORY"));
            server.Send(":s BATCH +1 chathistory #a", ":s BATCH -1");
            Assert.Equal("CHATHISTORY AFTER #a timestamp=2026-12-25T10:00:04.999Z 100", await server.Expect("CHATHISTORY"));
            server.Send([":s BATCH +2 chathistory #a", .. lines, ":s BATCH -2"]);
            if (!lines.Any(l => l.EndsWith(":new", StringComparison.Ordinal)))
            {
                // Such a page says nothing about what is after it. So many questions have to wait for their turn.
                await p.Pass(5);
                Assert.Equal("CHATHISTORY AFTER #a timestamp=2026-12-25T10:00:05.250Z 100", await server.Expect("CHATHISTORY"));
                server.Send(":s BATCH +3 chathistory #a", ":s BATCH -3");
            }

            return await asked;
        }

        const string Older = "@batch=2;msgid=w;time=2026-12-25T10:00:05.100Z :ann!u@h PRIVMSG #a :older";
        const string Same = "@batch=2;msgid=gone;time=2026-12-25T10:00:05.250Z :ann!u@h PRIVMSG #a :same";
        var page = await Get(Older, Same, "@batch=2;msgid=x;time=2026-12-25T10:00:05.260Z :ann!u@h PRIVMSG #a :new");
        Assert.Equal("new", Assert.IsType<MessageEvent>(Assert.Single(page.Events)).Text);
        Assert.False(page.IsEnd);

        // Only what we know already means there is nothing newer.
        page = await Get(Older, Same);
        Assert.Empty(page.Events);
        Assert.True(page.IsEnd);
    }

    /// <summary>Whatever a server sends, in whatever order, nothing may escape and end the connection.</summary>
    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    public void Nothing_a_server_says_breaks_the_newer_parts(int seed)
    {
        const string Caps = "message-tags server-time batch labeled-response echo-message extended-join away-notify draft/chathistory "
            + "draft/event-playback draft/read-marker draft/message-redaction draft/multiline=max-bytes=500,max-lines=5 "
            + "draft/channel-rename draft/account-registration draft/persistence soju.im/bouncer-networks soju.im/search";
        var random = new Random(seed);
        var t = new Tester();
        t.Server($":s CAP * LS :{Caps}", $":s CAP * ACK :{Caps}", ":s 001 me :Hi", ":s 005 me MONITOR=5 WHOX :ok", ":s 376 me :End");
        string[] commands =
        [
            "PRIVMSG", "NOTICE", "TAGMSG", "JOIN", "PART", "QUIT", "NICK", "KICK", "TOPIC", "MODE", "REDACT", "MARKREAD", "RENAME", "BOUNCER",
            "REGISTER", "VERIFY", "PERSISTENCE", "CHATHISTORY", "FAIL", "BATCH", "BATCH", "BATCH", "ACK", "PONG", "001", "005", "263", "303",
            "CLIENTCERT", "READ", "METADATA", "WALLOPS", "AUTHENTICATE", "400", "421", "470", "477", "734", "512", "774", "311", "312", "318",
            "324", "906", "315", "322", "352", "354", "366", "353", "376", "404", "433", "437", "601", "604", "730", "731",
        ];
        string[] words =
        [
            "#a", "#b", "me", "ann", "*", "", "+1", "-1", "+2", "-2", "chathistory", "draft/multiline", "draft/chathistory-targets",
            "soju.im/search", "netsplit", "TARGETS", "NETWORK", "42", "a=b;c;=;state=x", "timestamp=2026-12-25T10:00:00.000Z", "timestamp=",
            "+o-v", "+k", "NICK", "SUB", "SYNC", "CREATE", "LIST", "EXTBAN=~,q", "MODES=", "labeled-response", "netjoin", "717", "BATCH", "CHATHISTORY", "SUCCESS", "\u0001ACTION x\x01", "@#a", "MONITOR=0", "WATCH", "CASEMAPPING=ascii", "PREFIX=",
            "NICKLEN=0", "CHATHISTORY=-5", "MSGREFTYPES=", "CLIENTTAGDENY=*",
        ];
        string[] tags =
        [
            "", "", "@batch=1 ", "@batch=2 ", "@batch=1;msgid=x;+reply=y;+draft/react=z ", "@+typing=active ", "@label=s1 ", "@label=s2;batch=1 ", "@label=q1 ", "@label=q2;batch=2 ",
            "@time=2026-12-25T10:00:00.000Z;draft/chathistory-end ", "@time=nonsense;batch=2;draft/multiline-concat ", "@+channel-context=#a ",
        ];
        for (var i = 0; i < 20_000; i++)
        {
            var line = tags[random.Next(tags.Length)] + (random.Next(4) == 0 ? "" : random.Next(3) == 0 ? ":me!u@h " : ":ann!u@h ")
                + commands[random.Next(commands.Length)];
            for (var p = random.Next(5); p > 0; p--)
            {
                line += " " + words.Where(w => w.Length > 0).ElementAt(random.Next(words.Length - 1));
            }

            line += " :" + words[random.Next(words.Length)];
            Assert.True(IrcMessage.TryParse(line, out var message), line);
            Run(line, () => t.Session.Receive(message));
            if (i % 20 == 0)
            {
                Run("say", () => t.Session.Say("#a", "one\ntwo", MessageKind.Message, "m").Effects);
                Run("tick", t.Session.Tick);
                Run("type", () => t.Session.Type("#a", (TypingState)random.Next(3)));
                Run("watch", () => t.Session.WatchFor(["ann", "bob"]));
                t.Clock.Advance(TimeSpan.FromSeconds(random.Next(20)));
                if (t.Session.Has("draft/chathistory"))
                {
                    Run("ask", () => t.Session.AskHistory("#a", HistoryRange.Latest, null, 50).Effects);
                }
            }
        }

        // Every request was answered one way or another.
        Run("lost", () => t.Session.ConnectionLost());
        Assert.Equal(1000, t.Others.OfType<AnswerEffect>().Select(a => a.Id).Distinct().Count());

        void Run(string what, Func<System.Collections.Immutable.ImmutableArray<SessionEffect>> action)
        {
            var error = Record.Exception(() =>
            {
                foreach (var effect in action())
                {
                    if (effect is SendEffect send)
                    {
                        Assert.All(send.Lines, l => l.ToLine());
                    }
                    else if (effect is RaiseEffect raise)
                    {
                        Assert.IsNotType<LineSkippedEvent>(raise.Event);
                    }
                    else
                    {
                        t.Others.Add(effect);
                    }
                }
            });
            Assert.True(error is null, $"seed {seed}, {what}: {error}");
        }
    }
}
