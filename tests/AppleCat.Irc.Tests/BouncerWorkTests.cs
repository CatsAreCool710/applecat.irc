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

using AppleCat.Irc.Net;
using AppleCat.Irc.Protocol;
using AppleCat.Irc.Session;

namespace AppleCat.Irc.Tests;

/// <summary>Looking after a bouncer's networks and channels, and what goes with being on several devices.</summary>
public sealed class BouncerWorkTests
{
    private const string Soju = "batch soju.im/bouncer-networks soju.im/bouncer-networks-notify";

    [Fact]
    public async Task Adds_changes_and_removes_a_network_of_soju()
    {
        await using var p = new Pretend();
        p.Network.Connect();
        var server = await p.Accept();
        await server.Expect("USER");
        server.Send($":s CAP * LS :{Soju}", $":s CAP * ACK :{Soju}", ":s 001 me :Hi", ":s 376 me :End");
        await p.Next<ReadyEvent>();

        var adding = p.Network.AddBouncerNetworkAsync(new Dictionary<string, string> { ["host"] = "irc.example.org", ["name"] = "My net" });
        Assert.Equal(@"BOUNCER ADDNETWORK host=irc.example.org;name=My\snet", await server.Expect("BOUNCER"));

        // Asked while the first is still open: it waits its turn, so that answers can't be mixed up.
        var changing = p.Network.ChangeBouncerNetworkAsync("7", new Dictionary<string, string> { ["port"] = "cat" });
        server.Send(":s BOUNCER ADDNETWORK 44");
        Assert.Equal("44", await adding);
        Assert.Equal("BOUNCER CHANGENETWORK 7 port=cat", await server.Expect("BOUNCER"));
        server.Send(":s FAIL BOUNCER INVALID_ATTRIBUTE CHANGENETWORK 7 port :Invalid attribute value");
        var refused = await Assert.ThrowsAsync<RequestFailedException>(() => changing);
        Assert.Equal(("INVALID_ATTRIBUTE", "Invalid attribute value (port)"), (refused.Code, refused.Message));

        var removing = p.Network.RemoveBouncerNetworkAsync("7");
        await server.Expect("BOUNCER DELNETWORK 7");
        server.Send(":s BOUNCER DELNETWORK 7");
        await removing;
    }

    [Fact]
    public async Task Says_so_when_there_is_no_bouncer()
    {
        await using var p = new Pretend();
        p.Network.Connect();
        await p.Arrive();
        await Assert.ThrowsAsync<RequestFailedException>(() => p.Network.RemoveBouncerNetworkAsync("7"));
        await Assert.ThrowsAsync<RequestFailedException>(() => p.Network.DetachAsync("#a"));
    }

    [Theory]
    [InlineData(Soju, "PART #a detach")]
    [InlineData("batch znc.in/playback", "DETACH #a")]
    public void Detaches_a_channel(string capabilities, string line)
    {
        var t = Tester.Ready(capabilities);
        t.Do(t.Session.Detach("#a"));
        Assert.Equal([line], t.Sent);
    }

    [Fact]
    public void Asks_znc_for_what_was_said_while_detached()
    {
        var t = Tester.Ready("batch server-time znc.in/playback");
        t.Do(t.Session.AskPlayback(null));

        // ZNC joins us to everything as we connect, which the first question covers.
        t.Server(":me!u@h JOIN #a", ":me!u@h JOIN #b");
        Assert.DoesNotContain(t.Sent, s => s.Contains("PLAY #", StringComparison.Ordinal));
        t.Server(":irc.znc.in PONG irc.znc.in applecat-played", "@time=2026-12-26T12:00:00.500Z :me!u@h PART #a");
        t.Clear();
        t.Server(":me!u@h JOIN #A");
        Assert.Equal("ZNC *playback PLAY #A 1798286400.500", Assert.Single(t.Sent));

        // One that was detached before we came: everything ZNC has.
        t.Clear();
        t.Server(":me!u@h JOIN #c");
        Assert.Equal("ZNC *playback PLAY #c 0", Assert.Single(t.Sent));
    }

    [Theory]
    [InlineData("extended-monitor away-notify", "extended-monitor")]
    [InlineData("draft/extended-monitor away-notify", "draft/extended-monitor")]
    public void Hears_of_friends_outside_our_channels(string capabilities, string asked)
    {
        var t = new Tester();
        t.Server($":s CAP * LS :{capabilities}");
        Assert.Contains(t.Sent, s => s.StartsWith("CAP REQ", StringComparison.Ordinal) && s.Contains(asked, StringComparison.Ordinal));

        t = Tester.Ready(capabilities, "MONITOR=100");
        t.Do(t.Session.WatchFor(["Ann"]));
        t.Server(":s 730 me :Ann!u@h", ":eve!u@h AWAY :Out", ":ann!u@h AWAY :Lunch", ":ann!u@h AWAY");
        var changes = t.Events.OfType<UserChangedEvent>().ToList();
        Assert.Equal(["Lunch", null], changes.Select(c => c.AwayReason));
        Assert.Equal((false, true, false), (changes[0].Before.IsAway, changes[0].After.IsAway, changes[1].After.IsAway));

        // Gone and back again: nothing is known any more.
        t.Clear();
        t.Server(":ann!u@h AWAY :Bed", ":s 731 me :Ann", ":s 730 me :Ann!u@h", ":ann!u@h AWAY");
        Assert.Single(t.Events.OfType<UserChangedEvent>());
    }

    [Theory]
    [InlineData("extended-monitor away-notify", false)]
    [InlineData("away-notify", true)]
    public void A_friend_can_come_back_after_we_part(string capabilities, bool ask)
    {
        var t = Tester.Ready(capabilities, "MONITOR=100");
        t.Do(t.Session.WatchFor(["Ann"]));
        t.Server(":s 730 me :ann!u@h", ":me!u@h JOIN #a", ":ann!u@h JOIN #a", ":ann!u@h AWAY :Lunch", ":me!u@h PART #a");
        if (ask)
        {
            t.Do(t.Session.Tick());
            Assert.Equal("WHOIS Ann", t.Sent[^1]);
            t.Server(":s 311 me ann u h * :Ann", ":s 318 me ann :End");
        }
        else
        {
            t.Server(":ann!u@h AWAY");
        }

        Assert.Equal([true, false], t.Events.OfType<UserChangedEvent>().Select(c => c.After.IsAway));
        Assert.Empty(t.Session.WhoIsAway().People);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void A_friend_takes_their_away_time_with_them(bool joinedFirst)
    {
        var t = Tester.Ready("extended-monitor away-notify", "MONITOR=100");
        t.Do(t.Session.WatchFor(["ann"]));
        t.Server(":me!u@h JOIN #a", joinedFirst ? ":ann!u@h JOIN #a" : "", ":s 730 me :ann!u@h",
            ":ann!u@h AWAY :Lunch", joinedFirst ? ":ann!u@h PART #a" : ":ann!u@h JOIN #a", ":ann!u@h AWAY", joinedFirst ? "" : ":ann!u@h PART #a");
        t.Clock.Advance(TimeSpan.FromMinutes(10));
        t.Server(":ann!u@h AWAY :Out");
        var changes = t.Events.OfType<UserChangedEvent>().ToList();
        Assert.Equal(["Lunch", null, "Out"], changes.Select(c => c.AwayReason));
        Assert.Equal(t.Clock.GetUtcNow(), changes[^1].After.Away!.Since);
        Assert.True(changes[^1].After.Away!.IsExact);
    }

    [Theory]
    [InlineData("NICK sue")]
    [InlineData("QUIT :Bye")]
    public void Someone_taking_a_friends_nick_does_not_keep_their_away(string change)
    {
        var t = Tester.Ready("extended-monitor away-notify", "MONITOR=100");
        t.Do(t.Session.WatchFor(["ann"]));
        t.Server(":s 730 me :ann!u@h", ":ann!u@h AWAY :Out", ":me!u@h JOIN #a", ":ann!u@h JOIN #a", ":ann!u@h " + change);
        Assert.False(t.Session.WhoIsAway().People.ContainsKey("ann"));
    }

    [Fact]
    public void A_friend_keeps_their_away_under_another_watched_nick()
    {
        var t = Tester.Ready("extended-monitor away-notify", "MONITOR=100");
        t.Do(t.Session.WatchFor(["ann", "sue"]));
        t.Server(":s 730 me :ann!u@h", ":me!u@h JOIN #a", ":ann!u@h JOIN #a", ":ann!u@h AWAY :Out",
            ":ann!u@h NICK Sue", ":s 731 me :ann", ":s 730 me :Sue!u@h", ":Sue!u@h PART #a");
        Assert.Equal("Sue", Assert.Single(t.Session.WhoIsAway().People).Key);
        t.Do(t.Session.WatchFor(["ann"]));
        Assert.Empty(t.Session.WhoIsAway().People);
    }

    [Theory]
    [InlineData("MONITOR=100", "MONITOR + ann", ":s 730 me :ann!u@h", ":s 731 me :ann")]
    [InlineData("WATCH=100", "WATCH +ann", ":s 604 me ann u h 1 :online", ":s 601 me ann u h 1 :offline")]
    public void A_server_can_start_watching_friends_after_its_greeting(string rules, string request, string here, string gone)
    {
        var t = Tester.Ready();
        t.Do(t.Session.WatchFor(["ann"]));
        t.Server(":s 303 me :ann");
        Assert.True(t.One<PresenceEvent>().IsOnline);
        t.Clear();
        t.Server($":s 005 me {rules} :ok", $":s 005 me {rules} :ok", here);
        Assert.Equal([request], t.Sent);
        Assert.Empty(t.Events.OfType<PresenceEvent>());
        t.Server(gone);
        Assert.False(t.One<PresenceEvent>().IsOnline);
    }

    [Fact]
    public void Watching_adjusts_to_a_new_limit_and_stops_when_withdrawn()
    {
        var t = Tester.Ready("", "MONITOR=1");
        t.Do(t.Session.WatchFor(["ann", "bob"]));
        t.Server(":s 730 me :ann!u@h", ":s 303 me :bob");
        t.Clear();
        t.Server(":s 005 me MONITOR=2 :ok", ":s 730 me :ann!u@h,bob!u@h");
        Assert.Equal(["MONITOR + ann,bob"], t.Sent);
        Assert.Empty(t.Events.OfType<PresenceEvent>());
        t.Clear();
        t.Server(":s 005 me MONITOR=1 :ok", ":s 303 me :bob");
        Assert.Contains("MONITOR + ann", t.Sent);
        Assert.Contains("ISON bob", t.Sent);
        Assert.Empty(t.Events.OfType<PresenceEvent>());
        t.Clear();
        t.Server(":s 005 me -MONITOR :ok", ":s 303 me :bob");
        Assert.Equal(["ISON :ann bob"], t.Sent);
        var change = t.One<PresenceEvent>();
        Assert.Equal(("ann", false), (change.Nick, change.IsOnline));
    }

    [Fact]
    public void A_refused_monitor_is_tried_again_at_the_next_rules()
    {
        var t = Tester.Ready("", "MONITOR=100");
        t.Do(t.Session.WatchFor(["ann"]));
        t.Clear();
        t.Server(":s 421 me monitor :Unknown command");
        Assert.Equal(["ISON ann"], t.Sent);
        t.Server(":s 303 me :ann");
        Assert.True(t.One<PresenceEvent>().IsOnline);
        t.Clear();
        t.Do(t.Session.WatchFor(["ann", "bob"]));
        Assert.Equal(["ISON :ann bob"], t.Sent);
        t.Server(":s 303 me :ann bob");
        Assert.Equal("bob", t.One<PresenceEvent>().Nick);
        t.Clear();
        t.Server(":s 005 me MONITOR=100 :ok", ":s 730 me :ann!u@h,bob!u@h");
        Assert.Equal(["MONITOR + ann,bob"], t.Sent);
        Assert.Empty(t.Events.OfType<PresenceEvent>());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void A_second_greeting_can_end_late_or_never(bool late)
    {
        var t = Tester.Ready("", "MONITOR=100");
        t.Do(t.Session.WatchFor(["ann"]));
        t.Clear();
        t.Server(":s 001 me :Welcome", ":s 005 me MONITOR=100 :ok");
        Assert.Empty(t.Sent);
        if (late)
        {
            t.Clock.Advance(TimeSpan.FromSeconds(9));
            t.Do(t.Session.Tick());
            Assert.Empty(t.Sent);
            t.Clock.Advance(TimeSpan.FromSeconds(2));
            t.Do(t.Session.Tick());
            Assert.Equal(["MONITOR + ann"], t.Sent);
        }

        t.Server(":s 376 me :End");
        Assert.Equal(["MONITOR + ann"], t.Sent);
        t.Clock.Advance(TimeSpan.FromSeconds(11));
        t.Do(t.Session.Tick());
        Assert.Equal(["MONITOR + ann"], t.Sent);
        Assert.Empty(t.Events.OfType<ReadyEvent>());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void The_users_ison_can_go_before_a_check_for_friends(bool overtakes)
    {
        var t = Tester.Ready();
        t.Do(t.Session.WatchFor(["ann"]));
        t.Server(":s 303 me :ann");
        t.Clear();
        t.Clock.Advance(TimeSpan.FromSeconds(61));
        var due = overtakes ? t.Session.Tick() : [];
        t.Session.Leaving([new IrcMessage("ison", "bob")], null);
        t.Do(overtakes ? due : t.Session.Tick());
        Assert.Contains("ISON ann", t.Sent);
        t.Server(":s 303 me :", ":s 303 me :ann");
        Assert.Empty(t.Events.OfType<PresenceEvent>());
        var reply = t.One<ServerReplyEvent>();
        Assert.Equal(("303", ""), (reply.Code, reply.Text));
    }

    [Fact]
    public void A_slow_answer_about_friends_has_two_minutes_from_sending()
    {
        var t = Tester.Ready();
        var queued = t.Session.WatchFor(["ann"]);
        t.Clock.Advance(TimeSpan.FromSeconds(121));
        t.Do(t.Session.Tick());
        Assert.Empty(t.Sent);
        t.Do(queued);
        t.Clock.Advance(TimeSpan.FromSeconds(61));
        t.Do(t.Session.Tick());
        Assert.Equal(["ISON ann"], t.Sent);
        t.Server(":s 303 me :ann");
        Assert.True(t.One<PresenceEvent>().IsOnline);
        t.Clear();
        t.Clock.Advance(TimeSpan.FromSeconds(61));
        t.Do(t.Session.Tick());
        Assert.Contains("ISON ann", t.Sent);
        t.Clear();
        t.Clock.Advance(TimeSpan.FromMinutes(2));
        t.Do(t.Session.Tick());
        Assert.Contains("ISON ann", t.Sent);
        t.Server(":s 303 me :");
        Assert.False(t.One<PresenceEvent>().IsOnline);
    }

    [Fact]
    public void A_change_of_rules_does_not_mix_up_the_ison_answers_on_the_way()
    {
        var t = Tester.Ready();
        t.Session.Leaving([new IrcMessage("ISON", "bob")], null);
        t.Do(t.Session.WatchFor(["ann", "bob"]));
        t.Server(":s 005 me MONITOR=1 :ok");
        Assert.Equal(["ISON :ann bob", "MONITOR + ann", "ISON bob"], t.Sent);
        t.Clear();
        t.Server(":s 303 me :", ":s 303 me :", ":s 303 me :bob");
        Assert.Equal("", t.One<ServerReplyEvent>().Text);
        var change = t.One<PresenceEvent>();
        Assert.Equal(("bob", true), (change.Nick, change.IsOnline));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Watching_has_room_for_a_thousand_nicks_including_one_we_want_back(bool wantsNick)
    {
        var t = new Tester(otherNicks: ["me2"]);
        var nick = wantsNick ? "me2" : "me";
        t.Server(wantsNick ? ":s 433 * me :in use" : "", $":s 001 {nick} :Hi", $":s 005 {nick} MONITOR :ok", $":s 376 {nick} :End");
        var friends = Enumerable.Range(1, 1001).Select(i => "n" + i).ToList();
        t.Do(t.Session.WatchFor([.. friends]));
        var sent = t.Sent.Where(l => l.StartsWith("MONITOR + ", StringComparison.Ordinal)).SelectMany(l => l["MONITOR + ".Length..].Split(','));
        Assert.Equal(wantsNick ? friends.Take(999).Prepend("me") : friends.Take(1000), sent);
        const int limit = IrcNetwork.MostWatched;
        Assert.Equal(1000, limit);
    }

    [Theory]
    [InlineData("", false)]
    [InlineData("WHOX", false)]
    [InlineData("", true)]
    [InlineData("WHOX", true)]
    public void Only_remembers_away_from_who_when_the_server_will_say_when_they_return(string rules, bool tellsAway)
    {
        var t = Tester.Ready(tellsAway ? "account-notify away-notify" : "account-notify", rules);
        t.Server(":me!u@h JOIN #a", ":s 353 me = #a :me ann", ":s 366 me #a :End");
        Assert.StartsWith("WHO #a", Assert.Single(t.Sent), StringComparison.Ordinal);
        t.Server(rules == "WHOX" ? ":s 354 me 717 #a u h ann G abc :Ann" : ":s 352 me #a u h s ann G :0 Ann", ":s 315 me #a :End");
        var ann = t.Session.Snapshot("#a")!.Members.Single(m => m.User.Nick == "ann").User;
        Assert.Equal(tellsAway, ann.IsAway);
        Assert.Equal("Ann", ann.RealName);
    }

    [Theory]
    [InlineData("draft/pre-away")]
    [InlineData("batch")]
    public async Task Stays_away_after_a_lost_connection(string capabilities)
    {
        await using var p = new Pretend();
        p.Network.Connect();
        async Task<PretendConnection> Arrive(PretendConnection server)
        {
            await server.Expect("USER");
            server.Send($":s CAP * LS :{capabilities}", $":s CAP * ACK :{capabilities}", ":s 001 me :Hi", ":s 376 me :End");
            await p.Next<ReadyEvent>();
            return server;
        }

        var server = await Arrive(await p.Accept());
        await p.Network.SendAsync(new IrcMessage("AWAY", "Out for lunch"));
        await server.Expect("AWAY");
        server.Hang();
        await p.Next<DisconnectedEvent>();
        server = await Arrive(await p.AcceptLater());
        Assert.Equal("AWAY :Out for lunch", await server.Expect("AWAY"));

        // Back is back: the next line after a reconnect is the one we send.
        await p.Network.SendAsync(new IrcMessage("AWAY"));
        await server.Expect("AWAY");
        server.Hang();
        await p.Next<DisconnectedEvent>();
        server = await Arrive(await p.AcceptLater());
        await p.Network.SendAsync(new IrcMessage("AWAY", "again"));
        Assert.Equal("AWAY again", await server.Expect("AWAY"));
    }

    [Fact]
    public void Gathers_lists_of_bans_and_the_like()
    {
        var t = Tester.Ready();
        t.Server(":me!u@h JOIN #Cats");
        t.Clear();
        t.Server(
            ":s 367 me #cats *!*@bad.test ann!u@h 1798286400", ":s 367 me #cats eve!*@*", ":s 368 me #cats :End",
            ":s 349 me #cats :End", ":s 728 me #cats q *!*@loud.test ann 1798286400", ":s 729 me #cats q :End");
        var lists = t.Events.OfType<ChannelListEvent>().ToList();
        Assert.Equal([('b', 2), ('e', 0), ('q', 1)], lists.Select(l => (l.Mode, l.Entries.Length)));
        Assert.All(lists, l => Assert.Equal("#Cats", l.Channel));
        Assert.Equal(new ChannelListEntry("*!*@bad.test", "ann!u@h", DateTimeOffset.FromUnixTimeSeconds(1798286400)), lists[0].Entries[0]);
        Assert.Equal(new ChannelListEntry("eve!*@*", null, null), lists[0].Entries[1]);
        Assert.Equal("*!*@loud.test", lists[2].Entries[0].Mask);
        Assert.Empty(t.Events.OfType<ServerReplyEvent>());
    }

    [Fact]
    public void A_refused_list_of_channels_ends()
    {
        var t = Tester.Ready();
        t.Server(":s 263 me LIST :Try again later");
        Assert.Equal("Try again later", t.One<ServerReplyEvent>().Text);
        t.One<ListEndedEvent>();
    }
}
