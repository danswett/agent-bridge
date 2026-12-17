using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace AgentBridge.Quality;

static partial class MergeRuleCommand
{
    internal const string SweepContext = "merge-rule-sweep";
    sealed record SweepMarker(string Main, string Heads, string State, DateTimeOffset? At);
    static readonly Regex MarkerText = new(@"\Amain=(?<main>[0-9a-f]{16}) heads=(?<heads>[0-9a-f]{16})\z", RegexOptions.CultureInvariant);

    static SweepMarker? ReadSweepMarker(Session session, string head, TextWriter output, out bool readable)
    {
        readable = true;
        try
        {
            using var statuses = session.Rest($"repos/{session.Slug}/commits/{head}/statuses?per_page=100");
            foreach (var status in statuses.RootElement.EnumerateArray())
            {
                if (status.GetProperty("context").GetString() != SweepContext
                    || Login(status.GetProperty("creator")) != session.Config.StatusPoster) continue;
                var state = status.GetProperty("state").GetString() ?? "";
                if (state != "success") return new("", "", state, null);
                var match = MarkerText.Match(status.GetProperty("description").GetString() ?? "");
                if (!match.Success) throw new FormatException("malformed sweep marker");
                var at = status.TryGetProperty("created_at", out var created)
                    && DateTimeOffset.TryParse(created.GetString(), CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var parsed)
                    ? parsed : (DateTimeOffset?)null;
                return new(match.Groups["main"].Value, match.Groups["heads"].Value, state, at);
            }
            if (statuses.RootElement.GetArrayLength() >= 100) throw new FormatException("marker absence is unconfirmed");
            return null;
        }
        catch (Exception e) when (IsReadFailure(e))
        {
            readable = false;
            output.WriteLine($"::warning::merge-rule: sweep marker unreadable ({e.Message}); judging conservatively.");
            return null;
        }
    }

    static string? ReadHeadsFingerprint(Session session, TextWriter output)
    {
        try
        {
            // The train switch joins the fingerprint only when on, so markers written while it was unset stay valid.
            var rows = new List<string> { session.ReleaseTrain ? JsonSerializer.Serialize(new { session.CodexWaiver, session.Arm64Waiver, session.ReleaseTrain })
                : JsonSerializer.Serialize(new { session.CodexWaiver, session.Arm64Waiver }) };
            var heads = new Dictionary<string, string[]>(StringComparer.OrdinalIgnoreCase);
            for (var page = 1; ; page++)
            {
                using var list = session.Rest($"repos/{session.Slug}/pulls?state=open&base={Uri.EscapeDataString(session.Config.Base)}&per_page=100&page={page}");
                var items = list.RootElement.EnumerateArray().ToList();
                foreach (var pr in items)
                {
                    var head = pr.GetProperty("head").GetProperty("sha").GetString();
                    if (!IsCommitSha(head)) throw new FormatException("invalid open PR head");
                    if (!heads.TryGetValue(head!, out var current))
                    {
                        using var statuses = session.Rest($"repos/{session.Slug}/commits/{head}/statuses?per_page=100");
                        if (statuses.RootElement.GetArrayLength() >= 100)
                            throw new FormatException("status fingerprint may be truncated");
                        var seen = new HashSet<(string?, string?)>();
                        current = statuses.RootElement.EnumerateArray()
                            .Where(s => s.GetProperty("context").GetString() is not (MergeRule.StatusContext or SweepContext or "merge-rule-generation"))
                            .Where(s => seen.Add((s.GetProperty("context").GetString(), Login(s.GetProperty("creator")))))
                            .Select(s => JsonSerializer.Serialize(new { Id = s.GetProperty("id").GetInt64(), Context = s.GetProperty("context").GetString(),
                                State = s.GetProperty("state").GetString(), Description = s.GetProperty("description").GetString(),
                                Creator = Login(s.GetProperty("creator")) }))
                            .Order(StringComparer.Ordinal).ToArray();
                        heads.Add(head!, current);
                    }
                    rows.Add(JsonSerializer.Serialize(new { Number = pr.GetProperty("number").GetInt32(), Head = head,
                        Draft = pr.GetProperty("draft").GetBoolean(),
                        Labels = pr.GetProperty("labels").EnumerateArray().Select(l => l.GetProperty("name").GetString()).Order(StringComparer.Ordinal),
                        Updated = pr.GetProperty("updated_at").GetString(), Statuses = current }));
                }
                if (items.Count < 100) break;
                if (page >= 10) throw new FormatException("open PR fingerprint exceeds its bounded page limit");
            }
            return Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(string.Join("\n", rows.Order(StringComparer.Ordinal)))))[..16];
        }
        catch (Exception e) when (IsReadFailure(e))
        {
            output.WriteLine($"::warning::merge-rule: open PR fingerprint unreadable ({e.Message}); judging conservatively.");
            return null;
        }
    }

    static bool PostSweepMarker(Session session, string head, string main, string heads, string state, TextWriter output, string? targetUrl)
    {
        try
        {
            var history = ReadCheckpointHistory(session, head, SweepContext);
            if (RetainPendingCheckpoint(history, state, SweepContext, output)) return true;
            session.GitHub.PostStatus(session.Slug, head, state, SweepContext, $"main={main} heads={heads}", targetUrl);
            RecordCheckpoint(session, head, SweepContext, state, $"main={main} heads={heads}");
            return true;
        }
        catch (Exception e) when (IsReadFailure(e))
        {
            output.WriteLine($"::warning::merge-rule: sweep marker not posted ({e.Message}); the next run judges conservatively.");
            return false;
        }
    }
}
