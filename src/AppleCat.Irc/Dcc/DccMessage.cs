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

using System.Buffers.Binary;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Text;

namespace AppleCat.Irc.Dcc;

/// <summary>What a DCC message is about.</summary>
public enum DccKind
{
    /// <summary>Offers a file, or answers a passive offer with where to connect to.</summary>
    Send,

    /// <summary>Asks for the rest of a file.</summary>
    Resume,

    /// <summary>Agrees to send only the rest.</summary>
    Accept,

    /// <summary>Offers a direct conversation.</summary>
    Chat,
}

/// <summary>
/// What people's clients tell each other, as CTCP DCC messages, so that they can connect to each
/// other directly. It comes from whoever wrote it, so nothing in it is safe to rely on.
/// </summary>
public sealed record DccMessage
{
    /// <summary>
    /// The address in offers where the other one is to listen. It means nothing, but some clients
    /// refuse 0, and this one can't be connected to.
    /// </summary>
    private const string NoAddress = "199";

    /// <summary>What it is about.</summary>
    public required DccKind Kind { get; init; }

    /// <summary>The file's name as it was sent, or the protocol of a conversation.</summary>
    public required string Name { get; init; }

    /// <summary>Where to connect to. Null when it wasn't said, or isn't needed.</summary>
    public IPAddress? Address { get; init; }

    /// <summary>The port, or 0 when the one who gets this has to listen.</summary>
    public required int Port { get; init; }

    /// <summary>The file's size, or null when it wasn't said. With <see cref="DccKind.Resume"/> and <see cref="DccKind.Accept"/>, where to go on from.</summary>
    public long? Size { get; init; }

    /// <summary>What tells passive offers apart.</summary>
    public string? Token { get; init; }

    /// <summary>The connection is to be encrypted.</summary>
    public bool IsSecure { get; init; }

    /// <summary>The sender doesn't want to hear how much has arrived.</summary>
    public bool IsTurbo { get; init; }

    /// <summary>The one who gets this has to listen.</summary>
    public bool IsPassive => Port == 0;

    /// <summary>Reads what follows DCC in the message. Returns false when it makes no sense.</summary>
    public static bool TryParse(string argument, [NotNullWhen(true)] out DccMessage? message)
    {
        ArgumentNullException.ThrowIfNull(argument);
        message = null;
        var text = argument.Trim();
        var space = text.IndexOf(' ', StringComparison.Ordinal);
        if (space < 0)
        {
            return false;
        }

        var verb = text[..space].ToUpperInvariant();
        text = text[space..].Trim();
        message = verb switch
        {
            "SEND" or "TSEND" or "SSEND" => ReadSend(verb, text),
            "RESUME" or "ACCEPT" => ReadPosition(verb, text),
            "CHAT" or "SCHAT" => ReadChat(verb, text),
            _ => null,
        };
        return message is not null;
    }

    /// <summary>What follows DCC in the message.</summary>
    public override string ToString()
    {
        var name = Quote(Name);

        // Without a token there is no place for the mark, and the word before it has it.
        var token = Token is null ? "" : $" {Token}{(IsTurbo && Kind == DccKind.Send ? "T" : "")}";
        return Kind switch
        {
            DccKind.Send => string.Create(CultureInfo.InvariantCulture, $"{(IsSecure ? "SSEND" : IsTurbo && Token is null ? "TSEND" : "SEND")} {name} {Field(Address)} {Port} {Size ?? 0}{token}"),
            DccKind.Chat => string.Create(CultureInfo.InvariantCulture, $"{(IsSecure ? "SCHAT" : "CHAT")} {name} {Field(Address)} {Port}{token}"),
            _ => string.Create(CultureInfo.InvariantCulture, $"{(Kind == DccKind.Resume ? "RESUME" : "ACCEPT")} {name} {Port} {Size ?? 0}{token}"),
        };
    }

    /// <summary>
    /// Why not to connect there, or null when it can be tried. Nobody listens for files on these,
    /// but something else may, on this computer or on the router.
    /// </summary>
    public static string? WhyNot(IPAddress? address, int port)
    {
        if (address is { IsIPv4MappedToIPv6: true })
        {
            address = address.MapToIPv4();
        }

        return address is null || address.Equals(IPAddress.IPv6Any) || (address.AddressFamily == AddressFamily.InterNetwork && address.GetAddressBytes()[0] == 0) ? "Their client gave no address that can be connected to."
            : IPAddress.IsLoopback(address) ? "Their client gave the address of this computer."
            : address.IsIPv6Multicast || (address.AddressFamily == AddressFamily.InterNetwork && address.GetAddressBytes()[0] >= 224) ? "Their client gave an address that isn't one computer's."
            : port is < 1024 or > 65535 ? "Their client gave a port that isn't used for files."
            : null;
    }

    private static DccMessage? ReadSend(string verb, string text)
    {
        // A name with spaces and no quotes ends where the last three or four words make sense.
        // Without a size only a single word or a name in quotes is clear.
        if (Split(text, words => words.Length == 3 ? 2 : Enough(words, 4) ?? Enough(words, 3))
            is not ({ Length: > 0 } name, [var where, var portText, .. var rest])
            || !TryPort(portText, out var port) || (rest.Length == 0 && ReadAddress(where) is null))
        {
            return null;
        }

        var sizeText = rest.Length > 0 ? rest[0] : "";
        var token = rest.ElementAtOrDefault(1);
        var isTurbo = verb == "TSEND";
        if (token?.EndsWith('T') == true)
        {
            (token, isTurbo) = (token[..^1], true);
        }

        token = token is { Length: > 0 and <= 20 } && token.All(char.IsAsciiDigit) ? token : null;
        return port == 0 && token is null ? null : new DccMessage
        {
            Kind = DccKind.Send,
            Name = name,
            Address = ReadAddress(where),
            Port = port,
            Size = TryNumber(sizeText, out var size) && size > 0 ? size : null,
            Token = token,
            IsSecure = verb == "SSEND",
            IsTurbo = isTurbo,
        };

        static int? Enough(string[] words, int count) =>
            words.Length > count && ReadAddress(words[^count]) is not null && TryPort(words[^(count - 1)], out _) && TryNumber(words[^(count - 2)], out _) ? count : null;
    }

    private static DccMessage? ReadPosition(string verb, string text)
    {
        if (Split(text, Fields) is not ({ Length: > 0 } name, [var portText, var positionText, .. var more])
            || !TryPort(portText, out var port) || !TryNumber(positionText, out var position))
        {
            return null;
        }

        var token = more.FirstOrDefault();
        token = token is { Length: > 0 and <= 20 } && token.All(char.IsAsciiDigit) ? token : null;
        return port == 0 && token is null ? null
            : new DccMessage { Kind = verb == "RESUME" ? DccKind.Resume : DccKind.Accept, Name = name, Port = port, Size = position, Token = token };

        static int? Fields(string[] words) =>
            words.Length > 3 && words[^3] == "0" && TryNumber(words[^2], out _) && TryNumber(words[^1], out _) ? 3
            : words.Length > 2 && TryPort(words[^2], out _) && TryNumber(words[^1], out _) ? 2 : null;
    }

    private static DccMessage? ReadChat(string verb, string text) =>
        Words(text) is [var protocol, var where, var portText, .. var more] && TryPort(portText, out var port) && (port > 0 || more.Length > 0)
            ? new DccMessage { Kind = DccKind.Chat, Name = protocol, Address = ReadAddress(where), Port = port, Token = more.FirstOrDefault(), IsSecure = verb == "SCHAT" }
            : null;

    private static string[] Words(string text) => text.Split(' ', StringSplitOptions.RemoveEmptyEntries);

    /// <summary>The name, in quotes or not, and the words after it, of which there are as many as asked.</summary>
    private static (string Name, string[] After)? Split(string text, Func<string[], int?> countOf)
    {
        if (text.StartsWith('"'))
        {
            var end = text.IndexOf('"', 1);
            return end < 0 ? null : (text[1..end], Words(text[(end + 1)..]));
        }

        var words = Words(text);
        return countOf(words) is { } count ? (string.Join(' ', words[..^count]), words[^count..]) : null;
    }

    private static bool TryPort(string text, out int port) =>
        int.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out port) && port <= 65535;

    private static bool TryNumber(string text, out long number) =>
        long.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out number);

    /// <summary>An address as a number, or as it is usually written. Never a name, as looking that up would tell its owner about us.</summary>
    private static IPAddress? ReadAddress(string text)
    {
        if (uint.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out var number))
        {
            var bytes = new byte[4];
            BinaryPrimitives.WriteUInt32BigEndian(bytes, number);
            return new IPAddress(bytes);
        }

        text = text.TrimStart('[').TrimEnd(']');
        var isWritten = text.Contains(':', StringComparison.Ordinal)
            ? !text.Contains('%', StringComparison.Ordinal)
            : text.Split('.') is { Length: 4 } parts && parts.All(p => p.Length is > 0 and <= 3 && p.All(char.IsAsciiDigit) && (p.Length == 1 || p[0] != '0'));
        return isWritten && IPAddress.TryParse(text, out var address) ? address : null;
    }

    private static string Field(IPAddress? address) =>
        address is null ? NoAddress
        : address.IsIPv4MappedToIPv6 ? Field(address.MapToIPv4())
        : address.AddressFamily == AddressFamily.InterNetwork ? BinaryPrimitives.ReadUInt32BigEndian(address.GetAddressBytes()).ToString(CultureInfo.InvariantCulture)
        : new IPAddress(address.GetAddressBytes()).ToString();

    private static string Quote(string name)
    {
        var clean = new StringBuilder(name.Length);
        foreach (var c in name)
        {
            clean.Append(c == '"' || char.IsControl(c) ? '_' : c);
        }

        return clean.ToString().Contains(' ', StringComparison.Ordinal) ? $"\"{clean}\"" : clean.ToString();
    }
}
