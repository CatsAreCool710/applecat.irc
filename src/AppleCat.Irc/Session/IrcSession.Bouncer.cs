using System.Collections.Immutable;
using AppleCat.Irc.Protocol;

namespace AppleCat.Irc.Session;

/// <summary>Bouncers, and servers that do a bouncer's work.</summary>
internal sealed partial class IrcSession
{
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

    private void HandleBouncer(IrcMessage message, DateTimeOffset time)
    {
        var id = message[1];
        if (!message[0].Equals("NETWORK", StringComparison.OrdinalIgnoreCase))
        {
            Raise(new BouncerDoneEvent(message[0].ToUpperInvariant(), id), time);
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
