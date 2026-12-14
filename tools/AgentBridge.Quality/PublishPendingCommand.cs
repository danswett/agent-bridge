using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace AgentBridge.Quality;

static class PublishPendingCommand
{
    const string Usage = "  publish-pending --repository OWNER/REPO [--workflow ci.yml] [--version-prefix 0.1.] [--wait-minutes 0]\n";
    // The longest a run woken by CI may stay to see the 15-minute window open (the spacing itself, plus a minute).
    const int MaxWaitMinutes = 16;
    [QualityCommand("publish-pending", Usage)]
    static int Dispatch(IReadOnlyList<string> args, TextWriter output) =>
        Run(args, output, Execute, () => DateTimeOffset.Now, Thread.Sleep);

    internal static int Run(IReadOnlyList<string> args, TextWriter output,
        Func<IReadOnlyList<string>, (int Exit, string Output)> execute, DateTimeOffset now) =>
        Run(args, output, execute, () => now, _ => { });

    // With --wait-minutes N, a deferred publish whose window opens within N minutes of the start is waited for and checked once
    // more, so a run woken by main's CI publishes as soon as the spacing allows rather than at the next scheduled check, which
    // GitHub may delay by hours.
    internal static int Run(IReadOnlyList<string> args, TextWriter output,
        Func<IReadOnlyList<string>, (int Exit, string Output)> execute, Func<DateTimeOffset> clock, Action<TimeSpan> sleep)
    {
        if (args.Count == 1 && args[0] is "--help" or "-h") { output.WriteLine(Usage); return 0; }
        try
        {
            var options = new Dictionary<string, string>(StringComparer.Ordinal);
            for (var i = 0; i < args.Count; i++)
                if (args[i] is not ("--repository" or "--workflow" or "--version-prefix" or "--wait-minutes") ||
                    i + 1 == args.Count || !options.TryAdd(args[i], args[++i]))
                    throw new ArgumentException(Usage.Trim());
            if (!options.TryGetValue("--repository", out var repository) || string.IsNullOrWhiteSpace(repository))
                throw new ArgumentException(Usage.Trim());
            var budget = TimeSpan.Zero;
            if (options.TryGetValue("--wait-minutes", out var minutes))
            {
                if (!int.TryParse(minutes, NumberStyles.None, CultureInfo.InvariantCulture, out var count) || count > MaxWaitMinutes)
                    throw new ArgumentException($"--wait-minutes takes 0 to {MaxWaitMinutes}");
                budget = TimeSpan.FromMinutes(count);
            }
            var workflow = options.GetValueOrDefault("--workflow", "ci.yml");
            var prefix = options.GetValueOrDefault("--version-prefix", "0.1.");
            var start = clock();
            var message = Pending(repository, workflow, prefix, execute, start, out var opens);
            while (opens is { } wait && clock() - start + wait <= budget)
            {
                output.WriteLine(message);
                sleep(wait);
                message = Pending(repository, workflow, prefix, execute, clock(), out opens);
            }
            output.WriteLine(message);
        }
        catch (Exception e) when (e is ArgumentException or FormatException or InvalidOperationException
            or JsonException or OverflowException or KeyNotFoundException or IOException or System.ComponentModel.Win32Exception)
        {
            output.WriteLine($"::warning::nothing re-run this time: {e.Message}; the next check tries again");
        }
        return 0;
    }

    static string Pending(string repository, string workflow, string prefix,
        Func<IReadOnlyList<string>, (int Exit, string Output)> execute, DateTimeOffset now, out TimeSpan? opens)
    {
        opens = null;
        string Call(string[] args, string? failure = null)
        {
            var result = execute(args);
            if (result.Exit != 0)
                throw new InvalidOperationException(failure ?? $"gh {args[0]} {args[1]} failed ({result.Exit})");
            return result.Output;
        }
        JsonElement[] Read(string path, string query, bool paginate = false) =>
            Call(paginate ? ["api", path, "--paginate", "--jq", query] : ["api", path, "--jq", query])
                .Split('\n', StringSplitOptions.RemoveEmptyEntries).Where(line => !string.IsNullOrWhiteSpace(line))
                .Select(line => JsonSerializer.Deserialize<JsonElement>(line)).ToArray();
        var root = $"repos/{repository}";
        var runs = Read($"{root}/actions/workflows/{workflow}/runs?branch=main&event=push&per_page=30",
            ".workflow_runs[] | {id, run_number, run_attempt, head_sha, status, conclusion, created_at}");
        JsonElement? green = null;
        JsonElement publish = default;
        foreach (var run in runs.Where(r => Equal(Text(r, "status"), "completed")).OrderByDescending(r => Number(r, "run_number")).Take(5))
        {
            var jobs = Read($"{root}/actions/runs/{Number(run, "id")}/jobs?filter=latest&per_page=100", ".jobs[] | {id, name, conclusion}");
            var gates = jobs.Where(j => Text(j, "name") == "quality-gate" && Equal(Text(j, "conclusion"), "success")).ToArray();
            var publishes = jobs.Where(j => Text(j, "name") == "publish" && Equal(Text(j, "conclusion"), "success")).ToArray();
            if (gates.Length == 1 && publishes.Length == 1) { green = run; publish = publishes[0]; break; }
        }
        if (green is not { } selected) return "no finished run of main's newest 5 built, checked and handed its app to publish";
        var number = Number(selected, "run_number");
        foreach (var run in runs)
            if (Number(run, "run_number") > number && !Equal(Text(run, "status"), "completed") &&
                now - DateTimeOffset.Parse(Text(run, "created_at"), CultureInfo.InvariantCulture) < TimeSpan.FromHours(3))
                return $"run {Number(run, "run_number")} is still going and may publish first";
        var version = prefix + number.ToString(CultureInfo.InvariantCulture);
        var semver = Regex.Match(version, @"\A(0|[1-9]\d*)\.(0|[1-9]\d*)\.(0|[1-9]\d*)(?:-([0-9A-Za-z-]+(?:\.[0-9A-Za-z-]+)*))?(?:\+[0-9A-Za-z-]+(?:\.[0-9A-Za-z-]+)*)?\z");
        if (!semver.Success || semver.Groups[4].Value.Split('.').Any(part => part.Length > 1 && part[0] == '0' && part.All(char.IsAsciiDigit)))
            throw new FormatException($"Invalid semantic version: {version}");
        var core = new Version(int.Parse(semver.Groups[1].Value, CultureInfo.InvariantCulture),
            int.Parse(semver.Groups[2].Value, CultureInfo.InvariantCulture), int.Parse(semver.Groups[3].Value, CultureInfo.InvariantCulture));
        var tagged = Call(["api", $"{root}/git/matching-refs/tags/v{version}", "--jq", ".[].ref"], $"couldn't read v{version}'s tag");
        if (tagged.Split('\n').Any(tag => Equal(tag.TrimEnd('\r'), $"refs/tags/v{version}")))
            return $"v{version} is tagged already; nothing to re-run";
        var attempts = Number(selected, "run_attempt");
        if (attempts >= 5) return $"::warning::run {number} was run {attempts} times; not re-running its publish again (v{version} stays unpublished until a later run, or Quality, publishes)";
        var releases = Read($"{root}/releases?per_page=100", ".[] | {id, tag_name, draft, prerelease, published_at}", true);
        var released = releases.Where(r => !r.GetProperty("draft").GetBoolean() && Regex.IsMatch(Text(r, "tag_name"), @"\Av(\d+\.\d+\.\d+)\z", RegexOptions.IgnoreCase))
            .Select(r => Version.Parse(Text(r, "tag_name")[1..])).OrderDescending().ToArray();
        if (released.Length > 0 && released[0] >= core)
            return $"v{version}, main's newest green run's, is released or behind v{released[0]}";
        if (released.Length > 0)
        {
            var tag = released[0];
            var reference = Call(["api", $"{root}/git/ref/tags/v{tag}", "--jq", ".object.type, .object.sha"], $"couldn't read v{tag}'s commit")
                .Split('\n', StringSplitOptions.RemoveEmptyEntries).Select(line => line.TrimEnd('\r')).ToArray();
            if (reference.Length != 2 || reference[0] != "commit" || !Regex.IsMatch(reference[1], @"\A[0-9a-f]{40}\z"))
                throw new InvalidOperationException($"couldn't read v{tag}'s commit");
            var sha = Text(selected, "head_sha");
            var ancestry = Call(["api", $"{root}/compare/{reference[1]}...{sha}", "--jq", ".status"], $"couldn't compare {sha} with v{tag}'s commit").TrimEnd('\r', '\n');
            if (ancestry != "ahead") return $"{sha} doesn't follow v{tag}'s commit ({ancestry})";
        }
        (string Tag, DateTimeOffset At)? newest = null;
        foreach (var release in releases.Where(r => !r.GetProperty("draft").GetBoolean()))
        {
            var tag = Text(release, "tag_name");
            var timestamp = Text(release, "published_at");
            if (!DateTimeOffset.TryParse(timestamp, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var at))
                throw new InvalidOperationException($"couldn't read {tag}'s publication time ('{timestamp}')");
            if (at > now) throw new InvalidOperationException($"{tag}'s publication time {at:o} is in the future");
            if (newest is null || at > newest.Value.At) newest = (tag, at);
        }
        if (newest is { } latest && now - latest.At < TimeSpan.FromMinutes(15))
        {
            // A few seconds past the window, so the next check is never still inside it.
            opens = TimeSpan.FromMinutes(15) - (now - latest.At) + TimeSpan.FromSeconds(5);
            return $"v{version} waits: {latest.Tag} was published {(now - latest.At).TotalMinutes:N1} minutes ago";
        }
        Call(["api", "-X", "POST", $"{root}/actions/jobs/{Number(publish, "id")}/rerun"], $"re-running run {number}'s publish job failed");
        return $"re-ran run {number}'s publish job for v{version}";
    }

    static bool Equal(string a, string b) => string.Equals(a, b, StringComparison.OrdinalIgnoreCase);
    static string Text(JsonElement item, string name) => item.GetProperty(name).GetString() ?? "";
    static long Number(JsonElement item, string name) => item.GetProperty(name).GetInt64();
    static (int, string) Execute(IReadOnlyList<string> args)
    {
        // Inherit exactly the workflow's GH_TOKEN; never select the merge-rule posting identity.
        var start = new ProcessStartInfo("gh") { UseShellExecute = false, RedirectStandardOutput = true };
        foreach (var arg in args) start.ArgumentList.Add(arg);
        using var process = Process.Start(start) ?? throw new InvalidOperationException("Couldn't start gh.");
        var stdout = process.StandardOutput.ReadToEnd();
        process.WaitForExit();
        return (process.ExitCode, stdout);
    }
}
