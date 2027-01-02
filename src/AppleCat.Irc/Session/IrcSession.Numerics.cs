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
using System.Net;
using System.Text.RegularExpressions;
using AppleCat.Irc.Protocol;

namespace AppleCat.Irc.Session;

/// <summary>The server's numbered replies.</summary>
internal sealed partial class IrcSession
{
    // More than any honest server sends. Without a limit, another kind could use up all memory.
    private const int MostGreetingLines = 5000;
    private const int MostListEntries = 20_000;
    private const int MostModeLists = 200;

    /// <summary>For all of these lists together, in bytes.</summary>
    private const int MostListed = 16 * 1024 * 1024;
    private const int MostWhoisAtOnce = 100;
    private const int MostWhoisLines = 200;
    private const int MostWhoisChannels = 5000;

    /// <summary>For all WHOIS answers together, counted as <see cref="Weight"/> does.</summary>
    private const int MostWhoisWeight = 20_000;

    /// <summary>How long a list of channels may stop without having ended.</summary>
    private static readonly TimeSpan ListWithin = TimeSpan.FromMinutes(5);

    private bool _rulesAreStale;

    private void HandleNumeric(IrcMessage message, string code, Context context, DateTimeOffset time)
    {
        // Only these two numbers name the command. With a label, any error can answer a question.
        if (code[0] is '4' or '5' && RequestRefused(code is "421" or "461" ? message[1] : null, LabelOf(message, context), code, message.Last))
        {
            return;
        }

        // The first parameter is always our nick, so the interesting ones start at 1.
        switch (code)
        {
            case "001": Welcome(message, time); break;
            case "005":
                var rules = _rulesAreStale ? ServerRules.Default : Rules;
                _rulesAreStale = false;
                ImmutableArray<string> tokens = [.. message.Parameters.Skip(1).Take(Math.Max(message.Parameters.Length - 2, 0))];
                UseRules(rules.With(tokens), time);
                Raise(new ServerSupportEvent(tokens, message.Last), time);
                break;
            case "221": Raise(new OwnModeChangedEvent(ModeChange.ParseUser(message[1])), time); break;

            case "375": ForgetGreeting(); break;
            case "372" when _greetingWeight < MostGreetingLines:
                _greetingWeight += Weight(message);
                _motd.Add(message.Last);
                break;
            case "372": break;
            case "376":
                Raise(new MessageOfTheDayEvent([.. _motd]), time);
                ForgetGreeting();
                BecomeReady(time);
                break;
            case "422": BecomeReady(time); break;

            case "301" when IsWhois(message): AddToWhois(message, code); break;
            case "301": Raise(new AwayReplyEvent(message[1], message.Last) { Away = ToldAway(message[1], message.Last, time) }, time); break;
            case "305": Raise(new OwnAwayChangedEvent(IsAway: false), time); break;
            case "306": Raise(new OwnAwayChangedEvent(IsAway: true), time); break;

            // Only this one begins a whois. The rest are also in the answer to WHOWAS, which has no
            // such end, or mean something else on other servers.
            case "311":
                if (_whois.Count >= MostWhoisAtOnce || _whoisWeight >= MostWhoisWeight)
                {
                    _whois.Clear();
                    _whoisWeight = 0;
                }

                _whoisWeight -= _whois.GetValueOrDefault(Rules.CaseMapping.Fold(message[1]))?.Weight ?? 0;
                _whois[Rules.CaseMapping.Fold(message[1])] = new WhoisBuilder(message[1]);
                AddToWhois(message, code);
                break;
            case "312" or "313" or "317" or "319" or "330" or "671" or "276" or "307" or "310" or "320" or "335" or "338"
                or "350" or "378" or "379" or "326" or "569" or "616" or "275" or "344" when IsWhois(message):
                AddToWhois(message, code);
                break;
            case "318":
                // Asked for several at once, some servers give one end for all.
                foreach (var nick in message[1].Split(',', StringSplitOptions.RemoveEmptyEntries))
                {
                    if (_typing.TryGet(nick, out var typing) && typing.Refused is { } refused)
                    {
                        // It was about this question, and not about typing.
                        typing.Refused = null;
                        Raise(new ServerReplyEvent(ReplySeverity.Error, refused.Command, [refused[1]], refused.Last), time);
                    }

                    WhoisEnded(nick, time);
                }

                break;

            case "321": break;
            case "322" when !IsListing: break;
            case "322":
                _listAt = _options.Clock.GetTimestamp();

                // Some servers put the channel's modes before its topic.
                _ = int.TryParse(message[2], NumberStyles.None, CultureInfo.InvariantCulture, out var count);
                var topic = message.Parameters.Length > 3 ? message.Last : "";
                var listed = ListedModes().Match(topic).Value;
                Raise(new ListedChannelEvent(message[1], count, topic[listed.Length..]) { Modes = listed.Trim(' ', '[', ']') }, time);
                break;
            case "323": ListEnded(time); break;

            case "324":
                var modes = ModeChange.ParseChannel(message[2], message.Parameters.Skip(3), Rules);
                Raise(new ChannelModesEvent(ChannelName(message[1]), modes), time);
                if (_channels.TryGet(message[1], out var shownChannel))
                {
                    LearnKey(shownChannel, modes, time);
                }

                break;
            case "329" when UnixTime(message[2]) is { } created: Raise(new ChannelCreatedEvent(ChannelName(message[1]), created), time); break;
            case "331": ToldTopic(message[1], null, time); break;
            case "332": ToldTopic(message[1], message.Last, time); break;
            case "333": Raise(new TopicSetByEvent(ChannelName(message[1]), message[2], UnixTime(message[3])), time); break;
            case "341":
                // Most servers say the nick first, but some the channel.
                var channelFirst = Rules.IsChannel(message[1]);
                Raise(
                    new InvitedEvent(message[channelFirst ? 1 : 2], message[channelFirst ? 2 : 1], new IrcSource(Nick), IsSelf: false),
                    time);
                break;
            case "353": ListNames(message.Parameters.Length > 2 ? message.Parameters[^2] : "", message.Last); break;
            case "366": NamesEnded(message[1], time); break;

            case "303" when Polled(message.Last, time): break;
            case "730": SetOnline(message.Last, ',', isOnline: true, time); break;
            case "731": SetOnline(message.Last, ',', isOnline: false, time); break;
            case "600" or "604": SetOnline(message[1], isOnline: true, time); break;
            case "601" or "605": SetOnline(message[1], isOnline: false, time); break;
            case "602" or "603" or "606" or "607": break;
            case "421" when message[1].Equals("MONITOR", StringComparison.OrdinalIgnoreCase) && MonitorRefused(): break;
            case "734" when WatchRefused(message[2]): break;
            case "512" when Rules.HasWatch && WatchRefused(message[1]): break;
            case "352" or "354" when ToldWho(message, code, time): break;

            // Asked too often. The details aren't worth asking again for.
            case "263" when _asking is not null && message[1].Equals("WHOIS", StringComparison.OrdinalIgnoreCase): _asking = null; break;
            case "263" when message[1].Equals("WHO", StringComparison.OrdinalIgnoreCase) && _askedWho.Count + _askedAccount.Count > 0:
                _askedWho.Clear();
                _askedAccount.Clear();
                break;

            // The list never comes, so whoever waits for its end would wait forever.
            case "263" when message[1].Equals("LIST", StringComparison.OrdinalIgnoreCase):
                Raise(new ServerReplyEvent(ReplySeverity.Error, code, [], message.Last), time);
                ListEnded(time);
                break;
            case "315" when WhoEnded(message[1], time): break;

            case "367": AddToList(message, 'b', 2); break;
            case "346": AddToList(message, 'I', 2); break;
            case "348": AddToList(message, 'e', 2); break;
            case "728": AddToList(message, message[2] is [var kind, ..] ? kind : 'q', 3); break;
            case "368": ModeListEnded(message[1], 'b', time); break;
            case "347": ModeListEnded(message[1], 'I', time); break;
            case "349": ModeListEnded(message[1], 'e', time); break;
            case "729": ModeListEnded(message[1], message[2] is [var ended, ..] ? ended : 'q', time); break;
            case "761": ToldMetadata(message[1], message[2], message.Last, time); break;
            case "766": ToldMetadata(message[1], message[2], null, time); break;
            case "770": Raise(new MetadataFollowedEvent([.. message.Parameters.Skip(1).SelectMany(p => p.Split(' ', StringSplitOptions.RemoveEmptyEntries))]), time); break;
            case "771" or "772": break;
            case "774": SyncLater(message[1], message[2]); break;
            case "396":
                var shown = message[1];
                _host = shown[(shown.IndexOf('@', StringComparison.Ordinal) + 1)..];
                break;

            // soju says this when the user names we gave it disagree, or for an unknown user. No other nick would help.
            case "432" when !IsRegistered && Bouncer == BouncerKind.Soju: EndFor(SessionEnd.LoginFailed, message, code, time); break;
            case "432": NickRefused(message, isTaken: false, time); break;
            case "433" or "436": NickRefused(message, isTaken: true, time); break;

            // Servers have four numbers for not letting us change nick, and use 437 for channels too.
            case "437" when !Rules.IsChannel(message[1]) || IsJoined(message[1]): NickRefused(message, isTaken: true, time); break;
            case "435" or "438" or "447" when IsAskingForNick: NickRefused(message, isTaken: true, time); break;

            // Ergo's refusal of a nick that isn't the account's name.
            case "400" when message[1].Equals("NICK", StringComparison.OrdinalIgnoreCase) && IsAskingForNick:
                NickRefused(message, isTaken: true, time);
                break;

            // It doesn't know capabilities, so it has no secure port to tell of either.
            case "421" when _heldSince is not null && message[1].Equals("CAP", StringComparison.OrdinalIgnoreCase): Introduce(); break;

            case "464" when !IsRegistered: EndFor(SessionEnd.ServerPasswordRefused, message, code, time); break;

            // From behind a bouncer it is the network that banned the bouncer, which is still there for us.
            case "465" when !(IsRegistered && IsBouncer): EndFor(SessionEnd.Banned, message, code, time); break;

            case "900":
                if (_login is not null)
                {
                    if (_loginAsked is not null && _account == message[2])
                    {
                        // It was asked for, so say so even when nothing changed.
                        Raise(new OwnAccountChangedEvent(_account), time);
                    }

                    _loggedInAs = message[2];
                }

                SetOwnAccount(message[2], time);
                break;
            case "901": SetOwnAccount(null, time); break;
            case "903": LoginSucceeded(message.Last, time); break;

            // Logged in already, on servers that allow it only once. Before being let in it proves nothing.
            case "907" when IsRegistered && _login is not null:
                _login = null;
                if (_loginAsked is not null && !string.Equals(_account, _details?.Account, StringComparison.OrdinalIgnoreCase))
                {
                    LoginFailed(LoginFailure.Refused, message.Last, time);
                    break;
                }

                _loginSettled = true;
                Raise(new ServerReplyEvent(ReplySeverity.Info, code, [], message.Last), time);
                AnswerLogin();
                break;
            case "902" or "904" or "905" or "906" or "907": LoginRefused(code, message.Last, time); break;
            case "908":
                _methodsNamed = [.. message[1].Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)];
                break;

            // A friend left before we asked about them. The end comes after it. What the user just said to them didn't arrive either.
            case "401" when IsAsking(message[1]):
                _ = Undelivered(LabelOf(message, context), message[1], message.Last, time);
                break;

            // Before failed joins: some of these mean either, and a message we just sent there is the likelier cause.
            case "401" or "402" or "403" or "404" or "407" or "408" or "411" or "412" or "413" or "414" or "415"
                or "439" or "477" or "486" or "489" or "492" or "531" or "707" or "716"
                when Undelivered(LabelOf(message, context), message[1], message.Last, time) || WasOnlyTyping(message):
                break;

            case "470" when Rules.IsChannel(message[1]) && Rules.IsChannel(message[2]):
                Raise(new ChannelForwardedEvent(message[1], message[2], message.Last), time);
                break;

            case "403" or "405" or "437" or "439" or "448" or "470" or "471" or "473" or "474" or "475" or "476" or "477" or "479" or "480"
                or "485" or "488" or "489" or "500" or "520" or "524" or "926"
                when Rules.IsChannel(message[1]) && !IsJoined(message[1]) && LabelOf(message, context) is null:
                Raise(new JoinFailedEvent(message[1], code, message.Last), time);
                break;

            // Any other refusal that carries a message's label is about that message.
            case ['4' or '5', ..] when LabelOf(message, context) is { } label && Undelivered(label, "", message.Last, time): break;

            // Something that only this server has in its answers.
            case not "318" when code[0] == '3' && IsAsking(message[1]) && IsWhois(message): break;

            default:
                var subject = message.Parameters.Length > 2 ? message.Parameters[1..^1] : [];
                Raise(
                    new ServerReplyEvent(code[0] is '4' or '5' ? ReplySeverity.Error : ReplySeverity.Info, code, subject, message.Last),
                    time);
                break;
        }
    }

    [GeneratedRegex(@"^\[\+[^\]]*\] ?", RegexOptions.CultureInvariant)]
    private static partial Regex ListedModes();

    private void EndFor(SessionEnd reason, IrcMessage message, string code, DateTimeOffset time, string? command = null)
    {
        _isEnding = true;
        Raise(new ServerReplyEvent(ReplySeverity.Error, code, [], message.Last) { Command = command is "*" or "" ? null : command }, time);
        _effects.Add(new EndEffect(reason, message.Last));
    }

    private void ToldTopic(string name, string? topic, DateTimeOffset time)
    {
        topic = Readable(ChannelName(name), topic);
        if (_channels.TryGet(name, out var channel))
        {
            channel.Topic = topic;
        }

        Raise(new TopicEvent(ChannelName(name), topic, null, IsNew: false), time);
    }

    // FAIL command code context... :description
    private void StandardReply(IrcMessage message, Context context, DateTimeOffset time)
    {
        var command = message[0].ToUpperInvariant();
        var code = message[1].ToUpperInvariant();
        var details = message.Parameters.Length > 3 ? message.Parameters[2..^1] : [];
        var severity = message.Command.ToUpperInvariant() switch
        {
            "FAIL" => ReplySeverity.Error,
            "WARN" => ReplySeverity.Warning,
            _ => ReplySeverity.Info,
        };
        var label = LabelOf(message, context);
        if (severity == ReplySeverity.Error)
        {
            // soju says what is wrong, and only beside that with what.
            var problem = command == "BOUNCER" && code.EndsWith("_ATTRIBUTE", StringComparison.Ordinal) && !details.IsEmpty
                ? $"{message.Last} ({details[^1]})" : message.Last;
            if (RequestRefused(command, label, code, problem)
                || (command == "BATCH" && LongMessageRefused(label, message.Last, time))
                || ((label is not null || command is "PRIVMSG" or "NOTICE")
                    && Undelivered(label, details.IsEmpty ? "" : details[0], message.Last, time)))
            {
                return;
            }

            if (command == "METADATA" && WasOnlyFollowing(code, details))
            {
                return;
            }

            if (command == "NICK" && IsAskingForNick)
            {
                NickRefused(message, isTaken: true, time);
                return;
            }

            if (code == "ACCOUNT_REQUIRED" && !IsRegistered)
            {
                EndFor(SessionEnd.LoginFailed, message, code, time, command);
                return;
            }

            if (command == "JOIN" && !details.IsEmpty && Rules.IsChannel(details[0]) && !IsJoined(details[0]))
            {
                var detail = code == "CHANNEL_RENAMED" && details.Length > 1 && Rules.IsChannel(details[1])
                    && !message.Last.Split(' ').Any(word => Same(word, details[1]) || Same(word.TrimEnd('.', ',', ':', ';', '!', '?'), details[1]))
                    ? $"{message.Last} ({details[1]})" : message.Last;
                Raise(new JoinFailedEvent(details[0], code, detail), time);
                return;
            }
        }

        Raise(new ServerReplyEvent(severity, code, details, message.Last) { Command = command is "*" or "" ? null : command }, time);
    }

    private int _greetingWeight;

    private void ForgetGreeting()
    {
        _motd.Clear();
        _greetingWeight = 0;
    }

    // ---- The network's list of channels, which can be endless. It is only taken when it was asked for here.

    private int _listsAsked;
    private long _listAt;

    private bool IsListing => _listsAsked > 0 && _options.Clock.GetElapsedTime(_listAt) < ListWithin;

    private void LeavingToList(ImmutableArray<IrcMessage> lines)
    {
        if (lines.Any(l => l.Command.Equals("LIST", StringComparison.OrdinalIgnoreCase)))
        {
            (_listsAsked, _listAt) = (IsListing ? _listsAsked + 1 : 1, _options.Clock.GetTimestamp());
        }
    }

    private void ListEnded(DateTimeOffset time)
    {
        _listsAsked = Math.Max(_listsAsked - 1, 0);
        Raise(new ListEndedEvent(), time);
    }

    // ---- Lists of bans and the like, gathered into one answer.

    private sealed class ModeList
    {
        public ImmutableArray<ChannelListEntry>.Builder Entries { get; } = ImmutableArray.CreateBuilder<ChannelListEntry>();

        public int Size { get; set; }

        public bool IsWhole { get; set; } = true;
    }

    private readonly Dictionary<(string Channel, char Mode), ModeList> _modeLists = [];

    /// <summary>About how many bytes they take together.</summary>
    private int _listSize;

    private void AddToList(IrcMessage message, char mode, int at)
    {
        var key = (Rules.CaseMapping.Fold(message[1]), mode);
        if (!_modeLists.TryGetValue(key, out var list))
        {
            if (_modeLists.Count >= MostModeLists)
            {
                _modeLists.Clear();
                _listSize = 0;
            }

            _modeLists[key] = list = new ModeList();
        }

        var size = 100 + (2 * LengthOf(message));
        if (list.Entries.Count >= MostListEntries || _listSize + size > MostListed)
        {
            list.IsWhole = false;
            return;
        }

        list.Size += size;
        _listSize += size;

        // Old servers give only the mask.
        list.Entries.Add(new ChannelListEntry(message[at], NullIfStar(message[at + 1]), UnixTime(message[at + 2])));
    }

    private void ModeListEnded(string channel, char mode, DateTimeOffset time)
    {
        _modeLists.Remove((Rules.CaseMapping.Fold(channel), mode), out var list);
        _listSize -= list?.Size ?? 0;
        Raise(new ChannelListEvent(ChannelName(channel), mode, list?.Entries.ToImmutable() ?? []) { IsWhole = list?.IsWhole != false }, time);
    }

    // ---- Whois, gathered from several replies into one answer.

    /// <summary>What they weigh together.</summary>
    private int _whoisWeight;

    private sealed class WhoisBuilder(string nick)
    {
        public int Weight { get; set; }

        public UserInfo User { get; set; } = new(nick);

        public string? Server { get; set; }

        public List<string> Channels { get; } = [];

        public TimeSpan? Idle { get; set; }

        public DateTimeOffset? SignedOn { get; set; }

        public string? AwayReason { get; set; }

        public bool IsOperator { get; set; }

        public bool IsSecure { get; set; }

        public List<string> Other { get; } = [];
    }

    private bool IsWhois(IrcMessage message) => _whois.ContainsKey(Rules.CaseMapping.Fold(message[1]));

    private void AddToWhois(IrcMessage message, string code)
    {
        var whois = _whois[Rules.CaseMapping.Fold(message[1])];
        if (_whoisWeight >= MostWhoisWeight)
        {
            return;
        }

        whois.Weight += Weight(message);
        _whoisWeight += Weight(message);
        switch (code)
        {
            case "311":
                whois.User = whois.User with { Nick = message[1], User = message[2], Host = message[3], RealName = message.Last };
                break;
            case "312": whois.Server = message[2]; break;
            case "313":
                whois.IsOperator = true;
                whois.User = whois.User with { IsServerOperator = true };
                break;
            case "335" when Rules.BotMode is not null:
                whois.User = whois.User with { IsBot = true };
                goto default;
            case "317":
                if (long.TryParse(message[2], NumberStyles.None, CultureInfo.InvariantCulture, out var idle) && idle < int.MaxValue)
                {
                    whois.Idle = TimeSpan.FromSeconds(idle);
                }

                whois.SignedOn = UnixTime(message[3]);
                break;
            case "319":
                whois.Channels.AddRange(
                message.Last.Split(' ', StringSplitOptions.RemoveEmptyEntries).Take(MostWhoisChannels - whois.Channels.Count)); break;
            case "330": whois.User = whois.User with { Account = message[2] }; break;
            case "671" or "275": whois.IsSecure = true; break;
            case "301":
                whois.AwayReason = message.Last;
                whois.User = whois.User with { IsAway = true };
                break;
            default:
                // In words that differ between servers, and a number alone is no address.
                if (code is "338" or "378" && message.Parameters.Skip(2).SelectMany(p => p.Split(' ')).Where(w => w.AsSpan().ContainsAny('.', ':'))
                    .Select(w => IPAddress.TryParse(w, out var found) ? found : null).FirstOrDefault(a => a is not null) is { } address)
                {
                    whois.User = whois.User with { Address = address };
                }

                if (whois.Other.Count < MostWhoisLines)
                {
                    whois.Other.Add(string.Join(' ', message.Parameters.Skip(2)));
                }

                break;
        }
    }

    private void WhoisEnded(string nick, DateTimeOffset time)
    {
        var isKnown = _whois.Remove(Rules.CaseMapping.Fold(nick), out var whois);
        _whoisWeight -= whois?.Weight ?? 0;
        if (IsAsking(nick))
        {
            if (isKnown)
            {
                ToldOfFriend(whois!.AwayReason, time);
            }

            _asking = null;
            return;
        }

        if (isKnown && whois is not null)
        {
            Raise(
                new WhoisEvent
                {
                    User = whois.AwayReason is { } reason ? whois.User with { Away = ToldAway(whois.User.Nick, reason, time) } : whois.User,
                    Server = whois.Server,
                    Channels = [.. whois.Channels],
                    Idle = whois.Idle,
                    SignedOn = whois.SignedOn,
                    AwayReason = whois.AwayReason,
                    IsOperator = whois.IsOperator,
                    IsSecure = whois.IsSecure,
                    Other = [.. whois.Other],
                },
                time);
        }
    }
}
