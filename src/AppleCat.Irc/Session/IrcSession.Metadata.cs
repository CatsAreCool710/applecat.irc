using System.Collections.Immutable;
using AppleCat.Irc.Protocol;

namespace AppleCat.Irc.Session;

/// <summary>Small facts that servers keep about people and channels. soju shares its users' own settings this way.</summary>
internal sealed partial class IrcSession
{
    private const string Metadata = "draft/metadata-2";

    public ImmutableArray<SessionEffect> SetMetadata(string target, string key, string? value)
    {
        if (target != "*")
        {
            CheckTarget(target);
        }

        if (!Has(Metadata))
        {
            throw NotOffered();
        }

        string[] parameters = value is null ? [target, "SET", key] : [target, "SET", key, value];
        _effects.Add(new SendEffect(new IrcMessage("METADATA", parameters), SendPriority.Background));
        return Take();
    }

    private void FollowMetadata()
    {
        if (Has(Metadata) && !_options.MetadataKeys.IsEmpty)
        {
            Send(SendPriority.Automatic, "METADATA", ["*", "SUB", .. _options.MetadataKeys]);
        }
    }

    private void ToldMetadata(string target, string key, string? value, DateTimeOffset time) =>
        Raise(new MetadataEvent(Rules.IsChannel(target) ? ChannelName(target) : target, key, value), time);
}
