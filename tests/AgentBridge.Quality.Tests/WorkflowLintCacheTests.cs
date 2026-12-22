using System.Diagnostics;
using System.IO.Compression;
using System.Runtime.InteropServices;
using System.Security;
using YamlDotNet.RepresentationModel;

namespace AgentBridge.Quality.Tests;

public class WorkflowLintCacheTests
{
    static string Workflow(string name) => File.ReadAllText(Path.Combine(
        ChangedFiles.RepoRoot(AppContext.BaseDirectory), ".github", "workflows", name));

    static YamlMappingNode Job(string name, string job)
    {
        var yaml = new YamlStream();
        yaml.Load(new StringReader(Workflow(name)));
        return (YamlMappingNode)((YamlMappingNode)((YamlMappingNode)yaml.Documents[0].RootNode)["jobs"])[job];
    }

    static string? Text(YamlMappingNode node, string key)
        => node.Children.TryGetValue(key, out var value) ? ((YamlScalarNode)value).Value : null;

    static List<YamlMappingNode> Steps(YamlMappingNode job)
        => ((YamlSequenceNode)job["steps"]).Children.Cast<YamlMappingNode>().ToList();

    static YamlMappingNode Restore(YamlMappingNode job) => Assert.Single(Steps(job),
        step => (Text(step, "uses") ?? "").StartsWith("actions/cache/restore@", StringComparison.Ordinal));

    static YamlMappingNode Build(YamlMappingNode job) => Assert.Single(Steps(job),
        step => Text(step, "name") == "Build native Quality tool");

    [Fact]
    public void Lint_consumes_the_hosted_product_key_and_never_skips_building_or_saves_packages()
    {
        var job = Job("workflow-lint.yml", "lint");
        var steps = Steps(job);
        var restore = Restore(job);
        var inputs = (YamlMappingNode)restore["with"];
        var producer = (YamlMappingNode)Assert.Single(Steps(Job("ci.yml", "product")),
            step => Text(step, "id") == "nuget")["with"];
        Assert.Equal(Text(producer, "key")!
            .Replace("${{ github.job }}", "product", StringComparison.Ordinal)
            .Replace("${{ runner.environment == 'self-hosted' && 'ab-ci-' || '' }}", "", StringComparison.Ordinal),
            Text(inputs, "key"));
        Assert.Equal(Text(producer, "path"), Text(inputs, "path"));
        Assert.Null(Text(inputs, "restore-keys"));
        Assert.Null(Text(restore, "if"));
        var build = Build(job);
        Assert.True(steps.IndexOf(restore) < steps.IndexOf(build));
        Assert.Null(Text(build, "if"));
        Assert.Contains("dotnet build tools/AgentBridge.Quality", Text(build, "run"));
        Assert.Empty(CachePolicy.Violations(Workflow("workflow-lint.yml")));
        Assert.DoesNotContain(steps, step => (Text(step, "uses") ?? "").StartsWith("actions/cache/save@", StringComparison.Ordinal));
    }

    [Fact]
    [Trait("Category", "Process")]
    public async Task A_fresh_warm_job_restores_without_the_feed_but_a_cold_miss_still_needs_it()
    {
        var folder = Fixture.ScratchFolder();
        try
        {
            File.WriteAllText(Path.Combine(folder, "Directory.Build.props"), "<Project />");
            File.WriteAllText(Path.Combine(folder, "Directory.Build.targets"), "<Project />");
            File.WriteAllText(Path.Combine(folder, "Directory.Packages.props"), "<Project />");
            File.WriteAllText(Path.Combine(folder, "fixture.csproj"), """
                <Project Sdk="Microsoft.NET.Sdk">
                  <PropertyGroup>
                    <TargetFramework>net10.0</TargetFramework>
                    <DisableImplicitFrameworkReferences>true</DisableImplicitFrameworkReferences>
                  </PropertyGroup>
                  <ItemGroup><PackageReference Include="CacheFixture" Version="1.0.0" /></ItemGroup>
                </Project>
                """);
            var feed = Directory.CreateDirectory(Path.Combine(folder, "feed")).FullName;
            var package = Path.Combine(feed, "CacheFixture.1.0.0.nupkg");
            using (var zip = ZipFile.Open(package, ZipArchiveMode.Create))
            using (var writer = new StreamWriter(zip.CreateEntry("CacheFixture.nuspec").Open()))
                writer.Write("""
                    <package><metadata><id>CacheFixture</id><version>1.0.0</version>
                    <authors>fixture</authors><description>Offline cache fixture</description>
                    </metadata></package>
                    """);
            File.WriteAllText(Path.Combine(folder, "NuGet.Config"), $"""
                <configuration><packageSources><clear />
                <add key="fixture" value="{SecurityElement.Escape(feed)}" />
                </packageSources></configuration>
                """);

            var job = Job("workflow-lint.yml", "lint");
            string Packages(string runnerTemp) => Text((YamlMappingNode)Build(job)["env"], "NUGET_PACKAGES")!
                .Replace("${{ runner.temp }}", runnerTemp, StringComparison.Ordinal);
            var cold = Packages(Path.Combine(folder, "cold"));
            var first = await RunRestore(folder, cold, ColdRestoreBound);
            Assert.True(first.ExitCode == 0, first.Output);
            Assert.True(File.Exists(Path.Combine(cold, "cachefixture", "1.0.0", "cachefixture.1.0.0.nupkg")));

            // Fake the Actions archive in a fresh job, not an incremental restore using obj.
            var archive = Path.Combine(folder, "main-cache.zip");
            ZipFile.CreateFromDirectory(cold, archive);
            File.Delete(package);
            var warmTemp = Path.Combine(folder, "warm");
            var destination = Text((YamlMappingNode)Restore(job)["with"], "path")!
                .Replace("${{ runner.temp }}", warmTemp, StringComparison.Ordinal);
            Directory.CreateDirectory(destination);
            ZipFile.ExtractToDirectory(archive, destination);
            var warm = await RunRestore(folder, Packages(warmTemp));
            Assert.True(warm.ExitCode == 0, warm.Output);

            var miss = await RunRestore(folder, Packages(Path.Combine(folder, "miss")));
            Assert.NotEqual(0, miss.ExitCode);
            Assert.Contains("NU1101", miss.Output);
        }
        finally { Fixture.Delete(folder); }
    }

    // The cold restore, with a fresh DOTNET_CLI_HOME, hit 60 s on windows-11-arm in 3 of 22 FULL runs
    // (49905733682, 50330070187, 50557618568). The slowest arm pass of the whole test was 54 s, so allow 180 s there.
    static readonly TimeSpan ColdRestoreBound = TimeSpan.FromSeconds(
        OperatingSystem.IsWindows() && RuntimeInformation.ProcessArchitecture == Architecture.Arm64 ? 180 : 60);

    static async Task<(int ExitCode, string Output)> RunRestore(string folder, string packages, TimeSpan? bound = null)
    {
        var start = new ProcessStartInfo("dotnet", ["restore", "fixture.csproj", "--configfile", "NuGet.Config",
            "--force", "--no-http-cache", "-m:1", "/p:PublishAot=false", "/p:RestoreFallbackFolders="])
        {
            WorkingDirectory = folder,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
        };
        start.Environment["NUGET_PACKAGES"] = packages;
        start.Environment["DOTNET_CLI_HOME"] = Path.Combine(folder, "dotnet-home");
        start.Environment["DOTNET_CLI_TELEMETRY_OPTOUT"] = "1";
        start.Environment["DOTNET_SKIP_FIRST_TIME_EXPERIENCE"] = "1";
        start.Environment["MSBUILDDISABLENODEREUSE"] = "1";
        using var process = Process.Start(start) ?? throw new InvalidOperationException("dotnet restore did not start.");
        var output = process.StandardOutput.ReadToEndAsync();
        var error = process.StandardError.ReadToEndAsync();
        using var timeout = new CancellationTokenSource(bound ?? TimeSpan.FromSeconds(60));
        try { await process.WaitForExitAsync(timeout.Token); }
        catch (OperationCanceledException)
        {
            process.Kill(entireProcessTree: true);
            await process.WaitForExitAsync();
            throw;
        }
        return (process.ExitCode, await output + await error);
    }
}
