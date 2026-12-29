namespace AgentBridge.Quality;

// One reading by the update lab's outside probe (#8399), taken about every 100 ms from outside the
// product, so a downtime never rests on the product's own number. T is the probe's monotonic clock
// in milliseconds and is what every length is computed from; Utc only places a reading beside the
// harness's marks. HostPipe: the host's named pipe accepted a connection and answered a status
// read. Window: a visible top-level app window exists and its process answers.
internal sealed record UpdateLabSample(long T, DateTimeOffset Utc, bool HostProcess, bool HostPipe, bool Window,
    string? HostImage = null, string? HostVersion = null);

// A run of readings in which something was away. The probe only knows the state at its readings,
// so a gap has two lengths: SeenMs, first bad reading to last bad reading (it was away at least
// this long), and LengthMs, last good reading before to first good reading after (at most this
// long). The owner's limit (#8397 D8) is judged against LengthMs: a gap is never rounded down.
// Open: the readings ended while it was still away, so LengthMs is a floor, not a bound.
internal sealed record UpdateLabGap(string Kind, long StartMs, long EndMs, long SeenMs, DateTimeOffset StartUtc, DateTimeOffset EndUtc, bool Open)
{
    public long LengthMs => EndMs - StartMs;
}

internal static class UpdateLabIntervals
{
    public const string HostAway = "host-away", WindowGone = "window-gone";

    // The host is away unless it is serving: a process that is up with a pipe that does not
    // answer serves nobody, and a pipe cannot answer without a process.
    public static bool HostServing(UpdateLabSample sample) => sample.HostProcess && sample.HostPipe;

    public static IReadOnlyList<UpdateLabGap> Gaps(IReadOnlyList<UpdateLabSample> samples, string kind, Func<UpdateLabSample, bool> good)
    {
        List<UpdateLabGap> gaps = [];
        // The reading a gap is counted from: the last good one, or the first reading of all.
        var from = -1;
        var firstBad = -1;
        for (var i = 0; i < samples.Count; i++)
        {
            if (i > 0 && samples[i].T < samples[i - 1].T)
                throw new InvalidDataException($"reading {i + 1} is earlier than the one before it: the probe's clock is not monotonic");
            if (!good(samples[i]))
            {
                if (firstBad < 0) firstBad = i;
                continue;
            }
            if (firstBad >= 0) gaps.Add(Gap(samples, kind, Math.Max(from, 0), firstBad, i - 1, i, open: false));
            (from, firstBad) = (i, -1);
        }
        if (firstBad >= 0) gaps.Add(Gap(samples, kind, Math.Max(from, 0), firstBad, samples.Count - 1, samples.Count - 1, open: true));
        return gaps;
    }

    static UpdateLabGap Gap(IReadOnlyList<UpdateLabSample> samples, string kind, int from, int firstBad, int lastBad, int to, bool open) =>
        new(kind, samples[from].T, samples[to].T, samples[lastBad].T - samples[firstBad].T, samples[from].Utc, samples[to].Utc, open);

    // The longest the probe itself went without a reading. A starved probe saw nothing for that
    // long, so no gap shorter than this can be ruled out and the run measures nothing.
    public static long LongestSpacingMs(IReadOnlyList<UpdateLabSample> samples)
    {
        long longest = 0;
        for (var i = 1; i < samples.Count; i++) longest = Math.Max(longest, samples[i].T - samples[i - 1].T);
        return longest;
    }

    public static long LongestMs(IEnumerable<UpdateLabGap> gaps) => gaps.Select(g => g.LengthMs).DefaultIfEmpty().Max();
}
