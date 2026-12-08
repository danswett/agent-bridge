using System.Text;
using System.Text.Json;

namespace AgentBridge.Quality.Tests;

[CollectionDefinition("Release notes current directory", DisableParallelization = true)]
public sealed class ReleaseNotesDirectoryCollection;

[Collection("Release notes current directory")]
public sealed class ReleaseNotesRenderCommandTests : IDisposable
{
    readonly string folder = Path.Combine(Path.GetTempPath(), "release-notes-" + Guid.NewGuid().ToString("N"));
    readonly string previous = Directory.GetCurrentDirectory();
    const string SnapshotFile = "snapshot, input.json";
    const string NotesFile = "owned notes.md";
    readonly StringWriter output = new();

    public ReleaseNotesRenderCommandTests()
    {
        Directory.CreateDirectory(folder);
        Directory.SetCurrentDirectory(folder);
    }

    [Fact]
    public void Reverses_compare_order_and_pins_first_lines_overflow_and_utf8_bytes()
    {
        Snapshot(["old\nbody", "middle\r\nbody", "caf\u00e9\nbody"]);
        Assert.Equal(0, Run("--most", "2"));
        Golden("- caf\u00e9\n- middle\n- and 1 more since v1");
        Assert.DoesNotContain("degraded", output.ToString());
        Assert.Equal(2, Directory.GetFiles(folder).Length);
    }

    [Fact]
    public void Defaults_to_fifteen_bullets_with_the_exact_remaining_count()
    {
        Snapshot([.. Enumerable.Range(1, 17).Select(n => $"change {n}")]);
        Assert.Equal(0, Run());
        Golden(string.Join("\n", Enumerable.Range(3, 15).Reverse().Select(n => $"- change {n}")) +
            "\n- and 2 more since v1");
    }

    [Theory]
    [InlineData(true, "fallback\nbody", "- fallback", "compare unavailable", "commit subject")]
    [InlineData(false, "fallback\r\nbody", "- fallback", "compare empty", "commit subject")]
    [InlineData(true, null, "- Built from abc123.", "compare unavailable", "Built from")]
    [InlineData(false, "", "- Built from abc123.", "compare empty", "Built from")]
    public void Explicitly_degraded_sources_use_the_legacy_fallback_bytes(bool unavailable,
        string? commitSubject, string expected, string reason, string source)
    {
        Snapshot(unavailable ? null : [], commitSubject);
        Assert.Equal(0, Run());
        Golden(expected);
        Assert.Contains("degraded", output.ToString());
        Assert.Contains(reason, output.ToString());
        Assert.Contains(source, output.ToString());
    }

    [Fact]
    public void An_explicitly_unavailable_latest_tag_uses_the_commit_subject()
    {
        File.WriteAllText(SnapshotFile, """{"latestTag":null,"compareSubjects":null,"commitSubject":"only\nbody"}""");
        Assert.Equal(0, Run());
        Golden("- only");
        Assert.Contains("latest tag unavailable", output.ToString());
    }

    [Fact]
    public void Empty_subject_lines_are_ignored_and_a_missing_optional_commit_subject_uses_the_commit()
    {
        File.WriteAllText(SnapshotFile, """{"latestTag":"v1","compareSubjects":["","\nbody"]}""");
        Assert.Equal(0, Run());
        Golden("- Built from abc123.");
        Assert.Contains("compare empty", output.ToString());
    }

    [Fact]
    public void Refuses_to_overwrite_the_snapshot_as_the_notes_output()
    {
        Snapshot(["one"]);
        var original = File.ReadAllBytes(SnapshotFile);
        Assert.Equal(2, Program.Run(["release-notes", "render", "--snapshot", SnapshotFile,
            "--commit", "abc123", "--out", SnapshotFile], output));
        Assert.Equal(original, File.ReadAllBytes(SnapshotFile));
    }

    [Theory]
    [InlineData("{secret-bearing-input")]
    [InlineData("[]")]
    [InlineData("{}")]
    [InlineData("""{"latestTag":"v1"}""")]
    [InlineData("""{"latestTag":3,"compareSubjects":[]}""")]
    [InlineData("""{"latestTag":"v1","compareSubjects":["ok",null]}""")]
    [InlineData("""{"latestTag":"v1","compareSubjects":"secret-bearing-input"}""")]
    [InlineData("""{"latestTag":"v1","compareSubjects":[],"commitSubject":7}""")]
    [InlineData("""{"latestTag":"v1","compareSubjects":[],"extra":"secret-bearing-input"}""")]
    [InlineData("""{"latestTag":"v1","latestTag":"v2","compareSubjects":[]}""")]
    public void Malformed_snapshots_fail_without_modifying_notes_or_echoing_input(string json)
    {
        File.WriteAllText(SnapshotFile, json);
        File.WriteAllText(NotesFile, "untouched");
        Assert.Equal(2, Run());
        Assert.Equal("untouched", File.ReadAllText(NotesFile));
        Assert.Contains("release-notes render:", output.ToString());
        Assert.DoesNotContain("secret-bearing-input", output.ToString());
    }

    [Theory]
    [InlineData("0")]
    [InlineData("-1")]
    [InlineData("1.5")]
    [InlineData("2147483648")]
    [InlineData("secret-bearing-input")]
    public void Invalid_limits_fail_before_writing(string most)
    {
        Snapshot(["one"]);
        Assert.Equal(2, Run("--most", most));
        Assert.False(File.Exists(NotesFile));
        Assert.DoesNotContain("secret-bearing-input", output.ToString());
    }

    [Theory]
    [InlineData("commit")]
    [InlineData("snapshot")]
    [InlineData("out")]
    [InlineData("empty-commit")]
    [InlineData("duplicate")]
    [InlineData("unknown")]
    [InlineData("missing-value")]
    public void Required_options_duplicates_and_unknown_arguments_are_validated(string error)
    {
        Snapshot(["one"]);
        List<string> args = ["release-notes", "render", "--snapshot", SnapshotFile, "--commit", "abc123", "--out", NotesFile];
        if (error is "commit" or "snapshot" or "out") args.RemoveRange(args.IndexOf("--" + error), 2);
        else if (error == "empty-commit") args[args.IndexOf("--commit") + 1] = " ";
        else args.AddRange(error switch
        {
            "duplicate" => ["--commit", "secret-bearing-input"],
            "unknown" => ["--secret-bearing-input", "x"],
            _ => ["--most"]
        });
        Assert.Equal(2, Program.Run([.. args], output));
        Assert.False(File.Exists(NotesFile));
        Assert.DoesNotContain("secret-bearing-input", output.ToString());
    }

    [Theory]
    [InlineData("missing")]
    [InlineData("locked")]
    [InlineData("output")]
    [InlineData("invalid-utf8")]
    public void Input_and_output_io_errors_are_not_success_shaped_fallbacks(string error)
    {
        Snapshot(["one"]);
        if (error == "missing") File.Delete(SnapshotFile);
        if (error == "output") Directory.CreateDirectory(NotesFile);
        if (error == "invalid-utf8") File.WriteAllBytes(SnapshotFile, [0xff]);
        using var locked = error == "locked" ? File.Open(SnapshotFile, FileMode.Open, FileAccess.Read, FileShare.None) : null;
        Assert.Equal(2, Run());
        Assert.Contains("release-notes render:", output.ToString());
        Assert.DoesNotContain("degraded", output.ToString());
        Assert.False(File.Exists(NotesFile));
    }

    [Theory]
    [InlineData("release-notes", "--help")]
    [InlineData("release-notes", "render", "--help")]
    [InlineData("--help")]
    public void Help_routes_without_a_catalog_or_snapshot(params string[] args)
    {
        Assert.Equal(0, Program.Run(args, output));
        Assert.Contains("release-notes", output.ToString());
        Assert.Empty(Directory.GetFiles(folder));
    }

    void Snapshot(string[]? subjects, string? commitSubject = null) =>
        File.WriteAllText(SnapshotFile, JsonSerializer.Serialize(new { latestTag = "v1", compareSubjects = subjects, commitSubject }));

    int Run(params string[] extra) => Program.Run(["release-notes", "render", "--snapshot", SnapshotFile,
        "--commit", "abc123", "--out", NotesFile, .. extra], output);

    static void Golden(string text) => Assert.Equal(Encoding.UTF8.GetBytes(text + Environment.NewLine), File.ReadAllBytes(NotesFile));

    public void Dispose()
    {
        Directory.SetCurrentDirectory(previous);
        Directory.Delete(folder, recursive: true);
        output.Dispose();
    }
}
