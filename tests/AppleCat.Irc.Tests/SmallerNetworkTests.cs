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

using AppleCat.Irc.Protocol;
using AppleCat.Irc.Sasl;
using AppleCat.Irc.Session;
using AppleCat.Irc.Text;

namespace AppleCat.Irc.Tests;

/// <summary>What some networks and servers do in a way of their own.</summary>
public sealed class SmallerNetworkTests
{
    [Fact]
    public void A_password_is_proved_without_sending_it()
    {
        const string Challenge = "12345678901234567890123456789012";
        Assert.Equal("f6eced34321a69c270472d06c50e959c48e9fd323b2c5d3194f44b50a118a7ea", ChallengeAuth.Answer("mooking", "0000000000", Challenge));

        // Names are the same in either case, as IRC has it, and only ten characters of a password count.
        Assert.Equal(ChallengeAuth.Answer("moo{king}^", "0000000000", Challenge), ChallengeAuth.Answer("MOO[KING]~", "0000000000EXTRA", Challenge));
        Assert.NotEqual(ChallengeAuth.Answer("mooking", "1", Challenge), ChallengeAuth.Answer("mooking", "2", Challenge));
    }

    [Fact]
    public async Task What_the_server_supports_and_modes_in_the_list_are_told()
    {
        await using var p = new Pretend();
        p.Network.Connect();
        var server = await p.Accept();
        await server.Expect("USER");
        server.Send(":s 001 me :Hi", ":s 005 me NETWORK=Test CHANTYPES=# :are supported by this server", ":s 376 me :End");
        var support = await p.Next<ServerSupportEvent>();
        Assert.Equal(["NETWORK=Test", "CHANTYPES=#"], support.Tokens);
        Assert.Equal("are supported by this server", support.Text);
        await p.Next<ReadyEvent>();
        await p.Network.SendAsync(new IrcMessage("LIST"));
        await server.Expect("LIST");
        server.Send(":s 322 me #a 5 :[+nt] Cats", ":s 322 me #b 6 :Dogs", ":s 323 me :End");
        var listed = await p.Next<ListedChannelEvent>();
        Assert.Equal(("Cats", "+nt"), (listed.Topic, listed.Modes));
        listed = await p.Next<ListedChannelEvent>();
        Assert.Equal(("Dogs", ""), (listed.Topic, listed.Modes));
    }

    [Fact]
    public async Task Tags_stay_in_utf8_when_text_goes_out_in_an_old_encoding()
    {
        await using var p = new Pretend(Pretend.Settings() with { SendEncoding = TextEncodings.Western });
        p.Network.Connect();
        var server = await p.Accept();
        await server.Expect("USER");
        server.Send(":s CAP * LS :message-tags", ":s CAP * ACK :message-tags", ":s 001 me :Hi", ":s 376 me :End");
        await p.Next<ReadyEvent>();

        await p.Network.ReactAsync("#a", "m1", "👍");
        await server.Expect("@");
        Assert.Contains(server.SentBytes, line => line.AsSpan().StartsWith("@+draft/react=👍;"u8));

        await p.Network.SayAsync("#a", "é", replyTo: "m1");
        await server.Expect("@");
        Assert.Contains(server.SentBytes, line => line.AsSpan().SequenceEqual([.. "@+draft/reply=m1;+reply=m1 PRIVMSG #a "u8, (byte)0xE9]));
    }

    [Fact]
    public async Task The_tag_limit_counts_utf8_bytes_even_in_an_old_encoding()
    {
        await using var p = new Pretend(Pretend.Settings() with { SendEncoding = TextEncodings.Western });
        p.Network.Connect();
        var server = await p.Accept();
        await server.Expect("USER");
        server.Send(":s CAP * LS :message-tags", ":s CAP * ACK :message-tags", ":s 001 me :Hi", ":s 376 me :End");
        await p.Next<ReadyEvent>();
        var tooLong = string.Concat(Enumerable.Repeat("👍", 1024));
        Assert.Equal("TOO_LONG", (await Assert.ThrowsAsync<RequestFailedException>(() => p.Network.ReactAsync("#a", "m1", tooLong))).Code);
    }

    [Fact]
    public async Task Typing_on_BitlBee_goes_its_own_way()
    {
        await using var p = new Pretend();
        p.Network.Connect();
        var server = await p.Accept();
        await server.Expect("USER");
        server.Send(":s 001 me :Hi", ":s 005 me NETWORK=BitlBee :are supported by this server", ":s 376 me :End");
        await p.Next<ReadyEvent>();
        server.Send(":ann!u@h PRIVMSG me :\u0001TYPING 1\u0001");
        var typing = await p.Next<TypingEvent>();
        Assert.Equal(("ann", TypingState.Active), (typing.Conversation, typing.State));
        await p.Network.SetTypingAsync("root", TypingState.Active);
        await p.Network.SetTypingAsync("&bitlbee", TypingState.Active);
        await p.Network.SetTypingAsync("ann", TypingState.Active);
        Assert.Equal("PRIVMSG ann :\u0001TYPING 1\u0001", await server.Expect("PRIVMSG"));
        await p.Network.SetTypingAsync("ann", TypingState.Done);
        await p.Pass(5);
        Assert.Equal("PRIVMSG ann :\u0001TYPING 0\u0001", await server.Expect("PRIVMSG"));
    }

    [Fact]
    public void Codes_of_terminals_are_colors_and_no_text()
    {
        const string Art = "\u001b[1;31mred\u001b[0m plain \u001b[38;5;196mexact\u001b[48;2;1;2;3mdeep\u001b[2Jgone\u001b[m";
        Assert.Equal("red plain exactdeepgone", FormattedText.Strip(Art));
        var spans = FormattedText.Parse(Art);
        Assert.Equal(["red", " plain ", "exact", "deepgone"], spans.Select(s => s.Text));
        Assert.Equal(new TextStyle(Bold: true, Foreground: TextColor.Exact(0xAA0000)), spans[0].Style);
        Assert.Equal(default, spans[1].Style);
        Assert.Equal(TextColor.Exact(0xFF0000), spans[2].Style.Foreground);
        Assert.Equal(TextColor.Exact(0x010203), spans[3].Style.Background);

        // Cut off, or something else.
        Assert.Equal("[31", FormattedText.Strip("\u001b[31"));
        Assert.Equal("x", FormattedText.Strip("x\u001b"));
    }

    [Fact]
    public async Task Programs_can_send_each_other_tags()
    {
        await using var p = new Pretend();
        p.Network.Connect();
        var server = await p.Accept();
        await server.Expect("USER");
        server.Send(":s CAP * LS :message-tags", ":s CAP * ACK :message-tags", ":s 001 me :Hi", ":s 376 me :End");
        await p.Next<ReadyEvent>();
        await p.Network.SendTagAsync("ann", "example.org/seen", "id1");
        Assert.Equal("@+example.org/seen=id1 TAGMSG ann", await server.Expect("@"));
        server.Send("@+typing=active;+example.org/seen=id2 :ann!u@h TAGMSG me");
        var tag = await p.Next<ClientTagEvent>();
        Assert.Equal(("ann", "example.org/seen", "id2"), (tag.Conversation, tag.Name, tag.Value));
    }
}
