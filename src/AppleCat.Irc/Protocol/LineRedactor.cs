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

using System.Text.RegularExpressions;

namespace AppleCat.Irc.Protocol;

/// <summary>Takes passwords out of lines before they reach a log.</summary>
public static partial class LineRedactor
{
    private const string Hidden = "[hidden]";

    /// <summary>The line, with anything secret replaced.</summary>
    public static string Redact(string line)
    {
        line = ServerSecret().Replace(line, "$1" + Hidden);
        line = ServiceSecret().Replace(line, "$1" + Hidden);
        line = BouncerSecret().Replace(line, "$1" + Hidden);
        return JoinKey().Replace(line, "$1" + Hidden);
    }

    // Commands whose whole content is secret. A mechanism's name or a lone + says nothing, but is
    // hidden too: guessing which is which isn't worth getting wrong.
    [GeneratedRegex(@"^((?:@\S+ +)?(?::\S+ +)?(?:PASS|AUTHENTICATE|OPER|REGISTER|VERIFY) +).*$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex ServerSecret();

    // What people tell the services: NickServ, NS, a bouncer's *status and so on.
    [GeneratedRegex(@"^((?:@\S+ +)?(?::\S+ +)?(?:(?:PRIVMSG|NOTICE|SQUERY) +(?:\S*Serv(?:@\S+)?|[QX](?:@\S+)?|\*\S+|BouncerServ) +|ZNC +\*\S+ +|(?:NS|CS|NICKSERV|CHANSERV|IDENTIFY|LOGIN) +)).*$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex ServiceSecret();

    // The password a bouncer uses, among a network's other attributes.
    [GeneratedRegex(@"(\bBOUNCER .*?[ ;:]pass=)[^; ]*", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex BouncerSecret();

    // JOIN #channel key, but not the account and real name of an extended join from the server.
    [GeneratedRegex(@"^((?:@\S+ +)?JOIN +\S+ +).+$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex JoinKey();
}
