namespace AgentBridge.Quality.Tests;

// The backstop for the native headless-child repository guard (tools/AgentBridge.Quality/RepoGuards/HeadlessChild.cs, #1528):
// ci.yml's plan job runs it as `repo-guards`; this was Host.Tests' HeadlessChildTests until it moved to the native guard.
public class HeadlessChildTests
{
    [Fact]
    public void Every_process_the_product_starts_is_started_without_a_console_window() =>
        Assert.Empty(HeadlessChild.Run(ChangedFiles.RepoRoot(AppContext.BaseDirectory)).Select(v => v.Text));

    [Fact]
    public void A_start_without_CreateNoWindow_is_its_file_and_line_and_obj_is_not_scanned()
    {
        var root = Path.Combine(Path.GetTempPath(), $"headless-{Guid.NewGuid():N}");
        var start = "\nvar p = new ProcessStartInfo(\"x\") { UseShellExecute = false };\nProcess.Start(p);\n";
        foreach (var (path, text) in new[] { ("src/A/Bad.cs", "// one" + start), ("src/A/Good.cs", "var p = new ProcessStartInfo(\"x\") { CreateNoWindow = true };\np.Start();"),
            ("src/A/obj/Gen.cs", start), ("src/A/bin/Copy.cs", start) })
        {
            Directory.CreateDirectory(Path.GetDirectoryName(Path.Combine(root, path))!);
            File.WriteAllText(Path.Combine(root, path), text);
        }
        try
        {
            var sep = Path.DirectorySeparatorChar;
            Assert.Equal<RepoGuardViolation>([new($"src{sep}A{sep}Bad.cs:2", "src/A/Bad.cs", 2), new($"src{sep}A{sep}bin{sep}Copy.cs:2", "src/A/bin/Copy.cs", 2)],
                HeadlessChild.Run(root).OrderBy(v => v.Text, StringComparer.Ordinal));
        }
        finally { Directory.Delete(root, true); }
    }
}
