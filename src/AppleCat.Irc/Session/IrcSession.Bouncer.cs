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
using AppleCat.Irc.Protocol;

namespace AppleCat.Irc.Session;

/// <summary>Bouncers, and servers that do a bouncer's work.</summary>
internal sealed partial class IrcSession
{
    private const int MostBouncerNetworks = 1000;
    private readonly Dictionary<string, BouncerNetwork> _bouncerNetworks = new(StringComparer.Ordinal);

    /// <summary>
    /// The bouncer between us and the network. It keeps our nick and channels itself, and paces
    /// what we send.
    /// </summary>
    public BouncerKind Bouncer =>
        _options.Bouncer != BouncerKind.None ? _options.Bouncer
        : _offered.ContainsKey("soju.im/bouncer-networks") ? BouncerKind.Soju

        // Ergo, a server, offers some of ZNC's capabilities too, but ZNC none of these.
        : _offered.Keys.Any(c => c.StartsWith("znc.in/", StringComparison.OrdinalIgnoreCase))
            && !_offered.ContainsKey("draft/chathistory") && !_offered.ContainsKey("labeled-response") ? BouncerKind.Znc
        : BouncerKind.None;

    public bool IsBouncer => Bouncer != BouncerKind.None;

    /// <summary>Someone else holds back what we send too fast.</summary>
    public bool NeedsNoPace => IsBouncer || Rules.Tokens.ContainsKey("SOJU.IM/SAFERATE");

    /// <summary>Asks soju to add, change or remove a network. The answer has a <see cref="BouncerDoneEvent"/>.</summary>
    public (long Id, ImmutableArray<SessionEffect> Effects) AskBouncer(
        string command, string? network, IReadOnlyDictionary<string, string>? attributes)
    {
        if (!Has("soju.im/bouncer-networks"))
        {
            throw NotOffered();
        }

        List<string> parameters = [command];
        if (network is not null)
        {
            parameters.Add(network);
        }

        if (attributes is not null)
        {
            parameters.Add(IrcMessage.FormatAttributes(attributes));
        }

        return Ask(new IrcMessage("BOUNCER", parameters), "", null);
    }

    /// <summary>
    /// Leaves a channel here while the bouncer stays in it. It keeps what is said there, and
    /// joining the channel again shows it.
    /// </summary>
    public ImmutableArray<SessionEffect> Detach(string channel)
    {
        CheckTarget(channel);
        switch (Bouncer)
        {
            case BouncerKind.Soju: Send(SendPriority.User, "PART", channel, "detach"); break;
            case BouncerKind.Znc: Send(SendPriority.User, "DETACH", channel); break;
            default: throw NotOffered();
        }

        return Take();
    }

    private void HandleBouncer(IrcMessage message, DateTimeOffset time)
    {
        var id = message[1];
        if (!message[0].Equals("NETWORK", StringComparison.OrdinalIgnoreCase))
        {
            var done = new BouncerDoneEvent(message[0].ToUpperInvariant(), id) { Time = time };
            Raise(done, time);

            // Networks have no identifier until they are added, so only the others can be compared.
            if (_questions.TryPeek(out var question) && question.AskedAt is not null
                && question.Message.Command == "BOUNCER" && question.Message[0] == done.Command
                && (done.Command == "ADDNETWORK" || question.Message[1] == id))
            {
                Answer([done], isEnd: true);
            }

            return;
        }

        var known = _bouncerNetworks.GetValueOrDefault(id)
            ?? new BouncerNetwork(id, ImmutableSortedDictionary.Create<string, string>(StringComparer.Ordinal));
        if (message[2] == "*")
        {
            _bouncerNetworks.Remove(id);
            Raise(new BouncerNetworkEvent(known, IsRemoved: true), time);
            return;
        }

        if (_bouncerNetworks.Count >= MostBouncerNetworks && !_bouncerNetworks.ContainsKey(id))
        {
            return;
        }

        // Only what changed is sent. Something without a value has none any more.
        var attributes = known.Attributes.ToBuilder();
        foreach (var (name, value) in IrcMessage.ParseAttributes(message[2]))
        {
            if (value.Length > 0)
            {
                attributes[name] = value;
            }
            else
            {
                attributes.Remove(name);
            }
        }

        _bouncerNetworks[id] = known = new BouncerNetwork(id, attributes.ToImmutable());
        Raise(new BouncerNetworkEvent(known, IsRemoved: false), time);
    }

    // ---- Client certificates that soju takes as a login.

    private const string PinnedCertificates = "soju.im/client-cert";

    /// <summary>Asks for this connection's certificate to be taken as a login (CREATE), for the ones that are (LIST), or to drop one (DELETE).</summary>
    public (long Id, ImmutableArray<SessionEffect> Effects) AskCertificates(string command, string? about)
    {
        if (!Has(PinnedCertificates))
        {
            throw NotOffered();
        }

        return Ask(
            about is null ? new IrcMessage("CLIENTCERT", command) : new IrcMessage("CLIENTCERT", command, about),
            command == "LIST" ? PinnedCertificates : "", null);
    }

    private void HandlePinnedCertificate(IrcMessage message, DateTimeOffset time)
    {
        var command = message[0].ToUpperInvariant();
        IrcEvent? told = command switch
        {
            "CREATE" => new CertificatePinnedEvent(),
            "DELETE" => new CertificateUnpinnedEvent(NullIfEmpty(message[1])),
            "LIST" when _gathering is not null && message[1].Length > 0 => ReadCertificate(message),
            _ => null,
        };
        if (told is null)
        {
            return;
        }

        Raise(told, time);
        if (command != "LIST" && _questions.TryPeek(out var question) && question.AskedAt is not null
            && question.Message.Command == "CLIENTCERT" && question.Message[0] == command)
        {
            Answer([told], isEnd: true);
        }
    }

    private static PinnedCertificateEvent ReadCertificate(IrcMessage message)
    {
        // Each is one parameter, with the escapes of tags.
        var facts = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var (name, value) in message.Parameters.Skip(2).SelectMany(IrcMessage.ParseAttributes))
        {
            facts[name] = value;
        }

        var isTime = DateTimeOffset.TryParse(
            facts.GetValueOrDefault("time"), CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var usedAt);
        return new PinnedCertificateEvent(new PinnedCertificate(
            message[1], NullIfEmpty(facts.GetValueOrDefault("name")), isTime ? usedAt : null, NullIfEmpty(facts.GetValueOrDefault("ip"))));
    }

    private void Registered(IrcMessage message, DateTimeOffset time)
    {
        var isDone = message[0].Equals("SUCCESS", StringComparison.OrdinalIgnoreCase);
        Raise(new AccountCreatedEvent(message[1], !isDone, message.Last), time);
        if (isDone)
        {
            SetOwnAccount(message[1], time);
        }
    }
}
