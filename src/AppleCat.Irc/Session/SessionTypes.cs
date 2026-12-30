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
using System.Text;
using AppleCat.Irc.Protocol;

namespace AppleCat.Irc.Session;

/// <summary>An account to log in to as we connect.</summary>
public sealed class LoginDetails
{
    /// <summary>The account's name.</summary>
    public required string Account { get; init; }

    /// <summary>Its password. Not needed with a client certificate.</summary>
    public string? Password { get; init; }

    /// <summary>Log in with the connection's client certificate.</summary>
    public bool UseClientCertificate { get; init; }

    /// <summary>
    /// A short name for this device, for servers that keep track of what each has seen. Only
    /// sent to a server known to do so.
    /// </summary>
    public string? Device { get; init; }

    /// <summary>The only method to log in with, such as SCRAM-SHA-256, or null for the best that the server offers.</summary>
    public string? Method { get; init; }

    /// <summary>
    /// Signs what the server asks with the account's own key, for the method
    /// ECDSA-NIST256P-CHALLENGE. Gets the 32 bytes as they are, and gives a signature in DER.
    /// </summary>
    public Func<byte[], byte[]>? Sign { get; init; }

    /// <summary>Carry on without the account when logging in fails, which can show your address to everyone.</summary>
    public bool IsOptional { get; init; }

    /// <summary>The account only: never the password.</summary>
    public override string ToString() => Account;
}

/// <summary>Passwords for one connection, for a server whose passwords don't last, see <see cref="Net.NetworkSettings.FreshSecrets"/>.</summary>
public sealed class FreshSecrets
{
    /// <summary>The password for the server itself, or null for the one in the settings.</summary>
    public string? ServerPassword { get; init; }

    /// <summary>The password of the account, or null for the one in the settings.</summary>
    public string? AccountPassword { get; init; }

    /// <summary>Never what they are.</summary>
    public override string ToString() => nameof(FreshSecrets);
}

/// <summary>What one connection's session needs to know.</summary>
internal sealed class SessionOptions
{
    public required string Nick { get; init; }

    public ImmutableArray<string> OtherNicks { get; init; } = [];

    /// <summary>See <see cref="Net.NetworkSettings.MostToAskAbout"/>.</summary>
    public Func<int> MostToAskAbout { get; init; } = () => 1000;

    /// <summary>Who was away as an earlier connection ended, see <see cref="Net.NetworkSettings.AwayBefore"/>.</summary>
    public AwayMemory? AwayBefore { get; init; }

    /// <summary>See <see cref="Net.NetworkSettings.MostAccountsToAsk"/>.</summary>
    public Func<int> MostAccountsToAsk { get; init; } = () => 10;

    /// <summary>See <see cref="Net.NetworkSettings.CheckFriendsEvery"/>.</summary>
    public Func<TimeSpan> CheckFriendsEvery { get; init; } = () => TimeSpan.FromMinutes(1);

    /// <summary>See <see cref="Net.NetworkSettings.AskAboutFriendsEvery"/>.</summary>
    public Func<TimeSpan> AskAboutFriendsEvery { get; init; } = () => TimeSpan.FromMinutes(5);

    public string? UserName { get; init; }

    public string? RealName { get; init; }

    public string? ServerPassword { get; init; }

    public LoginDetails? Login { get; init; }

    /// <summary>See <see cref="Net.NetworkSettings.KnownLoginMethod"/>.</summary>
    public string? KnownLoginMethod { get; init; }

    public bool IsSecure { get; init; }

    /// <summary>Nobody can listen in, because it is encrypted or never leaves this computer.</summary>
    public bool IsPrivate { get; init; }

    public BouncerKind Bouncer { get; init; }

    /// <summary>The network to use, on a soju that has several.</summary>
    public string? BouncerNetworkId { get; init; }

    /// <summary>What a bouncer reads as the user name, with the network and the device in it, or null for the usual one.</summary>
    public string? BouncerUserName { get; init; }

    public Func<CtcpQuestion, string?>? CtcpReply { get; init; }

    public Func<Text.SplitMarks>? SplitMarks { get; init; }

    public Func<IrcSource, bool>? MayAnswer { get; init; }

    public IMessageCipher? Cipher { get; init; }

    public ImmutableArray<string> MetadataKeys { get; init; } = [];

    public ImmutableArray<string> UnwantedCapabilities { get; init; } = [];

    public Func<string, bool>? WantsCapability { get; init; }

    /// <summary>Has ZNC's playback module forget what it has played.</summary>
    public bool ClearsPlayback { get; init; }

    /// <summary>Asked when logging in, since we might have come back while the connection was opening.</summary>
    public Func<string?>? AwayReason { get; init; }

    public Encoding Encoding { get; init; } = Text.TextEncodings.Utf8;

    public TimeProvider Clock { get; init; } = TimeProvider.System;

    public Random Random { get; init; } = Random.Shared;
}

/// <summary>Whose turn it is when lines have to wait.</summary>
internal enum SendPriority
{
    /// <summary>Goes at once: connecting, answering pings, quitting.</summary>
    Immediate,

    /// <summary>Something the user did.</summary>
    User,

    /// <summary>Something done for the user.</summary>
    Automatic,

    /// <summary>Something nobody is waiting for.</summary>
    Background,
}

/// <summary>Why the session wants its connection closed.</summary>
internal enum SessionEnd
{
    LoginFailed,
    LoginUnavailable,
    NoNickAccepted,
    ServerPasswordRefused,
    Banned,
}

/// <summary>What the session wants done. It never does anything itself.</summary>
internal abstract record SessionEffect;

internal sealed record SendEffect(ImmutableArray<IrcMessage> Lines, SendPriority Priority, long? SendId = null) : SessionEffect
{
    public SendEffect(IrcMessage message, SendPriority priority, long? sendId = null)
        : this([message], priority, sendId)
    {
    }
}

internal sealed record RaiseEffect(IrcEvent Event) : SessionEffect;

internal sealed record EndEffect(SessionEnd Reason, string Detail) : SessionEffect;

/// <summary>The server wants us back on this encrypted port.</summary>
internal sealed record UpgradeEffect(int Port) : SessionEffect;

/// <summary>The server promises to stay encrypted for this long; zero takes the promise back.</summary>
internal sealed record StaySecureEffect(TimeSpan Duration) : SessionEffect;
