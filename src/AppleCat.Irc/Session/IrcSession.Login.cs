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
using System.Security.Cryptography;
using AppleCat.Irc.Protocol;
using AppleCat.Irc.Sasl;

namespace AppleCat.Irc.Session;

/// <summary>Getting in: capabilities, logging in, and finding a free nick.</summary>
internal sealed partial class IrcSession
{
    private const string PreAway = "draft/pre-away";
    private const string OldExtendedMonitor = "draft/extended-monitor";
    private const string OldServerTime = "znc.in/server-time-iso";
    private const int MostNickTries = 12;
    private const int MostChallengeLength = 65536;
    private const int MostOffered = 1000;

    /// <summary>How long the server may think about each step of a login while we connect.</summary>
    private static readonly TimeSpan LoginStepWithin = TimeSpan.FromSeconds(30);

    /// <summary>How long an old server gets to say that it doesn't know capabilities.</summary>
    private static readonly TimeSpan CapabilitiesWithin = TimeSpan.FromSeconds(5);

    /// <summary>The capabilities this library understands. Others are never asked for.</summary>
    private static readonly ImmutableArray<string> Understood =
    [
        "message-tags", "server-time", "batch", "labeled-response", "echo-message", "standard-replies",
        "cap-notify", "multi-prefix", "userhost-in-names", "extended-join", "account-notify", "account-tag",
        "away-notify", "chghost", "setname", "invite-notify", "extended-monitor", PreAway,
        "draft/chathistory", "draft/event-playback", "draft/read-marker", "draft/message-redaction", Multiline,
        "draft/channel-rename", "draft/relaymsg", Metadata, "draft/account-registration", "draft/persistence",
        "soju.im/bouncer-networks", "soju.im/bouncer-networks-notify", Found, PinnedCertificates,
        "znc.in/self-message", "znc.in/playback", EarlyRules, ServerLog,
    ];

    /// <summary>The server tells its rules before it lets us in, when asked.</summary>
    private const string EarlyRules = "draft/extended-isupport";

    /// <summary>
    /// The server doesn't list who is in a channel as we join it, so that joining many at once is
    /// quick. We ask for each. One of these is enough, and only from soju, which takes as many lines
    /// at once as there are: asking an ordinary server for each at its pace takes longer than the lists.
    /// </summary>
    private static readonly ImmutableArray<string> NoListOnJoin = ["no-implicit-names", "draft/no-implicit-names", "soju.im/no-implicit-names"];

    private readonly Dictionary<string, string> _offered = new(StringComparer.Ordinal);
    private readonly HashSet<string> _enabled = new(StringComparer.Ordinal);

    /// <summary>What the server said of each, also for those we never ask for.</summary>
    private readonly SortedDictionary<string, string> _seen = new(StringComparer.Ordinal);
    private readonly SortedSet<string> _refused = new(StringComparer.Ordinal);
    private readonly SortedSet<string> _withdrawn = new(StringComparer.Ordinal);
    private readonly List<CapabilityRequest> _requests = [];
    private readonly HashSet<string> _methodsTried = new(StringComparer.Ordinal);
    private ImmutableArray<string> _methodsNamed = [];
    private bool _listed;
    private bool _negotiationEnded;
    private bool _loginSettled;
    private bool _isEnding;
    private string? _account;
    private LoginDetails? _details;

    /// <summary>What the server let us in with last, or null when it hasn't.</summary>
    public LoginDetails? ProvenLogin { get; private set; }

    /// <summary>We were logged out since, or are in another account, so that login isn't ours to use any more.</summary>
    public bool IsLoginOver => ProvenLogin is null ? _account is { } other && _details is { } own && !own.Account.Equals(other, StringComparison.OrdinalIgnoreCase)
        : _account != _provenAccount;

    private string? _provenAccount;

    /// <summary>Capabilities that the user doesn't want from now on, also when the server offers them later.</summary>
    public void DoWithout(ImmutableArray<string> capabilities) => _unwanted = capabilities;

    private ImmutableArray<string> _unwanted;

    /// <summary>What the user told the server to stop using on this connection.</summary>
    private readonly HashSet<string> _turnedOff = new(StringComparer.Ordinal);
    private SaslExchange? _login;

    /// <summary>When the login last got further.</summary>
    private long _loginAt;

    /// <summary>We broke a login off, and the server hasn't said yet that it knows.</summary>
    private bool _isBrokenOff;

    /// <summary>When we began to wait with the server's password, or null when nothing waits.</summary>
    private long? _heldSince;

    /// <summary>The account that the server named while logging in.</summary>
    private string? _loggedInAs;

    /// <summary>The request being answered and the account to go back to if it fails.</summary>
    private (long Id, long At, LoginDetails? Previous)? _loginAsked;
    private string _challenge = "";
    private string _wantedNick;
    private int _nickTries;
    private string? _serverName;

    public bool Has(string capability) => _enabled.Contains(capability);

    public string? Account => _account;

    /// <summary>
    /// Says who we are. The server's password goes first, and there is no taking it back, so on a
    /// connection that others can read this waits until the server doesn't want an encrypted one.
    /// </summary>
    private void Introduce()
    {
        _heldSince = null;
        if (_serverPassword is { Length: > 0 } password)
        {
            SendNow("PASS", password);
        }

        SendNow("NICK", Nick);
        var named = string.Concat((_options.BouncerUserName ?? "").Where(c => !char.IsWhiteSpace(c) && !char.IsControl(c))).TrimStart(':');
        SendNow("USER", named.Length > 0 ? named : OneWord(_options.UserName, "applecat"), "0", "*", OneLine(_options.RealName, _options.Nick));
    }

    /// <summary>Goes on without what the server should have said by now. Call it every few seconds until it lets us in.</summary>
    public ImmutableArray<SessionEffect> TickWhileConnecting()
    {
        if (_heldSince is { } held && _options.Clock.GetElapsedTime(held) >= CapabilitiesWithin)
        {
            Introduce();
        }

        if (!IsRegistered && _login is not null && _options.Clock.GetElapsedTime(_loginAt) >= LoginStepWithin)
        {
            // The services are gone, or are busy for longer than anyone would wait.
            BreakOffLogin();
            LoginFailed(LoginFailure.Unavailable, "The server didn't answer the login.", Now);
            EndNegotiationIfDone(Now);
        }

        return Take();
    }

    private void BreakOffLogin()
    {
        (_login, _isBrokenOff) = (null, true);
        SendNow("AUTHENTICATE", "*");
    }

    private void Capabilities(IrcMessage message, DateTimeOffset time)
    {
        var names = message.Last.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        switch (message[1].ToUpperInvariant())
        {
            case "LS":
                Offer(names);
                if (message.Parameters.Length < 4 || message[2] != "*")
                {
                    _listed = true;
                    RaiseCapabilities(time);
                    if (_heldSince is not null && !_isEnding)
                    {
                        Introduce();
                    }

                    Request();
                    EndNegotiationIfDone(time);
                }

                break;

            case "NEW":
                Offer(names);
                RaiseCapabilities(time);
                Request();
                break;

            case "DEL":
                foreach (var name in names)
                {
                    // The specification has us ignore attempts to take this one back.
                    if (name != "sts")
                    {
                        _offered.Remove(name);
                        _enabled.Remove(name);
                        _refused.Remove(name);
                        foreach (var request in _requests)
                        {
                            request.Forget(name);
                            request.Forget("-" + name);
                        }

                        if (_seen.Remove(name) && _withdrawn.Count < MostOffered)
                        {
                            _withdrawn.Add(name);
                        }
                    }

                    if (name == "sasl" && IsRegistered && _login is not null && _loginAsked is null)
                    {
                        _login = null;
                        _loginSettled = true;
                    }
                }

                FinishRequests(time);
                break;

            case "ACK":
                foreach (var answer in names)
                {
                    // Some servers repeat the value they offered with the name.
                    var name = answer.Split('=', 2)[0];
                    if (_requests.Find(r => r.Waiting.Contains(name)) is { } request)
                    {
                        request.Waiting.Remove(name);
                    }
                    else if (name.StartsWith('-'))
                    {
                        _enabled.Remove(name[1..]);
                    }
                }

                FinishRequests(time);
                break;

            case "NAK":
                var rejected = Refused(names);
                if (_loginAsked is not null && !_offered.ContainsKey("sasl"))
                {
                    LoginFailed(LoginFailure.NotOffered, "", time);
                }

                RaiseCapabilities(time, rejected);
                EndNegotiationIfDone(time);
                break;
        }
    }

    /// <summary>The server can answer in parts. None of it counts until we have the whole answer.</summary>
    private sealed class CapabilityRequest(List<string> names)
    {
        public List<string> Names { get; } = names;
        public HashSet<string> Waiting { get; } = new(names, StringComparer.Ordinal);

        public void Forget(string name)
        {
            Waiting.Remove(name);
            Names.RemoveAll(n => n == name);
        }
    }

    private void FinishRequests(DateTimeOffset time)
    {
        List<string> started = [];
        foreach (var request in _requests.Where(r => r.Waiting.Count == 0))
        {
            foreach (var name in request.Names)
            {
                if (name.StartsWith('-'))
                {
                    _enabled.Remove(name[1..]);
                }
                else if (_enabled.Add(name))
                {
                    started.Add(name);
                }
            }
        }

        _requests.RemoveAll(r => r.Waiting.Count == 0);
        CheckBatches();
        RaiseCapabilities(time);
        if (started.Contains("batch"))
        {
            Request();
        }

        if (IsReady && (started.Contains(Metadata) || started.Contains("batch")))
        {
            FollowMetadata();
        }

        if (IsReady && (started.Contains("away-notify") || started.Contains("account-notify")))
        {
            foreach (var channel in _channels.Values)
            {
                AskWho(channel);
            }
        }

        if (started.Contains(EarlyRules) && !IsRegistered)
        {
            SendNow("ISUPPORT");
        }

        if (started.Contains("sasl"))
        {
            StartLogin(time);
        }

        EndNegotiationIfDone(time);
    }

    /// <summary>Only people can leave out the capitals, and the exact name comes first.</summary>
    private string AsOffered(string name) => _seen.ContainsKey(name) ? name
        : _seen.Keys.FirstOrDefault(n => n.Equals(name, StringComparison.OrdinalIgnoreCase)) ?? name;

    /// <summary>Asks for capabilities, or with a - before the name for the server to stop using one.</summary>
    public ImmutableArray<SessionEffect> RequestCapabilities(IReadOnlyList<string> names)
    {
        foreach (var name in names)
        {
            if (name.TrimStart('-').Length == 0 || name.StartsWith("--", StringComparison.Ordinal) || name.Any(c => c <= ' ' || c == ':'))
            {
                throw new ArgumentException($"{name} can't be the name of a capability");
            }

            if (name.TrimStart('-').Equals("sts", StringComparison.OrdinalIgnoreCase))
            {
                throw new ArgumentException("sts can't be asked for: with it the server only says that it wants encryption");
            }
        }

        foreach (var typed in names)
        {
            var name = typed.StartsWith('-') ? "-" + AsOffered(typed[1..]) : AsOffered(typed);

            // What the user turned off stays off, whatever else the server offers later.
            _ = name.StartsWith('-') ? _turnedOff.Add(name[1..]) : _turnedOff.Remove(name);

            // Each alone, or one that is refused takes the others with it.
            Ask([name]);
        }

        return Take();
    }

    private bool NeededForBinding(string name) =>
        _options.BouncerNetworkId is not null && name == "soju.im/bouncer-networks";

    private void Offer(string[] names)
    {
        foreach (var entry in names)
        {
            var equals = entry.IndexOf('=', StringComparison.Ordinal);
            var name = equals < 0 ? entry : entry[..equals];
            var value = equals < 0 ? "" : entry[(equals + 1)..];
            if (_offered.Count >= MostOffered && !_offered.ContainsKey(name))
            {
                continue;
            }

            if (_seen.Count < MostOffered || _seen.ContainsKey(name))
            {
                _seen[name] = value;
                _withdrawn.Remove(name);
                _refused.Remove(name);
            }

            _offered[name] = value;
            if (name == "sts")
            {
                TransportSecurity(value);
            }
            else if (name == "sasl" && IsRegistered && _account is null)
            {
                // Logins are back after being away: worth a fresh try.
                _loginSettled = false;
                _methodsTried.Clear();
            }
        }
    }

    private void TransportSecurity(string value)
    {
        var parts = value.Split(',').Select(p => p.Split('=', 2)).Where(p => p.Length == 2)
            .GroupBy(p => p[0], StringComparer.Ordinal).ToDictionary(g => g.Key, g => g.First()[1], StringComparer.Ordinal);
        if (_options.IsSecure)
        {
            if (long.TryParse(parts.GetValueOrDefault("duration"), NumberStyles.None, CultureInfo.InvariantCulture, out var seconds))
            {
                _effects.Add(new StaySecureEffect(TimeSpan.FromSeconds(Math.Min(seconds, 10L * 366 * 24 * 3600))));
            }
        }
        else if (int.TryParse(parts.GetValueOrDefault("port"), NumberStyles.None, CultureInfo.InvariantCulture, out var port)
            && port is > 0 and < 65536)
        {
            _isEnding = true;
            _effects.Add(new UpgradeEffect(port));
        }
    }

    private static bool NeedsBatch(string name) =>
        name is "draft/chathistory" or "draft/event-playback" or Found or Multiline or "labeled-response" or Metadata;

    private bool AskingFor(string name) => _requests.Exists(r => r.Names.Contains(name));

    private void CheckBatches()
    {
        if (!Has("batch") || !Has(Metadata))
        {
            _syncLater.Clear();
            _followed.Clear();
        }

        // With history on, the server leaves it to us to ask for missed messages.
        if (!Has("batch") && Has("draft/chathistory") && !AskingFor("-draft/chathistory"))
        {
            Ask(["-draft/chathistory"]);
        }
    }

    private void Request()
    {
        if (_isEnding)
        {
            return;
        }

        var unwanted = _unwanted.Select(AsOffered).ToHashSet(StringComparer.Ordinal);
        bool Offered(string name) => _offered.ContainsKey(name) && (NeededForBinding(name) || !unwanted.Contains(name));

        var wanted = Understood.Where(c => Offered(c) && !_enabled.Contains(c)).ToList();
        if (_details is not null && _offered.ContainsKey("sasl") && !_enabled.Contains("sasl"))
        {
            wanted.Add("sasl");
        }

        if (_options.WantsCapability is { } wants)
        {
            // Those two have ways of their own, and nobody wants encryption to begin halfway.
            wanted.AddRange(_offered.Keys.Where(c => Offered(c) && !_enabled.Contains(c) && !wanted.Contains(c) && c is not ("sts" or "sasl" or "tls") && wants(c)));
        }

        if (Offered(OldExtendedMonitor) && !Offered("extended-monitor") && !_enabled.Contains(OldExtendedMonitor))
        {
            wanted.Add(OldExtendedMonitor);
        }

        if (Offered(OldServerTime) && !Offered("server-time") && !_enabled.Contains(OldServerTime))
        {
            wanted.Add(OldServerTime);
        }

        if (Offered(OldReadMarker) && !Offered(ReadMarker) && !_enabled.Contains(OldReadMarker))
        {
            wanted.Add(OldReadMarker);
        }

        if (_seen.Keys.Any(k => k.StartsWith(SojuPrefix, StringComparison.Ordinal)) && NoListOnJoin.FirstOrDefault(Offered) is { } noList && !NoListOnJoin.Any(_enabled.Contains))
        {
            wanted.Add(noList);
        }

        wanted.RemoveAll(c => AskingFor(c) || (!NeededForBinding(c) && _turnedOff.Contains(c)));
        if (!Has("batch") && !wanted.Contains("batch"))
        {
            wanted.RemoveAll(NeedsBatch);
        }

        if (wanted.Contains("draft/chathistory") || Has("draft/chathistory") || AskingFor("draft/chathistory"))
        {
            // Ergo has both, and this way of doing it is the poorer one.
            wanted.RemoveAll(c => c.StartsWith("znc.in/", StringComparison.Ordinal));
        }

        // Short enough for any server's line, with room for its answer's longer start.
        List<string> request = [];
        foreach (var name in wanted)
        {
            if (request.Sum(c => c.Length + 1) + name.Length > 350)
            {
                Ask(request);
                request = [];
            }

            request.Add(name);
        }

        if (request.Count > 0)
        {
            Ask(request);
        }
    }

    private void Ask(List<string> request)
    {
        _requests.Add(new CapabilityRequest(request));
        SendNow("CAP", "REQ", string.Join(' ', request));
    }

    // Servers refuse a whole request for one capability in it, so ask for each alone. They may
    // also cut the refused list short, so go by order too: answers come in the order we asked.
    private string? Refused(string[] names)
    {
        var pending = _requests.Find(r => names.Length > 0 && r.Names.Contains(names[0])) ?? _requests.FirstOrDefault();
        if (pending is null)
        {
            return null;
        }

        _requests.Remove(pending);
        var request = pending.Names;
        if (request.Count > 1)
        {
            foreach (var name in request)
            {
                // Wait for the answer about batches before trying what needs them.
                if (Has("batch") || !NeedsBatch(name))
                {
                    Ask([name]);
                }
            }
        }
        else if (!request[0].StartsWith('-'))
        {
            _offered.Remove(request[0]);
            _refused.Add(request[0]);
            if (request[0] is "batch" or "draft/chathistory")
            {
                Request();
            }
        }

        return request.Count == 1 ? request[0] : null;
    }

    private void RaiseCapabilities(DateTimeOffset time, string? rejected = null) =>
        Raise(new CapabilitiesChangedEvent(_enabled.ToImmutableSortedSet(StringComparer.Ordinal))
        {
            KeepsProfiles = KeepsProfiles,
            Offered = _seen.ToImmutableSortedDictionary(StringComparer.Ordinal),
            Refused = _refused.ToImmutableSortedSet(StringComparer.Ordinal),
            Rejected = rejected is null ? [] : [rejected],
            Withdrawn = _withdrawn.ToImmutableSortedSet(StringComparer.Ordinal),
        }, time);

    private void CannotBind(DateTimeOffset time)
    {
        if (!_isEnding)
        {
            const string reason = "The bouncer can't connect to the chosen network.";
            Raise(new LoginFailedEvent(LoginFailure.NotOffered, reason), time);
            _isEnding = true;
            _effects.Add(new EndEffect(SessionEnd.LoginUnavailable, reason));
        }
    }

    /// <summary>The only place that ends negotiation: every request answered and no login left to do.</summary>
    private void EndNegotiationIfDone(DateTimeOffset time)
    {
        if (_negotiationEnded || _isEnding || IsRegistered || !_listed || _requests.Count > 0 || _login is not null)
        {
            return;
        }

        if (_options.BouncerNetworkId is not null && !Has("soju.im/bouncer-networks"))
        {
            CannotBind(time);
            return;
        }

        if (_details is not null && !_loginSettled)
        {
            // Nothing to ask and no exchange running, so there was never a login to be had.
            LoginFailed(LoginFailure.NotOffered, "", time);
            if (_isEnding)
            {
                return;
            }
        }

        _negotiationEnded = true;
        if (_options.BouncerNetworkId is { } network)
        {
            SendNow("BOUNCER", "BIND", network);
        }

        if (Has(PreAway) && _options.AwayReason?.Invoke() is { } reason)
        {
            // Nobody sees us come back when we haven't.
            _sentAway = true;
            SendNow("AWAY", reason);
        }

        SendNow("CAP", "END");
    }

    // ---- Logging in.

    /// <summary>Logs in after having been let in, whether or not we are logged in already.</summary>
    public (long Id, ImmutableArray<SessionEffect> Effects) LogIn(LoginDetails details)
    {
        ArgumentNullException.ThrowIfNull(details);
        if (!IsRegistered || !_offered.ContainsKey("sasl"))
        {
            throw NotOffered();
        }

        if (_loginAsked is not null || _login is not null)
        {
            throw new RequestFailedException("BUSY", "Already logging in.");
        }

        var id = ++_lastQuestionId;
        _loginAsked = (id, _options.Clock.GetTimestamp(), _details);
        _details = details;
        _loginSettled = false;
        _loggedInAs = null;
        _methodsTried.Clear();
        _methodsNamed = [];
        if (Has("sasl"))
        {
            StartLogin(Now);
        }
        else
        {
            Request();
        }

        return (id, Take());
    }

    private void AnswerLogin(string? code = null, string detail = "")
    {
        if (_loginAsked is { } asked)
        {
            if (code is not null)
            {
                _details = asked.Previous;
            }

            _loginAsked = null;
            _effects.Add(new AnswerEffect(asked.Id, [], IsEnd: true, code, detail));
        }
    }

    private void GiveUpOnLogin()
    {
        if (_loginAsked is { } asked && _options.Clock.GetElapsedTime(asked.At) > AnswerQuestionWithin)
        {
            _login = null;
            _loginSettled = true;
            AnswerLogin("TIMEOUT", "The server didn't answer.");
        }
        else if (_loginAsked is null && _login is not null && IsRegistered && _options.Clock.GetElapsedTime(_loginAt) > AnswerQuestionWithin)
        {
            // One that we began ourselves when logins came back, and they went away again.
            BreakOffLogin();
            _login = null;
            _loginSettled = true;
        }
    }

    /// <summary>The accounts for which a method worked that never shows the server the password, and which.</summary>
    private readonly Dictionary<string, string> _knownMethods = new(StringComparer.OrdinalIgnoreCase);

    private void Learn(string account, string method)
    {
        if (method.StartsWith("SCRAM", StringComparison.OrdinalIgnoreCase))
        {
            _knownMethods[account] = method;
        }
    }

    /// <summary>
    /// The method that the server is held to, or null when the password itself may be sent. The user
    /// can still choose to send it.
    /// </summary>
    private string? KnownMethod => _details is { Method: null } details ? _knownMethods.GetValueOrDefault(details.Account) : null;

    /// <param name="time">When that is.</param>
    /// <param name="detail">What the server said about the method before this one.</param>
    private void StartLogin(DateTimeOffset time, string detail = "")
    {
        if (_details is not { } details || _login is not null || _loginSettled)
        {
            return;
        }

        var methods = _methodsNamed.IsEmpty
            ? [.. _offered.GetValueOrDefault("sasl", "").Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)]
            : _methodsNamed;
        bool Offered(string method) => !_methodsTried.Contains(method)
            && (details.Method is null || method.Equals(details.Method, StringComparison.OrdinalIgnoreCase))
            && (methods.IsEmpty || methods.Contains(method, StringComparer.OrdinalIgnoreCase));

        if (details.Sign is { } sign)
        {
            _login = Offered(ChallengeExchange.Name) ? new ChallengeExchange(details.Account, sign) : null;
        }
        else if (details.UseClientCertificate)
        {
            _login = Offered("EXTERNAL") ? new ExternalExchange() : null;
        }
        else if (details.Password is { Length: > 0 } password)
        {
            // Strongest first. An older server that names no methods gets the ones that never
            // send the password before the one that does.
            // Only a server like this knows account@device, and only in this method.
            var isPlainFine = _options.IsPrivate && KnownMethod is null;
            var device = details.Device is { Length: > 0 } name && Has("draft/persistence") && Offered("PLAIN") ? "@" + name : "";
            _login = device.Length > 0 && isPlainFine ? new PlainExchange(details.Account + device, password)
                : Offered("SCRAM-SHA-512") && (!methods.IsEmpty || details.Method is not null) ? new ScramExchange(HashAlgorithmName.SHA512, details.Account, password)
                : Offered("SCRAM-SHA-256") ? new ScramExchange(HashAlgorithmName.SHA256, details.Account, password)
                : Offered("PLAIN") && isPlainFine ? new PlainExchange(details.Account, password)
                : null;
            if (_login is null && Offered("PLAIN"))
            {
                LoginFailed(LoginFailure.NotSafe, detail, time);
                return;
            }
        }

        if (_login is null)
        {
            LoginFailed(LoginFailure.NoUsableMethod, string.Join(", ", methods), time);
            return;
        }

        _challenge = "";
        _loginAt = _options.Clock.GetTimestamp();
        _methodsTried.Add(_login.Mechanism);
        SendNow("AUTHENTICATE", _login.Mechanism);
    }

    private void Authenticate(string part, DateTimeOffset time)
    {
        if (_login is null)
        {
            return;
        }

        // The server is done with any login before this one.
        (_loginAt, _isBrokenOff) = (_options.Clock.GetTimestamp(), false);
        if (part != "+")
        {
            _challenge += part;
        }

        // A full-length part means more is coming.
        if (part.Length == 400 && _challenge.Length < MostChallengeLength)
        {
            return;
        }

        byte[] answer;
        try
        {
            answer = _login.Respond(Convert.FromBase64String(_challenge));
        }
        catch (SaslException e) when (e.IsRefusal)
        {
            var tried = _login.Mechanism;
            BreakOffLogin();
            TryNextLogin(tried, e.Message, time);
            return;
        }
        catch (Exception e)
        {
            BreakOffLogin();
            LoginFailed(LoginFailure.ServerNotProven, e.Message, time);
            EndNegotiationIfDone(time);
            return;
        }

        _challenge = "";
        var text = Convert.ToBase64String(answer);
        for (var i = 0; i < text.Length; i += 400)
        {
            SendNow("AUTHENTICATE", text[i..Math.Min(i + 400, text.Length)]);
        }

        if (text.Length % 400 == 0)
        {
            SendNow("AUTHENTICATE", "+");
        }
    }

    private void LoginSucceeded(string detail, DateTimeOffset time)
    {
        if (_login is null)
        {
            return;
        }

        var (proven, method) = (_login.IsComplete, _login.Mechanism);
        _login = null;
        if (!proven)
        {
            LoginFailed(LoginFailure.ServerNotProven, detail, time);
            EndNegotiationIfDone(time);
            return;
        }

        _loginSettled = true;
        if (_loginAsked is not null && _loggedInAs is null && _account == _details!.Account)
        {
            // It was asked for, so say so even when nothing changed.
            Raise(new OwnAccountChangedEvent(_account), time);
        }

        ProvenLogin = _details;
        Learn(_details!.Account, method);
        Raise(new LoginSucceededEvent(_details.Account, method), time);
        SetOwnAccount(_provenAccount = _loggedInAs ?? _details!.Account, time);
        AnswerLogin();
        EndNegotiationIfDone(time);
    }

    private void LoginRefused(string code, string detail, DateTimeOffset time)
    {
        if (_isBrokenOff && code is "904" or "906")
        {
            // Only the first answer belongs to the login we broke off.
            _isBrokenOff = false;
            return;
        }

        if (_login is null)
        {
            return;
        }

        if (code == "906" || (code == "904" && IsServicesTrouble(detail)))
        {
            // The services are away or didn't answer. That says nothing about the password.
            _login = null;
            LoginFailed(LoginFailure.Unavailable, detail, time);
            EndNegotiationIfDone(time);
            return;
        }

        var tried = _login.Mechanism;
        _login = null;
        TryNextLogin(tried, detail, time);
    }

    private void TryNextLogin(string tried, string detail, DateTimeOffset time)
    {
        var hadList = _offered.GetValueOrDefault("sasl", "").Length > 0;
        if (!hadList && !_methodsNamed.Contains(tried, StringComparer.OrdinalIgnoreCase))
        {
            // It never said what it takes, or has only now said it isn't this. Try the next.
            StartLogin(time, detail);
        }
        else if (tried.StartsWith("SCRAM", StringComparison.Ordinal) && _details?.Method is null && _options.IsPrivate && !_methodsTried.Contains("PLAIN")
            && (_methodsNamed.IsEmpty ? _offered.GetValueOrDefault("sasl", "").Split(',') : [.. _methodsNamed]).Contains("PLAIN", StringComparer.OrdinalIgnoreCase))
        {
            // Accounts from before a server knew this way can't use it, and it doesn't say so.
            _methodsTried.UnionWith(["SCRAM-SHA-512", "SCRAM-SHA-256"]);
            StartLogin(time, detail);
        }
        else
        {
            LoginFailed(LoginFailure.Refused, detail, time);
        }

        if (_login is PlainExchange && tried.StartsWith("SCRAM", StringComparison.Ordinal) && _details is { } details)
        {
            Raise(new LoginFellBackEvent(details.Account, tried), time);
        }

        EndNegotiationIfDone(time);
    }

    private static bool IsServicesTrouble(string detail) =>
        detail.Contains("disconnected", StringComparison.OrdinalIgnoreCase) || detail.Contains("timed out", StringComparison.OrdinalIgnoreCase);

    private void LoginFailed(LoginFailure failure, string detail, DateTimeOffset time)
    {
        _loginSettled = true;
        Raise(new LoginFailedEvent(failure, detail) { KnownMethod = failure == LoginFailure.NotSafe && _options.IsPrivate ? KnownMethod : null }, time);
        AnswerLogin("LOGIN_FAILED", detail);
        if (!IsRegistered && !_isEnding && _details is { IsOptional: false })
        {
            _isEnding = true;
            _effects.Add(new EndEffect(
                failure is LoginFailure.NotOffered or LoginFailure.Unavailable ? SessionEnd.LoginUnavailable : SessionEnd.LoginFailed, detail));
        }
    }

    private void SetOwnAccount(string? account, DateTimeOffset time)
    {
        if (_account != account)
        {
            _account = account;
            Raise(new OwnAccountChangedEvent(account), time);
        }
    }

    // ---- Being let in.

    private void Welcome(IrcMessage message, DateTimeOffset time)
    {
        if (IsRegistered)
        {
            // A bouncer says this again when its own connection comes back: the server behind it
            // may be another one, but our channels follow on their own.
            _rulesAreStale = true;
            _secondGreetingAt = _options.Clock.GetTimestamp();
            _online.Clear();
            ResetPolling();
            if (message[0].Length > 0 && !IsMe(message[0]))
            {
                ChangedNick(new IrcSource(Nick), message[0], time);
            }

            Raise(new BouncerReturnedEvent(), time);
            return;
        }

        if (_options.BouncerNetworkId is not null && !_negotiationEnded)
        {
            // A server that doesn't know CAP never let us choose a network.
            CannotBind(time);
            return;
        }

        if (_details is not null && !_loginSettled)
        {
            // Let in by a server that never heard of logging in.
            LoginFailed(LoginFailure.NotOffered, "", time);
            if (_isEnding)
            {
                return;
            }
        }

        IsRegistered = true;
        _serverName = message.Source is { User: null, Host: null } server ? server.Name : null;
        Nick = message[0].Length > 0 ? message[0] : Nick;

        // The greeting often ends with nick!user@host. Later lines correct it if not.
        var last = IrcSource.Parse(message.Last[(message.Last.LastIndexOf(' ') + 1)..]);
        if (last.User is not null && last.Host is not null && IsMe(last.Name))
        {
            (_user, _host) = (last.User, last.Host);
        }

        Raise(new RegisteredEvent(Nick), time);
    }

    private bool _sentAway;

    /// <summary>We may already have sent AWAY between registration and the end of the greeting.</summary>
    public void SentAway(bool isAway) => _sentAway = isAway;

    private void BecomeReady(DateTimeOffset time)
    {
        if (IsRegistered && !IsReady)
        {
            IsReady = true;
            Raise(new ReadyEvent(Bouncer), time);
            var reason = _options.AwayReason?.Invoke();
            if (reason is not null && !_sentAway)
            {
                Send(SendPriority.Automatic, "AWAY", reason);
            }
            else if (reason is null && _sentAway)
            {
                Send(SendPriority.Automatic, "AWAY");
            }

            FollowMetadata();
        }
        else if (_secondGreetingAt is null)
        {
            return;
        }

        _secondGreetingAt = null;
        UpdateWatching();
    }

    // ---- Nicks.

    private void NickRefused(IrcMessage message, bool isTaken, DateTimeOffset time)
    {
        var refused = message.Parameters.Length > 2 ? message[1] : Nick;
        if (IsRegistered || _isEnding)
        {
            // Where the nick is among the rest depends on the reply, and some don't have it.
            var start = message.Command == "400" || message.Command.Equals("FAIL", StringComparison.OrdinalIgnoreCase) ? 2 : 1;
            ImmutableArray<string> about = message.Parameters.Length > start + 1 ? message.Parameters[start..^1] : [];
            var at = _nicksAskedFor.FindIndex(n => about.Any(a => IsAnswerTo(a, n.Nick)));
            if (at < 0 && (_nicksAskedFor.Count == 0 || (_regaining is { } ours && about.Any(a => IsAnswerTo(a, ours)))))
            {
                // Quiet when only we wanted it, or when it is an old answer from before we got in.
                _regaining = null;
                return;
            }

            // Servers answer in order, so without a name it is about the first.
            at = Math.Max(at, 0);
            var asked = _nicksAskedFor[at].Nick;
            FinishNicks(at, Nick);
            Raise(new NickRefusedEvent(asked, null, message.Last), time);
            return;
        }

        if (++_nickTries > MostNickTries)
        {
            _isEnding = true;
            Raise(new NickRefusedEvent(refused, null, message.Last), time);
            _effects.Add(new EndEffect(SessionEnd.NoNickAccepted, message.Last));
            return;
        }

        Nick = NextNick(isTaken);
        Raise(new NickRefusedEvent(refused, Nick, message.Last), time);
        SendNow("NICK", Nick);
    }

    private string NextNick(bool isTaken)
    {
        var index = _nickTries - 1;
        if (index < _options.OtherNicks.Length)
        {
            return _options.OtherNicks[index];
        }

        // Nine characters suit the oldest servers. A nick refused for its spelling won't get
        // better with a number on it, so then use one that is fine anywhere.
        var limit = Math.Min(9, Rules.NickLength ?? 9);
        if (limit == 1)
        {
            return ((char)_options.Random.Next('A', 'Z' + 1)).ToString();
        }

        var name = isTaken ? _options.Nick : "Guest";
        var end = 0;
        while (end < name.Length)
        {
            var next = end + StringInfo.GetNextTextElementLength(name, end);
            if (next > Math.Max(1, limit - 3))
            {
                break;
            }

            end = next;
        }

        var prefix = end == 0 ? "G" : name[..end];
        var digits = _options.Random.Next(100, 1000).ToString(CultureInfo.InvariantCulture);
        return prefix + digits[..Math.Min(3, limit - prefix.Length)];
    }

    private const int MostNicksAskedFor = 10;

    /// <summary>The nick that we asked for by ourselves, until the server answers.</summary>
    private string? _regaining;

    /// <summary>The nicks that the user asked for and the server hasn't answered yet, in order.</summary>
    private readonly List<(string Nick, long At)> _nicksAskedFor = [];

    /// <summary>The nick to get back again when the server refuses those asked for.</summary>
    private string _nickWantedBefore = "";

    /// <summary>The last nick that the user asked for and got.</summary>
    public string? GrantedNick { get; private set; }

    private bool IsAskingForNick => _nicksAskedFor.Count > 0 || _regaining is not null;

    /// <summary>Whether a nick from the server is the one asked for. Some servers cut one that is too long.</summary>
    private bool IsAnswerTo(string nick, string asked) =>
        Same(nick, asked) || (nick.Length == Rules.NickLength && asked.StartsWith(nick, StringComparison.OrdinalIgnoreCase));

    private void GiveUpOnNicks()
    {
        var at = _nicksAskedFor.FindLastIndex(n => _options.Clock.GetElapsedTime(n.At) > AnswerQuestionWithin);
        if (at >= 0)
        {
            FinishNicks(at, Nick);
        }
    }

    private void FinishNicks(int at, string current)
    {
        // Asking for the nick we have gets no answer, even when another request came before it.
        while (at + 1 < _nicksAskedFor.Count && _nicksAskedFor[at + 1].Nick == current)
        {
            at++;
        }

        _nicksAskedFor.RemoveRange(0, at + 1);
        if (_nicksAskedFor.Count == 0)
        {
            _wantedNick = _nickWantedBefore;
        }
    }

    /// <summary>We have another nick now. Returns false when nobody here asked for it.</summary>
    private bool NickGranted(string nick)
    {
        var at = _nicksAskedFor.FindIndex(n => IsAnswerTo(nick, n.Nick));
        if (at >= 0)
        {
            // If the server refuses the next one, this is the one to keep.
            GrantedNick = _nickWantedBefore = _nicksAskedFor[at].Nick;
            FinishNicks(at, nick);
            return true;
        }

        if (_regaining is null || !IsAnswerTo(nick, _regaining))
        {
            return false;
        }

        _regaining = null;
        return true;
    }

    private bool NeedsNick => IsReady && !IsBouncer && !Same(Nick, _wantedNick)

        // Some servers cut a nick that is too long. This is the most of it we can have.
        && !(Nick.Length == Rules.NickLength && _wantedNick.StartsWith(Nick, StringComparison.OrdinalIgnoreCase));

    private (string Nick, long At)? _lostInSplit;

    private void NickIsHere(string nick)
    {
        if (_lostInSplit is { } lost && Same(lost.Nick, nick))
        {
            _lostInSplit = null;
        }
    }

    /// <summary>Someone's nick may just have become free.</summary>
    private void NickIsFree(string nick, bool inNetsplit = false)
    {
        if (!NeedsNick || !Same(nick, _wantedNick))
        {
            return;
        }

        if (inNetsplit)
        {
            // Two servers can still have someone with this nick when they meet again.
            _lostInSplit = (nick, _options.Clock.GetTimestamp());
        }
        else if (_lostInSplit is not { } lost || !Same(lost.Nick, nick))
        {
            _regaining = _wantedNick;
            Send(SendPriority.Automatic, "NICK", _wantedNick);
        }
    }
}
