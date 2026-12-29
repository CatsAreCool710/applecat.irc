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
