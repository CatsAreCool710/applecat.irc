using System.Text.RegularExpressions;

namespace AppleCat.Irc.Protocol;

/// <summary>Takes passwords out of lines before they reach a log.</summary>
public static partial class LineRedactor
{
    private const string Hidden = "[hidden]";

    /// <summary>The line, with anything secret replaced.</summary>
    public static string Redact(string line)
    {
        line = ServerSecret().Replace(line, "$1" + Hidden);
        line = ServiceSecret().Replace(line, "$1" + Hidden);
        line = BouncerSecret().Replace(line, "$1" + Hidden);
        return JoinKey().Replace(line, "$1" + Hidden);
    }

    // Commands whose whole content is secret. A mechanism's name or a lone + says nothing, but is
    // hidden too: guessing which is which isn't worth getting wrong.
    [GeneratedRegex(@"^((?:@\S+ +)?(?::\S+ +)?(?:PASS|AUTHENTICATE|OPER|REGISTER|VERIFY) +).*$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex ServerSecret();

    // What people tell the services: NickServ, NS, a bouncer's *status and so on.
    [GeneratedRegex(@"^((?:@\S+ +)?(?::\S+ +)?(?:(?:PRIVMSG|NOTICE|SQUERY) +(?:\S*Serv(?:@\S+)?|[QX](?:@\S+)?|\*\S+|BouncerServ) +|ZNC +\*\S+ +|(?:NS|CS|NICKSERV|CHANSERV|IDENTIFY|LOGIN) +)).*$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex ServiceSecret();

    // The password a bouncer uses, among a network's other attributes.
    [GeneratedRegex(@"(\bBOUNCER .*?[ ;:]pass=)[^; ]*", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex BouncerSecret();

    // JOIN #channel key, but not the account and real name of an extended join from the server.
    [GeneratedRegex(@"^((?:@\S+ +)?JOIN +\S+ +).+$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex JoinKey();
}
