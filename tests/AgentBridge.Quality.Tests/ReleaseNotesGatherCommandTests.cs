using System.ComponentModel;
using System.Diagnostics;
using System.Text;
using System.Text.Json;

namespace AgentBridge.Quality.Tests;

public sealed class ReleaseNotesGatherCommandTests : IDisposable
{
    readonly string folder = Path.Combine(Path.GetTempPath(), "release-gather-" + Guid.NewGuid().ToString("N"));
    readonly StringWriter output = new();
    string Snapshot => Path.Combine(folder, "nested", "snapshot.json");
    const string Commit = "abc123";

    public static IEnumerable<object[]> Cases()
    {
        yield return ["compare", 0, "v1", 0, new[] { "old\nbody", "", "caf\u00e9\r\nbody", "new" }, 0, "unused", "- new\n- caf\u00e9\n- and 1 more since v1"];
        yield return ["empty", 0, "v1", 0, Array.Empty<string>(), 0, "fallback\nbody", "- fallback"];
        yield return ["blank", 0, "v1", 0, new[] { "", "\nbody" }, 0, "", "- Built from abc123."];
        yield return ["failed-compare", 0, "v1", 1, new[] { "discard" }, 0, "fallback\r\nbody", "- fallback"];
        yield return ["failed-commit", 0, "v1", 1, Array.Empty<string>(), 1, "discard", "- Built from abc123."];
        yield return ["absent-tag", 0, "", 0, new[] { "unused" }, 0, "only\nbody", "- only"];
        yield return ["absent-tag-failed-commit", 0, "", 0, new[] { "unused" }, 1, "discard", "- Built from abc123."];
        yield return ["failed-tag-fallback", 1, "discard", 0, new[] { "unused" }, 0, "only", "- only"];
        yield return ["failed-tag", 1, "discard", 0, new[] { "unused" }, 1, "discard", "- Built from abc123."];
        yield return ["whitespace", 0, "v1", 0, new[] { " ", "latest" }, 0, "unused", "- latest\n-  "];
        yield return ["blank-tag-lines", 0, "\n\nv1\nignored", 0, new[] { "one" }, 0, "unused", "- one"];
    }

    [Theory]
    [MemberData(nameof(Cases))]
    public async Task Gather_and_render_match_the_unchanged_script_bytes_for_each_read_outcome(string name,
        int tagExit, string tag, int compareExit, string[] messages, int commitExit, string subject, string expected)
    {
        Directory.CreateDirectory(folder);
        var calls = new List<string[]>();
        var hasTag = tagExit == 0 && tag.Length > 0;
        var hasCompare = hasTag && compareExit == 0 && messages.Any(m => m.Split('\n')[0].Length > 0);
        var reads = new[]
        {
            new { exit = tagExit, messages = new[] { tag } },
            new { exit = compareExit, messages },
            new { exit = commitExit, messages = new[] { subject } }
        };
        (int Exit, string Out, string Err) Execute(IReadOnlyList<string> args)
        {
            calls.Add([.. args]);
            var index = args[0] == "release" ? 0 : args[1].Contains("/compare/", StringComparison.Ordinal) ? 1 : 2;
            var read = reads[index];
            // gh's --jq emits each message's first line, including empty subjects.
            return (read.exit, index == 0 ? tag + "\n" :
                string.Join("\n", read.messages.Select(m => m.Split('\n')[0])) + "\n", "secret-bearing-stderr");
        }
        Assert.Equal(0, Gather(Execute));
        Assert.Equal(new[] { "release", "list", "-R", "owner/repo", "-L", "1", "--exclude-drafts",
            "--json", "tagName", "--jq", ".[0].tagName" }, calls[0]);
        var expectedCalls = new List<string[]> { calls[0] };
        if (hasTag) expectedCalls.Add(["api", "repos/owner/repo/compare/v1...abc123", "--jq",
            ".commits[].commit.message | split(\"\\n\")[0]"]);
        if (!hasCompare) expectedCalls.Add(["api", "repos/owner/repo/commits/abc123", "--jq",
            ".commit.message | split(\"\\n\")[0]"]);
        Assert.Equal(expectedCalls.Count, calls.Count);
        for (var i = 0; i < calls.Count; i++) Assert.Equal(expectedCalls[i], calls[i]);
        using var snapshot = JsonDocument.Parse(File.ReadAllText(Snapshot));
        var root = snapshot.RootElement;
        Assert.Equal(hasTag ? "v1" : null, root.GetProperty("latestTag").GetString());
        Assert.Equal(!hasTag || compareExit != 0 ? JsonValueKind.Null : JsonValueKind.Array,
            root.GetProperty("compareSubjects").ValueKind);
        Assert.Equal(!hasCompare && commitExit == 0 && subject.Length > 0 ? subject.Split('\n')[0].TrimEnd('\r') : null,
            root.GetProperty("commitSubject").GetString());
        Assert.DoesNotContain("secret-bearing-stderr", output.ToString());
        var notes = Path.Combine(folder, "native", "notes.md");
        Assert.Equal(0, Program.Run(["release-notes", "render", "--snapshot", Snapshot, "--commit", Commit,
            "--out", notes, "--most", "2"], output));
        Assert.Equal(Encoding.UTF8.GetBytes(expected + Environment.NewLine), File.ReadAllBytes(notes));

        var fixture = Path.Combine(folder, name + ".json");
        File.WriteAllText(fixture, JsonSerializer.Serialize(reads));
        var legacy = Path.Combine(folder, "legacy", "notes.md");
        var start = new ProcessStartInfo("pwsh") { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false };
        foreach (var arg in new[] { "-NoProfile", "-NonInteractive", "-Command", """
            $reads = Get-Content -LiteralPath $env:NOTES_FIXTURE -Raw | ConvertFrom-Json
            function global:gh {
                $i = if ($args[0] -eq 'release') { 0 } elseif ($args[1].Contains('/compare/')) { 1 } else { 2 }
                $r = $reads[$i]
                $global:LASTEXITCODE = $r.exit
                if ($i -eq 0) { $r.messages[0] -split "\r?\n" }
                else { $r.messages | ForEach-Object { ($_ -split "`n", 2)[0].TrimEnd("`r") } }
            }
            & $env:NOTES_SCRIPT -Repository owner/repo -Commit abc123 -Out $env:NOTES_OUTPUT -Most 2
            """ }) start.ArgumentList.Add(arg);
        start.Environment["NOTES_FIXTURE"] = fixture;
        start.Environment["NOTES_SCRIPT"] = Path.Combine(ChangedFiles.RepoRoot(AppContext.BaseDirectory), "build", "release-notes.ps1");
        start.Environment["NOTES_OUTPUT"] = legacy;
        using var process = Process.Start(start)!;
        var stdout = process.StandardOutput.ReadToEndAsync();
        var stderr = process.StandardError.ReadToEndAsync();
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        try { await process.WaitForExitAsync(deadline.Token); }
        finally { if (!process.HasExited) process.Kill(entireProcessTree: true); }
        Assert.True(process.ExitCode == 0, await stderr);
        Assert.Contains("release notes,", await stdout);
        Assert.Equal(File.ReadAllBytes(legacy), File.ReadAllBytes(notes));
    }

    [Fact]
    public void Missing_gh_is_unavailable_not_fatal_and_does_not_echo_the_exception()
    {
        Assert.Equal(0, Gather(_ => throw new Win32Exception("secret-bearing-input")));
        using var doc = JsonDocument.Parse(File.ReadAllText(Snapshot));
        Assert.All(doc.RootElement.EnumerateObject(), p => Assert.Equal(JsonValueKind.Null, p.Value.ValueKind));
        Assert.Contains("unavailable", output.ToString());
        Assert.DoesNotContain("secret-bearing-input", output.ToString());
    }

    [Theory]
    [InlineData("duplicate", "owner/repo")]
    [InlineData("--commit", "")]
    [InlineData("--commit", " ")]
    [InlineData("--commit", "--oops")]
    [InlineData("--commit", "bad\rcommit")]
    [InlineData("--commit", "bad\ncommit")]
    [InlineData("--repository", "../repo")]
    [InlineData("--repository", "owner/repo\n")]
    [InlineData("missing", "")]
    [InlineData("missing-value", "")]
    [InlineData("--unknown", "secret-bearing-input")]
    public void Invalid_arguments_never_read_GitHub_or_write_a_snapshot(string option, string value)
    {
        var args = new List<string> { "--repository", "owner/repo", "--commit", Commit, "--snapshot", Snapshot };
        if (option == "duplicate") args.AddRange(["--repository", value]);
        else if (option == "missing") args.RemoveRange(0, 2);
        else if (option == "missing-value") args.RemoveAt(args.Count - 1);
        else if (option == "--unknown") args.AddRange([option, value]);
        else args[args.IndexOf(option) + 1] = value;
        Assert.Equal(2, ReleaseNotesGatherCommand.Run([.. args], output,
            _ => throw new Xunit.Sdk.XunitException("Unexpected GitHub")));
        Assert.False(File.Exists(Snapshot));
        Assert.DoesNotContain("secret-bearing-input", output.ToString());
    }

    [Fact]
    public void Snapshot_io_errors_are_explicit_failures()
    {
        Directory.CreateDirectory(Snapshot);
        Assert.Equal(2, Gather(_ => (1, "", "")));
        Assert.Contains("Cannot write snapshot", output.ToString());
    }

    [Fact]
    public void Gather_help_routes_through_the_registry_without_GitHub()
    {
        Assert.Equal(0, Program.Run(["release-notes", "gather", "--help"], output));
        Assert.Contains("release-notes gather", output.ToString());
        Assert.False(Directory.Exists(folder));
    }

    int Gather(Func<IReadOnlyList<string>, (int Exit, string Out, string Err)> execute) =>
        ReleaseNotesGatherCommand.Run(["--repository", "owner/repo", "--commit", Commit, "--snapshot", Snapshot], output, execute);

    public void Dispose()
    {
        output.Dispose();
        if (Directory.Exists(folder)) Directory.Delete(folder, recursive: true);
    }
}
