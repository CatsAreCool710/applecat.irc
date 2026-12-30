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

using System.Globalization;
using System.Text.RegularExpressions;

namespace AppleCat.Irc.Net;

/// <summary>How long to wait before connecting again: longer each time, and never quite the same.</summary>
internal sealed partial class ReconnectDelay(Random random)
{
    private static readonly TimeSpan Enough = TimeSpan.FromMinutes(5);

    /// <summary>How long a connection must last for the failed attempts before it not to matter any more.</summary>
    private static readonly TimeSpan Settled = TimeSpan.FromMinutes(1);

    /// <summary>How long it must last to count as a good one.</summary>
    private static readonly TimeSpan Good = TimeSpan.FromMinutes(10);

    /// <summary>Connections in a row that broke soon.</summary>
    private int _breaks;

    public int Attempts { get; private set; }

    public TimeSpan Next(TimeSpan shortest, TimeSpan longest, bool isTooOften = false)
    {
        if (isTooOften)
        {
            Attempts = Math.Max(Attempts, 4);
            longest = longest > Enough ? longest : Enough;
        }

        var delay = shortest * Math.Pow(2, Math.Min(Attempts, 10));
        longest = shortest > longest ? shortest : longest;
        Attempts++;

        // Spread the wait within the limit, or everyone over it would come back at once.
        delay = delay < longest ? delay : longest;
        var earliest = delay * 0.8;
        var latest = delay * 1.2;
        latest = latest < longest ? latest : longest;
        return earliest + ((latest - earliest) * random.NextDouble());
    }

    /// <summary>
    /// A connection is over. When one after another breaks after a few minutes, the wait grows,
    /// as everyone in the channels sees each return.
    /// </summary>
    public void Lasted(TimeSpan time)
    {
        if (time >= Good)
        {
            Reset();
        }
        else if (time >= Settled)
        {
            Attempts = _breaks++;
        }
    }

    /// <summary>
    /// How long a server wants us to stay away at least, or null when it didn't complain that we
    /// come back too often.
    /// </summary>
    public static TimeSpan? AskedFor(string reason)
    {
        if (Stated().Match(reason) is { Success: true } stated)
        {
            var most = TimeSpan.FromMinutes(15);
            var time = stated.Groups[2].Value[0] is 'm' or 'M' ? TimeSpan.FromMinutes(int.Parse(stated.Groups[1].Value, CultureInfo.InvariantCulture))
                : TimeSpan.FromSeconds(int.Parse(stated.Groups[1].Value, CultureInfo.InvariantCulture));
            return time < most ? time : most;
        }

        return TooOften().IsMatch(reason) ? TimeSpan.Zero : null;
    }

    // Such as "Trying to reconnect too fast", "Throttled", and Ergo's "You have attempted to
    // connect too many times within a short duration. Wait a while, and you will be able to connect".
    [GeneratedRegex("throttl|too fast|too many times|wait a (?:while|few|moment|minute)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex TooOften();

    [GeneratedRegex(@"\b(?:wait|again in|again after|reconnect in)\b[^0-9]{0,30}([0-9]{1,4}) *(s(?:ec(?:ond)?s?)?|m(?:in(?:ute)?s?)?)\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex Stated();

    public void Reset() => (Attempts, _breaks) = (0, 0);
}
