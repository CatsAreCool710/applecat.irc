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
using System.Text.Json;
using AppleCat.Irc.Protocol;
using AppleCat.Irc.Text;

namespace AppleCat.Irc.Session;

/// <summary>What people say, what we say, and what became of it.</summary>
internal sealed partial class IrcSession
{
    private const char Ctcp = '\x01';
    private const int MostAutomaticAnswers = 3;
    private static readonly TimeSpan AnswerWindow = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan ConfirmWithin = TimeSpan.FromSeconds(60);
    private static readonly TimeSpan RefusedWithin = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan ArrivesWithin = TimeSpan.FromSeconds(3);

    private readonly List<Sending> _sending = [];
    private readonly Queue<long> _answeredAt = new();
    private long _lastSendId;
    private long _lastConfirmedAt;

    /// <summary>A message of ours that the server hasn't confirmed.</summary>
    private sealed class Sending(long id, string target, string text, MessageKind kind, string? label, bool isLong, bool isEncrypted)
    {
        public long Id { get; } = id;

        public string Target { get; } = target;

        public string Text { get; } = text;

        public MessageKind Kind { get; } = kind;

        public string? Label { get; } = label;

        /// <summary>It went as a group of lines.</summary>
        public bool IsLong { get; } = isLong;

        public bool IsEncrypted { get; } = isEncrypted;

        /// <summary>When it went out, or null while it waits its turn.</summary>
        public long? WrittenAt { get; set; }

        /// <summary>It has been shown, because this server doesn't echo.</summary>
        public bool IsShown { get; set; }

        /// <summary>The server was still there a while after, so it has arrived.</summary>
        public bool HasArrived { get; set; }

        /// <summary>The server can change a message to ourselves in either or both copies.</summary>
        public string? FirstCopy { get; set; }

        public bool AwaitsSecondCopy => FirstCopy is not null;
    }

    /// <summary>
    /// Sends text, in as many messages as it takes. Returns their numbers. Each comes back later
    /// as a <see cref="MessageEvent"/> or a <see cref="SendFailedEvent"/> with its number.
    /// </summary>
    public (ImmutableArray<long> SendIds, ImmutableArray<SessionEffect> Effects) Say(
        string target, string text, MessageKind kind, string? replyTo = null)
    {
        CheckTarget(target);
        var useLabels = Has("labeled-response") && Has("batch");
        var replies = IrcMessage.NoTags;
        if (replyTo is not null && Has("message-tags"))
        {
            // Even the longest label must fit before we queue any part of the text.
            var check = new IrcMessage("TAGMSG", target);
            if (useLabels)
            {
                check = check.WithTag("label", "s" + long.MaxValue.ToString(CultureInfo.InvariantCulture));
            }

            replies = NotTooLong(Replying(check, replyTo)).Tags.Remove("label");
        }

        // This character marks requests to people's programs. Pasted text mustn't make one.
        text = text.Replace(Ctcp.ToString(), "", StringComparison.Ordinal).Replace("\0", "", StringComparison.Ordinal);
        var command = kind == MessageKind.Notice ? "NOTICE" : "PRIVMSG";
        var wrapping = kind == MessageKind.Action ? "\u0001ACTION \x01".Length : 0;
        var room = Rules.LineLength - 2 - OwnPrefixLength() - command.Length - 3
            - Encoding.GetByteCount(target) - wrapping;
        var ids = ImmutableArray.CreateBuilder<long>();
        CheckRoom(room);
        var place = WithoutStatus(target, out var onlyFor);
        var cipher = _options.Cipher;
        if (cipher?.RoomFor(place, room) is { } less)
        {
            room = Math.Max(less, 1);
        }
        else
        {
            // What the encoding doesn't have is lost on the way, so it isn't kept or shown either.
            cipher = null;
            text = Encoding.GetString(Encoding.GetBytes(text));
        }

        static void CheckRoom(int bytes)
        {
            // The splitter needs at least this much for a piece.
            if (bytes < 64)
            {
                throw new RequestFailedException("TOO_LONG", "That is too long for the server.");
            }
        }

        IrcMessage One(string piece)
        {
            piece = cipher?.Encrypt(place, piece) ?? piece;
            return new(command, target, kind == MessageKind.Action ? $"\u0001ACTION {piece}\x01" : piece);
        }

        CheckRoom(room);
        var messages = (kind == MessageKind.Action || cipher is not null ? null : Together(command, target, text, room))
            ?? [.. MessageSplitter.Split(text, room, cipher is null ? Encoding : TextEncodings.Utf8, _options.SplitMarks?.Invoke()).Select(p => (p, ImmutableArray.Create(One(p))))];
        StopTyping(target);
        foreach (var (piece, lines) in messages)
        {
            var id = ++_lastSendId;
            var label = useLabels ? "s" + id.ToString(CultureInfo.InvariantCulture) : null;
            var first = label is null ? lines[0] : lines[0].WithTag("label", label);
            if (ids.Count == 0)
            {
                foreach (var (name, value) in replies)
                {
                    first = first.WithTag(name, value);
                }
            }

            _sending.Add(new Sending(id, target, piece, kind, label, lines.Length > 1, cipher is not null));
            _effects.Add(new SendEffect(lines.SetItem(0, first), SendPriority.User, id));
            Raise(new MessageQueuedEvent(id, ChannelName(place), piece, kind) { OnlyFor = onlyFor }, Now);
            ids.Add(id);
        }

        return (ids.ToImmutable(), Take());
    }

    /// <summary>Lines are about to go to the server. Its answers only count from here on.</summary>
    public void Leaving(ImmutableArray<IrcMessage> lines, long? sendId)
    {
        if (sendId is not null && _sending.Find(s => s.Id == sendId) is { } sending)
        {
            sending.WrittenAt = _options.Clock.GetTimestamp();
        }

        LeavingToAsk(lines);
        LeavingToList(lines);
        if (_questions.TryPeek(out var question) && lines.Any(l => ReferenceEquals(l, question.Message)))
        {
            question.AskedAt = _options.Clock.GetTimestamp();
            question.AfterBatch = _lastBatchOrder;
        }
    }

    /// <summary>
    /// The server sent something, so the connection works, and what went out a while ago has
    /// arrived. A dead connection takes messages too, for up to a few minutes.
    /// </summary>
    public void Heard()
    {
        foreach (var sending in _sending)
        {
            sending.HasArrived |= sending.WrittenAt is { } at && _options.Clock.GetElapsedTime(at) >= ArrivesWithin;
        }
    }

    /// <summary>A message left for the server.</summary>
    public ImmutableArray<SessionEffect> Written(long sendId)
    {
        if (_sending.Find(s => s.Id == sendId) is { } sending)
        {
            sending.WrittenAt ??= _options.Clock.GetTimestamp();
            if (!Has("echo-message"))
            {
                // Nothing will confirm it, so show it now. It can still turn out to be refused.
                sending.IsShown = true;
                Raise(OwnMessage(sending), Now);
            }
        }

        return Take();
    }

    /// <summary>Messages that never left, because the user took them back.</summary>
    public ImmutableArray<SessionEffect> Cancelled(IEnumerable<long> sendIds)
    {
        foreach (var id in sendIds)
        {
            if (_sending.Find(s => s.Id == id) is { } sending)
            {
                Fail(sending, "", Now, mayHaveArrived: false);
            }
        }

        return Take();
    }

    /// <summary>Changes nick, and remembers it as the one to want from now on.</summary>
    public ImmutableArray<SessionEffect> ChangeNick(string nick)
    {
        CheckTarget(nick);
        _ = NotTooLong(new IrcMessage("NICK", nick));
        _nickWantedBefore = _nicksAskedFor.Count == 0 ? _wantedNick : _nickWantedBefore;
        _wantedNick = nick;
        if (_nicksAskedFor.Count >= MostNicksAskedFor)
        {
            _nicksAskedFor.RemoveAt(0);
        }

        if (nick != Nick || _nicksAskedFor.Count > 0)
        {
            // Asked for the one we have, servers say nothing.
            _nicksAskedFor.Add((nick, _options.Clock.GetTimestamp()));
        }

        Send(SendPriority.User, "NICK", nick);
        return Take();
    }

    /// <summary>Whether it could be a nick or a channel, so that a line stays whole with it.</summary>
    public static bool IsTarget(string target) =>
        !string.IsNullOrEmpty(target) && target[0] != ':' && !target.Any(c => c is ' ' or ',' || char.IsControl(c));

    private static void CheckTarget(string target)
    {
        if (!IsTarget(target))
        {
            throw new ArgumentException("That isn't a nick or a channel.", nameof(target));
        }
    }

    // The server puts nick!user@host before our text when passing it on, and cuts what no longer fits.
    private int OwnPrefixLength() =>
        1 + Encoding.GetByteCount(Nick) + 1 + (_user is null ? 12 : Encoding.GetByteCount(_user)) + 1 + (_host is null ? 64 : Encoding.GetByteCount(_host)) + 1;

    private void Said(IrcMessage message, IrcSource source, MessageKind kind, Context context, DateTimeOffset time)
    {
        var target = message[0];
        var text = message.Last;
        if (message.Parameters.Length < 2)
        {
            return;
        }

        var isOwn = source.Name.Length > 0 && IsMe(source.Name);
        if (TakeNetworkRow(source.Name, text) || TakeLimit(source.Name, text) || (isOwn && TakeOwnQuestion(target, text)))
        {
            return;
        }

        if (IsExtra(message))
        {
            // What someone replied to can be from long before. Taken as part of the page, all
            // that is between it and the rest would never be asked for.
            return;
        }

        var conversation = ConversationOf(target, source, isOwn, context, out var onlyFor);
        var isPrivateInChannel = false;
        if (!isOwn && IsMe(target)
            && (message.Tags.GetValueOrDefault("+channel-context") ?? message.Tags.GetValueOrDefault("+draft/channel-context")) is { } about
            && _channels.TryGet(about, out var channel) && channel.Members.Contains(source.Name))
        {
            // Only from someone who is there, or anyone could make words appear in any channel.
            (conversation, isPrivateInChannel) = (channel.Name, true);
        }

        if (text.Length > 1 && text[0] == Ctcp)
        {
            var inside = text[1..].TrimEnd(Ctcp);
            var space = inside.IndexOf(' ', StringComparison.Ordinal);
            var command = (space < 0 ? inside : inside[..space]).ToUpperInvariant();
            var argument = space < 0 ? "" : inside[(space + 1)..];
            if (command != "ACTION" || kind == MessageKind.Notice)
            {
                if (!isOwn && !context.InHistory && !IsOld(message, time))
                {
                    Asked(source, target, command, argument, kind, NullIfEmpty(message.Tags.GetValueOrDefault("account")), time);
                }

                return;
            }

            (kind, text) = (MessageKind.Action, argument);
        }

        if (kind != MessageKind.Notice && string.IsNullOrWhiteSpace(text))
        {
            // Some programs send nothing at all to keep a connection busy.
            return;
        }

        var isEncrypted = false;
        if (_options.Cipher is not null && conversation is not null && _options.Cipher.Decrypt(conversation, text) is { } said)
        {
            (text, isEncrypted) = (said, true);
        }

        if (conversation is not null && _isPlaying && _options.ClearsPlayback)
        {
            _played.Add(conversation);
        }

        long? sendId = null;
        if (isOwn)
        {
            // Who we were then says nothing about now, and it is no answer to what we just sent.
            var isPast = context.InHistory || _inHistory || IsOld(message, time);
            if (!isPast)
            {
                (_user, _host) = (source.User ?? _user, source.Host ?? _host);
            }

            if (!isPast && !Confirm(LabelOf(message, context), message[0], text, kind, out sendId))
            {
                return;
            }
        }

        Raise(
            new MessageEvent
            {
                Sender = source,
                Conversation = conversation,
                Text = text,
                Kind = kind,
                IsOwn = isOwn,
                SendId = sendId,
                MessageId = NullIfEmpty(message.Tags.GetValueOrDefault("msgid")),
                ReplyTo = RepliesTo(message),
                Account = NullIfEmpty(message.Tags.GetValueOrDefault("account")),
                OnlyFor = onlyFor,
                IsPrivateInChannel = isPrivateInChannel,
                IsEncrypted = isEncrypted,
                RelayedBy = NullIfEmpty(message.Tags.GetValueOrDefault("draft/relaymsg") ?? message.Tags.GetValueOrDefault("relaymsg")),
                IsFromBot = message.Tags.ContainsKey("bot") || message.Tags.ContainsKey("draft/bot"),
                IsFromServerOperator = message.Tags.ContainsKey("oper") || message.Tags.ContainsKey("draft/oper"),
                LogEvent = conversation is null ? LogEventOf(message) : null,
            },
            time,
            IsOld(message, time));
    }

    private const string ServerLog = "unrealircd.org/json-log";

    private static string? LogEventOf(IrcMessage message)
    {
        if (!message.Tags.TryGetValue(ServerLog, out var json) || json.Length == 0)
        {
            return null;
        }

        try
        {
            using var log = JsonDocument.Parse(json);
            return log.RootElement.ValueKind == JsonValueKind.Object && log.RootElement.TryGetProperty("event_id", out var id) && id.ValueKind == JsonValueKind.String
                ? NullIfEmpty(id.GetString()) : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>
    /// Where a line belongs: a channel, a person, or null for the server itself.
    /// <paramref name="onlyFor"/> is the status that <c>@#channel</c> limits it to.
    /// </summary>
    private string? ConversationOf(string target, IrcSource source, bool isOwn, Context context, out string onlyFor)
    {
        target = WithoutStatus(target, out onlyFor);

        // Someone's old messages can have a nick they no longer use, but the history is still theirs.
        return Rules.IsChannel(target) ? ChannelName(target)
            : context.Place is { } place && !Rules.IsChannel(place) ? place
            : isOwn ? target
            : IsServer(source) || source.Name.Length == 0 ? null : source.Name;
    }

    /// <summary>A server, even one on this computer whose name has no dot.</summary>
    private bool IsServer(IrcSource source) =>
        source.IsServer || (source.User is null && source.Name.Length > 0
            && ((!IsRegistered && source.Host is null) || source.Name.Equals(_serverName, StringComparison.OrdinalIgnoreCase)));

    /// <summary>The channel in a name such as @#channel, and the status that limits it to.</summary>
    private string WithoutStatus(string target, out string onlyFor)
    {
        onlyFor = "";
        var name = target;
        while (name.Length > 1 && Rules.StatusMessageSymbols.Contains(name[0], StringComparison.Ordinal) && !IsJoined(name)
            && (Rules.IsChannel(name[1..]) || Rules.StatusMessageSymbols.Contains(name[1], StringComparison.Ordinal)))
        {
            onlyFor += name[0];
            name = name[1..];
        }

        if (Rules.IsChannel(name))
        {
            return name;
        }

        onlyFor = "";
        return target;
    }

    private string? Readable(string conversation, string? text) =>
        text is null ? null : _options.Cipher?.Decrypt(conversation, text) ?? text;

    // Servers may drop formatting or outer spaces from what they pass on.
    private static bool IsSameText(string a, string b) =>
        a == b || FormattedText.Strip(a).AsSpan().Trim().SequenceEqual(FormattedText.Strip(b).AsSpan().Trim());

    private static string? NullIfEmpty(string? text) => string.IsNullOrEmpty(text) ? null : text;

    private bool IsJoined(string channel) => _channels.Contains(channel);

    // One spelling for a channel, however people type it.
    private string ChannelName(string name) => _channels.TryGet(name, out var channel) ? channel.Name : name;

    /// <summary>
    /// Matches a line from ourselves with what we sent. Returns false for the second copy of a
    /// message to ourselves, which the server both confirms and delivers.
    /// </summary>
    private bool Confirm(string? label, string target, string text, MessageKind kind, out long? sendId)
    {
        sendId = null;
        var sending = (label is null ? null : _sending.Find(s => s.Label == label))
            // One we labelled comes back with its label, so without it this is another device's. To
            // ourselves it comes twice, and only one of the two has it.
            ?? _sending.Find(s => s.WrittenAt is not null && (s.Label is null || IsMe(target))
                && Same(s.Target, target) && s.Kind == kind
                && (IsSameText(s.Text, text) || (s.FirstCopy is { } first && IsSameText(first, text))));
        // A server can change the text. With no label, only guess if just one line
        // is waiting and it cannot have come from another device on the bouncer.
        if (sending is null && label is null && !IsBouncer)
        {
            var waiting = _sending.Where(s => s.WrittenAt is not null && s.Label is null && !s.IsShown
                && !s.AwaitsSecondCopy && Same(s.Target, target) && s.Kind == kind).Take(2).ToArray();
            if (waiting is [var only])
            {
                sending = only;
            }
        }

        if (sending is null)
        {
            // From another device of ours.
            return true;
        }

        _lastConfirmedAt = _options.Clock.GetTimestamp();
        if (sending.AwaitsSecondCopy || sending.IsShown)
        {
            _sending.Remove(sending);
            return false;
        }

        sendId = sending.Id;
        if (IsMe(target))
        {
            sending.FirstCopy = text;
        }
        else
        {
            _sending.Remove(sending);
        }

        return true;
    }

    private void Acknowledged(string? label, DateTimeOffset time)
    {
        // Accepted without an echo, though the server had promised one. Better shown than lost.
        if (label is not null && _sending.Find(s => s.Label == label) is { IsShown: false, AwaitsSecondCopy: false } sending)
        {
            _sending.Remove(sending);
            Raise(OwnMessage(sending), time);
        }
        else if (label is not null && _questions.TryPeek(out var question) && question.AskedAt is not null && question.Label == label)
        {
            // Accepted, and there was nothing to give.
            Answer([], isEnd: true);
        }
    }

    private MessageEvent OwnMessage(Sending sending)
    {
        var place = WithoutStatus(sending.Target, out var onlyFor);
        return new()
        {
            Sender = new IrcSource(Nick, _user, _host),
            Conversation = ChannelName(place),
            Text = sending.Text,
            Kind = sending.Kind,
            IsOwn = true,
            SendId = sending.Id,
            OnlyFor = onlyFor,
            IsEncrypted = sending.IsEncrypted,
        };
    }

    /// <summary>The server refused something to this target. Returns true when it was a message of ours.</summary>
    private bool Undelivered(string? label, string target, string detail, DateTimeOffset time)
    {
        bool CouldBe(Sending s) => s.WrittenAt is not null && !s.AwaitsSecondCopy
            && (s.Label is null || !Has("labeled-response"))
            && Same(WithoutStatus(s.Target, out _), WithoutStatus(target, out _));

        // Refusals come soon and in order. One that was shown and not refused by now has arrived.
        var sending = label is null
            ? _sending.Find(s => CouldBe(s) && !(s.IsShown && _options.Clock.GetElapsedTime(s.WrittenAt!.Value) > RefusedWithin))
            : _sending.Find(s => s.Label == label);
        if (sending is null)
        {
            return false;
        }

        Fail(sending, detail, time, mayHaveArrived: false);
        return true;
    }

    // Servers don't always say which one, but they answer in order.
    private bool LongMessageRefused(string? label, string detail, DateTimeOffset time)
    {
        var sending = _sending.Find(s => label is null ? s.IsLong && s.WrittenAt is not null : s.Label == label);
        if (sending is not null)
        {
            Fail(sending, detail, time, mayHaveArrived: false);
        }

        return sending is not null;
    }

    private void Fail(Sending sending, string detail, DateTimeOffset time, bool mayHaveArrived)
    {
        _sending.Remove(sending);
        if (!sending.AwaitsSecondCopy)
        {
            Raise(new SendFailedEvent(sending.Id, sending.Target, sending.Text, detail, mayHaveArrived), time);
        }
    }

    private void GiveUpOnUnconfirmedSends()
    {
        // A bouncer takes all of a long paste at once and passes it on slowly, so while it does, wait.
        var since = NeedsNoPace ? _lastConfirmedAt : long.MinValue;
        foreach (var sending in _sending.Where(s => s.WrittenAt is { } at && _options.Clock.GetElapsedTime(Math.Max(at, since)) > ConfirmWithin).ToList())
        {
            if (sending.IsShown)
            {
                // Until the server is heard of again or the connection is lost, nobody knows.
                if (sending.HasArrived)
                {
                    _sending.Remove(sending);
                }
            }
            else
            {
                Fail(sending, "", Now, mayHaveArrived: true);
            }
        }
    }

    private void FailAllSends(string detail, bool isWanted)
    {
        foreach (var sending in _sending.ToList())
        {
            if (sending.IsShown && (sending.HasArrived || isWanted))
            {
                _sending.Remove(sending);
            }
            else
            {
                Fail(sending, detail, Now, mayHaveArrived: sending.WrittenAt is not null);
            }
        }
    }

    // ---- Requests between programs.

    private void Asked(IrcSource source, string target, string command, string argument, MessageKind kind, string? account, DateTimeOffset time)
    {
        if (kind == MessageKind.Notice)
        {
            Raise(new CtcpReplyEvent(source, command, argument), time);
            return;
        }

        if (command == "TYPING" && IsBitlBee && IsMe(target))
        {
            if (argument.Trim() is "0" or "1" or "2" && !_inHistory)
            {
                Raise(new TypingEvent(source, source.Name, argument.Trim() switch { "1" => TypingState.Active, "2" => TypingState.Paused, _ => TypingState.Done }), time);
            }

            return;
        }

        // Only to us alone: answering a whole channel's question lets one line set off many.
        var answer = !IsMe(target) || source.Name.Length == 0 || IsServer(source) || _options.MayAnswer?.Invoke(source) == false || !CtcpReplies.IsName(command)
            ? null : _options.CtcpReply?.Invoke(new CtcpQuestion(source, command, argument));
        var answers = answer is not null && MayAnswer();
        if (answers)
        {
            var text = new string([.. answer!.Where(c => c is not (Ctcp or '\r' or '\n' or '\0'))]);
            Send(SendPriority.Automatic, "NOTICE", source.Name, $"{Ctcp}{command}{(text.Length > 0 ? " " + text : "")}{Ctcp}");
        }

        Raise(new CtcpRequestEvent(source, target, command, argument, answers) { Account = account }, time);
    }

    private bool MayAnswer()
    {
        while (_answeredAt.TryPeek(out var oldest) && _options.Clock.GetElapsedTime(oldest) > AnswerWindow)
        {
            _answeredAt.Dequeue();
        }

        if (_answeredAt.Count >= MostAutomaticAnswers)
        {
            return false;
        }

        _answeredAt.Enqueue(_options.Clock.GetTimestamp());
        return true;
    }
}
