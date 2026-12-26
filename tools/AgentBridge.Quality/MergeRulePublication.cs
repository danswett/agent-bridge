namespace AgentBridge.Quality;

internal static partial class MergeRuleCommand
{
    // Publication barrier slice 2: every head verdict names the main generation it was judged against, in its target_url
    // and nothing else there but the run's link, so a reader can tell a success judged against a main that has moved on.
    // Exactly one generation parameter, in the query and before any fragment: a URL that already names one never keeps it.
    // A null generation (the checkpoint's status budget is spent, so no current generation can be named) leaves none.
    internal static string? WithGeneration(string? url, string? generation)
    {
        if (string.IsNullOrEmpty(url)) return url;
        var hash = url.IndexOf('#');
        var (head, fragment) = hash < 0 ? (url, "") : (url[..hash], url[hash..]);
        var query = head.IndexOf('?');
        var parameters = (query < 0 ? [] : head[(query + 1)..].Split('&'))
            .Where(p => p.Length > 0 && !p.StartsWith("generation=", StringComparison.Ordinal));
        if (generation is not null) parameters = parameters.Append("generation=" + generation[..16]);
        var kept = string.Join('&', parameters);
        return (query < 0 ? head : head[..query]) + (kept.Length > 0 ? "?" + kept : "") + fragment;
    }

    internal static string? GenerationTag(string? url) =>
        url is null ? null : System.Text.RegularExpressions.Regex.Match(url, @"[?&]generation=([0-9a-f]{16})(?=[&#]|$)") is { Success: true } m ? m.Groups[1].Value : null;

    internal sealed record HeadPublication(List<(PullRequestFacts Pr, MergeVerdict Verdict)> Judged, MergeVerdict Combined,
        bool Drained, bool MainChanged, int Problems, string Action, bool Cancelled = false);

    // A cut-short list may omit a held PR sharing this SHA: none of its verdicts can be success.
    static List<(PullRequestFacts Pr, MergeVerdict Verdict)> Judged(
        IEnumerable<(PullRequestFacts Pr, MergeVerdict? Verdict)> assessed, string sha, string? listCut) =>
        assessed.Where(j => j.Verdict is not null && SameSha(j.Pr.HeadSha, sha))
            .Select(j => (j.Pr, Verdict: listCut is not null && j.Verdict!.State == "success"
                ? MergeRule.ListCut(sha, listCut) : j.Verdict!)).ToList();

    // Still called under the workflow's global writer lock. This boundary cannot widen or checkpoint.
    static HeadPublication PublishHead(Session session, string sha,
        List<(PullRequestFacts Pr, MergeVerdict Verdict)> judged, bool post, bool invalidated,
        string? listCut, Func<bool> evidenceChanged, string? targetUrl, bool recheck = false, Func<bool>? recorded = null)
    {
        var config = session.Config;
        var combined = MergeRule.Combine(judged);
        var drained = true;
        if (post && !Unchanged(config, judged[0].Pr, combined, targetUrl))
        {
            // Probe main before final PR revalidation, including when revalidation first enables success.
            var probed = false;
            do
            {
                if (combined.State == "success" && invalidated && !probed)
                {
                    if (evidenceChanged()) return new(judged, combined, false, true, 0, "main changed");
                    probed = true;
                }
                var reread = judged.Select(j => Reread(session, j.Pr)).ToList();
                drained &= reread.All(f => f.Verdict is not null && SameSha(f.Pr.HeadSha, sha));
                judged = Judged(reread, sha, listCut);
                if (judged.Count > 0) combined = MergeRule.Combine(judged);
            } while (judged.Count > 0 && combined.State == "success" && invalidated && !probed);
            if (judged.Count == 0) return new(judged, combined, false, false, 0, "head moved");
        }
        // A stack top's error is the stacks' alone (posted, but no problem of the run): only a head into the base can withhold the sweep's checkpoint.
        var problems = judged.Any(j => j.Verdict.State == "error" && !j.Pr.StackTop) ? 1 : 0;
        // Transient main errors retain an earlier non-success; earlier success becomes pending.
        var kept = false;
        if (combined.State == "error" && session.Main is { State: "error", Transient: true } && Previous(config, judged[0].Pr) is { } earlier)
        {
            if (earlier.State == "success") combined = combined with { State = "pending" };
            else kept = true;
        }
        // Success only on a generation recorded as main's current one (Chief ruling, Dec 14): otherwise pending, so an armer
        // that reads only success never arms on a stale or unrecorded generation.
        if (post && !kept && invalidated && combined.State == "success" && recorded is not null && !recorded())
            combined = combined with { State = "pending", Description = UnrecordedDescription };
        var unchanged = kept || Unchanged(config, judged[0].Pr, combined, targetUrl);
        // Barrier slice 3: a success never overwrites a hold without proving main hasn't moved since this run judged it.
        // A hold means main moved under some writer's judgement; if main has moved past this run's too, the hold is the newer
        // word, so judge again rather than post. If not, the hold is older and this success, judged on current main, replaces it.
        if (post && !unchanged && combined.State == "success"
            && judged.Any(j => Previous(config, j.Pr) is { State: "pending", Description: HoldDescription }) && evidenceChanged())
            return new(judged, combined, false, true, 0, "main changed: a newer hold stands");
        var action = !post ? "dry run, not posted" : kept ? "kept the earlier verdict: main's CI is unreadable for now"
            : unchanged ? "unchanged, not posted again" : "posted";
        if (post && !unchanged)
        {
            if (combined.State == "success" && !invalidated)
                action = "NOT posted: generation checkpoint not invalidated";
            else try
            {
                session.GitHub.PostStatus(session.Slug, sha, combined.State, MergeRule.StatusContext, combined.Description, targetUrl);
                // Writers of one head may now run beside each other (a sweep under the global lock, a scoped one under the
                // head's): read the pull requests again after a success, and post the newer verdict if it no longer holds.
                if (recheck && combined.State == "success")
                {
                    try
                    {
                        // Every open pull request now on this head, not only those judged: one opened since (a draft) counts too.
                        // Only this head: a stack's top on another head has its own publication, so it is not read here to be thrown away.
                        var (onHead, cut) = FetchOnHead(session, sha, null, tops: false);
                        var after = Judged(onHead.Select(pr => Reread(session, pr)).ToList(), sha, cut ?? listCut);
                        // A re-read cut short that found nothing proves nothing: the success can't stand on it.
                        if (after.Count == 0 && cut is not null)
                        {
                            var unproved = MergeRule.ListCut(sha, cut);
                            session.GitHub.PostStatus(session.Slug, sha, unproved.State, MergeRule.StatusContext, unproved.Description, targetUrl);
                            combined = unproved;
                            drained = false;
                            action = "posted, then revoked: the re-read was cut short";
                        }
                        else if (after.Count > 0 && MergeRule.Combine(after) is { State: not "success" } newer)
                        {
                            session.GitHub.PostStatus(session.Slug, sha, newer.State, MergeRule.StatusContext, newer.Description, targetUrl);
                            (judged, combined) = (after, newer);
                            action = "posted, then posted again after a re-read";
                        }
                    }
                    catch (Exception e) when (IsReadFailure(e))
                    {
                        // The re-read failed outright: a success it couldn't confirm mustn't stand, so hold the head instead.
                        var held = combined with { State = "pending", Description = "Couldn't re-read this head after posting; waiting for the next judgement" };
                        try { session.GitHub.PostStatus(session.Slug, sha, held.State, MergeRule.StatusContext, held.Description, targetUrl); }
                        catch (InvalidOperationException) { }
                        combined = held;
                        drained = false;
                        action = "posted, then held: the re-read failed (" + e.Message + ")";
                    }
                }
            }
            catch (OperationCanceledException e)
            {
                // Ambiguous POSTs are not acknowledgements. Stop this drain; never retry its cached verdict.
                return new(judged, combined, false, false, problems + 1,
                    "NOT acknowledged: publication cancelled: " + e.Message, Cancelled: true);
            }
            catch (InvalidOperationException e)
            {
                problems++;
                drained = false;
                action = "NOT posted: " + e.Message;
            }
        }
        return new(judged, combined, drained, false, problems, action);
    }
}
