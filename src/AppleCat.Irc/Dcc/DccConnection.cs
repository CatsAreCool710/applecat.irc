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
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using AppleCat.Irc.Net;

namespace AppleCat.Irc.Dcc;

/// <summary>Waits for one person to connect to us.</summary>
public sealed class DccListener : IDisposable
{
    private readonly Socket _socket;

    private DccListener(Socket socket) => _socket = socket;

    /// <summary>The port it listens on.</summary>
    public int Port => ((IPEndPoint)_socket.LocalEndPoint!).Port;

    /// <summary>Listens on the first free port of these, or on any when both are 0.</summary>
    public static DccListener Open(int lowest, int highest)
    {
        for (var port = lowest; ; port++)
        {
            // Both kinds of address, unless the system has the newer one turned off.
            var hasBoth = Socket.OSSupportsIPv6;
            var socket = new Socket(hasBoth ? AddressFamily.InterNetworkV6 : AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
            try
            {
                if (hasBoth)
                {
                    socket.DualMode = true;
                }

                socket.ExclusiveAddressUse = true;
                socket.Bind(new IPEndPoint(hasBoth ? IPAddress.IPv6Any : IPAddress.Any, port));
                socket.Listen(1);
                return new DccListener(socket);
            }
            catch (SocketException) when (port < highest)
            {
                socket.Dispose();
            }
            catch
            {
                socket.Dispose();
                throw;
            }
        }
    }

    /// <summary>The first connection, whoever makes it. No other is let in afterwards.</summary>
    public Task<NetworkStream> AcceptAsync(CancellationToken cancellation) => AcceptAsync(null, cancellation);

    /// <summary>
    /// The first connection from an address. Others are turned away, and it goes on waiting. No
    /// other is let in afterwards.
    /// </summary>
    /// <param name="from">
    /// Where the person is. With null anyone who finds the port gets in first, so use that only
    /// when the address isn't known, as when the network hides it.
    /// </param>
    /// <param name="cancellation">Stops waiting.</param>
    public async Task<NetworkStream> AcceptAsync(IPAddress? from, CancellationToken cancellation)
    {
        var connection = await _socket.AcceptAsync(cancellation).ConfigureAwait(false);
        while (from is not null && !Plain(((IPEndPoint)connection.RemoteEndPoint!).Address).Equals(Plain(from)))
        {
            connection.Dispose();
            connection = await _socket.AcceptAsync(cancellation).ConfigureAwait(false);
        }

        _socket.Dispose();
        connection.NoDelay = true;
        return new NetworkStream(connection, ownsSocket: true);
    }

    // The same address can be written in the older way, in the newer, and with a network card's number.
    private static IPAddress Plain(IPAddress address) =>
        address.IsIPv4MappedToIPv6 ? address.MapToIPv4()
        : address.AddressFamily == AddressFamily.InterNetworkV6 ? new IPAddress(address.GetAddressBytes()) : address;

    /// <summary>Stops listening.</summary>
    public void Dispose() => _socket.Dispose();
}

/// <summary>Moves files over a direct connection.</summary>
public static class DccConnection
{
    /// <summary>How long nothing may happen before the other end counts as gone.</summary>
    public static readonly TimeSpan Patience = TimeSpan.FromMinutes(2);

    private const int BlockSize = 64 * 1024;
    private static readonly TimeSpan ConnectWithin = TimeSpan.FromSeconds(45);

    /// <summary>
    /// Connects to someone, through the proxy if there is one. When it fails, the exception or the one
    /// inside it is a <see cref="SocketException"/> that tells why, unless its text already does.
    /// </summary>
    /// <param name="address">Where they are.</param>
    /// <param name="port">The port there.</param>
    /// <param name="proxy">What to go through, or null.</param>
    /// <param name="from">The address of this computer that the user chose, or null for any. A proxy is reached without it.</param>
    /// <param name="cancellation">Stops it.</param>
    public static async Task<NetworkStream> OpenAsync(IPAddress address, int port, ProxySettings? proxy, IPAddress? from, CancellationToken cancellation)
    {
        ArgumentNullException.ThrowIfNull(address);
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        limit.CancelAfter(ConnectWithin);
        var host = (address.IsIPv4MappedToIPv6 ? address.MapToIPv4() : address).ToString();
        try
        {
            return await (proxy is null && from is not null ? LocalConnection.OpenAsync(host, port, from, limit.Token)
                : TcpTransportFactory.OpenStreamAsync(host, port, proxy, limit.Token)).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!cancellation.IsCancellationRequested)
        {
            throw new IOException("There was no answer.", new SocketException((int)SocketError.TimedOut));
        }
    }

    /// <summary>
    /// Encrypts a connection, as SSEND and SCHAT ask for. Whoever listened has the certificate, made
    /// for this one connection. Nobody vouches for it, so someone in the middle could have put their
    /// own there: only when both people see the same fingerprint are they connected to each other.
    /// The connection given here is closed with the one that comes back.
    /// </summary>
    /// <returns>The connection to use from now on, and the SHA-256 fingerprint of the certificate.</returns>
    public static async Task<(Stream Connection, string Fingerprint)> SecureAsync(Stream connection, bool hasListened, CancellationToken cancellation)
    {
        ArgumentNullException.ThrowIfNull(connection);
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        limit.CancelAfter(ConnectWithin);
        var fingerprint = "";
        var secure = new SslStream(connection, leaveInnerStreamOpen: false);
        try
        {
            if (hasListened)
            {
                using var own = Certificate();
                fingerprint = own.GetCertHashString(HashAlgorithmName.SHA256);
                await secure.AuthenticateAsServerAsync(new SslServerAuthenticationOptions { ServerCertificate = own, EnabledSslProtocols = SslProtocols.None }, limit.Token).ConfigureAwait(false);
            }
            else
            {
                await secure.AuthenticateAsClientAsync(
                    new SslClientAuthenticationOptions
                    {
                        TargetHost = "dcc",
                        RemoteCertificateValidationCallback = (_, certificate, _, _) =>
                        {
                            fingerprint = certificate?.GetCertHashString(HashAlgorithmName.SHA256) ?? "";
                            return fingerprint.Length > 0;
                        },
                    },
                    limit.Token).ConfigureAwait(false);
            }

            return (secure, fingerprint);
        }
        catch (OperationCanceledException) when (!cancellation.IsCancellationRequested)
        {
            await secure.DisposeAsync().ConfigureAwait(false);
            throw new IOException("Their client didn't start the encryption.");
        }
        catch (AuthenticationException e)
        {
            await secure.DisposeAsync().ConfigureAwait(false);
            throw new IOException("The connection couldn't be encrypted.", e);
        }
        catch
        {
            await secure.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    private static X509Certificate2 Certificate()
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var now = DateTimeOffset.UtcNow;
        using var made = new CertificateRequest("CN=dcc", key, HashAlgorithmName.SHA256).CreateSelfSigned(now.AddDays(-1), now.AddDays(2));

        // Windows only takes a key that it has in a store of its own.
        return X509CertificateLoader.LoadPkcs12(made.Export(X509ContentType.Pfx), null);
    }

    /// <summary>
    /// Receives a file, from where the stream stands. <paramref name="progress"/> hears how much
    /// of it there is. Throws an <see cref="IOException"/> when it ends too early.
    /// </summary>
    /// <param name="connection">The connection.</param>
    /// <param name="file">Where to write it.</param>
    /// <param name="size">The whole size, or null when it isn't known.</param>
    /// <param name="most">The most to accept when it isn't.</param>
    /// <param name="isTurbo">The sender doesn't want to hear how much has arrived.</param>
    /// <param name="progress">Hears how much there is. Called from any thread.</param>
    /// <param name="cancellation">Stops it.</param>
    public static async Task ReceiveAsync(
        Stream connection, Stream file, long? size, long most, bool isTurbo, Action<long>? progress, CancellationToken cancellation)
    {
        ArgumentNullException.ThrowIfNull(connection);
        ArgumentNullException.ThrowIfNull(file);
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        var total = file.Position;
        var buffer = new byte[BlockSize];

        // Most clients only ever read four bytes, which start again at 0 past 4 GB. Those that
        // know better expect eight for files of that size.
        var told = new byte[size > uint.MaxValue ? 8 : 4];
        var tells = !isTurbo;
        try
        {
            while (total < (size ?? most))
            {
                limit.CancelAfter(Patience);
                var count = await connection.ReadAsync(buffer.AsMemory(0, (int)Math.Min(buffer.Length, (size ?? most) - total)), limit.Token).ConfigureAwait(false);
                if (count == 0)
                {
                    break;
                }

                await file.WriteAsync(buffer.AsMemory(0, count), cancellation).ConfigureAwait(false);
                total += count;
                progress?.Invoke(total);
                if (tells)
                {
                    if (told.Length == 8)
                    {
                        BinaryPrimitives.WriteInt64BigEndian(told, total);
                    }
                    else
                    {
                        BinaryPrimitives.WriteUInt32BigEndian(told, unchecked((uint)total));
                    }

                    try
                    {
                        await connection.WriteAsync(told, limit.Token).ConfigureAwait(false);
                    }
                    catch (IOException)
                    {
                        // They don't listen any more, but the rest of the file may still be on its way.
                        tells = false;
                    }
                }
            }

            await file.FlushAsync(cancellation).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!cancellation.IsCancellationRequested)
        {
            throw new IOException("Timed out: no data for 2 minutes.");
        }

        if (total < size)
        {
            throw new IOException("They closed the connection before the end.");
        }

        if (size is null && total >= most)
        {
            // Only their closing it says that this was all.
            try
            {
                limit.CancelAfter(TimeSpan.FromSeconds(30));
                if (await connection.ReadAsync(new byte[1], limit.Token).ConfigureAwait(false) > 0)
                {
                    throw new IOException("It is bigger than what is accepted when no size is given.");
                }
            }
            catch (OperationCanceledException) when (!cancellation.IsCancellationRequested)
            {
                throw new IOException("They never said that this was all, and no more is accepted when no size is given.");
            }
        }
    }

    /// <summary>Sends a file, from where the stream stands, and waits until it has arrived.</summary>
    /// <param name="connection">The connection.</param>
    /// <param name="file">What to send.</param>
    /// <param name="progress">Hears how much has gone out. Called from any thread.</param>
    /// <param name="cancellation">Stops it.</param>
    public static async Task SendAsync(Stream connection, Stream file, Action<long>? progress, CancellationToken cancellation)
    {
        ArgumentNullException.ThrowIfNull(connection);
        ArgumentNullException.ThrowIfNull(file);
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        var size = file.Length;
        var arrived = new Arrivals(file.Position, size);
        var listening = arrived.ListenAsync(connection, limit);
        var total = file.Position;
        var buffer = new byte[BlockSize];
        try
        {
            while (total < size)
            {
                var count = await file.ReadAsync(buffer.AsMemory(0, (int)Math.Min(buffer.Length, size - total)), cancellation).ConfigureAwait(false);
                if (count == 0)
                {
                    throw new IOException("The file became shorter.");
                }

                limit.CancelAfter(Patience);
                total += count;
                arrived.Sent = total;
                await connection.WriteAsync(buffer.AsMemory(0, count), limit.Token).ConfigureAwait(false);
                progress?.Invoke(total);
            }

            // Closing now could cut off what is still on its way. Those who tell how much they
            // have will say when they have it all, and the others close when they see the end.
            arrived.IsAllSent = true;
            switch (connection)
            {
                case NetworkStream plain:
                    plain.Socket.Shutdown(SocketShutdown.Send);
                    break;
                case SslStream secure:
                    // This is more data to them. If they have the file and hang up without reading
                    // it, what they told us last is lost, so they get some time to say it first.
                    await Task.WhenAny(listening, Task.Delay(TimeSpan.FromSeconds(5), limit.Token)).ConfigureAwait(false);
                    await secure.ShutdownAsync().ConfigureAwait(false);
                    break;
            }

            limit.CancelAfter(Patience);
            await listening.ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!cancellation.IsCancellationRequested)
        {
            if (!arrived.IsEverything)
            {
                throw new IOException("Timed out: they stopped receiving.");
            }
        }
        catch (Exception e) when (e is IOException or SocketException && arrived.IsEverything)
        {
            // They hung up as soon as they had it.
        }
        finally
        {
            await limit.CancelAsync().ConfigureAwait(false);
            await listening.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        }

        if (arrived is { HasHeard: true, IsEverything: false })
        {
            throw new IOException("They closed the connection before the end.");
        }
    }

    /// <summary>
    /// What the receiver says about how much it has. That is four bytes each time, or eight for
    /// big files, and some clients send the four the other way around. The same bytes can mean a
    /// little in one way and everything in another, so each way counts by itself, until it says
    /// less than before or more than was sent.
    /// </summary>
    private sealed class Arrivals(long start, long size)
    {
        private readonly long[] _told = [start, start, start];
        private readonly bool[] _fits = [true, true, true];
        private long _sent = start;
        private volatile bool _isEverything;
        private volatile bool _hasHeard;
        private volatile bool _isAllSent;

        public bool IsEverything => _isEverything;

        public bool HasHeard => _hasHeard;

        /// <summary>How far we are, set before it goes out.</summary>
        public long Sent
        {
            set => Interlocked.Exchange(ref _sent, value);
        }

        public bool IsAllSent
        {
            set => _isAllSent = value;
        }

        public async Task ListenAsync(Stream connection, CancellationTokenSource limit)
        {
            var told = new byte[4];
            uint? half = null;
            while (true)
            {
                try
                {
                    await connection.ReadExactlyAsync(told, limit.Token).ConfigureAwait(false);
                }
                catch (IOException)
                {
                    if (half is not null && !_isEverything)
                    {
                        // Half of eight bytes is no answer of that kind, so all of them had four.
                        _fits[1] = false;
                        Decide();
                    }

                    return;
                }

                _hasHeard = true;
                var four = BinaryPrimitives.ReadUInt32BigEndian(told);
                Take(0, After(_told[0], four));
                Take(2, After(_told[2], BinaryPrimitives.ReadUInt32LittleEndian(told)));
                if (half is { } first)
                {
                    Take(1, unchecked((long)(((ulong)first << 32) | four)));
                }

                half = half is null ? four : null;

                Decide();
                if (_isAllSent)
                {
                    if (_isEverything)
                    {
                        return;
                    }

                    limit.CancelAfter(Patience);
                }
            }
        }

        private void Decide()
        {
            // The first that fits is the one that the protocol has.
            var way = Array.IndexOf(_fits, true);
            _isEverything = way >= 0 && _told[way] == size;
        }

        /// <summary>Four bytes start again at 0 past 4 GB.</summary>
        private static long After(long before, uint told)
        {
            var total = (before & ~(long)uint.MaxValue) | told;
            return total < before ? total + uint.MaxValue + 1 : total;
        }

        private void Take(int way, long total)
        {
            if (total < _told[way] || total > Interlocked.Read(ref _sent))
            {
                _fits[way] = false;
            }
            else
            {
                _told[way] = total;
            }
        }
    }
}
