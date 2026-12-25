using System.Globalization;

namespace AgentBridge.Quality;

// The daily whole ring a release waits on: the newest completed run on main that is either the 04:17 schedule or a Ring
// (a release=none dispatch of main, title "Ring <sha>", which publishes nothing). Red or green, the newest one counts, so
// a green Ring can't hide a newer red one. A cancelled or skipped run is no result and doesn't count (#9451 Hv9jZ); one
// older than 36 hours counts as none (the cron fired late or not at all, Dec 22).
// publish-pending's train and ci.yml's release guard both read it this way; a test pins ci.yml to these strings.
static class DailyRing
{
    internal const string Schedule = "runs?branch=main&event=schedule&status=completed&per_page=10";
    internal const string Dispatch = "runs?branch=main&event=workflow_dispatch&status=completed&per_page=100";
    internal const string Select = """select((.event == "schedule" or (.display_title | startswith("Ring "))) and .conclusion != "cancelled" and .conclusion != "skipped")""";
    internal static readonly TimeSpan Stale = TimeSpan.FromHours(36);

    // The newest of the candidates by created_at, or why there is none to rely on.
    internal static (T? Run, string? Wait) Newest<T>(IEnumerable<T> runs, Func<T, string> createdAt, Func<T, string> conclusion, DateTimeOffset now) where T : struct
    {
        T? newest = null; DateTimeOffset at = default;
        foreach (var run in runs)
        {
            if (conclusion(run) is "cancelled" or "skipped") continue;
            var created = DateTimeOffset.Parse(createdAt(run), CultureInfo.InvariantCulture);
            if (newest is null || created > at) { newest = run; at = created; }
        }
        if (newest is null) return (null, "no completed daily whole ring (schedule or Ring) on main");
        if (now - at > Stale) return (null, $"the newest daily whole ring is from {at.UtcDateTime:yyyy-MM-dd HH:mm}Z, over 36 hours old; dispatch a Ring (release=none) of main");
        return (newest, null);
    }
}
