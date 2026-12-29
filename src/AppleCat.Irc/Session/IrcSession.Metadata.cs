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
using System.Globalization;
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
        _effects.Add(new SendEffect(NotTooLong(new IrcMessage("METADATA", parameters)), SendPriority.Background));
        return Take();
    }

    /// <summary>
    /// Whether people can say something about themselves here. soju only keeps its users' own
    /// settings, and tells so by leaving room for no fact at all.
    /// </summary>
    public bool KeepsProfiles => Has(Metadata) && !_seen.GetValueOrDefault(Metadata, "").Split(',').Contains("max-keys=0", StringComparer.Ordinal)
        && !_seen.Keys.Any(k => k.StartsWith(SojuPrefix, StringComparison.OrdinalIgnoreCase));

    private const string SojuPrefix = "soju.im/";

    /// <summary>What we asked to be told about by ourselves. That the server doesn't know one is nothing to tell anyone.</summary>
    private readonly HashSet<string> _followed = new(StringComparer.OrdinalIgnoreCase);

    private void FollowMetadata()
    {
        ImmutableArray<string> keys = [.. _options.MetadataKeys.Where(k => KeepsProfiles || k.StartsWith(SojuPrefix, StringComparison.OrdinalIgnoreCase))];
        if (Has(Metadata) && Has("batch") && !keys.IsEmpty)
        {
            _followed.UnionWith(keys);
            Send(SendPriority.Automatic, "METADATA", ["*", "SUB", .. keys]);
        }
    }

    private bool WasOnlyFollowing(string problem, ImmutableArray<string> details) => problem is "KEY_INVALID" or "KEY_NO_PERMISSION" or "TOO_MANY_SUBS"
        && details.Any(_followed.Remove);

    private const int MostSyncsWaiting = 1000;
    private static readonly TimeSpan SyncAfter = TimeSpan.FromSeconds(10);

    /// <summary>Targets that the server had too much to do to tell about, and when to ask again.</summary>
    private readonly Dictionary<string, (long At, TimeSpan Wait)> _syncLater = new(StringComparer.Ordinal);

    private void SyncLater(string target, string wait)
    {
        var canBeSent = target.Length > 0 && target[0] != ':' && target.All(c => c > ' ');
        if (Has(Metadata) && Has("batch") && canBeSent && (_syncLater.Count < MostSyncsWaiting || _syncLater.ContainsKey(target)))
        {
            var isNumber = int.TryParse(wait, NumberStyles.None, CultureInfo.InvariantCulture, out var seconds);
            _syncLater[target] = (_options.Clock.GetTimestamp(), isNumber ? TimeSpan.FromSeconds(Math.Clamp(seconds, 1, 3600)) : SyncAfter);
        }
    }

    private void SyncMetadataIfDue()
    {
        foreach (var (target, _) in _syncLater.Where(s => _options.Clock.GetElapsedTime(s.Value.At) >= s.Value.Wait).ToList())
        {
            _syncLater.Remove(target);
            Send(SendPriority.Background, "METADATA", target, "SYNC");
        }
    }

    private void ToldMetadata(string target, string key, string? value, DateTimeOffset time) =>
        Raise(new MetadataEvent(Rules.IsChannel(target) ? ChannelName(target) : target, key, value), time);
}
