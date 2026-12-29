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

using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using AppleCat.Irc.Net;
using AppleCat.Irc.Protocol;
using AppleCat.Irc.Session;
using Microsoft.Extensions.Time.Testing;
using Xunit;

namespace AppleCat.Irc.Tests;

/// <summary>Smaller extensions, and what soju's own service says.</summary>
public sealed class Ircv3GapTests
{
    [Theory]
    [InlineData("soju.im/no-implicit-names draft/no-implicit-names", "draft/no-implicit-names")]
    [InlineData("soju.im/no-implicit-names", "soju.im/no-implicit-names")]
    public void Asks_who_is_in_a_channel_when_the_server_does_not_say(string offered, string asked)
    {
        var t = new Tester();
        t.Server($":s CAP * LS :{offered}");
        Assert.Contains(t.Sent, l => l.StartsWith("CAP REQ", StringComparison.Ordinal) && l.EndsWith(asked, StringComparison.Ordinal));
        t.Server($":s CAP * ACK :{asked}", ":s 001 me :Hi", ":s 376 me :End").Clear();
        t.Server(":me!u@h JOIN #a");
        Assert.Contains("NAMES #a", t.Sent);
        Assert.DoesNotContain(Tester.Ready().Server(":me!u@h JOIN #a").Sent, l => l.StartsWith("NAMES", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("FAIL register invalid_password ann :Too short", "REGISTER", "INVALID_PASSWORD", ReplySeverity.Error)]
    [InlineData("WARN verify try_again ann :Later", "VERIFY", "TRY_AGAIN", ReplySeverity.Warning)]
    [InlineData("NOTE * ready :Hello", null, "READY", ReplySeverity.Info)]
    [InlineData("799 me :Welcome", null, "799", ReplySeverity.Info)]
    public void A_reply_names_the_command_it_answers(string line, string? command, string code, ReplySeverity severity)
    {
        var reply = Tester.Ready().Server(":s " + line).One<ServerReplyEvent>();
        Assert.Equal((code, severity), (reply.Code, reply.Severity));
        Assert.Equal(command, reply.Command);
    }

    [Fact]
    public void The_server_can_require_an_account_in_small_letters()
    {
        var t = new Tester();
        t.Server(":s fail * account_required :Sign in");
        Assert.Equal(SessionEnd.LoginFailed, Assert.Single(t.Others.OfType<EndEffect>()).Reason);
        Assert.Equal("ACCOUNT_REQUIRED", t.One<ServerReplyEvent>().Code);
    }

    [Theory]
    [InlineData("926 me #a :Forbidden", "926", "Forbidden")]
    [InlineData("FAIL JOIN channel_renamed #a #b :Renamed", "CHANNEL_RENAMED", "Renamed (#b)")]
    [InlineData("FAIL JOIN CHANNEL_RENAMED #a #b :Try #b", "CHANNEL_RENAMED", "Try #b")]
    [InlineData("FAIL JOIN FULL #a :No room", "FULL", "No room")]
    public void A_refusal_to_join_names_the_channel(string line, string code, string detail)
    {
        var t = Tester.Ready().Server(":s " + line);
        var refused = t.One<JoinFailedEvent>();
        Assert.Equal(("#a", code, detail), (refused.Channel, refused.Code, refused.Detail));
        Assert.Empty(t.Events.OfType<ServerReplyEvent>());

        t.Clear();
        t.Server(":me!u@h JOIN #a", ":s " + line);
        Assert.Empty(t.Events.OfType<JoinFailedEvent>());
        Assert.Equal(code, t.One<ServerReplyEvent>().Code);
    }

    [Theory]
    [InlineData("#cats-old was renamed", "#cats-old was renamed (#cats)")]
    [InlineData("Try #CATS.", "Try #CATS.")]
    [InlineData("Join #cats2 instead", "Join #cats2 instead (#cats)")]
    public void A_renamed_channel_is_given_by_its_whole_name(string reason, string expected)
    {
        var t = Tester.Ready().Server(":s FAIL JOIN CHANNEL_RENAMED #cats-old #cats :" + reason);
        Assert.Equal(expected, t.One<JoinFailedEvent>().Detail);
    }

    [Theory]
    [InlineData("BOT=B", true)]
    [InlineData("", false)]
    public void Whois_includes_a_persons_roles_in_their_details(string rules, bool bot)
    {
        var t = Tester.Ready(rules: rules);
        t.Server(":s 311 me ann user host * :Ann", ":s 313 me ann :An operator", ":s 335 me ann :More information", ":s 318 me ann :End");
        var whois = t.One<WhoisEvent>();
        Assert.True(whois.IsOperator);
        Assert.True(whois.User.IsServerOperator);
        Assert.Equal(bot, whois.User.IsBot);
        Assert.Contains("More information", whois.Other);
    }

    [Theory]
    [InlineData("echo-message")]
    [InlineData("-server-time")]
    public void A_refusal_to_change_a_capability_is_told_each_time(string request)
    {
        var t = Tester.Ready("server-time");
        for (var i = 0; i < 2; i++)
        {
            t.Do(t.Session.RequestCapabilities([request]));
            Assert.Contains("CAP REQ " + request, t.Sent);
            t.Server(":s CAP me NAK :" + request);
            var answer = t.One<CapabilitiesChangedEvent>();
            Assert.Equal([request], answer.Rejected);
            Assert.Contains("server-time", answer.Enabled);
            t.Clear();
            t.Server(":s CAP me DEL :another");
            Assert.Empty(t.One<CapabilitiesChangedEvent>().Rejected);
            t.Clear();
        }
    }

    [Fact]
    public void Learns_the_rules_before_it_is_let_in()
    {
        var t = new Tester();
        t.Server(":s CAP * LS :draft/extended-isupport batch", ":s CAP * ACK :draft/extended-isupport batch");
        Assert.Contains("ISUPPORT", t.Sent);
        t.Server(":s BATCH +1 draft/isupport", "@batch=1 :s 005 * NETWORK=Cats CHANTYPES=#! :are supported", ":s BATCH -1");
        Assert.Equal("Cats", t.Session.Rules.NetworkName);
        Assert.True(t.Session.Rules.IsChannel("!a"));
    }

    [Fact]
    public void Knows_who_the_server_says_runs_it()
    {
        var t = Tester.Ready("message-tags");
        t.Server("@draft/oper :ann!u@h PRIVMSG me :hi", ":bob!u@h PRIVMSG me :hi");
        Assert.Equal([true, false], t.Events.OfType<MessageEvent>().Select(m => m.IsFromServerOperator));
    }

    [Fact]
    public void Tells_when_a_channel_was_made()
    {
        var t = Tester.Ready("");
        t.Server(":s 329 me #cats 1796096956", ":s 329 me #cats soon");
        Assert.Equal(DateTimeOffset.FromUnixTimeSeconds(1796096956), Assert.Single(t.Events.OfType<ChannelCreatedEvent>()).CreatedAt);
    }

    [Fact]
    public void Takes_a_reaction_back_once_however_it_is_said()
    {
        var t = Tester.Ready("message-tags echo-message");
        t.Server("@+draft/reply=1;+draft/unreact=x;+draft/react-removed=x :ann!u@h TAGMSG me", "@+draft/reply=1;+draft/react-removed=y :ann!u@h TAGMSG me");
        Assert.Equal([("x", false), ("y", false)], t.Events.OfType<ReactionEvent>().Select(r => (r.Reaction, r.IsAdded)));
    }

    [Fact]
    public async Task What_comes_along_with_history_is_no_part_of_it()
    {
        var token = TestContext.Current.CancellationToken;
        await using var p = new Pretend(Pretend.Settings());
        p.Network.Connect();
        var server = await p.Arrive("batch message-tags server-time draft/chathistory");
        server.Send(":s CAP * ACK :batch message-tags server-time draft/chathistory");
        await p.Next<CapabilitiesChangedEvent>(e => e.Enabled.Contains("draft/chathistory"));
        var asked = p.Network.GetHistoryAsync("ann", limit: 10);
        await server.Expect("CHATHISTORY");
        server.Send(":s BATCH +1 chathistory ann",
            "@batch=1;msgid=0;draft/chathistory-context;time=2026-01-01T00:00:00.000Z :ann!u@h PRIVMSG me :long ago",
            "@batch=1;msgid=5;time=2026-12-25T00:00:00.000Z :ann!u@h PRIVMSG me :now",
            "@batch=1;+draft/reply=5;+draft/react=x;draft/chathistory-context;time=2026-12-25T00:01:00.000Z :ann!u@h TAGMSG me",
            ":s BATCH -1");
        var page = await asked.WaitAsync(TimeSpan.FromSeconds(10), token);
        Assert.False(page.IsEnd);
        Assert.Equal("now", Assert.Single(page.Events.OfType<MessageEvent>()).Text);
        Assert.Single(page.Events.OfType<ReactionEvent>());

        asked = p.Network.GetHistoryAsync("ann", limit: 10);
        await server.Expect("CHATHISTORY");
        server.Send(":s BATCH +2 chathistory ann", "@batch=2;draft/chathistory-context :ann!u@h PRIVMSG me :extra", ":s BATCH -2");
        Assert.True((await asked.WaitAsync(TimeSpan.FromSeconds(10), token)).IsEnd);
    }

    [Fact]
    public async Task Finds_out_which_networks_of_soju_are_off()
    {
        await using var p = new Pretend(Pretend.Settings());
        p.Network.Connect();
        var server = await p.Arrive("batch soju.im/bouncer-networks echo-message");
        server.Send(":s CAP * ACK :batch soju.im/bouncer-networks echo-message");
        await p.Next<CapabilitiesChangedEvent>(e => e.Enabled.Contains("soju.im/bouncer-networks"));
        var asked = p.Network.ListSojuStatusAsync();
        await server.Expect("PRIVMSG BouncerServ");
        var mark = (await server.Expect("PING"))[5..];
        server.Send(":me!u@h PRIVMSG BouncerServ :network status",
            ":BouncerServ!b@b PRIVMSG me :libera [connected as me_, current]: 12 channels",
            ":BouncerServ!b@b PRIVMSG me :My net (irc.example.org) [disabled]",
            ":BouncerServ!b@b PRIVMSG me :oftc [disconnected]: dial tcp: timeout",
            $":s PONG s {mark}");
        var networks = await asked.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);
        Assert.Equal([("libera", "connected"), ("My net", "disabled"), ("oftc", "disconnected")], networks.Select(n => (n.Name, n.State)));
    }

    [Fact]
    public void Logs_in_to_soju_with_a_certificate()
    {
        var login = new BouncerLogin { Kind = BouncerKind.Soju, User = "ann", Password = "pw", UseClientCertificate = true }.Login!;
        Assert.True(login.UseClientCertificate);
        Assert.Null(login.Password);
    }

    [Fact]
    public void Uses_only_the_login_method_that_was_chosen()
    {
        static Tester With(LoginDetails login, string offered)
        {
            var t = Tester.For(new IrcSession(new SessionOptions { Nick = "me", Login = login, IsSecure = true, IsPrivate = true }));
            t.Server($":s CAP * LS :sasl={offered}", ":s CAP * ACK :sasl");
            return t;
        }

        var password = new LoginDetails { Account = "ann", Password = "pw", Method = "PLAIN" };
        Assert.Contains("AUTHENTICATE PLAIN", With(password, "PLAIN,SCRAM-SHA-256").Sent);

        // Not one that is weaker than asked for.
        var t = With(new LoginDetails { Account = "ann", Password = "pw", Method = "SCRAM-SHA-256" }, "PLAIN");
        Assert.DoesNotContain(t.Sent, l => l.StartsWith("AUTHENTICATE", StringComparison.Ordinal));
        Assert.Equal(LoginFailure.NoUsableMethod, Assert.Single(t.Events.OfType<LoginFailedEvent>()).Failure);
    }

    [Fact]
    public void Logs_in_with_a_key()
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var t = Tester.For(new IrcSession(new SessionOptions
        {
            Nick = "me",
            IsSecure = true,
            Login = new LoginDetails { Account = "ann", Sign = c => key.SignHash(c, DSASignatureFormat.Rfc3279DerSequence) },
        }));
        t.Server(":s CAP * LS :sasl=PLAIN,ECDSA-NIST256P-CHALLENGE", ":s CAP * ACK :sasl");
        Assert.Contains("AUTHENTICATE ECDSA-NIST256P-CHALLENGE", t.Sent);
        t.Clear();
        t.Server("AUTHENTICATE +");
        Assert.Equal("AUTHENTICATE " + Convert.ToBase64String("ann"u8), Assert.Single(t.Sent));
        var challenge = RandomNumberGenerator.GetBytes(32);
        t.Clear();
        t.Server("AUTHENTICATE " + Convert.ToBase64String(challenge));
        var signed = Convert.FromBase64String(Assert.Single(t.Sent)["AUTHENTICATE ".Length..]);
        Assert.True(key.VerifyHash(challenge, signed, DSASignatureFormat.Rfc3279DerSequence));
    }

    [Theory]
    [InlineData("DEL :draft/metadata-2")]
    [InlineData("ACK :-draft/metadata-2")]
    [InlineData("DEL :batch")]
    public void Follows_details_only_while_the_server_keeps_telling_them(string change)
    {
        var clock = new FakeTimeProvider();
        var t = Tester.For(new IrcSession(new SessionOptions { Nick = "me", Clock = clock, MetadataKeys = ["display-name"] }));
        t.Server(":s CAP * LS :batch", ":s CAP * ACK :batch", ":s 001 me :Hi", ":s 376 me :End");
        t.Clear();
        t.Server(":s CAP me NEW :draft/metadata-2", ":s CAP me ACK :draft/metadata-2");
        Assert.Single(t.Sent, "METADATA * SUB display-name");
        t.Clear();
        t.Server(":s 774 me #a 4", ":s CAP me " + change, ":s 774 me #b 2", ":s FAIL METADATA KEY_INVALID display-name :Unknown");
        clock.Advance(TimeSpan.FromSeconds(5));
        t.Do(t.Session.Tick());
        t.One<ServerReplyEvent>();
        Assert.Empty(t.Sent);
    }

    [Fact]
    public void Follows_details_when_batches_arrive_later()
    {
        var t = Tester.For(new IrcSession(new SessionOptions { Nick = "me", MetadataKeys = ["display-name"] }));
        t.Server(":s CAP * LS :draft/metadata-2", ":s 001 me :Hi", ":s 376 me :End");
        Assert.DoesNotContain("CAP REQ draft/metadata-2", t.Sent);
        t.Server(":s CAP me NEW :batch", ":s CAP me ACK :batch draft/metadata-2");
        Assert.Single(t.Sent, "METADATA * SUB display-name");
    }

    [Theory]
    [InlineData("away-notify")]
    [InlineData("account-notify")]
    [InlineData("away-notify account-notify")]
    public void Asks_about_every_joined_channel_when_notifications_come_later(string names)
    {
        var t = Tester.Ready();
        foreach (var channel in new[] { "#a", "#b" })
        {
            t.Server($":me!u@h JOIN {channel}", $":s 353 me = {channel} :me ann", $":s 366 me {channel} :End");
        }

        t.Clear();
        t.Server(":s CAP me NEW :" + names, ":s CAP me ACK :" + names);
        Assert.Single(t.Sent, "WHO #a");
        Assert.Single(t.Sent, "WHO #b");
    }

    [Fact]
    public void Leaves_out_what_the_user_does_not_want()
    {
        var t = Tester.For(new IrcSession(new SessionOptions { Nick = "me", UnwantedCapabilities = ["echo-message"] }));
        t.Server(":s CAP * LS :echo-message server-time");
        Assert.Contains("CAP REQ server-time", t.Sent.Select(l => l.Replace(":", "", StringComparison.Ordinal)));
    }

    [Fact]
    public async Task Tries_the_next_server_when_one_does_not_answer()
    {
        await using var p = new Pretend(Pretend.Settings() with { OtherServers = [new("two.test", 6667, UseTls: false), new("three.test")] });
        p.Refusals.Enqueue(new IOException("no"));
        p.Network.Connect();
        var server = await p.AcceptLater();
        Assert.Equal(("two.test", 6667, false), (server.Options.Host, server.Options.Port, server.Options.UseTls));
        Assert.Equal("two.test", p.Network.Server);

        // One that let us in is worth going back to.
        await server.Expect("USER");
        server.Send(":s 001 me :Hi", ":s 376 me :End");
        await p.Next<ReadyEvent>();
        server.Hang();
        Assert.Equal("two.test", (await p.AcceptLater()).Options.Host);
    }

    [Fact]
    public async Task Begins_with_the_server_that_was_asked_for()
    {
        await using var p = new Pretend(Pretend.Settings() with { OtherServers = [new("two.test"), new("three.test")] });
        p.Network.Connect(2);
        Assert.Equal("three.test", (await p.AcceptLater()).Options.Host);
        Assert.Equal(2, p.Network.ServerIndex);
    }

    [Theory]
    [InlineData(1, "two.test", null, AddressKind.Any)]
    [InlineData(2, "three.test", "PASS third", AddressKind.IPv4)]
    public async Task Each_server_has_its_own_password(int refusals, string host, string? password, AddressKind kind)
    {
        await using var p = new Pretend(Pretend.Settings() with
        {
            UseTls = true,
            ServerPassword = "first",
            OtherServers = [new("two.test", 6667, UseTls: false), new("three.test") { Password = "third", AddressKind = AddressKind.IPv4 }],
        });
        for (var i = 0; i < refusals; i++)
        {
            p.Refusals.Enqueue(new IOException("no"));
        }

        p.Network.Connect();
        var server = await p.AcceptLater();
        Assert.Equal((host, kind), (server.Options.Host, server.Options.AddressKind));
        Assert.Equal(password, (await Lines(server)).Find(l => l.StartsWith("PASS", StringComparison.Ordinal)));

        static async Task<List<string>> Lines(PretendConnection server)
        {
            List<string> all = [];
            while (all.Count == 0 || !all[^1].StartsWith("USER", StringComparison.Ordinal))
            {
                all.Add(await server.Expect(""));
            }

            return all;
        }
    }

    [Fact]
    public async Task Waits_before_it_joins()
    {
        await using var p = new Pretend(Pretend.Settings("#a") with { ArrivalDelay = TimeSpan.FromSeconds(20), CommandsOnConnect = ["MODE me +x"] });
        p.Network.Connect();
        var server = await p.Arrive();
        await p.Network.SendAsync(new IrcMessage("VERSION"));
        await server.Expect("VERSION");
        p.Clock.Advance(TimeSpan.FromSeconds(10));
        await p.Network.SendAsync(new IrcMessage("TIME"));
        while (await server.Expect("") is var line && line != "TIME")
        {
            Assert.DoesNotContain("JOIN", line, StringComparison.Ordinal);
            Assert.DoesNotContain("MODE", line, StringComparison.Ordinal);
        }

        var expecting = server.Expect("MODE me +x");
        for (var i = 0; i < 400 && !expecting.IsCompleted; i++)
        {
            p.Clock.Advance(TimeSpan.FromSeconds(1));
            await Task.Delay(5, TestContext.Current.CancellationToken);
        }

        await expecting;
        await server.Expect("JOIN #a");
    }

    [Theory]
    [InlineData(AddressKind.IPv4, null, true)]
    [InlineData(AddressKind.Any, "127.0.0.1", true)]
    [InlineData(AddressKind.IPv6, null, false)]
    public async Task Connects_with_the_kind_of_address_that_was_chosen(AddressKind kind, string? own, bool works)
    {
        var token = TestContext.Current.CancellationToken;
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var options = new TransportOptions("127.0.0.1", ((IPEndPoint)listener.LocalEndpoint).Port, false, null, null, [], false)
        {
            AddressKind = kind,
            LocalAddress = own is null ? null : IPAddress.Parse(own),
        };
        if (works)
        {
            await using var transport = await new TcpTransportFactory().ConnectAsync(options, token);
            Assert.Equal(IPAddress.Loopback, transport.OwnAddress);
        }
        else
        {
            await Assert.ThrowsAsync<SocketException>(() => new TcpTransportFactory().ConnectAsync(options, token));
        }
    }
}
