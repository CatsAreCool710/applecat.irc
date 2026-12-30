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

namespace AppleCat.Irc.Protocol;

/// <summary>What an <c>irc:</c> or <c>ircs:</c> link points to.</summary>
public sealed record IrcLink(string Host, int Port, bool UseTls, string? Channel, string? Key)
{
    /// <summary>Reads a link such as <c>ircs://irc.example.org/#cats?key</c>. Returns null for any other text.</summary>
    public static IrcLink? Parse(string text)
    {
        ArgumentNullException.ThrowIfNull(text);

        // Few people write the # of a channel as links want it.
        var hash = text.IndexOf('#', StringComparison.Ordinal);
        if (hash >= 0)
        {
            text = text[..hash] + "%23" + text[(hash + 1)..].Replace("#", "%23", StringComparison.Ordinal);
        }

        if (!Uri.TryCreate(text, UriKind.Absolute, out var uri) || uri.Scheme is not ("irc" or "ircs") || uri.Host.Length == 0)
        {
            return null;
        }

        // An irc: link may be old. Encryption is tried unless it names a port that may not have it.
        var useTls = uri.Scheme == "ircs" || uri.Port is -1 or 6697;
        var channel = Uri.UnescapeDataString(uri.AbsolutePath.TrimStart('/')).Split(',')[0];
        if (channel.AsSpan().ContainsAny("\r\n\0 "))
        {
            return null;
        }

        var key = Uri.UnescapeDataString(uri.Query.TrimStart('?'));
        return new IrcLink(
            uri.HostNameType == UriHostNameType.IPv6 ? uri.DnsSafeHost : uri.Host,
            uri.Port == -1 ? 6697 : uri.Port,
            useTls,
            channel.Length == 0 ? null : channel[0] is '#' or '&' or '+' or '!' ? channel : "#" + channel,
            key.Length == 0 || key.AsSpan().ContainsAny("\r\n\0 ") ? null : key);
    }

    internal static string HostAndPort(string host, int port) =>
        (host.Contains(':', StringComparison.Ordinal) && !host.StartsWith('[') ? $"[{host}]" : host)
        + ":" + port.ToString(System.Globalization.CultureInfo.InvariantCulture);

    /// <summary>The place only: never the key.</summary>
    public override string ToString() => $"{(UseTls ? "ircs" : "irc")}://{HostAndPort(Host, Port)}/{Channel}";
}
