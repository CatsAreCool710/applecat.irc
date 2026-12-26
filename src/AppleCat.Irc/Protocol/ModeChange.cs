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

namespace AppleCat.Irc.Protocol;

/// <summary>What sort of mode one is.</summary>
public enum ModeKind
{
    /// <summary>On or off, such as moderated.</summary>
    Switch,

    /// <summary>Has a value, such as a key or a limit.</summary>
    Setting,

    /// <summary>A list with entries, such as bans.</summary>
    List,

    /// <summary>A person's status in the channel, such as operator.</summary>
    Status,
}

/// <summary>One mode being added or removed.</summary>
public sealed record ModeChange(bool IsAdded, char Mode, ModeKind Kind, string? Value)
{
    /// <summary>Takes apart a channel's mode change, such as <c>+ov-b alice bob *!*@bad</c>.</summary>
    public static ImmutableArray<ModeChange> ParseChannel(string modes, IEnumerable<string> values, ServerRules rules)
    {
        ArgumentNullException.ThrowIfNull(modes);
        ArgumentNullException.ThrowIfNull(rules);
        var waiting = new Queue<string>(values);
        var changes = ImmutableArray.CreateBuilder<ModeChange>();
        var adding = true;
        foreach (var mode in modes)
        {
            if (mode is '+' or '-')
            {
                adding = mode == '+';
                continue;
            }

            var kind = rules.StatusModes.Contains(mode, StringComparison.Ordinal) ? ModeKind.Status
                : rules.ListModes.Contains(mode, StringComparison.Ordinal) ? ModeKind.List
                : rules.SettingModes.Contains(mode, StringComparison.Ordinal)
                    || rules.SettingWhenAddedModes.Contains(mode, StringComparison.Ordinal) ? ModeKind.Setting
                : ModeKind.Switch;
            var hasValue = kind != ModeKind.Switch
                && (adding || !rules.SettingWhenAddedModes.Contains(mode, StringComparison.Ordinal));
            changes.Add(new ModeChange(adding, mode, kind, hasValue && waiting.TryDequeue(out var value) ? value : null));
        }

        return changes.ToImmutable();
    }

    /// <summary>Takes apart a change to a person's own modes, such as <c>+iw</c>.</summary>
    public static ImmutableArray<ModeChange> ParseUser(string modes)
    {
        ArgumentNullException.ThrowIfNull(modes);
        var changes = ImmutableArray.CreateBuilder<ModeChange>();
        var adding = true;
        foreach (var mode in modes)
        {
            if (mode is '+' or '-')
            {
                adding = mode == '+';
            }
            else
            {
                changes.Add(new ModeChange(adding, mode, ModeKind.Switch, null));
            }
        }

        return changes.ToImmutable();
    }
}
