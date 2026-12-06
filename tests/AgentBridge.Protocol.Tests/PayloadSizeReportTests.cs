using System.Globalization;
using AgentBridge.Quality;
using Xunit;

public sealed class PayloadSizeReportTests
{
    [Fact]
    public void Report_measures_every_types_UTF8_extrema_with_fixed_vectors()
    {
        using var sample = new VectorFolder();
        sample.Write("vectors.json", """
            {"records":{
                "Mixed":{"valid":[{"json":"aaa"},{"json":{}},{"json":true}],
                         "refused":[{"json":"éé"}]},
                "Single":{"valid":[{"json":[]}],"refused":[]},
                "Tied":{"valid":[{"json":{"n":1}}],"refused":[{"json":{"n":2}}]},
                "Null":{"valid":[{"json":null}],"refused":[]}}}
            """);

        var result = Run(sample.Path);

        Assert.True(result.ExitCode == 0, result.Error);
        var rows = Rows(result.Text);
        Assert.Equal(new[] { "Mixed", "Null", "Single", "Tied" }, rows.Keys);
        Assert.Equal((2, 6, 4), rows["Mixed"]);
        Assert.Equal((4, 4, 1), rows["Null"]);
        Assert.Equal((2, 2, 1), rows["Single"]);
        Assert.Equal((7, 7, 2), rows["Tied"]);
    }

    [Fact]
    public void Report_combines_byte_sizes_and_counts_across_fixed_vector_files()
    {
        using var sample = new VectorFolder();
        sample.Write("a.json", """
            {"records":{"Example":{"valid":[{"json":{"text":"é"}}],
                                  "refused":[{"json":{"text":"longer"}}]},
                        "Alpha":{"valid":[{"json":null}],"refused":[]}}}
            """);
        sample.Write("b.json", """
            {"records":{"Example":{"valid":[{"json":{}}],"refused":[]},
                        "Alpha":{"valid":[],"refused":[{"json":{"text":"é"}}]}}}
            """);
        sample.Write("non-record.json", """{"handshake":{}}""");

        var measured = Run(sample.Path);

        Assert.True(measured.ExitCode == 0, measured.Error);
        var rows = Rows(measured.Text);
        Assert.Equal(new[] { "Alpha", "Example" }, rows.Keys);
        Assert.Equal((4, 13, 2), rows["Alpha"]);
        Assert.Equal((2, 17, 3), rows["Example"]);
    }

    [Fact]
    public void Report_is_deterministic_for_the_same_vectors()
    {
        using var sample = new VectorFolder();
        const string alpha = """{"records":{"Alpha":{"valid":[{"json":{"text":"é"}}],"refused":[]}}}""";
        const string zulu = """{"records":{"Zulu":{"valid":[{"json":{}}],"refused":[]}}}""";
        sample.Write("first.json", zulu);
        sample.Write("last.json", alpha);
        var first = Run(sample.Path);
        sample.Write("first.json", alpha);
        sample.Write("last.json", zulu);
        var second = Run(sample.Path);
        Assert.True(first.ExitCode == 0, first.Error);
        Assert.True(second.ExitCode == 0, second.Error);
        Assert.Equal(first.Text, second.Text);
        Assert.Equal(new[] { "Alpha", "Zulu" }, Rows(first.Text).Keys);
        Assert.Equal((13, 13, 1), Rows(first.Text)["Alpha"]);
        Assert.Equal((2, 2, 1), Rows(first.Text)["Zulu"]);
    }

    [Fact]
    public void Report_fails_clearly_on_a_vector_that_cannot_be_parsed()
    {
        using var sample = new VectorFolder();
        sample.Write("a-good.json", """{"records":{"Good":{"valid":[{"json":null}],"refused":[]}}}""");
        foreach (var malformed in new[] { "{broken", """{"records":{"Broken":{"valid":[{}],"refused":[]}}}""",
            """{"records":{"Broken":{"valid":[],"refused":[]}}}""" })
        {
            sample.Write("broken.json", malformed);
            var result = Run(sample.Path);
            Assert.NotEqual(0, result.ExitCode);
            Assert.Contains("broken.json", result.Error);
            Assert.Contains("Cannot measure vector file", result.Error);
            Assert.Empty(result.Text);
        }
    }

    [Fact]
    public void The_report_refuses_folders_without_JSON_or_record_vectors()
    {
        using var sample = new VectorFolder();
        var hidden = System.IO.Path.Combine(sample.Path, ".hidden.json");
        File.WriteAllText(hidden, "{broken");
        if (OperatingSystem.IsWindows()) { File.SetAttributes(hidden, FileAttributes.Hidden); }
        var empty = Run(sample.Path);
        Assert.NotEqual(0, empty.ExitCode);
        Assert.Contains("No JSON vector files found", empty.Error);
        Assert.Empty(empty.Text);
        sample.Write("non-record.json", """{"handshake":{}}""");
        var nonRecord = Run(sample.Path);
        Assert.NotEqual(0, nonRecord.ExitCode);
        Assert.Contains("No record payload vectors found", nonRecord.Error);
        Assert.Empty(nonRecord.Text);
    }

    static Dictionary<string, (int Min, int Max, int Count)> Rows(string text)
    {
        var lines = text.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        Assert.Equal("MessageType\tMinBytes\tMaxBytes\tCount", lines[0]);
        return lines.Skip(1).Select(line => line.Split('\t')).ToDictionary(
            row => row[0],
            row => (int.Parse(row[1], CultureInfo.InvariantCulture),
                    int.Parse(row[2], CultureInfo.InvariantCulture),
                    int.Parse(row[3], CultureInfo.InvariantCulture)),
            StringComparer.Ordinal);
    }

    static (int ExitCode, string Text, string Error) Run(string folder)
    {
        using var text = new StringWriter(CultureInfo.InvariantCulture);
        try
        {
            PayloadSizeReport.Write(folder, text);
            return (0, text.ToString(), "");
        }
        catch (Exception error) when (error is IOException or InvalidOperationException)
        {
            return (2, text.ToString(), error.Message);
        }
    }

    sealed class VectorFolder : IDisposable
    {
        public string Path { get; } = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "payload-report-" + Guid.NewGuid().ToString("N"));
        public VectorFolder() => Directory.CreateDirectory(Path);
        public void Write(string name, string text) => File.WriteAllText(System.IO.Path.Combine(Path, name), text);
        public void Dispose() => Directory.Delete(Path, recursive: true);
    }
}
