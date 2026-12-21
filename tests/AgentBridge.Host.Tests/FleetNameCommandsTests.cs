using System.Text.Json;
using AgentBridge.Host;
using AgentBridge.Local;
using Xunit;

public sealed class FleetNameCommandsTests
{
    [Theory]
    [InlineData("present", "Another live session uses this label")]
    [InlineData("absent", "No duplicate was found")]
    [InlineData("unknown", "Duplicate status is unknown")]
    [InlineData(null, "Duplicate status is unknown")]
    [InlineData("future-value", "Duplicate status is unknown")]
    [InlineData(42, "Duplicate status is unknown")]
    public async Task Disclosure_precedes_save_and_only_confirmed_saves_show_the_duplicate_result(object? status, string notice)
    {
        using var output = new StringWriter();
        using var error = new StringWriter();
        var reply = status is null
            ? JsonSerializer.SerializeToElement(new { id = "s1", name = "Public role" })
            : JsonSerializer.SerializeToElement(new { id = "s1", name = "Public role", duplicateStatus = status });
        var calls = 0;
        await FleetNameCommands.RenameAsync("s1", " Public role ", () =>
        {
            calls++;
            Assert.Contains("The relay sees this label.", error.ToString());
            Assert.DoesNotContain("Saved label", error.ToString());
            Assert.DoesNotContain(notice, error.ToString());
            Assert.Empty(output.ToString());
            return Task.FromResult(reply);
        }, output, error);
        Assert.Equal(1, calls);
        Assert.Equal(reply.GetRawText() + output.NewLine, output.ToString());
        Assert.Contains("Saved label. " + notice, error.ToString());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Failed_saves_never_print_a_saved_result_or_duplicate_warning(bool hostRefusal)
    {
        using var output = new StringWriter();
        using var error = new StringWriter();
        Exception failure = hostRefusal ? new HostErrorException("refused") : new IOException("save failed");
        var actual = await Record.ExceptionAsync(() => FleetNameCommands.RenameAsync("s1", "Public role",
            () => Task.FromException<JsonElement>(failure), output, error));
        Assert.Same(failure, actual);
        Assert.Contains("The relay sees this label.", error.ToString());
        Assert.DoesNotContain("Saved", error.ToString());
        Assert.DoesNotContain("Another live session", error.ToString());
        Assert.Empty(output.ToString());
    }

    [Theory]
    [InlineData("{}")]
    [InlineData("null")]
    [InlineData("{\"id\":\"other\",\"name\":\"Public role\",\"duplicateStatus\":\"present\"}")]
    [InlineData("{\"id\":\"s1\",\"name\":\"other\",\"duplicateStatus\":\"present\"}")]
    [InlineData("{\"id\":\"s1\",\"name\":42,\"duplicateStatus\":\"present\"}")]
    public async Task Malformed_or_mismatched_acknowledgments_never_claim_the_requested_label_was_saved(string json)
    {
        using var output = new StringWriter();
        using var error = new StringWriter();
        var reply = JsonSerializer.Deserialize<JsonElement>(json);
        await Assert.ThrowsAsync<InvalidDataException>(() => FleetNameCommands.RenameAsync("s1", "Public role",
            () => Task.FromResult(reply), output, error));
        Assert.DoesNotContain("Saved", error.ToString());
        Assert.DoesNotContain("Another live session", error.ToString());
        Assert.Empty(output.ToString());
    }

    [Fact]
    public async Task Clearing_is_explicit_and_never_uses_session_content_as_a_label()
    {
        using var output = new StringWriter();
        using var error = new StringWriter();
        await FleetNameCommands.RenameAsync("s1", "  ", () => Task.FromResult(JsonSerializer.SerializeToElement(
            new { id = "s1", name = "", duplicateStatus = "absent", title = "Private title", workspace = "Private folder" })),
            output, error);
        Assert.Contains("Label cleared.", error.ToString());
        Assert.DoesNotContain("Private", error.ToString());
    }
}
