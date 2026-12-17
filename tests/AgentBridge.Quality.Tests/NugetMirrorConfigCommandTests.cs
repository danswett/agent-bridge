using System.Xml.Linq;

namespace AgentBridge.Quality.Tests;

public class NugetMirrorConfigCommandTests : IDisposable
{
    readonly string folder = Fixture.ScratchFolder();
    string PathFor(string name) => Path.Combine(folder, name);

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("https://synthetic:secret@packagefeedproxy.microsoft.io/feed")]
    public void Missing_or_invalid_environment_source_is_refused_without_disclosure(string? source)
    {
        using var output = new StringWriter();
        Assert.Equal(2, NugetMirrorConfigCommand.Run(
            ["--mode", "ab-ci", "--source-env", "AGENT_BRIDGE_NUGET_SOURCE", "--out", PathFor("refused.config")],
            output, new FailingInput(), _ => source));
        Assert.DoesNotContain("synthetic", output.ToString());
        Assert.Empty(Directory.GetFileSystemEntries(folder));
    }

    // A refusal says which fixed reason it was (Dec 11: a self-hosted runner without the variable failed 34 shards as
    // "invalid options/source or unreadable input/unwritable new output"), never the source or a path.
    [Theory]
    [InlineData(null, "source-unset")]
    [InlineData(" ", "source-unset")]
    [InlineData("not a url", "source-invalid")]
    [InlineData("https://synthetic:secret@packagefeedproxy.microsoft.io/feed", "source-not-pinned-mirror")]
    [InlineData("https://other.example/feed", "source-not-pinned-mirror")]
    public void A_refusal_names_its_fixed_reason_only(string? source, string reason)
    {
        using var output = new StringWriter();
        Assert.Equal(2, NugetMirrorConfigCommand.Run(
            ["--mode", "ab-ci", "--source-env", "AGENT_BRIDGE_NUGET_SOURCE", "--out", PathFor("refused.config")],
            output, new FailingInput(), _ => source));
        Assert.Equal($"nuget-mirror-config: refused ({reason}); nothing written.", output.ToString().Trim());
        Assert.Empty(Directory.GetFileSystemEntries(folder));
    }

    [Fact]
    public void Existing_output_and_bad_options_name_their_reason()
    {
        File.WriteAllText(PathFor("taken.config"), "x");
        using var output = new StringWriter();
        Assert.Equal(2, NugetMirrorConfigCommand.Run(["--out", PathFor("taken.config")], output, new StringReader("https://mirror.example/feed")));
        Assert.Equal("nuget-mirror-config: refused (output-exists); nothing written.", output.ToString().Trim());
        Assert.Equal("x", File.ReadAllText(PathFor("taken.config")));
        using var bad = new StringWriter();
        Assert.Equal(2, NugetMirrorConfigCommand.Run(["--mode", "other", "--out", PathFor("a.config")], bad, new FailingInput()));
        Assert.Equal("nuget-mirror-config: refused (options); nothing written.", bad.ToString().Trim());
    }

    [Theory]
    [InlineData("--source-env", "OTHER_VARIABLE")]
    [InlineData("--source-env", "AGENT_BRIDGE_NUGET_SOURCE", "--source-file", "fixture")]
    public void Environment_source_is_allow_listed_and_cannot_mix_input_channels(params string[] args)
    {
        Assert.Equal(2, NugetMirrorConfigCommand.Run(["--out", PathFor("refused.config"), .. args],
            new StringWriter(), new FailingInput(), _ => throw new InvalidOperationException("Environment must not be read.")));
        Assert.Empty(Directory.GetFileSystemEntries(folder));
    }

    [Theory]
    [InlineData("HTTPS://Mirror.example/a%2fb?feed=x&other=\"quoted\"")]
    [InlineData("file:///C:/synthetic-packages")]
    [InlineData(@"C:\synthetic-packages")]
    public void Generic_mode_keeps_raw_source_and_clears_package_and_audit_sources(string source)
    {
        var path = PathFor(Path.Combine("nested", "nuget.config"));
        var output = new StringWriter();
        Assert.Equal(0, NugetMirrorConfigCommand.Run(["--out", path], output, new StringReader(source)));
        var root = XDocument.Load(path).Root!;
        Assert.Equal(["packageSources", "auditSources"], root.Elements().Select(e => e.Name.LocalName));
        AssertSources(root, source);
        Assert.DoesNotContain(source, output.ToString());
    }

    [Theory]
    [InlineData("")]
    [InlineData("synthetic-feed")]
    [InlineData("../relative-feed")]
    [InlineData("https://mirror.example/\u0001")]
    public void Invalid_generic_sources_fail_without_echoing_input_or_writing_files(string source)
        => AssertRefused(source);

    [Fact]
    public void Ab_ci_normalizes_the_uri_and_pins_the_complete_committed_trust_policy()
    {
        const string source = "HTTPS://PACKAGEFEEDPROXY.MICROSOFT.IO/a/../nuget/v3/index.json";
        var path = PathFor("strict.config");
        Assert.Equal(0, NugetMirrorConfigCommand.Run(["--mode", "ab-ci", "--out", path],
            new StringWriter(), new StringReader(source)));
        var root = XDocument.Load(path).Root!;
        Assert.Equal(["config", "packageSources", "auditSources", "fallbackPackageFolders", "trustedSigners"],
            root.Elements().Select(e => e.Name.LocalName));
        var setting = Assert.Single(root.Element("config")!.Elements());
        Assert.Equal("signatureValidationMode", setting.Attribute("key")!.Value);
        Assert.Equal("require", setting.Attribute("value")!.Value);
        AssertSources(root, "https://packagefeedproxy.microsoft.io/nuget/v3/index.json");
        Assert.Equal(["clear"], root.Element("fallbackPackageFolders")!.Elements().Select(e => e.Name.LocalName));
        var repository = Assert.Single(root.Element("trustedSigners")!.Elements());
        Assert.Equal("repository", repository.Name.LocalName);
        Assert.Equal("nuget.org", repository.Attribute("name")!.Value);
        Assert.Equal("https://api.nuget.org/v3/index.json", repository.Attribute("serviceIndex")!.Value);
        var certificates = repository.Elements().ToArray();
        Assert.Equal([
            "1F4B311D9ACC115C8DC8018B5A49E00FCE6DA8E2855F9F014CA6F34570BC482D",
            "5A2901D6ADA3D18260B9C6DFE2133C95D74B9EEF6AE0E5DC334C8454D1477DF4",
            "0E5F38F57DC1BCC806D8494F4F90FBCEDD988B46760709CBEEC6F4219AA6157D"],
            certificates.Select(c => c.Attribute("fingerprint")!.Value));
        Assert.All(certificates, c =>
        {
            Assert.Equal("certificate", c.Name.LocalName);
            Assert.Equal("SHA256", c.Attribute("hashAlgorithm")!.Value);
            Assert.Equal("false", c.Attribute("allowUntrustedRoot")!.Value);
        });
    }

    [Theory]
    [InlineData("")]
    [InlineData("http://packagefeedproxy.microsoft.io/feed")]
    [InlineData("https://mirror.example/feed")]
    [InlineData("https://packagefeedproxy.microsoft.io.evil.example/feed")]
    [InlineData("https://evil.example/packagefeedproxy.microsoft.io/feed")]
    [InlineData("https://synthetic:fake@packagefeedproxy.microsoft.io/feed")]
    [InlineData("https://packagefeedproxy.microsoft.io@evil.example/feed")]
    [InlineData("https://packagefeedproxy.microsoft.io:443/feed")]
    [InlineData("https://packagefeedproxy.microsoft.io:8443/feed")]
    [InlineData("https://packagefeedproxy.microsoft.io/feed?q=synthetic")]
    [InlineData("https://packagefeedproxy.microsoft.io/feed#synthetic")]
    [InlineData("https://packagefeedproxy.microsoft.io/feed?")]
    [InlineData("https://packagefeedproxy.microsoft.io/feed#")]
    [InlineData(@"https://packagefeedproxy.microsoft.io\@evil.example/feed")]
    [InlineData("https://packagefeedproxy.microsoft.io./feed")]
    public void Ab_ci_rejects_untrusted_authorities_and_uri_components_without_disclosing_them(string source)
        => AssertRefused(source, "ab-ci");

    [Fact]
    public void Program_routes_fixture_input_without_catalog_or_comma_merging_and_never_overwrites()
    {
        var input = PathFor("source,fixture.txt");
        var path = PathFor("output,fixture.config");
        File.WriteAllText(input, "https://mirror.example/feed?x=a&y=b");
        string[] args = ["nuget-mirror-config", "--source-file", input, "--out", path];
        var output = new StringWriter();
        Assert.Equal(0, Program.Run(args, output));
        var saved = File.ReadAllText(path);
        Assert.Contains("&amp;", saved);
        Assert.Equal(2, Program.Run(args, output));
        Assert.Equal(saved, File.ReadAllText(path));
        Assert.DoesNotContain("https://mirror.example", output.ToString());
    }

    [Theory]
    [InlineData("--source", "https://synthetic:fake@mirror.example/feed")]
    [InlineData("--mode", "unknown")]
    [InlineData("--mode", "generic", "--mode", "generic")]
    [InlineData("--out", "")]
    [InlineData("--out")]
    [InlineData("--source-file", "--out")]
    public void Malformed_options_fail_closed_without_echoing_arguments(params string[] args)
    {
        var output = new StringWriter();
        Assert.Equal(2, NugetMirrorConfigCommand.Run(["--out", PathFor("refused.config"), .. args],
            output, new StringReader("https://mirror.example/feed")));
        Assert.StartsWith("nuget-mirror-config:", output.ToString());
        Assert.DoesNotContain("synthetic", output.ToString());
        Assert.Empty(Directory.GetFileSystemEntries(folder));
    }

    [Fact]
    public void Missing_input_unwritable_output_and_duplicate_options_fail_explicitly()
    {
        var output = new StringWriter();
        var path = PathFor("missing.config");
        Assert.Equal(2, NugetMirrorConfigCommand.Run(["--source-file", PathFor("absent"), "--out", path], output));
        Assert.False(File.Exists(path));
        Assert.Equal(2, NugetMirrorConfigCommand.Run(["--out", folder], output, new StringReader("https://mirror.example/feed")));
        Assert.Equal(2, NugetMirrorConfigCommand.Run(["--out", path, "--out", path], output));
        Assert.Contains("nuget-mirror-config:", output.ToString());
    }

    [Fact]
    public void Standalone_help_documents_the_safe_input_interface()
    {
        var output = new StringWriter();
        Assert.Equal(0, NugetMirrorConfigCommand.Run(["--help"], output));
        Assert.Contains("--source-file", output.ToString());
        Assert.Contains("stdin", output.ToString());
        Assert.Empty(Directory.GetFileSystemEntries(folder));
    }

    [Fact]
    public void Input_io_exceptions_never_disclose_their_message()
    {
        var output = new StringWriter();
        Assert.Equal(2, NugetMirrorConfigCommand.Run(["--out", PathFor("refused.config")], output, new FailingInput()));
        Assert.DoesNotContain("synthetic-secret", output.ToString());
        Assert.False(File.Exists(PathFor("refused.config")));
    }

    sealed class FailingInput() : StringReader("")
    {
        public override string ReadToEnd() => throw new IOException("synthetic-secret");
    }

    void AssertRefused(string source, string mode = "generic")
    {
        var path = PathFor("refused.config");
        var output = new StringWriter();
        Assert.Equal(2, NugetMirrorConfigCommand.Run(["--mode", mode, "--out", path], output, new StringReader(source)));
        Assert.StartsWith("nuget-mirror-config:", output.ToString());
        if (source.Length > 0) Assert.DoesNotContain(source, output.ToString());
        Assert.False(File.Exists(path));
    }

    static void AssertSources(XElement root, string source)
    {
        foreach (var section in new[] { "packageSources", "auditSources" })
        {
            var entries = root.Element(section)!.Elements().ToArray();
            Assert.Equal(["clear", "add"], entries.Select(e => e.Name.LocalName));
            Assert.Equal("mirror", entries[1].Attribute("key")!.Value);
            Assert.Equal(source, entries[1].Attribute("value")!.Value);
        }
    }

    public void Dispose() => Fixture.Delete(folder);
}
