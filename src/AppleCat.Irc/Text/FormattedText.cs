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

/// <summary>A colour in a message: one of the numbered ones (0 to 98), or an exact one.</summary>
public readonly record struct TextColor
{
    private TextColor(int value, bool isExact)
    {
        Value = value;
        IsExact = isExact;
    }

    /// <summary>The colour's number, or red, green and blue as 0xRRGGBB when <see cref="IsExact"/>.</summary>
    public int Value { get; }

    /// <summary>True for red, green and blue; false for a number.</summary>
    public bool IsExact { get; }

    /// <summary>A numbered colour.</summary>
    public static TextColor Numbered(int number) => new(number, false);

    /// <summary>An exact colour.</summary>
    public static TextColor Exact(int rgb) => new(rgb, true);
}

/// <summary>How a piece of text looks.</summary>
public readonly record struct TextStyle(
    bool Bold = false,
    bool Italic = false,
    bool Underline = false,
    bool Strikethrough = false,
    bool Monospace = false,
    bool Reversed = false,
    TextColor? Foreground = null,
    TextColor? Background = null);

/// <summary>Text that looks the same throughout.</summary>
public sealed record TextSpan(string Text, TextStyle Style);

/// <summary>Reads and removes the formatting characters in IRC text.</summary>
public static class FormattedText
{
    internal const char Bold = '\x02';
    internal const char Color = '\x03';
    internal const char HexColor = '\x04';
    internal const char Reset = '\x0F';
    internal const char Monospace = '\x11';
    internal const char Reverse = '\x16';
    internal const char Italic = '\x1D';
    internal const char Strikethrough = '\x1E';
    internal const char Underline = '\x1F';

    /// <summary>The text in pieces, each with its look. Text without formatting is one piece; empty text is none.</summary>
    public static ImmutableArray<TextSpan> Parse(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        var spans = ImmutableArray.CreateBuilder<TextSpan>();
        var style = default(TextStyle);
        var run = new StringBuilder();
        var runStyle = style;
        for (var i = 0; i < text.Length;)
        {
            var length = CodeLength(text, i);
            if (length == 0)
            {
                if (run.Length > 0 && runStyle != style)
                {
                    spans.Add(new TextSpan(run.ToString(), runStyle));
                    run.Clear();
                }

                runStyle = style;
                run.Append(text[i++]);
                continue;
            }

            style = Apply(style, text.AsSpan(i, length));
            i += length;
        }

        if (run.Length > 0)
        {
            spans.Add(new TextSpan(run.ToString(), runStyle));
        }

        return spans.ToImmutable();
    }

    /// <summary>The text alone, for speaking, searching and logging.</summary>
    public static string Strip(string text)
    {
        ArgumentNullException.ThrowIfNull(text);
        if (!text.AsSpan().ContainsAnyInRange('\x01', '\x1F'))
        {
            return text;
        }

        var plain = new StringBuilder(text.Length);
        for (var i = 0; i < text.Length;)
        {
            var length = CodeLength(text, i);
            if (length == 0)
            {
                plain.Append(text[i++]);
            }

            i += length;
        }

        return plain.ToString();
    }

    /// <summary>How many characters the formatting code at an index takes, or 0 when there is none.</summary>
    internal static int CodeLength(string text, int index)
    {
        switch (text[index])
        {
            case Bold or Reset or Monospace or Reverse or Italic or Strikethrough or Underline:
                return 1;
            case Color:
                return ColorLength(text, index, char.IsAsciiDigit, 1, 2);
            case HexColor:
                return ColorLength(text, index, char.IsAsciiHexDigit, 6, 6);
            default:
                return 0;
        }
    }

    internal static TextStyle Apply(TextStyle style, ReadOnlySpan<char> code)
    {
        switch (code[0])
        {
            case Bold: return style with { Bold = !style.Bold };
            case Italic: return style with { Italic = !style.Italic };
            case Underline: return style with { Underline = !style.Underline };
            case Strikethrough: return style with { Strikethrough = !style.Strikethrough };
            case Monospace: return style with { Monospace = !style.Monospace };
            case Reverse: return style with { Reversed = !style.Reversed };
            case Reset: return default;
        }

        var exact = code[0] == HexColor;
        var colors = code[1..];
        if (colors.IsEmpty)
        {
            return style with { Foreground = null, Background = null };
        }

        var comma = colors.IndexOf(',');
        style = style with { Foreground = ReadColor(comma < 0 ? colors : colors[..comma], exact) };
        return comma < 0 ? style : style with { Background = ReadColor(colors[(comma + 1)..], exact) };
    }

    private static int ColorLength(string text, int start, Func<char, bool> isDigit, int fewest, int most)
    {
        var end = start + 1;
        var foreground = Digits(end);
        if (foreground == 0)
        {
            return 1;
        }

        end += foreground;
        if (end < text.Length && text[end] == ',')
        {
            var background = Digits(end + 1);
            if (background > 0)
            {
                end += 1 + background;
            }
        }

        return end - start;

        int Digits(int from)
        {
            var count = 0;
            while (count < most && from + count < text.Length && isDigit(text[from + count]))
            {
                count++;
            }

            return count < fewest ? 0 : count;
        }
    }

    // Colour 99 means the reader's normal colour.
    private static TextColor? ReadColor(ReadOnlySpan<char> digits, bool exact)
    {
        if (exact)
        {
            return TextColor.Exact(int.Parse(digits, NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture));
        }

        var number = int.Parse(digits, NumberStyles.None, CultureInfo.InvariantCulture);
        return number == 99 ? null : TextColor.Numbered(number);
    }
}
