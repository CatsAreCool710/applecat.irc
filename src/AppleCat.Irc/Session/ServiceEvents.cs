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

/// <summary>What someone is doing with their message box.</summary>
public enum TypingState
{
    /// <summary>Typing. Stops counting six seconds after the last time it is said.</summary>
    Active,

    /// <summary>Has text but stopped typing. Stops counting after thirty seconds.</summary>
    Paused,

    /// <summary>Cleared the text.</summary>
    Done,
}

/// <summary>
/// Another program put a tag on a message without text, for others of its kind. <paramref name="Name"/>
/// has no plus sign. Typing, reactions and what else has an event of its own don't come as this.
/// </summary>
public sealed record ClientTagEvent(IrcSource Sender, string Conversation, string Name, string Value) : IrcEvent;

/// <summary>Someone started or stopped typing. A message from them, or their leaving, ends it too.</summary>
public sealed record TypingEvent(IrcSource Sender, string Conversation, TypingState State) : IrcEvent;

/// <summary>Someone reacted to a message, or took a reaction back.</summary>
public sealed record ReactionEvent(
    IrcSource Sender, string Conversation, string MessageId, string Reaction, bool IsAdded, bool IsOwn) : IrcEvent;

/// <summary>A message was deleted. Others may still have it.</summary>
public sealed record RedactedEvent(string Conversation, string MessageId, IrcSource? By, string Reason) : IrcEvent;

/// <summary>How far a conversation was read, here or on another device: null when never.</summary>
public sealed record ReadMarkerEvent(string Conversation, DateTimeOffset? ReadUpTo) : IrcEvent;

/// <summary>A channel got another name. Everyone is still in it.</summary>
public sealed record ChannelRenamedEvent(string OldName, string NewName, IrcSource? By, string Reason) : IrcEvent;

/// <summary>Someone we watch for came or went.</summary>
public sealed record PresenceEvent(string Nick, bool IsOnline) : IrcEvent;

/// <summary>A bouncer has finished sending what we missed.</summary>
public sealed record PlaybackEndedEvent : IrcEvent;

/// <summary>Something the server keeps about a person or a channel, or null when it has nothing under that name.</summary>
public sealed record MetadataEvent(string Target, string Key, string? Value) : IrcEvent;

/// <summary>
/// We are told of these names from now on. What the server had under them has come already, so a
/// target it didn't mention has nothing.
/// </summary>
public sealed record MetadataFollowedEvent(ImmutableArray<string> Keys) : IrcEvent;

/// <summary>An account was made, or needs a code that was sent to its owner first.</summary>
public sealed record AccountCreatedEvent(string Account, bool NeedsVerification, string Text) : IrcEvent;

/// <summary>
/// Whether the server keeps us connected while no program is. <paramref name="Setting"/> is
/// what the account asks for: ON, OFF or DEFAULT.
/// </summary>
public sealed record AlwaysOnEvent(string Setting, bool IsInEffect) : IrcEvent;

/// <summary>A network that a bouncer looks after. The attributes are those of soju's bouncer-networks.</summary>
public sealed record BouncerNetwork(string Id, ImmutableSortedDictionary<string, string> Attributes)
{
    /// <summary>Its name.</summary>
    public string Name => Attributes.GetValueOrDefault("name") ?? Attributes.GetValueOrDefault("host") ?? Id;

    /// <summary>Whether the bouncer is connected to it: connected, connecting or disconnected.</summary>
    public string State => Attributes.GetValueOrDefault("state", "");

    /// <summary>
    /// Why it isn't connected, in the bouncer's words. Null while it is connected: after a change to a
    /// network, soju still tells of an attempt with the old settings that it gave up.
    /// </summary>
    public string? Error => State != "connected" && Attributes.GetValueOrDefault("error") is { Length: > 0 } error ? error : null;
}

/// <summary>A bouncer's network was listed, changed or removed.</summary>
public sealed record BouncerNetworkEvent(BouncerNetwork Network, bool IsRemoved) : IrcEvent;

/// <summary>A bouncer did what was asked: ADDNETWORK, CHANGENETWORK or DELNETWORK.</summary>
public sealed record BouncerDoneEvent(string Command, string NetworkId) : IrcEvent;

/// <summary>
/// A client certificate that soju takes as a login. <paramref name="Address"/> is where it was last
/// used from.
/// </summary>
public sealed record PinnedCertificate(string Fingerprint, string? Name, DateTimeOffset? LastUsedAt, string? Address);

/// <summary>
/// soju takes this connection's client certificate as a login from now on, so
/// <see cref="LoginDetails.UseClientCertificate"/> will do without the password.
/// </summary>
public sealed record CertificatePinnedEvent : IrcEvent;

/// <summary>soju no longer takes a certificate as a login: this connection's when <paramref name="Fingerprint"/> is null.</summary>
public sealed record CertificateUnpinnedEvent(string? Fingerprint) : IrcEvent;

/// <summary>Stands for one line of the list of certificates while it is gathered.</summary>
internal sealed record PinnedCertificateEvent(PinnedCertificate Certificate) : IrcEvent;

/// <summary>A bouncer of ours: a program that stays connected in our place.</summary>
public enum BouncerKind
{
    /// <summary>None: this is the network itself.</summary>
    None,

    /// <summary>ZNC.</summary>
    Znc,

    /// <summary>soju.</summary>
    Soju,
}

/// <summary>Which part of a conversation's history to get.</summary>
public enum HistoryRange
{
    /// <summary>The newest, back to a point if there is one.</summary>
    Latest,

    /// <summary>What came just before a point.</summary>
    Before,

    /// <summary>What came just after a point.</summary>
    After,

    /// <summary>What is on both sides of a point.</summary>
    Around,
}

/// <summary>A point in a conversation: a message's time, and its identifier when it has one.</summary>
public sealed record HistoryPoint(DateTimeOffset Time, string? MessageId = null)
{
    /// <summary>Asks for what is after this very time, though some servers keep only whole seconds.</summary>
    internal bool IsExact { get; init; }
}

/// <summary>
/// A piece of history. It can hold joins and the like as well as messages. A short one isn't
/// the last one: only <paramref name="IsEnd"/> says that. To go on from where it ends, use
/// <see cref="Newest"/> and not the events.
/// </summary>
public sealed record HistoryPage(ImmutableArray<IrcEvent> Events, bool IsEnd)
{
    /// <summary>
    /// How far the page goes, also where that is something that says nothing to anyone. Null for a
    /// page without anything. What <see cref="IrcEvent.IsAside"/> marks doesn't count.
    /// </summary>
    public HistoryPoint? Newest { get; init; }
}

/// <summary>A conversation the server has history of, and the time of its newest message.</summary>
public sealed record ConversationInfo(string Conversation, DateTimeOffset LastMessageAt);

/// <summary>The server refused a request, or never answered it.</summary>
public sealed class RequestFailedException : Exception
{
    internal RequestFailedException(string code, string message, Net.CertificateRefusedException? certificate = null)
        : base(message) => (Code, Certificate) = (code, certificate);

    /// <summary>The server's code, or TIMEOUT, UNSUPPORTED, DISCONNECTED, BUSY or LOGIN_FAILED.</summary>
    public string Code { get; }

    /// <summary>The certificate that a place for files showed in place of the accepted one, when it failed for that.</summary>
    public Net.CertificateRefusedException? Certificate { get; }
}

/// <summary>Stands for one line of a list of conversations while it is gathered.</summary>
internal sealed record ConversationFoundEvent(string Conversation) : IrcEvent;

/// <summary>The answer to a request made with <c>Ask</c>. A code means it failed.</summary>
internal sealed record AnswerEffect(long Id, ImmutableArray<IrcEvent> Events, bool IsEnd, string? Code = null, string Detail = "")
    : SessionEffect
{
    /// <summary>The newest of what the server sent for it, whether or not that became an event.</summary>
    public HistoryPoint? Newest { get; init; }
}
