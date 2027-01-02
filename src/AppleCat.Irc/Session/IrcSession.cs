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
using System.Text;
using AppleCat.Irc.Protocol;
using AppleCat.Irc.Text;

namespace AppleCat.Irc.Session;

/// <summary>
/// One connection's conversation with a server, as a state machine. A line goes in; what to
/// send and what happened come out. It does no I/O and has no threads, so it can be tested
/// without either. Only one thread may use it at a time.
/// </summary>
internal sealed partial class IrcSession
{
    private const string History = "chathistory";
    private const string ZncHistory = "znc.in/playback";
    private static readonly TimeSpan OldAge = TimeSpan.FromMinutes(10);

    private readonly SessionOptions _options;
    private readonly List<SessionEffect> _effects = [];
    private readonly NameMap<Channel> _channels = new(CaseMapping.Rfc1459);
    private readonly NameMap<User> _users = new(CaseMapping.Rfc1459);
    private readonly Dictionary<string, WhoisBuilder> _whois = new(StringComparer.Ordinal);
    private readonly List<string> _motd = [];
    private string? _serverPassword;
    private string? _user;
    private string? _host;

    // The server's time, and ours when it was that. Ours can be wrong, and be put right.
    private (DateTimeOffset Time, long At, bool IsSure)? _serverTime;

    /// <summary>
    /// The newest time in lines about other people, once the bouncer has played what we missed. They are by
    /// the clock of the network's server, and only the bouncer's answers to PING are by its own.
    /// </summary>
    private DateTimeOffset? _newestThere;
    private bool _isPastFirstPlayback;

    public IrcSession(SessionOptions options)
    {
        _options = options;
        _details = options.Login;
        if (options is { Login: { } login, KnownLoginMethod: { } known })
        {
            Learn(login.Account, known);
        }

        _serverPassword = options.ServerPassword;
        _unwanted = options.UnwantedCapabilities;
        Nick = options.Nick;
        _wantedNick = options.Nick;
    }

    public string Nick { get; private set; }

    public ServerRules Rules { get; private set; } = ServerRules.Default;

    public bool IsSecure => _options.IsSecure;

    public bool IsRegistered { get; private set; }

    public bool IsReady { get; private set; }

    public bool IsKeptConnected { get; private set; }

    /// <summary>
    /// What time it is for lines that say none, and for our own. By the server's clock as soon as
    /// that is known for sure, as lines by two clocks would be out of order.
    /// </summary>
    public DateTimeOffset Now => _serverTime is { IsSure: true } ? ServerTime : OurNow;

    private DateTimeOffset OurNow => _options.Clock.GetUtcNow();

    /// <summary>Takes passwords that were only just made, in place of those in the options. Call it before <see cref="Start"/>.</summary>
    public void Use(FreshSecrets secrets)
    {
        _serverPassword = secrets.ServerPassword ?? _serverPassword;
        if (secrets.AccountPassword is { } password)
        {
            _details = new LoginDetails
            {
                Account = _options.Login?.Account ?? Nick,
                Password = password,
                Device = _options.Login?.Device,
                Method = _options.Login?.Method,
                IsOptional = _options.Login?.IsOptional ?? false,
            };
        }
    }

    /// <summary>What to send as soon as the connection opens.</summary>
    public ImmutableArray<SessionEffect> Start()
    {
        SendNow("CAP", "LS", "302");
        if (_serverPassword is { Length: > 0 } && !_options.IsPrivate)
        {
            _heldSince = _options.Clock.GetTimestamp();
        }
        else
        {
            Introduce();
        }

        return Take();
    }

    /// <summary>Handles a line from the server.</summary>
    public ImmutableArray<SessionEffect> Receive(IrcMessage message)
    {
        Heard();
        if (!Batch(message))
        {
            HandleSafely(message, default);
        }

        return Take();
    }

    /// <summary>Looks after anything that depends on time passing. Call it every few seconds.</summary>
    public ImmutableArray<SessionEffect> Tick()
    {
        ReleaseStuckBatches();
        GiveUpOnUnconfirmedSends();
        GiveUpOnQuestions();
        GiveUpOnLogin();
        GiveUpOnNicks();
        GiveUpOnNetworks();
        PollIfDue();
        AskAboutFriendsIfDue();
        SyncMetadataIfDue();
        TellTypingIfDue();
        LetGoOfRegistering();
        return Take();
    }

    /// <summary>Goes on without the end of the greeting, for servers that never send it.</summary>
    public ImmutableArray<SessionEffect> StopWaitingForGreeting()
    {
        BecomeReady(Now);
        return Take();
    }

    /// <summary>The connection is gone. Says what became of messages on their way.</summary>
    /// <param name="isWanted">We closed it ourselves.</param>
    public ImmutableArray<SessionEffect> ConnectionLost(bool isWanted = false)
    {
        FailAllSends("The connection was lost.", isWanted);
        AnswerLogin("DISCONNECTED", "The connection was lost.");
        AnswerNetworks("DISCONNECTED", "The connection was lost.");
        while (_questions.Count > 0)
        {
            _effects.Add(new AnswerEffect(_questions.Dequeue().Id, [], IsEnd: false, "DISCONNECTED", "The connection was lost."));
        }

        return Take();
    }

    public ChannelSnapshot? Snapshot(string channel) => _channels.TryGet(channel, out var found) ? Snapshot(found) : null;

    public ImmutableArray<string> ChannelNames => [.. _channels.Values.Select(c => c.Name)];

    private ImmutableArray<SessionEffect> Take()
    {
        var effects = _effects.ToImmutableArray();
        _effects.Clear();
        return effects;
    }

    /// <summary>What came along with the line that is being handled.</summary>
    private ImmutableDictionary<string, string> _tags = IrcMessage.NoTags;

    private void Raise(IrcEvent happened, DateTimeOffset time, bool isHistory = false)
    {
        happened = happened with { Time = time, IsHistory = isHistory || _inHistory, IsAside = _isAside, Tags = _tags };
        if (_gathering is not null)
        {
            _gathering.Add(happened);
        }
        else
        {
            _effects.Add(new RaiseEffect(happened));
        }
    }

    private void Send(SendPriority priority, string command, params IEnumerable<string> parameters) =>
        _effects.Add(new SendEffect(new IrcMessage(command, parameters), priority));

    private void SendNow(string command, params IEnumerable<string> parameters) =>
        Send(SendPriority.Immediate, command, parameters);

    private Encoding Encoding => Rules.IsUtf8Only ? Text.TextEncodings.Utf8 : _options.Encoding;

    private bool IsMe(string nick) => Rules.CaseMapping.Equals(nick, Nick);

    private bool Same(string a, string b) => Rules.CaseMapping.Equals(a, b);

    /// <summary>Where and when a line was sent, beyond what it says itself.</summary>
    private readonly record struct Context(string? Label, bool InHistory, bool InNetsplit, string? Place, bool InNetjoin);

    private void Handle(IrcMessage message, Context context)
    {
        var time = TimeOf(message);
        if (IsBouncer && !context.InHistory)
        {
            LearnNetworkTime(message, time);
        }

        if (context.InHistory)
        {
            Replay(message, context, time);
            return;
        }

        if (message.Command.Length == 3 && message.Command.All(char.IsAsciiDigit))
        {
            HandleNumeric(message, message.Command, context, time);
            return;
        }

        var source = message.Source ?? new IrcSource("");
        switch (message.Command.ToUpperInvariant())
        {
            case "PING": SendNow("PONG", message.Last); break;
            case "CAP": Capabilities(message, time); break;
            case "AUTHENTICATE": Authenticate(message[0], time); break;
            case "PRIVMSG": Said(message, source, MessageKind.Message, context, time); break;
            case "NOTICE": Said(message, source, MessageKind.Notice, context, time); break;
            case "ACK": Acknowledged(LabelOf(message, context), time); break;
            case "JOIN": Joined(message, source, context.InNetjoin, time); break;
            case "PART": Parted(message[0], source, message[1], time); break;
            case "KICK": Kicked(message, time); break;
            case "QUIT": Quit(source, message[0], context.InNetsplit, time); break;
            case "NICK": ChangedNick(source, message[0], time); break;
            case "MODE": ChangedMode(message, time); break;
            case "TOPIC": ChangedTopic(message, source, time); break;
            case "INVITE":
                Raise(new InvitedEvent(message[1], message[0], message.Source, IsMe(message[0])), time);
                break;
            case "ACCOUNT":
                Change(source, u => u.Account = NullIfStar(message[0]), null, time);
                if (IsMe(source.Name))
                {
                    SetOwnAccount(NullIfStar(message[0]), time);
                }

                break;
            case "AWAY": ChangedAway(source, message[0], time); break;
            case "CHGHOST":
                if (IsMe(source.Name))
                {
                    (_user, _host) = (message[0], message[1]);
                }

                Change(source, u => (u.Name, u.Host) = (message[0], message[1]), null, time);
                break;
            case "SETNAME": Change(source, u => u.RealName = message[0], null, time); break;
            case "FAIL" or "WARN" or "NOTE": StandardReply(message, context, time); break;
            case "ERROR":
                Raise(new ServerReplyEvent(ReplySeverity.Error, "ERROR", [], message.Last), time);
                break;
            case "PONG":
                if (message.Last == NetworksMark)
                {
                    AnswerNetworks();
                }
                else if (message.Last == PlaybackMark)
                {
                    (_isPlayed, _isPlaying) = (true, false);
                    Raise(new PlaybackEndedEvent(), time);
                    if (_options.ClearsPlayback)
                    {
                        ForgetPlayed();
                    }
                }

                break;
            case "TAGMSG": Tagged(message, source, context, time); break;
            case "REDACT": Redacted(message, context, time); break;
            case "MARKREAD" or "READ": ReadUpTo(message, time); break;
            case "RENAME": Renamed(message, time); break;
            case "BOUNCER": HandleBouncer(message, time); break;
            case "CLIENTCERT": HandlePinnedCertificate(message, time); break;
            case "METADATA": ToldMetadata(message[0], message[1], message.Parameters.Length > 3 ? message[3] : null, time); break;
            case "REGISTER" or "VERIFY": Registered(message, time); break;
            case "PERSISTENCE":
                var kept = message[2].Equals("ON", StringComparison.OrdinalIgnoreCase);
                if (message[0].Equals("STATUS", StringComparison.OrdinalIgnoreCase))
                {
                    IsKeptConnected = kept;
                }

                Raise(new AlwaysOnEvent(message[1].ToUpperInvariant(), kept), time);
                break;
            case "CHATHISTORY" when message[0].Equals("TARGETS", StringComparison.OrdinalIgnoreCase):
                if (_gathering is not null && DateTimeOffset.TryParse(message[2], CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var last))
                {
                    Raise(new ConversationFoundEvent(message[1]), last);
                }

                break;
            default:
                ImmutableArray<string> about = message.Parameters.IsEmpty ? [] : message.Parameters[..^1];
                Raise(
                    new ServerReplyEvent(ReplySeverity.Info, message.Command.ToUpperInvariant(), about, message.Last) { Source = message.Source, Parameters = message.Parameters },
                    time);
                break;
        }
    }

    private DateTimeOffset TimeOf(IrcMessage message)
    {
        var isPresent = message.Command.Equals("PING", StringComparison.OrdinalIgnoreCase) || message.Command.Equals("PONG", StringComparison.OrdinalIgnoreCase);
        if (!message.Tags.TryGetValue("time", out var text)
            || !DateTimeOffset.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var time))
        {
            return Now;
        }

        // A line from far in the future would make all that follows look old. One from long before IRC is a mistake.
        var present = Now;
        if (time.Year is < 1980 or > 9000 || (!isPresent && time > present && time - present > TimeSpan.FromDays(1)))
        {
            return present;
        }

        if (isPresent)
        {
            // Never replayed, as even the greeting can be, so this is the server's present.
            _serverTime = (time, _options.Clock.GetTimestamp(), true);
        }
        else if (_serverTime is null || (_serverTime is { IsSure: false } && time > ServerTime))
        {
            _serverTime = (time, _options.Clock.GetTimestamp(), false);
        }

        return time;
    }

    /// <summary>The server's present. Until it tells, the newest time it gave, or our own.</summary>
    public DateTimeOffset ServerTime => _serverTime is { } known ? known.Time + _options.Clock.GetElapsedTime(known.At) : OurNow;

    /// <summary>Takes the server's present from a line that wasn't given to <see cref="Receive"/>.</summary>
    public void LearnTime(IrcMessage message) => TimeOf(message);

    private void LearnNetworkTime(IrcMessage message, DateTimeOffset time)
    {
        if (IsReady && message.Command.Equals("PONG", StringComparison.OrdinalIgnoreCase))
        {
            // It answers in turn, so all that it plays when we come is through.
            _isPastFirstPlayback = true;
        }
        else if (message.Source is { Host.Length: > 0 } who && !IsMe(who.Name) && !LineRedactor.IsKnownService(who.Name, who.Host)
            && message.Tags.ContainsKey("time") && !(time < _newestThere))
        {
            _newestThere = time;
        }
    }

    /// <summary>
    /// True for a line sent long before the server's present, replayed without saying so. Behind a bouncer
    /// the network's clock can be slow, which makes nothing old: only what is before others from there is.
    /// </summary>
    private bool IsOld(IrcMessage message, DateTimeOffset time) =>
        message.Tags.ContainsKey("time") && (_isPastFirstPlayback ? _newestThere : ServerTime) - time > OldAge;

    private static string? LabelOf(IrcMessage message, Context context) =>
        message.Tags.TryGetValue("label", out var label) ? label : context.Label;

    private static string? NullIfStar(string text) => text is "*" or "" ? null : text;

    private static string OneLine(string? text, string otherwise)
    {
        var line = string.Concat((text ?? "").Where(c => c is not ('\r' or '\n' or '\0'))).Trim();
        return line.Length > 0 ? line : otherwise;
    }

    private static string OneWord(string? text, string otherwise)
    {
        var word = string.Concat((text ?? "").Where(c => !char.IsWhiteSpace(c) && !char.IsControl(c) && c is not ('@' or '!'))).TrimStart(':');
        return word.Length > 0 ? word : otherwise;
    }

    // ---- Batches: lines the server groups together.

    private const int MostBatchedLines = 20_000;
    private const int MostOpenBatches = 200;
    private const int DeepestBatch = 10;
    private static readonly TimeSpan LongestBatch = TimeSpan.FromSeconds(30);

    /// <summary>How long a batch that never ended is still known, for lines of it that come late.</summary>
    private static readonly TimeSpan ForgetBatchAfter = TimeSpan.FromMinutes(5);
    private readonly Dictionary<string, OpenBatch> _batches = new(StringComparer.Ordinal);
    private int _batchedLines;
    private long _lastBatchOrder;

    /// <summary>A group of lines still arriving. Items are lines and inner batches, in order.</summary>
    private sealed class OpenBatch(IrcMessage opening, OpenBatch? parent, long startedAt, long order)
    {
        public IrcMessage Opening { get; } = opening;

        public string Type { get; } = opening[1];

        /// <summary>The conversation it belongs to, for the kinds that say.</summary>
        public string Place { get; } = opening[2];

        public OpenBatch? Parent { get; } = parent;

        public string? Label { get; } = opening.Tags.GetValueOrDefault("label");

        public long LastLineAt { get; set; } = startedAt;

        /// <summary>Counts up, since several can start at the same moment.</summary>
        public long Order { get; } = order;

        public List<object> Items { get; } = [];

        public OpenBatch Outermost => Parent?.Outermost ?? this;

        /// <summary>How many batches it is inside.</summary>
        public int Depth { get; } = parent is null ? 0 : parent.Depth + 1;

        /// <summary>It grew too big or took too long, so its lines are handled as they come.</summary>
        public bool IsReleased { get; set; }

        public bool IsLate { get; set; }

        public Context Context
        {
            get
            {
                var outer = Parent?.Context ?? default;
                return new Context(
                    Label ?? outer.Label,
                    outer.InHistory || Type is History or ZncHistory or Found,
                    outer.InNetsplit || Type == "netsplit",
                    outer.Place ?? (Type is History or ZncHistory && Place.Length > 0 ? Place : null),
                    outer.InNetjoin || Type == "netjoin");
            }
        }
    }

    /// <summary>Keeps a line that belongs to a batch. Returns false for one to handle now.</summary>
    private bool Batch(IrcMessage message)
    {
        var parent = message.Tags.TryGetValue("batch", out var reference) ? _batches.GetValueOrDefault(reference) : null;
        if (!message.Command.Equals("BATCH", StringComparison.OrdinalIgnoreCase))
        {
            if (parent is null)
            {
                return false;
            }

            if (parent.Outermost.IsReleased)
            {
                HandleSafely(message, parent.Context);
                return true;
            }

            Keep(parent, message);
            return true;
        }

        var name = message[0];
        if (name.StartsWith('+') && name.Length > 1)
        {
            if (parent?.Depth >= DeepestBatch)
            {
                // Nobody nests them this far. What comes in it counts as the one around it.
                if (_batches.Count >= MostOpenBatches && parent.Opening[0][1..] != reference)
                {
                    // Only another name for that one, which this takes the place of.
                    _batches.Remove(reference!);
                }

                if (_batches.Count < 2 * MostOpenBatches)
                {
                    _batches[name[1..]] = parent;
                }

                return true;
            }

            if (_batches.Remove(name[1..], out var same))
            {
                Release(same.Outermost, hasEnded: false);
            }

            while (_batches.Count >= MostOpenBatches)
            {
                var (oldest, open) = _batches.MinBy(b => b.Value.Order);
                Release(open.Outermost, hasEnded: false);
                _batches.Remove(oldest);
            }

            var batch = new OpenBatch(message, parent, _options.Clock.GetTimestamp(), ++_lastBatchOrder);
            batch.IsLate = parent is null && batch.Label is null && WasAskedEarlier(batch);
            _batches[name[1..]] = batch;
            if (parent is { Outermost.IsReleased: false })
            {
                Keep(parent, batch);
            }
        }
        else if (name.StartsWith('-') && _batches.Remove(name[1..], out var ended))
        {
            if (ended.Parent is null)
            {
                Release(ended, hasEnded: true);
            }
            else
            {
                ended.Outermost.LastLineAt = _options.Clock.GetTimestamp();
            }
        }

        return true;
    }

    private void Keep(OpenBatch batch, object item)
    {
        batch.Outermost.LastLineAt = _options.Clock.GetTimestamp();
        batch.Items.Add(item);
        _batchedLines += Weight(item);
        if (_batchedLines > MostBatchedLines)
        {
            foreach (var open in _batches.Values.ToList())
            {
                Release(open.Outermost, hasEnded: false);
            }
        }
    }

    /// <summary>Counts a line, and a very long one as several, since what matters is how much is kept.</summary>
    private static int Weight(object item) =>
        item is IrcMessage message ? 1 + (LengthOf(message) / 512) : 1;

    private static int LengthOf(IrcMessage message) => message.Parameters.Sum(p => p.Length) + message.Tags.Sum(t => t.Value.Length);

    private void Release(OpenBatch batch, bool hasEnded)
    {
        if (batch.IsReleased)
        {
            return;
        }

        batch.IsReleased = true;
        if (AnswerIn(batch) is not { } answer)
        {
            HandleItems(batch);
            return;
        }

        if (!hasEnded || _batches.Values.Any(b => b.Outermost == batch))
        {
            Answer([], isEnd: false, "INCOMPLETE", "The answer stopped in the middle.");
            HandleItems(batch);
            return;
        }

        var question = _questions.Peek();
        var isEnd = !answer.Items.Any(i => i is not IrcMessage m || !IsExtra(m)) || answer.Opening.Tags.ContainsKey("draft/chathistory-end");
        var newest = NewestIn(answer);
        var gathered = _gathering = ImmutableArray.CreateBuilder<IrcEvent>();
        try
        {
            HandleItems(batch);
        }
        finally
        {
            _gathering = null;
        }

        // A refusal inside it has answered already, and then the next one isn't this batch's to answer.
        if (_questions.TryPeek(out var same) && ReferenceEquals(same, question))
        {
            Answer(gathered.ToImmutable(), isEnd, newest: newest);
        }
    }

    /// <summary>Something a server sent along with the history that was asked for, such as reactions from later. It doesn't count as part of it.</summary>
    private static bool IsExtra(IrcMessage message) => message.Tags.ContainsKey("draft/chathistory-context");

    private void HandleItems(OpenBatch batch)
    {
        if (batch.Type == Multiline)
        {
            _batchedLines -= batch.Items.Sum(Weight);
            if (Whole(batch) is { } whole)
            {
                HandleSafely(whole, batch.Context);
            }

            batch.Items.Clear();
            return;
        }

        foreach (var item in batch.Items)
        {
            _batchedLines -= Weight(item);
            if (item is OpenBatch inner)
            {
                HandleItems(inner);
            }
            else
            {
                HandleSafely((IrcMessage)item, batch.Context);
            }
        }

        batch.Items.Clear();
    }

    // One bad line in a batch mustn't take the others with it.
    private bool _isAside;

    private void HandleSafely(IrcMessage message, Context context)
    {
        try
        {
            _isAside = _gathering is not null && IsExtra(message);
            _tags = message.Tags;
            Handle(message, context);
        }
        catch (Exception e)
        {
            Raise(new LineSkippedEvent(message.Command, e.Message), Now);
        }
        finally
        {
            _isAside = false;
            _tags = IrcMessage.NoTags;
        }
    }

    private void ReleaseStuckBatches()
    {
        foreach (var batch in _batches.Values.Where(b => b.Parent is null && !b.IsReleased && _options.Clock.GetElapsedTime(b.LastLineAt) > LongestBatch).ToList())
        {
            Release(batch, hasEnded: false);
        }

        foreach (var (name, _) in _batches.Where(b => _options.Clock.GetElapsedTime(b.Value.Outermost.LastLineAt) > ForgetBatchAfter).ToList())
        {
            _batches.Remove(name);
        }
    }
}
