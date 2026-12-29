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
    public static string Redact(string line, string? service) => Redact(line, service, false);

    /// <summary>The same, on BitlBee when <paramref name="isBitlBee"/> is true, where passwords are told to root.</summary>
    public static string Redact(string line, string? service, bool isBitlBee)
    {
        if (TellsAService(line, service, isBitlBee, out var message))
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
    public static string RedactMessage(string target, string text) => RedactMessage(target, text, false);

    /// <summary>The same, on BitlBee when <paramref name="isBitlBee"/> is true, where passwords are told to root.</summary>
    public static string RedactMessage(string target, string text, bool isBitlBee)
    {
        ArgumentNullException.ThrowIfNull(target);
        ArgumentNullException.ThrowIfNull(text);
        if (isBitlBee && target.Split(',').Any(IsRoot) && ShownOfRoot(text) is { } shown)
        {
            return shown + " " + Hidden;
        }

        return target.Split(',').Any(IsService) && Told().Match(text) is { Success: true } match ? match.Groups[1].Value + " " + Hidden : text;
    }

    /// <summary>Whether a line holds a password or a channel's key, so that it shouldn't be kept or shown.</summary>
    public static bool HasSecret(string line) => HasSecret(line, null);

    /// <summary>The same, where one more service has passwords told to it, whatever its name.</summary>
    public static bool HasSecret(string line, string? service) => HasSecret(line, service, false);

    /// <summary>The same, on BitlBee when <paramref name="isBitlBee"/> is true, where passwords are told to root.</summary>
    public static bool HasSecret(string line, string? service, bool isBitlBee)
    {
        ArgumentNullException.ThrowIfNull(line);
        if (TellsAService(line, service, isBitlBee, out var told))
        {
            // Without a colon, each word is a parameter of its own.
            var text = string.Join(' ', told.Parameters.Skip(1));
            return RedactMessage(told[0], text, isBitlBee) != text || (told[0].Split(',').Any(to => IsNamed(to, service)) && Told().IsMatch(text));
        }

        return IrcMessage.TryParse(line, out var message) && message.Command.ToUpperInvariant() switch
        {
            "NS" or "NICKSERV" or "AUTHSERV" => Told().IsMatch(string.Join(' ', message.Parameters)),
            "BITLBEE" => ShownOfRoot(string.Join(' ', message.Parameters)) is not null,
            _ => Redact(line) != line,
        };
    }

    /// <summary>Whether a line says something to a service, alone or among others.</summary>
    private static bool TellsAService(string line, string? service, bool isBitlBee, [NotNullWhen(true)] out IrcMessage? message) =>
        IrcMessage.TryParse(line, out message) && message.Command.ToUpperInvariant() is "PRIVMSG" or "NOTICE" or "SQUERY" && message.Parameters.Length > 1
        && message[0].Split(',').Any(to => IsService(to) || (isBitlBee && IsRoot(to)) || IsNamed(to, service));

    private static bool IsNamed(string to, string? service) =>
        service is not null && to.Split('@')[0].Equals(service.Split('@')[0], StringComparison.OrdinalIgnoreCase);

    /// <summary>Whether what is said there goes to the one who runs BitlBee: root itself, or a channel for talking to it.</summary>
    private static bool IsRoot(string name) => name.StartsWith('&') || name.Split('@')[0].Equals("root", StringComparison.OrdinalIgnoreCase);

    /// <summary>What can be shown of a command for BitlBee that has a password after it, or null when it has none.</summary>
    private static string? ShownOfRoot(string text)
    {
        // It takes any beginning of a word that is clear, and quotes around it.
        static bool Is(string word, string command, int least) => word.Length >= least && command.StartsWith(word, StringComparison.OrdinalIgnoreCase);
        var start = Addressed().Match(text).Length;
        var words = Word().Matches(text, start).ToList();
        string At(int index) => index < words.Count ? words[index].Value.Trim('"', '\'') : "";
        var isAccount = Is(At(0), "account", 2);
        var last = Is(At(0), "identify", 2) || Is(At(0), "register", 3) || Is(At(0), "drop", 2) ? 0
            : isAccount && Is(At(1), "add", 1) ? 1
            : isAccount || Is(At(0), "set", 2) || Is(At(0), "channel", 3) ? words.FindIndex(w => w.Value.Contains("pass", StringComparison.OrdinalIgnoreCase))
            : -1;
        return last >= 0 && last < words.Count - 1 ? text[..(words[last].Index + words[last].Length)] : null;
    }

    // Someone's nick in front, as in "root: help".
    [GeneratedRegex(@"^\s*(?:[^\s:,]+[:,])?\s*", RegexOptions.CultureInvariant)]
    private static partial Regex Addressed();

    [GeneratedRegex(@"\S+", RegexOptions.CultureInvariant)]
    private static partial Regex Word();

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
    [GeneratedRegex(@"^((?:@\S+ +)?(?::\S+ +)?(?:PASS|AUTHENTICATE|AUTH|OPER|VHOST|REGISTER|VERIFY) +).*$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex ServerSecret();

    // What people tell the services: NickServ, NS, a bouncer's *status and so on.
    [GeneratedRegex(@"^((?:@\S+ +)?(?::\S+ +)?(?:(?:PRIVMSG|NOTICE|SQUERY) +(?:\S*Serv(?:@\S+)?|(?:X3|[QX])(?:@\S+)?|\*\S+|BouncerServ) +|ZNC +\*\S+ +|(?:NS|CS|NICKSERV|CHANSERV|AUTHSERV|OPERSERV|BITLBEE|IDENTIFY|LOGIN) +)).*$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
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
