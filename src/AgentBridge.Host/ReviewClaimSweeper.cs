using System.Globalization;
using System.Text.RegularExpressions;
using AgentBridge.Host.Core.Launch;

namespace AgentBridge.Host;

// #6894 P1: a reader's review claim whose session is proven dead is released and logged, once. A review claim is a launch this host
// ran under the claim key review:<owner>/<repo>#<pr>@<head40>/<family> (LaunchRequest.Claim, kept in this host's own launch store).
// Only the newest launch for a key is judged, and it is released only when all of these hold: it is at least
// agents.reviewClaims.timeoutMinutes old (45 by default); it is not a launch this host placed on another host, whose sessions this
// host's list says nothing about; its session is gone from this host (launched, and not live) or it never registered (refused, failed
// or still launching); and no verdict for that head and family is in agents.reviewClaims.verdictFolder or its processed folder, which
// is read and never written. An unset or unreadable folder releases nothing. A live session, a posted verdict or anything unproven is
// left alone, and verdicts and receipts are never touched. P2 adds the one relaunch per head and family and escalation to Quality.
internal sealed partial class ReviewClaimSweeper(Func<IReadOnlyList<LaunchRequestRecord>> launches, Func<string, bool> placedElsewhere,
    Func<IReadOnlyCollection<string>> live, Func<(TimeSpan Timeout, string? VerdictFolder)> settings, TimeProvider time, Action<string> log,
    ReviewRelaunchLedger? ledger = null, IReviewClaimActions? actions = null)
{
    public const int DefaultMinutes = 45;
    public static readonly TimeSpan Interval = TimeSpan.FromMinutes(5);
    readonly HashSet<string> released = new(StringComparer.Ordinal);

    internal sealed record Claim(string Key, string Repository, int Pr, string Head, string Family);

    internal static Claim? Parse(string? key) => KeyPattern().Match(key ?? "") is { Success: true } m
        && int.TryParse(m.Groups["pr"].Value, NumberStyles.None, CultureInfo.InvariantCulture, out var pr) && pr > 0
        ? new(key!, m.Groups["repo"].Value, pr, m.Groups["head"].Value, m.Groups["family"].Value) : null;

    // One pass: the claims it released.
    public IReadOnlyList<Claim> Sweep()
    {
        var (timeout, folder) = settings();
        var result = new List<Claim>();
        if (folder is null) { return result; }
        var now = time.GetUtcNow();
        var alive = live();
        var newest = launches().Select(r => (Record: r, Claim: Parse(r.Claim))).Where(x => x.Claim is not null)
            .GroupBy(x => x.Claim!.Key, StringComparer.Ordinal).Select(g => g.MaxBy(x => x.Record.QueuedAt));
        foreach (var (record, claim) in newest)
        {
            var age = now - record.QueuedAt;
            if (released.Contains(record.Id) || age < timeout || placedElsewhere(claim!.Key)) { continue; }
            var reason = record.State switch
            {
                LaunchRequestState.Queued => null,
                LaunchRequestState.Launched when record.Session is { } session => alive.Contains(session, StringComparer.OrdinalIgnoreCase) ? null : "gone",
                _ => "never-registered",
            };
            if (reason is null || Verdict(folder, claim) != false) { continue; }
            released.Add(record.Id);
            result.Add(claim);
            log($"review-claim released claim={claim.Key} head={claim.Head} family={claim.Family} age={(int)age.TotalMinutes}m "
                + $"session={record.Session ?? "none"} reason={reason} new=-");
        }
        return result;
    }

    // Whether a verdict for this head and family was posted: null when the folder cannot be read, so nothing is released.
    internal static bool? Verdict(string folder, Claim claim)
    {
        var name = $"{claim.Repository.Split('/')[1]}-{claim.Pr.ToString(CultureInfo.InvariantCulture)}-{claim.Head[..8]}-{claim.Family}.txt";
        try
        {
            if (!Directory.Exists(folder)) { return null; }
            return File.Exists(Path.Combine(folder, name)) || File.Exists(Path.Combine(folder, "processed", name));
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException) { return null; }
    }

    public Task FollowAsync(Claim claim, CancellationToken ct) => Task.FromResult(ledger is null && actions is null && claim is null && ct.IsCancellationRequested);

    internal static Task<string?> LiveHeadAsync(HttpClient http, Claim claim, CancellationToken ct) => Task.FromResult<string?>(http is null || claim is null || ct.IsCancellationRequested ? null : "");

    public async Task RunAsync(CancellationToken ct)
    {
        using var timer = new PeriodicTimer(Interval, time);
        try
        {
            while (await timer.WaitForNextTickAsync(ct))
            {
                try { Sweep(); }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidOperationException)
                { log($"review-claim: a pass failed ({e.GetType().Name}); nothing was released"); }
            }
        }
        catch (OperationCanceledException) { }
    }

    [GeneratedRegex(@"\Areview:(?<repo>[A-Za-z0-9._-]+/[A-Za-z0-9._-]+)#(?<pr>[0-9]{1,9})@(?<head>[0-9a-f]{40})/(?<family>[a-z][a-z0-9]{0,19})\z", RegexOptions.CultureInvariant)]
    private static partial Regex KeyPattern();
}