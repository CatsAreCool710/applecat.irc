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
using System.Net;
using System.Net.Http.Headers;
using System.Net.Security;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using AppleCat.Irc.Session;

namespace AppleCat.Irc.Net;

/// <summary>Sends files to the place a server offers for them (soju.im/FILEHOST), which gives links to share.</summary>
internal static class FileUpload
{
    /// <summary>How long the server may take to answer once it has the whole file.</summary>
    private static readonly TimeSpan AnswerWithin = TimeSpan.FromMinutes(2);

    /// <summary>Throws <see cref="RequestFailedException"/> with the reason when the server won't have it.</summary>
    public static async Task<Uri> SendAsync(
        Uri place, NetworkSettings settings, bool isSecure, Stream content, string name, string type, CancellationToken cancellation,
        TimeSpan? answerWithin = null)
    {
        if (place.Scheme != Uri.UriSchemeHttps && (isSecure || place.Scheme != Uri.UriSchemeHttp))
        {
            throw new RequestFailedException("INSECURE", "The server wants files sent without encryption.");
        }

        CertificateRefusedException? refused = null;
        using var handler = Handler(settings);
        handler.SslOptions.RemoteCertificateValidationCallback = (_, certificate, _, errors) =>
        {
            var isFine = IsFine(place.IdnHost, certificate, errors, settings, out var other);
            refused = other;
            return isFine;
        };
        using var client = new HttpClient(handler) { Timeout = Timeout.InfiniteTimeSpan };
        var login = Login(settings);
        var isTrusted = IsTrusted(place.IdnHost, settings);
        var isPrivate = place.Scheme == Uri.UriSchemeHttps || (settings.Proxy is null && IrcNetwork.IsThisComputer(place.IdnHost));
        if (login is not null && isTrusted && isPrivate)
        {
            client.DefaultRequestHeaders.Authorization = login;
        }

        await CheckTypeAsync(client, place, type, cancellation).ConfigureAwait(false);
        using var patience = CancellationTokenSource.CreateLinkedTokenSource(cancellation);

        // It counts from the last piece that went out, since a big file can take long.
        using var body = new WatchedContent(content, () => patience.CancelAfter(answerWithin ?? AnswerWithin));
        patience.CancelAfter(answerWithin ?? AnswerWithin);
        body.Headers.ContentType = MediaTypeHeaderValue.TryParse(type, out var parsed) ? parsed : new("application/octet-stream");
        body.Headers.ContentDisposition = new ContentDispositionHeaderValue("attachment") { FileName = PlainName(name) };
        try
        {
            // Everything that matters is in the headers. The rest could be of any size.
            using var question = new HttpRequestMessage(HttpMethod.Post, place) { Content = body };

            // A server that won't have a big file says so and hangs up before all of it is there. While the file is still
            // going out, the reason would be lost. So the file waits a moment for the server to want it.
            question.Headers.ExpectContinue = content.CanSeek && content.Length > 1_000_000;
            using var answer = await client.SendAsync(question, HttpCompletionOption.ResponseHeadersRead, patience.Token).ConfigureAwait(false);
            if (answer.StatusCode == HttpStatusCode.Created && answer.Headers.Location is { } location)
            {
                var link = new Uri(place, location);
                return link.Scheme == Uri.UriSchemeHttps || link.Scheme == Uri.UriSchemeHttp
                    ? link : throw new RequestFailedException("BAD_LINK", "The server sent an invalid link.");
            }

            throw answer.StatusCode switch
            {
                HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden when login is not null && !isTrusted => new RequestFailedException(
                    "UNTRUSTED_HOST", $"{place.IdnHost} wants your password, and it isn't part of {settings.Host}."),
                HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden when login is not null && !isPrivate => new RequestFailedException(
                    "INSECURE", $"{place.IdnHost} wants your password without encryption."),
                HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden => new RequestFailedException("NOT_ALLOWED", "The server doesn't let you send files."),
                HttpStatusCode.RequestEntityTooLarge => new RequestFailedException("TOO_BIG", "The file is too big for the server." + (MostOf(answer) is { } most
                    ? $" It takes files up to {most}." : "")),
                HttpStatusCode.UnsupportedMediaType => new RequestFailedException("WRONG_TYPE", $"The server doesn't take {type} files."),
                var code => new RequestFailedException("REFUSED", $"The server answered {(int)code} {answer.ReasonPhrase}.".Replace(" .", ".", StringComparison.Ordinal)),
            };
        }
        catch (HttpRequestException) when (refused is not null)
        {
            refused.CameFrom(place.IdnHost, place.Port);
            throw new RequestFailedException(
                "UNREACHABLE", $"{place.IdnHost} has another certificate for files than the one that you trust. Its SHA-256 fingerprint is {refused.Fingerprint}.", refused);
        }
        catch (HttpRequestException e)
        {
            throw new RequestFailedException("UNREACHABLE", e.InnerException?.Message ?? e.Message);
        }
        catch (OperationCanceledException) when (!cancellation.IsCancellationRequested)
        {
            throw new RequestFailedException("TIMEOUT", "The server didn't answer.");
        }
    }

    /// <summary>A file that says whenever a piece of it has gone out.</summary>
    private sealed class WatchedContent : StreamContent
    {
        private readonly Stream _content;
        private readonly Action _moved;

        public WatchedContent(Stream content, Action moved)
            : base(content) => (_content, _moved) = (content, moved);

        protected override async Task SerializeToStreamAsync(Stream stream, TransportContext? context, CancellationToken cancellationToken)
        {
            var piece = new byte[80 * 1024];
            int length;
            while ((length = await _content.ReadAsync(piece, cancellationToken).ConfigureAwait(false)) > 0)
            {
                await stream.WriteAsync(piece.AsMemory(0, length), cancellationToken).ConfigureAwait(false);
                _moved();
            }
        }
    }

    /// <summary>
    /// Whether a host may have the password: the server itself, one inside its name, or one the
    /// user allowed. Two names under the same parent can belong to different people.
    /// </summary>
    internal static bool IsTrusted(string host, NetworkSettings settings) =>
        host.Equals(settings.Host, StringComparison.OrdinalIgnoreCase)
        || (!IPAddress.TryParse(settings.Host, out _) && host.EndsWith("." + settings.Host, StringComparison.OrdinalIgnoreCase))
        || settings.TrustedUploadHosts.Contains(host, StringComparer.OrdinalIgnoreCase);

    // soju and Ergo both want the account alone, without a network or a device.
    private static AuthenticationHeaderValue? Login(NetworkSettings settings)
    {
        var (user, password) = settings.Bouncer is { } bouncer ? (bouncer.User, bouncer.Password) : (settings.Login?.Account, settings.Login?.Password);
        return string.IsNullOrEmpty(user) || string.IsNullOrEmpty(password) ? null
            : new AuthenticationHeaderValue("Basic", Convert.ToBase64String(Encoding.UTF8.GetBytes($"{user}:{password}")));
    }

    /// <summary>
    /// Whether a place for files may have this certificate. At the server itself it is the accepted one and
    /// no other, as for the connection. <paramref name="other"/> is then the one that it had in its place.
    /// </summary>
    internal static bool IsFine(string host, X509Certificate? certificate, SslPolicyErrors errors, NetworkSettings settings, out CertificateRefusedException? other)
    {
        other = null;
        if (settings.AcceptedCertificates.IsEmpty || !host.Equals(settings.Host, StringComparison.OrdinalIgnoreCase))
        {
            return errors == SslPolicyErrors.None;
        }

        if (certificate is null || TcpTransportFactory.IsAccepted(certificate, settings.AcceptedCertificates))
        {
            return certificate is not null;
        }

        other = new CertificateRefusedException(Convert.ToHexString(SHA256.HashData(certificate.GetRawCertData())), certificate.Subject, "it isn't the one accepted before");
        return false;
    }

    private static SocketsHttpHandler Handler(NetworkSettings settings)
    {
        // Never by a way that the user's connection doesn't take, which would show their address.
        var handler = new SocketsHttpHandler { AllowAutoRedirect = false, UseCookies = false, UseProxy = settings.Proxy is not null, MaxResponseDrainSize = 0, ConnectTimeout = TimeSpan.FromSeconds(30) };
        if (settings.Proxy is { } proxy)
        {
            var scheme = proxy.Kind == ProxyKind.Http ? "http" : "socks5";
            handler.Proxy = new WebProxy(new UriBuilder(scheme, proxy.Host, proxy.Port).Uri)
            {
                Credentials = proxy.UserName is null ? null : new NetworkCredential(proxy.UserName, proxy.Password),
            };
        }
        else if (settings.LocalAddress is { } from)
        {
            handler.ConnectCallback = async (to, stop) => await LocalConnection.OpenAsync(to.DnsEndPoint.Host, to.DnsEndPoint.Port, from, stop).ConfigureAwait(false);
        }

        return handler;
    }

    /// <summary>Finds out about a type the server won't take before a big file is sent for nothing.</summary>
    private static async Task CheckTypeAsync(HttpClient client, Uri place, string type, CancellationToken cancellation)
    {
        using var patience = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        patience.CancelAfter(TimeSpan.FromSeconds(10));
        string accepted;
        try
        {
            using var question = new HttpRequestMessage(HttpMethod.Options, place);
            using var answer = await client.SendAsync(question, HttpCompletionOption.ResponseHeadersRead, patience.Token).ConfigureAwait(false);
            accepted = answer.IsSuccessStatusCode && answer.Headers.TryGetValues("Accept-Post", out var values) ? string.Join(',', values) : "";
        }
        catch (Exception e) when (e is HttpRequestException || (e is OperationCanceledException && !cancellation.IsCancellationRequested))
        {
            // Only a courtesy. Sending the file tells for certain.
            return;
        }

        if (!Accepts(accepted, type))
        {
            throw new RequestFailedException("WRONG_TYPE", $"The server doesn't take {type} files, only {accepted}.");
        }
    }

    internal static bool Accepts(string ranges, string type)
    {
        type = type.Split(';')[0].Trim();
        var all = ranges.Split(',', StringSplitOptions.RemoveEmptyEntries).Select(r => r.Split(';')[0].Trim()).Where(r => r.Length > 0).ToList();
        return all.Count == 0 || all.Exists(r => r == "*/*" || r.Equals(type, StringComparison.OrdinalIgnoreCase)
            || (r.EndsWith("/*", StringComparison.Ordinal) && type.StartsWith(r[..^1], StringComparison.OrdinalIgnoreCase)));
    }

    /// <summary>How big a file may be, when the server says so with what it refuses. soju writes maxsize, and the draft for such a header max-size.</summary>
    private static string? MostOf(HttpResponseMessage answer)
    {
        if (!answer.Headers.TryGetValues("Upload-Limit", out var values))
        {
            return null;
        }

        var most = values.SelectMany(v => v.Split(',')).Select(v => v.Split('=', 2, StringSplitOptions.TrimEntries))
            .Where(v => v.Length == 2 && v[0].ToUpperInvariant() is "MAXSIZE" or "MAX-SIZE")
            .Select(v => long.TryParse(v[1], NumberStyles.None, CultureInfo.InvariantCulture, out var size) ? size : 0).FirstOrDefault();
        return most switch
        {
            <= 0 => null,
            < 1000 => $"{most} bytes",
            < 1_000_000 => string.Create(CultureInfo.CurrentCulture, $"{most / 1000d:0.#} KB"),
            < 1_000_000_000 => string.Create(CultureInfo.CurrentCulture, $"{most / 1_000_000d:0.#} MB"),
            _ => string.Create(CultureInfo.CurrentCulture, $"{most / 1_000_000_000d:0.##} GB"),
        };
    }

    // Without the folders it came from, and with nothing that could end the header early.
    private static string PlainName(string name)
    {
        var last = name[(name.LastIndexOfAny(['/', '\\', ':']) + 1)..];
        var plain = string.Concat(last.Select(c => c is '"' or < ' ' or > '~' ? '_' : c)).Trim();
        return plain.Length > 0 ? $"\"{plain}\"" : "\"file\"";
    }
}
