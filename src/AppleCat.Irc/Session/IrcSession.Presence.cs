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

namespace AppleCat.Irc.Session;

/// <summary>Who is around: people we watch for, a nick we want back, and details of a channel's people.</summary>
internal sealed partial class IrcSession
{
    private const string WhoToken = "717";
    private const string AccountToken = "718";
    private const string AccountFields = "%tna," + AccountToken;
    private static readonly TimeSpan WhoisTimeout = TimeSpan.FromMinutes(1);

    private readonly NameMap<bool?> _online = new(CaseMapping.Rfc1459);

    // Any ISON can come first, including one typed by hand. Only the order at the wire counts.
    private readonly Dictionary<IrcMessage, long> _queuedPolls = new(ReferenceEqualityComparer.Instance);
    private readonly Queue<(string[] Nicks, long? Version, long At)> _polled = new();
    private long _watchVersion;

    /// <summary>Those the server had no room to watch for, so we ask about them.</summary>
    private readonly NameMap<bool> _notWatched = new(CaseMapping.Rfc1459);
    private readonly NameMap<bool> _askedWho = new(CaseMapping.Rfc1459);
    private ImmutableArray<string> _watchedFor = [];

    /// <summary>Friends we know, also while we share a channel with them.</summary>
    private readonly NameMap<User> _friends = new(CaseMapping.Rfc1459);
    private long _polledAt;

    /// <summary>In which round of asking each of them had their last turn.</summary>
    private readonly NameMap<long> _polledIn = new(CaseMapping.Rfc1459);
    private long _polls;

    /// <summary>When we last asked about a friend whom the server doesn't keep us told of.</summary>
    private readonly NameMap<long> _askedAbout = new(CaseMapping.Rfc1459);

    /// <summary>Whom we are asking about by ourselves, so the user hears only of what changed.</summary>
    private (string Nick, bool IsFirst)? _asking;
    private long _askingSince;

    /// <summary>The question about them, while it still waits its turn. The time for an answer runs from when it left.</summary>
    private IrcMessage? _askingLine;

    /// <summary>Those who joined and whose account we are asking for.</summary>
    private readonly NameMap<bool> _askedAccount = new(CaseMapping.Rfc1459);
    private long _askedAccountAt;
    private int _accountsToSend;
    private bool _monitorRefused;
    private long? _secondGreetingAt;

    private void ResetPolling()
    {
        _monitorRefused = false;
        _notWatched.Clear();
        _polledIn.Clear();
        // The old answers still have their turn, but no longer say who is online.
        _watchVersion++;
    }

    /// <summary>Sets whose coming and going to report, in place of any set before.</summary>
    public ImmutableArray<SessionEffect> WatchFor(ImmutableArray<string> nicks)
    {
        foreach (var nick in nicks)
        {
            CheckTarget(nick);
        }

        // Of those who stay we know already whether they are away, and the server won't say it again.
        foreach (var gone in _watchedFor.Except(nicks, Rules.CaseMapping))
        {
            _friends.Remove(gone);
            _askedAbout.Remove(gone);
        }

        _watchedFor = nicks;
        UpdateWatching();
        return Take();
    }

    /// <summary>
    /// Tells the server whom to watch. Servers have one of two ways of doing it, or neither, and
    /// then we ask now and then.
    /// </summary>
    private void UpdateWatching(bool again = false)
    {
        if (!IsReady || _secondGreetingAt is not null)
        {
            return;
        }

        IEnumerable<string> all = NeedsNick ? [_wantedNick, .. _watchedFor] : _watchedFor;
        var isWatching = Rules.HasMonitor || Rules.HasWatch;
        var wanted = all.Distinct(Rules.CaseMapping).Take(IrcNetwork.MostWatched).ToList();
        var gone = _online.Select(o => o.Key).Where(n => !wanted.Contains(n, Rules.CaseMapping)).ToList();
        var added = wanted.Where(n => again || !_online.Contains(n)).ToList();
        gone.ForEach(n =>
        {
            _online.Remove(n);
            _notWatched.Remove(n);
            _polledIn.Remove(n);
        });

        // Those the server has no room for are asked about instead.
        var room = _monitorRefused ? 0 : Rules.WatchLimit - (again ? 0 : _online.Count - _notWatched.Count);
        var late = isWatching ? added.Skip(Math.Max(room, 0)).ToList() : [];
        foreach (var nick in added.Where(n => !_online.Contains(n)))
        {
            _online[nick] = null;
        }

        late.ForEach(n => _notWatched[n] = true);
        added.RemoveRange(added.Count - late.Count, late.Count);
        if (_monitorRefused)
        {
            Poll();
            return;
        }

        if (Rules.HasMonitor)
        {
            SendInGroups(gone, ",", g => Send(SendPriority.Background, "MONITOR", "-", g));
            SendInGroups(added, ",", g => Send(SendPriority.Background, "MONITOR", "+", g));
        }
        else if (Rules.HasWatch)
        {
            SendInGroups(gone.Select(n => "-" + n).Concat(added.Select(n => "+" + n)), " ",
                g => Send(SendPriority.Background, "WATCH", g.Split(' ')));
        }

        if (late.Count > 0 || (!isWatching && added.Count > 0))
        {
            Poll();
        }
    }

    private void SendInGroups(IEnumerable<string> names, string separator, Action<string> send)
    {
        var group = "";
        var length = 0;
        foreach (var name in names)
        {
            // The server counts bytes, and letters can have several.
            var more = Encoding.GetByteCount(name) + 1;
            if (more > 350)
            {
                continue;
            }

            if (length + more > 350 && group.Length > 0)
            {
                send(group);
                (group, length) = ("", 0);
            }

            group += (group.Length > 0 ? separator : "") + name;
            length += more;
        }

        if (group.Length > 0)
        {
            send(group);
        }
    }

    private void Poll()
    {
        _polledAt = _options.Clock.GetTimestamp();
        IEnumerable<string> asked = _online.Select(o => o.Key);
        if (Rules.HasMonitor || Rules.HasWatch)
        {
            asked = asked.Where(_notWatched.Contains);
        }
        else
        {
            // So many at once only. Whoever waited longest comes first, so that all have their turn,
            // and a nick that we want back is asked about each time.
            asked = asked.OrderBy(n => NeedsNick && Same(n, _wantedNick) ? -1 : _polledIn.TryGet(n, out var round) ? round : 0).Take(Rules.WatchLimit).ToList();
            _polls++;
            foreach (var nick in asked)
            {
                _polledIn[nick] = _polls;
            }
        }

        SendInGroups(asked, " ", AskIfHere);
    }

    private void AskIfHere(string names)
    {
        var line = new IrcMessage("ISON", names);
        _queuedPolls.Add(line, _watchVersion);
        _effects.Add(new SendEffect(line, SendPriority.Background));
    }

    private void PollIfDue()
    {
        // A bouncer may repeat the greeting without ever sending its end.
        if (IsReady && _secondGreetingAt is { } at && _options.Clock.GetElapsedTime(at) >= TimeSpan.FromSeconds(10))
        {
            BecomeReady(Now);
        }

        while (_polled.TryPeek(out var first) && _options.Clock.GetElapsedTime(first.At) >= TimeSpan.FromMinutes(2))
        {
            _polled.Dequeue();
        }

        if (!IsReady || _queuedPolls.ContainsValue(_watchVersion) || _polled.Any(p => p.Version == _watchVersion))
        {
            return;
        }

        if (_lostInSplit is { } lost && _options.Clock.GetElapsedTime(lost.At) >= TimeSpan.FromMinutes(10))
        {
            _lostInSplit = null;
            if (NeedsNick && Same(lost.Nick, _wantedNick))
            {
                AskIfHere(_wantedNick);
                return;
            }
        }

        if ((Rules.HasMonitor || Rules.HasWatch ? _notWatched.Count : _online.Count) > 0
            && _options.Clock.GetElapsedTime(_polledAt) >= _options.CheckFriendsEvery())
        {
            Poll();
        }
    }

    /// <summary>
    /// Asks whether friends are away, where the server doesn't say so by itself. One at a time, as
    /// servers slow down those who ask a lot.
    /// </summary>
    private void AskAboutFriendsIfDue()
    {
        var every = _options.AskAboutFriendsEvery();
        if (_asking is not null && _askingLine is null && _options.Clock.GetElapsedTime(_askingSince) >= WhoisTimeout)
        {
            _asking = null;
        }

        if (!IsReady || every <= TimeSpan.Zero || _asking is not null)
        {
            return;
        }

        // Whoever waited longest comes first, or with many friends the last ones would never have a turn.
        var due = _watchedFor
            .Where(n => _online.TryGet(n, out var isOnline) && isOnline == true && !TellsAway(n))
            .Select(n => (Nick: n, Waited: _askedAbout.TryGet(n, out var at) ? _options.Clock.GetElapsedTime(at) : TimeSpan.MaxValue))
            .DefaultIfEmpty().MaxBy(f => f.Waited);
        if (due.Nick is { } nick && due.Waited >= every)
        {
            _askedAbout[nick] = _askingSince = _options.Clock.GetTimestamp();
            _asking = (nick, due.Waited == TimeSpan.MaxValue);
            _askingLine = new IrcMessage("WHOIS", nick);
            _effects.Add(new SendEffect(_askingLine, SendPriority.Background));
        }
    }

    /// <summary>What we asked by ourselves goes to the server now, after waiting its turn.</summary>
    private void LeavingToAsk(ImmutableArray<IrcMessage> lines)
    {
        foreach (var line in lines)
        {
            if (line.Command.Equals("ISON", StringComparison.OrdinalIgnoreCase))
            {
                var ours = _queuedPolls.Remove(line, out var version);
                _polled.Enqueue((ours ? line.Last.Split(' ') : [], ours ? version : null, _options.Clock.GetTimestamp()));
            }
        }

        if (_askingLine is not null && lines.Any(l => ReferenceEquals(l, _askingLine)))
        {
            (_askingLine, _askingSince) = (null, _options.Clock.GetTimestamp());
        }

        if (_accountsToSend > 0 && lines is [{ Command: "WHO" } who] && who.Last == AccountFields)
        {
            _accountsToSend--;
            _askedAccountAt = _options.Clock.GetTimestamp();
        }
    }

    /// <summary>Whether the server tells us when this friend goes away.</summary>
    private bool TellsAway(string nick) => Has("away-notify") && (_users.Contains(nick)
        || (Rules.HasMonitor && !_notWatched.Contains(nick) && (Has("extended-monitor") || Has(OldExtendedMonitor))));

    private bool IsAsking(string nick) => _asking is { } its && Same(its.Nick, nick);

    /// <summary>What we asked about a friend by ourselves is there.</summary>
    private void ToldOfFriend(string? awayReason, DateTimeOffset time)
    {
        var (nick, isFirst) = _asking!.Value;
        _asking = null;
        if (!_users.TryGet(nick, out var user) && !_friends.TryGet(nick, out user))
        {
            return;
        }

        var before = user.Info;
        user.Away = awayReason is null ? null
            : user.Away is { } away ? away with { Reason = awayReason }
            : isFirst ? AwayAlreadyFor(nick, awayReason, time)

            // Some time after we last asked, so it has been this long at least.
            : new AwayInfo(awayReason, time, IsExact: false);
        if (user.Info != before)
        {
            Raise(new UserChangedEvent(before, user.Info, awayReason), time);
        }
    }

    // A bouncer without an upstream connection may refuse MONITOR until its next line of rules.
    private bool MonitorRefused()
    {
        if (!Rules.HasMonitor || _online.Count == 0 || _monitorRefused)
        {
            return false;
        }

        _monitorRefused = true;
        UpdateWatching(again: true);
        return true;
    }

    /// <summary>The server's list is full. Returns false when it was the user who asked.</summary>
    private bool WatchRefused(string nicks)
    {
        var ours = nicks.Split([',', ' '], StringSplitOptions.RemoveEmptyEntries).Where(_online.Contains).ToList();
        ours.ForEach(n => _notWatched[n] = true);
        if (ours.Count > 0)
        {
            Poll();
        }

        return ours.Count > 0;
    }

    /// <summary>Who is there of those we asked for. Returns false when the user asked.</summary>
    private bool Polled(string online, DateTimeOffset time)
    {
        if (!_polled.TryPeek(out var asked))
        {
            return false;
        }

        if (asked.Version is null)
        {
            _polled.Dequeue();
            return false;
        }

        var here = online.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (here.Except(asked.Nicks, Rules.CaseMapping).Any())
        {
            return false;
        }

        _polled.Dequeue();
        if (asked.Version == _watchVersion)
        {
            foreach (var nick in asked.Nicks)
            {
                SetOnline(nick, here.Contains(nick, Rules.CaseMapping), time);
            }
        }

        return true;
    }

    private void SetOnline(string nick, bool isOnline, DateTimeOffset time)
    {
        if (_online.TryGet(nick, out var before) && before != isOnline)
        {
            _online[nick] = isOnline;
            if (_watchedFor.Contains(nick, Rules.CaseMapping))
            {
                Raise(new PresenceEvent(nick, isOnline), time);
            }
        }

        if (isOnline && !_friends.Contains(nick) && _watchedFor.Contains(nick, Rules.CaseMapping))
        {
            // Known from here on, so that we can tell since when they are away.
            _friends[nick] = _users.TryGet(nick, out var user) ? user : new User(nick, time);
        }

        if (isOnline)
        {
            NickIsHere(nick);
        }
        else
        {
            _friends.Remove(nick);
            _askedAbout.Remove(nick);
            NickIsFree(nick);
        }
    }

    private void SetOnline(string list, char separator, bool isOnline, DateTimeOffset time)
    {
        foreach (var target in list.Split(separator, StringSplitOptions.RemoveEmptyEntries))
        {
            SetOnline(IrcSource.Parse(target).Name, isOnline, time);
        }
    }

    // ---- Details of a channel's people, which joining doesn't tell.

    private void AskWho(Channel channel)
    {
        // Only worth it where the server then keeps us up to date.
        if ((Has("away-notify") || Has("account-notify"))
            && channel.Members.Count > 1 && channel.Members.Count <= _options.MostToAskAbout())
        {
            _askedWho[channel.Name] = true;
            if (Rules.HasWhox)
            {
                Send(SendPriority.Background, "WHO", channel.Name, "%tcuhnfar," + WhoToken);
            }
            else
            {
                Send(SendPriority.Background, "WHO", channel.Name);
            }
        }
    }

    /// <summary>
    /// Asks for the account of someone who joined, where the server doesn't say it. When many come
    /// at once, only so many are asked about.
    /// </summary>
    private void AskAccount(string nick)
    {
        if (_askedAccount.Count > 0 && _accountsToSend == 0 && _options.Clock.GetElapsedTime(_askedAccountAt) >= WhoisTimeout)
        {
            _askedAccount.Clear();
        }

        if (Rules.HasWhox && !Has("extended-join") && _askedAccount.Count < _options.MostAccountsToAsk() && !_askedAccount.Contains(nick))
        {
            _askedAccount[nick] = true;
            _askedAccountAt = _options.Clock.GetTimestamp();
            _accountsToSend++;
            Send(SendPriority.Background, "WHO", nick, AccountFields);
        }
    }

    private void ToldAccount(string nick, string account, DateTimeOffset time)
    {
        if (_askedAccount.Contains(nick) && account is not ("0" or "*" or "") && _users.TryGet(nick, out var user) && user.Account != account)
        {
            var before = user.Info;
            user.Account = account;
            Raise(new UserChangedEvent(before, user.Info, null) { IsLookedUp = true }, time);
        }
    }

    /// <summary>One person from a WHO. Returns false when we didn't ask.</summary>
    private bool ToldWho(IrcMessage message, string code, DateTimeOffset time)
    {
        if (code == "354" && message[1] == AccountToken)
        {
            ToldAccount(message[2], message[3], time);
            return true;
        }

        // 354 me token channel user host nick flags account :real name
        // 352 me channel user host server nick flags :hops real name
        var isOurs = code == "354" ? message[1] == WhoToken : _askedWho.Contains(message[1]);
        if (!isOurs)
        {
            return false;
        }

        var (nick, flags) = code == "354" ? (message[5], message[6]) : (message[5], message[6]);
        if (_users.TryGet(nick, out var user))
        {
            user.Name = code == "354" ? message[3] : message[2];
            user.Host = code == "354" ? message[4] : message[3];
            if (Has("away-notify"))
            {
                user.Away = flags.StartsWith('G') ? user.Away ?? AwayAlreadyFor(nick, null, ServerTime) : null;
            }

            user.IsServerOperator = flags.Contains('*', StringComparison.Ordinal);
            user.IsBot = Rules.BotMode is { } bot && flags.Contains(bot, StringComparison.Ordinal);
            user.Account = code == "354" ? (message[7] is "0" or "*" or "" ? null : message[7]) : user.Account;
            user.RealName = code == "354" ? message.Last : message.Last[(message.Last.IndexOf(' ', StringComparison.Ordinal) + 1)..];
        }

        return true;
    }

    private bool WhoEnded(string name, DateTimeOffset time)
    {
        if (_askedAccount.Remove(name))
        {
            return true;
        }

        if (!_askedWho.Remove(name))
        {
            return false;
        }

        if (_channels.TryGet(name, out var channel))
        {
            Raise(new MembersEvent(channel.Name, Snapshot(channel).Members), time);
        }

        return true;
    }
}
