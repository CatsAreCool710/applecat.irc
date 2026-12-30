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

/// <summary>Who is where: channels, their people, and changes to them.</summary>
internal sealed partial class IrcSession
{
    /// <summary>A person we share a channel with or watch for.</summary>
    private sealed class User(string nick, DateTimeOffset seenAt)
    {
        /// <summary>When we first saw them.</summary>
        public DateTimeOffset SeenAt { get; } = seenAt;

        public string Nick { get; set; } = nick;

        public string? Name { get; set; }

        public string? Host { get; set; }

        public string? Account { get; set; }

        public string? RealName { get; set; }

        public AwayInfo? Away { get; set; }

        public bool IsServerOperator { get; set; }

        public bool IsBot { get; set; }

        public UserInfo Info => new(Nick, Name, Host, Account, RealName, Away is not null) { Away = Away, IsServerOperator = IsServerOperator, IsBot = IsBot };

        public void Learn(IrcSource source)
        {
            Name = source.User ?? Name;
            Host = source.Host ?? Host;
        }
    }

    private sealed class Channel(string name, CaseMapping mapping)
    {
        public string Name { get; } = name;

        public string? Topic { get; set; }

        /// <summary>What is needed to join, as far as we were told.</summary>
        public string? Key { get; set; }

        /// <summary>We have just joined, so the coming list of names is the first.</summary>
        public bool IsNew { get; set; } = true;

        /// <summary>People's nicks and status symbols.</summary>
        public NameMap<string> Members { get; } = new(mapping);
    }

    // Names being listed, by channel. Kept apart until the list ends, so nobody sees half of one.
    private readonly NameMap<NameMap<string>> _listing = new(CaseMapping.Rfc1459);

    private void Joined(IrcMessage message, IrcSource source, bool inNetjoin, DateTimeOffset time)
    {
        // Old servers put several channels on one line.
        foreach (var name in message[0].Split(',', StringSplitOptions.RemoveEmptyEntries))
        {
            var isSelf = IsMe(source.Name);
            if (isSelf)
            {
                (_user, _host) = (source.User ?? _user, source.Host ?? _host);
                DropListing(name);
                if (_channels.TryGet(name, out var known))
                {
                    // A bouncer that got its own connection back joins us to where we are.
                    known.IsNew = true;
                    if (NoListOnJoin.Any(Has))
                    {
                        Send(SendPriority.Automatic, "NAMES", known.Name);
                    }

                    continue;
                }

                if (_channels.Count >= MostChannels)
                {
                    continue;
                }

                _channels[name] = new Channel(name, Rules.CaseMapping);
            }

            if (!_channels.TryGet(name, out var channel))
            {
                continue;
            }

            if (!isSelf && channel.Members.Count >= MostNames && !channel.Members.TryGet(source.Name, out _))
            {
                // No channel is that big. A server that goes on forever would take all memory.
                continue;
            }

            var isNew = !_users.Contains(source.Name);
            var user = Meet(source);
            if (Has("extended-join") && message.Parameters.Length >= 3)
            {
                user.Account = NullIfStar(message[1]);
                user.RealName = message[2];
                if (isSelf)
                {
                    SetOwnAccount(user.Account, time);
                }
            }

            channel.Members[user.Nick] = "";
            if (!isSelf && _listing.TryGet(name, out var listed) && !listed.Contains(user.Nick))
            {
                // The list that is on its way was begun before.
                listed[user.Nick] = "";
            }

            if (!isSelf && CameBack(user, channel, time))
            {
                continue;
            }

            Raise(new JoinedEvent(channel.Name, user.Info, isSelf) { IsNetjoin = inNetjoin }, time);
            if (!isSelf && isNew && !inNetjoin && user.Account is null)
            {
                AskAccount(user.Nick);
            }

            if (isSelf)
            {
                if (NoListOnJoin.Any(Has))
                {
                    Send(SendPriority.Automatic, "NAMES", channel.Name);
                }

                AskPlaybackOf(channel.Name);
            }
        }
    }

    private void Parted(string channels, IrcSource source, string reason, DateTimeOffset time)
    {
        foreach (var name in channels.Split(',', StringSplitOptions.RemoveEmptyEntries))
        {
            if (_channels.TryGet(name, out var channel))
            {
                var user = InfoOf(source);
                if (IsMe(source.Name))
                {
                    RememberLeaving(channel.Name, time);
                }

                Leave(channel, source.Name);
                Raise(new PartedEvent(channel.Name, user, reason, IsMe(source.Name)), time);
            }
        }
    }

    private void RememberLeaving(string channel, DateTimeOffset time)
    {
        if (_leftAt.Count < MostChannels || _leftAt.Contains(channel))
        {
            _leftAt[channel] = time;
        }
    }

    private void Kicked(IrcMessage message, DateTimeOffset time)
    {
        if (_channels.TryGet(message[0], out var channel))
        {
            if (IsMe(message[1]))
            {
                RememberLeaving(channel.Name, time);
            }

            Leave(channel, message[1]);
            Raise(new KickedEvent(channel.Name, message[1], message.Source, message[2], IsMe(message[1])), time);
        }
    }

    private void Quit(IrcSource source, string reason, bool inNetsplit, DateTimeOffset time)
    {
        var user = InfoOf(source);
        var shared = SharedWith(source.Name);
        foreach (var channel in shared)
        {
            channel.Members.Remove(source.Name);
        }

        // Lists that are still arriving have people who aren't members for us yet.
        foreach (var listed in _listing.Values)
        {
            listed.Remove(source.Name);
        }

        _users.Remove(source.Name);
        _friends.Remove(source.Name);
        if (reason == "Registered" && !inNetsplit && shared.Count > 0)
        {
            // How ircu changes the address of someone who logs in: out, and at once back in.
            _registering[source.Name] = new Registering(user, shared, _options.Clock.GetTimestamp());
            return;
        }

        var split = inNetsplit || IsNetsplit(reason);
        Raise(new QuitEvent(user, reason, [.. shared.Select(c => c.Name)], split), time);
        NickIsFree(source.Name, split);
    }

    /// <summary>Someone who seems to have left, but may be back in a moment.</summary>
    private sealed record Registering(UserInfo User, List<Channel> Channels, long At)
    {
        public bool IsBack { get; set; }
    }

    private static readonly TimeSpan RegisteredWithin = TimeSpan.FromSeconds(5);
    private readonly NameMap<Registering> _registering = new(CaseMapping.Rfc1459);

    /// <summary>Someone's return to a channel after logging in, which is news only once and no arrival.</summary>
    private bool CameBack(User user, Channel channel, DateTimeOffset time)
    {
        if (!_registering.TryGet(user.Nick, out var before) || !before.Channels.Remove(channel))
        {
            return false;
        }

        if (!before.IsBack)
        {
            before.IsBack = true;
            Raise(new UserChangedEvent(before.User, user.Info, null), time);
        }

        if (before.Channels.Count == 0)
        {
            _registering.Remove(user.Nick);
        }

        return true;
    }

    /// <summary>Those who didn't come back have left after all.</summary>
    private void LetGoOfRegistering()
    {
        foreach (var (nick, gone) in _registering.Where(r => _options.Clock.GetElapsedTime(r.Value.At) >= RegisteredWithin).ToList())
        {
            _registering.Remove(nick);
            Raise(new QuitEvent(gone.User, "Registered", [.. gone.Channels.Select(c => c.Name)], IsNetsplit: false), Now);
            if (!gone.IsBack)
            {
                NickIsFree(nick);
            }
        }
    }

    // Servers put "Quit: " before what people type, so only a real split has just two server names.
    private static bool IsNetsplit(string reason)
    {
        var servers = reason.Split(' ');
        return servers.Length == 2 && servers.All(s =>
            s.IndexOf('.', StringComparison.Ordinal) > 0 && !s.EndsWith('.')
            && s.All(c => char.IsAsciiLetterOrDigit(c) || c is '.' or '-' or '_' or '*'));
    }

    private void ChangedNick(IrcSource source, string newNick, DateTimeOffset time)
    {
        if (newNick.Length == 0)
        {
            return;
        }

        var isSelf = IsMe(source.Name);
        var shared = SharedWith(source.Name);
        foreach (var channel in shared)
        {
            channel.Members.Remove(source.Name, out var status);
            channel.Members[newNick] = status ?? "";
        }

        foreach (var listed in _listing.Values)
        {
            if (listed.Remove(source.Name, out var listedAs))
            {
                listed[newNick] = listedAs;
            }
        }

        NickIsHere(newNick);
        _friends.Remove(source.Name, out var friend);
        if (_users.Remove(source.Name, out var user))
        {
            user.Nick = newNick;
            _users[newNick] = user;
        }

        if ((user ?? friend) is { } known && _watchedFor.Contains(newNick, Rules.CaseMapping))
        {
            known.Nick = newNick;
            _friends[newNick] = known;
        }

        if (isSelf)
        {
            if (!NickGranted(newNick) && IsReady && !char.IsAsciiDigit(newNick[0]))
            {
                // Services gave us this one. Taking the other back only starts a fight. One that
                // begins with a digit is our number on the server, after two people had one nick.
                (_wantedNick, _nickWantedBefore) = (_nicksAskedFor.Count == 0 ? newNick : _wantedNick, newNick);
            }

            Nick = newNick;
            UpdateWatching();
        }

        Raise(new NickChangedEvent(source.Name, newNick, [.. shared.Select(c => c.Name)], isSelf), time);
        if (!isSelf && !Same(source.Name, newNick))
        {
            NickIsFree(source.Name);
        }
    }

    private void ChangedMode(IrcMessage message, DateTimeOffset time)
    {
        var target = message[0];
        if (!Rules.IsChannel(target))
        {
            if (IsMe(target))
            {
                Raise(new OwnModeChangedEvent(ModeChange.ParseUser(message[1])), time);
            }

            return;
        }

        var changes = ModeChange.ParseChannel(message[1], message.Parameters.Skip(2), Rules);
        if (!_channels.TryGet(target, out var channel))
        {
            return;
        }

        var affected = new List<string>();
        foreach (var change in changes)
        {
            if (change is not { Kind: ModeKind.Status, Value: { } nick })
            {
                continue;
            }

            string Changed(string status)
            {
                var symbol = Rules.StatusSymbols[Rules.StatusModes.IndexOf(change.Mode, StringComparison.Ordinal)];
                return InOrder(status.Where(s => s != symbol).Concat(change.IsAdded ? [symbol] : []));
            }

            if (_listing.TryGet(channel.Name, out var listed) && listed.TryGet(nick, out var listedAs))
            {
                listed[nick] = Changed(listedAs);
            }

            if (channel.Members.TryGet(nick, out var status))
            {
                channel.Members[_users.TryGet(nick, out var user) ? user.Nick : nick] = Changed(status);

                if (!affected.Contains(nick, Rules.CaseMapping))
                {
                    affected.Add(nick);
                }
            }
        }

        Raise(
            new ChannelModeChangedEvent(channel.Name, message.Source, changes, [.. affected.Select(n => Member(channel, n))]),
            time);
        LearnKey(channel, changes, time);
    }

    /// <summary>Remembers a key that was set, changed or taken away.</summary>
    private void LearnKey(Channel channel, ImmutableArray<ModeChange> changes, DateTimeOffset time)
    {
        // A server that leaves out a value leaves us guessing which one it was.
        if (changes.Any(c => c is { IsAdded: true, Kind: ModeKind.Setting, Value: null })
            || changes.LastOrDefault(c => c is { Mode: 'k', Kind: ModeKind.Setting }) is not { } change)
        {
            return;
        }

        // Some show only that there is one, to those who may not know it.
        var key = change.IsAdded ? change.Value : null;
        if (key is "*" or "" || (change.IsAdded && key == channel.Key))
        {
            return;
        }

        channel.Key = key;
        Raise(new ChannelKeyChangedEvent(channel.Name, key), time);
    }

    private void ChangedTopic(IrcMessage message, IrcSource source, DateTimeOffset time)
    {
        var topic = message.Last.Length > 0 && message.Parameters.Length > 1 ? message.Last : null;
        if (_channels.TryGet(message[0], out var channel))
        {
            topic = Readable(channel.Name, topic);
            channel.Topic = topic;
            Raise(new TopicEvent(channel.Name, topic, source.Name, IsNew: true), time);
        }
    }

    // Servers also tell of those who were away already when they joined or when we began to watch them.
    private static readonly TimeSpan AwayAlready = TimeSpan.FromSeconds(5);

    private void ChangedAway(IrcSource source, string reason, DateTimeOffset time) => Change(
        source,
        u => u.Away = reason.Length == 0 ? null
            : u.Away is { } away ? away with { Reason = reason }
            : time - u.SeenAt > AwayAlready ? new AwayInfo(reason, time, IsExact: true) : AwayAlreadyFor(u.Nick, reason, time),
        reason.Length > 0 ? reason : null,
        time);

    private static readonly TimeSpan CountsOnWithin = TimeSpan.FromMinutes(10);

    /// <summary>
    /// Someone was away before we heard of it. Where they were so a short while ago too, on the
    /// connection before this one, it counts on from there and doesn't start over.
    /// </summary>
    private AwayInfo AwayAlreadyFor(string nick, string? reason, DateTimeOffset time)
    {
        var before = _options.AwayBefore is { } memory && OurNow - memory.At <= CountsOnWithin && OurNow >= memory.At
            ? memory.People.FirstOrDefault(p => Same(p.Key, nick)).Value : null;
        return before is not null && before.Since < time && (reason is null || before.Reason is null || reason == before.Reason)
            ? new AwayInfo(reason ?? before.Reason, before.Since, IsExact: false) : new AwayInfo(reason, time, IsExact: false);
    }

    /// <summary>Who is away now, for the next connection to know.</summary>
    public AwayMemory WhoIsAway() => new(OurNow, _friends.Concat(_users).Where(u => u.Value.Away is not null)
        .GroupBy(u => u.Value.Nick, StringComparer.Ordinal).ToImmutableDictionary(g => g.Key, g => g.Last().Value.Away!, StringComparer.Ordinal));

    /// <summary>Someone we wrote to or asked about is away. Gives what is known of it.</summary>
    private AwayInfo ToldAway(string nick, string reason, DateTimeOffset time)
    {
        if ((_users.TryGet(nick, out var user) || _friends.TryGet(nick, out user)) && (user.Away is not null || Has("away-notify")))
        {
            // Without away-notify nobody would tell us when they are back.
            var before = user.Info;
            user.Away = user.Away is { } away ? away with { Reason = reason } : AwayAlreadyFor(nick, reason, time);
            if (user.Info != before)
            {
                Raise(new UserChangedEvent(before, user.Info, reason), time);
            }

            return user.Away;
        }

        return new AwayInfo(reason, time, IsExact: false);
    }

    private void Change(IrcSource source, Action<User> change, string? awayReason, DateTimeOffset time)
    {
        // Servers with extended-monitor tell of friends too, wherever they are.
        if (!_users.TryGet(source.Name, out var user) && !_friends.TryGet(source.Name, out user))
        {
            if (!_watchedFor.Contains(source.Name, Rules.CaseMapping))
            {
                return;
            }

            _friends[source.Name] = user = new User(source.Name, time);
            user.Learn(source);
        }

        var before = user.Info;
        change(user);
        if (user.Info != before || awayReason is not null)
        {
            Raise(new UserChangedEvent(before, user.Info, awayReason), time);
        }
    }

    // ---- The list of names.

    private const int MostChannels = 5000;
    private const int MostListings = 500;
    private const int MostNames = 200_000;

    private void ListNames(string channelName, string names)
    {
        if (!_listing.TryGet(channelName, out var list))
        {
            if (_listing.Count >= MostListings)
            {
                return;
            }

            _listing[channelName] = list = new NameMap<string>(Rules.CaseMapping);
        }

        foreach (var entry in names.Split(' ', StringSplitOptions.RemoveEmptyEntries))
        {
            var end = 0;
            while (end < entry.Length && Rules.StatusSymbols.Contains(entry[end], StringComparison.Ordinal))
            {
                end++;
            }

            var source = IrcSource.Parse(entry[end..]);
            if (source.Name.Length == 0 || list.Count >= MostNames)
            {
                continue;
            }

            list[source.Name] = InOrder(entry[..end]);
            if (_channels.Contains(channelName))
            {
                Meet(source);
            }
        }
    }

    private void NamesEnded(string channelName, DateTimeOffset time)
    {
        if (!_listing.Remove(channelName, out var list))
        {
            list = new NameMap<string>(Rules.CaseMapping);
        }

        if (!_channels.TryGet(channelName, out var channel))
        {
            // A channel we asked about without being in it.
            Raise(new MembersEvent(channelName, [.. list.Select(m => new ChannelMember(new UserInfo(m.Key), m.Value))]), time);
            return;
        }

        if (list.Count > 0)
        {
            var gone = channel.Members.Select(m => m.Key).Where(n => !list.Contains(n) && !IsMe(n)).ToList();
            foreach (var nick in gone)
            {
                Leave(channel, nick);
            }

            foreach (var (nick, status) in list)
            {
                channel.Members[nick] = status;
            }
        }

        Raise(new MembersEvent(channel.Name, Snapshot(channel).Members), time);
        if (channel.IsNew)
        {
            channel.IsNew = false;
            AskWho(channel);
        }
    }

    // ---- Helpers.

    private User Meet(IrcSource source)
    {
        NickIsHere(source.Name);
        if (!_users.TryGet(source.Name, out var user))
        {
            user = _friends.TryGet(source.Name, out var friend) ? friend : new User(source.Name, ServerTime);
            user.Nick = source.Name;
            _users[source.Name] = user;
        }

        user.Learn(source);
        return user;
    }

    private UserInfo InfoOf(IrcSource source)
    {
        if (!_users.TryGet(source.Name, out var user))
        {
            return new UserInfo(source.Name, source.User, source.Host);
        }

        user.Learn(source);
        return user.Info;
    }

    private void Leave(Channel channel, string nick)
    {
        if (IsMe(nick))
        {
            _channels.Remove(channel.Name);
            DropListing(channel.Name);
            foreach (var (member, _) in channel.Members)
            {
                ForgetIfUnseen(member);
            }
        }
        else
        {
            channel.Members.Remove(nick);
            if (_listing.TryGet(channel.Name, out var listed))
            {
                listed.Remove(nick);
            }

            ForgetIfUnseen(nick);
        }
    }

    private void DropListing(string channel)
    {
        if (_listing.Remove(channel, out var list))
        {
            foreach (var (nick, _) in list)
            {
                ForgetIfUnseen(nick);
            }
        }
    }

    // After the last shared channel we only keep hearing about friends.
    private void ForgetIfUnseen(string nick)
    {
        if (_channels.Values.Any(c => c.Members.Contains(nick))
            || _listing.Any(l => _channels.Contains(l.Key) && l.Value.Contains(nick)))
        {
            return;
        }

        if (_users.Remove(nick, out var user)
            && _online.TryGet(nick, out var online) && online == true && _watchedFor.Contains(nick, Rules.CaseMapping))
        {
            _friends[nick] = user;
        }
    }

    private List<Channel> SharedWith(string nick) => [.. _channels.Values.Where(c => c.Members.Contains(nick))];

    private string InOrder(IEnumerable<char> symbols) =>
        string.Concat(symbols.Distinct().OrderBy(s => Rules.StatusSymbols.IndexOf(s, StringComparison.Ordinal)));

    private ChannelMember Member(Channel channel, string nick) => new(
        _users.TryGet(nick, out var user) ? user.Info : new UserInfo(nick),
        channel.Members.TryGet(nick, out var status) ? status : "");

    private ChannelSnapshot Snapshot(Channel channel) =>
        new(channel.Name, channel.Topic, [.. channel.Members.Select(m => Member(channel, m.Key))]);

    private void UseRules(ServerRules rules, DateTimeOffset time)
    {
        var watchChanged = Rules.HasMonitor != rules.HasMonitor || Rules.HasWatch != rules.HasWatch || Rules.WatchLimit != rules.WatchLimit;
        Rules = rules;
        _channels.Use(rules.CaseMapping);
        _users.Use(rules.CaseMapping);
        _listing.Use(rules.CaseMapping);
        _online.Use(rules.CaseMapping);
        _typing.Use(rules.CaseMapping);
        _notWatched.Use(rules.CaseMapping);
        _polledIn.Use(rules.CaseMapping);
        _askedWho.Use(rules.CaseMapping);
        _askedAccount.Use(rules.CaseMapping);
        _askedAbout.Use(rules.CaseMapping);
        _friends.Use(rules.CaseMapping);
        _registering.Use(rules.CaseMapping);
        _leftAt.Use(rules.CaseMapping);
        foreach (var channel in _channels.Values)
        {
            channel.Members.Use(rules.CaseMapping);
        }

        foreach (var names in _listing.Values)
        {
            names.Use(rules.CaseMapping);
        }

        if (IsReady && (watchChanged || _monitorRefused))
        {
            ResetPolling();
            UpdateWatching(again: true);
        }

        Raise(new ServerRulesChangedEvent(rules), time);
    }

    private static DateTimeOffset? UnixTime(string text) =>
        long.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out var seconds) && seconds is > 0 and < 253402300800
            ? DateTimeOffset.FromUnixTimeSeconds(seconds) : null;
}
