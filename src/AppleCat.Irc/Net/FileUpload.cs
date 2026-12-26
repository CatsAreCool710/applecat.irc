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
using System.Net.Http.Headers;
using System.Net.Security;
using System.Security.Cryptography;
using System.Text;
using AppleCat.Irc.Session;

namespace AppleCat.Irc.Net;

/// <summary>Sends files to the place a server offers for them (soju.im/FILEHOST), which gives links to share.</summary>
internal static class FileUpload
{
    /// <summary>Throws <see cref="RequestFailedException"/> with the reason when the server won't have it.</summary>
    public static async Task<Uri> SendAsync(
        Uri place, NetworkSettings settings, bool isSecure, Stream content, string name, string type, CancellationToken cancellation)
    {
        if (place.Scheme != Uri.UriSchemeHttps && (isSecure || place.Scheme != Uri.UriSchemeHttp))
        {
            throw new RequestFailedException("INSECURE", "The server wants files sent without encryption.");
        }

        using var handler = Handler(place, settings);
        using var client = new HttpClient(handler) { Timeout = Timeout.InfiniteTimeSpan };
        var login = Login(settings);
        var isTrusted = IsTrusted(place.IdnHost, settings);
        if (login is not null && isTrusted)
        {
            client.DefaultRequestHeaders.Authorization = login;
        }

        await CheckTypeAsync(client, place, type, cancellation).ConfigureAwait(false);
        using var body = new StreamContent(content);
        body.Headers.ContentType = MediaTypeHeaderValue.TryParse(type, out var parsed) ? parsed : new("application/octet-stream");
        body.Headers.ContentDisposition = new ContentDispositionHeaderValue("attachment") { FileName = PlainName(name) };
        try
        {
            using var answer = await client.PostAsync(place, body, cancellation).ConfigureAwait(false);
            if (answer.StatusCode == HttpStatusCode.Created && answer.Headers.Location is { } location)
            {
                var link = new Uri(place, location);
                return link.Scheme == Uri.UriSchemeHttps || link.Scheme == Uri.UriSchemeHttp
                    ? link : throw new RequestFailedException("BAD_LINK", "The server gave a link that isn't one.");
            }

            throw answer.StatusCode switch
            {
                HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden when login is not null && !isTrusted => new RequestFailedException(
                    "UNTRUSTED_HOST", $"{place.IdnHost} wants your password, and it isn't part of {settings.Host}."),
                HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden => new RequestFailedException("NOT_ALLOWED", "The server doesn't let you send files."),
                HttpStatusCode.RequestEntityTooLarge => new RequestFailedException("TOO_BIG", "The file is too big for the server."),
                HttpStatusCode.UnsupportedMediaType => new RequestFailedException("WRONG_TYPE", $"The server doesn't take {type} files."),
                var code => new RequestFailedException("REFUSED", $"The server answered {(int)code} {answer.ReasonPhrase}.".Replace(" .", ".", StringComparison.Ordinal)),
            };
        }
        catch (HttpRequestException e)
        {
            throw new RequestFailedException("UNREACHABLE", e.InnerException?.Message ?? e.Message);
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

    private static SocketsHttpHandler Handler(Uri place, NetworkSettings settings)
    {
        // Never by a way that the user's connection doesn't take, which would show their address.
        var handler = new SocketsHttpHandler { AllowAutoRedirect = false, UseCookies = false, UseProxy = settings.Proxy is not null };
        if (settings.Proxy is { } proxy)
        {
            var scheme = proxy.Kind == ProxyKind.Http ? "http" : "socks5";
            handler.Proxy = new WebProxy(new UriBuilder(scheme, proxy.Host, proxy.Port).Uri)
            {
                Credentials = proxy.UserName is null ? null : new NetworkCredential(proxy.UserName, proxy.Password),
            };
        }

        // The certificate accepted for the server is as good here, when it is the same server.
        handler.SslOptions.RemoteCertificateValidationCallback = (_, certificate, _, errors) => errors == SslPolicyErrors.None
            || (certificate is not null && place.IdnHost.Equals(settings.Host, StringComparison.OrdinalIgnoreCase)
                && settings.AcceptedCertificates.Any(a => a.Replace(":", "", StringComparison.Ordinal).Equals(
                    Convert.ToHexString(SHA256.HashData(certificate.GetRawCertData())), StringComparison.OrdinalIgnoreCase)));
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
            using var answer = await client.SendAsync(question, patience.Token).ConfigureAwait(false);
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

    // Without the folders it came from, and with nothing that could end the header early.
    private static string PlainName(string name)
    {
        var last = name[(name.LastIndexOfAny(['/', '\\', ':']) + 1)..];
        var plain = string.Concat(last.Select(c => c is '"' or < ' ' or > '~' ? '_' : c)).Trim();
        return plain.Length > 0 ? $"\"{plain}\"" : "\"file\"";
    }
}
