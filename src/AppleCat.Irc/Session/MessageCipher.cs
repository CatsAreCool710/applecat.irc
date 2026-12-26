namespace AppleCat.Irc.Session;

/// <summary>
/// Encrypts what is said in some conversations, between people's programs, so that servers can't
/// read it. The library knows only where text goes in and comes out, and holds no keys. Its methods
/// can be called on any thread.
/// </summary>
public interface IMessageCipher
{
    /// <summary>
    /// How many bytes of text can be said at once in a conversation when what is sent may take up
    /// <paramref name="room"/>. Null when nothing is encrypted there.
    /// </summary>
    int? RoomFor(string conversation, int room);

    /// <summary>Encrypts a text that fits.</summary>
    string Encrypt(string conversation, string text);

    /// <summary>What a text says, or null when it isn't encrypted or can't be read. It then shows as it came.</summary>
    string? Decrypt(string conversation, string text);
}
