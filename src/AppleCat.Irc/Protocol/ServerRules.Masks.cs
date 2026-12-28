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

using System.Buffers;
using System.Collections.Frozen;
using System.Net;
using System.Net.Sockets;
using AppleCat.Irc.Session;

namespace AppleCat.Irc.Protocol;

/// <summary>What a ban goes by.</summary>
public enum BanKind
{
    /// <summary>Everyone from the same address: <c>*!*@host</c>.</summary>
    Host,

    /// <summary>One nick, wherever from: <c>nick!*@*</c>.</summary>
    Nick,

    /// <summary>One user name at one address: <c>*!*user@host</c>.</summary>
    User,

    /// <summary>Everyone from the same provider or network: <c>*!*@*.example.com</c>.</summary>
    Domain,

    /// <summary>One account, whatever the nick and address. Only some servers have it.</summary>
    Account,

    /// <summary>One user name at the same provider or network: <c>*!*user@*.example.com</c>.</summary>
    Normal,

    /// <summary>The parts that are given with it.</summary>
    Custom,
}

/// <summary>What a mask of one's own kind goes by. <see cref="Host"/> counts more than <see cref="Domain"/>.</summary>
[Flags]
public enum BanParts
{
    /// <summary>Nothing.</summary>
    None = 0,

    /// <summary>The nick.</summary>
    Nick = 1,

    /// <summary>The user name.</summary>
    User = 2,

    /// <summary>The whole host.</summary>
    Host = 4,

    /// <summary>The provider or network of the host.</summary>
    Domain = 8,
}

/// <content>Bans, quiets and names, the way this server wants them.</content>
public sealed partial class ServerRules
{
    private static readonly SearchValues<char> NotInChannels = SearchValues.Create(" ,\a\r\n\0");

    /// <summary>
    /// The mask for banning someone, or null when it can't be made: the address or account isn't
    /// known, or the server has no bans by account.
    /// </summary>
    /// <param name="user">Whom to ban.</param>
    /// <param name="kind">By what.</param>
    /// <param name="server">The server's name. A host inside its own domain is one it gave someone, so a ban on the domain would fit many.</param>
    /// <param name="parts">What it goes by when it is <see cref="BanKind.Custom"/>. The host when it is nothing.</param>
    public string? BanMask(UserInfo user, BanKind kind, string? server = null, BanParts parts = BanParts.None)
    {
        ArgumentNullException.ThrowIfNull(user);
        return kind switch
        {
            BanKind.Normal => MaskOf(user, BanParts.User | BanParts.Domain, server),
            BanKind.Custom => MaskOf(user, parts == BanParts.None ? BanParts.Host : parts, server),
            BanKind.Nick => user.Nick + "!*@*",
            BanKind.Account => user.Account is { Length: > 0 } account && AccountBanName is { } name ? $"{ExtendedBanPrefix}{name}:{account}" : null,
            _ when user.Host is not { Length: > 0 } => null,
            BanKind.User when user.User?.TrimStart('~') is { Length: > 0 } login => $"*!*{login}@{user.Host}",
            BanKind.User => null,
            BanKind.Domain => "*!*@" + (IsInside(user.Host!, server) ? user.Host : Domain(user.Host!)),
            _ => "*!*@" + user.Host,
        };
    }

    private static string? MaskOf(UserInfo user, BanParts parts, string? server)
    {
        var login = user.User?.TrimStart('~');
        if ((parts.HasFlag(BanParts.User) && string.IsNullOrEmpty(login)) || ((parts & (BanParts.Host | BanParts.Domain)) != 0 && string.IsNullOrEmpty(user.Host)))
        {
            return null;
        }

        var host = parts.HasFlag(BanParts.Host) ? user.Host : parts.HasFlag(BanParts.Domain) ? IsInside(user.Host!, server) ? user.Host : Domain(user.Host!) : "*";
        return $"{(parts.HasFlag(BanParts.Nick) ? user.Nick : "*")}!{(parts.HasFlag(BanParts.User) ? "*" + login : "*")}@{host}";
    }

    /// <summary>
    /// The mode and value that keep a mask from talking without keeping it out, or null when the
    /// server can't do that. Add it to quiet someone, and remove it to let them talk again.
    /// </summary>
    public (char Mode, string Value)? QuietFor(string mask)
    {
        ArgumentNullException.ThrowIfNull(mask);

        // Some servers have a list of the quieted, and others a kind of ban that only quiets.
        // Where q makes someone an owner, it isn't among the lists.
        return ListModes.Contains('q', StringComparison.Ordinal) ? ('q', mask)
            : ExtendedBanKinds.Contains('q', StringComparison.Ordinal) ? ('b', $"{ExtendedBanPrefix}q:{mask}")
            : ExtendedBanKinds.Contains('m', StringComparison.Ordinal) ? ('b', $"{ExtendedBanPrefix}m:{mask}")
            : null;
    }

    /// <summary>
    /// The channel that someone means, with the sign in front that they left out. Null for what no
    /// channel can be called.
    /// </summary>
    public string? ReadChannelName(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        text = text.Trim();
        if (ChannelTypes.Length == 0 || text.TrimStart([.. ChannelTypes]).Length == 0 || text.AsSpan().ContainsAny(NotInChannels))
        {
            return null;
        }

        return IsChannel(text) ? text : (ChannelTypes.Contains('#', StringComparison.Ordinal) ? '#' : ChannelTypes[0]) + text;
    }

    private static string Domain(string host)
    {
        if (IPAddress.TryParse(host, out var address))
        {
            if (address.AddressFamily == AddressFamily.InterNetwork)
            {
                // Fewer numbers are an address too, but nobody writes one that way on IRC.
                return host.Count(c => c == '.') != 3 ? host : host[..(host.LastIndexOf('.') + 1)] + "*";
            }

            // Half of it is the network, but servers compare text, so go by how it is written.
            var isShort = host.IndexOf("::", StringComparison.Ordinal);
            var groups = (isShort < 0 ? host : host[..isShort]).Split(':', StringSplitOptions.RemoveEmptyEntries);
            return groups.Length == 0 ? host : string.Join(':', groups.Take(4)) + (groups.Length < 4 ? "::*" : ":*");
        }

        var parts = host.Split(':');
        if (parts is [_, _, _, "IP"])
        {
            // A hidden address: the whole, the network of the last digits, and the customer's network.
            return $"*:{parts[2]}:IP";
        }

        // A name of only two parts is a domain already, and one without a dot is a server's cloak.
        var labels = host.Split('.');
        return labels.Length < 3 || IsCloakOfOne(host, labels) || (labels.Length == 3 && IsForEveryone(labels[1], labels[2])) ? host : "*" + host[labels[0].Length..];
    }

    /// <summary>
    /// A hidden host that names one person or one gateway, such as project/ann and
    /// ann.users.example.org. What is left without its first part would fit all of the network.
    /// </summary>
    private static bool IsCloakOfOne(string host, string[] labels) =>
        host.Contains('/', StringComparison.Ordinal) || labels[1].Equals("users", StringComparison.OrdinalIgnoreCase);

    /// <summary>Whether a host is in the same domain as the server.</summary>
    private static bool IsInside(string host, string? server)
    {
        if (server is null || IPAddress.TryParse(server, out _) || server.Split('.') is not { Length: >= 2 } labels)
        {
            return false;
        }

        var domain = string.Join('.', labels.TakeLast(labels.Length > 2 && IsForEveryone(labels[^2], labels[^1]) ? 3 : 2));
        return host.EndsWith("." + domain, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>Whether anyone can have a name right under this, as with co.uk, com.au and names for home connections.</summary>
    private static bool IsForEveryone(string name, string ending) =>
        (ending.Length == 2 && (name.Length <= 3 || UnderCountries.Contains(name))) || HomeNames.Contains($"{name}.{ending}");

    private static readonly FrozenSet<string> UnderCountries =
        new[] { "asso", "gouv", "info", "name", "firm", "school", "geek", "maori", "kiwi", "store", "blog", "conf", "coop", "police", "priv" }.ToFrozenSet(StringComparer.OrdinalIgnoreCase);

    private static readonly FrozenSet<string> HomeNames = new[]
    {
        "duckdns.org", "ddns.net", "dyndns.org", "dyndns.info", "dyndns.biz", "dyndns.tv", "no-ip.org", "no-ip.biz", "no-ip.info", "noip.me", "hopto.org", "hopto.me", "zapto.org",
        "sytes.net", "myftp.org", "myftp.biz", "servebeer.com", "servehttp.com", "homeip.net", "homelinux.org", "homelinux.net", "homelinux.com", "homeunix.org", "homeunix.net", "homeunix.com",
        "ath.cx", "mooo.com", "chickenkiller.com", "dynu.net", "freeddns.org", "spdns.de", "goip.de", "dynv6.net", "myfritz.net", "selfhost.eu", "ts.net", "vpnplus.to", "github.io", "herokuapp.com",
    }.ToFrozenSet(StringComparer.OrdinalIgnoreCase);
}
