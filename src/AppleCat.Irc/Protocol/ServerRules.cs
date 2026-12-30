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

namespace AppleCat.Irc.Protocol;

/// <summary>What a server says about itself in its ISUPPORT (005) replies, with the usual defaults until it does.</summary>
public sealed partial class ServerRules
{
    // More than this makes a line that is too long anyway.
    private const int MostModesPerLine = 20;

    private readonly ImmutableDictionary<string, string> _tokens;

    private ServerRules(ImmutableDictionary<string, string> tokens)
    {
        _tokens = tokens;

        // Ergo has it that way: for programs that don't know better, only A to Z have two cases.
        CaseMapping = tokens.ContainsKey("UTF8MAPPING") ? CaseMapping.Unicode : CaseMapping.FromName(Text("CASEMAPPING", "rfc1459"));
        ChannelTypes = Text("CHANTYPES", "#&");
        (StatusModes, StatusSymbols) = ParsePrefix(Text("PREFIX", "(ov)@+"));
        var kinds = Text("CHANMODES", "beI,k,l,imnpst").Split(',');
        ListModes = Kind(kinds, 0);
        SettingModes = Kind(kinds, 1);
        SettingWhenAddedModes = Kind(kinds, 2);
        StatusMessageSymbols = Text("STATUSMSG", "");
        NetworkName = tokens.GetValueOrDefault("NETWORK");
        NickLength = Number("NICKLEN");
        TopicLength = Number("TOPICLEN");
        NetworkIcon = tokens.GetValueOrDefault("DRAFT/ICON") ?? tokens.GetValueOrDefault("ICON");
        LineLength = Math.Clamp(Number("LINELEN") ?? 512, 512, 16384);
        HasMonitor = tokens.ContainsKey("MONITOR");
        HasWatch = tokens.ContainsKey("WATCH");
        HasWhox = tokens.ContainsKey("WHOX");
        WatchLimit = Number(HasMonitor ? "MONITOR" : "WATCH") ?? (HasMonitor || HasWatch ? int.MaxValue : 100);
        HistoryLimit = Number("CHATHISTORY");
        HistoryPoints = [.. Text("MSGREFTYPES", "msgid,timestamp").Split(',')];
        IsUtf8Only = tokens.ContainsKey("UTF8ONLY");
        ModesPerLine = tokens.ContainsKey("MODES") ? Math.Min(Number("MODES") ?? MostModesPerLine, MostModesPerLine) : 3;
        KickLength = Number("KICKLEN");
        AwayLength = Number("AWAYLEN");
        BotMode = Text("BOT", "") is [var bot] ? bot : null;
        ListFilters = Text("ELIST", "").ToUpperInvariant();

        // Nefarious has the other name for it.
        var extended = (tokens.GetValueOrDefault("EXTBAN") ?? Text("EXTBANS", "")).Split(',', 2);
        (ExtendedBanPrefix, ExtendedBanKinds) = extended.Length == 2 ? (extended[0], extended[1]) : ("", "");
        AccountBanName = Text("ACCOUNTEXTBAN", "").Split(',')[0] is { Length: > 0 } name ? name

            // Before there was a way to say it, these were the ones: Solanum and UnrealIRCd, and InspIRCd.
            : ExtendedBanPrefix is "$" or "~" && ExtendedBanKinds.Contains('a', StringComparison.Ordinal) ? "a"
            : ExtendedBanPrefix.Length == 0 && ExtendedBanKinds.Contains('R', StringComparison.Ordinal) ? "R"
            : null;
    }

    /// <summary>The rules before a server has said anything.</summary>
    public static ServerRules Default { get; } =
        new(ImmutableDictionary.Create<string, string>(StringComparer.Ordinal));

    /// <summary>The same, for a server whose way of comparing names is known from before.</summary>
    public static ServerRules ForCaseMapping(string name) => Default.With(["CASEMAPPING=" + name]);

    /// <summary>Everything the server said, by name.</summary>
    public IReadOnlyDictionary<string, string> Tokens => _tokens;

    /// <summary>Where to send files that are to be shared, or null.</summary>
    public Uri? FileHost => Uri.TryCreate(
        _tokens.GetValueOrDefault("SOJU.IM/FILEHOST") ?? _tokens.GetValueOrDefault("DRAFT/FILEHOST"), UriKind.Absolute, out var place) ? place : null;

    /// <summary>How names are compared.</summary>
    public CaseMapping CaseMapping { get; }

    /// <summary>The characters a channel's name can start with.</summary>
    public string ChannelTypes { get; }

    /// <summary>The modes that give a person a status, highest first, such as "ov".</summary>
    public string StatusModes { get; }

    /// <summary>The symbols shown for <see cref="StatusModes"/>, in the same order, such as "@+".</summary>
    public string StatusSymbols { get; }

    /// <summary>Channel modes that are lists, such as bans.</summary>
    public string ListModes { get; }

    /// <summary>Channel modes that always have a value, such as the key.</summary>
    public string SettingModes { get; }

    /// <summary>Channel modes that have a value only when added, such as the limit.</summary>
    public string SettingWhenAddedModes { get; }

    /// <summary>Symbols that can go before a channel to reach only people with that status.</summary>
    public string StatusMessageSymbols { get; }

    /// <summary>The network's name.</summary>
    public string? NetworkName { get; }

    /// <summary>The address of a picture for the network, which may have {size} in it for the width that is wanted.</summary>
    public string? NetworkIcon { get; }

    /// <summary>The longest nick allowed.</summary>
    public int? NickLength { get; }

    /// <summary>The longest topic allowed.</summary>
    public int? TopicLength { get; }

    /// <summary>The longest line in bytes, with its ending and without tags.</summary>
    public int LineLength { get; }

    /// <summary>The server can say when people come and go.</summary>
    public bool HasMonitor { get; }

    /// <summary>The server can say the same in an older way.</summary>
    public bool HasWatch { get; }

    /// <summary>WHO can be asked for particular details.</summary>
    public bool HasWhox { get; }

    /// <summary>How many people it watches for at once.</summary>
    public int WatchLimit { get; }

    /// <summary>The most messages of history it gives at once, or null when it has no limit.</summary>
    public int? HistoryLimit { get; }

    /// <summary>What history can be counted from: "msgid", "timestamp" or both.</summary>
    public ImmutableHashSet<string> HistoryPoints { get; }

    /// <summary>The server refuses text that isn't UTF-8.</summary>
    public bool IsUtf8Only { get; }

    /// <summary>How many modes with a value fit in one MODE command.</summary>
    public int ModesPerLine { get; }

    /// <summary>The longest reason for a kick.</summary>
    public int? KickLength { get; }

    /// <summary>The longest reason for being away.</summary>
    public int? AwayLength { get; }

    /// <summary>The mode that a bot sets on itself to say that it is one.</summary>
    public char? BotMode { get; }

    /// <summary>
    /// What a list of channels can be narrowed down by, as letters: U is the number of people
    /// (<c>LIST &gt;10</c>), M a mask, N a mask to leave out, C and T the ages of channel and topic.
    /// </summary>
    public string ListFilters { get; }

    /// <summary>What goes before the letter of a special kind of ban, such as "~". It can be empty.</summary>
    public string ExtendedBanPrefix { get; }

    /// <summary>The letters of the server's special kinds of ban.</summary>
    public string ExtendedBanKinds { get; }

    /// <summary>The name of the kind of ban that goes by account, or null where there is none.</summary>
    public string? AccountBanName { get; }

    /// <summary>How many channels of a type, such as '#', we can be in, or null when the server doesn't say.</summary>
    public int? ChannelLimit(char type) => Limit("CHANLIMIT", names => names.Contains(type, StringComparison.Ordinal));

    /// <summary>How many targets one command can have, or null when the server doesn't say.</summary>
    public int? TargetLimit(string command) => Limit("TARGMAX", name => name.Equals(command, StringComparison.OrdinalIgnoreCase));

    /// <summary>True for a channel's name, false for a person's.</summary>
    public bool IsChannel(string name) => !string.IsNullOrEmpty(name) && ChannelTypes.Contains(name[0], StringComparison.Ordinal);

    /// <summary>True when the server passes on a reaction and the message it refers to.</summary>
    public bool AllowsReactions => AllowsTag("draft/react") && (AllowsTag("reply") || AllowsTag("draft/reply"));

    /// <summary>True when the server passes on a tag between programs. Its name goes without the +.</summary>
    public bool AllowsTag(string name)
    {
        // A list of refused ones, where * is all and -name is an exception to that.
        var refused = Text("CLIENTTAGDENY", "").Split(',');
        return !refused.Contains(name) && (!refused.Contains("*") || refused.Contains("-" + name));
    }

    // Far more than any server has, so that none can fill our memory.
    private const int MostTokens = 1000;

    /// <summary>The rules after one more 005 reply. Takes only its tokens, not the nick or the closing text.</summary>
    internal ServerRules With(IEnumerable<string> tokens)
    {
        var all = _tokens.ToBuilder();
        foreach (var token in tokens)
        {
            if (token.StartsWith('-'))
            {
                all.Remove(token[1..].ToUpperInvariant());
                continue;
            }

            var equals = token.IndexOf('=', StringComparison.Ordinal);
            var name = (equals < 0 ? token : token[..equals]).ToUpperInvariant();
            if (name.Length > 0 && (all.Count < MostTokens || all.ContainsKey(name)))
            {
                all[name] = equals < 0 ? "" : Unescape(token[(equals + 1)..]);
            }
        }

        return new ServerRules(all.ToImmutable());
    }

    private static string Kind(string[] kinds, int index) => index < kinds.Length ? kinds[index] : "";

    private static (string Modes, string Symbols) ParsePrefix(string value)
    {
        var close = value.IndexOf(')', StringComparison.Ordinal);
        if (!value.StartsWith('(') || close < 0 || value.Length - close - 1 != close - 1)
        {
            // Empty means the server has no statuses. Anything else malformed is the same.
            return ("", "");
        }

        return (value[1..close], value[(close + 1)..]);
    }

    // Values write some characters as \x20.
    private static string Unescape(string value)
    {
        if (!value.Contains(@"\x", StringComparison.Ordinal))
        {
            return value;
        }

        var bytes = new List<byte>(value.Length);
        for (var i = 0; i < value.Length; i++)
        {
            if (i + 3 < value.Length && value[i] == '\\' && value[i + 1] == 'x'
                && byte.TryParse(value.AsSpan(i + 2, 2), NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out var b))
            {
                bytes.Add(b);
                i += 3;
            }
            else
            {
                var length = char.IsHighSurrogate(value[i]) && i + 1 < value.Length ? 2 : 1;
                bytes.AddRange(Encoding.UTF8.GetBytes(value.Substring(i, length)));
                i += length - 1;
            }
        }

        return Encoding.UTF8.GetString([.. bytes]);
    }

    // Such as #&:20,+: where nothing after the colon means no limit.
    private int? Limit(string token, Func<string, bool> isIt)
    {
        foreach (var entry in Text(token, "").Split(','))
        {
            var colon = entry.IndexOf(':', StringComparison.Ordinal);
            if (colon > 0 && isIt(entry[..colon]))
            {
                return int.TryParse(entry.AsSpan(colon + 1), NumberStyles.None, CultureInfo.InvariantCulture, out var most) && most > 0 ? most : null;
            }
        }

        return null;
    }

    private string Text(string name, string whenMissing) => _tokens.GetValueOrDefault(name, whenMissing);

    private int? Number(string name) =>
        int.TryParse(_tokens.GetValueOrDefault(name), NumberStyles.None, CultureInfo.InvariantCulture, out var number)
        && number > 0 ? number : null;
}
