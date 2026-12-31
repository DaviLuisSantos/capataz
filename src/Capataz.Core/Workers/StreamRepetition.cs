using System.Diagnostics.Metrics;

namespace Capataz.Core.Workers;

/// <summary>Observes exact repeated text independently of SSE boundaries. No text is logged.</summary>
internal sealed class StreamRepetition(bool enforce)
{
    private const int Min = 256, Max = 4096, Capacity = 3 * Max;
    private static readonly Meter Meter = new("Capataz.Streaming");
    private static readonly Counter<long> Repeats = Meter.CreateCounter<long>("capataz.stream.repeated");
    // Mirrored ring: the most recent three blocks are contiguous even across a wrap.
    private readonly char[] ring = new char[Capacity * 2];
    private int next, length;
    internal bool Detected { get; private set; }

    public bool Stop(string? delta)
    {
        if (Detected || delta is null)
            return Detected && enforce;
        foreach (var ch in delta)
        {
            ring[next] = ring[next + Capacity] = ch;
            next = (next + 1) % Capacity;
            length = Math.Min(Capacity, length + 1);
            if (length < 3 * Min)
                continue;
            var tail = ring.AsSpan(next + Capacity - length, length);
            var limit = length / 3;
            // Find matching suffixes, then verify all three full blocks before signalling.
            var anchor = tail[^16..];
            var candidates = tail.Slice(length - limit - 16, limit - Min + 16);
            for (var checks = 0; checks < 8; checks++)
            {
                var at = candidates.LastIndexOf(anchor);
                if (at < 0)
                    break;
                var period = limit - at;
                if (tail[^period..].SequenceEqual(tail.Slice(length - 2 * period, period))
                    && tail[^period..].SequenceEqual(tail.Slice(length - 3 * period, period)))
                {
                    Detected = true;
                    Repeats.Add(1, new KeyValuePair<string, object?>("enforced", enforce));
                    return enforce;
                }
                candidates = candidates[..(at + 15)];
            }
        }
        return false;
    }
}
