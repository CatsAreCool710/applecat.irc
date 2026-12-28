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
    private const int MostWhoMembers = 300;
    private const int MostWatched = 1000;
    private static readonly TimeSpan PollEvery = TimeSpan.FromMinutes(1);

    private readonly NameMap<bool?> _online = new(CaseMapping.Rfc1459);
    private readonly Queue<string[]> _polled = new();

    /// <summary>Those the server had no room to watch for, so we ask about them.</summary>
    private readonly NameMap<bool> _notWatched = new(CaseMapping.Rfc1459);
    private readonly NameMap<bool> _askedWho = new(CaseMapping.Rfc1459);
    private ImmutableArray<string> _watchedFor = [];

    /// <summary>What we were told about friends who share no channel with us.</summary>
    private readonly NameMap<User> _friends = new(CaseMapping.Rfc1459);
    private long _polledAt;
    private bool _watchingIsStale;

    /// <summary>Sets whose coming and going to report, in place of any set before.</summary>
    public ImmutableArray<SessionEffect> WatchFor(ImmutableArray<string> nicks)
    {
        foreach (var nick in nicks)
        {
            CheckTarget(nick);
        }

        _watchedFor = nicks;
        _friends.Clear();
        UpdateWatching();
        return Take();
    }

    /// <summary>
    /// Tells the server whom to watch. Servers have one of two ways of doing it, or neither, and
    /// then we ask every minute.
    /// </summary>
    private void UpdateWatching()
    {
        if (!IsReady || _watchingIsStale)
        {
            return;
        }

        IEnumerable<string> all = NeedsNick ? [_wantedNick, .. _watchedFor] : _watchedFor;
        var isWatching = Rules.HasMonitor || Rules.HasWatch;
        var wanted = all.Distinct(Rules.CaseMapping).Take(isWatching ? MostWatched : Rules.WatchLimit).ToList();
        var gone = _online.Select(o => o.Key).Where(n => !wanted.Contains(n, Rules.CaseMapping)).ToList();
        var added = wanted.Where(n => !_online.Contains(n)).ToList();
        gone.ForEach(n =>
        {
            _online.Remove(n);
            _notWatched.Remove(n);
        });

        // Those the server has no room for are asked about instead.
        var room = Rules.WatchLimit - (_online.Count - _notWatched.Count);
        var late = isWatching ? added.Skip(Math.Max(room, 0)).ToList() : [];
        added.ForEach(n => _online[n] = null);
        late.ForEach(n => _notWatched[n] = true);
        added.RemoveRange(added.Count - late.Count, late.Count);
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
        var isWatching = Rules.HasMonitor || Rules.HasWatch;
        SendInGroups(_online.Select(o => o.Key).Where(n => !isWatching || _notWatched.Contains(n)), " ", g =>
        {
            _polled.Enqueue(g.Split(' '));
            Send(SendPriority.Background, "ISON", g);
        });
    }

    private void PollIfDue()
    {
        if (IsReady && (Rules.HasMonitor || Rules.HasWatch ? _notWatched.Count : _online.Count) > 0
            && _options.Clock.GetElapsedTime(_polledAt) >= PollEvery)
        {
            // Answers that never came mustn't shift the ones that do.
            _polled.Clear();
            Poll();
        }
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
        var here = online.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (!_polled.TryPeek(out var asked) || here.Except(asked, Rules.CaseMapping).Any())
        {
            return false;
        }

        _polled.Dequeue();
        foreach (var nick in asked)
        {
            SetOnline(nick, here.Contains(nick, Rules.CaseMapping), time);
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
            _friends[nick] = new User(nick, time);
        }

        if (!isOnline)
        {
            _friends.Remove(nick);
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
        // Only worth it where the server then keeps us up to date. ZNC gives the answer to our
        // other programs as well, and a big channel makes a big answer.
        if ((Has("away-notify") || Has("account-notify")) && Bouncer != BouncerKind.Znc
            && channel.Members.Count is > 1 and <= MostWhoMembers)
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

    /// <summary>One person from a WHO. Returns false when we didn't ask.</summary>
    private bool ToldWho(IrcMessage message, string code)
    {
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
            user.Away = flags.StartsWith('G') ? user.Away ?? new AwayInfo(null, ServerTime, IsExact: false) : null;
            user.IsServerOperator = flags.Contains('*', StringComparison.Ordinal);
            user.IsBot = Rules.BotMode is { } bot && flags.Contains(bot, StringComparison.Ordinal);
            user.Account = code == "354" ? (message[7] is "0" or "*" or "" ? null : message[7]) : user.Account;
            user.RealName = code == "354" ? message.Last : message.Last[(message.Last.IndexOf(' ', StringComparison.Ordinal) + 1)..];
        }

        return true;
    }

    private bool WhoEnded(string name, DateTimeOffset time)
    {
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
