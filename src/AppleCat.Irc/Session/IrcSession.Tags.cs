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
using AppleCat.Irc.Text;

namespace AppleCat.Irc.Session;

/// <summary>What goes with messages: typing, reactions, deleting, read markers and long messages.</summary>
internal sealed partial class IrcSession
{
    private const string Multiline = "draft/multiline";
    private const string Concatenated = "draft/multiline-concat";
    private static readonly TimeSpan TypingEvery = TimeSpan.FromSeconds(3);

    private readonly NameMap<Typing> _typing = new(CaseMapping.Rfc1459);

    private sealed class Typing
    {
        public TypingState State { get; set; }

        public long SaidAt { get; set; }

        public TypingState? Pending { get; set; }

        /// <summary>The server may still say that nobody is there to see us type. It says so once.</summary>
        public bool IsUnanswered { get; set; }

        /// <summary>What was kept quiet for that, in case it was the answer to a question about them.</summary>
        public IrcMessage? Refused { get; set; }
    }

    // ---- Doing it.

    /// <summary>Says that the user is typing, as often as is polite. Call it on every change to the text.</summary>
    public ImmutableArray<SessionEffect> Type(string target, TypingState state)
    {
        CheckTarget(target);
        if (!_typing.TryGet(target, out var typing))
        {
            if (state != TypingState.Active)
            {
                return Take();
            }

            typing = new();
        }
        else
        {
            typing.Pending = null;
            if (state != TypingState.Active && (state == typing.State || typing.State == TypingState.Done))
            {
                return Take();
            }

            if (_options.Clock.GetElapsedTime(typing.SaidAt) < TypingEvery)
            {
                typing.Pending = state == TypingState.Active ? null : state;
                return Take();
            }
        }

        TellTyping(target, typing, state);
        return Take();
    }

    private void StopTyping(string target)
    {
        // A message says we're done, but a refusal to pass on the typing could still come.
        if (_typing.TryGet(target, out var typing))
        {
            typing.Pending = null;
            typing.State = TypingState.Done;
        }
    }

    private void TellTypingIfDue()
    {
        foreach (var (target, typing) in _typing.ToList())
        {
            var since = _options.Clock.GetElapsedTime(typing.SaidAt);
            if (since >= TimeSpan.FromMinutes(1))
            {
                _typing.Remove(target);
            }
            else if (typing.Pending is { } state && since >= TypingEvery)
            {
                typing.Pending = null;
                TellTyping(target, typing, state);
            }
        }
    }

    private void TellTyping(string target, Typing typing, TypingState state)
    {
        // Its contacts are people. Channels and its own root aren't told.
        var asRequest = IsBitlBee && !Rules.IsChannel(target) && !Same(target, "root") && !target.StartsWith('*');
        if (!(asRequest || CanTag("typing")))
        {
            return;
        }

        (typing.State, typing.SaidAt, typing.IsUnanswered) = (state, _options.Clock.GetTimestamp(), true);
        _typing[target] = typing;
        _effects.Add(new SendEffect(
            asRequest ? new IrcMessage("PRIVMSG", target, $"{Ctcp}TYPING {state switch { TypingState.Active => 1, TypingState.Paused => 2, _ => 0 }}{Ctcp}")
                : new IrcMessage("TAGMSG", target).WithTag("+typing", state.ToString().ToLowerInvariant()), SendPriority.Background));
    }

    /// <summary>BitlBee, which takes people on other chat networks into IRC, knows no tags, and tells of typing in its own way.</summary>
    private bool IsBitlBee => IsBitlBeeBy(Rules);

    internal static bool IsBitlBeeBy(ServerRules rules) => "BitlBee".Equals(rules.NetworkName, StringComparison.OrdinalIgnoreCase);

    /// <summary>Sends a tag of the user's program to others, on a message without text.</summary>
    public ImmutableArray<SessionEffect> Tag(string target, string name, string value)
    {
        CheckTarget(target);
        if (!CanTag(name))
        {
            throw new RequestFailedException("UNSUPPORTED", "The server doesn't pass that on.");
        }

        _effects.Add(new SendEffect(NotTooLong(new IrcMessage("TAGMSG", target).WithTag("+" + name, value)), SendPriority.Background));
        return Take();
    }

    public ImmutableArray<SessionEffect> React(string target, string messageId, string reaction, bool isAdded)
    {
        CheckTarget(target);
        var takeBack = !isAdded && Rules.AllowsTag("draft/unreact");
        var oldTakeBack = !isAdded && Rules.AllowsTag(OldUnreact);
        if (!Has("message-tags") || !Rules.AllowsReactions || !(isAdded || takeBack || oldTakeBack))
        {
            throw new RequestFailedException("UNSUPPORTED", "The server doesn't pass on reactions.");
        }

        var message = new IrcMessage("TAGMSG", target);
        if (isAdded || takeBack)
        {
            message = message.WithTag(isAdded ? "+draft/react" : "+draft/unreact", reaction);
        }

        if (oldTakeBack)
        {
            // Programs from before 2026 know only this one. Taking a reaction back twice does nothing.
            message = message.WithTag("+" + OldUnreact, reaction);
        }

        _effects.Add(new SendEffect(NotTooLong(Replying(message, messageId)), SendPriority.User));
        return Take();
    }

    /// <summary>Servers take so many bytes of tags from a client, with the @ and the space around them.</summary>
    private const int MostTagBytes = 4096;

    /// <summary>
    /// Some servers cut a longer line short, and others hang up. They count the tags by themselves,
    /// as they are written on the line. Throws when something in it can't be sent at all.
    /// </summary>
    public bool IsTooLong(IrcMessage message)
    {
        var line = message.ToLine();
        var tags = message.Tags.IsEmpty ? 0 : line.IndexOf(' ', StringComparison.Ordinal) + 1;
        return TextEncodings.Utf8.GetByteCount(line.AsSpan(0, tags)) > MostTagBytes || Encoding.GetByteCount(line.AsSpan(tags)) > Rules.LineLength - 2;
    }

    private IrcMessage NotTooLong(IrcMessage message) =>
        IsTooLong(message) ? throw new RequestFailedException("TOO_LONG", "That is too long for the server.") : message;

    private const string OldUnreact = "draft/react-removed";

    /// <summary>True when the server passes on this tag between programs. Its name goes without the +.</summary>
    public bool CanTag(string name) => Has("message-tags") && Rules.AllowsTag(name);

    // The newer name is the standard's; many programs still know only the older one.
    private IrcMessage Replying(IrcMessage message, string messageId)
    {
        var current = Rules.AllowsTag("reply");
        message = current ? message.WithTag("+reply", messageId) : message;
        if (!Rules.AllowsTag("draft/reply"))
        {
            return message;
        }

        var both = message.WithTag("+draft/reply", messageId);
        return current && IsTooLong(both) ? message : both;
    }

    /// <summary>
    /// Puts a long text, or one of several lines, together as messages that arrive as one.
    /// Returns one list of lines for each, or null when the server can't or it isn't needed.
    /// </summary>
    private List<(string Text, ImmutableArray<IrcMessage> Lines)>? Together(string command, string target, string text, int room)
    {
        if (!Has(Multiline) || !Has("batch") || !Has("message-tags"))
        {
            return null;
        }

        var limits = Limits(_seen.GetValueOrDefault(Multiline, ""));
        var mostBytes = limits.GetValueOrDefault("max-bytes", 0);
        var mostLines = limits.GetValueOrDefault("max-lines", 100);
        room = Math.Min(room, mostBytes);
        if (mostBytes < 64 || mostLines < 2)
        {
            return null;
        }

        // A blank line keeps its place in the middle, and is nothing at either end.
        var pieces = new List<(string Text, bool Continues)>();
        foreach (var line in text.ReplaceLineEndings("\n").Trim('\n').Split('\n'))
        {
            // These are put together again on arrival, where formatting goes on by itself.
            var parts = MessageSplitter.Split(line, room, Encoding, repeatsFormatting: false);
            pieces.AddRange(parts.IsEmpty ? [("", false)] : parts.Select((p, i) => (p, i > 0)));
        }

        if (pieces.Count < 2 || pieces.TrueForAll(p => p.Text.Length == 0))
        {
            return null;
        }

        var messages = new List<(string, ImmutableArray<IrcMessage>)>();
        for (var start = 0; start < pieces.Count;)
        {
            // The end of a line counts as one byte, where the next piece doesn't go on with the same line.
            var bytes = 0L;
            var count = 0;
            while (start + count < pieces.Count && count < mostLines)
            {
                var (piece, continues) = pieces[start + count];
                bytes += Encoding.GetByteCount(piece) + (count > 0 && !continues ? 1 : 0);
                if (count > 0 && bytes > mostBytes)
                {
                    break;
                }

                count++;
            }

            var part = pieces.GetRange(start, count);
            start += count;
            if (part.TrueForAll(p => p.Text.Length == 0))
            {
                continue;
            }

            var reference = "m" + (++_lastBatchId).ToString(CultureInfo.InvariantCulture);
            messages.Add((
                string.Concat(part.Select((p, i) => (i > 0 && !p.Continues ? "\n" : "") + p.Text)),
                [
                    new IrcMessage("BATCH", "+" + reference, Multiline, target),
                    .. part.Select((p, i) =>
                    {
                        var line = new IrcMessage(command, target, p.Text).WithTag("batch", reference);
                        return p.Continues && i > 0 ? line.WithTag(Concatenated, "") : line;
                    }),
                    new IrcMessage("BATCH", "-" + reference),
                ]));
        }

        return messages;
    }

    private long _lastBatchId;

    private static Dictionary<string, int> Limits(string value) => value.Split(',').Select(p => p.Split('=', 2))
        .Where(p => p.Length == 2 && int.TryParse(p[1], NumberStyles.None, CultureInfo.InvariantCulture, out _))
        .GroupBy(p => p[0], StringComparer.Ordinal)
        .ToDictionary(g => g.Key, g => int.Parse(g.First()[1], CultureInfo.InvariantCulture), StringComparer.Ordinal);

    /// <summary>
    /// The server refused something to this target, and it was only word that we are typing. The
    /// user never sent that, so shouldn't hear of it.
    /// </summary>
    private bool WasOnlyTyping(IrcMessage refusal)
    {
        if (!_typing.TryGet(refusal[1], out var typing) || !typing.IsUnanswered || _options.Clock.GetElapsedTime(typing.SaidAt) >= TimeSpan.FromSeconds(30))
        {
            return false;
        }

        (typing.IsUnanswered, typing.Refused) = (false, refusal);
        return true;
    }

    // ---- Hearing of it.

    /// <summary>One message out of a batch of lines, with the batch's own tags and sender.</summary>
    private static IrcMessage? Whole(OpenBatch batch)
    {
        var lines = batch.Items.OfType<IrcMessage>().Where(m => m.Command.ToUpperInvariant() is "PRIVMSG" or "NOTICE").ToList();
        if (lines.Count == 0)
        {
            return null;
        }

        var text = string.Concat(lines.Select((m, i) => (i > 0 && !m.Tags.ContainsKey(Concatenated) ? "\n" : "") + m.Last));
        return IrcMessage.Make(batch.Opening.Tags, batch.Opening.Source ?? lines[0].Source, lines[0].Command, [batch.Place, text]);
    }

    private void Tagged(IrcMessage message, IrcSource source, Context context, DateTimeOffset time)
    {
        if (source.Name.Length == 0)
        {
            return;
        }

        var isOwn = IsMe(source.Name);
        var conversation = ConversationOf(message[0], source, isOwn, context, out _);
        if (conversation is null)
        {
            return;
        }

        var tags = message.Tags;
        if ((tags.GetValueOrDefault("+typing") ?? tags.GetValueOrDefault("+draft/typing")) is { } typing && !isOwn && !_inHistory)
        {
            TypingState? state = typing switch
            {
                "active" => TypingState.Active,
                "paused" => TypingState.Paused,
                "done" => TypingState.Done,
                _ => null,
            };
            if (state is { } known)
            {
                Raise(new TypingEvent(source, conversation, known), time);
            }
        }

        foreach (var (name, value) in tags)
        {
            if (!isOwn && !_inHistory && name.StartsWith('+') && !OwnEventTags.Contains(name[1..]))
            {
                Raise(new ClientTagEvent(source, conversation, name[1..], value), time);
            }
        }

        if (RepliesTo(message) is { } parent)
        {
            foreach (var (name, isAdded) in (ReadOnlySpan<(string, bool)>)[("react", true), ("unreact", false), ("react-removed", false)])
            {
                if (NullIfEmpty(tags.GetValueOrDefault("+draft/" + name) ?? tags.GetValueOrDefault("+" + name)) is { } reaction)
                {
                    Raise(new ReactionEvent(source, conversation, parent, reaction, isAdded, isOwn), time);
                    if (!isAdded)
                    {
                        // Some say it both ways, for older programs.
                        break;
                    }
                }
            }
        }
    }

    /// <summary>Tags that are told in events of their own.</summary>
    private static readonly ImmutableArray<string> OwnEventTags =
    [
        "typing", "reply", "react", "unreact", "react-removed", "channel-context",
        "draft/typing", "draft/reply", "draft/react", "draft/unreact", OldUnreact, "draft/channel-context",
    ];

    private static string? RepliesTo(IrcMessage message) =>
        NullIfEmpty(message.Tags.GetValueOrDefault("+reply") ?? message.Tags.GetValueOrDefault("+draft/reply"));

    private void Redacted(IrcMessage message, Context context, DateTimeOffset time)
    {
        var by = message.Source ?? new IrcSource("");
        var conversation = ConversationOf(message[0], by, IsMe(by.Name), context, out _) ?? message[0];
        Raise(new RedactedEvent(conversation, message[1], message.Source, message[2]), time);
    }

    private const string ReadMarker = "draft/read-marker";

    /// <summary>What older versions of soju have in its place.</summary>
    private const string OldReadMarker = "soju.im/read";

    /// <summary>The command for how far something was read, or null when the server keeps no such thing.</summary>
    public string? ReadCommand => Has(ReadMarker) ? "MARKREAD" : Has(OldReadMarker) ? "READ" : null;

    private void ReadUpTo(IrcMessage message, DateTimeOffset time)
    {
        var value = message[1];
        var isTime = DateTimeOffset.TryParse(
            value.StartsWith("timestamp=", StringComparison.Ordinal) ? value["timestamp=".Length..] : "",
            CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var readUpTo);
        if (isTime || value == "*")
        {
            Raise(new ReadMarkerEvent(ChannelName(message[0]), isTime ? readUpTo : null), time);
        }
    }

    private void Renamed(IrcMessage message, DateTimeOffset time)
    {
        var (oldName, newName) = (message[0], message[1]);
        if (newName.Length == 0 || !_channels.Remove(oldName, out var channel))
        {
            return;
        }

        var renamed = new Channel(newName, Rules.CaseMapping) { Topic = channel.Topic, Key = channel.Key };
        foreach (var (nick, status) in channel.Members)
        {
            renamed.Members[nick] = status;
        }

        _channels[newName] = renamed;
        Raise(new ChannelRenamedEvent(channel.Name, newName, message.Source, message[2]), time);
    }
}
