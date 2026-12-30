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

using System.Threading.Channels;
using AppleCat.Irc.Protocol;
using AppleCat.Irc.Session;

namespace AppleCat.Irc.Net;

/// <summary>
/// One connection, from trying to open it until it closes. Only the network's own loop uses it,
/// apart from the reader and writer, which hold nothing but the transport.
/// </summary>
internal sealed class Connection(IrcSession session, SendQueue queue, long startedAt) : IDisposable
{
    public IrcSession Session { get; } = session;

    public SendQueue Queue { get; } = queue;

    public CancellationTokenSource Cancellation { get; } = new();

    /// <summary>Lines allowed to go, for the writer to take.</summary>
    public Channel<OutgoingLine> Outbox { get; } =
        Channel.CreateUnbounded<OutgoingLine>(new UnboundedChannelOptions { SingleReader = true, SingleWriter = true });

    /// <summary>Bytes in there that the server hasn't taken.</summary>
    public long Unsent { get; set; }

    /// <summary>Lines from the server that may still wait to be dealt with. Past that, it has to wait.
    /// They are few, since a short line can be answered with a long list, and what that takes is only known after.</summary>
    public SemaphoreSlim Room { get; } = new(10);

    /// <summary>We are the slow ones, so silence doesn't mean that the server is gone.</summary>
    public bool IsHeldBack { get; set; }

    /// <summary>Channels that let in only those with an account, and whether that was tried again after logging in.</summary>
    public Dictionary<string, bool> NeedAccount { get; } = new(StringComparer.Ordinal);

    /// <summary>Where it goes, which later settings don't change.</summary>
    public required string Host { get; init; }

    public required int Port { get; init; }

    /// <summary>It has no encryption, though the network's first server does. What is secret doesn't go over it.</summary>
    public bool IsLessPrivate { get; init; }

    /// <summary>The network's password isn't for this server, so a fresh one isn't either.</summary>
    public bool KeepsServerPassword { get; init; }

    public bool IsOpen { get; set; }

    /// <summary>An authority, not only an earlier decision of the user's, vouches for the server.</summary>
    public bool IsVouchedFor { get; set; }

    public long OpenedAt { get; set; } = startedAt;

    public long? RegisteredAt { get; set; }

    public long LastHeardAt { get; set; } = startedAt;

    public long LastTickAt { get; set; } = startedAt;

    public long? PingedAt { get; set; }

    /// <summary>What we expect back, or null when nothing is outstanding.</summary>
    public string? PingToken { get; set; }

    /// <summary>Somebody waits to hear whether this still works, so the answer has less time.</summary>
    public bool IsHurried { get; set; }

    /// <summary>This computer's address on it, unless a proxy is in between.</summary>
    public System.Net.IPAddress? OwnAddress { get; set; }

    /// <summary>When this computer seemed to have lost that address.</summary>
    public long? AddressGoneAt { get; set; }

    /// <summary>When joining began to wait for a service to let us in, or null when nothing waits.</summary>
    public long? HoldsJoinsSince { get; set; }

    /// <summary>When the wait before the commands and joining began, or null when it is over or there is none.</summary>
    public long? ArrivesSince { get; set; }

    /// <summary>The settings it was opened with, with the server that was chosen.</summary>
    public required NetworkSettings Settings { get; init; }

    /// <summary>Includes channels joined by hand before this attempt, even if the settings change during it.</summary>
    public required IReadOnlyList<ChannelToJoin> ChannelsAtOpen { get; init; }

    /// <summary>The channels of the settings were joined, so new ones have to be joined at once.</summary>
    public bool HasJoined { get; set; }

    /// <summary>Waiting for the server to put us back in the channels it kept.</summary>
    public bool WaitsForChannels { get; set; }

    /// <summary>What the queue still holds of how far conversations were read.</summary>
    public List<(IrcMessage Message, string Conversation, DateTimeOffset UpTo)> ReadOnTheWay { get; } = [];

    /// <summary>Channels we asked to be let into, until we are out of them again.</summary>
    public List<string> Asked { get; } = [];

    /// <summary>Channels closed while we were waiting to be let in.</summary>
    public List<string> Unwanted { get; } = [];

    /// <summary>When writing failed, and why. The server may still say goodbye.</summary>
    public long? BrokenAt { get; set; }

    public string Breakage { get; set; } = "";

    /// <summary>The service that joining waits for.</summary>
    public string Service { get; set; } = "";

    /// <summary>A bouncer has sent all we missed, or there was nothing to send.</summary>
    public bool IsCaughtUp { get; set; }

    /// <summary>The time of the newest message on this connection.</summary>
    public DateTimeOffset? SeenUpTo { get; set; }

    /// <summary>Who waits for an answer.</summary>
    public Dictionary<long, TaskCompletionSource<AnswerEffect>> Requests { get; } = [];

    public long? QuitAt { get; set; }

    public bool HasWrittenQuit { get; set; }

    /// <summary>What the server said as it closed the connection.</summary>
    public string Farewell { get; set; } = "";

    public void Dispose()
    {
        Outbox.Writer.TryComplete();
        Cancellation.Cancel();
        Cancellation.Dispose();
    }
}
