using System.Text.Json;

namespace AgentBridge.Quality.Tests;

public sealed class ReadingArchiveInputCommandTests : IDisposable
{
    readonly string folder = Path.Combine(Path.GetTempPath(), "reading-input-" + Guid.NewGuid().ToString("N"));
    public ReadingArchiveInputCommandTests() => Directory.CreateDirectory(folder);

    string File(string name, string text)
    {
        var path = Path.Combine(folder, name);
        System.IO.File.WriteAllText(path, text);
        return path;
    }

    static (int Exit, JsonElement Json) Run(params string[] args)
    {
        using var output = new StringWriter();
        var exit = Program.Run(["reading-archive-input", .. args], output);
        using var json = JsonDocument.Parse(output.ToString());
        return (exit, json.RootElement.Clone());
    }

    [Fact]
    public void Legacy_roster_trims_ignores_comments_and_sorts_uniquely_without_case()
    {
        var path = File("expected,ids.txt", " b \n#comment\n \n A\n a\nB\n");
        var result = Run("roster", "--expected", path);
        Assert.Equal(0, result.Exit);
        Assert.Equal("INPUT-ONLY", result.Json.GetProperty("verdict").GetString());
        Assert.Equal(["A", "b"], result.Json.GetProperty("ids").EnumerateArray().Select(id => id.GetString()));
        Assert.Equal(" b \n#comment\n \n A\n a\nB\n", System.IO.File.ReadAllText(path));
    }

    [Theory]
    [InlineData("", "empty-roster", "INCOMPLETE", 2)]
    [InlineData(" \n #comment\n", "empty-roster", "INCOMPLETE", 2)]
    [InlineData("raw/private-id", "bad-id", "FAIL", 1)]
    [InlineData("good\nbad id", "bad-id", "FAIL", 1)]
    [InlineData("good\ngo\u0000od", "bad-id", "FAIL", 1)]
    [InlineData("go\u0000od\ngood", "bad-id", "FAIL", 1)]
    [InlineData("good\ngo\u00ADod", "bad-id", "FAIL", 1)]
    [InlineData("go\u00ADod\ngood", "bad-id", "FAIL", 1)]
    public void Empty_and_invalid_rosters_are_explicit_not_valid_results(string text, string code, string verdict, int exit)
    {
        var result = Run("roster", "--expected", File("roster", text));
        Assert.Equal(exit, result.Exit);
        Assert.Equal(code, result.Json.GetProperty("code").GetString());
        Assert.Equal(verdict, result.Json.GetProperty("verdict").GetString());
        foreach (var id in result.Json.GetProperty("ids").EnumerateArray())
            Assert.Matches(@"^[A-Za-z0-9._?-]{1,64}$", id.GetString()!);
    }

    [Theory]
    [InlineData(64, 0)]
    [InlineData(65, 1)]
    public void Id_length_bound_is_inclusive_and_outward_ids_are_capped(int length, int exit)
    {
        var result = Run("roster", "--expected", File("roster", new string('x', length)));
        Assert.Equal(exit, result.Exit);
        Assert.Equal(Math.Min(length, 64), result.Json.GetProperty("ids")[0].GetString()!.Length);
    }

    [Fact]
    public void Copies_use_tiny_bytes_and_report_the_first_prior_name_safely()
    {
        var first = File("a", "one"); var same = File("b", "one"); var different = File("c", "two");
        var empty = File("empty", "");
        var name = "private/name " + new string('x', 80);
        var result = Run("copy", "--file", first, "--name", name,
            "--file", same, "--name", "second", "--file", first, "--name", "third",
            "--file", different, "--name", "other", "--file", empty, "--name", "empty1",
            "--file", empty, "--name", "empty2");
        Assert.Equal(0, result.Exit);
        Assert.Equal("INPUT-ONLY", result.Json.GetProperty("verdict").GetString());
        var files = result.Json.GetProperty("files");
        Assert.False(files[0].GetProperty("copy").GetBoolean());
        Assert.Equal(JsonValueKind.Null, files[0].GetProperty("of").ValueKind);
        Assert.True(files[1].GetProperty("copy").GetBoolean());
        Assert.True(files[2].GetProperty("copy").GetBoolean());
        Assert.Equal(("private?name?" + new string('x', 80))[..64], files[1].GetProperty("of").GetString());
        Assert.Equal(files[1].GetProperty("of").GetString(), files[2].GetProperty("of").GetString());
        foreach (var index in new[] { 3, 4, 5 }) Assert.False(files[index].GetProperty("copy").GetBoolean());
        Assert.Equal("one", System.IO.File.ReadAllText(first));
    }

    [Theory]
    [InlineData()]
    [InlineData("roster")]
    [InlineData("roster", "--expected", "")]
    [InlineData("roster", "--expected", "a", "--expected", "b")]
    [InlineData("copy")]
    [InlineData("copy", "--file", "path", "--name", "")]
    [InlineData("copy", "--file", "path", "--name", "--unknown")]
    [InlineData("copy", "--file", "path", "--name", "name", "--extra")]
    public void Malformed_options_fail_without_echoing_arguments(params string[] args)
    {
        var result = Run(args);
        Assert.Equal(2, result.Exit);
        Assert.Equal("bad-arguments", result.Json.GetProperty("code").GetString());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Missing_or_unreadable_inputs_fail_without_paths_or_partial_copy_results(bool locked)
    {
        var path = locked ? File("private-input", "bytes") : Path.Combine(folder, "private-missing");
        using var handle = locked ? System.IO.File.Open(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None) : null;
        foreach (var args in new[]
        {
            new[] { "roster", "--expected", path },
            new[] { "copy", "--file", File("valid", "one"), "--name", "first", "--file", path, "--name", "second" }
        })
        {
            var result = Run(args);
            Assert.Equal(1, result.Exit);
            Assert.Equal("input-error", result.Json.GetProperty("code").GetString());
            Assert.Equal("FAIL", result.Json.GetProperty("verdict").GetString());
            Assert.DoesNotContain("private", result.Json.GetRawText());
            Assert.False(result.Json.TryGetProperty("files", out _));
        }
    }

    [Fact]
    public void Help_explains_the_non_authoritative_input_only_boundary()
    {
        foreach (var args in new[] { new[] { "--help" }, new[] { "reading-archive-input", "--help" } })
        {
            using var output = new StringWriter();
            Assert.Equal(0, Program.Run(args, output));
            Assert.Contains("reading-archive-input roster --expected FILE", output.ToString());
            Assert.Contains("No authenticated", output.ToString());
        }
    }

    public void Dispose() => Directory.Delete(folder, recursive: true);
}
