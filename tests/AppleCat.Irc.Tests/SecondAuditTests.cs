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

/// <summary>What the audit of December 28, 2026 found.</summary>
public sealed class SecondAuditTests
{
    private const string Refused = ":s 464 me :Password incorrect";

    [Fact]
    public async Task A_server_that_refuses_us_is_not_the_end_while_there_are_others()
    {
        await using var p = new Pretend(Pretend.Settings() with { OtherServers = [new("two.test"), new("three.test")] });
        p.Network.Connect();
        foreach (var host in new[] { "irc.test", "two.test", "three.test" })
        {
            var server = await p.AcceptLater();
            Assert.Equal(host, server.Options.Host);
            server.Send(Refused);
            var end = await p.Next<DisconnectedEvent>();
            Assert.Equal((DisconnectReason.ServerPasswordRefused, host != "three.test"), (end.Reason, end.RetryIn is not null));
        }

        // Starting over begins with the first one, and not with the one that refused us last.
        await p.Pass(100);
        Assert.False(p.HasNewConnection);
        p.Network.Connect();
        Assert.Equal("irc.test", (await p.AcceptLater()).Options.Host);
    }

    [Fact]
    public async Task A_server_that_refused_us_is_left_out_until_one_lets_us_in()
    {
        await using var p = new Pretend(Pretend.Settings() with { OtherServers = [new("two.test")] });
        p.Refusals.Enqueue(new IOException("no"));
        p.Network.Connect();
        var two = await p.AcceptLater();
        two.Send(Refused);
        Assert.Equal("irc.test", (await p.AcceptLater()).Options.Host);
        Assert.Equal(0, p.Network.ServerIndex);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, true)]
    public async Task Passwords_for_services_stay_away_from_a_server_without_encryption(bool usesTls, bool isSent)
    {
        await using var p = new Pretend(Pretend.Settings() with
        {
            UseTls = true,
            OtherServers = [new("two.test", 6667, usesTls)],
            CommandsOnConnect = ["PRIVMSG NickServ :IDENTIFY ann secret", "MODE me +x"],
        });
        p.Refusals.Enqueue(new IOException("no"));
        p.Network.Connect();
        var server = await p.AcceptLater();
        await server.Expect("USER");
        server.Send(":s 001 me :Hi", ":s 376 me :End");
        await server.Expect("MODE me +x");
        Assert.Equal(isSent, server.Transcript.Any(l => l.Contains("secret", StringComparison.Ordinal)));
        Assert.Equal(!isSent, p.Network.IsLessPrivate);
        if (!isSent)
        {
            var skipped = await p.Next<LineSkippedEvent>();
            Assert.True(skipped.IsOurs);
            Assert.DoesNotContain("secret", skipped.ToString(), StringComparison.Ordinal);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task The_password_of_a_bouncer_stays_away_from_a_server_without_encryption(bool usesTls)
    {
        await using var p = new Pretend(Pretend.Settings() with
        {
            UseTls = true,
            OtherServers = [new("two.test", 6667, usesTls)],
            Bouncer = new BouncerLogin { Kind = BouncerKind.Znc, User = "ann", Password = "secret" },
        });
        p.Refusals.Enqueue(new CertificateRefusedException("AB", "CN=x", "it is old"));
        p.Network.Connect();
        Assert.Equal("irc.test", (await p.Next<DisconnectedEvent>()).Certificate?.Host);
        var server = await p.AcceptLater();
        await server.Expect("USER");
        Assert.Equal(usesTls, server.Transcript.Any(l => l.Contains("secret", StringComparison.Ordinal)));
    }

    [Theory]
    [InlineData(null, true, "PASS fresh")]
    [InlineData("own", true, "PASS own")]
    [InlineData(null, false, null)]
    public async Task A_fresh_password_goes_where_the_one_in_the_settings_would(string? own, bool usesTls, string? line)
    {
        await using var p = new Pretend(Pretend.Settings() with
        {
            UseTls = true,
            OtherServers = [new("two.test", 6697, usesTls) { Password = own }],
            FreshSecrets = _ => Task.FromResult<FreshSecrets?>(new FreshSecrets { ServerPassword = "fresh" }),
        });
        p.Refusals.Enqueue(new IOException("no"));
        p.Network.Connect();
        var server = await p.AcceptLater();
        await server.Expect("USER");
        Assert.Equal(line, server.Transcript.FirstOrDefault(l => l.StartsWith("PASS", StringComparison.Ordinal)));
    }

    [Theory]
    [InlineData(6, 3)]
    [InlineData(60, 10)]
    public async Task The_other_kind_of_address_gets_its_time(int allowed, int preferred)
    {
        await using var p = new Pretend(Pretend.Settings() with { ConnectTimeout = TimeSpan.FromSeconds(allowed), AddressKind = AddressKind.PreferIPv6 });
        p.Network.Connect();
        Assert.Equal(TimeSpan.FromSeconds(preferred), (await p.AcceptLater()).Options.PreferredWithin);
    }

    [Fact]
    public void What_was_said_to_a_friend_who_just_left_is_told_as_lost()
    {
        var t = Tester.For(new IrcSession(new SessionOptions { Nick = "me", AskAboutFriendsEvery = () => TimeSpan.FromMinutes(5) }));
        t.Server(":s CAP * LS :", ":s 001 me :Hi", ":s 005 me MONITOR=100 :are supported", ":s 376 me :End");
        t.Do(t.Session.WatchFor(["ann"]));
        t.Server(":s 730 me :ann!u@h");
        t.Do(t.Session.Tick());
        Assert.Contains("WHOIS ann", t.Sent);
        var (ids, effects) = t.Session.Say("ann", "hello", MessageKind.Message);
        t.Do(effects);
        t.Do(t.Session.Written(ids[0]));
        t.Server(":s 401 me ann :No such nick");
        Assert.Equal(ids[0], t.One<SendFailedEvent>().SendId);
    }

    [Fact]
    public void Who_leaves_while_the_first_list_arrives_is_not_in_it()
    {
        var t = Tester.Ready("", "PREFIX=(ov)@+");
        t.Server(":me!u@h JOIN #a", ":s 353 me = #a :@me kim bob sue", ":kim!u@h QUIT :bye", ":bob!u@h NICK rob", ":me!u@h MODE #a +v sue", ":s 366 me #a :End");
        Assert.Equal(["me@", "rob", "sue+"], t.One<MembersEvent>().Members.Select(m => m.User.Nick + m.Status).Order(StringComparer.Ordinal));
    }

    [Theory]
    [InlineData("PRIVMSG X3 :auth me secret")]
    [InlineData("privmsg x3 :auth me secret")]
    public void Passwords_for_every_known_service_are_hidden(string line) =>
        Assert.DoesNotContain("secret", LineRedactor.Redact(line), StringComparison.Ordinal);

    [Fact]
    public void Channels_are_listed_only_when_that_was_asked_for()
    {
        var t = Tester.Ready();
        void List(string command = "LIST") => t.Session.Leaving([new IrcMessage(command, ">50")], null);
        int Told()
        {
            t.Clear();
            t.Server(":s 322 me #a 5 :Cats");
            return t.Events.Count;
        }

        // Another program behind the same bouncer may have asked.
        Assert.Equal(0, Told());
        List("list");
        Assert.Equal(1, Told());
        List();
        t.Server(":s 323 me :End");
        Assert.Equal(1, Told());
        t.Server(":s 323 me :End");
        Assert.Equal(0, Told());
        t.Server(":s 323 me :End");
        Assert.Empty(t.Events);

        // One that was refused has ended, and one that stopped is over some time later.
        List();
        t.Server(":s 263 me LIST :Later");
        Assert.Equal(0, Told());
        List();
        t.Clock.Advance(TimeSpan.FromMinutes(4));
        Assert.Equal(1, Told());
        t.Clock.Advance(TimeSpan.FromMinutes(4));
        Assert.Equal(1, Told());
        t.Clock.Advance(TimeSpan.FromMinutes(6));
        Assert.Equal(0, Told());
        List();
        Assert.Equal(1, Told());
    }

    [Fact]
    public void Lists_say_when_they_are_not_whole()
    {
        var t = Tester.Ready();
        var mask = new string('x', 60_000);
        for (var i = 0; i < 300; i++)
        {
            t.Server($":s 367 me #{i % 3} {mask}", $":s 372 me :{mask}", ":s 311 me ann u h * :x", $":s 311 me n{i} u h * :x", $":s 320 me n{i} :{mask}");
        }

        t.Server(":s 368 me #0 :End", ":s 368 me #1 :End", ":s 368 me #2 :End", ":s 376 me :End");
        var lists = t.Events.OfType<ChannelListEvent>().ToList();
        Assert.Equal((3, 0), (lists.Count, lists.Count(l => l.IsWhole)));
        Assert.InRange(lists.Sum(l => l.Entries.Sum(e => 2L * e.Mask.Length)), 12_000_000, 16 * 1024 * 1024);
        Assert.InRange(t.One<MessageOfTheDayEvent>().Lines.Sum(l => l.Length), 1_000_000, 3_000_000);

        // They made room for the next ones.
        t.Clear();
        t.Server(":s 367 me #a *!*@bad.test ann 1798286400", ":s 368 me #a :End", ":s 311 me bob u h * :Bob", ":s 312 me bob irc.test :x", ":s 318 me bob :End");
        Assert.True(t.One<ChannelListEvent>().IsWhole);
        Assert.Single(t.One<ChannelListEvent>().Entries);
        Assert.Equal("Bob", t.One<WhoisEvent>().User.RealName);
    }

    [Theory]
    [InlineData("PRIVMSG me", false)]
    [InlineData("PRIVMSG me", true)]
    [InlineData("CAP me NEW", false)]
    public async Task A_flood_of_long_lines_has_to_wait_too(string command, bool isTogether)
    {
        await using var p = new Pretend();
        p.Network.MostUnreadBytes = 1_000_000;
        p.Network.Connect();
        var server = await p.Arrive("batch message-tags cap-notify");
        var isShort = command.StartsWith("CAP", StringComparison.Ordinal);
        if (isShort)
        {
            // Each is answered with all that was offered.
            server.Send(":s CAP me NEW :" + string.Join(' ', Enumerable.Range(0, 900).Select(i => $"x{i}")));
        }

        var text = isShort ? "x1" : new string('x', 5000);
        const int Lines = 1000;
        for (var i = 0; i < Lines; i++)
        {
            server.Send(isTogether && i % 20 == 0 ? [$":s BATCH +{i} x"] : []);
            server.Send($"{(isTogether ? $"@batch={i - (i % 20)} " : "")}:ann!u@h {command} :{text}");
            server.Send(isTogether && i % 20 == 19 ? [$":s BATCH -{i - 19}"] : []);
        }

        using var never = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        never.CancelAfter(TimeSpan.FromMinutes(1));
        while (!p.Network.IsHeldBack)
        {
            await Task.Delay(10, never.Token);
        }

        await p.Settle();
        Assert.InRange(server.Unread, Lines / 2, Lines);
        Assert.InRange(p.Network.Events.Count, 1, 400);

        // Whoever reads gets all of it.
        server.Send(":ann!u@h PRIVMSG me :last");
        await p.Next<MessageEvent>(m => m.Text == "last", TimeSpan.FromMinutes(1));
        Assert.Equal(isShort ? 1 : Lines + 1, p.Seen.OfType<MessageEvent>().Count());
        Assert.False(p.Network.Events.TryPeek(out _));
    }

    [Fact]
    public void What_was_taken_back_does_not_fill_the_memory()
    {
        var t = Tester.Ready("cap-notify");
        for (var i = 0; i < 1100; i++)
        {
            t.Server($":s CAP me NEW :x{i}", $":s CAP me DEL :x{i}");
        }

        Assert.Equal(1000, t.Events.OfType<CapabilitiesChangedEvent>().Last().Withdrawn.Count);
    }
}
