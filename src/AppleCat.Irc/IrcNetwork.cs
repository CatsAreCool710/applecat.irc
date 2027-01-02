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
using System.Net.Sockets;
using System.Security.Authentication;
using System.Text;
using System.Threading.Channels;
using AppleCat.Irc.Net;
using AppleCat.Irc.Protocol;
using AppleCat.Irc.Session;
using AppleCat.Irc.Text;

namespace AppleCat.Irc;

/// <summary>How many lines and bytes were received and sent.</summary>
public readonly record struct IrcTraffic(long LinesReceived, long BytesReceived, long LinesSent, long BytesSent);

/// <summary>
/// A network we want to be on. Connects, logs in, joins channels, and does it again whenever the
/// connection is lost, until told to stop.
/// </summary>
/// <remarks>
/// Every method can be called from any thread. Everything runs one thing at a time on the
/// network's own loop, and what happened comes out of <see cref="Events"/> in order.
/// </remarks>
public sealed class IrcNetwork : IAsyncDisposable
{
    private static readonly TimeSpan RegisterWithin = TimeSpan.FromSeconds(60);
    private static readonly TimeSpan GreetWithin = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan QuitWithin = TimeSpan.FromSeconds(3);

    /// <summary>How long the server may still say something after we couldn't write to it any more.</summary>
    private static readonly TimeSpan FarewellWithin = TimeSpan.FromSeconds(3);
    /// <summary>How long a server may talk without ever answering.</summary>
    private static readonly TimeSpan IgnoresUsWithin = TimeSpan.FromMinutes(5);
    private static readonly TimeSpan HurriedAnswerWithin = TimeSpan.FromSeconds(10);

    // An address can be gone for a moment only, and connections from it live on then.
    private static readonly TimeSpan AddressBackWithin = TimeSpan.FromSeconds(3);

    /// <summary>Whether this computer has an address. Tests give their own.</summary>
    internal Func<System.Net.IPAddress, bool> IsOwnAddress { get; set; } = TcpTransportFactory.IsOwn;

    // A connection over IPv6 broke because of this end, so it would again.
    private bool _prefersIPv4;

    /// <summary>How many tries failed one after the other.</summary>
    private int _failures;

    /// <summary>The next connection takes the place of one that was lost, so not all channels may be wanted.</summary>
    private bool _isReturning;
    private static readonly TimeSpan LoginWithin = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan TickEvery = TimeSpan.FromSeconds(5);

    /// <summary>How many events may wait to be read before the server has to wait too.</summary>
    private const int MostUnreadEvents = 50_000;

    /// <summary>The same for how much memory they take. Tests set less.</summary>
    internal long MostUnreadBytes { get; set; } = 64 * 1024 * 1024;

    /// <summary>How long the lines are that came since the last event, as they may be in the next one.</summary>
    private long _lengthSince;

    /// <summary>More channels than anyone is in, so that a server can't fill the memory with made-up ones.</summary>
    private const int MostWaitingForAccount = 1000;

    private readonly ISecurePromiseStore _promises;
    private readonly ITransportFactory _transports;
    private readonly TimeProvider _clock;
    private readonly Random _random;
    private readonly ReconnectDelay _delay;

    /// <summary>The server ended the last connection because we came back too often.</summary>
    private bool _cameTooOften;
    private readonly ConnectionTurns? _turns;
    private readonly Channel<Action> _inbox = Channel.CreateUnbounded<Action>(new UnboundedChannelOptions { SingleReader = true });
    private readonly UnreadEvents _events = new();
    private readonly ITimer _timer;
    private readonly Task _loop;
    private readonly List<ChannelToJoin> _wanted = [];
    private ImmutableArray<string> _joinedBefore = [];
    private readonly List<ChannelToJoin> _keys = [];

    /// <summary>Channels that we asked to leave, until the server says that we did.</summary>
    private readonly List<string> _leaving = [];

    /// <summary>Channels to join at the next chance, whatever the settings say about joining again.</summary>
    private readonly List<string> _askedFor = [];

    /// <summary>Who was away on the last connection that got us in.</summary>
    private AwayMemory? _awayBefore;

    /// <summary>Who we are to <see cref="ConnectionTurns"/>, which remembers it for longer than we may live.</summary>
    private readonly object _turn = new();
    private readonly List<TaskCompletionSource> _awaitingDisconnect = [];
    private readonly Dictionary<string, DateTimeOffset> _readUpTo = new(StringComparer.Ordinal);
    private NetworkSettings _settings;
    private Connection? _connection;
    private bool _isWanted;
    private int? _upgradePort;

    /// <summary>Which of the servers is next: 0 for the first.</summary>
    private int _serverIndex;

    // Servers that don't want us, or whose certificate isn't trusted, counted as in ServerIndex. Another one may let us in.
    private readonly HashSet<int> _refusedBy = [];
    private long _retrySetAt;
    private TimeSpan? _retryIn;
    private DateTimeOffset? _seenUpTo;
    private long _seenTicks;
    private long _ticksAhead;
    private long _sureTicksAhead;
    private long _linesReceived;
    private long _bytesReceived;
    private long _linesSent;
    private long _bytesSent;
    private ImmutableArray<string> _watchedFor = [];
    private bool _hasPlayed;
    private int _disposed;

    /// <summary>Why we are away, to say it again after a reconnect.</summary>
    private string? _away;
    private DateTimeOffset? _awayUntil;

    /// <summary>Makes a network. Nothing happens until <see cref="Connect"/>.</summary>
    public IrcNetwork(NetworkSettings settings, ISecurePromiseStore? promises = null, ConnectionTurns? turns = null, TimeProvider? clock = null)
        : this(settings, promises, new TcpTransportFactory(), clock ?? TimeProvider.System, Random.Shared, turns)
    {
    }

    internal IrcNetwork(
        NetworkSettings settings, ISecurePromiseStore? promises, ITransportFactory transports, TimeProvider clock, Random random,
        ConnectionTurns? turns = null)
    {
        ArgumentNullException.ThrowIfNull(settings);
        _settings = settings;
        _promises = promises ?? new MemorySecurePromiseStore();
        _transports = transports;
        _clock = clock;
        _random = random;
        _delay = new ReconnectDelay(random);
        _turns = turns;
        Nick = settings.Nick;
        _seenUpTo = settings.SeenUpTo;
        _seenTicks = settings.SeenUpTo?.UtcTicks ?? 0;
        _timer = clock.CreateTimer(_ => Post(static () => { }), null, Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
        _loop = Task.Run(RunAsync);
    }

    /// <summary>What happened, in order. Has one reader, and ends when the network is disposed.</summary>
    public ChannelReader<IrcEvent> Events => _events;

    /// <summary>Where the connection stands. Events may still be on their way that explain it.</summary>
    public ConnectionState State { get; private set; }

    /// <summary>Our nick, as the server last had it.</summary>
    public string Nick { get; private set; }

    /// <summary>
    /// This computer's address, as seen from the network that the latest connection went through.
    /// Null before there is one, and with a proxy. A router may give it another one outside.
    /// </summary>
    public System.Net.IPAddress? OwnAddress { get; private set; }

    /// <summary>The address of this computer that the latest connection was told to go out from, or null for any.</summary>
    public System.Net.IPAddress? LocalAddress { get; private set; }

    /// <summary>
    /// The time up to which nothing was missed, for <see cref="NetworkSettings.SeenUpTo"/> the next
    /// time. It stays behind while a bouncer still plays what it kept.
    /// </summary>
    public DateTimeOffset? SeenUpTo => Interlocked.Read(ref _seenTicks) is > 0 and var ticks ? new DateTimeOffset(ticks, TimeSpan.Zero) : null;

    /// <summary>What the server says about itself.</summary>
    public ServerRules Rules { get; private set; } = ServerRules.Default;

    /// <summary>
    /// What time it is for the server, which can be minutes from this computer's clock. Messages
    /// carry the server's time, so this is what to compare them with.
    /// </summary>
    /// <remarks>Until the server tells, it is a guess from what it sent.</remarks>
    public DateTimeOffset ServerTime => _clock.GetUtcNow() + TimeSpan.FromTicks(Interlocked.Read(ref _ticksAhead));

    /// <summary>
    /// The time for a line of the program's own that goes among those of the server: what
    /// <see cref="ServerTime"/> is once the server told it, and this computer's time before that.
    /// </summary>
    public DateTimeOffset Now => _clock.GetUtcNow() + TimeSpan.FromTicks(Interlocked.Read(ref _sureTicksAhead));

    /// <summary>Nobody reads the events, so nothing more is read from the server until someone does. For tests.</summary>
    internal bool IsHeldBack => Volatile.Read(ref _connection) is { IsHeldBack: true };

    /// <summary>It is BitlBee, where passwords are told to root. See <see cref="LineRedactor.Redact(string, string?, bool)"/>.</summary>
    public bool IsBitlBee => IrcSession.IsBitlBeeBy(Rules);

    /// <summary>What went over the connections of this network since it was made, without what encryption adds.</summary>
    public IrcTraffic Traffic => new(
        Interlocked.Read(ref _linesReceived), Interlocked.Read(ref _bytesReceived), Interlocked.Read(ref _linesSent), Interlocked.Read(ref _bytesSent));

    /// <summary>Report every line as a <see cref="RawLineEvent"/>, without passwords.</summary>
    public bool ReportsRawLines { get; set; }

    /// <summary>
    /// Which server is used now or tried next: 0 for the first, and then
    /// <see cref="NetworkSettings.OtherServers"/> from 1 on.
    /// </summary>
    public int ServerIndex => Volatile.Read(ref _serverIndex);

    /// <summary>
    /// The connection has no encryption though the network's first server does. Passwords in
    /// <see cref="NetworkSettings.CommandsOnConnect"/> aren't sent then. Don't send any by yourself either.
    /// </summary>
    public bool IsLessPrivate => _connection is { IsLessPrivate: true };

    /// <summary>Connects, and stays connected until <see cref="DisconnectAsync"/>.</summary>
    /// <param name="server">The server to begin with, counted as in <see cref="ServerIndex"/>, or null for the one that was used last.</param>
    public void Connect(int? server = null) => Post(() =>
    {
        if (_connection is { QuitAt: null } || Volatile.Read(ref _disposed) != 0)
        {
            return;
        }

        if (!_isWanted)
        {
            // A fresh start. After a lost connection, where we were matters more than the settings.
            _away = null;
            _wanted.Clear();
            _joinedBefore = [];
            _leaving.Clear();
            _askedFor.Clear();
            _wanted.AddRange(_settings.Channels);
            _chosenNick = null;
            _isReturning = false;
        }

        _failures = 0;
        _isWanted = true;
        _upgradePort = null;
        _refusedBy.Clear();
        if (server is { } wanted && wanted >= 0 && wanted <= _settings.OtherServers.Length)
        {
            _serverIndex = wanted;
        }

        _delay.Reset();
        if (_connection is { } leaving)
        {
            Close(leaving, DisconnectReason.Requested, "", willReopen: true);
            Raise(new DisconnectedEvent(DisconnectReason.Requested, "", null, null));
            _awaitingDisconnect.ForEach(w => w.TrySetResult());
            _awaitingDisconnect.Clear();
        }

        Open();
    });

    /// <summary>
    /// Leaves the network and stops trying to connect. Finishes when the connection is closed,
    /// which takes a few seconds at most.
    /// </summary>
    public Task DisconnectAsync(string message = "")
    {
        CheckLine(message);
        var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        if (!Post(() =>
        {
            _isWanted = false;
            _retryIn = null;
            if (_connection is null)
            {
                SetState(ConnectionState.Disconnected);
                done.TrySetResult();
                return;
            }

            _awaitingDisconnect.Add(done);
            if (!_connection.Session.IsRegistered)
            {
                Close(_connection, DisconnectReason.Requested, "");
            }
            else if (_connection.QuitAt is null)
            {
                TakeBackRead(_connection);
                TellRead(_connection, SendPriority.Immediate);
                Apply(_connection, _connection.Session.Cancelled(_connection.Queue.CancelMessages()));
                Enqueue(_connection, new IrcMessage("QUIT", message), SendPriority.Immediate, null);
                _connection.QuitAt = _clock.GetTimestamp();
                SetState(ConnectionState.Disconnecting);
            }
        }))
        {
            done.TrySetResult();
        }

        return done.Task;
    }

    /// <summary>
    /// Something changed, such as the computer waking up or finding another network: connects at
    /// once instead of waiting, or checks that the connection still works. After a server said that
    /// we come back too often, the wait goes on.
    /// </summary>
    public void CheckNow() => Post(() =>
    {
        if (_retryIn is not null)
        {
            if (_cameTooOften)
            {
                return;
            }

            _failures = 0;
            _delay.Reset();
            Open();
        }
        else if (_connection is { RegisteredAt: not null, QuitAt: null } connection)
        {
            TakeTime(connection);

            // Ask anew after waking, but keep the deadline if we are still waiting for that answer.
            if (!connection.IsHurried || connection.PingToken is null)
            {
                Ping(connection);
                connection.IsHurried = true;
            }

            if (connection is { AddressGoneAt: null, OwnAddress: { } own } && !IsOwnAddress(own))
            {
                connection.AddressGoneAt = _clock.GetTimestamp();
            }
        }
    });

    /// <summary>Asks how long the server takes to answer. A <see cref="LagEvent"/> tells, unless it doesn't answer at all.</summary>
    public void MeasureLag() => Post(() =>
    {
        // When a question is on its way already, its answer is as good.
        if (_connection is { RegisteredAt: not null, QuitAt: null, PingToken: null } connection)
        {
            Ping(connection);
        }
    });

    /// <summary>
    /// Uses other settings from the next connection on. Turning off reconnecting works at once,
    /// and so does a channel added to the list.
    /// </summary>
    public void UpdateSettings(NetworkSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);
        Post(() =>
        {
            if (!settings.Host.Equals(_settings.Host, StringComparison.OrdinalIgnoreCase) || !settings.OtherServers.SequenceEqual(_settings.OtherServers))
            {
                _upgradePort = null;
                _serverIndex = 0;
            }

            // A password or a certificate may be right now.
            _refusedBy.Clear();
            if (!settings.Nick.Equals(_settings.Nick, StringComparison.Ordinal))
            {
                _chosenNick = null;
            }

            var added = settings.Channels.Where(c => !_settings.Channels.Any(o => SameName(o.Name, c.Name))).ToList();

            // Not those that stayed the same: the channel can have told a newer key since.
            var rekeyed = settings.Channels.Where(c => _settings.Channels.Any(o => SameName(o.Name, c.Name) && o.Key != c.Key)).ToList();
            var isElsewhere = !HostsOf(settings).Intersect(HostsOf(_settings), StringComparer.OrdinalIgnoreCase).Any();
            _settings = settings;
            if (isElsewhere)
            {
                // Where we were, and the keys for getting in there, are nothing for another network.
                _wanted.Clear();
                _joinedBefore = [];
                _keys.Clear();
                _leaving.Clear();
                _askedFor.Clear();
                _readUpTo.Clear();
                _awayBefore = null;
                _isReturning = false;
                added = [.. settings.Channels];
            }
            else
            {
                rekeyed.ForEach(c => Rekey(c.Name, c.Key));
            }

            foreach (var channel in added)
            {
                _joinedBefore = _joinedBefore.Remove(channel.Name, Rules.CaseMapping);
                Want(channel);
            }

            _connection?.Session.DoWithout(settings.UnwantedCapabilities);
            if (_connection is { QuitAt: null } connection && IsStillFor(connection))
            {
                connection.Unwanted.RemoveAll(c => added.Exists(a => SameName(a.Name, c)));
                if (connection.HasJoined && !connection.Session.IsBouncer)
                {
                    Join(connection, added.Where(c => connection.Session.Snapshot(c.Name) is null && !connection.Asked.Any(a => SameName(a, c.Name))));
                }
            }

            if (_retryIn is not null && !settings.ReconnectsAutomatically)
            {
                _isWanted = false;
                _retryIn = null;
                SetState(ConnectionState.Disconnected);
            }
        });
    }

    /// <summary>
    /// Sends text, in as many messages as it takes, and returns their numbers. Each is reported by
    /// a <see cref="MessageQueuedEvent"/>, and then by a <see cref="MessageEvent"/> or a
    /// <see cref="SendFailedEvent"/> with the same number.
    /// </summary>
    public Task<ImmutableArray<long>> SayAsync(
        string target, string text, MessageKind kind = MessageKind.Message, string? replyTo = null) =>
        WithConnection(connection =>
        {
            var (ids, effects) = connection.Session.Say(target, text, kind, replyTo);
            Apply(connection, effects);
            return ids;
        });

    /// <summary>
    /// Logs in to an account on this connection, such as when that failed while connecting.
    /// A refusal comes as a <see cref="LoginFailedEvent"/> too. Throws
    /// <see cref="RequestFailedException"/> when it didn't work, with the code UNSUPPORTED on
    /// servers without such logins.
    /// </summary>
    public async Task LogInAsync(LoginDetails details) => _ = await RequestAsync(s => s.LogIn(details)).ConfigureAwait(false);

    /// <summary>
    /// Asks ZNC which networks it has. Only for connections to ZNC. Their identifiers are their
    /// names, and "server" among the attributes is what the server calls itself, not its address.
    /// </summary>
    public Task<ImmutableArray<BouncerNetwork>> ListZncNetworksAsync() => ListZncNetworksAsync(needsAnswer: false);

    /// <summary>When checking a removal, require a complete table or an explicit answer that there are no networks.</summary>
    public async Task<ImmutableArray<BouncerNetwork>> ListZncNetworksAsync(bool needsAnswer) =>
        [.. (await RequestAsync(s => s.ListZncNetworks(needsAnswer)).ConfigureAwait(false)).Events.OfType<BouncerNetworkEvent>().Select(e => e.Network)];

    /// <summary>
    /// Asks soju how its networks are doing. Unlike what it tells by itself, this has the ones that
    /// are turned off, with the state "disabled". Their identifiers here are their names.
    /// </summary>
    public async Task<ImmutableArray<BouncerNetwork>> ListSojuStatusAsync() =>
        [.. (await RequestAsync(s => s.ListSojuStatus()).ConfigureAwait(false)).Events.OfType<BouncerNetworkEvent>().Select(e => e.Network)];

    /// <summary>The server that the connection is to, or that was last tried.</summary>
    public string Server { get; private set; } = "";

    /// <summary>Joins a channel, now and after every reconnect.</summary>
    public Task JoinAsync(string channel, string? key = null)
    {
        var message = key is null ? new IrcMessage("JOIN", channel) : new IrcMessage("JOIN", channel, key);
        CheckLine(message.ToLine());
        return WithConnection(connection =>
        {
            CheckLength(connection, message);
            if (key is not null)
            {
                KeepKey(channel, key);
            }

            AskedToJoin(connection, channel);
            Enqueue(connection, message, SendPriority.User, null);
            return true;
        });
    }

    /// <summary>Joins several channels together, as many as the server takes at a time.</summary>
    public Task JoinAsync(IReadOnlyList<ChannelToJoin> channels)
    {
        ArgumentNullException.ThrowIfNull(channels);
        var wanted = channels.ToArray();
        return WithConnection(connection =>
        {
            foreach (var channel in wanted.Where(c => c.Key is not null))
            {
                KeepKey(channel.Name, channel.Key);
            }

            Join(connection, wanted, SendPriority.User);
            return true;
        });
    }

    /// <summary>Leaves a channel.</summary>
    public Task PartAsync(string channel, string reason = "") =>
        SendAsync(reason.Length == 0 ? new IrcMessage("PART", channel) : new IrcMessage("PART", channel, reason));

    /// <summary>Doesn't join a channel again after the next reconnect. For leaving one while there is no connection.</summary>
    public void Forget(string channel) => Post(() =>
    {
        StopWanting(channel);
        DropRetry(_connection, channel);
        if (_connection is { } connection && connection.Asked.Exists(c => SameName(c, channel))
            && !connection.Unwanted.Exists(c => SameName(c, channel)) && connection.Session.Snapshot(channel) is null)
        {
            connection.Unwanted.Add(channel);
        }
    });

    /// <summary>
    /// The same after joining it failed. Unlike <see cref="Forget"/>, it is still tried once more when that can
    /// help, as after logging in.
    /// </summary>
    public void DontJoinAgain(string channel) => Post(() =>
    {
        if (KeyOf(channel) is null && _wanted.Find(c => SameName(c.Name, channel))?.Key is { } key)
        {
            KeepKey(channel, key);
        }

        StopWanting(channel);
    });

    /// <summary>
    /// Joins a channel with the others at the next connection, also one that was left or forgotten since it
    /// was in the settings. The opposite of <see cref="Forget"/>, for while there is no connection.
    /// </summary>
    /// <param name="channel">The channel, with its key if it has one.</param>
    /// <param name="isAskedFor">The user wants to go there now, so it is joined also when <see cref="NetworkSettings.Rejoins"/> leaves it out.</param>
    public void JoinAgain(ChannelToJoin channel, bool isAskedFor = false)
    {
        ArgumentNullException.ThrowIfNull(channel);
        Post(() =>
        {
            _leaving.RemoveAll(c => SameName(c, channel.Name));
            _connection?.Unwanted.RemoveAll(c => SameName(c, channel.Name));
            _joinedBefore = _joinedBefore.Remove(channel.Name, Rules.CaseMapping);
            Want(channel);
            if (isAskedFor && !_askedFor.Exists(c => SameName(c, channel.Name)))
            {
                _askedFor.Add(channel.Name);
            }
        });
    }

    private void StopWanting(string channel)
    {
        _wanted.RemoveAll(c => SameName(c.Name, channel));
        _askedFor.RemoveAll(c => SameName(c, channel));
        _joinedBefore = _joinedBefore.Remove(channel, Rules.CaseMapping);
    }

    /// <summary>Stops repeating the away message on reconnect, now or at the given time. A new AWAY starts afresh.</summary>
    public void StopRestoringAway(DateTimeOffset? at = null) => Post(() =>
    {
        _awayUntil = at;
        if (at is null)
        {
            _away = null;
        }
    });

    private string? AwayOnReconnect()
    {
        if (_awayUntil is { } until && until <= _clock.GetUtcNow())
        {
            _away = null;
        }

        return _away;
    }

    /// <summary>Changes our nick. It is also the one to get back whenever it was taken.</summary>
    public Task ChangeNickAsync(string nick) => WithConnection(connection =>
    {
        Apply(connection, connection.Session.ChangeNick(nick));
        return true;
    });

    /// <summary>Sends any other command. Use <see cref="SayAsync"/> for messages, which this doesn't follow up.</summary>
    public Task SendAsync(IrcMessage message)
    {
        ArgumentNullException.ThrowIfNull(message);

        // Finds anything that can't be sent now, where the caller can see it.
        _ = message.ToLine();
        if (message.Command.Equals("NICK", StringComparison.OrdinalIgnoreCase) && message[0].Length > 0)
        {
            return ChangeNickAsync(message[0]);
        }

        return WithConnection(connection =>
        {
            CheckLength(connection, message);
            switch (message.Command.ToUpperInvariant())
            {
                case "PART":
                    // If the connection breaks before the server answers, we aren't to come back there.
                    var left = message[0].Split(',');
                    _leaving.AddRange(left);
                    Array.ForEach(left, c => DropRetry(connection, c));
                    break;
                case "JOIN":
                    AskedToJoin(connection, message[0]);
                    break;
            }

            if (message.Command.Equals("AWAY", StringComparison.OrdinalIgnoreCase))
            {
                _away = message[0].Length > 0 ? message[0] : null;
                _awayUntil = null;
                connection.Session.SentAway(_away is not null);
            }

            Enqueue(connection, message, SendPriority.User, null);
            return true;
        });
    }

    /// <summary>
    /// Gets part of a conversation's history from the server or bouncer. Throws
    /// <see cref="RequestFailedException"/> when it can't be had.
    /// </summary>
    public async Task<HistoryPage> GetHistoryAsync(
        string conversation, HistoryRange range = HistoryRange.Latest, HistoryPoint? point = null, int limit = 100)
    {
        var hasId = point?.MessageId is not null && Rules.HistoryPoints.Contains("msgid");
        if (hasId || point is null || (point.MessageId is null && range != HistoryRange.Before))
        {
            try
            {
                var answer = await RequestAsync(s => s.AskHistory(conversation, range, point, limit)).ConfigureAwait(false);
                if (!hasId || !answer.Events.IsEmpty || answer.Newest is not null)
                {
                    var found = new HistoryPage(answer.Events, answer.IsEnd) { Newest = answer.Newest };
                    return hasId || point is null || range != HistoryRange.After ? found : await GoOnAsync(conversation, point, limit, found).ConfigureAwait(false);
                }
            }
            catch (RequestFailedException e) when (hasId && e.Code is not ("DISCONNECTED" or "TIMEOUT" or "UNSUPPORTED"))
            {
                // Some servers say so when they have forgotten that message.
            }
        }

        // Either there is no more, or the server has forgotten that message and doesn't say so.
        // Asking by time tells which. That goes back a little too far, so leave out what is known.
        if (range == HistoryRange.Before)
        {
            return await GetHistoryBeforeAsync(conversation, point!, limit).ConfigureAwait(false);
        }

        var later = await RequestAsync(s => s.AskHistory(conversation, range, point! with { MessageId = null }, limit)).ConfigureAwait(false);
        var isForward = range is HistoryRange.After or HistoryRange.Latest;
        var news = later.Events.RemoveAll(e => (isForward && e.Time < point!.Time) || IsAt(e, point!));
        var page = new HistoryPage(news, later.IsEnd) { Newest = later.Newest };
        return range == HistoryRange.After ? await GoOnAsync(conversation, point!, limit, page).ConfigureAwait(false)
            : page with { IsEnd = page.IsEnd || page.Events.IsEmpty };
    }

    /// <summary>
    /// Asking a little too far back can give only what is known already, such as when one second
    /// alone fills a page. Asking the same again would never get past it, so this asks from later.
    /// </summary>
    private async Task<HistoryPage> GoOnAsync(string conversation, HistoryPoint point, int limit, HistoryPage page)
    {
        var nextSecond = point.Time.AddTicks(TimeSpan.TicksPerSecond - (point.Time.Ticks % TimeSpan.TicksPerSecond)).AddMilliseconds(-1);
        foreach (var time in new[] { point.Time, nextSecond })
        {
            if (page.IsEnd || page.Newest?.Time > point.Time)
            {
                return page;
            }

            var from = new HistoryPoint(time) { IsExact = true };
            var more = await RequestAsync(s => s.AskHistory(conversation, HistoryRange.After, from, limit)).ConfigureAwait(false);
            page = new HistoryPage([.. page.Events, .. more.Events.Where(e => e.Time > point.Time)], more.IsEnd) { Newest = more.Newest ?? page.Newest };
        }

        return page with { IsEnd = page.IsEnd || !(page.Newest?.Time > point.Time) };
    }

    private static bool IsAt(IrcEvent happened, HistoryPoint point) =>
        point.MessageId is { } id && happened is MessageEvent message && message.MessageId == id;

    private async Task<HistoryPage> GetHistoryBeforeAsync(string conversation, HistoryPoint point, int limit)
    {
        // Some servers keep only whole seconds. Then what came earlier within this one seems to have
        // come at the same time, and asking for what is before it would lose that.
        var isWholeSecond = point.Time.Ticks % TimeSpan.TicksPerSecond == 0;
        ImmutableArray<IrcEvent> Earlier(AnswerEffect answer)
        {
            var events = answer.Events;
            for (var i = events.Length - 1; i >= 0; i--)
            {
                if (IsAt(events[i], point))
                {
                    return events[..i];
                }
            }

            return events.RemoveAll(e => e.Time > point.Time || (e.Time == point.Time && !isWholeSecond));
        }

        var nextSecond = new HistoryPoint(
            new DateTimeOffset(point.Time.Ticks - (point.Time.Ticks % TimeSpan.TicksPerSecond), point.Time.Offset).AddSeconds(1));
        var answer = await RequestAsync(s => s.AskHistory(conversation, HistoryRange.Before, nextSecond, limit)).ConfigureAwait(false);
        var page = Earlier(answer);
        if (!answer.IsEnd && !page.Any(e => e.Time < point.Time))
        {
            // That second alone filled the page.
            answer = await RequestAsync(s => s.AskHistory(conversation, HistoryRange.Before, new HistoryPoint(point.Time), limit)).ConfigureAwait(false);
            page = [.. Earlier(answer).Where(e => e.Time < point.Time), .. page];
        }

        // Where nothing is older, asking again from there would give the same for ever.
        return new HistoryPage(page, answer.IsEnd || !page.Any(e => e.Time < point.Time)) { Newest = answer.Newest };
    }

    /// <summary>Lists the conversations that have messages between two times: private ones we may not know of, and channels.</summary>
    public async Task<ImmutableArray<ConversationInfo>> GetConversationsAsync(DateTimeOffset from, DateTimeOffset to, int limit = 100)
    {
        var answer = await RequestAsync(s => s.AskConversations(from, to, limit)).ConfigureAwait(false);
        return [.. answer.Events.OfType<ConversationFoundEvent>().Select(c => new ConversationInfo(c.Conversation, c.Time))];
    }

    /// <summary>Searches the history a bouncer keeps.</summary>
    public async Task<ImmutableArray<MessageEvent>> SearchAsync(string text, string? conversation = null, string? from = null, int limit = 100)
    {
        var answer = await RequestAsync(s => s.AskSearch(text, conversation, from, limit)).ConfigureAwait(false);
        return [.. answer.Events.OfType<MessageEvent>()];
    }

    /// <summary>
    /// Adds a network to soju, and gives its identifier. The attributes are those of its
    /// bouncer-networks extension, of which "host" is needed. Throws
    /// <see cref="RequestFailedException"/> with soju's reason when it won't.
    /// </summary>
    public async Task<string> AddBouncerNetworkAsync(IReadOnlyDictionary<string, string> attributes)
    {
        ArgumentNullException.ThrowIfNull(attributes);
        var answer = await RequestAsync(s => s.AskBouncer("ADDNETWORK", null, attributes)).ConfigureAwait(false);
        return ((BouncerDoneEvent)answer.Events[0]).NetworkId;
    }

    /// <summary>Changes some attributes of one of soju's networks. An empty value takes the attribute away.</summary>
    public Task ChangeBouncerNetworkAsync(string networkId, IReadOnlyDictionary<string, string> attributes)
    {
        ArgumentNullException.ThrowIfNull(attributes);
        return RequestAsync(s => s.AskBouncer("CHANGENETWORK", networkId, attributes));
    }

    /// <summary>Removes one of soju's networks, with everything soju keeps of it.</summary>
    public Task RemoveBouncerNetworkAsync(string networkId) => RequestAsync(s => s.AskBouncer("DELNETWORK", networkId, null));

    /// <summary>
    /// Has soju take this connection's client certificate as a login from now on, under a name for
    /// this device. Needs a connection with one, logged in with a password. Throws
    /// <see cref="RequestFailedException"/> with NOCERT when there is none.
    /// </summary>
    public Task PinCertificateAsync(string name) => RequestAsync(s => s.AskCertificates("CREATE", name));

    /// <summary>Has soju no longer take a certificate as a login: one of its list, or this connection's.</summary>
    public Task UnpinCertificateAsync(string? fingerprint = null) => RequestAsync(s => s.AskCertificates("DELETE", fingerprint));

    /// <summary>Lists the certificates that soju takes as a login to this account.</summary>
    public async Task<ImmutableArray<PinnedCertificate>> ListPinnedCertificatesAsync() =>
        [.. (await RequestAsync(s => s.AskCertificates("LIST", null)).ConfigureAwait(false)).Events.OfType<PinnedCertificateEvent>().Select(e => e.Certificate)];

    /// <summary>
    /// Leaves a channel here while the bouncer stays in it and keeps what is said there. Joining
    /// it again brings that back. Throws <see cref="RequestFailedException"/> without a bouncer.
    /// </summary>
    public Task DetachAsync(string channel) => WithConnection(connection =>
    {
        Apply(connection, connection.Session.Detach(channel));
        return true;
    });

    /// <summary>
    /// Asks ZNC's playback module again for what was said since a time, or for all it has, in one
    /// conversation or, with *, in all. Throws <see cref="RequestFailedException"/> without it.
    /// </summary>
    public Task PlayAgainAsync(string conversation, DateTimeOffset? since = null) => WithConnection(connection =>
    {
        Apply(connection, connection.Session.PlayAgain(conversation, since));
        return true;
    });

    /// <summary>Has ZNC's playback module forget one conversation or, with *, all of them.</summary>
    public Task ForgetPlaybackAsync(string conversation) => WithConnection(connection =>
    {
        Apply(connection, connection.Session.ForgetPlayback(conversation));
        return true;
    });

    /// <summary>
    /// Asks the server for capabilities (CAP REQ), or with a minus before the name to stop using
    /// one, which then stays off for this connection. Each is asked for alone. A
    /// <see cref="CapabilitiesChangedEvent"/> tells what is in use after each answer, and what was
    /// refused. Throws an <see cref="ArgumentException"/>, and asks for nothing, when a name can't
    /// be asked for: sts is only ever told by the server.
    /// </summary>
    public Task RequestCapabilitiesAsync(params IReadOnlyList<string> names) => WithConnection(connection =>
    {
        Apply(connection, connection.Session.RequestCapabilities(names));
        return true;
    });

    /// <summary>
    /// Changes a fact the server keeps about a channel or person, or about us with *. Null takes it
    /// away. Throws <see cref="RequestFailedException"/> where the server can't.
    /// </summary>
    public Task SetMetadataAsync(string target, string key, string? value) => WithConnection(connection =>
    {
        Apply(connection, connection.Session.SetMetadata(target, key, value));
        return true;
    });

    /// <summary>
    /// Sends a file to where the server keeps them, and gives the link to it. It goes the same way
    /// as the connection, through its proxy too. Throws <see cref="RequestFailedException"/> with
    /// the reason when that fails: UNTRUSTED_HOST when it wants the password somewhere that isn't
    /// clearly the server's own, see <see cref="NetworkSettings.TrustedUploadHosts"/>. At the server's own
    /// host, a certificate other than the accepted ones is refused, as <see cref="RequestFailedException.Certificate"/> tells.
    /// </summary>
    public async Task<Uri> UploadAsync(Stream content, string name, string type, CancellationToken cancellation = default)
    {
        ArgumentNullException.ThrowIfNull(content);
        var (place, settings, isSecure) = await WithConnection(connection => (
            connection.Session.Rules.FileHost ?? throw new RequestFailedException("UNSUPPORTED", "The server doesn't take files."),
            UploadSettings(connection), connection.Session.IsSecure)).ConfigureAwait(false);
        return await FileUpload.SendAsync(place, settings, isSecure, content, name, type, cancellation).ConfigureAwait(false);
    }

    /// <summary>The login that this connection has by now, and the hosts and certificates that are trusted by now.</summary>
    private NetworkSettings UploadSettings(Connection connection) => connection.Settings with
    {
        Login = connection.Session.IsLoginOver ? null : connection.Session.ProvenLogin ?? connection.Settings.Login,
        AcceptedCertificates = IsSameNetwork(connection) ? _settings.AcceptedCertificates : connection.Settings.AcceptedCertificates,
        TrustedUploadHosts = IsSameNetwork(connection) ? _settings.TrustedUploadHosts
            : [.. connection.Settings.TrustedUploadHosts.Intersect(_settings.TrustedUploadHosts, StringComparer.OrdinalIgnoreCase)],
    };

    /// <summary>
    /// Who is away here, or was as the connection ended, for <see cref="NetworkSettings.AwayBefore"/>
    /// when the program starts again. Null when nothing is known of anyone.
    /// </summary>
    public Task<AwayMemory?> WhoIsAwayAsync() => Ask(() => _connection is { RegisteredAt: not null } connection ? connection.Session.WhoIsAway() : _awayBefore);

    /// <summary>
    /// Asks how far a private chat was read on our other devices, which a
    /// <see cref="ReadMarkerEvent"/> then says. Servers tell it for channels by themselves.
    /// Does nothing where the server can't.
    /// </summary>
    public Task AskReadMarkerAsync(string conversation) => WithConnection(connection =>
    {
        if (connection.Session.ReadCommand is { } command)
        {
            Enqueue(connection, new IrcMessage(command, conversation), SendPriority.Background, null);
        }

        return true;
    });

    /// <summary>
    /// Says how far a conversation was read, for our other devices. Only the newest goes out, every
    /// few seconds, or once connected again. Does nothing where the server can't.
    /// </summary>
    public void MarkRead(string conversation, DateTimeOffset upTo)
    {
        CheckLine(conversation);
        if (!IrcSession.IsTarget(conversation))
        {
            return;
        }

        Post(() =>
        {
            if (!_readUpTo.TryGetValue(conversation, out var before) || before < upTo)
            {
                _readUpTo[conversation] = upTo;
            }
        });
    }

    private void TellRead(Connection connection, SendPriority priority)
    {
        if (connection.Session.IsReady && _readUpTo.Count > 0)
        {
            if (connection.Session.ReadCommand is { } command)
            {
                // We may have heard how the server compares names only after reading the lines.
                foreach (var names in _readUpTo.GroupBy(r => r.Key, connection.Session.Rules.CaseMapping))
                {
                    var (conversation, upTo) = names.MaxBy(r => r.Value);
                    var time = "timestamp=" + upTo.UtcDateTime.ToString("yyyy-MM-ddTHH:mm:ss.fff'Z'", CultureInfo.InvariantCulture);
                    var message = new IrcMessage(command, conversation, time);
                    Enqueue(connection, message, priority, null);
                    connection.ReadOnTheWay.Add((message, conversation, upTo));
                }
            }

            _readUpTo.Clear();
        }
    }

    /// <summary>What still waits its turn there is to be said again, here or on the next connection.</summary>
    private void TakeBackRead(Connection connection)
    {
        foreach (var (_, conversation, upTo) in connection.ReadOnTheWay)
        {
            if (!_readUpTo.TryGetValue(conversation, out var newer) || newer < upTo)
            {
                _readUpTo[conversation] = upTo;
            }
        }

        connection.ReadOnTheWay.Clear();
    }

    /// <summary>
    /// Says that the user is typing. Call it whenever the text changes: it goes out only as often
    /// as it should, and only where the server passes it on.
    /// </summary>
    public Task SetTypingAsync(string target, TypingState state) => WithConnection(connection =>
    {
        // Held back, it would come after what they typed.
        if (!connection.Queue.IsBusy)
        {
            Apply(connection, connection.Session.Type(target, state));
        }

        return true;
    });

    /// <summary>
    /// Sends a tag of the user's own program, such as "example.org/seen", to a person or channel without
    /// saying anything. Others get it as a <see cref="ClientTagEvent"/>.
    /// </summary>
    public Task SendTagAsync(string target, string name, string value) => WithConnection(connection =>
    {
        Apply(connection, connection.Session.Tag(target, name, value));
        return true;
    });

    /// <summary>Reacts to a message, or takes the reaction back.</summary>
    public Task ReactAsync(string conversation, string messageId, string reaction, bool isAdded = true) => WithConnection(connection =>
    {
        Apply(connection, connection.Session.React(conversation, messageId, reaction, isAdded));
        return true;
    });

    /// <summary>Asks for a message to be deleted. People whose programs already have it may still see it.</summary>
    public Task RedactAsync(string conversation, string messageId, string reason = "") =>
        SendAsync(reason.Length == 0 ? new IrcMessage("REDACT", conversation, messageId) : new IrcMessage("REDACT", conversation, messageId, reason));

    /// <summary>The most nicks that can be watched at once.</summary>
    public const int MostWatched = 1000;

    /// <summary>
    /// Sets whose coming and going to report, now and after every reconnect. Only the first
    /// <see cref="MostWatched"/> distinct nicks count. A nick we want back takes the first place.
    /// </summary>
    public void WatchFor(IEnumerable<string> nicks)
    {
        ImmutableArray<string> all = [.. nicks.Where(IrcSession.IsTarget)];
        Post(() =>
        {
            _watchedFor = all;
            if (_connection is { RegisteredAt: not null } connection)
            {
                Apply(connection, connection.Session.WatchFor(all));
            }
        });
    }

    /// <summary>Takes back messages still waiting their turn, after a paste that was a mistake.</summary>
    public Task<int> CancelQueuedMessagesAsync() => WithConnection(connection =>
    {
        var cancelled = connection.Queue.CancelMessages();
        Apply(connection, connection.Session.Cancelled(cancelled));
        return cancelled.Count;
    });

    /// <summary>A channel we are in, as it is now, or null.</summary>
    public Task<ChannelSnapshot?> GetChannelAsync(string channel) => Ask(() => _connection?.Session.Snapshot(channel));

    /// <summary>Drops the connection at once and stops. Call <see cref="DisconnectAsync"/> first to say goodbye.</summary>
    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) == 0)
        {
            _inbox.Writer.TryWrite(() =>
            {
                _isWanted = false;
                _retryIn = null;
                if (_connection is { } connection)
                {
                    Close(connection, DisconnectReason.Requested, "");
                }

                _inbox.Writer.TryComplete();
            });
        }

        await _loop.ConfigureAwait(false);
    }

    // ---- The loop.

    private async Task RunAsync()
    {
        await foreach (var action in _inbox.Reader.ReadAllAsync().ConfigureAwait(false))
        {
            try
            {
                action();
                CheckDeadlines();
                Pump();
            }
            catch (Exception e)
            {
                StartOver(e);
            }

            SetTimer();
        }

        await _timer.DisposeAsync().ConfigureAwait(false);
        _events.End();
    }

    /// <summary>A mistake of ours. A new connection gives everything a clean start.</summary>
    private void StartOver(Exception mistake)
    {
        if (_connection is { } connection)
        {
            try
            {
                Close(connection, DisconnectReason.InternalError, mistake.ToString());
                return;
            }
            catch (Exception)
            {
                // Not even that works.
                _connection = null;
                connection.Dispose();
            }
        }

        _isWanted = false;
        _retryIn = null;
        Raise(new DisconnectedEvent(DisconnectReason.InternalError, mistake.ToString(), null, null));
        SetState(ConnectionState.Disconnected);
    }

    private bool Post(Action action) => _inbox.Writer.TryWrite(action);

    private Task<T> Ask<T>(Func<T> question)
    {
        var answer = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
        if (!Post(() =>
        {
            try
            {
                answer.TrySetResult(question());
            }
            catch (Exception e)
            {
                answer.TrySetException(e);
            }
        }))
        {
            answer.TrySetException(new ObjectDisposedException(nameof(IrcNetwork)));
        }

        return answer.Task;
    }

    private async Task<AnswerEffect> RequestAsync(Func<IrcSession, (long Id, ImmutableArray<SessionEffect> Effects)> ask)
    {
        var waiting = await WithConnection(connection =>
        {
            var (id, effects) = ask(connection.Session);
            var answer = new TaskCompletionSource<AnswerEffect>(TaskCreationOptions.RunContinuationsAsynchronously);
            connection.Requests[id] = answer;
            Apply(connection, effects);
            return answer;
        }).ConfigureAwait(false);
        return await waiting.Task.ConfigureAwait(false);
    }

    private Task<T> WithConnection<T>(Func<Connection, T> action) => Ask(() =>
        _connection is { QuitAt: null, RegisteredAt: not null } connection ? action(connection) : throw new NotConnectedException());

    private void Raise(IrcEvent happened)
    {
        _events.Add(happened.Time == default ? happened with { Time = Now } : happened, happened is RawLineEvent raw ? raw.Line.Length : _lengthSince);
        _lengthSince = happened is RawLineEvent ? _lengthSince : 0;
    }

    private void SetState(ConnectionState state)
    {
        if (State != state)
        {
            State = state;
            Raise(new ConnectionStateEvent(state));
        }

        if (state == ConnectionState.Disconnected)
        {
            _awaitingDisconnect.ForEach(w => w.TrySetResult());
            _awaitingDisconnect.Clear();
        }
    }

    // ---- Time.

    private bool IsPast(long since, TimeSpan limit) => _clock.GetElapsedTime(since) >= limit;

    /// <summary>Everything that can fall due, and what to do about it. The first that has is dealt with.</summary>
    private void CheckDeadlines()
    {
        if (_retryIn is { } wait && IsPast(_retrySetAt, wait))
        {
            Open();
        }

        if (_connection is not { IsOpen: true } connection)
        {
            return;
        }

        TakeTime(connection);
        if (connection.QuitAt is { } quitAt)
        {
            if (IsPast(quitAt, QuitWithin))
            {
                Close(connection, DisconnectReason.Requested, "");
            }

            return;
        }

        if (connection.BrokenAt is { } brokenAt && IsPast(brokenAt, FarewellWithin))
        {
            Close(connection, DisconnectReason.Lost, connection.Breakage);
            return;
        }

        if (connection.RegisteredAt is not { } registeredAt)
        {
            if (IsPast(connection.OpenedAt, RegisterWithin))
            {
                Close(connection, DisconnectReason.TimedOut, "");
            }
            else if (IsPast(connection.LastTickAt, TickEvery))
            {
                connection.LastTickAt = _clock.GetTimestamp();
                Apply(connection, connection.Session.TickWhileConnecting());
            }

            return;
        }

        if (connection.AddressGoneAt is { } goneAt && IsPast(goneAt, AddressBackWithin))
        {
            connection.AddressGoneAt = null;
            if (connection.LastHeardAt <= goneAt && connection.OwnAddress is { } own && !IsOwnAddress(own))
            {
                // Nothing can arrive any more, so there is nothing to wait for.
                Close(connection, DisconnectReason.Lost, "");
                if (_retryIn is not null && !_cameTooOften)
                {
                    _delay.Reset();
                    Open();
                }

                return;
            }
        }

        if (!connection.Session.IsReady && IsPast(registeredAt, GreetWithin))
        {
            Apply(connection, connection.Session.StopWaitingForGreeting());
        }

        if (IsPast(connection.LastTickAt, TickEvery))
        {
            connection.LastTickAt = _clock.GetTimestamp();
            Apply(connection, connection.Session.Tick());
            TellRead(connection, SendPriority.Background);
        }

        if (connection.ArrivesSince is { } arrivesSince && IsPast(arrivesSince, _settings.ArrivalDelay))
        {
            Begin(connection);
        }

        if (connection.HoldsJoinsSince is { } heldSince && IsPast(heldSince, LoginWithin))
        {
            JoinWanted(connection);
        }

        var limit = connection.IsHurried && HurriedAnswerWithin < _settings.PingTimeout ? HurriedAnswerWithin : _settings.PingTimeout;
        var pingedAt = connection.PingedAt ?? registeredAt;
        if (connection.PingToken is null)
        {
            if (IsPast(pingedAt, _settings.PingEvery))
            {
                Ping(connection);
            }
        }
        else if (IsPast(pingedAt, limit) && (IsPast(connection.LastHeardAt, limit) || IsPast(pingedAt, IgnoresUsWithin)) && !connection.IsHeldBack)
        {
            Close(connection, DisconnectReason.TimedOut, "");
        }
    }

    private void SetTimer()
    {
        TimeSpan? next = null;
        void Due(long since, TimeSpan limit)
        {
            var left = limit - _clock.GetElapsedTime(since);
            if (next is null || left < next)
            {
                next = left;
            }
        }

        if (_retryIn is { } wait)
        {
            Due(_retrySetAt, wait);
        }

        if (_connection is { IsOpen: true } connection)
        {
            if (connection.QuitAt is { } quitAt)
            {
                Due(quitAt, QuitWithin);
            }
            else if (connection.BrokenAt is { } brokenAt)
            {
                Due(brokenAt, FarewellWithin);
            }
            else if (connection.RegisteredAt is null)
            {
                Due(connection.OpenedAt, RegisterWithin);
                Due(connection.LastTickAt, TickEvery);
            }
            else
            {
                Due(connection.LastTickAt, TickEvery);
                if (connection.AddressGoneAt is { } goneAt)
                {
                    Due(goneAt, AddressBackWithin);
                }

                if (connection.ArrivesSince is { } since)
                {
                    Due(since, _settings.ArrivalDelay);
                }
            }

            if (_sendWait is { } sendWait && (next is null || sendWait < next))
            {
                next = sendWait;
            }
        }

        // Timers can be a little early, so aim a little late.
        _timer.Change(
            next is { } due ? (due > TimeSpan.Zero ? due : TimeSpan.Zero) + TimeSpan.FromMilliseconds(5) : Timeout.InfiniteTimeSpan,
            Timeout.InfiniteTimeSpan);
    }

    private void Ping(Connection connection)
    {
        connection.PingedAt = _clock.GetTimestamp();
        connection.PingToken = connection.PingedAt.Value.ToString(CultureInfo.InvariantCulture);
        Enqueue(connection, new IrcMessage("PING", connection.PingToken), SendPriority.Immediate, null);
    }

    // ---- Opening and closing.

    private void Open()
    {
        _retryIn = null;
        var settings = _settings;
        var isLessPrivate = false;
        var hasOwnPassword = false;
        if (_serverIndex > 0 && _serverIndex <= settings.OtherServers.Length)
        {
            var server = settings.OtherServers[_serverIndex - 1];
            isLessPrivate = settings.UseTls && !server.UseTls;
            hasOwnPassword = server.Password is not null;
            settings = settings with
            {
                Host = server.Host,
                Port = server.Port,
                UseTls = server.UseTls,
                ServerPassword = server.Password ?? (isLessPrivate ? null : settings.ServerPassword),
                AddressKind = server.AddressKind ?? settings.AddressKind,
                LocalAddress = server.LocalAddress ?? settings.LocalAddress,
            };
        }

        // The nick the user took since is the one to come back with.
        if (_chosenNick is { } chosen && !chosen.Equals(settings.Nick, StringComparison.Ordinal))
        {
            settings = settings with { Nick = chosen, OtherNicks = [settings.Nick, .. settings.OtherNicks] };
        }

        var promise = _promises.Find(settings.Host);
        if (promise is not null && promise.ExpiresAt <= _clock.GetUtcNow())
        {
            _promises.Keep(settings.Host, null);
            promise = null;
        }

        var useTls = settings.UseTls || promise is not null || _upgradePort is not null;
        var session = new IrcSession(new SessionOptions
        {
            Nick = settings.Nick,
            OtherNicks = settings.OtherNicks,
            UserName = settings.UserName,
            RealName = settings.RealName,
            ServerPassword = settings.Bouncer is not { } bouncer ? settings.ServerPassword : isLessPrivate && !useTls ? null : bouncer.ServerPassword,
            Login = settings.Bouncer is { } sameBouncer ? sameBouncer.Login : settings.Login,
            KnownLoginMethod = settings.KnownLoginMethod,
            Bouncer = settings.Bouncer?.Kind ?? BouncerKind.None,
            BouncerNetworkId = settings.Bouncer?.NetworkId,
            BouncerUserName = settings.Bouncer?.UserName,
            IsSecure = useTls,
            IsPrivate = useTls || (settings.Proxy is null && IsThisComputer(settings.Host)),
            CtcpReply = question => _settings.CtcpReply?.Invoke(question),
            MayAnswer = source => _settings.MayAnswer?.Invoke(source) != false,
            SplitMarks = () => _settings.SplitMarks,
            MostToAskAbout = () => _settings.MostToAskAbout,
            MostAccountsToAsk = () => _settings.MostAccountsToAsk,
            CheckFriendsEvery = () => _settings.CheckFriendsEvery,
            AskAboutFriendsEvery = () => _settings.AskAboutFriendsEvery,
            Cipher = settings.Cipher,
            MetadataKeys = settings.MetadataKeys,
            UnwantedCapabilities = settings.UnwantedCapabilities,
            WantsCapability = settings.WantsCapability,
            ClearsPlayback = settings.ClearsPlayback,
            AwayReason = AwayOnReconnect,
            AwayBefore = _awayBefore ?? _settings.AwayBefore,
            Encoding = settings.SendEncoding,
            Clock = _clock,
            Random = _random,
        });
        var port = _upgradePort ?? (settings.UseTls ? settings.Port : promise?.Port ?? settings.Port);
        var connection = _connection = new Connection(session, new SendQueue(_clock) { Pace = settings.Pace }, _clock.GetTimestamp())
        {
            Host = settings.Host,
            Port = port,
            Settings = settings,
            ChannelsAtOpen = [.. _wanted],
            IsLessPrivate = isLessPrivate && !useTls,
            KeepsServerPassword = isLessPrivate || hasOwnPassword,
        };
        Server = settings.Host;
        SetState(ConnectionState.Connecting);
        var options = new TransportOptions(
            settings.Host,
            port,
            useTls,
            settings.Proxy,
            settings.ClientCertificate,
            settings.AcceptedCertificates,
            MustBeVouchedFor: promise is not null || _upgradePort is not null)
        {
            AddressKind = _prefersIPv4 && settings is { FallsBackToIPv4: true, AddressKind: AddressKind.Any or AddressKind.PreferIPv6 } ? AddressKind.PreferIPv4 : settings.AddressKind,
            LocalAddress = settings.LocalAddress,

            // The other kind of address needs time too.
            PreferredWithin = settings.ConnectTimeout / 2 < TransportOptions.LongestPreferred ? settings.ConnectTimeout / 2 : TransportOptions.LongestPreferred,
        };
        var wait = _turns is null || IsThisComputer(settings.Host) ? TimeSpan.Zero : _turns.Take(settings.Host, _turn, _clock.GetUtcNow());
        _ = OpenAsync(connection, options, wait, connection.Cancellation.Token);
    }

    private async Task OpenAsync(Connection connection, TransportOptions options, TimeSpan wait, CancellationToken cancellation)
    {
        ITransport? transport = null;
        FreshSecrets? fresh = null;
        try
        {
            using var limit = new CancellationTokenSource(wait + connection.Settings.ConnectTimeout, _clock);
            using var either = CancellationTokenSource.CreateLinkedTokenSource(limit.Token, cancellation);
            try
            {
                if (wait > TimeSpan.Zero)
                {
                    await Task.Delay(wait, _clock, either.Token).ConfigureAwait(false);
                }

                if (connection.Settings is { Bouncer: null, FreshSecrets: { } ask })
                {
                    fresh = await Task.Run(() => ask(either.Token), either.Token).WaitAsync(either.Token).ConfigureAwait(false);
                }

                // Looking up an address can block, and must not hold up the loop.
                transport = await Task.Run(() => _transports.ConnectAsync(options, either.Token), either.Token).ConfigureAwait(false);
            }
            catch (Exception e)
            {
                var (reason, detail) = limit.IsCancellationRequested ? (DisconnectReason.TimedOut, "") : (ReasonFor(e), e.Message);
                (e as CertificateRefusedException)?.CameFrom(options.Host, options.Port);
                Post(() => Close(connection, reason, detail, e as CertificateRefusedException));
                return;
            }

            var isVouchedFor = transport.IsVouchedFor;
            var own = transport.OwnAddress;
            Post(() =>
            {
                if (connection != _connection)
                {
                    return;
                }

                OwnAddress = connection.OwnAddress = own;
                LocalAddress = options.LocalAddress;
                if (fresh is not null)
                {
                    connection.Session.Use(connection.KeepsServerPassword ? new FreshSecrets { AccountPassword = fresh.AccountPassword } : fresh);
                }

                Opened(connection, isVouchedFor);
            });
            var writing = WriteAsync(connection, transport, cancellation);
            await ReadAsync(connection, transport, cancellation).ConfigureAwait(false);
            await writing.ConfigureAwait(false);
        }
        finally
        {
            if (transport is not null)
            {
                try
                {
                    await transport.DisposeAsync().ConfigureAwait(false);
                }
                catch (Exception e) when (e is IOException or SocketException or ObjectDisposedException)
                {
                    // It was broken already.
                }
            }
        }
    }

    internal static bool IsThisComputer(string host) =>
        host.Equals("localhost", StringComparison.OrdinalIgnoreCase)
        || (System.Net.IPAddress.TryParse(host, out var address) && System.Net.IPAddress.IsLoopback(address));

    private static DisconnectReason ReasonFor(Exception e) => e switch
    {
        CertificateRefusedException => DisconnectReason.CertificateRefused,
        ProxyException => DisconnectReason.ProxyFailed,
        AuthenticationException => DisconnectReason.EncryptionFailed,
        SignInNeededException => DisconnectReason.LoginFailed,
        _ => DisconnectReason.Unreachable,
    };

    private async Task ReadAsync(Connection connection, ITransport transport, CancellationToken cancellation)
    {
        var detail = "";
        try
        {
            while (await transport.ReadLineAsync(cancellation).ConfigureAwait(false) is { } line)
            {
                // A server that sends faster than we can keep up with has to wait, or our memory fills.
                await connection.Room.WaitAsync(cancellation).ConfigureAwait(false);
                while (_events.Count > MostUnreadEvents || _events.Size > MostUnreadBytes)
                {
                    connection.IsHeldBack = true;
                    await Task.Delay(50, cancellation).ConfigureAwait(false);
                }

                connection.IsHeldBack = false;
                Post(() =>
                {
                    connection.Room.Release();
                    Received(connection, line);
                });
            }
        }
        catch (Exception e)
        {
            // Whatever it was, nothing more can be read. Encryption can fail in ways of its own.
            detail = e.Message;
        }

        Post(() => Close(connection, DisconnectReason.Lost, detail));
    }

    private async Task WriteAsync(Connection connection, ITransport transport, CancellationToken cancellation)
    {
        try
        {
            await foreach (var line in connection.Outbox.Reader.ReadAllAsync(cancellation).ConfigureAwait(false))
            {
                await transport.WriteLineAsync(line.Bytes, cancellation).ConfigureAwait(false);
                Post(() => Written(connection, line));
            }
        }
        catch (OperationCanceledException)
        {
            // Closed.
        }
        catch (Exception e)
        {
            // The server may have said why it closed, so let the reader get that far first. But
            // nothing goes out any more, even if it goes on sending.
            Post(() => (connection.BrokenAt, connection.Breakage) = (_clock.GetTimestamp(), e.Message));
        }
    }

    private void Opened(Connection connection, bool isVouchedFor)
    {
        connection.IsOpen = true;
        connection.IsVouchedFor = isVouchedFor;
        connection.OpenedAt = connection.LastHeardAt = connection.LastTickAt = _clock.GetTimestamp();
        SetState(ConnectionState.LoggingIn);
        Apply(connection, connection.Session.Start());
    }

    private void Close(
        Connection connection, DisconnectReason reason, string detail,
        CertificateRefusedException? certificate = null, bool willReopen = false)
    {
        if (connection != _connection)
        {
            return;
        }

        if (connection.QuitAt is not null || !_isWanted)
        {
            reason = DisconnectReason.Requested;
        }
        else if (reason == DisconnectReason.Lost && connection.Farewell.Length > 0)
        {
            detail = connection.Farewell;
        }

        var leavesIPv6 = false;
        if (connection.OwnAddress is { AddressFamily: System.Net.Sockets.AddressFamily.InterNetworkV6 } own && !System.Net.IPAddress.IsLoopback(own)
            && (reason == DisconnectReason.TimedOut || (reason == DisconnectReason.Lost && !IsOwnAddress(own))))
        {
            leavesIPv6 = !_prefersIPv4 && connection.Settings is { FallsBackToIPv4: true, AddressKind: AddressKind.Any or AddressKind.PreferIPv6, LocalAddress: null };
            _prefersIPv4 = true;
        }

        Apply(connection, connection.Session.ConnectionLost(reason == DisconnectReason.Requested));
        TakeBackRead(connection);
        _awayBefore = connection.RegisteredAt is not null && IsSameNetwork(connection) ? connection.Session.WhoIsAway() : _awayBefore;
        if (connection.HasJoined && IsSameNetwork(connection))
        {
            _joinedBefore = [.. connection.Session.ChannelNames.Where(c => !_leaving.Exists(l => SameName(l, c)))];
        }

        _wanted.RemoveAll(c => _leaving.Any(l => SameName(l, c.Name)));
        _leaving.Clear();
        _connection = null;
        _sendWait = null;
        connection.Dispose();
        if (willReopen)
        {
            return;
        }

        if (connection.RegisteredAt is { } registeredAt)
        {
            _delay.Lasted(_clock.GetElapsedTime(registeredAt));
        }

        _failures = connection.RegisteredAt is null ? _failures + 1 : 0;
        _isReturning |= connection.HasJoined;

        // Promises run from the end of the connection, so being connected for long doesn't use them up.
        if (connection.IsVouchedFor && _promises.Find(connection.Host) is { } promise)
        {
            _promises.Keep(connection.Host, promise with { ExpiresAt = _clock.GetUtcNow() + promise.Duration });
        }

        var isRefused = reason is DisconnectReason.CertificateRefused or DisconnectReason.LoginFailed
            or DisconnectReason.ServerPasswordRefused or DisconnectReason.Banned or DisconnectReason.NoNickAccepted;
        var isFinal = reason == DisconnectReason.Requested;
        if (isRefused)
        {
            // What is missing before a server was even asked is missing for all of them.
            _refusedBy.Add(_serverIndex);
            isFinal = _refusedBy.Count > _settings.OtherServers.Length || (reason == DisconnectReason.LoginFailed && !connection.IsOpen);
        }

        if (reason != DisconnectReason.Requested && !_settings.OtherServers.IsEmpty && (isRefused || connection.RegisteredAt is null))
        {
            // It never let us in, so try the next one. The user may be the one to do that.
            do
            {
                _serverIndex = isFinal ? 0 : (_serverIndex + 1) % (_settings.OtherServers.Length + 1);
            }
            while (!isFinal && _refusedBy.Contains(_serverIndex));
            _upgradePort = null;
        }

        if (isFinal || !_settings.ReconnectsAutomatically || (_settings.ReconnectTries > 0 && _failures >= _settings.ReconnectTries))
        {
            _isWanted = false;
        }
        else
        {
            // Coming straight back to a server that says we come back too often makes it worse.
            var asked = ReconnectDelay.AskedFor(detail);
            _cameTooOften = asked is not null;
            var delay = _delay.Next(_settings.ReconnectDelay, _settings.LongestReconnectDelay, _cameTooOften);
            _retryIn = asked > delay ? asked : delay;
            _retrySetAt = _clock.GetTimestamp();
        }

        Raise(new DisconnectedEvent(reason, detail, _retryIn, certificate) { LeavesIPv6 = leavesIPv6 && _retryIn is not null });
        SetState(_retryIn is null ? ConnectionState.Disconnected : ConnectionState.WaitingToReconnect);
    }

    // ---- Lines.

    private void Received(Connection connection, byte[] bytes)
    {
        if (connection != _connection)
        {
            return;
        }

        connection.LastHeardAt = _clock.GetTimestamp();
        connection.Session.Heard();
        Interlocked.Increment(ref _linesReceived);

        // The end of the line was taken off already.
        Interlocked.Add(ref _bytesReceived, bytes.Length + 2);
        _lengthSince += bytes.Length;
        Hear(connection, TextEncodings.Decode(bytes, _settings.FallbackEncoding));
    }

    /// <summary>
    /// Takes a line as if the server had sent it, for trying out what happens then. What answers
    /// it goes to the server as usual. False when it isn't a line of IRC.
    /// </summary>
    public Task<bool> SimulateAsync(string line)
    {
        ArgumentNullException.ThrowIfNull(line);
        return WithConnection(connection =>
        {
            if (line.AsSpan().ContainsAny('\r', '\n', '\0') || !IrcMessage.TryParse(line, out _))
            {
                return false;
            }

            Hear(connection, line);
            return true;
        });
    }

    private void Hear(Connection connection, string line)
    {
        if (ReportsRawLines)
        {
            Raise(new RawLineEvent(LineRedactor.Redact(line, connection.Settings.LoginService, IrcSession.IsBitlBeeBy(connection.Session.Rules)), IsFromServer: true));
        }

        if (!IrcMessage.TryParse(line, out var message))
        {
            return;
        }

        if (connection.WaitsForChannels && message.Command.Equals("PONG", StringComparison.OrdinalIgnoreCase) && message.Last == ChannelsMark)
        {
            connection.Session.LearnTime(message);
            TakeTime(connection);
            connection.WaitsForChannels = false;
            if (connection.QuitAt is null)
            {
                JoinWanted(connection, afterPong: true);
            }

            return;
        }

        if (connection.PingToken is { } token && message.Command.Equals("PONG", StringComparison.OrdinalIgnoreCase) && message.Last == token)
        {
            connection.PingToken = null;
            connection.IsHurried = false;
            connection.Session.LearnTime(message);
            TakeTime(connection);
            Raise(new LagEvent(_clock.GetElapsedTime(connection.PingedAt!.Value)));
            return;
        }

        var effects = connection.Session.Receive(message);
        TakeTime(connection);
        Apply(connection, effects);
        if (connection == _connection)
        {
            Nick = connection.Session.Nick;
            Rules = connection.Session.Rules;
        }
    }

    private void Written(Connection connection, OutgoingLine line)
    {
        // The end of the last line is added where it is written.
        Interlocked.Add(ref _linesSent, line.Lines.Length);
        Interlocked.Add(ref _bytesSent, line.Bytes.Length + 2);
        if (ReportsRawLines)
        {
            foreach (var message in line.Lines)
            {
                Raise(new RawLineEvent(LineRedactor.Redact(message.ToLine(), connection.Settings.LoginService, IrcSession.IsBitlBeeBy(connection.Session.Rules)), IsFromServer: false));
            }
        }

        connection.Unsent -= line.Bytes.Length;
        connection.ReadOnTheWay.RemoveAll(r => ReferenceEquals(r.Message, line.Lines[0]));
        // Writes already on their way before QUIT still count.
        connection.HasWrittenQuit |= connection.QuitAt is not null && line.Lines is [{ Command: "QUIT" }];
        if (connection == _connection && !connection.HasWrittenQuit && line.SendId is { } id)
        {
            Apply(connection, connection.Session.Written(id));
        }
    }

    private static void Enqueue(Connection connection, IrcMessage message, SendPriority priority, long? sendId) =>
        Enqueue(connection, [message], priority, sendId);

    private static void Enqueue(Connection connection, ImmutableArray<IrcMessage> lines, SendPriority priority, long? sendId)
    {
        if (connection.QuitAt is not null)
        {
            return;
        }

        // Some encodings make the end of a line out of a symbol, and the rest would be a command of its own.
        var encoding = EncodingOf(connection);
        List<byte> bytes = [];
        foreach (var line in lines)
        {
            bytes.AddRange(bytes.Count > 0 ? "\r\n"u8 : []);
            var text = line.ToLine();
            if (text.StartsWith('@'))
            {
                var tags = text.IndexOf(' ', StringComparison.Ordinal) + 1;
                bytes.AddRange(TextEncodings.EncodeText(text[..tags], TextEncodings.Utf8));
                text = text[tags..];
            }

            bytes.AddRange(TextEncodings.EncodeText(text, encoding));
        }

        connection.Queue.Add(new OutgoingLine(lines, [.. bytes], sendId), priority);
    }

    private static void CheckLength(Connection connection, IrcMessage message)
    {
        if (connection.Session.IsTooLong(message))
        {
            throw new ArgumentException("That is too long for the server.", nameof(message));
        }
    }

    private static Encoding EncodingOf(Connection connection) =>
        connection.Session.Rules.IsUtf8Only ? TextEncodings.Utf8 : connection.Settings.SendEncoding;

    private const int MostUnsent = 256 * 1024;
    private TimeSpan? _sendWait;

    /// <summary>The nick that the user asked for and got.</summary>
    private string? _chosenNick;

    /// <summary>Hands the writer every line that may go now.</summary>
    private void Pump()
    {
        _sendWait = null;
        if (_connection is not { IsOpen: true } connection)
        {
            return;
        }

        // A bouncer paces what it passes on, better than we could from here.
        connection.Queue.Pace = connection.Session.NeedsNoPace ? SendPace.None : _settings.Pace;
        // What the server doesn't take waits in the queue, where it can still be taken back.
        while (connection.Unsent < MostUnsent && connection.Queue.Take(out _sendWait, immediateOnly: connection.QuitAt is not null) is { } line)
        {
            connection.Unsent += line.Bytes.Length;
            // Before it goes, since the answer can be here before we hear that it went.
            connection.Session.Leaving(line.Lines, line.SendId);
            connection.Outbox.Writer.TryWrite(line);
        }
    }

    // ---- What the session wants.

    private void Apply(Connection connection, ImmutableArray<SessionEffect> effects)
    {
        foreach (var effect in effects)
        {
            if (connection != _connection)
            {
                return;
            }

            switch (effect)
            {
                case SendEffect send:
                    try
                    {
                        Enqueue(connection, send.Lines, send.Priority, send.SendId);
                    }
                    catch (FormatException e) when (send.Priority != SendPriority.User)
                    {
                        // An answer to something odd the server said. No reason to lose the connection.
                        Raise(new LineSkippedEvent(send.Lines[0].Command, e.Message));
                    }

                    break;
                case AnswerEffect answer when connection.Requests.Remove(answer.Id, out var waiting):
                    if (answer.Code is { } code)
                    {
                        waiting.TrySetException(new RequestFailedException(code, answer.Detail));
                    }
                    else
                    {
                        waiting.TrySetResult(answer);
                    }

                    break;
                case RaiseEffect raise:
                    var happened = raise.Event;
                    if (happened is JoinedEvent { IsSelf: true, IsHistory: false } joined
                        && connection.Unwanted.RemoveAll(c => SameName(c, joined.Channel)) > 0)
                    {
                        happened = joined with { IsUnwanted = true };
                    }

                    TakeTime(connection);
                    Raise(happened);
                    Notice(connection, happened);
                    break;
                case StaySecureEffect promise when connection.IsVouchedFor:
                    _promises.Keep(connection.Host, promise.Duration <= TimeSpan.Zero ? null
                        : new SecurePromise(connection.Port, promise.Duration, _clock.GetUtcNow() + promise.Duration));
                    break;
                case UpgradeEffect when !_isWanted || connection.QuitAt is not null:
                    // The user has left. There is nothing to come back for.
                    Close(connection, DisconnectReason.Requested, "");
                    break;
                case UpgradeEffect upgrade:
                    // Never go back to an unencrypted connection because this one doesn't work.
                    _upgradePort = upgrade.Port;
                    Close(connection, DisconnectReason.Lost, "", willReopen: true);
                    Open();
                    break;
                case EndEffect end:
                    Close(connection, end.Reason switch
                    {
                        SessionEnd.LoginUnavailable => DisconnectReason.LoginUnavailable,
                        SessionEnd.ServerPasswordRefused => DisconnectReason.ServerPasswordRefused,
                        SessionEnd.Banned => DisconnectReason.Banned,
                        SessionEnd.NoNickAccepted => DisconnectReason.NoNickAccepted,
                        _ => DisconnectReason.LoginFailed,
                    }, end.Detail);
                    break;
            }
        }
    }

    private void TakeTime(Connection connection)
    {
        var ours = _clock.GetUtcNow();
        Interlocked.Exchange(ref _ticksAhead, (connection.Session.ServerTime - ours).Ticks);
        Interlocked.Exchange(ref _sureTicksAhead, (connection.Session.Now - ours).Ticks);
    }

    private void Notice(Connection connection, IrcEvent happened)
    {
        // Live lines can come before a bouncer has sent all we missed. If the connection breaks
        // in between, the rest must still be asked for, so they don't count until it is done.
        // Nor do our own that no echo confirmed: their time is by our clock, not the server's.
        if (happened is MessageEvent message && (!message.IsOwn || connection.Session.Has("echo-message"))
            && !(happened.Time <= connection.SeenUpTo))
        {
            // A line from the future would hide all that comes before its time.
            var present = connection.Session.ServerTime;
            connection.SeenUpTo = happened.Time < present ? happened.Time : present;
        }

        if (happened is NickChangedEvent { IsSelf: true, IsHistory: false } taken && taken.NewNick == connection.Session.GrantedNick)
        {
            _chosenNick = taken.NewNick;
        }

        connection.IsCaughtUp |= happened is PlaybackEndedEvent;
        if (connection.IsCaughtUp && connection.SeenUpTo is { } seen && !(seen <= _seenUpTo))
        {
            _seenUpTo = seen;
            Interlocked.Exchange(ref _seenTicks, seen.UtcTicks);
        }

        if (happened.IsHistory)
        {
            return;
        }

        if (connection.HoldsJoinsSince is not null && IsLetIn(connection, happened))
        {
            JoinWanted(connection);
        }

        switch (happened)
        {
            case RegisteredEvent:
                connection.RegisteredAt = connection.LastTickAt = _clock.GetTimestamp();
                _refusedBy.Clear();
                connection.Queue.StartCounting();
                SetState(ConnectionState.Connected);
                break;
            case ReadyEvent:
                Arrive(connection);
                break;
            case JoinedEvent { IsUnwanted: true } unwanted:
                Enqueue(connection, new IrcMessage("PART", unwanted.Channel), SendPriority.Automatic, null);
                break;
            case ChannelRenamedEvent or JoinedEvent or ChannelKeyChangedEvent or PartedEvent or KickedEvent when !IsSameNetwork(connection):
                // The settings are for another network by now, and this isn't about it.
                break;
            case ChannelRenamedEvent renamed:
                var key = _wanted.Find(c => SameName(c.Name, renamed.OldName))?.Key;
                _wanted.RemoveAll(c => SameName(c.Name, renamed.OldName));
                Want(new ChannelToJoin(renamed.NewName, key));
                break;
            case JoinedEvent { IsSelf: true } joined:
                _leaving.RemoveAll(c => SameName(c, joined.Channel));
                DropRetry(connection, joined.Channel);
                Want(new ChannelToJoin(joined.Channel, KeyOf(joined.Channel)));
                break;
            case ChannelKeyChangedEvent changed:
                Rekey(changed.Channel, changed.Key);
                break;
            case ChannelForwardedEvent forwarded:
                connection.Asked.RemoveAll(a => SameName(a, forwarded.Channel));
                if (connection.Unwanted.RemoveAll(c => SameName(c, forwarded.Channel)) > 0
                    && !_wanted.Exists(c => SameName(c.Name, forwarded.To)) && !connection.Asked.Exists(c => SameName(c, forwarded.To))
                    && !connection.Unwanted.Exists(c => SameName(c, forwarded.To)) && connection.Session.Snapshot(forwarded.To) is null)
                {
                    connection.Unwanted.Add(forwarded.To);
                }

                break;
            case ServerReplyEvent { Code: "442" or "403", Context: [var channel, ..] }:
                _leaving.RemoveAll(c => SameName(c, channel));
                break;
            case JoinFailedEvent failed:
                if (failed.Code == "403")
                {
                    _leaving.RemoveAll(c => SameName(c, failed.Channel));
                }

                var asked = connection.Asked.RemoveAll(a => SameName(a, failed.Channel)) > 0;
                var closed = connection.Unwanted.RemoveAll(c => SameName(c, failed.Channel)) > 0;
                if (asked && !closed && failed.Code == "477" && connection.NeedAccount.Count < MostWaitingForAccount
                    && !_leaving.Exists(c => SameName(c, failed.Channel)) && !connection.NeedAccount.Keys.Any(c => SameName(c, failed.Channel)))
                {
                    // It may be only that we aren't logged in yet.
                    connection.NeedAccount.TryAdd(failed.Channel, false);
                }

                break;
            case OwnAccountChangedEvent { Account: not null } when connection.NeedAccount.ContainsValue(false):
                var again = connection.NeedAccount.Where(c => !c.Value).Select(c => c.Key).ToList();
                again.ForEach(c => connection.NeedAccount[c] = true);

                // A key that was set for another server since is nothing for this one.
                Join(connection, again.Select(c => new ChannelToJoin(c, IsStillFor(connection) ? KeyOf(c) ?? _wanted.Find(w => SameName(w.Name, c))?.Key : null)));
                break;
            case PartedEvent { IsSelf: true } parted:
                DropRetry(connection, parted.Channel);
                _wanted.RemoveAll(c => SameName(c.Name, parted.Channel));
                _leaving.RemoveAll(c => SameName(c, parted.Channel));
                connection.Asked.RemoveAll(a => SameName(a, parted.Channel));
                break;
            case KickedEvent { IsSelf: true } kicked:
                _wanted.RemoveAll(c => SameName(c.Name, kicked.Channel));
                _leaving.RemoveAll(c => SameName(c, kicked.Channel));
                connection.Asked.RemoveAll(a => SameName(a, kicked.Channel));
                break;
            case ServerReplyEvent { Code: "ERROR" } error:
                connection.Farewell = error.Text;
                break;
        }
    }

    private bool SameName(string a, string b) => Rules.CaseMapping.Equals(a, b);

    /// <summary>Logging in is no reason any more to try this channel again.</summary>
    private void DropRetry(Connection? connection, string channel)
    {
        foreach (var name in connection?.NeedAccount.Keys.Where(c => SameName(c, channel)).ToList() ?? [])
        {
            connection!.NeedAccount.Remove(name);
        }
    }

    /// <summary>A channel has another key, or none, so joining with the one we had won't work.</summary>
    private void Rekey(string channel, string? key)
    {
        KeepKey(channel, key);

        var index = _wanted.FindIndex(c => SameName(c.Name, channel));
        if (index >= 0)
        {
            _wanted[index] = new ChannelToJoin(_wanted[index].Name, key);
        }
    }

    // By the server's own way of comparing names, which can be another one with each connection.
    private string? KeyOf(string channel) => _keys.Find(k => SameName(k.Name, channel))?.Key;

    private void KeepKey(string channel, string? key)
    {
        _keys.RemoveAll(k => SameName(k.Name, channel));
        if (key is not null)
        {
            _keys.Add(new ChannelToJoin(channel, key));
        }
    }

    private void Want(ChannelToJoin channel)
    {
        var index = _wanted.FindIndex(c => SameName(c.Name, channel.Name));
        if (index < 0)
        {
            _wanted.Add(channel);
        }
        else if (channel.Key is not null)
        {
            _wanted[index] = channel;
        }
    }

    private void Arrive(Connection connection)
    {
        Apply(connection, connection.Session.WatchFor(_watchedFor));
        connection.IsCaughtUp = !connection.Session.Has("znc.in/playback") || _settings.Playback == PlaybackRange.None;
        if (_settings.Playback != PlaybackRange.None)
        {
            Apply(connection, connection.Session.AskPlayback(_settings.Playback == PlaybackRange.Everything && !_hasPlayed ? null : _seenUpTo));
            _hasPlayed = true;
        }

        if (_settings.ArrivalDelay > TimeSpan.Zero)
        {
            connection.ArrivesSince = _clock.GetTimestamp();
        }
        else
        {
            Begin(connection);
        }
    }

    /// <summary>Sends the user's commands, and joins the channels.</summary>
    private void Begin(Connection connection)
    {
        connection.ArrivesSince = null;

        // Those it was opened with. Later ones can have a password in them that is meant for another
        // server, or for a connection with encryption.
        foreach (var line in connection.Settings.CommandsOnConnect)
        {
            if (connection.IsLessPrivate && LineRedactor.HasSecret(line, connection.Settings.LoginService, isBitlBee: true))
            {
                // Everyone on the way could read it, and the user chose encryption for this network.
                Raise(new LineSkippedEvent(line.Split(' ')[0], "it has a password in it, and this server has no encryption") { IsOurs = true });
                continue;
            }

            if (IrcMessage.TryParse(line, out var command))
            {
                try
                {
                    if (connection.Session.IsTooLong(command))
                    {
                        Raise(new LineSkippedEvent(command.Command, "it is too long for the server") { IsOurs = true });
                        continue;
                    }

                    Enqueue(connection, command, SendPriority.Automatic, null);
                }
                catch (FormatException e)
                {
                    // One that can't be sent mustn't keep us from connecting.
                    Raise(new LineSkippedEvent(command.Command, e.Message) { IsOurs = true });
                    continue;
                }

                if (connection.Session.Account is null && ServiceFor(command) is { } service)
                {
                    (connection.HoldsJoinsSince, connection.Service) = (_clock.GetTimestamp(), service);
                }
            }
        }

        TellRead(connection, SendPriority.Background);
        if (connection.HoldsJoinsSince is null)
        {
            JoinWanted(connection);
        }
    }

    /// <summary>The service that a command logs in with, or null when it does something else.</summary>
    private static string? ServiceFor(IrcMessage message)
    {
        static string Word(string text, int index) => text.Split(' ', StringSplitOptions.RemoveEmptyEntries).ElementAtOrDefault(index)?.ToUpperInvariant() ?? "";
        const string Services = "NICKSERV";
        var (service, text) = message.Command.ToUpperInvariant() switch
        {
            "PRIVMSG" or "SQUERY" => (message[0].Split('@')[0], message.Last),
            "AUTHSERV" => ("AUTHSERV", string.Join(' ', message.Parameters)),
            "NS" or "NICKSERV" => (Services, string.Join(' ', message.Parameters)),
            "IDENTIFY" => (Services, "IDENTIFY"),
            _ => ("", ""),
        };
        return Word(text, 0) is "IDENTIFY" or "LOGIN" or "AUTH" or "ID" ? service : null;
    }

    /// <summary>
    /// Being logged in can matter for getting into channels, and hides our address where the server
    /// does that. Not every service says it in a way programs know.
    /// </summary>
    private static bool IsLetIn(Connection connection, IrcEvent happened) => happened switch
    {
        OwnAccountChangedEvent { Account: not null } => true,
        OwnModeChangedEvent mode => mode.Changes.Any(c => c is { IsAdded: true, Mode: 'r' or 'R' }),

        // Most ask for the password first, which may only now come.
        MessageEvent { Kind: MessageKind.Notice, IsOwn: false } notice => notice.Sender.Name.Equals(connection.Service, StringComparison.OrdinalIgnoreCase)
            && !notice.Text.Contains("identify", StringComparison.OrdinalIgnoreCase) && !notice.Text.Contains("regist", StringComparison.OrdinalIgnoreCase),
        _ => false,
    };

    private const string ChannelsMark = "applecat-channels";

    private void JoinWanted(Connection connection, bool afterPong = false)
    {
        connection.HoldsJoinsSince = null;
        if (connection.Session.IsKeptConnected && !connection.Session.IsBouncer && !afterPong)
        {
            // The server sends its own JOIN lines after the greeting, before answering us.
            connection.WaitsForChannels = true;
            Enqueue(connection, new IrcMessage("PING", ChannelsMark), SendPriority.Immediate, null);
            return;
        }

        connection.HasJoined = true;

        // A bouncer is in our channels already.
        if (connection.Session.IsBouncer)
        {
            return;
        }

        if (_isReturning && _settings.Rejoins != RejoinKind.All)
        {
            _wanted.RemoveAll(c => !_askedFor.Exists(a => SameName(a, c.Name))
                && (_settings.Rejoins == RejoinKind.None || !_settings.Channels.Any(s => SameName(s.Name, c.Name))));
        }

        _askedFor.Clear();

        var isReturning = _isReturning;
        _isReturning = false;
        var channels = IsStillFor(connection) ? _wanted
            : IsSameNetwork(connection) ? connection.ChannelsAtOpen.Where(c => _wanted.Exists(w => SameName(w.Name, c.Name)))
            : isReturning && _settings.Rejoins == RejoinKind.None ? [] : connection.Settings.Channels;
        if (afterPong && connection.Session.IsKeptConnected)
        {
            channels = StillToJoin(connection, channels);
        }

        Join(connection, channels);
    }

    private List<ChannelToJoin> StillToJoin(Connection connection, IEnumerable<ChannelToJoin> channels)
    {
        var restored = connection.Session.ChannelNames.ToHashSet(Rules.CaseMapping);
        var asked = connection.Asked.ToHashSet(Rules.CaseMapping);
        var missing = channels.Where(c => !restored.Contains(c.Name) && !asked.Contains(c.Name)).ToList();
        if (restored.All(asked.Contains))
        {
            // The server put us in none of its own accord. Give it our whole list.
            return missing;
        }

        var earlier = _joinedBefore.ToHashSet(Rules.CaseMapping);
        var settings = IsStillFor(connection) ? _settings : connection.Settings;
        earlier.UnionWith(settings.Channels.Where(c => c.WasJoined).Select(c => c.Name));
        bool WasJoined(ChannelToJoin channel) => earlier.Contains(channel.Name);

        var gone = missing.Where(WasJoined).Select(c => c.Name).ToImmutableArray();
        if (!gone.IsEmpty && IsStillFor(connection))
        {
            _wanted.RemoveAll(c => gone.Contains(c.Name, Rules.CaseMapping));
            Raise(new ChannelsNotRestoredEvent(gone));
        }

        missing.RemoveAll(WasJoined);
        return missing;
    }

    private static IEnumerable<string> HostsOf(NetworkSettings settings) => [settings.Host, .. settings.OtherServers.Select(s => s.Host)];

    /// <summary>The settings still have the server that this connection goes to.</summary>
    private bool IsSameNetwork(Connection connection) => HostsOf(_settings).Contains(connection.Host, StringComparer.OrdinalIgnoreCase);

    /// <summary>They have, and what is new in them may go there: not where they ask for encryption by now, and this connection has none.</summary>
    private bool IsStillFor(Connection connection) =>
        (_settings.Host.Equals(connection.Host, StringComparison.OrdinalIgnoreCase) && _settings.Port == connection.Settings.Port
            && (connection.Session.IsSecure || !_settings.UseTls))
        || _settings.OtherServers.Any(s => s.Host.Equals(connection.Host, StringComparison.OrdinalIgnoreCase) && s.Port == connection.Settings.Port
            && (connection.Session.IsSecure || !s.UseTls));

    private void AskedToJoin(Connection connection, string names)
    {
        foreach (var name in names.Split(',', StringSplitOptions.RemoveEmptyEntries))
        {
            _leaving.RemoveAll(c => SameName(c, name));
            connection.Unwanted.RemoveAll(c => SameName(c, name));
            if (!connection.Asked.Exists(c => SameName(c, name)))
            {
                connection.Asked.Add(name);
            }
        }
    }

    private void Join(Connection connection, IEnumerable<ChannelToJoin> channels, SendPriority priority = SendPriority.Automatic)
    {
        // Keys go by position, so channels with one have to come first.
        var ordered = channels.OrderBy(c => c.Key is null).ToList();
        ordered.RemoveAll(c =>
        {
            var why = connection.IsLessPrivate && c.Key is not null ? "has a key, and this server has no encryption"
                : connection.Session.IsTooLong(c.Key is null ? new IrcMessage("JOIN", c.Name) : new IrcMessage("JOIN", c.Name, c.Key)) ? "is too long for the server with its key" : null;
            if (why is not null)
            {
                Raise(new LineSkippedEvent("JOIN", $"{c.Name} {why}") { IsOurs = true });
            }

            return why is not null;
        });
        var encoding = EncodingOf(connection);
        var most = Math.Clamp(connection.Session.Rules.TargetLimit("JOIN") ?? 10, 1, 10);
        while (ordered.Count > 0)
        {
            var count = 0;
            var length = 0;
            while (count < ordered.Count && count < most)
            {
                length += encoding.GetByteCount(ordered[count].Name) + encoding.GetByteCount(ordered[count].Key ?? "") + 2;
                if (count > 0 && length > 350)
                {
                    break;
                }

                count++;
            }

            var group = ordered.Take(count).ToList();
            ordered.RemoveRange(0, count);
            var names = string.Join(',', group.Select(c => c.Name));
            var keys = string.Join(',', group.Where(c => c.Key is not null).Select(c => c.Key));
            try
            {
                Enqueue(connection, keys.Length > 0 ? new IrcMessage("JOIN", names, keys) : new IrcMessage("JOIN", names),
                    priority, null);
                AskedToJoin(connection, names);
            }
            catch (FormatException e)
            {
                Raise(new LineSkippedEvent("JOIN", e.Message));
            }
        }
    }

    private static void CheckLine(string text)
    {
        if (text.AsSpan().ContainsAny('\r', '\n', '\0'))
        {
            throw new ArgumentException("That has a line break in it.", nameof(text));
        }
    }
}
