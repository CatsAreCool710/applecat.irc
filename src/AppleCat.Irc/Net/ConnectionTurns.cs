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

/// <summary>
/// Lets networks that share a server, as those of one bouncer do, connect to it one after the
/// other. Servers refuse an address that connects many times at once. Shared by all networks of a program.
/// </summary>
public sealed class ConnectionTurns
{
    /// <summary>How long after one the next may follow.</summary>
    internal static readonly TimeSpan Apart = TimeSpan.FromSeconds(2);

    private readonly Lock _lock = new();
    private readonly Dictionary<string, (object Who, DateTimeOffset At)> _last = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Takes the next turn at a server, and returns how long it is until then. One that comes
    /// straight back, for encryption for example, doesn't wait for itself.
    /// </summary>
    internal TimeSpan Take(string host, object who, DateTimeOffset now)
    {
        lock (_lock)
        {
            foreach (var old in _last.Where(l => (now - l.Value.At).Duration() > TimeSpan.FromMinutes(5)).Select(l => l.Key).ToList())
            {
                _last.Remove(old);
            }

            // A clock that was set back must not keep anyone waiting.
            var at = _last.TryGetValue(host, out var last) && last.Who != who && last.At + Apart > now && last.At - now < TimeSpan.FromMinutes(5)
                ? last.At + Apart : now;
            _last[host] = (who, at);
            return at - now;
        }
    }
}
