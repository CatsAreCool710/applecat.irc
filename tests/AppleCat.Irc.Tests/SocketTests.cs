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

using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using AppleCat.Irc.Net;
using AppleCat.Irc.Session;

namespace AppleCat.Irc.Tests;

/// <summary>Real sockets, on this computer only.</summary>
public sealed class SocketTests : IDisposable
{
    private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
    private readonly CancellationTokenSource _limit = new(TimeSpan.FromSeconds(20));

    public SocketTests() => _listener.Start();

    private int Port => ((IPEndPoint)_listener.LocalEndpoint).Port;

    public void Dispose()
    {
        _listener.Dispose();
        _limit.Dispose();
    }

    private TransportOptions Options(bool tls = false, ProxySettings? proxy = null, bool mustBeVouchedFor = false, params string[] accepted) =>
        new(proxy is null ? "localhost" : "irc.test", proxy is null ? Port : 6667, tls, proxy, null, [.. accepted], mustBeVouchedFor);

    private async Task<Stream> Accept() => (await _listener.AcceptTcpClientAsync(_limit.Token)).GetStream();

    private static X509Certificate2 Certificate(int daysLeft = 1)
    {
        using var key = RSA.Create(2048);
        var request = new CertificateRequest("CN=localhost", key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        using var made = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-9), DateTimeOffset.UtcNow.AddDays(daysLeft));

        // Windows can't serve one whose key was never stored, so it goes round by a file's bytes.
        return X509CertificateLoader.LoadPkcs12(made.Export(X509ContentType.Pfx), null);
    }

    [Fact]
    public async Task Reads_lines_however_they_arrive()
    {
        var opening = new TcpTransportFactory().ConnectAsync(Options(), _limit.Token);
        await using var server = await Accept();
        await using var transport = await opening;
        await server.WriteAsync("one\r\ntw"u8.ToArray(), _limit.Token);
        Assert.Equal("one", Encoding.UTF8.GetString((await transport.ReadLineAsync(_limit.Token))!));
        await server.WriteAsync("o\n\r\n"u8.ToArray(), _limit.Token);
        Assert.Equal("two", Encoding.UTF8.GetString((await transport.ReadLineAsync(_limit.Token))!));
        await server.WriteAsync((byte[])[.. new byte[200_000].Select(_ => (byte)'x'), .. "\r\nafter\r\n"u8], _limit.Token);
        Assert.Equal("after", Encoding.UTF8.GetString((await transport.ReadLineAsync(_limit.Token))!));
        await transport.WriteLineAsync("hello"u8.ToArray(), _limit.Token);
        var received = new byte[7];
        await server.ReadExactlyAsync(received, _limit.Token);
        Assert.Equal("hello\r\n"u8.ToArray(), received);
        await server.DisposeAsync();
        Assert.Null(await transport.ReadLineAsync(_limit.Token));
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task Accepts_only_a_certificate_that_is_vouched_for_or_accepted(bool isAccepted, bool mustBeVouchedFor)
    {
        using var certificate = Certificate();
        var print = Convert.ToHexString(SHA256.HashData(certificate.RawData));
        var opening = new TcpTransportFactory().ConnectAsync(
            Options(tls: true, mustBeVouchedFor: mustBeVouchedFor, accepted: isAccepted ? [print.ToLowerInvariant()] : []), _limit.Token);
        await using var tls = new SslStream(await Accept());
        var serving = tls.AuthenticateAsServerAsync(certificate);
        if (isAccepted && !mustBeVouchedFor)
        {
            await using var transport = await opening;
            Assert.False(transport.IsVouchedFor);
            await serving;
            await tls.WriteAsync("hi\r\n"u8.ToArray(), _limit.Token);
            Assert.Equal("hi"u8.ToArray(), await transport.ReadLineAsync(_limit.Token));
        }
        else
        {
            Assert.Equal(print, (await Assert.ThrowsAsync<CertificateRefusedException>(() => opening)).Fingerprint);
        }

        await serving.ContinueWith(_ => { }, TaskScheduler.Default);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Refuses_an_expired_certificate_unless_it_is_that_one(bool isAccepted)
    {
        using var certificate = Certificate(daysLeft: -2);
        var opening = new TcpTransportFactory().ConnectAsync(
            Options(tls: true, accepted: isAccepted ? [string.Join(':', Convert.ToHexStringLower(SHA512.HashData(certificate.RawData)).Chunk(2).Select(p => new string(p)))] : []), _limit.Token);
        await using var tls = new SslStream(await Accept());
        var serving = tls.AuthenticateAsServerAsync(certificate);
        if (isAccepted)
        {
            await using var transport = await opening;
            Assert.False(transport.IsVouchedFor);
        }
        else
        {
            var refused = await Assert.ThrowsAsync<CertificateRefusedException>(() => opening);
            Assert.True(refused.CanBeAccepted);
            Assert.Equal($"it expired on {certificate.NotAfter:D}, and the server made it itself", refused.Problems);
        }

        await serving.ContinueWith(_ => { }, TaskScheduler.Default);
    }

    [Theory]
    [InlineData("irc.example.org", true, true, true)]
    [InlineData("irc.example.org", true, false, false)]
    [InlineData("IRC.example.org", false, true, true)]
    [InlineData("files.example.org", true, false, true)]
    [InlineData("files.example.org", false, true, false)]
    public void A_file_goes_only_to_the_certificate_that_is_trusted(string host, bool isValid, bool isTrusted, bool isFine)
    {
        using var certificate = Certificate();
        using var trusted = Certificate();
        var errors = isValid ? SslPolicyErrors.None : SslPolicyErrors.RemoteCertificateChainErrors;
        var settings = new NetworkSettings { Host = "irc.example.org", Nick = "me", AcceptedCertificates = [Convert.ToHexString(SHA256.HashData((isTrusted ? certificate : trusted).RawData))] };
        Assert.Equal(isFine, FileUpload.IsFine(host, certificate, errors, settings, out var other));
        Assert.Equal(host == "irc.example.org" && !isTrusted, other is not null);

        // Without one that is trusted, a valid one is needed everywhere.
        Assert.Equal(isValid, FileUpload.IsFine(host, certificate, errors, settings with { AcceptedCertificates = [] }, out other));
        Assert.Null(other);
        Assert.False(FileUpload.IsFine(host, null, SslPolicyErrors.RemoteCertificateNotAvailable, settings, out _));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Nothing_of_a_file_goes_to_another_certificate(bool isTrusted)
    {
        using var certificate = Certificate();
        var print = Convert.ToHexString(SHA256.HashData(certificate.RawData));
        var settings = new NetworkSettings
        {
            Host = "localhost",
            Nick = "me",
            Login = new LoginDetails { Account = "ann", Password = "pw" },
            AcceptedCertificates = [isTrusted ? print : new string('A', 64)],
        };
        var serving = Serve(certificate);
        using var content = new MemoryStream("the file"u8.ToArray());
        var sending = FileUpload.SendAsync(new Uri($"https://localhost:{Port}/upload"), settings, true, content, "a", "text/plain", _limit.Token);
        if (isTrusted)
        {
            Assert.Equal($"https://localhost:{Port}/1", (await sending).AbsoluteUri);
        }
        else
        {
            var refused = await Assert.ThrowsAsync<RequestFailedException>(() => sending);
            Assert.Equal(("UNREACHABLE", print, "localhost"), (refused.Code, refused.Certificate?.Fingerprint, refused.Certificate?.Host));
            Assert.Contains(print, refused.Message, StringComparison.Ordinal);
        }

        _listener.Stop();
        var heard = await serving;
        Assert.Equal(isTrusted, heard.Contains("Authorization: Basic", StringComparison.Ordinal));
        Assert.Equal(isTrusted, heard.Length > 0);
    }

    /// <summary>Takes files from everyone who connects, one after the other, and gives all that it heard.</summary>
    private async Task<string> Serve(X509Certificate2 certificate)
    {
        var heard = "";
        while (true)
        {
            try
            {
                using var client = await _listener.AcceptTcpClientAsync(_limit.Token);
                await using var tls = new SslStream(client.GetStream());
                await tls.AuthenticateAsServerAsync(certificate);
                var buffer = new byte[8192];
                var text = "";
                while (!text.Contains("the file", StringComparison.Ordinal) && await tls.ReadAsync(buffer, _limit.Token) is > 0 and var count)
                {
                    heard += Encoding.UTF8.GetString(buffer, 0, count);
                    text += Encoding.UTF8.GetString(buffer, 0, count);
                    if (text.StartsWith("OPTIONS", StringComparison.Ordinal))
                    {
                        await tls.WriteAsync("HTTP/1.1 204 No Content\r\nConnection: close\r\n\r\n"u8.ToArray(), _limit.Token);
                        break;
                    }
                }

                if (text.StartsWith("POST", StringComparison.Ordinal))
                {
                    await tls.WriteAsync("HTTP/1.1 201 Created\r\nLocation: /1\r\nContent-Length: 0\r\n\r\n"u8.ToArray(), _limit.Token);
                }
            }
            catch (Exception e) when (e is IOException or System.Security.Authentication.AuthenticationException)
            {
                // It was refused.
            }
            catch (Exception e) when (e is SocketException or ObjectDisposedException or InvalidOperationException)
            {
                return heard;
            }
        }
    }

    [Fact]
    public async Task Goes_through_a_socks_proxy_by_name()
    {
        var proxy = new ProxySettings { Host = "localhost", Port = Port, UserName = "u", Password = "p" };
        var opening = new TcpTransportFactory().ConnectAsync(Options(proxy: proxy), _limit.Token);
        await using var server = await Accept();
        Assert.Equal([5, 1, 2], await Read(server, 3));
        await server.WriteAsync(new byte[] { 5, 2 }, _limit.Token);
        Assert.Equal([1, 1, (byte)'u', 1, (byte)'p'], await Read(server, 5));
        await server.WriteAsync(new byte[] { 1, 0 }, _limit.Token);
        Assert.Equal([5, 1, 0, 3, 8, .. "irc.test"u8, 0x1A, 0x0B], await Read(server, 15));
        await server.WriteAsync((byte[])[5, 0, 0, 1, 1, 2, 3, 4, 0, 1, .. "hi\r\n"u8], _limit.Token);
        await using var transport = await opening;
        Assert.Equal("hi"u8.ToArray(), await transport.ReadLineAsync(_limit.Token));
    }

    [Theory]
    [InlineData("200 OK", true)]
    [InlineData("407 Login needed", false)]
    public async Task Goes_through_an_http_proxy(string status, bool works)
    {
        var proxy = new ProxySettings { Kind = ProxyKind.Http, Host = "localhost", Port = Port, UserName = "u", Password = "p" };
        var opening = new TcpTransportFactory().ConnectAsync(Options(proxy: proxy), _limit.Token);
        await using var server = await Accept();
        const string Expected = "CONNECT irc.test:6667 HTTP/1.1\r\nHost: irc.test:6667\r\nProxy-Authorization: Basic dTpw\r\n\r\n";
        Assert.Equal(Expected, Encoding.ASCII.GetString(await Read(server, Expected.Length)));
        await server.WriteAsync(Encoding.ASCII.GetBytes($"HTTP/1.1 {status}\r\nX: y\r\n\r\nhi\r\n"), _limit.Token);
        if (works)
        {
            await using var transport = await opening;
            Assert.Equal("hi"u8.ToArray(), await transport.ReadLineAsync(_limit.Token));
        }
        else
        {
            await Assert.ThrowsAsync<ProxyException>(() => opening);
        }
    }

    [Fact]
    public async Task A_whole_network_works_over_a_real_socket()
    {
        await using var network = new IrcNetwork(
            new NetworkSettings { Host = "localhost", Port = Port, UseTls = false, Nick = "me", Channels = [new("#a")] });
        network.Connect();
        await using var server = await Accept();
        using var reader = new StreamReader(server);
        async Task Expect(string line)
        {
            while (await reader.ReadLineAsync(_limit.Token) != line)
            {
            }
        }

        await Expect("NICK me");
        await server.WriteAsync(":s 001 me :Hi me!u@h\r\n:s 376 me :End\r\n"u8.ToArray(), _limit.Token);
        await Expect("JOIN #a");
        await server.WriteAsync(Encoding.Latin1.GetBytes(":me!u@h JOIN #a\r\n:ann!u@h PRIVMSG #a :été\r\n"), _limit.Token);
        await foreach (var happened in network.Events.ReadAllAsync(_limit.Token))
        {
            if (happened is MessageEvent message)
            {
                Assert.Equal("été", message.Text);
                break;
            }
        }

        var leaving = network.DisconnectAsync("bye");
        await Expect("QUIT bye");
        await server.DisposeAsync();
        await leaving.WaitAsync(_limit.Token);
    }

    [Fact]
    public async Task A_closed_port_is_unreachable()
    {
        var port = Port;
        _listener.Stop();
        await using var network = new IrcNetwork(
            new NetworkSettings { Host = "127.0.0.1", Port = port, UseTls = false, Nick = "me", ReconnectsAutomatically = false });
        network.Connect();
        await foreach (var happened in network.Events.ReadAllAsync(_limit.Token))
        {
            if (happened is DisconnectedEvent ended)
            {
                Assert.Equal(DisconnectReason.Unreachable, ended.Reason);
                break;
            }
        }
    }

    private async Task<byte[]> Read(Stream stream, int count)
    {
        var bytes = new byte[count];
        await stream.ReadExactlyAsync(bytes, _limit.Token);
        return bytes;
    }
}
