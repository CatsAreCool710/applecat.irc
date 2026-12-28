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

using System.Globalization;
using System.Security.Cryptography;
using System.Text;

namespace AppleCat.Irc.Sasl;

/// <summary>
/// SCRAM (RFC 5802, 7677): proves we know the password without sending it, and has the server
/// prove that it does too.
/// </summary>
internal sealed class ScramExchange : SaslExchange
{
    // Fewer rounds than RFC 7677's minimum would make a stolen exchange easy to crack. The most
    // is far above what servers use, and stops one from keeping us busy for minutes.
    private const int FewestIterations = 4096;
    private const int MostIterations = 2_000_000;

    private readonly HashAlgorithmName _hash;
    private readonly int _hashLength;
    private readonly string _account;
    private readonly byte[] _password;
    private readonly string _nonce;
    private int _step;
    private bool _serverIsProven;
    private byte[] _serverSignature = [];

    public ScramExchange(HashAlgorithmName hash, string account, string password, string? nonce = null)
    {
        _hash = hash;
        _hashLength = hash == HashAlgorithmName.SHA512 ? 64 : hash == HashAlgorithmName.SHA256 ? 32
            : throw new ArgumentOutOfRangeException(nameof(hash));
        _account = Prepare(account).Replace("=", "=3D", StringComparison.Ordinal).Replace(",", "=2C", StringComparison.Ordinal);
        _password = Encoding.UTF8.GetBytes(Prepare(password));
        _nonce = nonce ?? Convert.ToBase64String(RandomNumberGenerator.GetBytes(24));
    }

    public override string Mechanism => _hashLength == 64 ? "SCRAM-SHA-512" : "SCRAM-SHA-256";

    public override bool IsComplete => _serverIsProven;

    private string FirstBare => $"n={_account},r={_nonce}";

    public override byte[] Respond(byte[] challenge) => _step++ switch
    {
        0 => Encoding.UTF8.GetBytes("n,," + FirstBare),
        1 => Prove(Encoding.UTF8.GetString(challenge)),
        2 => Verify(Encoding.UTF8.GetString(challenge)),
        _ => throw new SaslException("The server went on after the login was finished."),
    };

    private byte[] Prove(string serverFirst)
    {
        var parts = serverFirst.Split(',');
        if (parts.Length < 3 || !parts[0].StartsWith("r=", StringComparison.Ordinal)
            || !parts[1].StartsWith("s=", StringComparison.Ordinal) || !parts[2].StartsWith("i=", StringComparison.Ordinal))
        {
            throw new SaslException("Invalid SASL reply from the server.");
        }

        var nonce = parts[0][2..];
        if (nonce.Length <= _nonce.Length || !nonce.StartsWith(_nonce, StringComparison.Ordinal))
        {
            throw new SaslException("The server's login challenge isn't an answer to ours.");
        }

        var salt = Decode(parts[1][2..]);
        if (!int.TryParse(parts[2][2..], NumberStyles.None, CultureInfo.InvariantCulture, out var iterations)
            || iterations is < FewestIterations or > MostIterations)
        {
            throw new SaslException("The server asked for an unsafe number of hashing rounds.");
        }

        var salted = Rfc2898DeriveBytes.Pbkdf2(_password, salt, iterations, _hash, _hashLength);
        var clientKey = Hmac(salted, "Client Key");
        var storedKey = CryptographicOperations.HashData(_hash, clientKey);
        var finalBare = $"c=biws,r={nonce}";
        var signed = $"{FirstBare},{serverFirst},{finalBare}";
        var proof = Hmac(storedKey, signed);
        for (var i = 0; i < proof.Length; i++)
        {
            proof[i] ^= clientKey[i];
        }

        _serverSignature = Hmac(Hmac(salted, "Server Key"), signed);
        CryptographicOperations.ZeroMemory(salted);
        return Encoding.UTF8.GetBytes($"{finalBare},p={Convert.ToBase64String(proof)}");
    }

    private byte[] Verify(string serverFinal)
    {
        var first = serverFinal.Split(',')[0];
        if (first.StartsWith("e=", StringComparison.Ordinal))
        {
            throw new SaslException("The server refused the login: " + first[2..], isRefusal: true);
        }

        if (!first.StartsWith("v=", StringComparison.Ordinal)
            || !CryptographicOperations.FixedTimeEquals(Decode(first[2..]), _serverSignature))
        {
            throw new SaslException("The server couldn't prove that it knows the password.");
        }

        _serverIsProven = true;
        return [];
    }

    private byte[] Hmac(byte[] key, string text) =>
        CryptographicOperations.HmacData(_hash, key, Encoding.UTF8.GetBytes(text));

    private static byte[] Decode(string base64)
    {
        try
        {
            return Convert.FromBase64String(base64);
        }
        catch (FormatException)
        {
            throw new SaslException("Invalid SASL reply from the server.");
        }
    }

    /// <summary>
    /// The parts of SASLprep (RFC 4013) that change anything in practice: odd spaces become
    /// ordinary ones, invisible characters go, and the rest gets its one standard form.
    /// </summary>
    internal static string Prepare(string text)
    {
        if (Ascii.IsValid(text))
        {
            return text;
        }

        var kept = new StringBuilder(text.Length);
        foreach (var c in text)
        {
            if (char.GetUnicodeCategory(c) == UnicodeCategory.SpaceSeparator)
            {
                kept.Append(' ');
            }
            else if (c is not ('\u00AD' or '\u034F' or '\u1806' or (>= '\u180B' and <= '\u180D')
                or (>= '\u200B' and <= '\u200D') or '\u2060' or (>= '\uFE00' and <= '\uFE0F') or '\uFEFF'))
            {
                kept.Append(c);
            }
        }

        try
        {
            return kept.ToString().Normalize(NormalizationForm.FormKC);
        }
        catch (ArgumentException)
        {
            // Half a character, or something that is none. The server says whether it is right.
            return kept.ToString();
        }
    }
}
