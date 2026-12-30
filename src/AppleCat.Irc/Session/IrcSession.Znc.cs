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
using System.Text.RegularExpressions;

namespace AppleCat.Irc.Session;

/// <summary>What bouncers tell of their networks only in words, for people to read.</summary>
internal sealed partial class IrcSession
{
    private const string NetworksMark = "applecat-networks";

    /// <summary>The request for the list that is being answered, and when it was made.</summary>
    private (long Id, long At)? _networksAsked;
    private List<BouncerNetwork>? _networksTold;

    /// <summary>A PONG alone is not proof that a network is gone.</summary>
    private enum TablePart
    {
        Unchecked,
        Start,
        Heading,
        Divider,
        Rows,
        Complete,
        Unclear,
    }

    private TablePart _table;
    private string? _border;

    /// <summary>What soju's own service is asked. Its list of networks doesn't say which are turned off.</summary>
    private const string StatusQuestion = "network status";
    private const string SojuService = "BouncerServ";

    /// <summary>Asks ZNC for its networks.</summary>
    public (long Id, ImmutableArray<SessionEffect> Effects) ListZncNetworks(bool needsAnswer = false) => AskNetworks(needsAnswer, "ZNC", "*status", "ListNetworks");

    /// <summary>Asks soju how each of its networks is doing, turned off ones among them.</summary>
    public (long Id, ImmutableArray<SessionEffect> Effects) ListSojuStatus() =>
        Has("soju.im/bouncer-networks") ? AskNetworks(false, "PRIVMSG", SojuService, StatusQuestion) : throw NotOffered();

    private (long Id, ImmutableArray<SessionEffect> Effects) AskNetworks(bool needsAnswer, params string[] question)
    {
        if (_networksAsked is not null)
        {
            throw new RequestFailedException("BUSY", "Already listing them.");
        }

        var id = ++_lastQuestionId;
        _networksAsked = (id, _options.Clock.GetTimestamp());
        _networksTold = [];
        _table = needsAnswer ? TablePart.Start : TablePart.Unchecked;
        _border = null;
        Send(SendPriority.Automatic, question[0], question[1], question[2]);

        // A bouncer answers this itself, and in order, so the answer means that the list is over.
        Send(SendPriority.Automatic, "PING", NetworksMark);
        return (id, Take());
    }

    /// <summary>Takes a line of the table. Returns false for anything else that ZNC says.</summary>
    private bool TakeNetworkRow(string sender, string text)
    {
        if (_networksTold is not null && _table == TablePart.Unchecked && sender.Equals(SojuService, StringComparison.OrdinalIgnoreCase))
        {
            return TakeSojuRow(_networksTold, text);
        }

        if (_networksTold is null || sender != "*status")
        {
            return false;
        }

        if (_table != TablePart.Unchecked && text == "No networks")
        {
            _table = _table == TablePart.Start ? TablePart.Complete : TablePart.Unclear;
            return true;
        }

        if (text.StartsWith("+-", StringComparison.Ordinal))
        {
            if (_table != TablePart.Unchecked)
            {
                _border ??= text;
                _table = text != _border || !text.EndsWith("-+", StringComparison.Ordinal) ? TablePart.Unclear : _table switch
                {
                    TablePart.Start => TablePart.Heading,
                    TablePart.Divider => TablePart.Rows,
                    TablePart.Rows when _networksTold.Count > 0 => TablePart.Complete,
                    _ => TablePart.Unclear,
                };
            }

            return true;
        }

        if (!text.StartsWith('|') || !text.EndsWith('|'))
        {
            if (_table is TablePart.Heading or TablePart.Divider or TablePart.Rows || (_table != TablePart.Unchecked && text.StartsWith('|')))
            {
                _table = TablePart.Unclear;
            }

            return false;
        }

        // The headings and Yes and No are in the user's language. But only a network has a number
        // of channels, or nothing at all there when ZNC isn't connected to it.
        var cells = text.Trim('|').Split('|', StringSplitOptions.TrimEntries);
        if (_table == TablePart.Heading && cells.Length == 5 && cells.All(c => c.Length > 0) && !cells[4].All(char.IsAsciiDigit))
        {
            _table = TablePart.Divider;
        }
        else if (cells is [{ Length: > 0 } name, _, var server, _, var channels] && channels.All(char.IsAsciiDigit)
            && _table is TablePart.Unchecked or TablePart.Rows)
        {
            var attributes = ImmutableSortedDictionary<string, string>.Empty.Add("name", name).Add("state", channels.Length > 0 ? "connected" : "disconnected");
            _networksTold.Add(new BouncerNetwork(name, server.Length > 0 ? attributes.Add("server", server) : attributes));
        }
        else if (_table != TablePart.Unchecked)
        {
            _table = TablePart.Unclear;
        }

        return true;
    }

    /// <summary>Takes "name (address) [connected as nick]: details". The address is there only when the name is another.</summary>
    private static bool TakeSojuRow(List<BouncerNetwork> networks, string text)
    {
        var match = SojuRow().Match(text);
        if (match.Success)
        {
            var states = match.Groups["states"].Value.Split(", ");
            var name = match.Groups["name"].Value;
            networks.Add(new BouncerNetwork(name, ImmutableSortedDictionary<string, string>.Empty.Add("name", name)
                .Add("state", states.Contains("disabled") ? "disabled" : states[0].Split(' ')[0])));
        }

        return match.Success || text.StartsWith("No network configured", StringComparison.Ordinal);
    }

    /// <summary>Our own question comes back from servers that repeat what we send. Nobody typed it.</summary>
    private bool TakeOwnQuestion(string target, string text) =>
        _networksTold is not null && text == StatusQuestion && target.Equals(SojuService, StringComparison.OrdinalIgnoreCase);

    [GeneratedRegex(@"^(?<name>.+?)(?: \([^()]*\))? \[(?<states>(?:(?:connected(?: as [^,\]]+)?|disabled|disconnected|current)(?:, )?)+)\](?:: .*)?$", RegexOptions.CultureInvariant, matchTimeoutMilliseconds: 1000)]
    private static partial Regex SojuRow();

    private void AnswerNetworks(string? code = null, string detail = "")
    {
        if (_networksAsked is { } asked)
        {
            if (code is null && _table is not (TablePart.Unchecked or TablePart.Complete))
            {
                (code, detail) = ("INCOMPLETE", "ZNC didn't send a complete list of networks.");
            }

            ImmutableArray<IrcEvent> found = code is null ? [.. _networksTold!.Select(n => new BouncerNetworkEvent(n, IsRemoved: false) { Time = Now })] : [];
            (_networksAsked, _networksTold) = (null, null);
            _effects.Add(new AnswerEffect(asked.Id, found, IsEnd: true, code, detail));
        }
    }

    private void GiveUpOnNetworks()
    {
        if (_networksAsked is { } asked && _options.Clock.GetElapsedTime(asked.At) > AnswerQuestionWithin)
        {
            AnswerNetworks("TIMEOUT", "The bouncer didn't answer.");
        }
    }
}
