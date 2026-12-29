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

using System.Net.Security;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using AppleCat.Irc.Net;
using AppleCat.Irc.Protocol;
using AppleCat.Irc.Session;

namespace AppleCat.Irc.Tests;

/// <summary>What the audit of December 27, 2026 found.</summary>
public sealed class NewestAuditTests
{
    [Fact]
    public void A_number_from_the_server_is_not_the_nick_that_is_wanted()
    {
        var t = Tester.Ready("", "MONITOR=100");
        t.Server(":me!u@h NICK 42XAAAAAB");
        t.Clock.Advance(TimeSpan.FromMinutes(2));
        t.Do(t.Session.Tick());
        Assert.Contains(t.Sent, l => l is "MONITOR + me" or "NICK me");
    }

    [Fact]
    public void A_login_that_nobody_answers_does_not_stop_the_next()
    {
        var t = new Tester(new LoginDetails { Account = "ann", Password = "pw", IsOptional = true });
        t.Server(":s CAP * LS :cap-notify", ":s 001 me :Hi", ":s 376 me :End");
        t.Clear();
        t.Server(":s CAP me NEW :sasl=PLAIN", ":s CAP me ACK :sasl");
        Assert.Contains("AUTHENTICATE PLAIN", t.Sent);
        t.Clock.Advance(TimeSpan.FromSeconds(65));
        t.Do(t.Session.Tick());
        t.Clear();
        t.Server(":s CAP me DEL :sasl", ":s CAP me NEW :sasl=PLAIN", ":s CAP me ACK :sasl");
        Assert.Contains("AUTHENTICATE PLAIN", t.Sent);
        t.Clear();
        t.Server(":s CAP me DEL :sasl", ":s CAP me NEW :sasl=PLAIN", ":s CAP me ACK :sasl");
        Assert.Contains("AUTHENTICATE PLAIN", t.Sent);
    }

    [Fact]
    public void A_question_about_someone_who_is_gone_is_answered_while_typing_to_them()
    {
        var t = Tester.Ready("message-tags");
        t.Do(t.Session.Type("bob", TypingState.Active));

        // This server says nothing about typing, so the refusal is about the question.
        t.Server(":s 401 me bob :No such nick", ":s 318 me bob :End");
        Assert.Equal(("401", "bob"), (t.One<ServerReplyEvent>().Code, t.One<ServerReplyEvent>().Context[0]));
        t.Clear();

        // This one does, and then answers the question too.
        t.Clock.Advance(TimeSpan.FromMinutes(1));
        t.Do(t.Session.Type("bob", TypingState.Active));
        t.Server(":s 401 me bob :No such nick");
        Assert.Empty(t.Events);
        t.Server(":s 401 me bob :No such nick");
        t.One<ServerReplyEvent>();
    }

    [Theory]
    [InlineData("MODE #a k hunter2")]
    [InlineData("MODE #a +k hunter2")]
    [InlineData("MODE #a +lk 5 hunter2")]
    public void A_key_is_hidden_with_and_without_a_plus(string line)
    {
        Assert.DoesNotContain("hunter2", LineRedactor.Redact(line), StringComparison.Ordinal);
        Assert.True(LineRedactor.HasSecret(line));
        Assert.Equal("MODE #a b ann!*@*", LineRedactor.Redact("MODE #a b ann!*@*"));
    }

    [Theory]
    [InlineData("NickServ", null, true)]
    [InlineData("chanserv", null, true)]
    [InlineData("*status", null, true)]
    [InlineData("Q", "CServe.quakenet.org", true)]
    [InlineData("X", "undernet.org", true)]
    [InlineData("X", "example.org", false)]
    [InlineData("FloodServ", null, false)]
    [InlineData("observ", null, false)]
    public void A_nick_alone_makes_nobody_a_service(string nick, string? host, bool isOne) => Assert.Equal(isOne, LineRedactor.IsKnownService(nick, host));

    [Fact]
    public void After_a_kick_only_what_was_missed_is_asked_for()
    {
        var t = Tester.Ready("batch server-time znc.in/playback");
        t.Server(":s PONG s applecat-played", ":me!u@h JOIN #a", "@time=2026-12-26T12:00:05.000Z :op!u@h KICK #a me :out");
        t.Clear();
        t.Server(":me!u@h JOIN #a");
        Assert.DoesNotContain("ZNC *playback PLAY #a 0", t.Sent);
        Assert.Contains(t.Sent, l => l.StartsWith("ZNC *playback PLAY #a 1", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("dyn1.pool.isp.example", "*.pool.isp.example")]
    [InlineData("dyn1.isp.net", "*.isp.net")]
    [InlineData("user.isp.co.uk", "*.isp.co.uk")]
    [InlineData("isp.co.uk", "isp.co.uk")]
    [InlineData("bob.com.au", "bob.com.au")]
    [InlineData("bob.me.uk", "bob.me.uk")]
    [InlineData("bob.id.au", "bob.id.au")]
    [InlineData("bob.school.nz", "bob.school.nz")]
    [InlineData("bob.duckdns.org", "bob.duckdns.org")]
    [InlineData("bob.users.undernet.org", "bob.users.undernet.org")]
    [InlineData("project/member/bob", "project/member/bob")]
    [InlineData("gateway/web/example.org/x-abc", "gateway/web/example.org/x-abc")]
    [InlineData("k2j4.irc", "k2j4.irc")]
    [InlineData("A1B2.C3D4.E5F6.IP", "*.C3D4.E5F6.IP")]
    [InlineData("A1B2:C3D4:E5F6:IP", "*:E5F6:IP")]
    [InlineData("192.0.2.17", "192.0.2.*")]
    [InlineData("2001:db8:1:2:3:4:5:6", "2001:db8:1:2:*")]
    public void A_ban_on_a_domain_never_fits_a_country_or_a_whole_network(string host, string banned) =>
        Assert.Equal("*!*@" + banned, ServerRules.Default.BanMask(new UserInfo("bob", "u", host), BanKind.Domain));

    /// <summary>As soju's source has it: it offers metadata for whatever server is behind it, and refuses all keys but its own.</summary>
    [Fact]
    public void Soju_is_only_asked_for_its_own_settings_and_refusals_of_what_we_asked_by_ourselves_are_quiet()
    {
        Tester Following(string offered, string enabled)
        {
            var t = Tester.For(new IrcSession(new SessionOptions { Nick = "me", IsSecure = true, MetadataKeys = ["soju.im/muted", "display-name", "bio"] }));
            return t.Server($":s CAP * LS :batch {offered}", $":s CAP * ACK :batch {enabled}", ":s 001 me :Hi", ":s 376 me :End");
        }

        var soju = Following("draft/metadata-2=before-connect,max-keys=0,max-value-bytes=1 soju.im/bouncer-networks", "draft/metadata-2 soju.im/bouncer-networks");
        Assert.Contains("METADATA * SUB soju.im/muted", soju.Sent);
        Assert.False(soju.Session.KeepsProfiles);

        var other = Following("draft/metadata-2=max-subs=1", "draft/metadata-2");
        Assert.Contains("METADATA * SUB display-name bio soju.im/muted", other.Sent.Select(l => l == "METADATA * SUB soju.im/muted display-name bio" ? "METADATA * SUB display-name bio soju.im/muted" : l));
        Assert.True(other.Session.KeepsProfiles);
        other.Clear();
        other.Server(":s FAIL METADATA KEY_INVALID bio :Invalid key");
        Assert.Empty(other.Events);

        // What the user asks for is answered.
        other.Server(":s FAIL METADATA KEY_INVALID bio :Invalid key");
        other.One<ServerReplyEvent>();
    }

    [Fact]
    public void All_that_is_offered_refused_and_taken_back_can_be_seen()
    {
        var t = Tester.For(new IrcSession(new SessionOptions { Nick = "me", IsSecure = true, UnwantedCapabilities = ["echo-message"] }));
        t.Server(":s CAP * LS :batch echo-message server-time odd/thing=5", ":s CAP * NAK :batch server-time", ":s CAP * NAK :batch", ":s CAP * ACK :server-time", ":s 001 me :Hi", ":s 376 me :End");
        CapabilitiesChangedEvent Now() => t.Events.OfType<CapabilitiesChangedEvent>().Last();
        Assert.Equal(["batch", "echo-message", "odd/thing", "server-time"], Now().Offered.Keys);
        Assert.Equal("5", Now().Offered["odd/thing"]);
        Assert.Equal(["batch"], Now().Refused);
        Assert.Equal(["server-time"], Now().Enabled);

        // By hand, also to turn one off.
        t.Clear();
        t.Do(t.Session.RequestCapabilities(["odd/thing", "-server-time"]));
        Assert.Equal(["CAP REQ odd/thing", "CAP REQ -server-time"], t.Sent);
        t.Server(":s CAP me ACK :odd/thing", ":s CAP me ACK :-server-time");
        Assert.Equal(["odd/thing"], Now().Enabled);
        t.Server(":s CAP me DEL :odd/thing");
        Assert.Empty(Now().Enabled);
        Assert.Equal(["odd/thing"], Now().Withdrawn);
        t.Server(":s CAP me NEW :odd/thing");
        Assert.Empty(Now().Withdrawn);
        Assert.Throws<ArgumentException>(() => t.Session.RequestCapabilities(["a b"]));
    }

    [Fact]
    public void Only_soju_is_asked_to_leave_out_who_is_there()
    {
        var t = new Tester();
        t.Server(":s CAP * LS :draft/no-implicit-names server-time");
        Assert.DoesNotContain(t.Sent, l => l.Contains("no-implicit-names", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData(false, true)]
    [InlineData(true, false)]
    public void A_certificate_that_must_be_valid_can_not_be_accepted(bool isPromised, bool canBe)
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        using var certificate = new CertificateRequest("CN=x", key, HashAlgorithmName.SHA256).CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-9), DateTimeOffset.UtcNow.AddDays(-1));
        var options = new TransportOptions("x", 6697, true, null, null, [Convert.ToHexString(SHA256.HashData(certificate.RawData))], isPromised);
        var refused = TcpTransportFactory.Check(certificate, null, SslPolicyErrors.RemoteCertificateChainErrors, options);
        Assert.Equal(canBe, refused is null);
        Assert.Equal(isPromised, refused is { CanBeAccepted: false });
    }
}
