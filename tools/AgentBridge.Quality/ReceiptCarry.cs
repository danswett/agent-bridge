using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace AgentBridge.Quality;

/// <summary>
/// Carries a stacked layer's receipts across a rebase (post-receipt --carry-from): when the layer's own
/// diff (old base..old head) has the same verbatim patch-id as its new one (new base..new head), the old
/// head's clean receipts are re-posted on the new head, marked as carried. Any change to the layer's
/// own diff needs fresh reads. Merge-rule and arm-check still read receipts on the exact head only.
/// </summary>
static class ReceiptCarry
{
    internal static readonly string[] Contexts = ["independent-review", "independent-review-2"];

    /// <summary>Runs git with arguments and optional standard input; returns its exit code and output.</summary>
    internal delegate (int Code, string Output) Git(IReadOnlyList<string> args, string? input = null);

    /// <summary>Null when the layer's own diff is unchanged; otherwise why nothing may be carried.</summary>
    internal static string? CheckDiff(Git git, string oldBase, string oldHead, string newBase, string newHead)
    {
        if (oldHead == newHead) return "the old and new heads are the same commit";
        if (git(["merge-base", "--is-ancestor", oldBase, oldHead]).Code != 0) return "the old base is not an ancestor of the old head";
        if (git(["merge-base", "--is-ancestor", newBase, newHead]).Code != 0) return "the new base is not an ancestor of the new head";
        var before = PatchId(git, oldBase, oldHead);
        var after = PatchId(git, newBase, newHead);
        if (before is null || after is null) return "a diff or patch-id could not be computed (are all four commits fetched?)";
        return before == after ? null : $"the layer's own diff changed (patch-id {before[..12]} became {after[..12]}); fresh reads needed";
    }

    static string? PatchId(Git git, string from, string to)
    {
        var diff = git(["-c", "diff.ignoreSubmodules=none", "-c", "diff.noprefix=false", "-c", "diff.relative=false", "diff", "--binary", "--full-index",
            "--no-renames", "--no-ext-diff", "--no-textconv", "--no-color", "--ignore-submodules=none", "--src-prefix=a/", "--dst-prefix=b/", from, to]);
        if (diff.Code != 0 || diff.Output.Length == 0) return null;
        var id = git(["patch-id", "--verbatim"], diff.Output);
        var token = id.Output.Split(' ', 2)[0].Trim();
        return id.Code == 0 && Regex.IsMatch(token, "\\A[0-9a-f]{40,64}\\z") ? token : null;
    }

    /// <summary>
    /// The receipts to re-post: for each context, the newest status from a poster on the old head. Null
    /// with a reason when any is not success, none exists, one links outside this PR, or the new head
    /// already has a poster's status in either context (a reader's verdict there is never overwritten).
    /// A structured receipt names the old head; that name is rebound to the new head (same length), so
    /// arm-check counts the carried receipt on the head it now stands on.
    /// </summary>
    internal static (List<(string Context, string Description, string Url)>? Posts, string? Refusal) Plan(
        JsonElement oldStatuses, JsonElement newStatuses, IReadOnlyCollection<string> posters, string repo, int pr, string oldHead, string newHead,
        Git? git = null)
    {
        IEnumerable<JsonElement> Receipts(JsonElement statuses, string context) => ReceiptsIn(statuses, context, posters);
        if (oldStatuses.GetArrayLength() >= 100 || newStatuses.GetArrayLength() >= 100) return (null, "too many statuses to read in one page");
        if (Contexts.Any(c => Receipts(newStatuses, c).Any())) return (null, "the new head already has a receipt");
        var suffix = $" (carried from {oldHead[..8]})";
        var url = new Regex("\\Ahttps://github\\.com/" + Regex.Escape(repo) + "/pull/" + pr + "#issuecomment-[0-9]+\\z", RegexOptions.CultureInvariant);
        var posts = new List<(string, string, string)>();
        foreach (var context in Contexts)
        {
            if (Receipts(oldStatuses, context).FirstOrDefault() is not { ValueKind: JsonValueKind.Object } latest) continue;
            var description = Regex.Replace(Regex.Replace(latest.GetProperty("description").GetString() ?? "",
                @"(?:\s*\(carried from [0-9a-f]{7,40}\))+\z", "", RegexOptions.CultureInvariant),
                "(?<![0-9a-f])" + Regex.Escape(oldHead) + "(?![0-9a-f])", newHead, RegexOptions.CultureInvariant);
            var target = latest.TryGetProperty("target_url", out var t) ? t.GetString() ?? "" : "";
            if (latest.GetProperty("state").GetString() != "success") return (null, $"{context} on the old head is not success");
            if (!url.IsMatch(target)) return (null, $"{context} on the old head does not link a comment on PR {pr}");
            if (Regex.Match(description, @"(?<![0-9a-f])(?:FULL |\.\.)([0-9a-f]{40})(?![0-9a-f])", RegexOptions.CultureInvariant) is { Success: true } read
                && read.Groups[1].Value != newHead)
                return (null, $"{context} on the old head reads another head");
            if (Regex.Match(description, @"(?<![0-9a-f])([0-9a-f]{40})\.\." + Regex.Escape(newHead), RegexOptions.CultureInvariant) is { Success: true } delta
                && (git is null || git(["merge-base", "--is-ancestor", delta.Groups[1].Value, newHead]).Code != 0))
                return (null, $"{context} on the old head is a delta from a commit the new head does not contain");
            posts.Add((context, (description.Length + suffix.Length > 140 ? description[..(140 - suffix.Length)] : description) + suffix, target));
        }
        return posts.Count == 0 ? (null, "the old head has no receipt to carry") : (posts, null);
    }

    static IEnumerable<JsonElement> ReceiptsIn(JsonElement statuses, string context, IReadOnlyCollection<string> posters)
    {
        static string Creator(JsonElement s) => s.TryGetProperty("creator", out var c) && c.ValueKind == JsonValueKind.Object
            && c.GetProperty("login").GetString() is { } login ? (login.EndsWith("[bot]", StringComparison.Ordinal) ? login[..^5] : login) : "";
        return statuses.EnumerateArray()
            .Where(s => s.GetProperty("context").GetString() == context && posters.Contains(Creator(s), StringComparer.OrdinalIgnoreCase))
            .OrderByDescending(s => s.GetProperty("created_at").GetDateTimeOffset());
    }

    /// <summary>
    /// Null when the old base is what the old head's receipts were read against: a parent layer's head whose
    /// newest poster receipt is success in every context, or the trunk fork point (merge-base of the old head
    /// and the new base). Otherwise why nothing may be carried.
    /// </summary>
    internal static string? CheckOldBase(Git git, JsonElement oldBaseStatuses, IReadOnlyCollection<string> posters,
        string oldBase, string oldHead, string newBase)
    {
        if (oldBaseStatuses.GetArrayLength() >= 100) return "too many statuses on the old base to read in one page";
        if (Contexts.All(c => ReceiptsIn(oldBaseStatuses, c, posters).FirstOrDefault() is { ValueKind: JsonValueKind.Object } s
            && s.GetProperty("state").GetString() == "success")) return null;
        var fork = git(["merge-base", oldHead, newBase]);
        return fork.Code == 0 && fork.Output.Trim() == oldBase ? null
            : "the old base is neither a reviewed parent head nor the fork point of the old head and the new base";
    }

    /// <summary>Independent-review posters from the fetched origin/main merge rule, never the working tree.</summary>
    internal static IReadOnlyCollection<string> Posters(Git git)
    {
        var rule = git(["show", "refs/remotes/origin/main:quality/merge-rule.yml"]);
        if (rule.Code != 0) throw new IOException("could not read quality/merge-rule.yml from origin/main; fetch origin first");
        return MergeRuleConfig.Parse(rule.Output).IndependentReview.Posters;
    }

    /// <summary>Byte-preserving (Latin-1) I/O; a git that runs past 60 seconds is killed and reported as failed.</summary>
    internal static Git Runner(string directory) => (args, input) =>
    {
        var start = new ProcessStartInfo("git")
        {
            RedirectStandardOutput = true, RedirectStandardError = true, RedirectStandardInput = input is not null, UseShellExecute = false,
            StandardOutputEncoding = Encoding.Latin1, StandardInputEncoding = input is not null ? Encoding.Latin1 : null
        };
        start.ArgumentList.Add("-C"); start.ArgumentList.Add(directory);
        foreach (var arg in args) start.ArgumentList.Add(arg);
        using var process = Process.Start(start) ?? throw new InvalidOperationException("git did not start.");
        var error = process.StandardError.ReadToEndAsync();
        var text = process.StandardOutput.ReadToEndAsync();
        if (input is not null) { process.StandardInput.Write(input); process.StandardInput.Close(); }
        if (!process.WaitForExit(TimeSpan.FromSeconds(60)))
        {
            process.Kill(entireProcessTree: true);
            process.WaitForExit();
            return (-1, "");
        }
        _ = error.GetAwaiter().GetResult();
        return (process.ExitCode, text.GetAwaiter().GetResult());
    };
}
