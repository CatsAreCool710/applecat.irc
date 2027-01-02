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
using System.Text;
using AppleCat.Irc.Net;
using AppleCat.Irc.Session;

namespace AppleCat.Irc.Tests;

/// <summary>Files, facts kept by the server, ZNC's playback on request, and encryption between programs.</summary>
public sealed class SharingTests
{
    [Fact]
    public void Follows_and_changes_what_soju_shares_between_devices()
    {
        var session = new IrcSession(new SessionOptions { Nick = "me", IsSecure = true, MetadataKeys = ["soju.im/muted", "soju.im/pinned"] });
        var t = Tester.For(session);
        t.Server(":s CAP * LS :batch draft/metadata-2", ":s CAP * ACK :batch draft/metadata-2", ":s 001 me :Hi", ":s 376 me :End");
        Assert.Contains("METADATA * SUB soju.im/muted soju.im/pinned", t.Sent);
        t.Clear();
        t.Server(
            ":s BATCH +a metadata #a", "@batch=a :s 761 me #a soju.im/muted * :1", ":s BATCH -a", ":s 770 me soju.im/muted soju.im/pinned",
            ":s METADATA #b soju.im/pinned * :1", ":s METADATA #b soju.im/pinned *", ":s 766 me #c soju.im/muted :no value");
        Assert.Equal(
            [("#a", "soju.im/muted", "1"), ("#b", "soju.im/pinned", "1"), ("#b", "soju.im/pinned", null), ("#c", "soju.im/muted", null)],
            t.Events.OfType<MetadataEvent>().Select(e => (e.Target, e.Key, e.Value)));
        Assert.Equal(["soju.im/muted", "soju.im/pinned"], Assert.Single(t.Events.OfType<MetadataFollowedEvent>()).Keys);
        t.Do(t.Session.SetMetadata("#a", "soju.im/muted", "0"));
        t.Do(t.Session.SetMetadata("#a", "soju.im/muted", null));
        Assert.Equal(["METADATA #a SET soju.im/muted 0", "METADATA #a SET soju.im/muted"], t.Sent);
        Assert.Throws<RequestFailedException>(() => Tester.Ready().Session.SetMetadata("#a", "x", "1"));
    }

    [Fact]
    public void Plays_and_forgets_what_znc_kept()
    {
        var t = Tester.Ready("batch server-time znc.in/playback");
        t.Do(t.Session.PlayAgain("#a", DateTimeOffset.FromUnixTimeMilliseconds(1500)));
        t.Do(t.Session.PlayAgain("*", null));
        t.Do(t.Session.ForgetPlayback("bob"));
        Assert.Equal(["ZNC *playback PLAY #a 1.500", "ZNC *playback PLAY * 0", "ZNC *playback CLEAR bob"], t.Sent);
        Assert.Throws<RequestFailedException>(() => Tester.Ready().Session.ForgetPlayback("bob"));
    }

    [Theory]
    [InlineData(PlaybackRange.Missed, "99.999999")]
    [InlineData(PlaybackRange.Everything, "0")]
    [InlineData(PlaybackRange.None, null)]
    public async Task Asks_znc_for_as_much_as_is_wanted(PlaybackRange range, string? from)
    {
        await using var p = new Pretend(new NetworkSettings
        {
            Host = "irc.example.org",
            Nick = "me",
            Playback = range,
            ClearsPlayback = true,
            SeenUpTo = DateTimeOffset.FromUnixTimeSeconds(100),
        });
        p.Network.Connect();
        var server = await p.Accept();
        await server.Expect("USER");
        server.Send(":s CAP * LS :batch znc.in/playback", ":s CAP * ACK :batch znc.in/playback", ":s 001 me :Hi", ":s 376 me :End");
        await p.Next<ReadyEvent>();
        if (from is null)
        {
            // The next line to come shows that nothing was asked for.
            await p.Network.PlayAgainAsync("#only", null);
            Assert.Equal("ZNC *playback PLAY #only 0", await server.Expect("ZNC"));
            return;
        }

        Assert.Equal($"ZNC *playback PLAY * {from}", await server.Expect("ZNC"));

        // Only what was played: what was said in detached channels isn't, and would be lost.
        server.Send(
            ":s BATCH +1 znc.in/playback #a", "@batch=1 :ann!u@h PRIVMSG #a :one", "@batch=1 :ann!u@h PRIVMSG #A :two", ":s BATCH -1",
            ":s BATCH +2 znc.in/playback ann", "@batch=2 :ann!u@h PRIVMSG me :three", ":s BATCH -2", ":s PONG s applecat-played");
        Assert.Equal("ZNC *playback CLEAR #a,ann", await server.Expect("ZNC"));
    }

    [Fact]
    public void Encrypts_what_is_said_and_reads_what_comes()
    {
        var t = Tester.For(new IrcSession(new SessionOptions { Nick = "me", IsSecure = true, Cipher = new Backwards() }));
        t.Server(":s CAP * LS :echo-message", ":s CAP * ACK :echo-message", ":s 001 me :Hi", ":s 005 me CHANTYPES=# STATUSMSG=@ :are", ":s 376 me :End", ":me!u@h JOIN #secret");
        t.Clear();
        t.Do(t.Session.Say("#secret", "hello", MessageKind.Message).Effects);
        t.Do(t.Session.Say("#secret", "waves", MessageKind.Action).Effects);
        t.Do(t.Session.Say("@#secret", "ops", MessageKind.Message).Effects);
        t.Do(t.Session.Say("#open", "hello", MessageKind.Message).Effects);
        Assert.Equal(["PRIVMSG #secret :+X olleh", "PRIVMSG #secret :\u0001ACTION +X sevaw\u0001", "PRIVMSG @#secret :+X spo", "PRIVMSG #open hello"], t.Sent);

        // The echo is matched by what it says, so the message isn't thought lost.
        t.Do(t.Session.Written(1));
        t.Server(":me!u@h PRIVMSG #secret :+X olleh", ":bob!b@h PRIVMSG #secret :+X iH", ":bob!b@h PRIVMSG #secret :plain", ":bob!b@h TOPIC #secret :+X cipot");
        Assert.Equal(
            [("hello", true, 1L), ("Hi", true, null), ("plain", false, (long?)null)],
            t.Events.OfType<MessageEvent>().Select(m => (m.Text, m.IsEncrypted, m.SendId)));
        Assert.Equal("topic", Assert.Single(t.Events.OfType<TopicEvent>()).Topic);

        // Every piece of a long text fits in a line once encrypted.
        t.Clear();
        t.Do(t.Session.Say("#secret", string.Join(' ', Enumerable.Repeat("words", 200)), MessageKind.Message).Effects);
        Assert.True(t.Sent.Count > 2);
        Assert.All(t.Sent, line => Assert.InRange(line.Length, 20, 502));
        Assert.All(t.Sent, line => Assert.StartsWith("PRIVMSG #secret :+X ", line, StringComparison.Ordinal));
    }

    /// <summary>What is encrypted is UTF-8, whatever the network sends otherwise.</summary>
    [Fact]
    public void Long_encrypted_text_fits_in_lines_in_an_old_encoding_too()
    {
        Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
        var t = Tester.For(new IrcSession(new SessionOptions { Nick = "me", IsSecure = true, Cipher = new Backwards(), Encoding = Encoding.GetEncoding(1251) }));
        t.Server(":s CAP * LS :", ":s 001 me :Hi", ":s 005 me CHANTYPES=# :are", ":s 376 me :End", ":me!u@h JOIN #secret");
        t.Clear();
        t.Do(t.Session.Say("#secret", new string('\u0436', 300), MessageKind.Message).Effects);
        Assert.Equal(2, t.Sent.Count);
        Assert.All(t.Sent, line => Assert.InRange(Encoding.UTF8.GetByteCount(line), 20, 510));
    }

    /// <summary>Text the other way around, which takes three bytes more. It stands in for a real cipher.</summary>
    private sealed class Backwards : IMessageCipher
    {
        public int? RoomFor(string conversation, int room) => conversation == "#secret" ? room - 3 : null;

        public string Encrypt(string conversation, string text) => "+X " + string.Concat(text.Reverse());

        public string? Decrypt(string conversation, string text) =>
            conversation == "#secret" && text.StartsWith("+X ", StringComparison.Ordinal) ? string.Concat(text[3..].Reverse()) : null;
    }

    [Fact]
    public async Task Sends_a_file_with_the_login_and_gives_its_link()
    {
        using var host = new Host((request, answer) =>
        {
            if (request.HttpMethod == "OPTIONS")
            {
                answer.AddHeader("Accept-Post", "image/*, text/plain");
                answer.StatusCode = 204;
                return;
            }

            Assert.Equal("Basic " + Convert.ToBase64String(Encoding.UTF8.GetBytes("ann:pw")), request.Headers["Authorization"]);
            Assert.Equal("attachment; filename=\"my caf_.txt\"", request.Headers["Content-Disposition"]);
            using var reader = new StreamReader(request.InputStream);
            Assert.Equal("some text", reader.ReadToEnd());
            answer.StatusCode = 201;
            answer.AddHeader("Location", "/files/1.txt");
        });
        var settings = Settings("localhost");
        using var content = new MemoryStream("some text"u8.ToArray());
        var link = await FileUpload.SendAsync(host.Place, settings, false, content, @"C:\x\my café.txt", "text/plain", TestContext.Current.CancellationToken);
        Assert.Equal(new Uri(host.Place, "/files/1.txt"), link);

        // The type is refused before anything is sent.
        var refused = await Assert.ThrowsAsync<RequestFailedException>(() =>
            FileUpload.SendAsync(host.Place, settings, false, content, "a.zip", "application/zip", TestContext.Current.CancellationToken));
        Assert.Equal("WRONG_TYPE", refused.Code);
        Assert.Null(host.Problem);
    }

    [Fact]
    public async Task Keeps_the_password_from_other_hosts_and_from_open_connections()
    {
        var sawLogin = false;
        using var host = new Host((request, answer) =>
        {
            sawLogin |= request.Headers["Authorization"] is not null;
            answer.StatusCode = request.HttpMethod == "OPTIONS" ? 204 : 401;
        });
        using var content = new MemoryStream([1]);
        var asked = await Assert.ThrowsAsync<RequestFailedException>(() =>
            FileUpload.SendAsync(host.Place, Settings("irc.example.org"), false, content, "a", "image/png", TestContext.Current.CancellationToken));
        Assert.Equal(("UNTRUSTED_HOST", false), (asked.Code, sawLogin));
        var insecure = await Assert.ThrowsAsync<RequestFailedException>(() =>
            FileUpload.SendAsync(host.Place, Settings("localhost"), true, content, "a", "image/png", TestContext.Current.CancellationToken));
        Assert.Equal(("INSECURE", false), (insecure.Code, sawLogin));
    }

    /// <summary>A web server that says what it is told to, and then holds the connection open.</summary>
    private static async Task<(Uri Place, Task<string> Asked)> Raw(string answer, CancellationToken stop)
    {
        var listener = new System.Net.Sockets.TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var place = new Uri($"http://localhost:{((IPEndPoint)listener.LocalEndpoint).Port}/upload");
        await Task.Yield();
        return (place, Task.Run(async () =>
        {
            using (listener)
            {
                var all = "";
                while (true)
                {
                    using var client = await listener.AcceptTcpClientAsync(stop);
                    var stream = client.GetStream();
                    var buffer = new byte[8192];
                    var text = "";
                    while (!text.Contains("the file", StringComparison.Ordinal) && await stream.ReadAsync(buffer, stop) is > 0 and var count)
                    {
                        text += Encoding.UTF8.GetString(buffer, 0, count);
                        if (text.StartsWith("OPTIONS", StringComparison.Ordinal))
                        {
                            await stream.WriteAsync("HTTP/1.1 204 No Content\r\nConnection: close\r\n\r\n"u8.ToArray(), stop);
                            break;
                        }
                    }

                    all += text;
                    if (text.StartsWith("POST", StringComparison.Ordinal))
                    {
                        await stream.WriteAsync(Encoding.ASCII.GetBytes(answer), stop);
                        _ = await stream.ReadAtLeastAsync(buffer, 1, throwOnEndOfStream: false, stop);
                        return all;
                    }
                }
            }
        }, stop));
    }

    [Fact]
    public async Task A_file_goes_from_the_chosen_address_or_not_at_all()
    {
        var stop = TestContext.Current.CancellationToken;
        using var content = new MemoryStream("the file"u8.ToArray());
        var (place, _) = await Raw("HTTP/1.1 201 Created\r\nLocation: /1\r\nContent-Length: 0\r\n\r\n", stop);
        var own = Settings("localhost") with { LocalAddress = IPAddress.Parse("192.0.2.77") };
        var refused = await Assert.ThrowsAsync<RequestFailedException>(() => FileUpload.SendAsync(place, own, false, content, "a", "text/plain", stop));
        Assert.Contains("192.0.2.77", refused.Message, StringComparison.Ordinal);
        own = own with { LocalAddress = IPAddress.Loopback };
        using var again = new MemoryStream("the file"u8.ToArray());
        Assert.Equal(new Uri(place, "/1"), await FileUpload.SendAsync(place, own, false, again, "a", "text/plain", stop));
    }

    [Fact]
    public async Task Does_not_wait_for_an_answer_without_end()
    {
        var stop = TestContext.Current.CancellationToken;
        using var content = new MemoryStream("the file"u8.ToArray());

        // It promises far more than it sends. The link is known by then.
        var (place, asked) = await Raw("HTTP/1.1 201 Created\r\nLocation: /1\r\nContent-Length: 99999999999\r\n\r\nx", stop);
        var link = await FileUpload.SendAsync(place, Settings("localhost"), false, content, "a", "text/plain", stop).WaitAsync(TimeSpan.FromSeconds(10), stop);
        Assert.Equal(new Uri(place, "/1"), link);
        Assert.Contains("Authorization: Basic", await asked.WaitAsync(TimeSpan.FromSeconds(10), stop));

        // A big one that goes out slowly but steadily is fine, though all of it takes longer than an answer
        // may. Connecting alone can take two seconds on a busy computer.
        using var slow = new SlowStream(20, TimeSpan.FromMilliseconds(250));
        (place, asked) = await Raw("HTTP/1.1 201 Created\r\nLocation: /2\r\nContent-Length: 0\r\n\r\n", stop);
        link = await FileUpload.SendAsync(place, Settings("localhost"), false, slow, "a", "text/plain", stop, TimeSpan.FromSeconds(4)).WaitAsync(TimeSpan.FromSeconds(30), stop);
        Assert.Equal(new Uri(place, "/2"), link);

        // This one never says anything. The time has to be enough to connect, or it is never asked at all.
        using var again = new MemoryStream("the file"u8.ToArray());
        (place, asked) = await Raw("", stop);
        var silent = await Assert.ThrowsAsync<RequestFailedException>(() => FileUpload.SendAsync(
            place, Settings("localhost"), false, again, "a", "text/plain", stop, TimeSpan.FromSeconds(4)).WaitAsync(TimeSpan.FromSeconds(30), stop));
        Assert.Equal("TIMEOUT", silent.Code);
        Assert.Contains("the file", await asked.WaitAsync(TimeSpan.FromSeconds(10), stop));
    }

    [Theory]
    [InlineData("Upload-Limit: maxsize=52000000\r\n", "The file is too big for the server. It takes files up to 52 MB.")]
    [InlineData("Upload-Limit: max-append-size=5, max-size=900\r\n", "The file is too big for the server. It takes files up to 900 bytes.")]
    [InlineData("Upload-Limit: maxsize=many\r\n", "The file is too big for the server.")]
    [InlineData("Upload-Limit: maxsize\r\n", "The file is too big for the server.")]
    [InlineData("", "The file is too big for the server.")]
    public async Task Says_how_big_a_file_may_be(string limit, string expected)
    {
        var stop = TestContext.Current.CancellationToken;
        using var listener = new System.Net.Sockets.TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var server = Task.Run(async () =>
        {
            // First the question about types, and then the file. As soju does, it answers once it knows the length, and doesn't take the rest.
            for (var n = 0; n < 2; n++)
            {
                using var client = await listener.AcceptTcpClientAsync(stop);
                var stream = client.GetStream();
                var all = "";
                var piece = new byte[4096];
                while (!all.Contains("\r\n\r\n", StringComparison.Ordinal))
                {
                    all += Encoding.ASCII.GetString(piece, 0, await stream.ReadAsync(piece, stop));
                }

                var answer = n == 0 ? "HTTP/1.1 204 No Content\r\nConnection: close\r\n\r\n"
                    : $"HTTP/1.1 413 Request Entity Too Large\r\n{limit}Connection: close\r\nContent-Length: 0\r\n\r\n";
                await stream.WriteAsync(Encoding.ASCII.GetBytes(answer), stop);
                client.Client.Shutdown(System.Net.Sockets.SocketShutdown.Send);
                await Task.Delay(500, stop);
            }
        }, stop);

        using var content = new MemoryStream(new byte[60_000_000]);
        var refused = await Assert.ThrowsAsync<RequestFailedException>(() => FileUpload.SendAsync(
            new Uri($"http://localhost:{((IPEndPoint)listener.LocalEndpoint).Port}/upload"), Settings("localhost"), false, content, "a.mp4", "video/mp4", stop));
        Assert.Equal(("TOO_BIG", expected), (refused.Code, refused.Message));
        await server;
    }

    [Fact]
    public async Task Sends_no_password_to_another_computer_without_encryption()
    {
        // The proxy makes it another computer, whatever its name.
        var stop = TestContext.Current.CancellationToken;
        var (proxy, asked) = await Raw("HTTP/1.1 401 No\r\nContent-Length: 0\r\n\r\n", stop);
        var settings = new NetworkSettings
        {
            Host = "irc.test",
            Nick = "me",
            Login = new LoginDetails { Account = "ann", Password = "pw" },
            Proxy = new ProxySettings { Kind = ProxyKind.Http, Host = "127.0.0.1", Port = proxy.Port },
        };
        using var content = new MemoryStream("the file"u8.ToArray());
        var refused = await Assert.ThrowsAsync<RequestFailedException>(() =>
            FileUpload.SendAsync(new Uri("http://irc.test/upload"), settings, false, content, "a", "text/plain", stop));
        Assert.Equal("INSECURE", refused.Code);
        Assert.DoesNotContain("Authorization", await asked);
    }

    [Theory]
    [InlineData("irc.example.org", true)]
    [InlineData("files.irc.example.org", true)]
    [InlineData("files.example.org", false)]
    [InlineData("evilirc.example.org", false)]
    [InlineData("allowed.example.org", true)]
    public void Knows_whose_host_it_is(string host, bool isTrusted) => Assert.Equal(isTrusted, FileUpload.IsTrusted(host, Settings("irc.example.org")));

    private static NetworkSettings Settings(string host) => new()
    {
        Host = host,
        Nick = "me",
        Login = new LoginDetails { Account = "ann", Password = "pw" },
        TrustedUploadHosts = ["allowed.example.org"],
    };

    /// <summary>A web server on this computer only.</summary>
    private sealed class Host : IDisposable
    {
        private readonly HttpListener _listener;

        public Host(Action<HttpListenerRequest, HttpListenerResponse> answer)
        {
            // Any free port. Someone else can take it between finding and using it, so try a few.
            for (var tries = 0; ; tries++)
            {
                using (var finder = new System.Net.Sockets.TcpListener(IPAddress.Loopback, 0))
                {
                    finder.Start();
                    Place = new Uri($"http://localhost:{((IPEndPoint)finder.LocalEndpoint).Port}/upload");
                }

                _listener = new HttpListener { Prefixes = { new Uri(Place, "/").ToString() } };
                try
                {
                    _listener.Start();
                    break;
                }
                catch (HttpListenerException) when (tries < 5)
                {
                }
            }

            _ = Task.Run(async () =>
            {
                while (_listener.IsListening)
                {
                    HttpListenerContext context;
                    try
                    {
                        context = await _listener.GetContextAsync();
                    }
                    catch (Exception e) when (e is HttpListenerException or ObjectDisposedException)
                    {
                        return;
                    }

                    try
                    {
                        answer(context.Request, context.Response);
                    }
                    catch (Exception e)
                    {
                        Problem = e;
                        context.Response.StatusCode = 500;
                    }

                    context.Response.Close();
                }
            });
        }

        public Uri Place { get; }

        public Exception? Problem { get; private set; }

        public void Dispose() => _listener.Close();
    }
}

/// <summary>A file that comes a piece at a time, and ends as the test's others do.</summary>
internal sealed class SlowStream(int pieces, TimeSpan every) : Stream
{
    private int _left = pieces;

    public override bool CanRead => true;

    public override bool CanSeek => false;

    public override bool CanWrite => false;

    public override long Length => throw new NotSupportedException();

    public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }

    public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
    {
        if (_left == 0)
        {
            return 0;
        }

        await Task.Delay(every, cancellationToken);
        return --_left == 0 ? "the file"u8.TryCopyTo(buffer.Span) ? 8 : 0 : "piece"u8.TryCopyTo(buffer.Span) ? 5 : 0;
    }

    public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();

    public override void Flush()
    {
    }

    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

    public override void SetLength(long value) => throw new NotSupportedException();

    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
}
