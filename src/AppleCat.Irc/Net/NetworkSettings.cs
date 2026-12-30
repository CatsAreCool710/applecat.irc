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
using System.Security.Cryptography.X509Certificates;
using System.Text;
using AppleCat.Irc.Protocol;
using AppleCat.Irc.Session;

namespace AppleCat.Irc.Net;

/// <summary>A channel to be in, with its key if it has one.</summary>
public sealed class ChannelToJoin(string name, string? key = null)
{
    /// <summary>The channel's name.</summary>
    public string Name { get; } = name;

    /// <summary>We were in this channel before. A server that keeps us connected may have taken us out since.</summary>
    public bool WasJoined { get; init; }

    /// <summary>The key needed to join it.</summary>
    public string? Key { get; } = key;

    /// <summary>The name only: a key is a secret.</summary>
    public override string ToString() => Name;
}

/// <summary>What sort of proxy to go through.</summary>
public enum ProxyKind
{
    /// <summary>SOCKS5, which Tor also speaks.</summary>
    Socks5,

    /// <summary>An HTTP proxy that allows CONNECT.</summary>
    Http,
}

/// <summary>A proxy to connect through. It looks up the server's address itself, so the name isn't leaked.</summary>
public sealed class ProxySettings
{
    /// <summary>What sort it is.</summary>
    public ProxyKind Kind { get; init; }

    /// <summary>Its address.</summary>
    public required string Host { get; init; }

    /// <summary>Its port.</summary>
    public required int Port { get; init; }

    /// <summary>The user name, if it needs one.</summary>
    public string? UserName { get; init; }

    /// <summary>The password, if it needs one.</summary>
    public string? Password { get; init; }

    /// <summary>The address only: never the password.</summary>
    public override string ToString() => $"{Host}:{Port}";
}

/// <summary>How fast to send, so that servers don't take us for a flood and disconnect us.</summary>
public sealed record SendPace(TimeSpan PerLine, int BytesPerSecond, TimeSpan Burst)
{
    /// <summary>Right for nearly every server: a handful of lines at once, then one every two seconds.</summary>
    public static SendPace Usual { get; } = new(TimeSpan.FromSeconds(2), 120, TimeSpan.FromSeconds(10));

    /// <summary>No waiting. For bouncers, which pace what they pass on.</summary>
    public static SendPace None { get; } = new(TimeSpan.Zero, int.MaxValue, TimeSpan.Zero);
}

/// <summary>How much of what a bouncer kept to get.</summary>
public enum PlaybackRange
{
    /// <summary>What came since we were last connected.</summary>
    Missed,

    /// <summary>All it has, the first time we connect, and then what we miss.</summary>
    Everything,

    /// <summary>Nothing.</summary>
    None,
}

/// <summary>How to log in to a bouncer of ours, which then connects us to a network.</summary>
public sealed class BouncerLogin
{
    /// <summary>Which bouncer it is.</summary>
    public required BouncerKind Kind { get; init; }

    /// <summary>Our user name on it.</summary>
    public required string User { get; init; }

    /// <summary>Our password on it.</summary>
    public required string Password { get; init; }

    /// <summary>The name of the network to use, or null for the only one, or to look after them all.</summary>
    public string? Network { get; init; }

    /// <summary>soju's number for the network, which stays right when it is renamed. Used in place of the name.</summary>
    public string? NetworkId { get; init; }

    /// <summary>A short name for this device, so the bouncer knows what it has seen.</summary>
    public string? Device { get; init; }

    /// <summary>
    /// Log in with the connection's client certificate in place of the password. For a soju that
    /// was told of it, as <see cref="IrcNetwork.PinCertificateAsync"/> does.
    /// </summary>
    public bool UseClientCertificate { get; init; }

    /// <summary>The user name only: never the password.</summary>
    public override string ToString() => User;

    /// <summary>Everything ZNC wants, in the one place that every version of it reads.</summary>
    internal string? ServerPassword => Kind != BouncerKind.Znc ? null
        : $"{User}{(string.IsNullOrEmpty(Device) ? "" : "@" + Device)}{(string.IsNullOrEmpty(Network) ? "" : "/" + Network)}:{Password}";

    /// <summary>What soju wants. In one place only: it refuses two that differ.</summary>
    internal LoginDetails? Login => Kind != BouncerKind.Soju ? null : new LoginDetails
    {
        Account = Place,
        Password = UseClientCertificate ? null : Password,
        UseClientCertificate = UseClientCertificate,
    };

    /// <summary>
    /// A certificate says who we are, but not which network and device we mean. So soju reads them from the user name
    /// then. With a password they are only in the account.
    /// </summary>
    internal string? UserName => Kind == BouncerKind.Soju && UseClientCertificate ? Place : null;

    /// <summary>The user of soju with the network and the device.</summary>
    private string Place => User + (string.IsNullOrEmpty(Network) || NetworkId is not null ? "" : "/" + Network)
        + (string.IsNullOrEmpty(Device) ? "" : "@" + Device);
}

/// <summary>Where a server is.</summary>
public sealed record ServerAddress(string Host, int Port = 6697, bool UseTls = true)
{
    /// <summary>
    /// The password of this server, or null for that of the network. A server without encryption
    /// doesn't get the network's when the first server has encryption.
    /// </summary>
    public string? Password { get; init; }

    /// <summary>Which kind of address to connect to there, or null for that of the network.</summary>
    public AddressKind? AddressKind { get; init; }

    /// <summary>Which address of this computer to connect from, or null for that of the network.</summary>
    public System.Net.IPAddress? LocalAddress { get; init; }

    /// <summary>The place only: never the password.</summary>
    public override string ToString() => $"{Host} {(UseTls ? "+" : "")}{Port}";
}

/// <summary>Which kind of internet address to connect to.</summary>
public enum AddressKind
{
    /// <summary>Whichever answers first.</summary>
    Any,

    /// <summary>Only addresses such as 192.0.2.1.</summary>
    IPv4,

    /// <summary>Only addresses such as 2001:db8::1.</summary>
    IPv6,

    /// <summary>IPv4 first, and IPv6 when that doesn't work within a few seconds.</summary>
    PreferIPv4,

    /// <summary>IPv6 first, and IPv4 when that doesn't work within a few seconds.</summary>
    PreferIPv6,
}

/// <summary>Which channels to join again after a connection was lost.</summary>
public enum RejoinKind
{
    /// <summary>All that we were in.</summary>
    All,

    /// <summary>Those of them that are in the settings.</summary>
    Saved,

    /// <summary>None.</summary>
    None,
}

/// <summary>A network and how to connect to it.</summary>
public sealed record NetworkSettings
{
    /// <summary>The server's address.</summary>
    public required string Host { get; init; }

    /// <summary>The server's port.</summary>
    public int Port { get; init; } = 6697;

    /// <summary>Encrypt the connection.</summary>
    public bool UseTls { get; init; } = true;

    /// <summary>The nick to use.</summary>
    public required string Nick { get; init; }

    /// <summary>Nicks to try, in order, when it's taken.</summary>
    public ImmutableArray<string> OtherNicks { get; init; } = [];

    /// <summary>The user name others can see before the @.</summary>
    public string? UserName { get; init; }

    /// <summary>The real name, or anything else to say in its place.</summary>
    public string? RealName { get; init; }

    /// <summary>A password for the server itself, which few need. Not the one for an account.</summary>
    public string? ServerPassword { get; init; }

    /// <summary>The account to log in to.</summary>
    public LoginDetails? Login { get; init; }

    /// <summary>
    /// How logging in to this account worked before, from <see cref="LoginSucceededEvent.Method"/>. After a
    /// method that begins with SCRAM, which never shows the server the password, the password itself isn't
    /// sent any more unless <see cref="LoginDetails.Method"/> says so. Forget it when the account, the
    /// password or the server is another.
    /// </summary>
    public string? KnownLoginMethod { get; init; }

    /// <summary>The bouncer this goes through. Takes the place of the server password and the account.</summary>
    public BouncerLogin? Bouncer { get; init; }

    /// <summary>
    /// The time of the newest message already kept from this network, so a bouncer can send what
    /// came after it. The network keeps count itself from then on.
    /// </summary>
    public DateTimeOffset? SeenUpTo { get; init; }

    /// <summary>
    /// Who was away as the program last ran, from <see cref="IrcNetwork.WhoIsAwayAsync"/>. No server
    /// says how long someone has been away, so for those who still are it counts on from there, when
    /// that was within the last ten minutes. The network does this itself between connections.
    /// </summary>
    public AwayMemory? AwayBefore { get; init; }

    /// <summary>How much of what a bouncer kept to ask for on connecting. ZNC needs its playback module for this.</summary>
    public PlaybackRange Playback { get; init; } = PlaybackRange.Missed;

    /// <summary>Have ZNC forget what it has played. Other devices then can't get it any more.</summary>
    public bool ClearsPlayback { get; init; }

    /// <summary>Names of the facts kept by the server, as in draft/metadata-2, to be told of.</summary>
    public ImmutableArray<string> MetadataKeys { get; init; } = [];

    /// <summary>Encrypts and reads what is said in some conversations.</summary>
    public IMessageCipher? Cipher { get; init; }

    /// <summary>Other hosts that may have the account's password when a file is sent to them.</summary>
    public ImmutableArray<string> TrustedUploadHosts { get; init; } = [];

    /// <summary>A certificate that says who we are.</summary>
    public X509Certificate2? ClientCertificate { get; init; }

    /// <summary>
    /// SHA-256 or SHA-512 fingerprints of the only certificates to accept from the server. With any here,
    /// a certificate that no authority vouches for is fine, and any other one isn't.
    /// </summary>
    public ImmutableArray<string> AcceptedCertificates { get; init; } = [];

    /// <summary>Channels to join each time.</summary>
    public ImmutableArray<ChannelToJoin> Channels { get; init; } = [];

    /// <summary>Lines of raw IRC to send once in, before joining channels.</summary>
    public ImmutableArray<string> CommandsOnConnect { get; init; } = [];

    /// <summary>
    /// The service to log in with, where its name isn't one that programs know, such as Accounts.
    /// What is told to it is kept as secret as what is told to NickServ.
    /// </summary>
    public string? LoginService { get; init; }

    /// <summary>A proxy to go through.</summary>
    public ProxySettings? Proxy { get; init; }

    /// <summary>Connect again after losing the connection.</summary>
    public bool ReconnectsAutomatically { get; init; } = true;

    /// <summary>How long to wait before that. Each time that it fails it waits twice as long, up to <see cref="LongestReconnectDelay"/> or this.</summary>
    public TimeSpan ReconnectDelay { get; init; } = TimeSpan.FromSeconds(5);

    /// <summary>The longest wait between two tries. A server that says we come back too often can still get more.</summary>
    public TimeSpan LongestReconnectDelay { get; init; } = TimeSpan.FromMinutes(5);

    /// <summary>How many tries may fail in a row before it gives up, or 0 to go on for ever.</summary>
    public int ReconnectTries { get; init; }

    /// <summary>Which channels to join after connecting again.</summary>
    public RejoinKind Rejoins { get; init; }

    /// <summary>How long the server has to take the connection.</summary>
    public TimeSpan ConnectTimeout { get; init; } = TimeSpan.FromSeconds(30);

    /// <summary>How often to ask the server whether it is still there.</summary>
    public TimeSpan PingEvery { get; init; } = TimeSpan.FromSeconds(60);

    /// <summary>How long it has to answer before the connection counts as lost.</summary>
    public TimeSpan PingTimeout { get; init; } = TimeSpan.FromSeconds(45);

    /// <summary>How many people a channel can have at most for the details of all of them to be asked for after joining, such as their addresses. 0 never asks.</summary>
    public int MostToAskAbout { get; init; } = 1000;

    /// <summary>
    /// Where the server has WHOX but doesn't say the account of someone who joins, the account is
    /// asked for. This is for how many people at once at most, so that many joins in a row don't
    /// slow down everything else. 0 never asks.
    /// </summary>
    public int MostAccountsToAsk { get; init; } = 10;

    /// <summary>How often to ask which of the people watched for are online, where the server can't tell by itself.</summary>
    public TimeSpan CheckFriendsEvery { get; init; } = TimeSpan.FromMinutes(1);

    /// <summary>
    /// How often to ask whether each of them who is online is away, with WHOIS, where the server
    /// doesn't tell. Zero never asks.
    /// </summary>
    public TimeSpan AskAboutFriendsEvery { get; init; } = TimeSpan.FromMinutes(5);

    /// <summary>
    /// After a connection over IPv6 broke because of this end, prefers IPv4 for as long as this
    /// network is there. It changes nothing for <see cref="AddressKind.IPv6"/>.
    /// </summary>
    public bool FallsBackToIPv4 { get; init; } = true;

    /// <summary>Other servers of the same network, tried in turn when one can't be reached. They get the same passwords.</summary>
    public ImmutableArray<ServerAddress> OtherServers { get; init; } = [];

    /// <summary>Which kind of address to use. Not with a proxy, which looks the server up itself.</summary>
    public AddressKind AddressKind { get; init; }

    /// <summary>The address of this computer to connect from, when it has several, or null for any. Not with a proxy.</summary>
    public System.Net.IPAddress? LocalAddress { get; init; }

    /// <summary>How long to wait after connecting before the commands and joining channels.</summary>
    public TimeSpan ArrivalDelay { get; init; }

    /// <summary>Extensions of the server not to use, by the names that it offers them with.</summary>
    public ImmutableArray<string> UnwantedCapabilities { get; init; } = [];

    /// <summary>
    /// Says which other extensions of the server to use, by the names that it offers them with, or
    /// null for none. The library asks for those that it understands by itself; what others bring is in
    /// <see cref="IrcEvent.Tags"/> and <see cref="ServerReplyEvent"/>. Called from the network's own loop, as below.
    /// </summary>
    public Func<string, bool>? WantsCapability { get; init; }

    /// <summary>
    /// Asked before every connection for passwords that were only just made, for a server whose
    /// passwords don't last. Null, or an answer of null, means those in the settings. When it fails the
    /// connection does too and is tried again later, except with a <see cref="SignInNeededException"/>.
    /// It isn't asked for a bouncer, which has a password of its own, and it is called from any thread.
    /// </summary>
    public Func<CancellationToken, Task<FreshSecrets?>>? FreshSecrets { get; init; }

    /// <summary>How fast to send.</summary>
    public SendPace Pace { get; init; } = SendPace.Usual;

    /// <summary>What lines that aren't UTF-8 are read as.</summary>
    public Encoding FallbackEncoding { get; init; } = Text.TextEncodings.Western;

    /// <summary>What to write in. UTF-8 is right nearly everywhere.</summary>
    public Encoding SendEncoding { get; init; } = Text.TextEncodings.Utf8;

    /// <summary>What shows others that a message too long for one line goes on. Servers that keep long messages whole don't need it.</summary>
    public Text.SplitMarks SplitMarks { get; init; } = Text.SplitMarks.None;

    /// <summary>
    /// Replies to other programs' CTCP requests, or null to say nothing. <see cref="CtcpReplies"/>
    /// does it from texts that a user has set. Called from the network's own loop, as below.
    /// </summary>
    public Func<CtcpQuestion, string?>? CtcpReply { get; init; }

    /// <summary>
    /// Says who gets answers to such questions, or null for everyone. Called from the network's own
    /// loop, so it mustn't wait for anything or use what another thread changes.
    /// </summary>
    public Func<IrcSource, bool>? MayAnswer { get; init; }

    /// <summary>The address only: the rest holds secrets.</summary>
    public override string ToString() => $"{Host}:{Port}";
}

/// <summary>There can be no password before the user signs in again, so there is no use in trying.</summary>
public sealed class SignInNeededException(string message) : Exception(message);

/// <summary>A server's promise to be reachable encrypted, which we then hold it to.</summary>
public sealed record SecurePromise(int Port, TimeSpan Duration, DateTimeOffset ExpiresAt);

/// <summary>Remembers servers' promises between runs. Losing them loses protection.</summary>
public interface ISecurePromiseStore
{
    /// <summary>The promise for a host, or null.</summary>
    SecurePromise? Find(string host);

    /// <summary>Keeps a promise, or forgets it when null.</summary>
    void Keep(string host, SecurePromise? promise);
}

/// <summary>Remembers promises only until the program closes.</summary>
public sealed class MemorySecurePromiseStore : ISecurePromiseStore
{
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, SecurePromise> _promises =
        new(StringComparer.OrdinalIgnoreCase);

    /// <inheritdoc/>
    public SecurePromise? Find(string host) => _promises.GetValueOrDefault(host);

    /// <inheritdoc/>
    public void Keep(string host, SecurePromise? promise)
    {
        if (promise is null)
        {
            _promises.TryRemove(host, out _);
        }
        else
        {
            _promises[host] = promise;
        }
    }
}
