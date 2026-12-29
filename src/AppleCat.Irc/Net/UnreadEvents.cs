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

using System.Diagnostics.CodeAnalysis;
using System.Threading.Channels;
using AppleCat.Irc.Session;

namespace AppleCat.Irc.Net;

/// <summary>What happened and nobody has read yet, and about how much memory that takes.</summary>
internal sealed class UnreadEvents : ChannelReader<IrcEvent>
{
    /// <summary>What any event takes, however short its line, and what each entry of a list in it does.</summary>
    private const int EachTakes = 200;

    private readonly Channel<(IrcEvent Event, long Size)> _channel = Channel.CreateUnbounded<(IrcEvent, long)>();
    private long _size;

    /// <summary>In bytes.</summary>
    public long Size => Interlocked.Read(ref _size);

    public override bool CanCount => true;

    public override int Count => _channel.Reader.Count;

    public override bool CanPeek => true;

    public override Task Completion => _channel.Reader.Completion;

    /// <param name="happened">The event.</param>
    /// <param name="length">How long the lines are that it came from.</param>
    public void Add(IrcEvent happened, long length)
    {
        // A short line can be answered with all that is known.
        var entries = happened switch
        {
            MembersEvent e => e.Members.Length,
            CapabilitiesChangedEvent e => e.Enabled.Count + e.Offered.Count + e.Refused.Count + e.Withdrawn.Count,
            _ => 0,
        };
        var size = length + (EachTakes * (1L + entries));
        Interlocked.Add(ref _size, size);
        if (!_channel.Writer.TryWrite((happened, size)))
        {
            Interlocked.Add(ref _size, -size);
        }
    }

    public void End() => _channel.Writer.TryComplete();

    public override bool TryRead([MaybeNullWhen(false)] out IrcEvent item)
    {
        var isRead = _channel.Reader.TryRead(out var next);
        Interlocked.Add(ref _size, -next.Size);
        item = next.Event;
        return isRead;
    }

    public override bool TryPeek([MaybeNullWhen(false)] out IrcEvent item)
    {
        var isThere = _channel.Reader.TryPeek(out var next);
        item = next.Event;
        return isThere;
    }

    public override ValueTask<bool> WaitToReadAsync(CancellationToken cancellationToken = default) => _channel.Reader.WaitToReadAsync(cancellationToken);
}
