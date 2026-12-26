using System.Text;

namespace AppleCat.Irc.Sasl;

/// <summary>A login that can't go on, such as a server that failed to prove it knows the password.</summary>
internal sealed class SaslException(string message) : Exception(message);

/// <summary>One attempt at logging in: answers each challenge from the server.</summary>
internal abstract class SaslExchange
{
    public abstract string Mechanism { get; }

    /// <summary>
    /// False while the server still has something to prove. A login the server calls a success
    /// before that is treated as a failure.
    /// </summary>
    public virtual bool IsComplete => true;

    /// <summary>The answer to a challenge. The first challenge is empty.</summary>
    public abstract byte[] Respond(byte[] challenge);
}

/// <summary>Sends the password itself, so only for encrypted connections.</summary>
internal sealed class PlainExchange(string account, string password) : SaslExchange
{
    public override string Mechanism => "PLAIN";

    public override byte[] Respond(byte[] challenge) => Encoding.UTF8.GetBytes($"{account}\0{account}\0{password}");
}

/// <summary>The client certificate on the connection says who we are.</summary>
internal sealed class ExternalExchange : SaslExchange
{
    public override string Mechanism => "EXTERNAL";

    public override byte[] Respond(byte[] challenge) => [];
}
