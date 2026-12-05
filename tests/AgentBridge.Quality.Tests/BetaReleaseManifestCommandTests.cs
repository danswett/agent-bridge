using System.Globalization;
using System.Text;
using System.Text.Json.Nodes;

namespace AgentBridge.Quality.Tests;

public sealed class BetaReleaseManifestCommandTests : IDisposable
{
    const string Repository = "sample/product";
    readonly string folder = Path.Combine(Path.GetTempPath(), "beta manifest," + Guid.NewGuid().ToString("N"));
    readonly StringWriter output = new();
    string Input => Path.Combine(folder, "release.json");
    string Destination => Path.Combine(folder, "manifest.json");
    string[] Args => ["--release-json", Input, "--repository", Repository, "--product-name", "Slipgates", "--out", Destination];
    JsonNode Release() => JsonNode.Parse(ReleaseManifestCommandTests.Fixture.Replace("danswett/agent-bridge", Repository))!;
    void Write(JsonNode release) => File.WriteAllText(Input, release.ToJsonString());
    public BetaReleaseManifestCommandTests() { Directory.CreateDirectory(folder); Write(Release()); }
    int Run(string[]? args = null) => Program.Run(["beta-release-manifest", .. args ?? Args], output);

    [Theory]
    [InlineData("Slipgates", "en-US")]
    [InlineData("Other_Product", "ar-SA")]
    public void Supplied_metadata_preserves_golden_bytes_channels_and_utc_whole_seconds(string product, string culture)
    {
        var previous = CultureInfo.CurrentCulture;
        try
        {
            CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo(culture);
            var release = JsonNode.Parse(ReleaseManifestCommandTests.Fixture.Replace("danswett/agent-bridge", Repository)
                .Replace("Slipgates", product))!;
            release["published_at"] = "2026-11-06T04:30:00.987-08:00"; Write(release);
            var args = Args; args[5] = product;
            Assert.Equal(0, Run(args));
            var golden = ReleaseManifestCommandTests.Golden.Replace("danswett/agent-bridge", Repository)
                .Replace("Slipgates", product).ReplaceLineEndings(Environment.NewLine) + Environment.NewLine;
            Assert.Equal(Encoding.UTF8.GetBytes(golden), File.ReadAllBytes(Destination));
        }
        finally { CultureInfo.CurrentCulture = previous; }
    }

    [Theory]
    [InlineData("draft", "true")]
    [InlineData("draft", "\"false\"")]
    [InlineData("draft", "null")]
    [InlineData("prerelease", "false")]
    [InlineData("prerelease", "\"true\"")]
    [InlineData("tag_name", "\"v00.1.600\"")]
    [InlineData("tag_name", "\"v0.01.600\"")]
    [InlineData("tag_name", "\"v0.1.0600\"")]
    [InlineData("tag_name", "\"v0.1.600-beta\"")]
    [InlineData("tag_name", "123")]
    [InlineData("html_url", "\"https://github.com/other/repo/releases/tag/v0.1.600\"")]
    [InlineData("html_url", "null")]
    [InlineData("published_at", "\"2026-02-30T00:00:00Z\"")]
    [InlineData("published_at", "\"2026-11-06T12:30:00\"")]
    [InlineData("published_at", "123")]
    [InlineData("assets", "{}")]
    [InlineData("asset:name", "\"Slipgates-win-x64-Setup.exe\"")]
    [InlineData("asset:name", "null")]
    [InlineData("asset:state", "\"new\"")]
    [InlineData("asset:state", "true")]
    [InlineData("asset:size", "0")]
    [InlineData("asset:size", "-1")]
    [InlineData("asset:size", "1.5")]
    [InlineData("asset:size", "\"123\"")]
    [InlineData("asset:size", "9223372036854775808")]
    [InlineData("asset:browser_download_url", "\"https://example.com/installer.exe\"")]
    [InlineData("asset:browser_download_url", "\"https://github.com/sample/product/releases/download/v0.1.599/Slipgates-win-Setup.exe\"")]
    [InlineData("asset:browser_download_url", "false")]
    [InlineData("asset:digest", "\"sha256:AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA\"")]
    [InlineData("asset:digest", "\"sha256:bad\"")]
    [InlineData("asset:digest", "123")]
    public void Invalid_fields_are_visibly_refused_before_creating_output(string field, string json)
    {
        var release = Release();
        var target = field.StartsWith("asset:", StringComparison.Ordinal) ? release["assets"]![0]! : release;
        if (field == "tag_name" && JsonNode.Parse(json) is JsonValue value && value.TryGetValue<string>(out var tag))
        {
            release["html_url"] = release["html_url"]!.GetValue<string>().Replace("v0.1.600", tag);
            foreach (var asset in release["assets"]!.AsArray().Take(2))
                asset!["browser_download_url"] = asset["browser_download_url"]!.GetValue<string>().Replace("v0.1.600", tag);
        }
        target[field.Split(':')[^1]] = JsonNode.Parse(json); Write(release);
        Assert.Equal(2, Run());
        Assert.Contains("beta-release-manifest:", output.ToString());
        Assert.False(File.Exists(Destination));
        Assert.Equal(new[] { Input }, Directory.GetFiles(folder));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Missing_or_duplicate_installers_are_refused(bool duplicate)
    {
        var release = Release(); var assets = release["assets"]!.AsArray();
        if (duplicate) assets.Add(assets[1]!.DeepClone()); else assets.RemoveAt(1);
        Write(release);
        Assert.Equal(2, Run());
        Assert.Contains("exactly one installer", output.ToString());
        Assert.False(File.Exists(Destination));
    }

    [Theory]
    [InlineData("--publish")]
    [InlineData("--unknown")]
    [InlineData("--out")]
    [InlineData("--product-name", "secret-bearing-input")]
    public void Publish_unknown_missing_and_duplicate_options_are_rejected_without_echo(params string[] extra)
    {
        Assert.Equal(2, Run([.. Args, .. extra]));
        Assert.Contains("Invalid options", output.ToString());
        Assert.DoesNotContain("secret-bearing-input", output.ToString());
        Assert.False(File.Exists(Destination));
    }

    [Theory]
    [InlineData("malformed")]
    [InlineData("array")]
    [InlineData("unreadable")]
    [InlineData("missing-input")]
    [InlineData("existing")]
    [InlineData("directory")]
    [InlineData("missing-parent")]
    [InlineData("missing-option")]
    [InlineData("repository")]
    [InlineData("product")]
    public void Input_option_and_output_failures_preserve_existing_files_and_create_no_directories(string change)
    {
        var args = Args;
        switch (change)
        {
            case "malformed": File.WriteAllText(Input, "{"); break;
            case "array": File.WriteAllText(Input, "[]"); break;
            case "unreadable": Directory.CreateDirectory(Path.Combine(folder, "input-dir")); args[1] = Path.Combine(folder, "input-dir"); break;
            case "missing-input": args[1] = Path.Combine(folder, "missing.json"); break;
            case "existing": File.WriteAllText(Destination, "untouched"); break;
            case "directory": Directory.CreateDirectory(Destination); break;
            case "missing-parent": args[7] = Path.Combine(folder, "absent", "manifest.json"); break;
            case "missing-option": args = args[2..]; break;
            case "repository": args[3] = "../foreign/repo"; File.WriteAllText(Input, File.ReadAllText(Input).Replace(Repository, args[3])); break;
            case "product": args[5] = "../secret-bearing-input"; File.WriteAllText(Input, File.ReadAllText(Input).Replace("Slipgates", args[5])); break;
        }
        var directories = Directory.GetDirectories(folder);
        Assert.Equal(2, Run(args));
        Assert.Contains("beta-release-manifest:", output.ToString());
        Assert.DoesNotContain("secret-bearing-input", output.ToString());
        Assert.Equal(directories, Directory.GetDirectories(folder));
        if (change == "existing") Assert.Equal("untouched", File.ReadAllText(Destination));
        else Assert.False(File.Exists(Destination));
    }

    public void Dispose() { output.Dispose(); Directory.Delete(folder, recursive: true); }
}
