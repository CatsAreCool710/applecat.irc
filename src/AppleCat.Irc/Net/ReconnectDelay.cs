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

namespace AppleCat.Irc.Net;

/// <summary>How long to wait before connecting again: longer each time, and never quite the same.</summary>
internal sealed class ReconnectDelay(Random random)
{
    private static readonly TimeSpan Longest = TimeSpan.FromMinutes(5);

    /// <summary>How long a connection must last to count as a good one.</summary>
    public static readonly TimeSpan Stable = TimeSpan.FromMinutes(1);

    public int Attempts { get; private set; }

    public TimeSpan Next(TimeSpan shortest, bool isTooOften = false)
    {
        if (isTooOften)
        {
            Attempts = Math.Max(Attempts, 4);
        }

        var delay = shortest * Math.Pow(2, Math.Min(Attempts, 10));
        var longest = shortest > Longest ? shortest : Longest;
        Attempts++;

        // Up to a fifth either way, so everyone a server drops doesn't come back at once.
        return (delay < longest ? delay : longest) * (0.8 + (random.NextDouble() * 0.4));
    }

    public void Reset() => Attempts = 0;
}
