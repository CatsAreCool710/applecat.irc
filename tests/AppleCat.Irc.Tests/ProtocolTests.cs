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

using System.Security.Cryptography;
using System.Text;
using AppleCat.Irc.Protocol;
using AppleCat.Irc.Sasl;
using AppleCat.Irc.Text;

namespace AppleCat.Irc.Tests;

public sealed class ProtocolTests
{
    [Theory]
    [InlineData("PRIVMSG", "#a", "hi\r\nQUIT")]
    [InlineData("PRIVMSG", "#a b", "hi")]
    [InlineData("PRIVMSG", "", "hi")]
    [InlineData("PRIV MSG", "#a", "hi")]
    public void A_line_cannot_smuggle_another(string command, string target, string text) =>
        Assert.Throws<FormatException>(() => new IrcMessage(command, target, text).ToLine());

    [Fact]
    public void An_IPv6_link_keeps_the_brackets_only_in_the_link()
    {
        var link = IrcLink.Parse("irc://[2001:db8::1]/cats");
        Assert.NotNull(link);
        Assert.Equal("2001:db8::1", link.Host);
        Assert.Equal("ircs://[2001:db8::1]:6697/#cats", link.ToString());
        Assert.Equal(link, IrcLink.Parse(link.ToString()));
    }

    [Fact]
    public void Case_mappings_fold_as_the_server_does()
    {
        Assert.True(CaseMapping.Rfc1459.Equals("Nick[]\\~", "nick{}|^"));
        Assert.False(CaseMapping.StrictRfc1459.Equals("a~", "a^"));
        Assert.False(CaseMapping.Ascii.Equals("[", "{"));
        Assert.False(CaseMapping.Rfc1459.Equals("É", "é"));
    }

    [Fact]
    public void A_network_can_have_a_picture()
    {
        Assert.Null(ServerRules.Default.NetworkIcon);
        Assert.Equal("https://example.org/{size}.png", ServerRules.Default.With(["draft/ICON=https://example.org/{size}.png"]).NetworkIcon);
    }

    [Fact]
    public void Rules_come_from_the_servers_tokens()
    {
        var rules = ServerRules.Default.With(
            ["PREFIX=(qaohv)~&@%+", "CHANTYPES=#", "CHANMODES=beI,k,l,imnpst", "CASEMAPPING=ascii", "NICKLEN=30", "STATUSMSG=@+", "NETWORK=My\\x20Net", "LINELEN=2048"]);
        Assert.Equal("~&@%+", rules.StatusSymbols);
        Assert.Equal("My Net", rules.NetworkName);
        Assert.Equal(30, rules.NickLength);
        Assert.Equal(2048, rules.LineLength);
        Assert.False(rules.IsChannel("&local"));
        Assert.Equal("ascii", rules.CaseMapping.Name);
        Assert.True(rules.With(["-CHANTYPES"]).IsChannel("&local"));
    }

    [Fact]
    public void Modes_take_values_by_their_kind()
    {
        var modes = ModeChange.ParseChannel("+ob-kl+l", ["ann", "*!*@x", "key", "5"], ServerRules.Default);
        Assert.Equal(
            [(true, 'o', "ann"), (true, 'b', "*!*@x"), (false, 'k', "key"), (false, 'l', null), (true, 'l', "5")],
            modes.Select(m => (m.IsAdded, m.Mode, m.Value)));
    }

    [Theory]
    [InlineData("PASS :secret", "secret")]
    [InlineData("PRIVMSG NickServ :IDENTIFY me hunter2", "hunter2")]
    [InlineData("@label=1 PRIVMSG *status :AddServer x hunter2", "hunter2")]
    [InlineData("JOIN #a hunter2", "hunter2")]
    [InlineData("AUTHENTICATE aHVudGVyMg==", "aHVu")]
    public void Secrets_stay_out_of_logs(string line, string secret) =>
        Assert.DoesNotContain(secret, LineRedactor.Redact(line));

    [Fact]
    public void Formatting_is_read_and_stripped()
    {
        const string Text = "a\x02" + "b\x02\x03" + "04,12red\x03 \x04" + "FF0000hex\x0F end";
        Assert.Equal("abred hex end", FormattedText.Strip(Text));
        var spans = FormattedText.Parse(Text);
        Assert.Equal("abred hex end", string.Concat(spans.Select(s => s.Text)));
        Assert.Equal(4, spans.Single(s => s.Text == "red").Style.Foreground!.Value.Value);
    }

    [Theory]
    [InlineData("word ", 64)]
    [InlineData("x", 64)]
    [InlineData("👩‍👩‍👧", 64)]
    [InlineData("\x02" + "\x03" + "04,12é ", 70)]
    public void Long_text_is_split_whole_and_within_limits(string part, int limit)
    {
        var text = string.Concat(Enumerable.Repeat(part, 200)).Trim();
        var pieces = MessageSplitter.Split(text, limit);
        Assert.All(pieces, p => Assert.InRange(Encoding.UTF8.GetByteCount(p), 1, limit));
        static string Bare(string t) => FormattedText.Strip(t).Replace(" ", "", StringComparison.Ordinal);
        Assert.Equal(Bare(text), string.Concat(pieces.Select(Bare)));
        Assert.All(pieces, p => Assert.Equal(p, Encoding.UTF8.GetString(Encoding.UTF8.GetBytes(p))));
    }

    [Fact]
    public void Marks_show_that_a_message_goes_on()
    {
        var marks = new SplitMarks(" ->", "<- ");
        var text = string.Join(' ', Enumerable.Range(100, 60));
        var pieces = MessageSplitter.Split(text + "\nshort", 70, null, marks);
        Assert.All(pieces, p => Assert.InRange(p.Length, 1, 70));
        Assert.Equal("short", pieces[^1]);
        Assert.StartsWith("100 101", pieces[0], StringComparison.Ordinal);
        Assert.EndsWith(" 159", pieces[^2], StringComparison.Ordinal);
        Assert.All(pieces.SkipLast(2), p => Assert.EndsWith(" ->", p, StringComparison.Ordinal));
        Assert.All(pieces.Skip(1).SkipLast(1), p => Assert.StartsWith("<- ", p, StringComparison.Ordinal));
        Assert.Equal(text, string.Concat(pieces.SkipLast(1)).Replace(" -><- ", "", StringComparison.Ordinal));

        // Nothing where it fits, and none that take the room of the text.
        Assert.Equal([new string('a', 70)], MessageSplitter.Split(new string('a', 70), 70, null, marks));
        Assert.Equal(new string('a', 70), MessageSplitter.Split(new string('a', 90), 70, null, new(new string('.', 40), ""))[0]);
        Assert.Equal(["\x02" + new string('a', 66) + " ->", "<- \x02" + "aaaa"], MessageSplitter.Split("\x02" + new string('a', 70), 70, null, marks));
    }

    [Fact]
    public void The_tags_and_the_text_can_have_different_encodings()
    {
        Assert.Equal("@+draft/react=👍 PRIVMSG me café", TextEncodings.Decode([.. "@+draft/react=👍 PRIVMSG me caf"u8, 0xE9], TextEncodings.Western));
        Assert.Equal("PRIVMSG me café", TextEncodings.Decode([.. "PRIVMSG me café"u8, 0xC3], TextEncodings.Western));
    }

    [Fact]
    public void Text_that_is_not_utf8_uses_the_fallback()
    {
        Assert.Equal("é", TextEncodings.Decode([0xE9], TextEncodings.Western));
        Assert.Equal("é", TextEncodings.Decode([0xC3, 0xA9], TextEncodings.Western));
        Assert.Equal("Привет", TextEncodings.Decode(TextEncodings.Get("koi8-r").GetBytes("Привет"), TextEncodings.Get("koi8-r")));
    }

    // The example conversation in RFC 7677.
    private const string ServerFirst = "r=rOprNGfwEbeRWgbNEkqO%hvYDpWUa2RaTCAfuxFIlj)hNlF$k0,s=W22ZaJ0SNY7soEsUEjb6gQ==,i=4096";
    private const string ServerLast = "v=6rriTRBi23WpRR/wtup+mMhUZUn/dB5nLTJRsjl95G4=";

    [Theory]
    [InlineData("p\uD83Dss")]
    [InlineData("p\uFFFEss")]
    public void A_password_with_half_a_character_is_sent_as_it_is(string password)
    {
        Assert.Equal(password, ScramExchange.Prepare(password));
        _ = new ScramExchange(HashAlgorithmName.SHA256, password, password, "rOprNGfwEbeRWgbNEkqO");
    }

    private static string Step(ScramExchange scram, string challenge) =>
        Encoding.UTF8.GetString(scram.Respond(Encoding.UTF8.GetBytes(challenge)));

    [Fact]
    public void Scram_follows_the_published_example()
    {
        var scram = new ScramExchange(HashAlgorithmName.SHA256, "user", "pencil", "rOprNGfwEbeRWgbNEkqO");
        Assert.Equal("n,,n=user,r=rOprNGfwEbeRWgbNEkqO", Step(scram, ""));
        Assert.Equal(
            "c=biws,r=rOprNGfwEbeRWgbNEkqO%hvYDpWUa2RaTCAfuxFIlj)hNlF$k0,p=dHzbZapWIk4jUhN+Ute9ytag9zjfMHgsqmmiz7AndVQ=",
            Step(scram, ServerFirst));
        Assert.False(scram.IsComplete);
        Assert.Equal("", Step(scram, ServerLast));
        Assert.True(scram.IsComplete);
    }

    [Fact]
    public void Scram_refuses_a_server_that_does_not_know_the_password()
    {
        var scram = new ScramExchange(HashAlgorithmName.SHA256, "user", "pencil", "rOprNGfwEbeRWgbNEkqO");
        Step(scram, "");
        Step(scram, ServerFirst);
        Assert.Throws<SaslException>(() => Step(scram, "v=AAAA" + ServerLast[6..]));
        Assert.False(scram.IsComplete);
    }

    [Theory]
    [InlineData("r=other,s=W22ZaJ0SNY7soEsUEjb6gQ==,i=4096")]
    [InlineData("r=rOprNGfwEbeRWgbNEkqOx,s=W22ZaJ0SNY7soEsUEjb6gQ==,i=1")]
    [InlineData("r=rOprNGfwEbeRWgbNEkqOx,s=W22ZaJ0SNY7soEsUEjb6gQ==,i=2000000000")]
    public void Scram_refuses_bad_terms(string first)
    {
        var scram = new ScramExchange(HashAlgorithmName.SHA256, "user", "pencil", "rOprNGfwEbeRWgbNEkqO");
        Step(scram, "");
        Assert.Throws<SaslException>(() => Step(scram, first));
    }
}
