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
using System.Text.RegularExpressions;
using AppleCat.Irc.Protocol;

namespace AppleCat.Irc.Session;

/// <summary>What was said before: asking for it, and showing it without touching what is.</summary>
internal sealed partial class IrcSession
{
    private const string Conversations = "draft/chathistory-targets";
    private const string Found = "soju.im/search";
    private const string PlaybackMark = "applecat-played";
    private static readonly TimeSpan AnswerQuestionWithin = TimeSpan.FromSeconds(60);

    private readonly Queue<Question> _questions = new();
    private readonly List<(string Type, string? Place, long At)> _timedOut = [];
    private readonly NameMap<DateTimeOffset> _leftAt = new(CaseMapping.Rfc1459);
    private bool _isPlayed;

    /// <summary>ZNC was asked for what it kept, and hasn't said yet that this was all.</summary>
    private bool _isPlaying;

    /// <summary>Where something was said that ZNC played after we connected.</summary>
    private readonly HashSet<string> _played = new(StringComparer.Ordinal);

    /// <summary>The name of this device on ZNC, until ZNC says that it plays without a limit for it.</summary>
    private string? _limitOf;
    private long _lastQuestionId;
    private bool _inHistory;
    private ImmutableArray<IrcEvent>.Builder? _gathering;

    /// <summary>
    /// A request answered by a batch. They go one at a time, since the batches don't say which
    /// request they are for.
    /// </summary>
    private sealed class Question(long id, IrcMessage message, string batchType, string? place)
    {
        public long Id { get; } = id;

        public IrcMessage Message { get; private set; } = message;

        public string BatchType { get; } = batchType;

        public string? Place { get; } = place;

        /// <summary>What the answer will carry, where the server can do that.</summary>
        public string? Label { get; private set; }

        public void Mark(string label) => (Label, Message) = (label, Message.WithTag("label", label));

        public bool IsQueued { get; set; }

        /// <summary>When it went out, after waiting its turn.</summary>
        public long? AskedAt { get; set; }

        public long AfterBatch { get; set; }
    }

    public (long Id, ImmutableArray<SessionEffect> Effects) AskHistory(string conversation, HistoryRange range, HistoryPoint? point, int limit)
    {
        CheckTarget(conversation);
        Need("draft/chathistory");
        if (point is null && range != HistoryRange.Latest)
        {
            throw new ArgumentNullException(nameof(point));
        }

        var most = Rules.HistoryLimit is { } allowed ? Math.Min(limit, allowed) : limit;
        return Ask(
            new IrcMessage("CHATHISTORY", range.ToString().ToUpperInvariant(), conversation, Selector(point, range), Number(most)),
            History, conversation);
    }

    public (long Id, ImmutableArray<SessionEffect> Effects) AskConversations(DateTimeOffset from, DateTimeOffset to, int limit)
    {
        Need("draft/chathistory");
        var most = Rules.HistoryLimit is { } allowed ? Math.Min(limit, allowed) : limit;

        // The later time first: soju counts from the first one, and we want the newest.
        return Ask(new IrcMessage("CHATHISTORY", "TARGETS", Stamp(to), Stamp(from), Number(most)), Conversations, null);
    }

    public (long Id, ImmutableArray<SessionEffect> Effects) AskSearch(string text, string? conversation, string? from, int limit)
    {
        Need(Found);
        var what = new Dictionary<string, string>(StringComparer.Ordinal) { ["text"] = text, ["limit"] = Number(limit) };
        if (conversation is not null)
        {
            what["in"] = conversation;
        }

        if (from is not null)
        {
            what["from"] = from;
        }

        return Ask(new IrcMessage("SEARCH", IrcMessage.FormatAttributes(what)), Found, null);
    }

    /// <summary>Asks ZNC's playback module for everything since a time. The module holds it back until then.</summary>
    public ImmutableArray<SessionEffect> AskPlayback(DateTimeOffset? since)
    {
        if (Has("znc.in/playback"))
        {
            // It gives what came after that moment, and counts finer than the times it told us:
            // from the very end of that millisecond, or what we have would come again.
            var from = since is { } time ? Seconds(time) + "999" : "0";
            Send(SendPriority.Automatic, "ZNC", "*playback", "PLAY", "*", from);
            _isPlaying = true;
            if (_options.ClearsPlayback && (_limitOf = DeviceOnZnc()) is { } device)
            {
                Send(SendPriority.Automatic, "ZNC", "*playback", "LIMIT", device);
            }

            // ZNC answers this itself, and in order, so the answer means the playing is over.
            Send(SendPriority.Automatic, "PING", PlaybackMark);
        }

        return Take();
    }

    /// <summary>Asks ZNC again for what was said, in one conversation or, with *, in all.</summary>
    public ImmutableArray<SessionEffect> PlayAgain(string conversation, DateTimeOffset? since) =>
        TellPlayback("PLAY", conversation, since is { } time ? Seconds(time) : "0");

    /// <summary>Has ZNC forget what was said, in one conversation or, with *, in all.</summary>
    public ImmutableArray<SessionEffect> ForgetPlayback(string conversation) => TellPlayback("CLEAR", conversation);

    /// <summary>
    /// The name of this device in what we logged in to ZNC with: user@device/network. Null when it
    /// has none, and then ZNC can't have a limit for it.
    /// </summary>
    private string? DeviceOnZnc()
    {
        foreach (var login in new[] { _serverPassword?.Split(':') is [var name, _, ..] ? name : "", _details?.Account ?? "" })
        {
            var slash = login.LastIndexOf('/');
            var user = slash < 0 ? login : login[..slash];
            var device = user[(user.LastIndexOf('@') + 1)..];

            // With any other letter in it, ZNC takes all of it for the user's name.
            if (device.Length > 0 && device.Length < user.Length && device.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_'))
            {
                return device;
            }
        }

        return null;
    }

    /// <summary>Takes ZNC's answer about the limit, a number or a dash. Returns false for anything else that is said.</summary>
    private bool TakeLimit(string sender, string text)
    {
        var start = _limitOf + " buffer limit: ";
        if (!_isPlaying || _limitOf is null || !sender.Equals("*playback", StringComparison.OrdinalIgnoreCase) || !text.StartsWith(start, StringComparison.Ordinal))
        {
            return false;
        }

        _limitOf = text[start.Length..] == "-" ? null : _limitOf;
        return true;
    }

    /// <summary>
    /// Has ZNC forget what it has played, and no more than that. It doesn't play what was said in
    /// detached channels, but would forget that too if told to forget everything. With a limit for
    /// this device it leaves out the oldest and doesn't say so, and then it keeps everything.
    /// </summary>
    private void ForgetPlayed()
    {
        if (_limitOf is not null)
        {
            _played.Clear();
            return;
        }

        // It takes * and ? for any letters.
        SendInGroups(_played.Where(p => !p.AsSpan().ContainsAny('*', '?', ',')).Distinct(Rules.CaseMapping), ",",
            g => Send(SendPriority.Automatic, "ZNC", "*playback", "CLEAR", g));
        _played.Clear();
    }

    private ImmutableArray<SessionEffect> TellPlayback(string command, string conversation, params string[] rest)
    {
        CheckTarget(conversation);
        if (!Has("znc.in/playback"))
        {
            throw NotOffered();
        }

        Send(SendPriority.User, "ZNC", ["*playback", command, conversation, .. rest]);
        return Take();
    }

    /// <summary>
    /// We are back in a channel that ZNC had detached. It holds back what was said there until
    /// asked, as it does when we connect.
    /// </summary>
    private void AskPlaybackOf(string channel)
    {
        if (_isPlayed && Has("znc.in/playback"))
        {
            var from = _leftAt.TryGet(channel, out var time) ? Seconds(time) : "0";
            Send(SendPriority.Automatic, "ZNC", "*playback", "PLAY", channel, from);
        }

        _leftAt.Remove(channel);
    }

    private static string Seconds(DateTimeOffset time) =>
        (time.ToUnixTimeMilliseconds() / 1000m).ToString("0.000", CultureInfo.InvariantCulture);

    private static RequestFailedException NotOffered() => new("UNSUPPORTED", "The server doesn't offer that.");

    private void Need(string capability)
    {
        if (!Has(capability) || !Has("batch"))
        {
            throw NotOffered();
        }
    }

    private static string Number(int number) => Math.Max(number, 1).ToString(CultureInfo.InvariantCulture);

    private static string Stamp(DateTimeOffset time) => "timestamp=" + Iso(time);

    private static string Iso(DateTimeOffset time) =>
        time.UtcDateTime.ToString("yyyy-MM-ddTHH:mm:ss.fff'Z'", CultureInfo.InvariantCulture);

    private string Selector(HistoryPoint? point, HistoryRange range)
    {
        if (point is null)
        {
            return "*";
        }

        if (point.MessageId is { } id && Rules.HistoryPoints.Contains("msgid"))
        {
            return "msgid=" + id;
        }

        // Some servers keep only whole seconds, so what came later within this one would seem to
        // have come before it. Going a little too far back repeats a line; the other way loses one.
        return Stamp(!point.IsExact && range is HistoryRange.After or HistoryRange.Latest
            ? new DateTimeOffset(point.Time.Ticks - (point.Time.Ticks % TimeSpan.TicksPerSecond), point.Time.Offset).AddMilliseconds(-1)
            : point.Time);
    }

    private (long Id, ImmutableArray<SessionEffect> Effects) Ask(IrcMessage message, string batchType, string? place)
    {
        // Finds anything that can't be sent now, where the caller can see it.
        _ = NotTooLong(message);
        var question = new Question(++_lastQuestionId, message, batchType, place);
        _questions.Enqueue(question);
        AskNext();
        return (question.Id, Take());
    }

    private void AskNext()
    {
        if (_questions.TryPeek(out var next) && !next.IsQueued)
        {
            next.IsQueued = true;
            if (next.BatchType.Length > 0 && Has("labeled-response") && Has("batch"))
            {
                next.Mark("q" + next.Id.ToString(CultureInfo.InvariantCulture));
            }

            _effects.Add(new SendEffect(next.Message, SendPriority.Automatic));
        }
    }

    private void Answer(ImmutableArray<IrcEvent> events, bool isEnd, string? code = null, string detail = "", HistoryPoint? newest = null)
    {
        _effects.Add(new AnswerEffect(_questions.Dequeue().Id, events, isEnd, code, detail) { Newest = newest });
        AskNext();
    }

    /// <summary>The newest thing in a page of history that was itself asked for.</summary>
    private HistoryPoint? NewestIn(OpenBatch batch)
    {
        HistoryPoint? newest = null;
        foreach (var item in batch.Items)
        {
            var message = item as IrcMessage ?? ((OpenBatch)item).Opening;
            var point = IsExtra(message) ? null
                : item is OpenBatch inner && !message.Tags.ContainsKey("time") ? NewestIn(inner)
                : new HistoryPoint(TimeOf(message), NullIfEmpty(message.Tags.GetValueOrDefault("msgid")));
            newest = newest is null || point?.Time >= newest.Time ? point ?? newest : newest;
        }

        return newest;
    }

    private bool Fits(OpenBatch batch, string type, string? place) =>
        batch.Type == type && (place is null || Same(place, batch.Place));

    /// <summary>Without labels, the first matching batch may still belong to a question we gave up on.</summary>
    private bool WasAskedEarlier(OpenBatch batch)
    {
        if (_timedOut.Count == 0)
        {
            return false;
        }

        _timedOut.RemoveAll(q => _options.Clock.GetElapsedTime(q.At) >= ForgetBatchAfter);
        var match = _timedOut.FindIndex(q => Fits(batch, q.Type, q.Place));
        if (match < 0)
        {
            return false;
        }

        _timedOut.RemoveAt(match);
        return true;
    }

    /// <summary>The batch that answers the current request: this one, one inside it, or null when it is something else.</summary>
    private OpenBatch? AnswerIn(OpenBatch batch)
    {
        // Another label is that of an earlier request, which we stopped waiting for.
        if (batch.Parent is not null || batch.IsLate || !_questions.TryPeek(out var question) || question.AskedAt is null
            || batch.Order <= question.AfterBatch || question.BatchType.Length == 0
            || (batch.Label is not null && question.Label is not null && batch.Label != question.Label))
        {
            return null;
        }

        return Fits(batch, question.BatchType, question.Place) ? batch
            : batch.Type != "labeled-response" || batch.Label is null || batch.Label != question.Label ? null
            : batch.Items.Count == 0 ? batch
            : batch.Items.OfType<OpenBatch>().FirstOrDefault(b => Fits(b, question.BatchType, question.Place));
    }

    /// <summary>The server refused the request being answered. Returns false when it was about something else.</summary>
    private bool RequestRefused(string command, string? label, string code, string detail)
    {
        if (!_questions.TryPeek(out var question) || question.AskedAt is null || !question.Message.Command.Equals(command, StringComparison.OrdinalIgnoreCase)
            || (label is not null && question.Label is not null && label != question.Label))
        {
            return false;
        }

        Answer([], isEnd: false, code, detail);
        return true;
    }

    private void GiveUpOnQuestions()
    {
        if (_questions.TryPeek(out var question) && question.AskedAt is { } at && _options.Clock.GetElapsedTime(at) > AnswerQuestionWithin
            && !_batches.Values.Any(b => !b.IsReleased && AnswerIn(b) is not null))
        {
            if (question.Label is null && question.BatchType.Length > 0)
            {
                _timedOut.RemoveAll(q => _options.Clock.GetElapsedTime(q.At) >= ForgetBatchAfter);
                _timedOut.Add((question.BatchType, question.Place, _options.Clock.GetTimestamp()));
            }

            Answer([], isEnd: false, "TIMEOUT", "The server didn't answer.");
        }
    }

    // ---- Showing it.

    /// <summary>A line of history. It tells what was, and must never change what is.</summary>
    private void Replay(IrcMessage message, Context context, DateTimeOffset time)
    {
        var source = message.Source ?? new IrcSource("");
        var isSelf = source.Name.Length > 0 && IsMe(source.Name);
        ImmutableArray<string> places = context.Place is { } place && Rules.IsChannel(place) ? [ChannelName(place)] : [];
        _inHistory = true;
        try
        {
            switch (message.Command.ToUpperInvariant())
            {
                case "PRIVMSG" when source.Name.Equals("*buffextras", StringComparison.OrdinalIgnoreCase)
                    && FromBufferExtras(message[0], message.Last) is { } extra:
                    Replay(extra, context, time);
                    break;
                case "PRIVMSG": Said(message, source, MessageKind.Message, context, time); break;
                case "NOTICE": Said(message, source, MessageKind.Notice, context, time); break;
                case "TAGMSG": Tagged(message, source, context, time); break;
                case "REDACT": Redacted(message, time); break;
                case "JOIN":
                    var account = message.Parameters.Length >= 3 ? NullIfStar(message[1]) : null;
                    Raise(new JoinedEvent(ChannelName(message[0]), InfoFrom(source) with { Account = account }, isSelf), time);
                    break;
                case "PART": Raise(new PartedEvent(ChannelName(message[0]), InfoFrom(source), message[1], isSelf), time); break;
                case "KICK":
                    Raise(new KickedEvent(ChannelName(message[0]), message[1], message.Source, message[2], IsMe(message[1])), time);
                    break;
                case "QUIT": Raise(new QuitEvent(InfoFrom(source), message[0], places, IsNetsplit(message[0])), time); break;
                case "NICK": Raise(new NickChangedEvent(source.Name, message[0], places, isSelf), time); break;
                case "TOPIC": Raise(new TopicEvent(ChannelName(message[0]), NullIfEmpty(message[1]), source.Name, IsNew: true), time); break;
                case "MODE" when Rules.IsChannel(message[0]):
                    var changes = ModeChange.ParseChannel(message[1], message.Parameters.Skip(2), Rules);
                    Raise(new ChannelModeChangedEvent(ChannelName(message[0]), message.Source, changes, []), time);
                    break;
            }
        }
        finally
        {
            _inHistory = false;
        }
    }

    private static UserInfo InfoFrom(IrcSource source) => new(source.Name, source.User, source.Host);

    /// <summary>
    /// ZNC's buffextras module keeps events as sentences. Turns one back into the line it was,
    /// or returns null when it can't, as with a ZNC in another language.
    /// </summary>
    private static IrcMessage? FromBufferExtras(string channel, string text)
    {
        var match = BufferExtra().Match(text);
        if (!match.Success)
        {
            return null;
        }

        var rest = match.Groups["rest"].Value;
        var (command, parameters) = match.Groups["what"].Value switch
        {
            " joined" => ("JOIN", (string[])[channel]),
            " parted: " => ("PART", [channel, rest]),
            " quit: " => ("QUIT", [rest]),
            " is now known as " => ("NICK", [rest]),
            " set mode: " => ("MODE", [channel, .. rest.Split(' ', StringSplitOptions.RemoveEmptyEntries)]),
            " changed the topic to: " => ("TOPIC", [channel, rest]),
            _ => ("KICK", [channel, match.Groups["who"].Value, rest]),
        };
        return IrcMessage.Make(new IrcMessage("X").Tags, IrcSource.Parse(match.Groups["source"].Value), command, [.. parameters]);
    }

    [GeneratedRegex(@"^(?<source>\S+)(?<what> joined$| parted: | quit: | is now known as | set mode: | changed the topic to: | kicked (?<who>\S+) with reason: )(?<rest>.*)$", RegexOptions.Singleline | RegexOptions.CultureInvariant | RegexOptions.ExplicitCapture)]
    private static partial Regex BufferExtra();
}
