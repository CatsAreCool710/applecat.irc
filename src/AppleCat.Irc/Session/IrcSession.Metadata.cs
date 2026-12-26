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
using AppleCat.Irc.Protocol;

namespace AppleCat.Irc.Session;

/// <summary>Small facts that servers keep about people and channels. soju shares its users' own settings this way.</summary>
internal sealed partial class IrcSession
{
    private const string Metadata = "draft/metadata-2";

    public ImmutableArray<SessionEffect> SetMetadata(string target, string key, string? value)
    {
        if (target != "*")
        {
            CheckTarget(target);
        }

        if (!Has(Metadata))
        {
            throw NotOffered();
        }

        string[] parameters = value is null ? [target, "SET", key] : [target, "SET", key, value];
        _effects.Add(new SendEffect(new IrcMessage("METADATA", parameters), SendPriority.Background));
        return Take();
    }

    private void FollowMetadata()
    {
        if (Has(Metadata) && !_options.MetadataKeys.IsEmpty)
        {
            Send(SendPriority.Automatic, "METADATA", ["*", "SUB", .. _options.MetadataKeys]);
        }
    }

    private void ToldMetadata(string target, string key, string? value, DateTimeOffset time) =>
        Raise(new MetadataEvent(Rules.IsChannel(target) ? ChannelName(target) : target, key, value), time);
}
