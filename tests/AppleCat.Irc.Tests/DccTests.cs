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

using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using AppleCat.Irc.Dcc;
using AppleCat.Irc.Text;

namespace AppleCat.Irc.Tests;

/// <summary>Files that go straight from one person to another.</summary>
public sealed class DccTests
{
    private static CancellationToken Stop => TestContext.Current.CancellationToken;

    [Theory]
    [InlineData("SEND cat.png 3232235777 5000 1234", "cat.png", "192.168.1.1", 5000, 1234L, null)]
    [InlineData("SEND photo.jpg 3232235777 5000", "photo.jpg", "192.168.1.1", 5000, null, null)]
    [InlineData("SEND \"my photo.jpg\" 3232235777 5000", "my photo.jpg", "192.168.1.1", 5000, null, null)]
    [InlineData("SEND cat 2.png 3232235777 5000 1234", "cat 2.png", "192.168.1.1", 5000, 1234L, null)]
    [InlineData("SEND \"my cat.png\" 3232235777 5000 1234", "my cat.png", "192.168.1.1", 5000, 1234L, null)]
    [InlineData("SEND my big cat.png 3232235777 5000 1234", "my big cat.png", "192.168.1.1", 5000, 1234L, null)]
    [InlineData("SEND cat 2.png 199 0 1234 77", "cat 2.png", "0.0.0.199", 0, 1234L, "77")]
    [InlineData("SEND cat.png 2001:db8::1 5000 0", "cat.png", "2001:db8::1", 5000, null, null)]
    [InlineData("send cat.png 192.168.1.1 5000 1234", "cat.png", "192.168.1.1", 5000, 1234L, null)]
    public void Reads_offers(string text, string name, string address, int port, long? size, string? token)
    {
        Assert.True(DccMessage.TryParse(text, out var offer));
        Assert.Equal((DccKind.Send, name, IPAddress.Parse(address), port, size, token), (offer.Kind, offer.Name, offer.Address, offer.Port, offer.Size, offer.Token));
    }

    [Theory]
    [InlineData("SEND")]
    [InlineData("SEND cat.png")]
    [InlineData("SEND \"cat.png 1 2 3")]
    [InlineData("SEND \"\" 3232235777 5000 1")]
    [InlineData("SEND cat.png 3232235777 0 1234")]
    [InlineData("SEND cat.png 3232235777 0")]
    [InlineData("SEND \"my cat.png\" 3232235777 0")]
    [InlineData("SEND \"my cat.png\" example.org 5000")]
    [InlineData("SEND my cat.png 3232235777 5000")]
    [InlineData("SEND cat.png 3232235777 70000 1234")]
    [InlineData("SEND cat.png evil.example 5000 1234")]
    [InlineData("SEND cat.png 010.1.1.1 5000 1234")]
    [InlineData("RESUME cat.png 0 10")]
    [InlineData("RESUME cat.png 5000 -1")]
    [InlineData("XMIT cat.png 1 2 3")]
    public void Refuses_what_makes_no_sense(string text) => Assert.False(DccMessage.TryParse(text, out _));

    [Fact]
    public void Reads_the_rest()
    {
        Assert.True(DccMessage.TryParse("RESUME \"my cat.png\" 5000 100", out var resume));
        Assert.Equal((DccKind.Resume, "my cat.png", 5000, 100L), (resume.Kind, resume.Name, resume.Port, resume.Size));
        Assert.True(DccMessage.TryParse("ACCEPT my cat.png 0 100 77", out var accept));
        Assert.Equal((DccKind.Accept, "my cat.png", 0, "77"), (accept.Kind, accept.Name, accept.Port, accept.Token));
        Assert.True(DccMessage.TryParse("CHAT chat 3232235777 5000", out var chat));
        Assert.Equal((DccKind.Chat, 5000), (chat.Kind, chat.Port));
        Assert.True(DccMessage.TryParse("TSEND a 3232235777 5000 1", out var turbo) && turbo.IsTurbo);
        Assert.True(DccMessage.TryParse("SEND a 199 0 1 77T", out turbo) && turbo is { IsTurbo: true, Token: "77" });
        Assert.True(DccMessage.TryParse("SSEND a 3232235777 5000 1", out var secure) && secure.IsSecure);
    }

    [Theory]
    [InlineData("SEND \"my cat.png\" 3232235777 5000 1234")]
    [InlineData("SEND cat.png 2001:db8::1 5000 1234 5")]
    [InlineData("RESUME cat.png 0 100 77")]
    [InlineData("ACCEPT cat.png 5000 100")]
    [InlineData("CHAT chat 3232235777 5000")]
    [InlineData("SCHAT chat 199 0 77")]
    [InlineData("SSEND cat.png 3232235777 5000 1234")]
    public void Writes_them(string text)
    {
        Assert.True(DccMessage.TryParse(text, out var message));
        Assert.Equal(text, message.ToString());
    }

    [Fact]
    public void Writes_names_that_cannot_be_misread()
    {
        var offer = new DccMessage { Kind = DccKind.Send, Name = "a \"b\"\r\nQUIT", Port = 0, Size = 1, Token = "7" };
        Assert.Equal("SEND \"a _b___QUIT\" 199 0 1 7", offer.ToString());
    }

    [Fact]
    public void Knows_where_not_to_connect_to()
    {
        foreach (var address in (string[])["127.0.0.1", "::1", "::ffff:127.0.0.1", "0.0.0.0", "0.0.0.199", "::", "224.0.0.1", "255.255.255.255", "ff02::1"])
        {
            Assert.NotNull(DccMessage.WhyNot(IPAddress.Parse(address), 5000));
        }

        Assert.NotNull(DccMessage.WhyNot(null, 5000));
        Assert.NotNull(DccMessage.WhyNot(IPAddress.Parse("192.168.1.1"), 80));
        Assert.Null(DccMessage.WhyNot(IPAddress.Parse("192.168.1.1"), 5000));
        Assert.Null(DccMessage.WhyNot(IPAddress.Parse("2001:db8::1"), 5000));
    }

    /// <summary>Macs have only the first of the addresses that start with 127.</summary>
    public static bool HasTwoAddresses => !OperatingSystem.IsMacOS();

    [Fact(Skip = "This system has one address of its own", SkipUnless = nameof(HasTwoAddresses))]
    public async Task Goes_out_from_the_chosen_address()
    {
        using var listener = DccListener.Open(0, 0);
        var accepting = listener.AcceptAsync(Stop);
        await using var b = await DccConnection.OpenAsync(IPAddress.Loopback, listener.Port, null, IPAddress.Parse("127.0.0.2"), Stop);
        await using var a = await accepting;
        Assert.Equal("127.0.0.2", ((IPEndPoint)a.Socket.RemoteEndPoint!).Address.MapToIPv4().ToString());
    }

    [Theory]
    [InlineData("127.0.0.1", "::1", "is IPv6")]
    [InlineData("::1", "127.0.0.1", "is IPv4")]
    [InlineData("127.0.0.1", "192.0.2.77", "doesn't have the local address")]
    public async Task Refuses_to_go_another_way_than_from_the_chosen_address(string to, string from, string why)
    {
        using var listener = DccListener.Open(0, 0);
        var e = await Assert.ThrowsAsync<IOException>(() => DccConnection.OpenAsync(IPAddress.Parse(to), listener.Port, null, IPAddress.Parse(from), Stop));
        Assert.Contains(why, e.Message, StringComparison.Ordinal);
        Assert.Contains(from, e.Message, StringComparison.Ordinal);
    }

    private static async Task<(NetworkStream A, NetworkStream B)> Connect()
    {
        using var listener = DccListener.Open(0, 0);
        var accepting = listener.AcceptAsync(Stop);
        var b = await DccConnection.OpenAsync(IPAddress.Loopback, listener.Port, null, null, Stop);
        return (await accepting, b);
    }

    private static async Task<(Stream A, Stream B)> ConnectSecurely()
    {
        var (a, b) = await Connect();
        var first = DccConnection.SecureAsync(a, hasListened: true, Stop);
        var second = DccConnection.SecureAsync(b, hasListened: false, Stop);
        var (one, other) = (await first, await second);

        // Both people can compare it.
        Assert.Equal(64, one.Fingerprint.Length);
        Assert.Equal(one.Fingerprint, other.Fingerprint);
        return (one.Connection, other.Connection);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Talks_both_ways(bool isSecure)
    {
        var (plainA, plainB) = isSecure ? (null, null) : await Connect();
        var (a, b) = isSecure ? await ConnectSecurely() : (plainA!, plainB!);
        await using var ann = new DccChat(a);
        await using var bob = new DccChat(b);
        await ann.SayAsync("Hi, größe 🐈", false, Stop);
        await ann.SayAsync("one\r\ntwo\n", false, Stop);
        await bob.SayAsync("waves", true, Stop);
        Assert.Equal(("Hi, größe 🐈", false), await bob.ReadAsync(Stop));
        Assert.Equal(("one", false), await bob.ReadAsync(Stop));
        Assert.Equal(("two", false), await bob.ReadAsync(Stop));
        Assert.Equal(("waves", true), await ann.ReadAsync(Stop));
        await bob.DisposeAsync();
        Assert.Null(await ann.ReadAsync(Stop));
    }

    [Fact]
    public async Task Direct_chat_reads_old_text_and_utf8_in_the_same_conversation()
    {
        var input = new MemoryStream([.. "caf"u8, 0xE9, .. "\ncafé\n@Andr"u8, 0xE9, .. " hi\n"u8]);
        await using var chat = new DccChat(input, fallback: TextEncodings.Western);
        Assert.Equal(("café", false), await chat.ReadAsync(Stop));
        Assert.Equal(("café", false), await chat.ReadAsync(Stop));
        Assert.Equal(("@André hi", false), await chat.ReadAsync(Stop));
        Assert.Null(await chat.ReadAsync(Stop));
    }

    [Fact]
    public async Task A_direct_line_the_length_of_an_irc_message_keeps_its_last_letter()
    {
        var text = new string('a', 509) + "é";
        var input = new MemoryStream(TextEncodings.Western.GetBytes(text + "\n"));
        await using var chat = new DccChat(input, fallback: TextEncodings.Western);
        Assert.Equal((text, false), await chat.ReadAsync(Stop));
    }

    [Fact]
    public async Task Direct_chat_sends_text_and_actions_in_the_chosen_encoding()
    {
        var output = new MemoryStream();
        await using var chat = new DccChat(output, sending: TextEncodings.Western);
        await chat.SayAsync("café", false, Stop);
        await chat.SayAsync("café", true, Stop);
        Assert.Equal<byte>([.. "caf"u8, 0xE9, .. "\n\u0001ACTION caf"u8, 0xE9, 1, 10], output.ToArray());
    }

    [Fact]
    public async Task A_symbol_in_an_old_encoding_does_not_start_a_line_in_a_direct_chat()
    {
        var output = new MemoryStream();
        var old = System.Text.CodePagesEncodingProvider.Instance.GetEncoding("koi8-r")!;
        await using var chat = new DccChat(output, sending: old);
        await chat.SayAsync("one\u25D9two\r\nthree", false, Stop);
        Assert.Equal("one?two\nthree\n"u8.ToArray(), output.ToArray());
    }

    [Fact]
    public async Task Cuts_an_endless_line_between_letters()
    {
        var (a, b) = await Connect();
        await using var bob = new DccChat(b);
        await a.WriteAsync(System.Text.Encoding.UTF8.GetBytes("a" + new string('é', 6000) + "\r\nlast"), Stop);
        await a.DisposeAsync();
        var first = (await bob.ReadAsync(Stop))!.Value.Text;
        var second = (await bob.ReadAsync(Stop))!.Value.Text;
        Assert.Equal(DccChat.LongestLine - 1, System.Text.Encoding.UTF8.GetByteCount(first));
        Assert.Equal("a" + new string('é', 6000), first + second);
        Assert.Equal("last", (await bob.ReadAsync(Stop))!.Value.Text);
        Assert.Null(await bob.ReadAsync(Stop));
    }

    [Fact]
    public async Task Moves_a_file_encrypted()
    {
        var content = Content(2_000_000);
        var (a, b) = await ConnectSecurely();
        await using var _ = a;
        await using var target = new MemoryStream();
        var sending = DccConnection.SendAsync(a, new MemoryStream(content), null, Stop);
        await DccConnection.ReceiveAsync(b, target, content.Length, long.MaxValue, false, null, Stop);
        await b.DisposeAsync();
        await sending;
        Assert.Equal(content, target.ToArray());
    }

    private static byte[] Content(int size)
    {
        var content = new byte[size];
        new Random(1).NextBytes(content);
        return content;
    }

    [Theory]
    [InlineData(1, 0, false)]
    [InlineData(3_000_000, 0, false)]
    [InlineData(3_000_000, 1_234_567, false)]
    [InlineData(3_000_000, 0, true)]
    public async Task Moves_a_file(int size, int from, bool isTurbo)
    {
        var content = Content(size);
        var (a, b) = await Connect();
        await using var _ = a;
        await using var source = new MemoryStream(content) { Position = from };
        await using var target = new MemoryStream();
        target.Write(content.AsSpan(0, from));
        long last = 0;
        var sending = DccConnection.SendAsync(a, source, null, Stop);
        await DccConnection.ReceiveAsync(b, target, size, long.MaxValue, isTurbo, n => last = n, Stop);
        await b.DisposeAsync();
        await sending;
        Assert.Equal(size, last);
        Assert.Equal(content, target.ToArray());
    }

    [Fact]
    public async Task Both_ends_know_when_it_was_cut_off()
    {
        var (a, b) = await Connect();
        await using (b)
        {
            await a.WriteAsync(new byte[100], Stop);
            await a.DisposeAsync();
            await Assert.ThrowsAsync<IOException>(() => DccConnection.ReceiveAsync(b, new MemoryStream(), 200, 0, false, null, Stop));
        }

        (a, b) = await Connect();
        await using (a)
        {
            // They have some of it, say so, and leave.
            var sending = DccConnection.SendAsync(a, new MemoryStream(new byte[1000]), null, Stop);
            await b.ReadExactlyAsync(new byte[1000], Stop);
            await b.WriteAsync(new byte[] { 0, 0, 0, 9 }, Stop);
            await b.DisposeAsync();
            await Assert.ThrowsAsync<IOException>(() => sending);
        }
    }

    [Fact]
    public async Task Takes_no_more_than_it_was_told()
    {
        var (a, b) = await Connect();
        await using var _ = a;
        await using var __ = b;
        await a.WriteAsync(new byte[300], Stop);
        var target = new MemoryStream();
        await DccConnection.ReceiveAsync(b, target, 200, 0, false, null, Stop);
        Assert.Equal(200, target.Length);

        // Without a size, there is still an end to it.
        a.Socket.Shutdown(SocketShutdown.Send);
        target = new MemoryStream();
        await DccConnection.ReceiveAsync(b, target, null, 1000, true, null, Stop);
        Assert.Equal(100, target.Length);
        (var c, var d) = await Connect();
        await using var ___ = c;
        await using var ____ = d;
        await c.WriteAsync(new byte[300], Stop);
        await Assert.ThrowsAsync<IOException>(() => DccConnection.ReceiveAsync(d, new MemoryStream(), null, 200, true, null, Stop));
    }

    [Fact]
    public async Task Says_how_much_there_is_as_other_clients_expect()
    {
        var (a, b) = await Connect();
        await using var _ = a;
        await using var __ = b;
        await a.WriteAsync(new byte[70_000], Stop);
        await DccConnection.ReceiveAsync(b, new MemoryStream(), 70_000, 0, false, null, Stop);
        await b.DisposeAsync();
        var told = new MemoryStream();
        await a.CopyToAsync(told, Stop);
        Assert.Equal(0, told.Length % 4);
        Assert.Equal(70_000u, BinaryPrimitives.ReadUInt32BigEndian(told.ToArray().AsSpan()[^4..]));
    }
}
