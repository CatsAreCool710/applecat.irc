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
using System.Text;

namespace AppleCat.Irc.Text;

/// <summary>Turns lines into text. IRC never says which encoding a line is in.</summary>
public static class TextEncodings
{
    private static readonly UTF8Encoding PlainUtf8 = new(encoderShouldEmitUTF8Identifier: false);

    /// <summary>UTF-8, without a mark at the start.</summary>
    public static Encoding Utf8 => PlainUtf8;

    /// <summary>What a line that isn't UTF-8 is most likely in.</summary>
    public static Encoding Western => Get("windows-1252");

    /// <summary>
    /// An encoding by name, such as <c>windows-1251</c> or <c>koi8-r</c>. Throws when there is none.
    /// What it doesn't have becomes a question mark. Left to itself it takes something similar, and
    /// for some symbols that is the end of a line.
    /// </summary>
    public static Encoding Get(string name) =>
        CodePagesEncodingProvider.Instance.GetEncoding(name, EncoderFallback.ReplacementFallback, DecoderFallback.ReplacementFallback)
        ?? Encoding.GetEncoding(name, EncoderFallback.ReplacementFallback, DecoderFallback.ReplacementFallback);

    /// <summary>What servers cut lines to where they agreed to nothing else, without the end of the line.</summary>
    private const int MostInOldLine = 510;

    /// <summary>Whether this is the first part of a character, and not all of it.</summary>
    private static bool IsBegun(ReadOnlySpan<byte> bytes) => Rune.DecodeFromUtf8(bytes, out _, out _) == OperationStatus.NeedMoreData;

    /// <summary>Tags are always in UTF-8. The rest is read as UTF-8 if valid, and otherwise in the fallback.</summary>
    public static string Decode(ReadOnlySpan<byte> line, Encoding fallback)
    {
        ArgumentNullException.ThrowIfNull(fallback);
        var tags = line.StartsWith("@"u8) ? line.IndexOf((byte)' ') + 1 : 0;
        var text = DecodeText(line[tags..], fallback, mayBeCut: true);
        return tags == 0 ? text : PlainUtf8.GetString(line[..tags]) + text;
    }

    /// <summary>Writes one part of a line. Some encodings turn symbols into line ends.</summary>
    internal static byte[] EncodeText(string text, Encoding encoding)
    {
        var bytes = encoding.GetBytes(text);
        for (var i = 0; i < bytes.Length; i++)
        {
            if (bytes[i] is 0 or 10 or 13)
            {
                bytes[i] = (byte)'?';
            }
        }

        return bytes;
    }

    internal static string DecodeText(ReadOnlySpan<byte> line, Encoding fallback, bool mayBeCut)
    {
        if (System.Text.Unicode.Utf8.IsValid(line))
        {
            return PlainUtf8.GetString(line);
        }

        if (!mayBeCut)
        {
            return fallback.GetString(line);
        }

        // A server may have cut a long line in the middle of a character. The rest is still good.
        // Other characters show that it is UTF-8, which text in another encoding hardly ever is.
        for (var cut = 1; cut <= 3 && cut < line.Length; cut++)
        {
            var whole = line[..^cut];
            if (IsBegun(line[^cut..]) && System.Text.Unicode.Utf8.IsValid(whole) && (whole.ContainsAnyInRange((byte)0x80, (byte)0xFF) || line.Length >= MostInOldLine))
            {
                return PlainUtf8.GetString(whole);
            }
        }

        return fallback.GetString(line);
    }
}
