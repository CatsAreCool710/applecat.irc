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

using System.Collections.Immutable;
using AppleCat.Irc.Session;

namespace AppleCat.Irc.Protocol;

/// <summary>Someone's program asked ours something with a CTCP request, to us alone.</summary>
/// <param name="Sender">Who asked.</param>
/// <param name="Command">What it asked for, such as VERSION, in capitals.</param>
/// <param name="Argument">What came with it, which is the asker's own text.</param>
public sealed record CtcpQuestion(IrcSource Sender, string Command, string Argument);

/// <summary>
/// The replies that a user has set. One that is empty or missing isn't sent. CLIENTINFO, unless
/// it was set too, lists those that are.
/// </summary>
public static class CtcpReplies
{
    /// <summary>What stands for the text that came with a request, as PING sends back.</summary>
    public const string Asked = "$*";

    /// <summary>The names that programs know, in the order to show them in.</summary>
    public static ImmutableArray<string> Known { get; } = ["VERSION", "TIME", "PING", "USERINFO", "FINGER", "SOURCE", "CLIENTINFO"];

    /// <summary>The reply to a request, or null for none.</summary>
    /// <param name="question">What was asked.</param>
    /// <param name="names">The names that have a text, for CLIENTINFO.</param>
    /// <param name="find">The user's own text for a name, or null.</param>
    /// <param name="fill">Fills in variables. It isn't given anything that the asker wrote.</param>
    public static string? Answer(CtcpQuestion question, IEnumerable<string> names, Func<string, string?> find, Func<string, string>? fill = null)
    {
        ArgumentNullException.ThrowIfNull(question);
        ArgumentNullException.ThrowIfNull(find);
        if (find(question.Command) is not { } text)
        {
            return question.Command == "CLIENTINFO"
                ? string.Join(' ', names.Where(n => !string.IsNullOrEmpty(find(n))).Select(n => n.ToUpperInvariant()).Append("ACTION").Append("CLIENTINFO").Distinct().Order(StringComparer.Ordinal))
                : null;
        }

        // What they wrote goes in last, so that no variable in it is filled in.
        return text.Length == 0 ? null
            : string.Join(question.Argument, text.Split(Asked).Select(part => fill?.Invoke(part) ?? part));
    }

    /// <summary>Whether a name can be asked for: letters, digits and a few signs, and not one with a job of its own.</summary>
    public static bool IsName(string name)
    {
        ArgumentNullException.ThrowIfNull(name);
        return name.Length is > 0 and <= 32 && name.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '.')
            && !name.Equals("ACTION", StringComparison.OrdinalIgnoreCase) && !name.Equals("DCC", StringComparison.OrdinalIgnoreCase);
    }
}
