using System.Text.Json;
using AgentBridge.QualityBootstrap;

namespace AgentBridge.Quality.Tests;

public class BootstrapArtifactPinTests
{
    static string Pin(object? commit, object? sha256, int version = 1) =>
        JsonSerializer.Serialize(new { schemaVersion = version, commit, sha256 });

    [Fact]
    public void A_complete_pin_preserves_the_exact_published_tuple()
    {
        var pin = BootstrapArtifactPin.Parse(Pin(new string('a', 40), new string('b', 64)));
        Assert.Equal(new string('a', 40), pin.Commit);
        Assert.Equal(new string('b', 64), pin.Sha256);
    }

    [Theory]
    [InlineData(null, "pin-missing")]
    [InlineData("", "pin-malformed")]
    [InlineData("short", "pin-malformed")]
    [InlineData("uppercase", "pin-malformed")]
    [InlineData("newline", "pin-malformed")]
    public void Empty_or_malformed_fields_never_create_a_usable_pin(string? value, string cause)
    {
        var commit = value switch { "uppercase" => new string('A', 40), "newline" => new string('a', 40) + "\n", _ => value };
        var hash = value switch { "uppercase" => new string('B', 64), "newline" => new string('b', 64) + "\n", _ => value };
        Assert.Equal(cause, Assert.Throws<BootstrapRefusal>(() =>
            BootstrapArtifactPin.Parse(Pin(commit, new string('b', 64)))).Cause);
        Assert.Equal(cause, Assert.Throws<BootstrapRefusal>(() =>
            BootstrapArtifactPin.Parse(Pin(new string('a', 40), hash))).Cause);
    }

    [Theory]
    [InlineData("")]
    [InlineData("null")]
    [InlineData("[]")]
    [InlineData("{}")]
    [InlineData("""{"schemaVersion":2}""")]
    [InlineData("""{"schemaVersion":"1"}""")]
    [InlineData("""{"schemaVersion":1,"schemaVersion":1}""")]
    [InlineData("""{"schemaVersion":1,"url":"https://untrusted.invalid"}""")]
    public void Malformed_or_ambiguous_documents_refuse_with_a_named_cause(string json) =>
        Assert.Equal("pin-malformed", Assert.Throws<BootstrapRefusal>(() => BootstrapArtifactPin.Parse(json)).Cause);

    [Theory]
    [InlineData("name")]
    [InlineData("commit")]
    [InlineData("sha256")]
    public void Escapes_that_are_not_text_refuse_as_malformed_pins(string field)
    {
        // JsonDocument.Parse accepts half a surrogate pair; only reading the text throws.
        var json = Pin(new string('a', 40), new string('b', 64));
        json = field switch
        {
            "name" => json.Replace("\"schemaVersion\":1", "\"schemaVersion\":1,\"\\uD800\":1", StringComparison.Ordinal),
            "commit" => json.Replace(new string('a', 40), "\\uD800", StringComparison.Ordinal),
            _ => json.Replace(new string('b', 64), "\\uD800", StringComparison.Ordinal)
        };
        Assert.Equal("pin-malformed", Assert.Throws<BootstrapRefusal>(() => BootstrapArtifactPin.Parse(json)).Cause);
    }

    [Fact]
    public void Missing_files_and_missing_values_fail_closed()
    {
        Assert.Equal("pin-missing", Assert.Throws<BootstrapRefusal>(() =>
            BootstrapArtifactPin.Load(Path.Combine(AppContext.BaseDirectory, Guid.NewGuid().ToString(), "pin.json"))).Cause);
        Assert.Equal("pin-missing", Assert.Throws<BootstrapRefusal>(() =>
            BootstrapArtifactPin.Parse("""{"schemaVersion":1}""")).Cause);
        Assert.Equal("pin-malformed", Assert.Throws<BootstrapRefusal>(() =>
            BootstrapArtifactPin.Parse(Pin(42, new string('b', 64)))).Cause);
    }

    [Theory]
    [InlineData("version")]
    [InlineData("duplicate")]
    [InlineData("unknown")]
    public void Ambiguous_or_unsupported_complete_tuples_are_not_accepted(string scenario)
    {
        var json = Pin(new string('a', 40), new string('b', 64));
        json = scenario switch
        {
            "version" => json.Replace("\"schemaVersion\":1", "\"schemaVersion\":2", StringComparison.Ordinal),
            "duplicate" => json.Replace("\"schemaVersion\":1", "\"schemaVersion\":1,\"schemaVersion\":1", StringComparison.Ordinal),
            _ => json.Replace("\"schemaVersion\":1", "\"schemaVersion\":1,\"url\":\"https://untrusted.invalid\"", StringComparison.Ordinal)
        };
        Assert.Equal("pin-malformed", Assert.Throws<BootstrapRefusal>(() => BootstrapArtifactPin.Parse(json)).Cause);
    }

    [Fact]
    public void Unreadable_pin_paths_are_explicit_io_refusals()
    {
        var folder = Fixture.ScratchFolder();
        try { Assert.Equal("io", Assert.Throws<BootstrapRefusal>(() => BootstrapArtifactPin.Load(folder)).Cause); }
        finally { Directory.Delete(folder); }
    }

    [Theory]
    [InlineData("")]
    [InlineData("pin\0.json")]
    public void Invalid_pin_paths_are_explicit_io_refusals(string path) =>
        Assert.Equal("io", Assert.Throws<BootstrapRefusal>(() => BootstrapArtifactPin.Load(path)).Cause);
}
