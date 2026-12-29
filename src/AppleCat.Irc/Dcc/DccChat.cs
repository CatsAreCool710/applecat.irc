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
using AppleCat.Irc.Text;

namespace AppleCat.Irc.Dcc;

/// <summary>A conversation straight between two people: lines of text over a connection, without a server.</summary>
public sealed class DccChat(Stream connection, Encoding? sending = null, Encoding? fallback = null) : IAsyncDisposable
{
    /// <summary>Reads and writes UTF-8.</summary>
    public DccChat(Stream connection)
        : this(connection, null, null)
    {
    }

    /// <summary>What is longer comes in pieces, so that nobody can fill the memory with one line.</summary>
    public const int LongestLine = 8192;

    private const string ActionStart = "\u0001ACTION ";
    private readonly byte[] _buffer = new byte[LongestLine];
    private readonly SemaphoreSlim _sending = new(1, 1);
    private int _count;
    private bool _isOver;

    /// <summary>The next line, or null when they hung up.</summary>
    public async Task<(string Text, bool IsAction)?> ReadAsync(CancellationToken cancellation)
    {
        while (true)
        {
            var end = _buffer.AsSpan(0, _count).IndexOf((byte)'\n');
            if (end < 0 && (_count == _buffer.Length || (_isOver && _count > 0)))
            {
                end = WholeLetters(_count);
                return Take(end, end);
            }

            if (end >= 0)
            {
                return Take(end, end + 1);
            }

            if (_isOver)
            {
                return null;
            }

            var read = await connection.ReadAsync(_buffer.AsMemory(_count), cancellation).ConfigureAwait(false);
            _isOver = read == 0;
            _count += read;
        }
    }

    /// <summary>Sends text, a line for each one in it.</summary>
    public async Task SayAsync(string text, bool isAction, CancellationToken cancellation)
    {
        ArgumentNullException.ThrowIfNull(text);
        List<byte> lines = [];
        foreach (var line in text.Replace("\0", "", StringComparison.Ordinal).Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries))
        {
            lines.AddRange(TextEncodings.EncodeText(isAction ? $"{ActionStart}{line}\u0001" : line, sending ?? TextEncodings.Utf8));
            lines.Add((byte)'\n');
        }

        await _sending.WaitAsync(cancellation).ConfigureAwait(false);
        try
        {
            await connection.WriteAsync(lines.ToArray(), cancellation).ConfigureAwait(false);
            await connection.FlushAsync(cancellation).ConfigureAwait(false);
        }
        finally
        {
            _sending.Release();
        }
    }

    /// <summary>Hangs up.</summary>
    public async ValueTask DisposeAsync()
    {
        await connection.DisposeAsync().ConfigureAwait(false);
        _sending.Dispose();
    }

    /// <summary>A letter of several bytes stays whole when a long line is cut.</summary>
    private int WholeLetters(int count)
    {
        var start = count;
        for (var back = 1; back <= Math.Min(4, count); back++)
        {
            if ((_buffer[count - back] & 0xC0) != 0x80)
            {
                start = count - back;
                break;
            }
        }

        return start > 0 && !_isOver && Rune.DecodeFromUtf8(_buffer.AsSpan(start, count - start), out _, out _) == OperationStatus.NeedMoreData ? start : count;
    }

    private (string Text, bool IsAction) Take(int length, int used)
    {
        var text = TextEncodings.DecodeText(_buffer.AsSpan(0, length), fallback ?? TextEncodings.Utf8, mayBeCut: false)
            .TrimEnd('\r').Replace("\0", "", StringComparison.Ordinal);
        _buffer.AsSpan(used, _count - used).CopyTo(_buffer);
        _count -= used;
        return text.StartsWith(ActionStart, StringComparison.OrdinalIgnoreCase) ? (text[ActionStart.Length..].TrimEnd('\u0001'), true) : (text.Trim('\u0001'), false);
    }
}
