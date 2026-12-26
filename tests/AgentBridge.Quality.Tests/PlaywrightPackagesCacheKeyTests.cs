using YamlDotNet.RepresentationModel;

namespace AgentBridge.Quality.Tests;

/// <summary>
/// On main's logs every failing job restored an exact-key archives cache that failed verification against the signed indexes: the index had moved since the
/// cache was written, and an exact key is immutable, so it failed on every run. The key carries the index hash (download.sh --cache-key), and so does the restore
/// prefix, so a moved index is a miss and a prefix never restores an entry written under another index. (S2, #4104)
/// </summary>
public class PlaywrightPackagesCacheKeyTests
{
    static YamlMappingNode Action()
    {
        var stream = new YamlStream();
        stream.Load(new StringReader(File.ReadAllText(Path.Combine(ChangedFiles.RepoRoot(AppContext.BaseDirectory), ".github", "actions", "playwright-system-packages", "action.yml"))));
        return (YamlMappingNode)stream.Documents[0].RootNode;
    }

    static string Scalar(YamlNode node, string key) => ((YamlScalarNode)((YamlMappingNode)node)[key]).Value!;

    [Fact]
    public void The_archives_cache_key_carries_the_signed_indexes_hash_in_its_key_and_its_restore_prefix()
    {
        var debs = ((YamlSequenceNode)((YamlMappingNode)Action()["runs"])["steps"]).Children.OfType<YamlMappingNode>()
            .Single(s => s.Children.ContainsKey("id") && Scalar(s, "id") == "debs");
        var with = (YamlMappingNode)debs["with"];
        const string Packages = "${{ steps.identity.outputs.packages-hash }}", Index = "${{ steps.identity.outputs.index-hash }}", Ref = "${{ steps.identity.outputs.ref-hash }}";

        Assert.Contains($"{Packages}-{Index}-{Ref}", Scalar(with, "key"), StringComparison.Ordinal);
        var prefixes = Scalar(with, "restore-keys").Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        Assert.NotEmpty(prefixes);
        Assert.All(prefixes, p => Assert.EndsWith($"{Packages}-{Index}-", p, StringComparison.Ordinal));
        Assert.Single(System.Text.RegularExpressions.Regex.Matches(Scalar(with, "key"), System.Text.RegularExpressions.Regex.Escape(Index)));
    }

    // Main run 49821222700: the hosted image's packages.microsoft.com source answered 403 and failed the update, though no Playwright package comes from it.
    // The packages step, run for real under bash with a stub download.sh that fails: on a hosted runner apt never sees microsoft-prod, and it is back after;
    // on a self-hosted runner it is never touched.
    [Theory, Trait("Category", "Process")]
    [InlineData(true)]
    [InlineData(false)]
    public void The_packages_step_hides_the_hosted_images_microsoft_source_from_apt_and_puts_it_back(bool hosted)
    {
        var bash = OperatingSystem.IsWindows() ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "Git", "bin", "bash.exe") : "/bin/bash";
        var packages = ((YamlSequenceNode)((YamlMappingNode)Action()["runs"])["steps"]).Children.OfType<YamlMappingNode>()
            .Single(s => s.Children.ContainsKey("id") && Scalar(s, "id") == "packages");
        Assert.Equal("${{ runner.environment == 'github-hosted' }}", Scalar(packages["env"], "GITHUB_HOSTED"));
        var dir = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), $"msprod-{Guid.NewGuid():N}")).FullName;
        var lists = Directory.CreateDirectory(Path.Combine(dir, "etc", "sources.list.d")).FullName;
        File.WriteAllText(Path.Combine(lists, "microsoft-prod.list"), "deb https://packages.microsoft.com/ubuntu/24.04/prod noble main\n");
        File.WriteAllText(Path.Combine(lists, "ubuntu.sources"), "Types: deb\n");
        File.WriteAllText(Path.Combine(dir, "download.sh"), "ls \"$PLAYWRIGHT_APT_ETC/sources.list.d\" > \"$RUNNER_TEMP/seen\"; exit 100\n");
        string Unix(string p) => p.Replace('\\', '/');
        var start = new System.Diagnostics.ProcessStartInfo(bash, ["-eo", "pipefail", "-c", "sudo() { \"$@\"; }\n" + Scalar(packages, "run")]) { RedirectStandardOutput = true, RedirectStandardError = true };
        foreach (var (key, value) in new[] { ("BROWSERS", "webkit"), ("GITHUB_HOSTED", hosted ? "true" : "false"), ("RUNNER_TEMP", Unix(dir)),
                     ("GITHUB_ACTION_PATH", Unix(dir)), ("PLAYWRIGHT_APT_ETC", Unix(Path.Combine(dir, "etc"))) })
            start.Environment[key] = value;
        using var p = System.Diagnostics.Process.Start(start)!;
        var output = p.StandardOutput.ReadToEnd() + p.StandardError.ReadToEnd();
        p.WaitForExit();

        Assert.True(p.ExitCode == 100, output);
        var seen = File.ReadAllText(Path.Combine(dir, "seen"));
        Assert.Contains("ubuntu.sources", seen, StringComparison.Ordinal);
        Assert.Equal(!hosted, seen.Contains("microsoft-prod.list", StringComparison.Ordinal));
        Assert.True(File.Exists(Path.Combine(lists, "microsoft-prod.list")), output);
        Assert.Equal(hosted, output.Contains("moved ", StringComparison.Ordinal));
        Directory.Delete(dir, recursive: true);
    }
}