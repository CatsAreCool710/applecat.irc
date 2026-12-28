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

/// <summary>What a second reader of the whole library found.</summary>
public sealed class OutsideAuditTests
{
    private static CancellationToken Stop => TestContext.Current.CancellationToken;

    [Fact]
    public async Task A_channel_added_while_connected_is_joined_at_once()
    {
        await using var p = new Pretend(Pretend.Settings("#a"));
        p.Network.Connect();
        var server = await p.Arrive();
        Assert.Equal("JOIN #a", await server.Expect("JOIN"));
        await p.Network.JoinAsync("#mine");
        await server.Expect("JOIN #mine");

        // The one asked for by hand is on its way already.
        p.Network.UpdateSettings(Pretend.Settings("#a", "#mine", "#b"));
        Assert.Equal("JOIN #b", await server.Expect("JOIN"));
    }

    [Fact]
    public async Task No_more_channels_in_one_line_than_the_server_takes()
    {
        var settings = Pretend.Settings() with { Channels = [new("#a", null), new("#b", "key"), new("#c", null)] };
        await using var p = new Pretend(settings);
        p.Network.Connect();
        var server = await p.Accept();
        await server.Expect("USER");
        server.Send(":s CAP * LS :", ":s 001 me :Hi", ":s 005 me CHANTYPES=# TARGMAX=JOIN:1,PRIVMSG:4 :ok", ":s 376 me :End");
        Assert.Equal(["JOIN #b key", "JOIN #a", "JOIN #c"], [await server.Expect("JOIN"), await server.Expect("JOIN"), await server.Expect("JOIN")]);
    }

    [Fact]
    public async Task Keys_stay_with_the_network_they_are_for()
    {
        await using var p = new Pretend(Pretend.Settings("#a") with { Channels = [new("#a", "oldkey")] });
        p.Network.Connect();
        var server = await p.Arrive();
        await server.Expect("JOIN #a oldkey");
        server.Send(":me!u@h JOIN #a", ":me!u@h JOIN #more", ":x!u@h MODE #a +k newkey");
        await p.Next<ChannelModeChangedEvent>();
        p.Network.UpdateSettings(Pretend.Settings("#b") with { Host = "other.test" });

        // What still happens on the old one is nothing for the new one.
        server.Send(":me!u@h JOIN #late");
        await p.Next<JoinedEvent>(j => j.Channel == "#late");
        server.Hang();
        var other = await p.AcceptLater();
        await other.Expect("USER");
        other.Send(":s CAP * LS :", ":s 001 me :Hi", ":s 005 me CHANTYPES=# :ok", ":s 376 me :End");
        Assert.Equal("JOIN #b", await other.Expect("JOIN"));
        await p.Network.SendAsync(new IrcMessage("TIME"));
        await other.Expect("TIME");
        Assert.Single(other.Transcript, l => l.StartsWith("JOIN", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_new_login_waits_for_the_encryption_that_came_with_it()
    {
        var plain = Pretend.Settings("#a") with { UseTls = false, Port = 6667, ArrivalDelay = TimeSpan.FromSeconds(5) };
        await using var p = new Pretend(plain);
        p.Network.Connect();
        var server = await p.Arrive();
        p.Network.UpdateSettings(plain with
        {
            UseTls = true,
            Port = 6697,
            CommandsOnConnect = ["PRIVMSG NickServ :IDENTIFY hunter2"],
            Channels = [new("#a", null), new("#k", "secretkey")],
        });
        await p.Settle();
        await p.Pass(7);
        Assert.Equal("JOIN #a", await server.Expect("JOIN"));
        Assert.DoesNotContain(server.Transcript, l => l.Contains("hunter2", StringComparison.Ordinal) || l.Contains("secretkey", StringComparison.Ordinal));
        server.Hang();
        server = await p.AcceptLater();
        Assert.True(server.Options.UseTls);
        await server.Expect("USER");
        server.Send(":s CAP * LS :", ":s 001 me :Hi", ":s 005 me CHANTYPES=# :ok", ":s 376 me :End");
        await p.Next<ReadyEvent>();
        await p.Pass(6);
        await server.Expect("PRIVMSG NickServ");
    }

    [Fact]
    public async Task A_key_is_known_under_every_spelling_of_the_channel()
    {
        await using var p = new Pretend();
        p.Network.Connect();
        var server = await p.Arrive();
        await p.Network.JoinAsync("#room[1]", "key");
        await server.Expect("JOIN #room[1] key");
        server.Send(":me!u@h JOIN #room{1}");
        await p.Next<JoinedEvent>();
        server.Hang();
        server = await p.AcceptLater();
        await server.Expect("USER");
        server.Send(":s CAP * LS :", ":s 001 me :Hi", ":s 005 me CHANTYPES=# :ok", ":s 376 me :End");
        Assert.Equal("JOIN #room{1} key", await server.Expect("JOIN"));
    }

    [Fact]
    public async Task A_connection_that_cannot_be_written_to_is_over()
    {
        await using var p = new Pretend();
        p.Network.Connect();
        var server = await p.Arrive();
        server.WritingFails = new IOException("The cable is out.");
        await p.Network.SayAsync("ann", "hi");
        for (var i = 0; i < 20 && p.Network.State == ConnectionState.Connected; i++)
        {
            // It goes on sending, which mustn't make it seem alive.
            server.Send(":ann!u@h PRIVMSG me :hello?");
            await p.Pass(1);
        }

        var lost = await p.Next<DisconnectedEvent>();
        Assert.Equal((DisconnectReason.Lost, "The cable is out."), (lost.Reason, lost.Detail));
        Assert.NotNull(lost.RetryIn);
    }

    [Fact]
    public async Task An_answer_in_small_letters_is_an_answer()
    {
        await using var p = new Pretend();
        p.Network.Connect();
        var server = await p.Arrive();
        p.Network.CheckNow();
        var ping = await server.Expect("PING");
        server.Send(":s pong s " + ping[5..]);
        await p.Next<LagEvent>();
    }

    [Fact]
    public void Old_messages_do_not_change_who_we_are_now()
    {
        var t = Tester.Ready("draft/chathistory batch server-time message-tags");
        t.Server(":me!now@new.host JOIN #a");
        t.Do(t.Session.AskHistory("#a", HistoryRange.Latest, null, 10).Effects);
        t.Server(":s BATCH +1 chathistory #a", "@batch=1;time=2025-01-01T00:00:00.000Z :me!then@old.host PRIVMSG #a :hi", ":s BATCH -1");
        t.Clear();
        var (ids, effects) = t.Session.Say("#a", "now", MessageKind.Message);
        t.Do(effects);
        t.Do(t.Session.Written(ids[0]));
        Assert.Equal("new.host", t.One<MessageEvent>().Sender.Host);
    }

    [Fact]
    public void Who_comes_and_goes_while_the_list_arrives_is_in_it_as_they_are_then()
    {
        var t = Tester.Ready("", "PREFIX=(ov)@+");
        t.Server(":me!u@h JOIN #a", ":s 353 me = #a :@me pat +sue kim bob", ":s 366 me #a :End");
        t.Clear();
        t.Server(":s 353 me = #a :@me pat +sue kim bob", ":pat!u@h PART #a", ":new!u@h JOIN #a", ":kim!u@h NICK kay", ":me!u@h MODE #a +v-v bob sue", ":s 366 me #a :End");
        Assert.Equal(["bob+", "kay", "me@", "new", "sue"], t.One<MembersEvent>().Members.Select(m => m.User.Nick + m.Status).Order(StringComparer.Ordinal));
    }

    [Fact]
    public void Lists_of_nicks_are_measured_in_bytes()
    {
        var t = Tester.Ready("", "MONITOR=100 UTF8ONLY");
        string[] friends = [.. Enumerable.Range(10, 70).Select(i => "\u65e5\u672c" + i)];
        t.Do(t.Session.WatchFor([.. friends]));
        var lines = t.Sent.Where(l => l.StartsWith("MONITOR +", StringComparison.Ordinal)).ToList();
        Assert.All(lines, l => Assert.InRange(Encoding.UTF8.GetByteCount(l), 1, 510));
        Assert.Equal(friends, lines.SelectMany(l => l["MONITOR + ".Length..].Split(',')));
    }

    [Theory]
    [InlineData("65535", null, "*!*@65535")]
    [InlineData("1.2.3", null, "*!*@1.2.3")]
    [InlineData("a.b.example.com", "irc.other.net", "*!*@*.b.example.com")]
    [InlineData("ann.staff.example.com", "irc.example.com", "*!*@ann.staff.example.com")]
    [InlineData("ann.staff.example.co.uk", "irc.example.co.uk", "*!*@ann.staff.example.co.uk")]
    [InlineData("ann.dsl.other.co.uk", "irc.example.co.uk", "*!*@*.dsl.other.co.uk")]
    public void A_ban_on_a_domain_never_fits_everyone(string host, string? server, string mask) =>
        Assert.Equal(mask, ServerRules.Default.BanMask(new UserInfo("ann", "u", host), BanKind.Domain, server));

    [Fact]
    public void Only_a_character_that_was_cut_is_left_out()
    {
        var old = TextEncodings.Get("windows-1252");
        var start = ":ann!u@h PRIVMSG #a :" + new string('x', 400);
        Assert.Equal(start + "\u00e9!", TextEncodings.Decode(old.GetBytes(start + "\u00e9!"), old));
        Assert.Equal(start + "\u00e9", TextEncodings.Decode(old.GetBytes(start + "\u00e9"), old));
        byte[] cut = [.. Encoding.UTF8.GetBytes(start + "\u00e9"), 0xE6, 0x97];
        Assert.Equal(start + "\u00e9", TextEncodings.Decode(cut, old));
    }

    [Theory]
    [InlineData("SEND f.bin 1.2.3.4 0 100 77T")]
    [InlineData("TSEND f.bin 1.2.3.4 5000 100")]
    [InlineData("SEND f.bin 1.2.3.4 5000 100")]
    public void The_way_of_sending_that_was_agreed_on_goes_into_the_answer(string text)
    {
        Assert.True(DccMessage.TryParse(text, out var offer));
        Assert.True(DccMessage.TryParse(offer.ToString(), out var again));
        Assert.Equal((offer.IsTurbo, offer.Token), (again.IsTurbo, again.Token));
        Assert.Equal(text.Contains('T', StringComparison.Ordinal) && !text.StartsWith("SEND f.bin 1.2.3.4 5000", StringComparison.Ordinal), offer.IsTurbo);
    }

    [Theory]
    [InlineData(200, true)]
    [InlineData(201, false)]
    public async Task A_file_of_unknown_size_may_be_just_as_big_as_allowed(int size, bool isFine)
    {
        using var connection = new MemoryStream(new byte[size]);
        using var file = new MemoryStream();
        var receiving = DccConnection.ReceiveAsync(connection, file, null, 200, isTurbo: true, null, Stop);
        if (isFine)
        {
            await receiving;
        }
        else
        {
            await Assert.ThrowsAsync<IOException>(() => receiving);
        }

        Assert.Equal(200, file.Length);
    }

    [Fact]
    public async Task A_later_reaction_does_not_say_how_far_a_page_goes()
    {
        await using var p = new Pretend();
        p.Network.Connect();
        var server = await p.Accept();
        const string All = "draft/chathistory batch server-time message-tags draft/event-playback";
        server.Send($":s CAP * LS :{All}", $":s CAP * ACK :{All}", ":s 001 me :Hi", ":s 376 me :End");
        await p.Next<ReadyEvent>();
        var asked = p.Network.GetHistoryAsync("#a", HistoryRange.After, new HistoryPoint(new DateTimeOffset(2026, 12, 25, 9, 0, 0, TimeSpan.Zero)));
        await server.Expect("CHATHISTORY");
        server.Send(
            ":s BATCH +1 chathistory #a", "@batch=1;msgid=m;time=2026-12-25T10:00:00.000Z :ann!u@h PRIVMSG #a :hi",
            "@batch=1;draft/chathistory-context;time=2026-12-25T10:05:00.000Z;+draft/reply=m;+draft/react=yes :bob!u@h TAGMSG #a", ":s BATCH -1");
        var page = await asked;
        Assert.Contains(page.Events, e => e is ReactionEvent { IsAside: true });
        Assert.Equal("hi", Assert.IsType<MessageEvent>(page.Events.Last(e => !e.IsAside)).Text);
    }

    [Fact]
    public void What_was_turned_off_stays_off_until_it_is_asked_for()
    {
        var t = Tester.Ready("echo-message");
        t.Do(t.Session.RequestCapabilities(["-echo-message"]));
        t.Server(":s CAP me ACK :-echo-message");
        t.Clear();
        t.Server(":s CAP me NEW :away-notify");
        Assert.Contains("CAP REQ away-notify", t.Sent);
        Assert.DoesNotContain(t.Sent, l => l.Contains("echo-message", StringComparison.Ordinal));
        t.Do(t.Session.RequestCapabilities(["echo-message"]));
        t.Server(":s CAP me ACK :echo-message", ":s CAP me DEL :echo-message");
        t.Clear();
        t.Server(":s CAP me NEW :echo-message");
        Assert.Contains("CAP REQ echo-message", t.Sent);
    }

    [Theory]
    [InlineData("away-notify", "-")]
    [InlineData("away-notify", "sts")]
    [InlineData("away-notify", "-STS")]
    public void Nothing_is_asked_for_when_one_of_them_is_impossible(params string[] names)
    {
        var t = Tester.Ready();
        Assert.Throws<ArgumentException>(() => t.Session.RequestCapabilities(names));
        t.Do(t.Session.Tick());
        Assert.DoesNotContain(t.Sent, l => l.StartsWith("CAP", StringComparison.Ordinal));
    }

    [Fact]
    public void Letters_of_the_user_name_count_as_bytes_too()
    {
        var t = Tester.Ready("", "UTF8ONLY");
        t.Server(":me!\u00e9\u00e9\u00e9\u00e9@h JOIN #a");
        t.Clear();
        t.Do(t.Session.Say("#a", string.Concat(Enumerable.Repeat("four ", 100)), MessageKind.Message).Effects);
        Assert.All(t.Sent, l => Assert.InRange(Encoding.UTF8.GetByteCount(":me!\u00e9\u00e9\u00e9\u00e9@h " + l) + 2, 1, 512));
    }
}
