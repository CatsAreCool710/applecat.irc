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

namespace AppleCat.Irc.Text;

/// <summary>What to put at the end of a piece of a line that goes on in the next message, and at the start of that one.</summary>
public sealed record SplitMarks(string AtEnd, string AtStart)
{
    /// <summary>No marks.</summary>
    public static SplitMarks None { get; } = new("", "");
}

/// <summary>
/// Breaks text into pieces that fit an IRC line. It breaks at line ends and otherwise between
/// words where it can, never inside a character or a color code, and carries formatting over.
/// </summary>
public static class MessageSplitter
{
    /// <summary>Splits text into pieces of at most so many bytes. Blank lines are left out.</summary>
    public static ImmutableArray<string> Split(string text, int maxBytes, Encoding? encoding = null, SplitMarks? marks = null) =>
        Split(text, maxBytes, encoding, repeatsFormatting: true, marks);

    internal static ImmutableArray<string> Split(string text, int maxBytes, Encoding? encoding, bool repeatsFormatting, SplitMarks? marks = null)
    {
        ArgumentNullException.ThrowIfNull(text);
        ArgumentOutOfRangeException.ThrowIfLessThan(maxBytes, 64);
        encoding ??= Encoding.UTF8;
        marks ??= SplitMarks.None;
        if (encoding.GetByteCount(marks.AtStart) + encoding.GetByteCount(marks.AtEnd) > maxBytes / 4)
        {
            // Too long to leave enough room for the text.
            marks = SplitMarks.None;
        }

        var pieces = ImmutableArray.CreateBuilder<string>();
        foreach (var line in text.Replace("\0", "", StringComparison.Ordinal).Split(["\r\n", "\r", "\n"], StringSplitOptions.None))
        {
            if (!string.IsNullOrWhiteSpace(FormattedText.Strip(line)))
            {
                SplitLine(line, maxBytes, encoding, repeatsFormatting, marks, pieces);
            }
        }

        return pieces.ToImmutable();
    }

    private static void SplitLine(
        string line, int maxBytes, Encoding encoding, bool repeatsFormatting, SplitMarks marks, ImmutableArray<string>.Builder pieces)
    {
        var style = default(TextStyle);
        var start = 0;
        while (start < line.Length)
        {
            var opening = (start > 0 ? marks.AtStart : "") + (repeatsFormatting ? Opening(style, line[start]) : "");
            var used = encoding.GetByteCount(opening);

            // Each letter is at least a byte, so more of them than there is room for don't need counting.
            var most = marks.AtEnd.Length == 0 || (line.Length - start <= maxBytes && used + encoding.GetByteCount(line.AsSpan(start)) <= maxBytes)
                ? maxBytes : maxBytes - encoding.GetByteCount(marks.AtEnd);
            var end = start;
            var endStyle = style;
            int spaceEnd = 0;
            var spaceStyle = style;
            while (end < line.Length)
            {
                var code = FormattedText.CodeLength(line, end);
                var length = code > 0 ? code : StringInfo.GetNextTextElementLength(line, end);
                var bytes = encoding.GetByteCount(line.AsSpan(end, length));
                if (used + bytes > most)
                {
                    if (end == start)
                    {
                        // One "character" piled so high with marks that it can't fit whole.
                        while (used + (bytes = encoding.GetByteCount(line.AsSpan(end, RuneLength(line, end)))) <= most)
                        {
                            used += bytes;
                            end += RuneLength(line, end);
                        }
                    }

                    break;
                }

                used += bytes;
                if (code > 0)
                {
                    endStyle = FormattedText.Apply(endStyle, line.AsSpan(end, code));
                }

                end += length;
                if (length == 1 && line[end - 1] == ' ')
                {
                    spaceEnd = end;
                    spaceStyle = endStyle;
                }
            }

            // Break after the last space, unless that leaves the piece less than half full.
            if (end < line.Length && line[end - 1] != ' ' && spaceEnd - start > (end - start) / 2)
            {
                end = spaceEnd;
                endStyle = spaceStyle;
            }

            pieces.Add(opening + line[start..end] + (end < line.Length ? marks.AtEnd : ""));
            start = end;
            style = endStyle;
        }
    }

    private static int RuneLength(string text, int index) =>
        char.IsHighSurrogate(text[index]) && index + 1 < text.Length && char.IsLowSurrogate(text[index + 1]) ? 2 : 1;

    /// <summary>The codes that bring a style back at the start of a piece.</summary>
    private static string Opening(TextStyle style, char next)
    {
        if (style == default)
        {
            return "";
        }

        var codes = new StringBuilder();
        Add(style.Bold, FormattedText.Bold);
        Add(style.Italic, FormattedText.Italic);
        Add(style.Underline, FormattedText.Underline);
        Add(style.Strikethrough, FormattedText.Strikethrough);
        Add(style.Monospace, FormattedText.Monospace);
        Add(style.Reversed, FormattedText.Reverse);
        if (style.Foreground is not null || style.Background is not null)
        {
            // A code has one kind of color, so a mix, which nobody sends, keeps the foreground.
            var exact = (style.Foreground ?? style.Background)!.Value.IsExact;
            var foreground = style.Foreground;
            var background = style.Background is { } b && b.IsExact == exact ? style.Background : null;
            if (exact && foreground is null)
            {
                foreground = TextColor.Exact(0);
            }

            codes.Append(exact ? FormattedText.HexColor : FormattedText.Color).Append(Digits(foreground, exact));
            if (background is not null)
            {
                codes.Append(',').Append(Digits(background, exact));
            }
            else if (next == ',')
            {
                // Bold twice does nothing, and keeps the text's own comma out of the color.
                codes.Append(FormattedText.Bold).Append(FormattedText.Bold);
            }
        }

        return codes.ToString();

        void Add(bool isOn, char code)
        {
            if (isOn)
            {
                codes.Append(code);
            }
        }
    }

    private static string Digits(TextColor? color, bool exact) => exact
        ? color!.Value.Value.ToString("X6", CultureInfo.InvariantCulture)
        : (color?.Value ?? 99).ToString("00", CultureInfo.InvariantCulture);
}
