using System.Diagnostics;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace AgentBridge.Quality;

static class HaContractCommands
{
    const string CompareUsage = """
          ha-contract-compare --recorded DIR --upstream COMMIT --out-dir DIR [--fixtures DIR]
              [--export-exit CODE --export-log FILE]
              Compare eight already-recorded HA JSON artifacts; never records a Source checkout.
              Writes pinned/upstream copies, upstream.txt, summary.md and contract.diff on drift.
              Exit 0 unchanged, 1 changed or refused, 2 exporter failed. Recording remains separate.
        """;
    const string PublishUsage = """
          ha-contract-publish --code 0|1|2 --out-dir DIR --repository OWNER/REPO [--run-url URL] [--dry-run]
              Create/update/close the exact-title parity issue using recorded drift artifacts.
              Dry-run still lists issues but never writes GitHub. Refusals exit 1; success exits 0.
        """;
    internal static readonly string[] Names = ["ha-contract.json", "ha-decisions.json", "ha-replies.json", "ha-stops.json",
        "ha-launch.json", "ha-notify.json", "ha-update.json", "ha-upkeep.json"];
    internal const string Title = "HA contract drift: agent-ha-bridge main no longer matches the connector's fixtures";
    static Dictionary<string, string> Options(IReadOnlyList<string> args, params string[] allowed)
    {
        var result = new Dictionary<string, string>(StringComparer.Ordinal);
        for (var i = 0; i < args.Count; i++)
        {
            var name = args[i];
            if (!allowed.Contains(name) || result.ContainsKey(name))
                throw new ArgumentException("Invalid or duplicate option " + name);
            if (name == "--dry-run") { result.Add(name, ""); continue; }
            if (++i == args.Count || args[i].StartsWith("--", StringComparison.Ordinal) || string.IsNullOrWhiteSpace(args[i]))
                throw new ArgumentException("Missing value for " + name);
            result.Add(name, args[i]);
        }
        return result;
    }
    static string Need(Dictionary<string, string> options, string name) =>
        options.GetValueOrDefault(name) ?? throw new ArgumentException("Missing " + name);
    static bool Commit(string value) => Regex.IsMatch(value, @"\A[0-9a-f]{40}\z");
    static void Write(string directory, string name, string text) => File.WriteAllText(Path.Combine(directory, name), text + Environment.NewLine);
    static string FinalDirectory(DirectoryInfo path) => path.LinkTarget is not null ?
        FinalDirectory((DirectoryInfo)path.ResolveLinkTarget(true)!) :
        path.Parent is null ? path.FullName : Path.Combine(FinalDirectory(path.Parent), path.Name);
    static void CheckOutputs(string destination, string fixtures)
    {
        var fixtureRoot = FinalDirectory(new DirectoryInfo(Path.GetFullPath(fixtures)));
        foreach (var target in new[] { "pinned", "upstream", "upstream.txt", "summary.md", "contract.diff" }
            .Concat(Names.SelectMany(name => new[] { Path.Combine("pinned", name), Path.Combine("upstream", name) })))
        {
            var relative = Path.GetRelativePath(fixtureRoot, Path.Combine(destination, target));
            if (relative == "." || (relative != ".." && !relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal) && !Path.IsPathRooted(relative)))
                throw new ArgumentException("Comparison outputs must not overwrite input fixtures.");
            for (string? path = Path.Combine(destination, target); path is not null; path = Path.GetDirectoryName(path))
            {
                var info = new FileInfo(path);
                if (info.LinkTarget is not null || ((File.Exists(path) || Directory.Exists(path)) && (info.Attributes & FileAttributes.ReparsePoint) != 0))
                    throw new ArgumentException("Comparison outputs must not use linked paths.");
            }
        }
    }

    [QualityCommand("ha-contract-compare", CompareUsage)]
    static int DispatchCompare(IReadOnlyList<string> args, TextWriter output) => Compare(args, output);

    internal static int Compare(IReadOnlyList<string> args, TextWriter output,
        Func<string, (int Exit, string Out, string Err)>? diff = null)
    {
        if (args is ["--help"] or ["-h"]) { output.WriteLine(CompareUsage); return 0; }
        try
        {
            var options = Options(args, "--recorded", "--upstream", "--out-dir", "--fixtures", "--export-exit", "--export-log");
            var recorded = Need(options, "--recorded");
            var upstream = Need(options, "--upstream").Trim();
            if (!Commit(upstream)) throw new ArgumentException("upstream must be a commit id");
            if (!int.TryParse(options.GetValueOrDefault("--export-exit", "0"),
                System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var exported))
                throw new ArgumentException("export-exit must be a nonnegative exit code");
            var destination = Path.GetFullPath(Need(options, "--out-dir"));
            var fixtures = options.GetValueOrDefault("--fixtures") ??
                Path.Combine(ChangedFiles.RepoRoot(Directory.GetCurrentDirectory()), "tests", "AgentBridge.HomeAssistant.Tests", "Fixtures");
            if (new[] { recorded, fixtures }.Any(source => new[] { "pinned", "upstream" }.Any(target =>
                string.Equals(Path.TrimEndingDirectorySeparator(Path.GetFullPath(source)), Path.Combine(destination, target),
                    OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal))))
                throw new ArgumentException("Comparison outputs must not overwrite input directories.");
            if (exported != 0)
            {
                var log = new FileInfo(Path.GetFullPath(Need(options, "--export-log")));
                if (log.LinkTarget is not null) log = (FileInfo)log.ResolveLinkTarget(true)!;
                var logPath = Path.Combine(FinalDirectory(log.Directory!), log.Name);
                if (new[] { "upstream.txt", "summary.md", "contract.diff" }.Any(target =>
                    string.Equals(logPath, Path.Combine(destination, target),
                        OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal)))
                    throw new ArgumentException("export-log must not alias comparison outputs.");
            }
            foreach (var source in new[] { fixtures, recorded }) CheckOutputs(destination, source);
            foreach (var directory in new[] { "pinned", "upstream" })
            {
                var path = Path.Combine(destination, directory);
                Directory.CreateDirectory(path);
                if (Directory.EnumerateFileSystemEntries(path).Any(p => !File.Exists(p) || !Names.Contains(Path.GetFileName(p))))
                    throw new InvalidDataException("Comparison directories must contain only the eight fixture files.");
            }
            foreach (var stale in new[] { "summary.md", "contract.diff" }) File.Delete(Path.Combine(destination, stale));
            var pinned = Names.Select(name => File.ReadAllText(Path.Combine(fixtures, name))).ToArray();
            var pinnedCommit = Regex.Match(pinned[0], "\"commit\":\\s*\"([0-9a-f]{40})\"", RegexOptions.IgnoreCase).Groups[1].Value;
            var summary = $"agent-ha-bridge `{upstream}` against the fixtures pinned at `{pinnedCommit}`.\n\n";
            // Unlink the output name so writing it cannot truncate a hard-linked export log.
            File.Delete(Path.Combine(destination, "upstream.txt"));
            File.WriteAllText(Path.Combine(destination, "upstream.txt"), upstream);
            if (exported != 0)
            {
                var tail = string.Join("\n", File.ReadAllLines(Need(options, "--export-log")).TakeLast(40));
                summary += $"**The exporter could not record the contract** (exit {exported}): a function it ports was probably renamed, removed or changed shape. Its output ends:\n\n```\n{tail}\n```";
                Write(destination, "summary.md", summary); output.WriteLine(summary); return 2;
            }
            var current = Names.Select(name => File.ReadAllText(Path.Combine(recorded, name))).ToArray();
            static string Comparable(string text) => Regex.Replace(Regex.Replace(text.Replace("\r\n", "\n", StringComparison.Ordinal),
                "\"commit\":\\s*\"[0-9a-f]{40}\"", "\"commit\": \"<commit>\"", RegexOptions.IgnoreCase),
                "\"dirty\":\\s*(true|false)", "\"dirty\": \"<dirty>\"", RegexOptions.IgnoreCase);
            var changed = new List<string>();
            for (var i = 0; i < Names.Length; i++)
            {
                var before = Comparable(pinned[i]); var after = Comparable(current[i]);
                File.WriteAllText(Path.Combine(destination, "pinned", Names[i]), before);
                File.WriteAllText(Path.Combine(destination, "upstream", Names[i]), after);
                if (before != after) changed.Add(Names[i]);
            }
            if (changed.Count == 0) { summary += "The contract is unchanged."; Write(destination, "summary.md", summary); output.WriteLine(summary); return 0; }
            var result = (diff ?? Diff)(destination);
            if (result.Exit != 1) throw new InvalidOperationException($"git diff failed ({result.Exit}): {result.Err.Trim()}");
            var patch = result.Out.Replace("\r\n", "\n", StringComparison.Ordinal);
            if (patch.EndsWith('\n')) patch = patch[..^1];
            Write(destination, "contract.diff", patch);
            summary += $"**The contract changed** in {changed.Count} fixture(s): " + string.Join(", ", changed.Select(n => $"`{n}`")) +
                ".\n\nRe-pin as docs/ha-connector.md (\"Keeping up with agent-ha-bridge\") describes: regenerate the fixtures from this commit, implement what moved, and land it as its own PR.";
            Write(destination, "summary.md", summary); output.WriteLine(summary); output.WriteLine(patch);
            return 1;
        }
        catch (Exception e) when (e is ArgumentException or IOException or InvalidDataException or UnauthorizedAccessException or InvalidOperationException or System.ComponentModel.Win32Exception)
        { output.WriteLine("ha-contract-compare: " + e.Message); return 1; }
    }

    static (int Exit, string Out, string Err) Diff(string directory)
    {
        var start = new ProcessStartInfo("git") { WorkingDirectory = directory, UseShellExecute = false,
            RedirectStandardOutput = true, RedirectStandardError = true, StandardOutputEncoding = System.Text.Encoding.UTF8 };
        foreach (var arg in new[] { "-c", "core.autocrlf=false", "-c", "core.safecrlf=false", "--no-pager", "diff",
            "--no-index", "--no-color", "--stat=120", "--patch", "--", "pinned", "upstream" }) start.ArgumentList.Add(arg);
        start.Environment["GIT_NO_LAZY_FETCH"] = "1";
        using var process = Process.Start(start) ?? throw new InvalidOperationException("git did not start");
        var errors = process.StandardError.ReadToEndAsync(); var text = process.StandardOutput.ReadToEnd();
        process.WaitForExit(); return (process.ExitCode, text, errors.Result);
    }

    [QualityCommand("ha-contract-publish", PublishUsage)]
    static int DispatchPublish(IReadOnlyList<string> args, TextWriter output) => Publish(args, output);

    internal static int Publish(IReadOnlyList<string> args, TextWriter output,
        Func<IReadOnlyList<string>, (int Exit, string Out, string Err)>? execute = null)
    {
        if (args is ["--help"] or ["-h"]) { output.WriteLine(PublishUsage); return 0; }
        try
        {
            var options = Options(args, "--code", "--out-dir", "--repository", "--run-url", "--dry-run");
            var code = Need(options, "--code");
            if (code is not ("0" or "1" or "2")) throw new ArgumentException("code must be 0, 1 or 2");
            var directory = Need(options, "--out-dir"); var repository = Need(options, "--repository");
            var run = options.GetValueOrDefault("--run-url", ""); var dry = options.ContainsKey("--dry-run");
            var upstream = File.ReadAllText(Path.Combine(directory, "upstream.txt")).Trim();
            if (!Commit(upstream)) throw new InvalidDataException("upstream.txt does not hold a commit id");
            var summary = File.ReadAllText(Path.Combine(directory, "summary.md"));
            if (summary.Length > 8000) summary = summary[..8000] + "\n\n(cut; the whole of it is in the run's artifact)";
            var marker = $"<!-- ha-contract-drift upstream: {upstream} -->";
            string Gh(bool write, params string[] arguments)
            {
                if (write && dry) { output.WriteLine("would run: gh " + string.Join(" ", arguments)); return ""; }
                var result = execute is null ? GhCli.RunProcess(arguments, null) : execute(arguments);
                if (result.Exit != 0) throw new InvalidOperationException(write ?
                    $"gh {arguments[0]} {arguments[1]} failed ({result.Exit})" : "gh issue list failed");
                return result.Out.TrimEnd('\r', '\n');
            }
            using var issues = JsonDocument.Parse(Gh(false, "issue", "list", "--repo", repository, "--label", "parity",
                "--state", "open", "--limit", "100", "--json", "number,title,body"));
            var existing = issues.RootElement.EnumerateArray().FirstOrDefault(i => i.GetProperty("title").GetString() == Title);
            var number = existing.ValueKind == JsonValueKind.Undefined ? null : existing.GetProperty("number").GetInt64().ToString(System.Globalization.CultureInfo.InvariantCulture);
            var suffix = run.Length == 0 ? "" : $" ({run})";
            if (code == "0")
            {
                if (number is null) { output.WriteLine("Contract unchanged; no drift issue open."); return 0; }
                Gh(true, "issue", "close", number, "--repo", repository, "--comment",
                    $"agent-ha-bridge `{upstream}` matches the fixtures again, so this is resolved.{suffix}");
                output.WriteLine($"Closed #{number}."); return 0;
            }
            var body = marker + "\nThe scheduled drift guard (`.github/workflows/ha-contract-drift.yml`) re-recorded agent-ha-bridge's per-machine Home Assistant contract from its `main` with `tools/ha-contract/Export-HaContract.ps1`, and it no longer matches the fixtures the HA connector is tested against. Until the connector is re-pinned, a machine moved to `agent-bridge-host` may not render or drive exactly as it did.\n\n" + summary.TrimEnd();
            var diffPath = Path.Combine(directory, "contract.diff");
            if (File.Exists(diffPath))
            {
                var diff = File.ReadAllText(diffPath); var cut = diff.Length > 50000;
                body += "\n\n<details open><summary>Diff, pinned &rarr; upstream</summary>\n\n```diff\n" +
                    (cut ? diff[..50000] : diff).TrimEnd() + "\n```\n</details>";
                if (cut) body += "\n\nThe diff is cut at 50000 characters; the whole of it is in the run's `ha-contract-drift` artifact.";
            }
            if (run.Length > 0) body += "\n\nRun: " + run;
            var bodyFile = Path.Combine(directory, "issue.md"); Write(directory, "issue.md", body);
            if (number is null)
                output.WriteLine("Opened " + Gh(true, "issue", "create", "--repo", repository, "--title", Title, "--label", "parity", "--body-file", bodyFile));
            else
            {
                var moved = !(existing.GetProperty("body").GetString() ?? "").Contains(marker, StringComparison.Ordinal);
                Gh(true, "issue", "edit", number, "--repo", repository, "--body-file", bodyFile);
                if (moved) Gh(true, "issue", "comment", number, "--repo", repository, "--body",
                    $"Still drifting, now at agent-ha-bridge `{upstream}`; the description is updated.{suffix}");
                output.WriteLine($"Updated #{number}{(moved ? " (agent-ha-bridge moved)" : "")}.");
            }
            return 0;
        }
        catch (Exception e) when (e is ArgumentException or IOException or InvalidDataException or UnauthorizedAccessException or InvalidOperationException or JsonException or KeyNotFoundException or FormatException or System.ComponentModel.Win32Exception)
        { output.WriteLine("ha-contract-publish: " + e.Message); return 1; }
    }
}
