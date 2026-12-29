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

using System.Collections.Frozen;
using System.Diagnostics.CodeAnalysis;
using System.Text.RegularExpressions;

namespace AppleCat.Irc.Protocol;

/// <summary>Takes passwords out of lines before they reach a log.</summary>
public static partial class LineRedactor
{
    private const string Hidden = "[hidden]";

    /// <summary>The line, with anything secret replaced.</summary>
    public static string Redact(string line) => Redact(line, null);

    /// <summary>The same, where one more service has passwords told to it, whatever its name.</summary>
    public static string Redact(string line, string? service)
    {
        if (service is not null && TellsTo(line, service, out var message))
        {
            var start = $"{message.Command} {message[0]} ";
            var at = line.IndexOf(start, StringComparison.Ordinal);
            return (at < 0 ? start : line[..(at + start.Length)]) + Hidden;
        }

        line = ServerSecret().Replace(line, "$1" + Hidden);
        line = ServiceSecret().Replace(line, "$1" + Hidden);
        if (Bouncer().Match(line) is { Success: true } bouncer)
        {
            line = line[..bouncer.Index] + BouncerSecret().Replace(line[bouncer.Index..], "$1" + Hidden);
        }

        line = WithoutChannelKey(line);
        return JoinKey().Replace(line, "$1" + Hidden);
    }

    /// <summary>
    /// The text of a message to a service or bouncer, without the password that it holds. Anything
    /// else comes back as it is. This keeps more than <see cref="Redact(string)"/>, for showing people what they sent.
    /// </summary>
    public static string RedactMessage(string target, string text)
    {
        ArgumentNullException.ThrowIfNull(target);
        ArgumentNullException.ThrowIfNull(text);
        return IsService(target) && Told().Match(text) is { Success: true } match ? match.Groups[1].Value + " " + Hidden : text;
    }

    /// <summary>Whether a line holds a password or a channel's key, so that it shouldn't be kept or shown.</summary>
    public static bool HasSecret(string line) => HasSecret(line, null);

    /// <summary>The same, where one more service has passwords told to it, whatever its name.</summary>
    public static bool HasSecret(string line, string? service)
    {
        ArgumentNullException.ThrowIfNull(line);
        if (service is not null && TellsTo(line, service, out var told))
        {
            return Told().IsMatch(told.Last);
        }

        return IrcMessage.TryParse(line, out var message) && message switch
        {
            { Command: "PRIVMSG" or "NOTICE" or "SQUERY", Parameters.Length: > 1 } => RedactMessage(message[0], message.Last) != message.Last,
            { Command: "NS" or "NICKSERV" or "AUTHSERV" } => Told().IsMatch(string.Join(' ', message.Parameters)),
            _ => Redact(line) != line,
        };
    }

    private static bool TellsTo(string line, string service, [NotNullWhen(true)] out IrcMessage? message) =>
        IrcMessage.TryParse(line, out message) && message.Command.ToUpperInvariant() is "PRIVMSG" or "NOTICE" or "SQUERY" && message.Parameters.Length > 1
        && message[0].Split(',').Any(to => to.Split('@')[0].Equals(service.Split('@')[0], StringComparison.OrdinalIgnoreCase));

    /// <summary>Whether a name is that of a service or of a bouncer's module, such as NickServ, Q or *status.</summary>
    public static bool IsService(string name)
    {
        ArgumentNullException.ThrowIfNull(name);

        // Some networks want it with the server's name: NickServ@services.dal.net.
        var nick = name.Split('@')[0];
        return nick.EndsWith("serv", StringComparison.OrdinalIgnoreCase) || nick.StartsWith('*') || nick is "Q" or "X" or "q" or "x" || nick.Equals("X3", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Whether someone is one of the services that networks have. Unlike <see cref="IsService"/>, which
    /// would rather hide too much, this doesn't take anyone for one who only chose such a nick.
    /// </summary>
    public static bool IsKnownService(string name, string? host = null)
    {
        ArgumentNullException.ThrowIfNull(name);
        var nick = name.Split('@')[0];
        return nick.StartsWith('*') || Services.Contains(nick)
            || (nick is "Q" or "X" or "L" or "q" or "x" or "l" or "X3" or "x3" && (name.Contains('@', StringComparison.Ordinal) || (host is not null && (host.EndsWith(".quakenet.org", StringComparison.OrdinalIgnoreCase) || host.EndsWith("undernet.org", StringComparison.OrdinalIgnoreCase) || host.EndsWith(".afternet.org", StringComparison.OrdinalIgnoreCase)))));
    }

    private static readonly FrozenSet<string> Services = new[]
    {
        "NickServ", "ChanServ", "MemoServ", "OperServ", "BotServ", "HostServ", "GroupServ", "InfoServ", "StatServ", "SaslServ", "AuthServ", "HelpServ", "HelpServer",
        "ALIS", "Global", "SpamServ", "GameServ", "UserServ", "HistServ", "BouncerServ", "RootServ", "DevNull", "CTCPServ", "NeoStats", "SeenServ", "ConnectServ", "PingServ", "SessionServ", "ReportServ",
    }.ToFrozenSet(StringComparer.OrdinalIgnoreCase);

    // The commands that have a password after them. What comes before it can be shown.
    [GeneratedRegex(@"^\s*(\w*(?:identify|id|login|auth|register|ghost|group|drop|pass|newpass|regain|recover|release|password|passwd|set\s+\S*pass\w*|setpass|addnetwork|adduser|addserver|network\s+(?:create|update)|sasl\s+set-plain|set)|.*?\s-pass(?:word)?)\s+\S", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex Told();

    // MODE #channel +k key, and the server's answer with a channel's modes. The key's place among
    // several values depends on the server, so all of them go. K is something else on some servers.
    // Word by word rather than in one expression, which could take minutes on a line made for it.
    private static string WithoutChannelKey(string line)
    {
        if (ChannelModes().Match(line) is not { Success: true } modes)
        {
            return line;
        }

        // The first word has the modes, with a sign or without one.
        var isFirst = true;
        for (var start = modes.Length; start < line.Length; isFirst = false)
        {
            var end = line.IndexOf(' ', start);
            if (end < 0)
            {
                break;
            }

            var word = line.AsSpan(start, end - start).TrimStart(':');
            while (end < line.Length && line[end] == ' ')
            {
                end++;
            }

            if ((isFirst || word is ['+' or '-', ..]) && word.Contains('k') && end < line.Length)
            {
                return line[..end] + Hidden;
            }

            start = end;
        }

        return line;
    }

    [GeneratedRegex(@"^(?:@\S+ +)?(?::\S+ +)?(?:(?:SA)?MODE +[^\s\w]\S*|324 +\S+ +\S+) +", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex ChannelModes();

    // Commands whose whole content is secret. A mechanism's name or a lone + says nothing, but is
    // hidden too: guessing which is which isn't worth getting wrong.
    [GeneratedRegex(@"^((?:@\S+ +)?(?::\S+ +)?(?:PASS|AUTHENTICATE|OPER|REGISTER|VERIFY) +).*$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex ServerSecret();

    // What people tell the services: NickServ, NS, a bouncer's *status and so on.
    [GeneratedRegex(@"^((?:@\S+ +)?(?::\S+ +)?(?:(?:PRIVMSG|NOTICE|SQUERY) +(?:\S*Serv(?:@\S+)?|(?:X3|[QX])(?:@\S+)?|\*\S+|BouncerServ) +|ZNC +\*\S+ +|(?:NS|CS|NICKSERV|CHANSERV|AUTHSERV|IDENTIFY|LOGIN) +)).*$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex ServiceSecret();

    // The password a bouncer uses, among a network's other attributes.
    [GeneratedRegex(@"\bBOUNCER ", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex Bouncer();

    [GeneratedRegex(@"([ ;:]pass=)[^; ]*", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex BouncerSecret();

    // JOIN #channel key, but not the account and real name of an extended join from the server.
    [GeneratedRegex(@"^((?:@\S+ +)?JOIN +\S+ +).+$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex JoinKey();
}
