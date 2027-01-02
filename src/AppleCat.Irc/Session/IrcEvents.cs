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

/// <summary>
/// Something that happened. Events carry facts, never wording: what to show or say is the
/// program's choice.
/// </summary>
public abstract record IrcEvent
{
    /// <summary>When it happened: the server's time when it gave one.</summary>
    public DateTimeOffset Time { get; init; }

    /// <summary>True for something from earlier, replayed. It is only to show: nothing should come of it.</summary>
    public bool IsHistory { get; init; }

    /// <summary>
    /// Sent along with a page of history, but from another time: a later reaction to a message in
    /// it, for example. How far the page goes is what the others say.
    /// </summary>
    public bool IsAside { get; init; }

    /// <summary>
    /// The details that the server sent along with the line that this came from, by their names,
    /// such as "msgid". Empty for what no line is behind.
    /// </summary>
    public ImmutableDictionary<string, string> Tags { get; init; } = IrcMessage.NoTags;
}

/// <summary>A person, as far as the server has told us.</summary>
public sealed record UserInfo(
    string Nick,
    string? User = null,
    string? Host = null,
    string? Account = null,
    string? RealName = null,
    bool IsAway = false)
{
    /// <summary>What is known about their being away, or null when they aren't.</summary>
    public AwayInfo? Away { get; init; }

    /// <summary>They run the network.</summary>
    public bool IsServerOperator { get; init; }

    /// <summary>
    /// Where they connect from, when the answer to WHOIS says so beside a host that hides it. Servers
    /// tell people that about themselves, and operators about everyone.
    /// </summary>
    public System.Net.IPAddress? Address { get; init; }

    /// <summary>They say that they are a bot, where the server has a mode for that.</summary>
    public bool IsBot { get; init; }
}

/// <summary>
/// Why someone is away, when they said, and since when. When <paramref name="IsExact"/> is false they
/// were away already as we first heard of it, so it has been at least that long.
/// </summary>
public sealed record AwayInfo(string? Reason, DateTimeOffset Since, bool IsExact);

/// <summary>Who was away at some moment, by nick, and when that was. The times in it are the server's.</summary>
public sealed record AwayMemory(DateTimeOffset At, ImmutableDictionary<string, AwayInfo> People);

/// <summary>A person in a channel. <paramref name="Status"/> holds their symbols, highest first, such as "@+".</summary>
public sealed record ChannelMember(UserInfo User, string Status);

/// <summary>Everything known about a channel we are in, at one moment.</summary>
public sealed record ChannelSnapshot(string Name, string? Topic, ImmutableArray<ChannelMember> Members);

/// <summary>The server let us in under this nick.</summary>
public sealed record RegisteredEvent(string Nick) : IrcEvent;

/// <summary>
/// The server has finished its greeting, so channels can be joined. <paramref name="Bouncer"/> is the
/// kind of bouncer it is, as it was set or as what the server offers shows.
/// </summary>
public sealed record ReadyEvent(BouncerKind Bouncer = BouncerKind.None) : IrcEvent;

/// <summary>
/// The bouncer reached its network again while we stayed connected to it. The server behind it may be
/// another one, which knows nothing of what the last was told, such as whom to silence.
/// </summary>
public sealed record BouncerReturnedEvent : IrcEvent;

/// <summary>The capabilities now in use.</summary>
public sealed record CapabilitiesChangedEvent(ImmutableSortedSet<string> Enabled) : IrcEvent
{
    /// <summary>People can say something about themselves here, such as a display name.</summary>
    public bool KeepsProfiles { get; init; }

    /// <summary>All that the server offers now, with what it says about each, or an empty text. Those that aren't wanted are in it too.</summary>
    public ImmutableSortedDictionary<string, string> Offered { get; init; } = ImmutableSortedDictionary<string, string>.Empty;

    /// <summary>Those that the server offered and then refused.</summary>
    public ImmutableSortedSet<string> Refused { get; init; } = [];

    /// <summary>Changes the server just refused, with a minus for one it wouldn't turn off.</summary>
    public ImmutableArray<string> Rejected { get; init; } = [];

    /// <summary>Those that the server took back since we connected.</summary>
    public ImmutableSortedSet<string> Withdrawn { get; init; } = [];
}

/// <summary>What the server says about itself changed.</summary>
public sealed record ServerRulesChangedEvent(ServerRules Rules) : IrcEvent;

/// <summary>Logged in to an account, or out of it when the account is null.</summary>
public sealed record OwnAccountChangedEvent(string? Account) : IrcEvent;

/// <summary>
/// A login worked, with this method, such as SCRAM-SHA-256. Keep one that begins with SCRAM for
/// <see cref="Net.NetworkSettings.KnownLoginMethod"/>.
/// </summary>
public sealed record LoginSucceededEvent(string Account, string Method) : IrcEvent;

/// <summary>
/// The server refused a login that never shows it the password, with the method in Refused, and gets the
/// password itself now. Set <see cref="LoginDetails.Method"/> to that method to never send it.
/// </summary>
public sealed record LoginFellBackEvent(string Account, string Refused) : IrcEvent;

/// <summary>Why a login didn't work.</summary>
public enum LoginFailure
{
    /// <summary>The server refused the account or password.</summary>
    Refused,

    /// <summary>The server has no logins right now.</summary>
    NotOffered,

    /// <summary>The server offers no way of logging in that these details can be used with.</summary>
    NoUsableMethod,

    /// <summary>
    /// Only sending the password itself would work, and the connection isn't encrypted, or the server
    /// took a better way before: <see cref="LoginFailedEvent.KnownMethod"/>.
    /// </summary>
    NotSafe,

    /// <summary>The server didn't prove that it knows the password. It may not be the real one.</summary>
    ServerNotProven,

    /// <summary>The server's login service is away or didn't answer. It says nothing about the password.</summary>
    Unavailable,
}

/// <summary>Logging in failed. <paramref name="Detail"/> is the server's own text, if any.</summary>
public sealed record LoginFailedEvent(LoginFailure Failure, string Detail) : IrcEvent
{
    /// <summary>
    /// The method that worked for this account before, when the password would now have to be sent itself
    /// (<see cref="LoginFailure.NotSafe"/>). It can also be only that the password is wrong.
    /// </summary>
    public string? KnownMethod { get; init; }
}

/// <summary>A nick was refused. While connecting, <paramref name="Trying"/> is the one tried next.</summary>
public sealed record NickRefusedEvent(string Nick, string? Trying, string Detail) : IrcEvent;

/// <summary>What sort of message one is.</summary>
public enum MessageKind
{
    /// <summary>An ordinary message.</summary>
    Message,

    /// <summary>Something done, as sent by /me.</summary>
    Action,

    /// <summary>A notice, which nothing should answer automatically.</summary>
    Notice,
}

/// <summary>A message of ours is waiting to go. What becomes of it follows, with the same number.</summary>
public sealed record MessageQueuedEvent(long SendId, string Conversation, string Text, MessageKind Kind) : IrcEvent
{
    /// <summary>The status needed to see it, such as "@" when it is only for operators.</summary>
    public string OnlyFor { get; init; } = "";
}

/// <summary>A message, from someone else or from us.</summary>
public sealed record MessageEvent : IrcEvent
{
    /// <summary>Who sent it.</summary>
    public required IrcSource Sender { get; init; }

    /// <summary>Where it belongs: a channel, the other person's nick, or null for the server itself.</summary>
    public required string? Conversation { get; init; }

    /// <summary>The text, with its formatting characters.</summary>
    public required string Text { get; init; }

    /// <summary>What sort of message it is.</summary>
    public required MessageKind Kind { get; init; }

    /// <summary>True for our own, from here or from another device.</summary>
    public bool IsOwn { get; init; }

    /// <summary>For one sent from here: the number that sending it returned.</summary>
    public long? SendId { get; init; }

    /// <summary>The server's identifier for it.</summary>
    public string? MessageId { get; init; }

    /// <summary>The identifier of the message it replies to.</summary>
    public string? ReplyTo { get; init; }

    /// <summary>The sender's account, when the server says.</summary>
    public string? Account { get; init; }

    /// <summary>The status needed to see it, such as "@" when it is only for operators.</summary>
    public string OnlyFor { get; init; } = "";

    /// <summary>Sent to us alone, though about the channel it is shown in, as bots do.</summary>
    public bool IsPrivateInChannel { get; init; }

    /// <summary>The sender says it is a bot.</summary>
    public bool IsFromBot { get; init; }

    /// <summary>The server says that the sender runs it. Few servers do, so false doesn't mean much.</summary>
    public bool IsFromServerOperator { get; init; }

    /// <summary>
    /// What else the sender is there, in words, such as "subscriber". Never set by this library: it
    /// is for a program that understands more of <see cref="IrcEvent.Tags"/>.
    /// </summary>
    public ImmutableArray<string> SenderRoles { get; init; } = [];

    /// <summary>A few words about the message, such as "first message". Never set by this library either.</summary>
    public string Note { get; init; } = "";

    /// <summary>
    /// For what a server tells its operators: the name of what happened, such as
    /// <c>LOCAL_CLIENT_CONNECT</c>. Only UnrealIRCd says, and only to operators.
    /// </summary>
    public string? LogEvent { get; init; }

    /// <summary>
    /// Who passed it on, when it is from someone in another chat. The sender isn't on this network
    /// then, though the name can look like a person's here.
    /// </summary>
    public string? RelayedBy { get; init; }

    /// <summary>It was encrypted between the two programs, and <see cref="Text"/> is what it says.</summary>
    public bool IsEncrypted { get; init; }
}

/// <summary>
/// A message of ours didn't get through. When <paramref name="MayHaveArrived"/>, the connection
/// was lost or silent before the server confirmed it, so nobody can say.
/// </summary>
public sealed record SendFailedEvent(long SendId, string Target, string Text, string Detail, bool MayHaveArrived) : IrcEvent;

/// <summary>Someone's program asked ours something, such as its version.</summary>
public sealed record CtcpRequestEvent(IrcSource Sender, string Target, string Command, string Argument, bool WasAnswered) : IrcEvent
{
    /// <summary>The sender's account, if the server says it.</summary>
    public string? Account { get; init; }
}

/// <summary>An answer to a question we asked someone's program.</summary>
public sealed record CtcpReplyEvent(IrcSource Sender, string Command, string Argument) : IrcEvent;

/// <summary>Someone joined a channel.</summary>
public sealed record JoinedEvent(string Channel, UserInfo User, bool IsSelf) : IrcEvent
{
    /// <summary>We closed this channel before the server let us in, and are leaving it again.</summary>
    public bool IsUnwanted { get; init; }

    /// <summary>They never really left: servers that had lost each other are together again.</summary>
    public bool IsNetjoin { get; init; }
}

/// <summary>Someone left a channel.</summary>
public sealed record PartedEvent(string Channel, UserInfo User, string Reason, bool IsSelf) : IrcEvent;

/// <summary>Someone was removed from a channel.</summary>
public sealed record KickedEvent(string Channel, string Nick, IrcSource? By, string Reason, bool IsSelf) : IrcEvent;

/// <summary>Someone left the network. <paramref name="Channels"/> are those we shared.</summary>
public sealed record QuitEvent(UserInfo User, string Reason, ImmutableArray<string> Channels, bool IsNetsplit) : IrcEvent;

/// <summary>Someone changed nick.</summary>
public sealed record NickChangedEvent(string OldNick, string NewNick, ImmutableArray<string> Channels, bool IsSelf) : IrcEvent;

/// <summary>A channel's modes changed. <paramref name="Members"/> are the people whose status did, as they are now.</summary>
public sealed record ChannelModeChangedEvent(
    string Channel, IrcSource? By, ImmutableArray<ModeChange> Changes, ImmutableArray<ChannelMember> Members) : IrcEvent;

/// <summary>A channel's modes, as asked for.</summary>
public sealed record ChannelModesEvent(string Channel, ImmutableArray<ModeChange> Modes) : IrcEvent;

/// <summary>Our own modes changed.</summary>
public sealed record OwnModeChangedEvent(ImmutableArray<ModeChange> Changes) : IrcEvent;

/// <summary>A channel's topic: null when it has none. <paramref name="IsNew"/> is false for the one told on joining.</summary>
public sealed record TopicEvent(string Channel, string? Topic, string? By, bool IsNew) : IrcEvent;

/// <summary>Who set a channel's topic, and when.</summary>
public sealed record TopicSetByEvent(string Channel, string By, DateTimeOffset? SetAt) : IrcEvent;

/// <summary>When a channel was made, sent with its modes.</summary>
public sealed record ChannelCreatedEvent(string Channel, DateTimeOffset CreatedAt) : IrcEvent;

/// <summary>Everyone in a channel, sent after joining and whenever the list is asked for.</summary>
public sealed record MembersEvent(string Channel, ImmutableArray<ChannelMember> Members) : IrcEvent;

/// <summary>Someone's details changed: their account, host, real name or being away.</summary>
public sealed record UserChangedEvent(UserInfo Before, UserInfo After, string? AwayReason) : IrcEvent
{
    /// <summary>Nothing happened just now. We asked for the account of someone who joined, and they had it already.</summary>
    public bool IsLookedUp { get; init; }
}

/// <summary>We became away, or came back.</summary>
public sealed record OwnAwayChangedEvent(bool IsAway) : IrcEvent;

/// <summary>Someone is away, told when we message them.</summary>
public sealed record AwayReplyEvent(string Nick, string Reason) : IrcEvent
{
    /// <summary>Since when, as far as we know.</summary>
    public AwayInfo? Away { get; init; }
}

/// <summary>Someone was invited to a channel: us, or another person when the server tells operators.</summary>
public sealed record InvitedEvent(string Channel, string Nick, IrcSource? By, bool IsSelf) : IrcEvent;

/// <summary>What the server knows about someone, asked for with Whois.</summary>
public sealed record WhoisEvent : IrcEvent
{
    /// <summary>Who they are, or null when the server gave no details.</summary>
    public required UserInfo User { get; init; }

    /// <summary>The server they use.</summary>
    public string? Server { get; init; }

    /// <summary>The channels they are in, with their status symbols.</summary>
    public ImmutableArray<string> Channels { get; init; } = [];

    /// <summary>How long since they last did something.</summary>
    public TimeSpan? Idle { get; init; }

    /// <summary>When they connected.</summary>
    public DateTimeOffset? SignedOn { get; init; }

    /// <summary>Why they are away, if they are.</summary>
    public string? AwayReason { get; init; }

    /// <summary>They run the network.</summary>
    public bool IsOperator { get; init; }

    /// <summary>Their connection is encrypted.</summary>
    public bool IsSecure { get; init; }

    /// <summary>Anything else the server said, in its own words.</summary>
    public ImmutableArray<string> Other { get; init; } = [];
}

/// <summary>One channel from the network's list, after LIST was sent. What comes without it isn't told.</summary>
public sealed record ListedChannelEvent(string Channel, int Users, string Topic) : IrcEvent
{
    /// <summary>The channel's modes, such as "+nt", from servers that tell them.</summary>
    public string Modes { get; init; } = "";
}

/// <summary>The end of the network's channel list.</summary>
public sealed record ListEndedEvent : IrcEvent;

/// <summary>An entry of a channel's list of bans or the like, with who set it and when if the server says.</summary>
public sealed record ChannelListEntry(string Mask, string? SetBy, DateTimeOffset? SetAt);

/// <summary>
/// A whole list of a channel, asked for with its mode alone. <paramref name="Mode"/> is b for
/// bans, e for exceptions from them, I for those who need no invitation, and q for quiets.
/// </summary>
public sealed record ChannelListEvent(string Channel, char Mode, ImmutableArray<ChannelListEntry> Entries) : IrcEvent
{
    /// <summary>False when the list was so long that some of it was left out.</summary>
    public bool IsWhole { get; init; } = true;
}

/// <summary>One line of what the server supports, as it sent it. The rules that follow from it come apart.</summary>
public sealed record ServerSupportEvent(ImmutableArray<string> Tokens, string Text) : IrcEvent;

/// <summary>The server's message of the day, up to some thousands of lines.</summary>
public sealed record MessageOfTheDayEvent(ImmutableArray<string> Lines) : IrcEvent;

/// <summary>A channel couldn't be joined. <paramref name="Code"/> is the server's reply number.</summary>
public sealed record JoinFailedEvent(string Channel, string Code, string Detail) : IrcEvent;

/// <summary>A channel sent us to another one instead. Joining that one follows, or a refusal of it.</summary>
public sealed record ChannelForwardedEvent(string Channel, string To, string Detail) : IrcEvent;

/// <summary>A channel's key, as someone set it or the server told it: null when it has none any more. It is a secret.</summary>
public sealed record ChannelKeyChangedEvent(string Channel, string? Key) : IrcEvent;

/// <summary>How serious one of the server's remarks is.</summary>
public enum ReplySeverity
{
    /// <summary>Information.</summary>
    Info,

    /// <summary>A warning.</summary>
    Warning,

    /// <summary>Something failed.</summary>
    Error,
}

/// <summary>
/// Anything else the server said. <paramref name="Code"/> is its reply number, or the word it
/// uses in newer replies; <paramref name="Context"/> is what it is about.
/// </summary>
public sealed record ServerReplyEvent(
    ReplySeverity Severity, string Code, ImmutableArray<string> Context, string Text) : IrcEvent
{
    /// <summary>The command a FAIL, WARN or NOTE answers, in capitals. Null for * or a numbered reply.</summary>
    public string? Command { get; init; }

    /// <summary>Who sent it, for a command without a number, such as an operator's WALLOPS.</summary>
    public IrcSource? Source { get; init; }

    /// <summary>Everything after the command, as it came.</summary>
    public ImmutableArray<string> Parameters { get; init; } = [];
}

/// <summary>A line that made our own code fail, or one of ours that couldn't be sent. It was skipped.</summary>
public sealed record LineSkippedEvent(string Command, string Detail) : IrcEvent
{
    /// <summary>It is one that the program wanted to send, and not one from the server.</summary>
    public bool IsOurs { get; init; }
}
