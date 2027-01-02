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
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;

namespace AppleCat.Irc.Net;

/// <summary>The server's certificate wasn't acceptable.</summary>
public sealed class CertificateRefusedException : IOException
{
    internal CertificateRefusedException(string fingerprint, string subject, string problems, bool canBeAccepted = true)
        : base("The server's certificate was refused: " + problems)
    {
        Fingerprint = fingerprint;
        Subject = subject;
        Problems = problems;
        CanBeAccepted = canBeAccepted;
    }

    /// <summary>The certificate's SHA-256 fingerprint, for accepting it from now on.</summary>
    public string Fingerprint { get; }

    /// <summary>Who the certificate says it's for.</summary>
    public string Subject { get; }

    /// <summary>What was wrong, for a log.</summary>
    public string Problems { get; }

    /// <summary>The server that it is from, which can be another than the network's first one.</summary>
    public string Host { get; private set; } = "";

    /// <summary>The port there.</summary>
    public int Port { get; private set; }

    /// <summary>
    /// Whether adding the fingerprint to the accepted ones would help. It doesn't when the server
    /// promised to have a valid certificate always (STS), or sent none.
    /// </summary>
    public bool CanBeAccepted { get; }

    internal void CameFrom(string host, int port) => (Host, Port) = (host, port);
}

/// <summary>The proxy couldn't or wouldn't connect us.</summary>
public sealed class ProxyException : IOException
{
    internal ProxyException(string message, Exception? inner = null)
        : base(message, inner)
    {
    }
}

/// <summary>Where and how to open one connection.</summary>
internal sealed record TransportOptions(
    string Host,
    int Port,
    bool UseTls,
    ProxySettings? Proxy,
    X509Certificate2? ClientCertificate,
    ImmutableArray<string> AcceptedCertificates,
    bool MustBeVouchedFor)
{
    internal static readonly TimeSpan LongestPreferred = TimeSpan.FromSeconds(10);

    public AddressKind AddressKind { get; init; }

    /// <summary>How long the preferred kind of address is tried before the other one.</summary>
    public TimeSpan PreferredWithin { get; init; } = LongestPreferred;

    public IPAddress? LocalAddress { get; init; }
}

/// <summary>An open connection that carries lines.</summary>
internal interface ITransport : IAsyncDisposable
{
    /// <summary>Encrypted, to a server that an authority vouches for.</summary>
    bool IsVouchedFor { get; }

    /// <summary>This computer's address on that network, unless a proxy is in between.</summary>
    IPAddress? OwnAddress => null;

    /// <summary>The next line without its ending, or null at the end.</summary>
    ValueTask<byte[]?> ReadLineAsync(CancellationToken cancellation);

    /// <summary>Writes a line and its ending.</summary>
    ValueTask WriteLineAsync(ReadOnlyMemory<byte> line, CancellationToken cancellation);
}

internal interface ITransportFactory
{
    Task<ITransport> ConnectAsync(TransportOptions options, CancellationToken cancellation);
}

/// <summary>Lines over any stream.</summary>
internal sealed class StreamTransport(Stream stream, bool isVouchedFor = false, IPAddress? ownAddress = null) : ITransport
{
    // Tags allow 8 KB and long-line servers 16 KB. Past this it isn't IRC.
    private const int LongestLine = 64 * 1024;
    private byte[] _buffer = new byte[8192];
    private int _start;
    private int _end;
    private bool _skipping;

    public bool IsVouchedFor => isVouchedFor;

    public IPAddress? OwnAddress => ownAddress;

    public async ValueTask<byte[]?> ReadLineAsync(CancellationToken cancellation)
    {
        var searched = _start;
        while (true)
        {
            var found = _buffer.AsSpan(searched, _end - searched).IndexOfAny((byte)'\n', (byte)'\r');
            if (found >= 0)
            {
                var end = searched + found;
                var line = _buffer[_start..end];
                searched = _start = end + 1;

                // Each half of a CR LF ends a line, and the empty one between is nothing.
                if (_skipping)
                {
                    _skipping = false;
                }
                else if (line.Length > 0)
                {
                    return line;
                }

                continue;
            }

            if (_end - _start > LongestLine)
            {
                _skipping = true;
                _start = _end;
            }

            if (_start > 0)
            {
                _buffer.AsSpan(_start, _end - _start).CopyTo(_buffer);
                _end -= _start;
                _start = 0;
            }

            if (_end == _buffer.Length)
            {
                Array.Resize(ref _buffer, _buffer.Length * 2);
            }

            searched = _end;
            var read = await stream.ReadAsync(_buffer.AsMemory(_end), cancellation).ConfigureAwait(false);
            if (read == 0)
            {
                return null;
            }

            _end += read;
        }
    }

    public async ValueTask WriteLineAsync(ReadOnlyMemory<byte> line, CancellationToken cancellation)
    {
        var whole = new byte[line.Length + 2];
        line.CopyTo(whole);
        whole[^2] = (byte)'\r';
        whole[^1] = (byte)'\n';
        await stream.WriteAsync(whole, cancellation).ConfigureAwait(false);
        await stream.FlushAsync(cancellation).ConfigureAwait(false);
    }

    public ValueTask DisposeAsync() => stream.DisposeAsync();
}

/// <summary>
/// Connections from one address of this computer, for what goes out beside the connection to the server:
/// files, direct chats and uploads. Another way out would show an address that the user didn't choose.
/// </summary>
public static class LocalConnection
{
    /// <summary>Throws an <see cref="IOException"/> that says why when this address can't be used, and a <see cref="SocketException"/> for the rest.</summary>
    /// <param name="host">A name or an address.</param>
    /// <param name="port">The port there.</param>
    /// <param name="from">The address of this computer.</param>
    /// <param name="cancellation">Stops it.</param>
    public static async Task<NetworkStream> OpenAsync(string host, int port, IPAddress from, CancellationToken cancellation)
    {
        ArgumentNullException.ThrowIfNull(host);
        ArgumentNullException.ThrowIfNull(from);
        var kind = from.AddressFamily == AddressFamily.InterNetworkV6 ? "IPv6" : "IPv4";
        if (IPAddress.TryParse(host, out var literal) && literal.AddressFamily != from.AddressFamily)
        {
            throw new IOException($"{host} can't be reached from the local address in the settings, {from}, which is {kind}");
        }

        try
        {
            return new NetworkStream(await TcpTransportFactory.OpenAsync(TcpTransportFactory.ToAscii(host), port, from.AddressFamily, from, cancellation).ConfigureAwait(false), ownsSocket: true);
        }
        catch (SocketException e) when (e.SocketErrorCode == SocketError.AddressNotAvailable)
        {
            throw new IOException($"This computer doesn't have the local address in the settings, {from}, at the moment", e);
        }
        catch (SocketException e) when (literal is null && e.SocketErrorCode is SocketError.HostNotFound or SocketError.NoData)
        {
            throw new IOException($"{host} wasn't found over {kind}, which the local address in the settings is, {from}", e);
        }
    }
}

/// <summary>Opens real connections.</summary>
internal sealed class TcpTransportFactory : ITransportFactory
{
    public async Task<ITransport> ConnectAsync(TransportOptions options, CancellationToken cancellation)
    {
        var host = ToAscii(options.Host);
        var opened = options.Proxy is null && (options.AddressKind is AddressKind.IPv4 or AddressKind.IPv6 || options.LocalAddress is not null)
            ? new NetworkStream(await OpenFromAsync(host, options, cancellation).ConfigureAwait(false), ownsSocket: true)
            : (options is { AddressKind: AddressKind.PreferIPv4 or AddressKind.PreferIPv6, Proxy: null } ? await TryPreferredAsync(host, options, TimeProvider.System, OpenFromAsync, cancellation).ConfigureAwait(false) : null)
                ?? await OpenStreamAsync(host, options.Port, options.Proxy, cancellation).ConfigureAwait(false);
        var own = options.Proxy is null ? (opened.Socket.LocalEndPoint as IPEndPoint)?.Address : null;
        own = own is { IsIPv4MappedToIPv6: true } ? own.MapToIPv4() : own;
        Stream stream = opened;
        try
        {
            if (options.UseTls)
            {
                (stream, var isVouchedFor) = await EncryptAsync(stream, host, options, cancellation).ConfigureAwait(false);
                return new StreamTransport(stream, isVouchedFor, own);
            }

            return new StreamTransport(stream, ownAddress: own);
        }
        catch
        {
            await stream.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    internal static async Task<NetworkStream> OpenStreamAsync(string host, int port, ProxySettings? proxy, CancellationToken cancellation)
    {
        Socket socket;
        try
        {
            socket = await OpenAsync(proxy?.Host ?? host, proxy?.Port ?? port, AddressFamily.Unspecified, null, cancellation).ConfigureAwait(false);
        }
        catch (SocketException e) when (proxy is not null)
        {
            throw new ProxyException(e.Message, e);
        }

        var stream = new NetworkStream(socket, ownsSocket: true);
        try
        {
            if (proxy is not null)
            {
                await ProxyGreeting.SendAsync(stream, proxy, host, port, cancellation).ConfigureAwait(false);
            }

            return stream;
        }
        catch
        {
            await stream.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    /// <summary>Whether an address belongs to a network interface of this computer. True when that can't be told.</summary>
    internal static bool IsOwn(IPAddress address)
    {
        if (IPAddress.IsLoopback(address))
        {
            return true;
        }

        try
        {
            // Without the scope, which the two sides can write differently.
            var bytes = address.GetAddressBytes();
            return NetworkInterface.GetAllNetworkInterfaces()
                .SelectMany(i => i.GetIPProperties().UnicastAddresses)
                .Any(a => a.Address.GetAddressBytes().AsSpan().SequenceEqual(bytes));
        }
        catch (Exception e) when (e is NetworkInformationException or PlatformNotSupportedException)
        {
            return true;
        }
    }

    /// <summary>Connects over the kind of address that is preferred, or gives null when that isn't possible soon.</summary>
    internal static async Task<NetworkStream?> TryPreferredAsync(
        string host, TransportOptions options, TimeProvider clock,
        Func<string, TransportOptions, CancellationToken, Task<Socket>> open, CancellationToken cancellation)
    {
        using var timeout = new CancellationTokenSource(options.PreferredWithin, clock);
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellation, timeout.Token);
        try
        {
            return new NetworkStream(await open(host, options with { AddressKind = options.AddressKind == AddressKind.PreferIPv4 ? AddressKind.IPv4 : AddressKind.IPv6 }, limit.Token).ConfigureAwait(false), ownsSocket: true);
        }
        catch (Exception e) when (e is SocketException or OperationCanceledException && !cancellation.IsCancellationRequested)
        {
            return null;
        }
    }

    /// <summary>Connects with one kind of address, or from one of this computer's own.</summary>
    private static Task<Socket> OpenFromAsync(string host, TransportOptions options, CancellationToken cancellation)
    {
        var family = options.AddressKind switch
        {
            AddressKind.IPv4 => AddressFamily.InterNetwork,
            AddressKind.IPv6 => AddressFamily.InterNetworkV6,
            _ => options.LocalAddress!.AddressFamily,
        };
        return OpenAsync(host, options.Port, family, options.LocalAddress, cancellation);
    }

    internal static async Task<Socket> OpenAsync(
        string host, int port, AddressFamily family, IPAddress? local, CancellationToken cancellation)
    {
        var addresses = IPAddress.TryParse(host, out var literal)
            ? family == AddressFamily.Unspecified || literal.AddressFamily == family ? [literal] : Array.Empty<IPAddress>()
            : await Dns.GetHostAddressesAsync(host, family, cancellation).ConfigureAwait(false);
        return await OpenAddressesAsync(addresses, Connect, TimeProvider.System, cancellation).ConfigureAwait(false);

        async Task<Socket> Connect(IPAddress address, CancellationToken stop)
        {
            var socket = new Socket(address.AddressFamily, SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
            try
            {
                if (local is not null)
                {
                    socket.Bind(new IPEndPoint(local, 0));
                }

                await socket.ConnectAsync(address, port, stop).ConfigureAwait(false);
                socket.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.KeepAlive, true);
                return socket;
            }
            catch
            {
                socket.Dispose();
                throw;
            }
        }
    }

    // Keep the first address that the system gave us, but don't use up all the time on one kind.
    private static IEnumerable<IPAddress> ByTurns(IPAddress[] addresses)
    {
        var family = addresses[0].AddressFamily;
        var others = new Queue<IPAddress>(addresses.Where(a => a.AddressFamily != family));
        foreach (var address in addresses.Where(a => a.AddressFamily == family))
        {
            yield return address;
            if (others.TryDequeue(out var next))
            {
                yield return next;
            }
        }

        foreach (var address in others)
        {
            yield return address;
        }
    }

    /// <summary>Start the next attempt after a second, or right away on a refusal.</summary>
    internal static async Task<Socket> OpenAddressesAsync(
        IPAddress[] addresses, Func<IPAddress, CancellationToken, Task<Socket>> connect, TimeProvider clock, CancellationToken cancellation)
    {
        if (addresses.Length == 0)
        {
            throw new SocketException((int)SocketError.HostNotFound);
        }

        using var stop = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        var left = new Queue<IPAddress>(ByTurns(addresses));
        List<Task<Socket>> trying = [];
        try
        {
            while (true)
            {
                cancellation.ThrowIfCancellationRequested();
                if (left.TryDequeue(out var next))
                {
                    trying.Add(connect(next, stop.Token));
                }

                Task<Socket> first;
                try
                {
                    var wait = left.Count == 0 ? Timeout.InfiniteTimeSpan : TimeSpan.FromSeconds(1);
                    first = await Task.WhenAny(trying).WaitAsync(wait, clock, cancellation).ConfigureAwait(false);
                }
                catch (TimeoutException)
                {
                    continue;
                }

                cancellation.ThrowIfCancellationRequested();
                trying.Remove(first);
                try
                {
                    return await first.ConfigureAwait(false);
                }
                catch (SocketException) when (trying.Count > 0 || left.Count > 0)
                {
                    // Another address can still answer.
                }
            }
        }
        finally
        {
            stop.Cancel();
            foreach (var attempt in trying)
            {
                // An attempt may have succeeded just before it was cancelled.
                await ((Task)attempt).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
                if (attempt.IsCompletedSuccessfully)
                {
                    attempt.Result.Dispose();
                }
            }
        }
    }

    private static async Task<(Stream Stream, bool IsVouchedFor)> EncryptAsync(
        Stream stream, string host, TransportOptions options, CancellationToken cancellation)
    {
        CertificateRefusedException? refused = null;
        var isVouchedFor = false;
        var tls = new SslStream(stream, leaveInnerStreamOpen: false);
        try
        {
            var details = new SslClientAuthenticationOptions
            {
                TargetHost = host,
                EnabledSslProtocols = SslProtocols.Tls12 | SslProtocols.Tls13,
                ClientCertificates = options.ClientCertificate is null ? null : [options.ClientCertificate],

                // Asking would tell a third party which server is visited, and go out beside a proxy. Many
                // authorities no longer answer, and without an answer the certificate has to be taken anyway.
                CertificateRevocationCheckMode = X509RevocationMode.NoCheck,
                RemoteCertificateValidationCallback = (_, certificate, chain, errors) =>
                {
                    isVouchedFor = errors == SslPolicyErrors.None;
                    refused = Check(certificate, chain, errors, options);
                    return refused is null;
                },
            };
            await tls.AuthenticateAsClientAsync(details, cancellation).ConfigureAwait(false);
            return (tls, isVouchedFor);
        }
        catch (Exception e)
        {
            await tls.DisposeAsync().ConfigureAwait(false);
            if (refused is not null && e is not OperationCanceledException)
            {
                throw refused;
            }

            throw;
        }
    }

    internal static CertificateRefusedException? Check(
        X509Certificate? certificate, X509Chain? chain, SslPolicyErrors errors, TransportOptions options)
    {
        if (certificate is null)
        {
            return new CertificateRefusedException("", "", "none was sent", canBeAccepted: false);
        }

        var fingerprint = Convert.ToHexString(SHA256.HashData(certificate.GetRawCertData()));
        var isAccepted = IsAccepted(certificate, options.AcceptedCertificates);
        if (!options.AcceptedCertificates.IsEmpty && !isAccepted)
        {
            return new CertificateRefusedException(fingerprint, certificate.Subject, "it isn't the one accepted before", canBeAccepted: errors == SslPolicyErrors.None || !options.MustBeVouchedFor);
        }

        // A server that promised to stay secure must be vouched for, whatever was accepted before.
        return errors == SslPolicyErrors.None || (isAccepted && !options.MustBeVouchedFor)
            ? null
            : new CertificateRefusedException(fingerprint, certificate.Subject, Explain(certificate, chain, errors), canBeAccepted: !options.MustBeVouchedFor);
    }

    /// <summary>Whether a certificate has one of these SHA-256 or SHA-512 fingerprints.</summary>
    internal static bool IsAccepted(X509Certificate certificate, ImmutableArray<string> fingerprints)
    {
        var data = certificate.GetRawCertData();
        return fingerprints.Any(f =>
        {
            var wanted = f.Replace(":", "", StringComparison.Ordinal).Trim();
            return wanted.Equals(Convert.ToHexString(wanted.Length == 128 ? SHA512.HashData(data) : SHA256.HashData(data)), StringComparison.OrdinalIgnoreCase);
        });
    }

    private static string Explain(X509Certificate certificate, X509Chain? chain, SslPolicyErrors errors)
    {
        List<string> all = [];
        using var its = new X509Certificate2(certificate);
        if (its.NotAfter < DateTime.Now)
        {
            all.Add($"it expired on {its.NotAfter:D}");
        }
        else if (its.NotBefore > DateTime.Now)
        {
            all.Add($"it only counts from {its.NotBefore:D}");
        }

        if (errors.HasFlag(SslPolicyErrors.RemoteCertificateNameMismatch))
        {
            all.Add("it is for a server with another name");
        }

        if (errors.HasFlag(SslPolicyErrors.RemoteCertificateChainErrors))
        {
            if (certificate.Subject == certificate.Issuer)
            {
                all.Add("the server made it itself");
            }
            else if (all.Count == 0 || chain?.ChainStatus.Any(s => s.Status.HasFlag(X509ChainStatusFlags.UntrustedRoot) || s.Status.HasFlag(X509ChainStatusFlags.PartialChain)) == true)
            {
                all.Add("nobody that this computer trusts vouches for it");
            }
        }

        return all.Count > 0 ? string.Join(", and ", all) : "none was sent";
    }

    internal static string ToAscii(string host) => Ascii.IsValid(host) ? host : new IdnMapping().GetAscii(host);
}
