using System.Globalization;
using System.Text;
using System.Text.Json.Nodes;

namespace AgentBridge.Quality.Tests;

public sealed class ReleaseManifestCommandTests : IDisposable
{
    const string Repository = "danswett/agent-bridge";
    internal const string Fixture = """
        {"tag_name":"v0.1.600","draft":false,"prerelease":true,"published_at":"2026-11-06T12:30:00Z",
        "html_url":"https://github.com/danswett/agent-bridge/releases/tag/v0.1.600","assets":[
        {"name":"Slipgates-win-Setup.exe","state":"uploaded","size":123,"digest":"sha256:aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa","browser_download_url":"https://github.com/danswett/agent-bridge/releases/download/v0.1.600/Slipgates-win-Setup.exe"},
        {"name":"Slipgates-win-arm64-Setup.exe","state":"uploaded","size":456,"digest":"sha256:bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb","browser_download_url":"https://github.com/danswett/agent-bridge/releases/download/v0.1.600/Slipgates-win-arm64-Setup.exe"},
        {"name":"RELEASES"},null,42]}
        """;
    internal const string Golden = """
        {
          "schemaVersion": 1,
          "channel": "beta",
          "version": "0.1.600",
          "tag": "v0.1.600",
          "publishedAt": "2026-11-06T12:30:00Z",
          "releaseNotesUrl": "https://github.com/danswett/agent-bridge/releases/tag/v0.1.600",
          "downloads": {
            "win-x64": {
              "fileName": "Slipgates-win-Setup.exe",
              "url": "https://github.com/danswett/agent-bridge/releases/download/v0.1.600/Slipgates-win-Setup.exe",
              "sizeBytes": 123,
              "sha256": "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa"
            },
            "win-arm64": {
              "fileName": "Slipgates-win-arm64-Setup.exe",
              "url": "https://github.com/danswett/agent-bridge/releases/download/v0.1.600/Slipgates-win-arm64-Setup.exe",
              "sizeBytes": 456,
              "sha256": "bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb"
            }
          }
        }
        """;
    readonly string folder = Path.Combine(Path.GetTempPath(), "manifest space," + Guid.NewGuid().ToString("N"));
    string Input => Path.Combine(folder, "input.json");
    string Destination => Path.Combine(folder, "beta-release.json");
    readonly StringWriter output = new();
    public ReleaseManifestCommandTests() { Directory.CreateDirectory(folder); File.WriteAllText(Input, Fixture); }
    string[] Args(params string[] extra) => ["--release-json", Input, "--repository", Repository, "--out", Destination, .. extra];
    static JsonNode Release() => JsonNode.Parse(Fixture)!;
    void Write(JsonNode release) => File.WriteAllText(Input, release.ToJsonString());

    [Theory]
    [InlineData("en-US", "2026-11-06T12:30:00Z")]
    [InlineData("fi-FI", "2026-11-06T04:30:00-08:00")]
    [InlineData("ar-SA", "2026-11-06T04:30:00-08:00")]
    public void Complete_release_preserves_every_wire_byte_under_different_cultures(string culture, string date)
    {
        var previous = CultureInfo.CurrentCulture;
        try
        {
            CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo(culture);
            var release = Release(); release["published_at"] = date; Write(release);
            Assert.Equal(0, Program.Run(["release-manifest", .. Args()], output));
            Assert.Equal(Encoding.UTF8.GetBytes(Golden.ReplaceLineEndings(Environment.NewLine) + Environment.NewLine),
                File.ReadAllBytes(Destination));
        }
        finally { CultureInfo.CurrentCulture = previous; }
    }

    [Theory]
    [InlineData("draft", "draft")]
    [InlineData("stable", "pre-release")]
    [InlineData("version", "Beta tag")]
    [InlineData("missing-arm", "exactly one installer")]
    [InlineData("legacy", "exactly one installer")]
    [InlineData("duplicate", "exactly one installer")]
    [InlineData("empty", "positive integer size")]
    [InlineData("unfinished", "not uploaded")]
    [InlineData("foreign-installer", "URL does not belong")]
    [InlineData("wrong-release", "URL does not belong")]
    [InlineData("missing-digest", "SHA-256 digest")]
    [InlineData("bad-digest", "SHA-256 digest")]
    [InlineData("foreign-notes", "release notes URL")]
    [InlineData("unpublished", "published_at")]
    [InlineData("fractional-size", "positive integer size")]
    [InlineData("wrong-type", "draft")]
    [InlineData("assets-type", "assets must be an array")]
    public void Invalid_metadata_is_refused_before_any_file_or_publication(string change, string reason)
    {
        var r = Release(); var assets = r["assets"]!.AsArray(); var first = assets[0]!;
        switch (change)
        {
            case "draft": r["draft"] = true; break;
            case "stable": r["prerelease"] = false; break;
            case "version": r["tag_name"] = "v0.1.0600"; break;
            case "missing-arm": assets.RemoveAt(1); break;
            case "legacy":
                foreach (var a in assets.Take(2))
                    foreach (var field in new[] { "name", "browser_download_url" })
                        a![field] = a[field]!.GetValue<string>().Replace("Slipgates-", "AgentBridgeApp-");
                break;
            case "duplicate": assets.Add(first.DeepClone()); break;
            case "empty": first["size"] = 0; break;
            case "unfinished": assets[1]!["state"] = "new"; break;
            case "foreign-installer": first["browser_download_url"] = "https://example.com"; break;
            case "wrong-release": first["browser_download_url"] = first["browser_download_url"]!.GetValue<string>().Replace("v0.1.600", "v0.1.599"); break;
            case "missing-digest": assets[1]!["digest"] = null; break;
            case "bad-digest": first["digest"] = "sha256:not-a-sha256"; break;
            case "foreign-notes": r["html_url"] = "https://example.com"; break;
            case "unpublished": r["published_at"] = null; break;
            case "fractional-size": first["size"] = 1.5; break;
            case "wrong-type": r["draft"] = "false"; break;
            case "assets-type": r["assets"] = new JsonObject(); break;
        }
        Write(r);
        Assert.Equal(2, ReleaseManifestCommand.Run(Args("--publish"), output, _ => throw new Exception("Unexpected GitHub call")));
        Assert.Contains(reason, output.ToString());
        Assert.False(File.Exists(Destination));
    }

    [Theory]
    [InlineData(false, null, null, null)]
    [InlineData(true, "matching", null, null)]
    [InlineData(true, "{}", null, "does not match")]
    [InlineData(true, "matching", "download", "download failed")]
    [InlineData(true, "matching", "partial-download", "download failed")]
    [InlineData(false, null, "upload", "upload failed")]
    [InlineData(false, "matching", null, "upload failed")]
    public void Publication_preserves_rerun_race_failure_and_cleanup_semantics(bool existing, string? remote, string? failure, string? error)
    {
        Assert.Equal(0, ReleaseManifestCommand.Run(Args(), output));
        var expected = File.ReadAllBytes(Destination);
        byte[]? published = remote == "matching" ? expected : remote is null ? null : Encoding.UTF8.GetBytes(remote);
        var before = published;
        var release = Release();
        if (existing) release["assets"]!.AsArray().Add(new JsonObject { ["name"] = "beta-release.json", ["state"] = "uploaded" });
        Write(release);
        var calls = 0;
        int Gh(IReadOnlyList<string> args)
        {
            calls++;
            Assert.DoesNotContain("--clobber", args);
            if (existing)
            {
                var scratch = args[^1];
                Assert.Equal(new[] { "release", "download", "v0.1.600", "--repo", Repository, "--pattern", "beta-release.json", "--dir", scratch }, args);
                if (failure == "partial-download") File.WriteAllText(Path.Combine(scratch, "beta-release.json.partial"), "incomplete");
                if (failure is not null) return 1;
                File.WriteAllBytes(Path.Combine(scratch, "beta-release.json"), published!);
            }
            else
            {
                Assert.Equal(new[] { "release", "upload", "v0.1.600", Destination, "--repo", Repository }, args);
                if (failure is not null || published is not null) return 1;
                published = File.ReadAllBytes(Destination);
            }
            return 0;
        }
        Assert.Equal(error is null ? 0 : 2, ReleaseManifestCommand.Run(Args("--publish"), output, Gh));
        if (error is not null) Assert.Contains(error, output.ToString());
        Assert.Equal(1, calls);
        Assert.Equal(existing || error is not null ? before : expected, published);
        Assert.Empty(Directory.GetDirectories(folder, "beta-manifest-*"));
    }

    [Theory]
    [InlineData("duplicate", "multiple")]
    [InlineData("unfinished", "not uploaded")]
    [InlineData("filename", "named beta-release.json")]
    public void Unsafe_publication_is_refused_without_calling_github(string change, string reason)
    {
        var release = Release(); var assets = release["assets"]!.AsArray();
        assets.Add(new JsonObject { ["name"] = "beta-release.json", ["state"] = "new" });
        if (change == "duplicate") assets.Add(assets[^1]!.DeepClone());
        Write(release);
        var args = Args("--publish"); if (change == "filename") args[^2] = Path.Combine(folder, "wrong.json");
        Assert.Equal(2, ReleaseManifestCommand.Run(args, output, _ => throw new Exception("Unexpected GitHub call")));
        Assert.Contains(reason, output.ToString());
    }

    [Theory]
    [InlineData("[]")]
    [InlineData("{")]
    [InlineData("{}")]
    public void Malformed_input_does_not_overwrite_an_existing_output(string input)
    {
        File.WriteAllText(Input, input); File.WriteAllText(Destination, "untouched");
        Assert.Equal(2, ReleaseManifestCommand.Run(Args(), output));
        Assert.Equal("untouched", File.ReadAllText(Destination));
    }

    [Theory]
    [InlineData("--unknown")]
    [InlineData("--out")]
    [InlineData("--publish", "--publish")]
    [InlineData("--repository", "secret-bearing-input")]
    public void Invalid_options_fail_before_writing_and_do_not_echo_input(params string[] extra)
    {
        Assert.Equal(2, Program.Run(["release-manifest", .. Args(extra)], output));
        Assert.DoesNotContain("secret-bearing-input", output.ToString());
        Assert.False(File.Exists(Destination));
    }

    [Theory]
    [InlineData("missing-option")]
    [InlineData("repository")]
    [InlineData("missing-file")]
    [InlineData("output-directory")]
    public void Missing_required_options_invalid_repository_and_io_errors_fail_explicitly(string change)
    {
        var args = Args();
        if (change == "missing-option") args = args[2..];
        if (change == "repository") args[3] = "../foreign/repo";
        if (change == "missing-file") File.Delete(Input);
        if (change == "output-directory") Directory.CreateDirectory(Destination);
        Assert.Equal(2, ReleaseManifestCommand.Run(args, output));
        Assert.Contains("release-manifest:", output.ToString());
        Assert.False(File.Exists(Destination));
    }

    public void Dispose() { output.Dispose(); Directory.Delete(folder, recursive: true); }
}
