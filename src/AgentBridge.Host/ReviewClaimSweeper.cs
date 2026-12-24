using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using AgentBridge.Host.Core.Launch;

namespace AgentBridge.Host;

// #6894 P1: a reader's review claim whose session is proven dead is released and logged, once. A review claim is a launch this host
// ran under the claim key review:<owner>/<repo>#<pr>@<head40>/<family> (LaunchRequest.Claim, kept in this host's own launch store).
// Only the newest launch for a key is released, and only when all of these hold: it is at least
// agents.reviewClaims.timeoutMinutes old (45 by default); it is not a launch this host placed on another host, whose sessions this
// host's list says nothing about; every launch under the key is proven dead (#9810), its session gone from this host after discovery
// accounted for every session, or never registered (refused, or failed other than by a restart or unconfirmed; queued and launching
// are unknown); and no verdict for that head and family is in agents.reviewClaims.verdictFolder or its processed folder, which
// is read and never written. An unset or unreadable folder releases nothing. A live session, a posted verdict or anything unproven is
// left alone, and verdicts and receipts are never touched. P2 (FollowAsync) adds the one relaunch per head and family and escalation.
internal sealed partial class ReviewClaimSweeper(Func<IReadOnlyList<LaunchRequestRecord>> launches, Func<string, bool> placedElsewhere,
    Func<IReadOnlyCollection<string>?> live, Func<(TimeSpan Timeout, string? VerdictFolder)> settings, TimeProvider time, Action<string> log,
    ReviewRelaunchLedger? ledger = null, IReviewClaimActions? actions = null)
{
    // #9810: the longest timeout plus one sweep interval stays inside LaunchRequestStore.Retention (24h), so a refused launch is judged
    // before its record is pruned.
    public const int DefaultMinutes = 45, MaxMinutes = 1380;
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
        // #9810: launches first, then sessions, so a launch that registers between the two reads is live rather than gone.
        var claims = launches().Select(r => (Record: r, Claim: Parse(r.Claim))).Where(x => x.Claim is not null)
            .GroupBy(x => x.Claim!.Key, StringComparer.Ordinal).ToList();
        var alive = live();
        foreach (var group in claims)
        {
            var (record, claim) = group.MaxBy(x => x.Record.QueuedAt);
            var age = now - record.QueuedAt;
            if (released.Contains(record.Id) || age < timeout || placedElsewhere(claim!.Key)) { continue; }
            // Every launch under the key must be proven dead: a newer refusal never hides an older live launch.
            if (group.Any(x => Dead(x.Record, alive, now) is null) || Verdict(folder, claim) != false) { continue; }
            released.Add(record.Id);
            result.Add(claim);
            // A release this ledger already holds was logged before a restart; it is still followed, so a pending escalation is sent.
            if (ledger?.WasReleased(record.Id) == true) { continue; }
            var unwritten = ledger is not null && !ledger.Released(record.Id) ? " ledger=unwritable" : "";
            log($"review-claim released claim={claim.Key} head={claim.Head} family={claim.Family} age={(int)age.TotalMinutes}m "
                + $"session={record.Session ?? "none"} reason={Dead(record, alive, now)} new=-{unwritten}");
        }
        return result;
    }

    // Why a launch is proven dead, or null while it may live or its outcome is unknown: still queued or launching, failed by a
    // restart or unconfirmed, registered within the last interval, or judged while discovery has not accounted for every session.
    static string? Dead(LaunchRequestRecord r, IReadOnlyCollection<string>? alive, DateTimeOffset now) => r.State switch
    {
        LaunchRequestState.Queued or LaunchRequestState.Launching => null,
        LaunchRequestState.Failed when r.Code is "restarted" or "unconfirmed" => null,
        LaunchRequestState.Launched when r.Session is { } session => alive is null || now - r.ChangedAt < Interval
            || alive.Contains(session, StringComparer.OrdinalIgnoreCase) ? null : "gone",
        _ => "never-registered",
    };

    // Whether a verdict for this head and family was posted: null when the folder cannot be read, so nothing is released.
    internal static bool? Verdict(string folder, Claim claim, Func<string, FileAttributes>? attributes = null)
    {
        var name = $"{claim.Repository.Split('/')[1]}-{claim.Pr.ToString(CultureInfo.InvariantCulture)}-{claim.Head[..8]}-{claim.Family}.txt";
        attributes ??= File.GetAttributes;
        // File.Exists reads an I/O error as absent; only a path that is not there is.
        bool Exists(string path)
        {
            try { attributes(path); return true; }
            catch (Exception e) when (e is FileNotFoundException or DirectoryNotFoundException) { return false; }
        }
        try
        {
            if (!Directory.Exists(folder)) { return null; }
            return Exists(Path.Combine(folder, name)) || Exists(Path.Combine(folder, "processed", name));
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException) { return null; }
    }

    // P2: after a release, the one relaunch per key at the same head, or, if that one died too, one send to Quality. A moved or
    // unreadable PR head, or an unreadable ledger, relaunches nothing; every outcome is one log line.
    public async Task FollowAsync(Claim claim, CancellationToken ct)
    {
        if (ledger is null || actions is null) { return; }
        if (actions.RelaunchOff) { log($"review-claim not relaunched claim={claim.Key} reason=off"); return; }
        var (read, entry) = ledger.Get(claim.Key);
        if (!read) { log($"review-claim not relaunched claim={claim.Key} reason=ledger-unreadable"); return; }
        if (entry is { EscalatedAt: not null }) { return; }
        if (entry is not null)
        {
            // Send first and mark the ledger only once sent: an unsent escalation stays pending, so a later sweeper sends it.
            var sent = await actions.EscalateAsync(claim,
                $"Review claim {claim.Key} died twice and was not relaunched again. A reader is needed for {claim.Repository}#{claim.Pr} "
                + $"at {claim.Head[..8]} ({claim.Family}).", ct);
            log(!sent ? $"review-claim escalation pending claim={claim.Key}"
                : ledger.Escalated(claim.Key) ? $"review-claim escalated claim={claim.Key} sent=True new=-"
                : $"review-claim escalated claim={claim.Key} sent=True new=- ledger=unwritable");
            return;
        }
        var head = await actions.HeadAsync(claim, ct);
        var reason = head is null ? "head-unread" : !string.Equals(head, claim.Head, StringComparison.OrdinalIgnoreCase) ? "moved"
            : !ledger.Relaunched(claim.Key) ? "ledger-unwritable" : null;
        if (reason is not null) { log($"review-claim not relaunched claim={claim.Key} reason={reason}"); return; }
        var id = await actions.RelaunchAsync(claim,
            $"Review {claim.Repository} PR #{claim.Pr} at head {claim.Head} as the {claim.Family} reader (claim {claim.Key}).", ct);
        log($"review-claim relaunched claim={claim.Key} new={id ?? "-"}");
    }

    // The PR's head now, or null when GitHub does not say (an error, a refusal or a private repository): then nothing is relaunched.
    internal static async Task<string?> LiveHeadAsync(HttpClient http, Claim claim, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, $"https://api.github.com/repos/{claim.Repository}/pulls/{claim.Pr.ToString(CultureInfo.InvariantCulture)}");
        request.Headers.UserAgent.ParseAdd("agent-bridge-host");
        request.Headers.Accept.ParseAdd("application/vnd.github+json");
        try
        {
            using var response = await http.SendAsync(request, ct);
            if (!response.IsSuccessStatusCode) { return null; }
            using var doc = await JsonDocument.ParseAsync(await response.Content.ReadAsStreamAsync(ct), default, ct);
            return doc.RootElement.TryGetProperty("head", out var h) && h.ValueKind == JsonValueKind.Object && h.TryGetProperty("sha", out var s)
                && s.ValueKind == JsonValueKind.String && s.GetString() is { Length: 40 } sha && sha.All(char.IsAsciiHexDigitLower) ? sha : null;
        }
        catch (Exception e) when (e is HttpRequestException or JsonException or IOException or TaskCanceledException && !ct.IsCancellationRequested) { return null; }
    }

    public async Task RunAsync(CancellationToken ct)
    {
        using var timer = new PeriodicTimer(Interval, time);
        try
        {
            while (await timer.WaitForNextTickAsync(ct))
            {
                try { foreach (var claim in Sweep()) { await FollowAsync(claim, ct); } }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidOperationException)
                { log($"review-claim: a pass failed ({e.GetType().Name})"); }
            }
        }
        catch (OperationCanceledException) { }
    }

    [GeneratedRegex(@"\Areview:(?<repo>[A-Za-z0-9._-]+/[A-Za-z0-9._-]+)#(?<pr>[0-9]{1,9})@(?<head>[0-9a-f]{40})/(?<family>[a-z][a-z0-9]{0,19})\z", RegexOptions.CultureInvariant)]
    private static partial Regex KeyPattern();
}