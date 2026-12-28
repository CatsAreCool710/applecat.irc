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

using System.Buffers;
using System.Collections.Immutable;
using System.Diagnostics.CodeAnalysis;
using System.Text;

namespace AppleCat.Irc.Protocol;

/// <summary>One line of IRC, taken apart: tags, source, command and parameters.</summary>
public sealed class IrcMessage
{
    private static readonly SearchValues<char> NotInTagNames = SearchValues.Create(" ;=\r\n\0");

    internal static readonly ImmutableDictionary<string, string> NoTags =
        ImmutableDictionary.Create<string, string>(StringComparer.Ordinal);

    /// <summary>Makes a message to send.</summary>
    public IrcMessage(string command, params IEnumerable<string> parameters)
        : this(NoTags, null, command, [.. parameters])
    {
    }

    private IrcMessage(
        ImmutableDictionary<string, string> tags, IrcSource? source, string command, ImmutableArray<string> parameters)
    {
        Tags = tags;
        Source = source;
        Command = command;
        Parameters = parameters;
    }

    /// <summary>The message's tags, unescaped. A tag without a value has an empty one.</summary>
    public ImmutableDictionary<string, string> Tags { get; }

    /// <summary>Who sent it, or null when the line doesn't say, which means the server.</summary>
    public IrcSource? Source { get; }

    /// <summary>The command or three-digit reply, as written on the line.</summary>
    public string Command { get; }

    /// <summary>The parameters, without the colon that marks the last one.</summary>
    public ImmutableArray<string> Parameters { get; }

    /// <summary>The parameter at an index, or an empty string when there are fewer.</summary>
    public string this[int index] => index < Parameters.Length ? Parameters[index] : "";

    /// <summary>The last parameter, usually the text, or an empty string when there are none.</summary>
    public string Last => Parameters.IsEmpty ? "" : Parameters[^1];

    /// <summary>The same message with a tag added or replaced.</summary>
    public IrcMessage WithTag(string name, string value) =>
        new(Tags.SetItem(name, value), Source, Command, Parameters);

    /// <summary>A message with everything given, for one put together from others.</summary>
    internal static IrcMessage Make(
        ImmutableDictionary<string, string> tags, IrcSource? source, string command, ImmutableArray<string> parameters) =>
        new(tags, source, command, parameters);

    /// <summary>Writes names and values the way tags are written, as some commands want them.</summary>
    public static string FormatAttributes(IEnumerable<KeyValuePair<string, string>> attributes)
    {
        ArgumentNullException.ThrowIfNull(attributes);
        var text = new StringBuilder();
        foreach (var (name, value) in attributes)
        {
            Require(name.Length > 0 && !name.AsSpan().ContainsAny(NotInTagNames), "A name");
            EscapeTagValue(value, text.Append(text.Length > 0 ? ";" : "").Append(name).Append('='));
        }

        return text.ToString();
    }

    /// <summary>Reads names and values written the way tags are.</summary>
    internal static ImmutableDictionary<string, string> ParseAttributes(string text) => ParseTags(text);

    /// <summary>Reads a line. Returns false when it holds no command.</summary>
    public static bool TryParse(string line, [NotNullWhen(true)] out IrcMessage? message)
    {
        ArgumentNullException.ThrowIfNull(line);
        message = null;
        var rest = line.AsSpan().TrimEnd("\r\n");

        var tags = NoTags;
        if (rest.StartsWith('@'))
        {
            tags = ParseTags(TakeWord(ref rest)[1..]);
        }

        rest = rest.TrimStart(' ');
        IrcSource? source = null;
        if (rest.StartsWith(':'))
        {
            source = IrcSource.Parse(TakeWord(ref rest)[1..].ToString());
        }

        rest = rest.TrimStart(' ');
        var command = TakeWord(ref rest).ToString();
        if (command.Length == 0)
        {
            return false;
        }

        var parameters = ImmutableArray.CreateBuilder<string>();
        while (true)
        {
            rest = rest.TrimStart(' ');
            if (rest.IsEmpty)
            {
                break;
            }

            if (rest[0] == ':')
            {
                parameters.Add(rest[1..].ToString());
                break;
            }

            parameters.Add(TakeWord(ref rest).ToString());
        }

        message = new IrcMessage(tags, source, command, parameters.ToImmutable());
        return true;
    }

    /// <summary>
    /// The message as a line, without its line ending. Throws when a part holds something that
    /// would change the line's meaning, such as a line break, so nothing can smuggle in a command.
    /// </summary>
    public string ToLine()
    {
        var line = new StringBuilder();
        if (!Tags.IsEmpty)
        {
            var mark = '@';
            foreach (var (name, value) in Tags.OrderBy(t => t.Key, StringComparer.Ordinal))
            {
                Require(name.Length > 0 && !name.AsSpan().ContainsAny(NotInTagNames), "A tag's name");
                Require(!value.Contains('\0', StringComparison.Ordinal), "A tag's value");
                line.Append(mark).Append(name);
                if (value.Length > 0)
                {
                    line.Append('=');
                    EscapeTagValue(value, line);
                }

                mark = ';';
            }

            line.Append(' ');
        }

        if (Source is not null)
        {
            var source = Source.ToString();
            Require(source.Length > 0 && !source.AsSpan().ContainsAny(" \r\n\0"), "The source");
            line.Append(':').Append(source).Append(' ');
        }

        Require(Command.Length > 0 && Command.All(char.IsAsciiLetterOrDigit), "The command");
        line.Append(Command);
        for (var i = 0; i < Parameters.Length; i++)
        {
            var parameter = Parameters[i];
            Require(!parameter.AsSpan().ContainsAny("\r\n\0"), "A parameter");
            var needsColon = parameter.Length == 0 || parameter[0] == ':' || parameter.Contains(' ', StringComparison.Ordinal);
            Require(!needsColon || i == Parameters.Length - 1, "A parameter before the last");
            line.Append(needsColon ? " :" : " ").Append(parameter);
        }

        return line.ToString();
    }

    /// <summary>The line, for debugging. It can hold passwords: log it through <see cref="LineRedactor"/>.</summary>
    public override string ToString() => ToLine();

    private static void Require(bool allowed, string what)
    {
        if (!allowed)
        {
            throw new FormatException(what + " holds characters that aren't allowed there.");
        }
    }

    private static ReadOnlySpan<char> TakeWord(ref ReadOnlySpan<char> text)
    {
        var space = text.IndexOf(' ');
        var word = space < 0 ? text : text[..space];
        text = space < 0 ? [] : text[space..];
        return word;
    }

    private static ImmutableDictionary<string, string> ParseTags(ReadOnlySpan<char> text)
    {
        var tags = NoTags.ToBuilder();
        foreach (var range in text.Split(';'))
        {
            var tag = text[range];
            var equals = tag.IndexOf('=');
            var name = equals < 0 ? tag : tag[..equals];
            if (!name.IsEmpty)
            {
                // The specification says the last of a repeated tag counts.
                tags[name.ToString()] = equals < 0 ? "" : UnescapeTagValue(tag[(equals + 1)..]);
            }
        }

        return tags.ToImmutable();
    }

    private static string UnescapeTagValue(ReadOnlySpan<char> value)
    {
        if (!value.Contains('\\'))
        {
            return value.ToString();
        }

        var text = new StringBuilder(value.Length);
        for (var i = 0; i < value.Length; i++)
        {
            if (value[i] != '\\')
            {
                text.Append(value[i]);
            }
            else if (++i < value.Length)
            {
                text.Append(value[i] switch { ':' => ';', 's' => ' ', 'r' => '\r', 'n' => '\n', var other => other });
            }
        }

        return text.ToString();
    }

    private static void EscapeTagValue(string value, StringBuilder line)
    {
        foreach (var c in value)
        {
            _ = c switch
            {
                ';' => line.Append(@"\:"),
                ' ' => line.Append(@"\s"),
                '\\' => line.Append(@"\\"),
                '\r' => line.Append(@"\r"),
                '\n' => line.Append(@"\n"),
                _ => line.Append(c),
            };
        }
    }
}
