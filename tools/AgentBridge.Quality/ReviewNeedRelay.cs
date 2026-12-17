using System.ComponentModel;
using System.Diagnostics;
using System.Text.Json;

namespace AgentBridge.Quality;

/// <summary>
/// Slice 1b: the relay's durable review records (docs/design/review-records.md) as review-need's record source, read through
/// this session's own host with <c>agent-bridge-host review read</c>. The relay names the Claude family <c>claude</c>; a required
/// family other than gpt (sonnet, opus) is read from it and counts only when the record's model is of that family.
/// </summary>
static partial class ReviewNeed
{
    internal sealed record RelayAnswer(JsonElement? Records, string? Error);

    internal interface IRelay
    {
        RelayAnswer Read(string repo, int pr, string head);
    }

    internal static readonly TimeSpan HostWait = TimeSpan.FromSeconds(60);

    /// <summary>One answer per required family from the relay's records at this exact head (it knows no other heads, so never stale).</summary>
    internal static IReadOnlyList<FamilyNeed> EvaluateRelay(string repo, int pr, string head, IReadOnlyList<string> families, JsonElement records)
    {
        var result = new List<FamilyNeed>();
        foreach (var family in families)
        {
            var key = $"{repo}#{pr}@{head}/{family}";
            // The relay records only gpt and claude; any other required family has no relay record (needed, so auto reads the folder).
            var relayFamily = family == "gpt" ? "gpt" : family is "claude" or "sonnet" or "opus" or "haiku" ? "claude" : null;
            var mine = records.EnumerateArray().Where(r => relayFamily is not null && Text(r, "family") == relayFamily).ToList();
            if (mine.Count > 1) { result.Add(new(family, State.Invalid, key, "relay", [], $"the relay answered {mine.Count} {relayFamily} records")); continue; }
            if (mine.Count == 0) { result.Add(new(family, State.Needed, key, null, [], null)); continue; }
            var r = mine[0];
            var record = $"relay:{Text(r, "readerSession") ?? "?"}";
            switch (Text(r, "state"))
            {
                case "claimed": result.Add(new(family, State.Claimed, key, record, [], null)); break;
                case "needed": result.Add(new(family, State.Needed, key, null, [], null)); break;
                case "final" when Text(r, "model") is not { } model || (family == "claude" ? !model.StartsWith("claude-", StringComparison.Ordinal) : FamilyOf(model) != family):
                    result.Add(new(family, State.Invalid, key, record, [], $"its model {Text(r, "model") ?? "(none)"} is not of the {family} family"));
                    break;
                case "final" when Text(r, "verdict") is "CLEAN" or "NOT CLEAN":
                    result.Add(new(family, Text(r, "verdict") == "CLEAN" ? State.Clean : State.NotClean, key, record, [], null));
                    break;
                default: result.Add(new(family, State.Invalid, key, record, [], $"the relay's record is '{Text(r, "state")}' with verdict '{Text(r, "verdict")}'")); break;
            }
        }
        return result;
    }

    /// <summary>Until cutover: the relay's answer for a family, unless it is only "needed", when the verdict folder's answer stands.</summary>
    internal static IReadOnlyList<(FamilyNeed Need, string Source)> Combine(IReadOnlyList<FamilyNeed> relay, IReadOnlyList<FamilyNeed> files) =>
        [.. relay.Zip(files, (r, f) => r.State == State.Needed ? (f, "files") : (r, "relay"))];

    static string? Text(JsonElement e, string name) => e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

    /// <summary>The local host's <c>review read</c>: one JSON line with head and records, or only an error code.</summary>
    sealed class HostRelay(string host) : IRelay
    {
        public RelayAnswer Read(string repo, int pr, string head)
        {
            var start = new ProcessStartInfo(host) { UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true };
            foreach (var arg in new[] { "review", "read", "--repo", repo, "--pr", pr.ToString(System.Globalization.CultureInfo.InvariantCulture), "--head", head })
                start.ArgumentList.Add(arg);
            try
            {
                using var process = Process.Start(start) ?? throw new IOException("did not start");
                var output = process.StandardOutput.ReadToEndAsync();
                var error = process.StandardError.ReadToEndAsync();
                // One deadline for the exit and both streams: a child that inherits them could keep them open after the host exits.
                var deadline = Stopwatch.StartNew();
                var exited = process.WaitForExit(HostWait);
                var left = HostWait - deadline.Elapsed;
                if (!exited || !Task.WhenAll(output, error).Wait(left > TimeSpan.Zero ? left : TimeSpan.Zero))
                {
                    if (!exited) { process.Kill(entireProcessTree: true); }
                    return new(null, $"the host did not answer within {HostWait.TotalSeconds:0} s");
                }
                var line = output.Result.Split('\n').Select(l => l.Trim()).LastOrDefault(l => l.Length > 0);
                if (line is null) { return new(null, $"the host exited {process.ExitCode} with no answer"); }
                using var answer = JsonDocument.Parse(line);
                var root = answer.RootElement;
                if (Text(root, "error") is { } code) { return new(null, code); }
                return process.ExitCode == 0 && Text(root, "head") == head && root.TryGetProperty("records", out var records) && records.ValueKind == JsonValueKind.Array
                    ? new(records.Clone(), null) : new(null, $"the host exited {process.ExitCode} without records for this head");
            }
            catch (Exception e) when (e is Win32Exception or IOException or JsonException or InvalidOperationException) { return new(null, $"the host could not be read ({e.Message})"); }
        }
    }
}
