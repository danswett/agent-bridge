using AgentBridge.Quality;

public sealed class PayloadSizeCommandTests
{
    [Theory]
    [InlineData("--vector-path", null)]
    [InlineData("--repo", null)]
    [InlineData("--vector-path", "--repo")]
    [InlineData("--unknown", "vectors")]
    [InlineData("vectors", null)]
    public void Invalid_command_options_fail_before_writing_a_report(string option, string? value)
    {
        using var output = new StringWriter();
        Assert.Throws<ArgumentException>(() => Program.Run(
            value is null ? ["payload-sizes", option] : ["payload-sizes", option, value], output));
        Assert.Empty(output.ToString());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void The_native_command_measures_a_named_folder_without_a_catalog(bool repositoryDefault)
    {
        var folder = Path.Combine(Path.GetTempPath(), "payload-command-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(folder);
        try
        {
            var vectors = repositoryDefault ? Path.Combine(folder, "docs", "protocol", "vectors") : folder;
            Directory.CreateDirectory(vectors);
            File.WriteAllText(Path.Combine(vectors, "vectors.json"),
                """{"records":{"Example":{"valid":[{"json":{"a":1}}],"refused":[{"json":null}]}}}""");
            using var output = new StringWriter();
            Assert.Equal(0, Program.Run(["payload-sizes", repositoryDefault ? "--repo" : "--vector-path", folder], output));
            Assert.Equal($"MessageType\tMinBytes\tMaxBytes\tCount{Environment.NewLine}Example\t4\t7\t2{Environment.NewLine}",
                output.ToString());
        }
        finally { Directory.Delete(folder, recursive: true); }
    }
}
