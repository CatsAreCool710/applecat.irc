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
using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Text;

namespace AppleCat.Irc.Net;

/// <summary>Asks a proxy to connect us onwards: SOCKS5 (RFC 1928, 1929) or HTTP CONNECT.</summary>
internal static class ProxyGreeting
{
    public static Task SendAsync(Stream stream, ProxySettings proxy, string host, int port, CancellationToken cancellation) =>
        proxy.Kind == ProxyKind.Http
            ? HttpAsync(stream, proxy, host, port, cancellation)
            : Socks5Async(stream, proxy, host, port, cancellation);

    private static async Task Socks5Async(
        Stream stream, ProxySettings proxy, string host, int port, CancellationToken cancellation)
    {
        var hasLogin = !string.IsNullOrEmpty(proxy.UserName);

        // Offer only the login when there is one: Tor keeps different logins on different routes.
        await stream.WriteAsync(new byte[] { 5, 1, (byte)(hasLogin ? 2 : 0) }, cancellation).ConfigureAwait(false);
        var choice = await ReadAsync(stream, 2, cancellation).ConfigureAwait(false);
        if (choice[0] != 5 || choice[1] != (hasLogin ? 2 : 0))
        {
            throw new ProxyException(hasLogin ? "The proxy doesn't take a login." : "The proxy needs a login, or isn't SOCKS5.");
        }

        if (hasLogin)
        {
            byte[] login = [1, .. Counted(proxy.UserName!), .. Counted(proxy.Password ?? "")];
            await stream.WriteAsync(login, cancellation).ConfigureAwait(false);
            if ((await ReadAsync(stream, 2, cancellation).ConfigureAwait(false))[1] != 0)
            {
                throw new ProxyException("The proxy refused the login.");
            }
        }

        byte[] address = !IPAddress.TryParse(host, out var ip) ? [3, .. Counted(host)]
            : [(byte)(ip.AddressFamily == AddressFamily.InterNetwork ? 1 : 4), .. ip.GetAddressBytes()];
        var portBytes = new byte[2];
        BinaryPrimitives.WriteUInt16BigEndian(portBytes, (ushort)port);
        await stream.WriteAsync((byte[])[5, 1, 0, .. address, .. portBytes], cancellation).ConfigureAwait(false);

        var answer = await ReadAsync(stream, 4, cancellation).ConfigureAwait(false);
        if (answer[0] != 5 || answer[1] != 0)
        {
            throw new ProxyException(answer[1] switch
            {
                2 => "The proxy doesn't allow that server.",
                3 => "The proxy can't reach the network.",
                4 => "The proxy can't reach the server.",
                5 => "The server refused the proxy's connection.",
                _ => $"The proxy couldn't connect (code {answer[1]}).",
            });
        }

        // The address it used, which nobody needs, but it has to be read past.
        var rest = answer[3] switch
        {
            1 => 4,
            4 => 16,
            3 => (await ReadAsync(stream, 1, cancellation).ConfigureAwait(false))[0],
            _ => throw new ProxyException("Invalid reply from the proxy."),
        };
        await ReadAsync(stream, rest + 2, cancellation).ConfigureAwait(false);
    }

    private static async Task HttpAsync(
        Stream stream, ProxySettings proxy, string host, int port, CancellationToken cancellation)
    {
        var where = (host.Contains(':', StringComparison.Ordinal) ? $"[{host}]" : host) + ":" + port.ToString(CultureInfo.InvariantCulture);
        var request = $"CONNECT {where} HTTP/1.1\r\nHost: {where}\r\n";
        if (!string.IsNullOrEmpty(proxy.UserName))
        {
            request += "Proxy-Authorization: Basic "
                + Convert.ToBase64String(Encoding.UTF8.GetBytes($"{proxy.UserName}:{proxy.Password}")) + "\r\n";
        }

        await stream.WriteAsync(Encoding.ASCII.GetBytes(request + "\r\n"), cancellation).ConfigureAwait(false);

        // A byte at a time, so as not to swallow the start of what the server says next.
        var answer = new byte[8192];
        var length = 0;
        do
        {
            if (length == answer.Length)
            {
                throw new ProxyException("Invalid reply from the proxy.");
            }

            if (await stream.ReadAsync(answer.AsMemory(length, 1), cancellation).ConfigureAwait(false) == 0)
            {
                throw new ProxyException("The proxy closed the connection.");
            }

            length++;
        }
        while (!answer.AsSpan(0, length).EndsWith("\r\n\r\n"u8));

        var status = Encoding.ASCII.GetString(answer, 0, length).Split("\r\n")[0].Split(' ');
        if (status.Length < 2 || !status[0].StartsWith("HTTP/1.", StringComparison.Ordinal) || !status[1].StartsWith('2'))
        {
            throw new ProxyException(status.Length > 1 && status[1] == "407"
                ? "The proxy needs a login, or refused it." : "The proxy refused: " + string.Join(' ', status.Skip(1)));
        }
    }

    private static byte[] Counted(string text)
    {
        var bytes = Encoding.UTF8.GetBytes(text);
        return bytes.Length is > 0 and < 256 || text.Length == 0
            ? [(byte)bytes.Length, .. bytes]
            : throw new ProxyException("A name or password is too long for the proxy.");
    }

    private static async Task<byte[]> ReadAsync(Stream stream, int count, CancellationToken cancellation)
    {
        var bytes = new byte[count];
        try
        {
            await stream.ReadExactlyAsync(bytes, cancellation).ConfigureAwait(false);
        }
        catch (EndOfStreamException)
        {
            throw new ProxyException("The proxy closed the connection.");
        }

        return bytes;
    }
}
