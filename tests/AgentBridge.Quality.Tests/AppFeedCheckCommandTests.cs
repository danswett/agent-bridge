using System.Security.Cryptography;
using System.Text.Json.Nodes;

namespace AgentBridge.Quality.Tests;

public sealed class AppFeedCheckCommandTests : IDisposable
{
    readonly string folder = Path.Combine(Path.GetTempPath(), "app-feed space," + Guid.NewGuid().ToString("N"));
    readonly StringWriter output = new();
    string Feed => Path.Combine(folder, "feed.json");
    const string Version = "0.1.600-beta.2+build.3";
    public AppFeedCheckCommandTests() => Directory.CreateDirectory(folder);
    string[] Args(string channel = "win", string types = "Full") =>
        ["--feed", Feed, "--channel", channel, "--version", Version, "--dir", folder, "--types", types];

    JsonObject Fixture(string channel = "win", string types = "Full")
    {
        var assets = new JsonArray();
        foreach (var type in types.Split(','))
        {
            var name = $"AgentBridgeApp-{Version}{(channel == "win" ? "" : "-win-arm64")}-{type.ToLowerInvariant()}.nupkg";
            byte[] bytes = type == "Full" ? [1, 3, 7] : [2, 4, 8, 16];
            File.WriteAllBytes(Path.Combine(folder, name), bytes);
            assets.Add(new JsonObject { ["FileName"] = name, ["PackageId"] = "AgentBridgeApp", ["Version"] = Version,
                ["Type"] = type, ["Size"] = bytes.Length, ["SHA256"] = Convert.ToHexString(SHA256.HashData(bytes)) });
        }
        return new JsonObject { ["Assets"] = assets };
    }
    void Write(JsonNode feed) => File.WriteAllText(Feed, feed.ToJsonString());
    void Refused(string[] args, string? reason = null)
    {
        output.GetStringBuilder().Clear();
        Assert.Equal(2, Program.Run(["app-feed-check", .. args], output));
        Assert.Contains("app-feed-check:", output.ToString());
        if (reason is not null) Assert.Contains(reason, output.ToString());
        Assert.DoesNotContain("secret-bearing-input", output.ToString());
    }

    [Theory]
    [InlineData("win", "Full")]
    [InlineData("win", "Full,Delta")]
    [InlineData("win-arm64", "Full")]
    [InlineData("win-arm64", "Delta,Full")]
    [InlineData("win", "Delta")]
    public void Valid_feeds_hash_all_expected_packages_without_mutating_any_file(string channel, string types)
    {
        var feed = Fixture(channel, types);
        foreach (var entry in feed["Assets"]!.AsArray())
        {
            entry!["FileName"] = entry["FileName"]!.GetValue<string>().ToUpperInvariant();
            entry["SHA256"] = entry["SHA256"]!.GetValue<string>().ToLowerInvariant();
        }
        Write(feed);
        File.WriteAllText(Path.Combine(folder, "unrelated.txt"), "not a package");
        var before = Directory.GetFiles(folder).ToDictionary(p => p, File.ReadAllBytes);
        Assert.Equal(0, Program.Run(["app-feed-check", .. Args(channel, types)], output));
        Assert.Contains("valid", output.ToString());
        Assert.Equal(before.Keys.Order(), Directory.GetFiles(folder).Order());
        foreach (var (path, bytes) in before) Assert.Equal(bytes, File.ReadAllBytes(path));
    }

    [Theory]
    [InlineData("missing", "missing")]
    [InlineData("duplicate", "more than once")]
    [InlineData("extra", "outside")]
    [InlineData("channel", "outside")]
    [InlineData("traversal", "outside")]
    [InlineData("PackageId", "metadata")]
    [InlineData("Version", "metadata")]
    [InlineData("Type", "metadata")]
    [InlineData("SHA256", "SHA256")]
    [InlineData("Size", "size")]
    [InlineData("file", "Cannot read")]
    [InlineData("directory", "regular file")]
    [InlineData("delta-bytes", "SHA256")]
    public void Invalid_membership_metadata_or_local_bytes_are_refused(string change, string reason)
    {
        var feed = Fixture("win", "Full,Delta");
        var assets = feed["Assets"]!.AsArray(); var entry = assets[0]!;
        var path = Path.Combine(folder, entry["FileName"]!.GetValue<string>());
        switch (change)
        {
            case "missing": assets.RemoveAt(1); break;
            case "duplicate": var duplicate = entry.DeepClone(); duplicate["FileName"] = entry["FileName"]!.GetValue<string>().ToLowerInvariant(); assets.Add(duplicate); break;
            case "extra": assets.Add(new JsonObject { ["FileName"] = "secret-bearing-input" }); break;
            case "channel": entry["FileName"] = entry["FileName"]!.GetValue<string>().Replace("-full", "-win-arm64-full"); break;
            case "traversal": entry["FileName"] = "..\\secret-bearing-input"; break;
            case "PackageId": entry[change] = "agentbridgeapp"; break;
            case "Version": entry[change] = Version.ToUpperInvariant(); break;
            case "Type": entry[change] = "full"; break;
            case "SHA256": entry[change] = new string('0', 64); break;
            case "Size": entry[change] = "03"; break;
            case "file": File.Delete(path); break;
            case "directory": File.Delete(path); Directory.CreateDirectory(path); break;
            case "delta-bytes": File.WriteAllBytes(Path.Combine(folder, assets[1]!["FileName"]!.GetValue<string>()), [99, 99, 99, 99]); break;
        }
        Write(feed); Refused(Args("win", "Full,Delta"), reason);
    }

    [Theory]
    [InlineData("PackageId")]
    [InlineData("FileName")]
    [InlineData("Version")]
    [InlineData("Type")]
    [InlineData("SHA256")]
    [InlineData("Size")]
    public void Missing_null_and_wrong_kind_fields_never_validate(string field)
    {
        foreach (var kind in new[] { "missing", "null", "object" })
        {
            var feed = Fixture(); var entry = feed["Assets"]![0]!.AsObject();
            if (kind == "missing") entry.Remove(field);
            else entry[field] = kind == "null" ? null : new JsonObject();
            Write(feed); Refused(Args()); output.GetStringBuilder().Clear();
        }
    }

    [Theory]
    [InlineData("\"3\"", true)]
    [InlineData("3.0", true)]
    [InlineData("3e0", true)]
    [InlineData("\"3.0\"", false)]
    [InlineData("4", false)]
    [InlineData("true", false)]
    public void Size_preserves_the_sources_string_representation_comparison(string size, bool valid)
    {
        var feed = Fixture(); feed["Assets"]![0]!["Size"] = JsonNode.Parse(size); Write(feed);
        Assert.Equal(valid ? 0 : 2, Program.Run(["app-feed-check", .. Args()], output));
    }

    [Theory]
    [InlineData("{")]
    [InlineData("[]")]
    [InlineData("{}")]
    [InlineData("{\"Assets\":null}")]
    [InlineData("{\"Assets\":[null]}")]
    [InlineData("{\"Assets\":[],\"Assets\":[]}")]
    public void Malformed_feeds_fail_explicitly(string json) { File.WriteAllText(Feed, json); Refused(Args()); }

    [Fact]
    public void Ambiguous_required_fields_overlong_versions_and_non_directory_roots_are_refused()
    {
        Write(Fixture());
        File.WriteAllText(Feed, File.ReadAllText(Feed).Replace("\"PackageId\":", "\"PackageId\":\"AgentBridgeApp\",\"PackageId\":"));
        Refused(Args(), "duplicates");
        var args = Args(); args[5] = new string('1', 129); Refused(args, "version");
        args = Args(); args[7] = Feed; Refused(args, "regular directory");
    }

    [Theory]
    [InlineData("--channel", "WIN", "channel")]
    [InlineData("--version", "../secret-bearing-input", "version")]
    [InlineData("--version", "01.2.3", "version")]
    [InlineData("--version", "1.2.3-01", "version")]
    [InlineData("--types", "", "Invalid options")]
    [InlineData("--types", "Full,Full", "Types")]
    [InlineData("--types", "full", "Types")]
    [InlineData("--types", "Full,Installer", "Types")]
    [InlineData("--feed", "secret-bearing-input", "Cannot read")]
    [InlineData("--unknown", "secret-bearing-input", "Invalid options")]
    public void Dedicated_parser_refuses_duplicates_unknowns_and_unsafe_bounds(string key, string value, string reason)
    {
        var args = Args();
        var index = Array.IndexOf(args, key);
        if (index >= 0) args[index + 1] = value;
        else args = [.. args, key, value];
        Refused(args, reason);
        Refused([.. Args(), key, value]);
    }

    [Fact]
    public void Route_help_and_missing_or_unreadable_inputs_do_not_require_catalog_or_network()
    {
        foreach (var flag in new[] { "--help", "-h" })
        {
            output.GetStringBuilder().Clear();
            Assert.Equal(0, Program.Run(["app-feed-check", flag], output));
            Assert.Contains("--types", output.ToString());
        }
        output.GetStringBuilder().Clear();
        Assert.Equal(0, Program.Run(["--help"], output));
        Assert.Contains("app-feed-check", output.ToString());
        Refused([]);
        Refused(["--feed"]);
        Refused(Args(), "Cannot read");
        Directory.CreateDirectory(Feed);
        Refused(Args(), "Cannot read");
    }

    public void Dispose() { output.Dispose(); Directory.Delete(folder, recursive: true); }
}
