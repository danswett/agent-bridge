using System.Text.Json;
using AgentBridge.App.Core.Feedback;

namespace AgentBridge.App.Core;

// #6741: how many runs of each app version ended uncleanly on this profile, carried in the recovery report so the team can
// track crash frequency per version even when an earlier report was dropped or never sent. Every recovered run counts once:
// the markers already counted are remembered, so one read again (its cleanup failed) is not counted twice.
static class UncleanExitCount
{
    public const string FileName = "unclean-exits.state";
    public const int Max = 9999, Versions = 8, Markers = 64;
    sealed record State(Dictionary<string, int>? Counts, List<string>? Counted);

    // The counts after these runs, newest versions only; null when they could not be kept (best effort, never a guess).
    public static IReadOnlyDictionary<string, int>? Add(string dir, IEnumerable<(string Marker, string? Version)> runs)
    {
        var file = Path.Combine(dir, FileName);
        try
        {
            using var owner = UserLock.TryTake(file + ".lock", deleteOnClose: true);
            if (owner is null) { return null; }
            State? state = null;
            try { state = JsonSerializer.Deserialize<State>(File.ReadAllText(file)); }
            catch (Exception e) when (e is FileNotFoundException or JsonException) { }
            var counts = (state?.Counts ?? []).Where(c => RecoveryFeedback.VersionOf(c.Key) == c.Key && c.Value is >= 1 and <= Max)
                .ToDictionary(c => c.Key, c => c.Value);
            var counted = (state?.Counted ?? []).Where(name => name is not null).ToList();
            foreach (var (marker, version) in runs)
            {
                var name = Path.GetFileName(marker);
                var seen = counted.Remove(name);
                counted.Add(name);
                if (!seen && RecoveryFeedback.VersionOf(version) is { } release) { counts[release] = Math.Min(counts.GetValueOrDefault(release) + 1, Max); }
            }
            State kept = new(counts.OrderByDescending(c => Version.Parse(c.Key)).Take(Versions).ToDictionary(c => c.Key, c => c.Value),
                counted.TakeLast(Markers).ToList());
            var temp = $"{file}.{Guid.NewGuid():N}.tmp";
            try
            {
                File.WriteAllBytes(temp, JsonSerializer.SerializeToUtf8Bytes(kept));
                File.Move(temp, file, overwrite: true);
            }
            finally { File.Delete(temp); }
            return kept.Counts;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return null; }
    }
}