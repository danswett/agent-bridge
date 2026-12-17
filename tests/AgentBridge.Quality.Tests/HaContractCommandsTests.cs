using System.Text.Json;
using AgentBridge.Quality;

namespace AgentBridge.Quality.Tests;

public sealed class HaContractCommandsTests : IDisposable
{
    readonly string directory = Path.Combine(Path.GetTempPath(), "ha-drift-" + Guid.NewGuid().ToString("N"));
    static readonly string Commit = new('b', 40);
    string At(string name) => Path.Combine(directory, name.Replace('\\', Path.DirectorySeparatorChar));
    string Read(string name) => File.ReadAllText(At(name));
    void Put(string name, string text) => File.WriteAllText(At(name), text);
    readonly List<string[]> calls = [];
    string issues = "[]";
    string? fail;
    string? published;
    public HaContractCommandsTests()
    {
        var root = AppContext.BaseDirectory;
        while (!File.Exists(Path.Combine(root, "AgentBridge.slnx"))) root = Path.GetDirectoryName(root)!;
        foreach (var target in new[] { "fixtures", "recorded", "out" }) Directory.CreateDirectory(At(target));
        foreach (var file in Directory.GetFiles(Path.Combine(root, "tests", "AgentBridge.Quality.Tests", "Fixtures", "ha-contract-drift")))
            foreach (var target in new[] { "fixtures", "recorded" }) File.Copy(file, At(Path.Combine(target, Path.GetFileName(file))));
        Put("out\\upstream.txt", Commit + "\n"); Put("out\\summary.md", "summary \n");
    }
    public void Dispose() => Directory.Delete(directory, true);
    (int Exit, string Out, string Err) Gh(IReadOnlyList<string> args)
    {
        calls.Add(args.ToArray());
        if (args.Contains("--body-file")) published = File.ReadAllText(args[^1]);
        return (args[1] == fail ? 7 : 0, args[1] == "list" ? issues : "https://example.invalid/issue/7\n", "");
    }
    void Existing(string? body = null, string? title = null) =>
        issues = JsonSerializer.Serialize(new[] { new { number = 7, title = title ?? HaContractCommands.Title, body } });
    (int Code, string Text) Publish(string code = "1", params string[] extra)
    {
        using var output = new StringWriter();
        return (HaContractCommands.Publish(["--code", code, "--out-dir", At("out"), "--repository", "owner/repo", .. extra], output, Gh), output.ToString());
    }
    (int Code, string Text) Compare(params string[] extra)
    {
        using var output = new StringWriter();
        return (HaContractCommands.Compare(["--recorded", At("recorded"), "--fixtures", At("fixtures"),
            "--upstream", Commit, "--out-dir", At("out"), .. extra], output), output.ToString());
    }
    [Fact, Trait("Category", "Process")]
    public void Provenance_and_crlf_are_ignored_but_case_sensitive_contract_changes_have_relative_diffs()
    {
        foreach (var name in HaContractCommands.Names)
        {
            Put("fixtures\\" + name, Read("fixtures\\" + name).Replace("\r\n", "\n"));
            Put("recorded\\" + name, Read("recorded\\" + name).Replace(new string('a', 40), Commit.ToUpperInvariant()).Replace("false", "true").Replace("\r\n", "\n").Replace("\n", "\r\n"));
        }
        var prefix = $"agent-ha-bridge `{Commit}` against the fixtures pinned at `{new string('a', 40)}`.\n\n";
        Assert.Equal((0, prefix + "The contract is unchanged." + Environment.NewLine), Compare());
        Assert.Equal(prefix + "The contract is unchanged." + Environment.NewLine, Read("out\\summary.md"));
        Assert.Equal(Commit, Read("out\\upstream.txt"));
        Assert.Equal(Read("out\\pinned\\ha-contract.json"), Read("out\\upstream\\ha-contract.json"));
        Put("recorded\\ha-contract.json", Read("recorded\\ha-contract.json").Replace("\"value\"", "\"Value\""));
        var changed = Compare();
        var summary = prefix + "**The contract changed** in 1 fixture(s): `ha-contract.json`.\n\n" +
            "Re-pin as docs/ha-connector.md (\"Keeping up with agent-ha-bridge\") describes: regenerate the fixtures from this commit, implement what moved, and land it as its own PR." + Environment.NewLine;
        Assert.Equal(1, changed.Code); Assert.Equal(summary, Read("out\\summary.md"));
        var diff = Read("out\\contract.diff");
        Assert.Contains("diff --git a/pinned/ha-contract.json b/upstream/ha-contract.json\n", diff);
        Assert.DoesNotContain(directory, diff); Assert.Equal(summary + diff, changed.Text);
    }
    [Theory]
    [InlineData("ha-contract.json")] [InlineData("ha-decisions.json")] [InlineData("ha-replies.json")] [InlineData("ha-stops.json")]
    [InlineData("ha-launch.json")] [InlineData("ha-notify.json")] [InlineData("ha-update.json")] [InlineData("ha-upkeep.json")]
    public void Every_recorded_fixture_is_required(string name)
    { File.Delete(At("recorded\\" + name)); Assert.StartsWith("ha-contract-compare: ", Compare().Text); }
    [Fact]
    public void Failed_export_keeps_the_last_forty_log_lines_and_publishes_without_recorded_fixtures()
    {
        foreach (var name in HaContractCommands.Names) File.Delete(At("recorded\\" + name));
        Put("out\\export.log", string.Join("\n", Enumerable.Range(1, 45).Select(n => $"export line {n}")) + "\n");
        Put("out\\contract.diff", "stale diff");
        var result = Compare("--export-exit", "7", "--export-log", At("out\\export.log"));
        Assert.Equal(2, result.Code);
        Assert.Contains("**The exporter could not record the contract** (exit 7)", result.Text);
        Assert.DoesNotContain("export line 5\n", result.Text);
        Assert.Contains("export line 6\n", result.Text); Assert.Contains("export line 45\n", result.Text);
        Assert.Equal(result.Text, Read("out\\summary.md")); Assert.Equal(Commit, Read("out\\upstream.txt"));
        Assert.False(File.Exists(At("out\\contract.diff")));
        Assert.Equal(0, Publish("2").Code); Assert.Contains("exit 7", published);
    }
    [Fact]
    public void Missing_export_failure_log_cannot_publish_a_previous_result()
    {
        var result = Compare("--export-exit", "2", "--export-log", At("missing.log"));
        Assert.Equal(1, result.Code); Assert.StartsWith("ha-contract-compare: ", result.Text);
        Assert.False(File.Exists(At("out\\summary.md")));
        Assert.Equal(1, Publish("2").Code); Assert.Empty(calls);
    }
    [Theory, Trait("Category", "Process")]
    [InlineData("upstream.txt")]
    [InlineData("summary.md")]
    [InlineData("contract.diff")]
    [InlineData("directory")]
    public void Linked_export_logs_preserve_diagnostics_or_refuse_directory_targets(string target)
    {
        var log = At("export.log"); var folder = target == "directory";
        var source = At(folder ? "recorded" : "out\\" + target);
        if (!folder) File.WriteAllText(source, "export diagnostics");
        var args = OperatingSystem.IsWindows() ? new[] { "/c", "mklink", folder ? "/J" : "/H", log, source } :
            new[] { folder ? "-s" : "--", source, log };
        using var process = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(
            OperatingSystem.IsWindows() ? "cmd.exe" : "ln", args)
        { CreateNoWindow = true })!;
        process.WaitForExit(); Assert.Equal(0, process.ExitCode);
        try
        {
            var result = Compare("--export-exit", "7", "--export-log", log);
            Assert.Equal(folder ? 1 : 2, result.Code);
            if (folder) Assert.StartsWith("ha-contract-compare: ", result.Text);
            else
            {
                Assert.Equal("export diagnostics", File.ReadAllText(log)); Assert.Contains("export diagnostics", result.Text);
                Assert.Equal(0, Publish("2").Code); Assert.Contains("export diagnostics", published);
            }
        }
        finally { if (folder) Directory.Delete(log); else File.Delete(log); }
    }
    [Theory, Trait("Category", "Process")]
    [InlineData("upstream.txt", true, false)]
    [InlineData("summary.md", true, false)]
    [InlineData("contract.diff", true, false)]
    [InlineData("upstream.txt", false, false)]
    [InlineData("summary.md", false, false)]
    [InlineData("contract.diff", false, false)]
    [InlineData("upstream.txt", true, true)]
    [InlineData("summary.md", true, true)]
    [InlineData("contract.diff", true, true)]
    public void Export_logs_aliasing_reserved_outputs_are_refused_before_any_output_changes(string name, bool exists, bool linked)
    {
        string[] names = ["upstream.txt", "summary.md", "contract.diff"];
        foreach (var file in names) Put("out\\" + file, "sentinel " + file);
        if (!exists) File.Delete(At("out\\" + name));
        var before = names.Select(file => File.Exists(At("out\\" + file)) ? Read("out\\" + file) : null).ToArray();
        Directory.CreateDirectory(At("out\\nested"));
        if (linked)
        {
            if (OperatingSystem.IsWindows())
            {
                using var process = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("cmd.exe",
                    ["/c", "mklink", "/J", At("log-alias"), At("out")])
                { CreateNoWindow = true })!;
                process.WaitForExit();
                Assert.Equal(0, process.ExitCode);
            }
            else Directory.CreateSymbolicLink(At("log-alias"), At("out"));
        }
        try
        {
            var log = Path.Combine(At(linked ? "log-alias" : "out"), "nested", "..", OperatingSystem.IsWindows() ? name.ToUpperInvariant() : name);
            var result = Compare("--export-exit", "7", "--export-log", log);
            Assert.Equal(1, result.Code); Assert.Contains("export-log must not alias comparison outputs", result.Text);
            Assert.Equal(before, names.Select(file => File.Exists(At("out\\" + file)) ? Read("out\\" + file) : null));
            Assert.False(Directory.Exists(At("out\\pinned"))); Assert.False(Directory.Exists(At("out\\upstream")));
        }
        finally { if (linked) Directory.Delete(At("log-alias")); }
    }
    [Theory]
    [InlineData("-1")] [InlineData("not-an-exit")]
    public void Invalid_export_exit_is_refused_before_outputs_change(string code)
    {
        var result = Compare("--export-exit", code);
        Assert.Equal(1, result.Code); Assert.Contains("export-exit must be a nonnegative exit code", result.Text);
        Assert.Equal("summary \n", Read("out\\summary.md")); Assert.Empty(calls);
    }
    [Theory]
    [InlineData("fixtures", false)] [InlineData("fixtures", true)]
    [InlineData("recorded", false)] [InlineData("recorded", true)]
    public void Required_input_failures_invalidate_previous_comparison_before_publish(string source, bool directoryLeaf)
    {
        Put("recorded\\ha-contract.json", "{}");
        using var output = new StringWriter();
        string[] args = ["--recorded", At("recorded"), "--fixtures", At("fixtures"),
            "--upstream", Commit, "--out-dir", At("out")];
        Assert.Equal(1, HaContractCommands.Compare(args, output, _ => (1, "recorded diff\n", "")));
        Assert.Contains("**The contract changed**", Read("out\\summary.md"));
        Assert.Equal("recorded diff" + Environment.NewLine, Read("out\\contract.diff"));
        var leaf = At(source + "\\ha-upkeep.json");
        File.Delete(leaf);
        if (directoryLeaf) Directory.CreateDirectory(leaf);
        var readFailure = Record.Exception(() => File.ReadAllText(leaf));
        Assert.True(readFailure is IOException or UnauthorizedAccessException);
        output.GetStringBuilder().Clear();
        Assert.Equal(1, HaContractCommands.Compare(args, output, _ => throw new InvalidOperationException("Unexpected diff")));
        Assert.StartsWith("ha-contract-compare: ", output.ToString());
        var publication = Publish();
        Assert.Equal(1, publication.Code); Assert.StartsWith("ha-contract-publish: ", publication.Text);
        Assert.Empty(calls); Assert.False(File.Exists(At("out\\issue.md")));
        Assert.False(File.Exists(At("out\\summary.md"))); Assert.False(File.Exists(At("out\\contract.diff")));
    }
    [Theory]
    [InlineData("--Source", "checkout")] [InlineData("--upstream", "bad")] [InlineData("--recorded")]
    public void Unsupported_missing_and_duplicate_arguments_are_refused(params string[] args)
    {
        var result = Compare(args); Assert.Equal(1, result.Code);
        Assert.Contains("Invalid or duplicate option ", result.Text);
    }
    [Fact]
    public void Unexpected_output_entries_are_refused_without_deleting_them()
    {
        var before = HaContractCommands.Names.Select(name => Read("fixtures\\" + name)).ToArray();
        Put("out\\contract.diff", "sentinel");
        Directory.CreateDirectory(At("out\\pinned")); Put("out\\pinned\\keep.txt", "keep");
        Assert.Contains("only the eight fixture files", Compare().Text); Assert.Equal("keep", Read("out\\pinned\\keep.txt"));
        Assert.Equal("summary \n", Read("out\\summary.md")); Assert.Equal("sentinel", Read("out\\contract.diff"));
        Assert.Equal(before, HaContractCommands.Names.Select(name => Read("fixtures\\" + name)));
    }
    [Theory]
    [InlineData(8000, 50000)] [InlineData(8001, 50001)]
    public void Create_uses_exact_body_and_truncation_boundaries(int summaryLength, int diffLength)
    {
        Put("out\\summary.md", new string('s', summaryLength)); Put("out\\contract.diff", new string('d', diffLength));
        var result = Publish("2", "--run-url", "https://example.invalid/run");
        Assert.Equal((0, "Opened https://example.invalid/issue/7" + Environment.NewLine), result);
        var expected = $"<!-- ha-contract-drift upstream: {Commit} -->\n" +
            "The scheduled drift guard (`.github/workflows/ha-contract-drift.yml`) re-recorded agent-ha-bridge's per-machine Home Assistant contract from its `main` with `tools/ha-contract/Export-HaContract.ps1`, and it no longer matches the fixtures the HA connector is tested against. Until the connector is re-pinned, a machine moved to `agent-bridge-host` may not render or drive exactly as it did.\n\n" +
            new string('s', 8000) + (summaryLength > 8000 ? "\n\n(cut; the whole of it is in the run's artifact)" : "") +
            "\n\n<details open><summary>Diff, pinned &rarr; upstream</summary>\n\n```diff\n" + new string('d', 50000) + "\n```\n</details>" +
            (diffLength > 50000 ? "\n\nThe diff is cut at 50000 characters; the whole of it is in the run's `ha-contract-drift` artifact." : "") +
            "\n\nRun: https://example.invalid/run" + Environment.NewLine;
        Assert.Equal(expected, published); Assert.Equal(expected, Read("out\\issue.md"));
        Assert.Equal(new[] { "issue", "list", "--repo", "owner/repo", "--label", "parity", "--state", "open", "--limit", "100", "--json", "number,title,body" }, calls[0]);
        Assert.Equal(new[] { "issue", "create", "--repo", "owner/repo", "--title", HaContractCommands.Title, "--label", "parity", "--body-file", At("out\\issue.md") }, calls[1]);
    }
    [Theory]
    [InlineData(true)] [InlineData(false)]
    public void Existing_issue_is_always_updated_but_only_a_new_commit_comments(bool same)
    {
        Existing(same ? $"<!-- ha-contract-drift upstream: {Commit} -->" : null);
        Assert.Equal((0, $"Updated #7{(same ? "" : " (agent-ha-bridge moved)")}." + Environment.NewLine), Publish("1", "--run-url", "run"));
        Assert.Equal(new[] { "issue", "edit", "7", "--repo", "owner/repo", "--body-file", At("out\\issue.md") }, calls[1]);
        if (!same) Assert.Equal(new[] { "issue", "comment", "7", "--repo", "owner/repo", "--body", $"Still drifting, now at agent-ha-bridge `{Commit}`; the description is updated. (run)" }, calls[2]);
        Assert.Equal(same ? 2 : 3, calls.Count);
    }
    [Theory]
    [InlineData(false)] [InlineData(true)]
    public void Unchanged_closes_only_an_exact_title(bool exact)
    {
        Existing(title: exact ? null : HaContractCommands.Title.ToUpperInvariant());
        Assert.Equal((0, (exact ? "Closed #7." : "Contract unchanged; no drift issue open.") + Environment.NewLine), Publish("0", "--run-url", "run"));
        Assert.Equal(exact ? 2 : 1, calls.Count);
        if (exact) Assert.Equal(new[] { "issue", "close", "7", "--repo", "owner/repo", "--comment", $"agent-ha-bridge `{Commit}` matches the fixtures again, so this is resolved. (run)" }, calls[1]);
        Assert.False(File.Exists(At("out\\issue.md")));
    }
    [Theory]
    [InlineData("0", true)] [InlineData("1", true)] [InlineData("1", false)]
    public void Dry_run_still_reads_but_never_executes_writes(string code, bool existing)
    {
        if (existing) Existing();
        var result = Publish(code, "--dry-run");
        Assert.Equal(0, result.Code); Assert.Single(calls); Assert.Contains("would run: gh issue ", result.Text);
    }
    [Theory]
    [InlineData("list")] [InlineData("create")] [InlineData("edit")] [InlineData("comment")] [InlineData("close")]
    public void Every_failed_gh_operation_is_a_refusal_without_retries(string operation)
    {
        fail = operation; if (operation is "edit" or "comment" or "close") Existing();
        var result = Publish(operation == "close" ? "0" : "1");
        Assert.Equal(1, result.Code); Assert.Contains("gh issue " + operation + " failed", result.Text);
        Assert.Equal(operation, calls[^1][1]); Assert.Single(calls, c => c[1] == operation);
    }
    [Theory]
    [InlineData("")] [InlineData("BBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBB")] [InlineData("bad --arg")]
    public void Untrusted_commits_never_reach_gh(string commit)
    {
        Put("out\\upstream.txt", commit);
        Assert.Contains("upstream.txt does not hold a commit id", Publish().Text); Assert.Empty(calls);
    }
    [Fact]
    public void Invalid_codes_and_issue_data_fail_closed()
    {
        Assert.Equal(1, Publish("3").Code); Assert.Empty(calls);
        issues = "not json"; Assert.Equal(1, Publish().Code); Assert.Single(calls);
    }
    [Fact, Trait("Category", "Process")]
    public void Multiple_changes_keep_fixture_order_and_missing_provenance_is_empty()
    {
        foreach (var name in new[] { "ha-contract.json", "ha-stops.json" })
        { Put("fixtures\\" + name, "{}"); Put("recorded\\" + name, "{\"changed\":true}"); }
        Assert.Equal(1, Compare().Code);
        Assert.Contains("against the fixtures pinned at ``.", Read("out\\summary.md"));
        Assert.Contains("in 2 fixture(s): `ha-contract.json`, `ha-stops.json`.", Read("out\\summary.md"));
    }
    [Fact]
    public void Input_aliases_and_git_errors_are_explicit_refusals()
    {
        using var output = new StringWriter();
        Put("out\\contract.diff", "sentinel");
        Assert.Equal(1, HaContractCommands.Compare(["--recorded", At("out\\pinned") + Path.DirectorySeparatorChar, "--fixtures", At("fixtures"),
            "--upstream", Commit, "--out-dir", At("out")], output));
        Assert.Contains("must not overwrite input", output.ToString());
        Assert.Equal("summary \n", Read("out\\summary.md")); Assert.Equal("sentinel", Read("out\\contract.diff"));
        Put("recorded\\ha-contract.json", "{}"); output.GetStringBuilder().Clear();
        Put("out\\contract.diff", "stale diff"); Put("out\\upstream.txt", new string('a', 40));
        Assert.Equal(1, HaContractCommands.Compare(["--recorded", At("recorded"), "--fixtures", At("fixtures"),
            "--upstream", Commit, "--out-dir", At("out")], output, _ => (128, "", "broken git")));
        Assert.Contains("git diff failed (128): broken git", output.ToString());
        Assert.False(File.Exists(At("out\\contract.diff")));
        Assert.False(File.Exists(At("out\\summary.md"))); Assert.Equal(Commit, Read("out\\upstream.txt"));
        Assert.Equal(1, Publish().Code); Assert.Empty(calls); Assert.False(File.Exists(At("out\\issue.md")));
    }
    [Theory, Trait("Category", "Process")]
    [InlineData("out")] [InlineData("out\\pinned")] [InlineData("out\\upstream")] [InlineData("ancestor")]
    [InlineData("out\\pinned\\ha-contract.json")] [InlineData("out\\upstream.txt")] [InlineData("out\\summary.md")] [InlineData("out\\contract.diff")]
    [InlineData("fixtures-alias")] [InlineData("fixtures-ancestor")] [InlineData("fixtures-output-alias")] [InlineData("recorded-output-alias")]
    public void Linked_outputs_are_refused_before_any_write(string link)
    {
        var before = HaContractCommands.Names.Select(name => Read("fixtures\\" + name)).ToArray();
        if (link is "out\\pinned\\ha-contract.json" or "fixtures-output-alias" or "recorded-output-alias") Directory.CreateDirectory(At("out\\pinned")); if (File.Exists(At(link))) File.Delete(At(link));
        if (link.EndsWith("-output-alias", StringComparison.Ordinal)) foreach (var name in HaContractCommands.Names) File.Copy(At("fixtures\\" + name), At("out\\pinned\\" + name));
        var fixtureAlias = link.StartsWith("fixtures", StringComparison.Ordinal);
        var fixture = link == "fixtures-ancestor" ? link + "\\fixtures" : fixtureAlias ? link : "fixtures";
        var target = link == "fixtures-ancestor" ? directory : At(link.EndsWith("-output-alias", StringComparison.Ordinal) ? "out\\pinned" : "fixtures");
        if (link == "out") Directory.Delete(At("out"), true);
        if (OperatingSystem.IsWindows())
        {
            using var process = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("cmd.exe",
                ["/c", "mklink", "/J", At(link), target]) { CreateNoWindow = true })!;
            process.WaitForExit(); Assert.Equal(0, process.ExitCode);
        }
        else Directory.CreateSymbolicLink(At(link), target);
        try
        {
            using var output = new StringWriter();
            Assert.Equal(1, HaContractCommands.Compare(["--recorded", At(link == "recorded-output-alias" ? link : "recorded"), "--fixtures", At(fixture),
                "--upstream", Commit, "--out-dir", At(fixtureAlias && link != "fixtures-output-alias" ? "fixtures\\nested" : link == "ancestor" ? "ancestor\\new" : "out")], output));
            Assert.Contains(fixtureAlias || link == "recorded-output-alias" ? "must not overwrite input fixtures" : "linked paths", output.ToString());
            Assert.Equal(before, HaContractCommands.Names.Select(name => Read(Path.Combine(link == "recorded-output-alias" ? link : fixture, name))));
            Assert.Equal(8, Directory.GetFileSystemEntries(At("fixtures")).Length);
        }
        finally { Directory.Delete(At(link)); }
    }
    [Theory]
    [InlineData("")] [InlineData("nested")]
    public void Outputs_inside_fixtures_are_refused_before_any_write(string child)
    {
        using var output = new StringWriter();
        var before = HaContractCommands.Names.Select(name => Read("fixtures\\" + name)).ToArray();
        var destination = Path.Combine(At("fixtures"), child);
        Directory.CreateDirectory(destination); File.WriteAllText(Path.Combine(destination, "summary.md"), "sentinel");
        Assert.Equal(1, HaContractCommands.Compare(["--recorded", At("recorded"), "--fixtures", At("fixtures"),
            "--upstream", Commit, "--out-dir", Path.Combine(At("fixtures"), child)], output));
        Assert.Contains("must not overwrite input fixtures", output.ToString());
        Assert.Equal(9, Directory.GetFileSystemEntries(At("fixtures")).Length);
        Assert.Equal("sentinel", File.ReadAllText(Path.Combine(destination, "summary.md")));
        Assert.Equal(before, HaContractCommands.Names.Select(name => Read("fixtures\\" + name)));
    }
    [Theory]
    [InlineData("bad")] [InlineData("BBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBB")]
    public void Invalid_explicit_upstream_is_refused_before_any_output(string commit)
    {
        using var output = new StringWriter();
        Assert.Equal(1, HaContractCommands.Compare(["--recorded", At("recorded"), "--fixtures", At("fixtures"),
            "--upstream", commit, "--out-dir", At("unused")], output));
        Assert.Contains("upstream must be a commit id", output.ToString()); Assert.False(Directory.Exists(At("unused")));
    }
    [Fact]
    public void Required_options_are_not_silently_defaulted()
    {
        using var output = new StringWriter();
        Assert.Equal(1, HaContractCommands.Compare([], output)); Assert.Contains("Missing --recorded", output.ToString());
        output.GetStringBuilder().Clear();
        Assert.Equal(1, HaContractCommands.Publish([], output, Gh)); Assert.Contains("Missing --code", output.ToString()); Assert.Empty(calls);
        output.GetStringBuilder().Clear();
        Assert.Equal(1, HaContractCommands.Compare(["--recorded"], output)); Assert.Contains("Missing value for --recorded", output.ToString());
    }
}
