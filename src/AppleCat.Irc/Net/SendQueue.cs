using System.Collections.Immutable;
using AppleCat.Irc.Protocol;
using AppleCat.Irc.Session;

namespace AppleCat.Irc.Net;

/// <summary>A line ready to go, or several that must go together.</summary>
internal sealed record OutgoingLine(ImmutableArray<IrcMessage> Lines, byte[] Bytes, long? SendId);

/// <summary>
/// Holds lines back so the server doesn't take us for a flood. Servers count time against each
/// line and disconnect whoever gets too far ahead; this keeps the same count, a bit stricter.
/// What the user did goes before what was done for them, and that before what nobody awaits.
/// </summary>
internal sealed class SendQueue(TimeProvider clock)
{
    private readonly Queue<OutgoingLine>[] _waiting = [new(), new(), new(), new()];
    private readonly long _epoch = clock.GetTimestamp();
    private TimeSpan _paidUntil;

    public SendPace Pace { get; set; } = SendPace.Usual;

    private TimeSpan Now => clock.GetElapsedTime(_epoch);

    /// <summary>Something is being held back.</summary>
    public bool IsBusy => _waiting.Any(q => q.Count > 0);

    public void Add(OutgoingLine line, SendPriority priority) => _waiting[(int)priority].Enqueue(line);

    /// <summary>Takes the next line that may go now. If one must wait, says how long.</summary>
    public OutgoingLine? Take(out TimeSpan? wait)
    {
        wait = null;
        var now = Now;
        var queue = Array.Find(_waiting, q => q.Count > 0);
        if (queue is null)
        {
            return null;
        }

        var ahead = _paidUntil - now;
        var line = queue.Peek();
        var cost = Pace.PerLine + TimeSpan.FromSeconds((double)line.Bytes.Length / Pace.BytesPerSecond);
        if (!ReferenceEquals(queue, _waiting[(int)SendPriority.Immediate]) && ahead > TimeSpan.Zero && ahead + cost > Pace.Burst)
        {
            wait = ahead + cost - Pace.Burst;
            if (cost > Pace.Burst)
            {
                wait = ahead;
            }

            return null;
        }

        _paidUntil = (ahead > TimeSpan.Zero ? _paidUntil : now) + cost;
        return queue.Dequeue();
    }

    /// <summary>Forgets what was sent so far. Servers only start counting once we are in.</summary>
    public void StartCounting() => _paidUntil = TimeSpan.Zero;

    /// <summary>Takes back the messages of the user's that haven't gone yet, and returns their numbers.</summary>
    public List<long> CancelMessages()
    {
        var queue = _waiting[(int)SendPriority.User];
        var kept = queue.Where(l => l.SendId is null).ToList();
        var cancelled = queue.Where(l => l.SendId is not null).Select(l => l.SendId!.Value).ToList();
        queue.Clear();
        kept.ForEach(queue.Enqueue);
        return cancelled;
    }
}
