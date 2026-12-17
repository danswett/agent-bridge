using System.Text.Json;
using AgentBridge.Host;
using Xunit;

// #7456: agent-bridge-host feedback-check answers allow (exit 0) or block <code> (exit 1), and fails closed.
public sealed class PublicFeedbackCheckCommandTests
{
    static string Json(string title) => JsonSerializer.Serialize(new Dictionary<string, object>
    {
        ["title"] = title,
        ["body"] = "Version: 0.1.13747\nArea: updates\nReport: fb-12",
        ["labels"] = new[] { "bug" },
        ["repro"] = new[] { "Open the app." },
        ["reportId"] = "fb-12",
    });

    static (int Code, string Out) Run(string[] arguments, Dictionary<string, string> files)
    {
        var (output, error) = (new StringWriter(), new StringWriter());
        var code = PublicFeedbackCheckCommand.Run(arguments, output, error, path => files.TryGetValue(path, out var text) ? text : throw new FileNotFoundException());
        return (code, output.ToString().Trim());
    }

    [Fact]
    public void Allowed_text_exits_0_and_blocked_text_names_its_code()
    {
        Assert.Equal((0, "allow"), Run(["feedback-check", "--file", "t.json"], new() { ["t.json"] = Json("App closes on start") }));
        Assert.Equal((1, "block name"), Run(["feedback-check", "--file", "t.json", "--deny", "d.txt"],
            new() { ["t.json"] = Json("Reported by someone"), ["d.txt"] = "nobody\nsomeone\n" }));
    }

    // This machine's own name and user are always denied, with or without a list.
    [Fact]
    public void This_machines_own_name_is_always_denied()
    {
        Assert.Equal((1, "block name"), Run(["feedback-check", "--file", "t.json"], new() { ["t.json"] = Json($"Crash on {Environment.MachineName}") }));
        Assert.Equal((1, "block name"), Run(["feedback-check", "--file", "t.json"], new() { ["t.json"] = Json($"Crash for {Environment.UserName}") }));
    }

    [Theory]
    [InlineData("feedback-check")]
    [InlineData("feedback-check --file")]
    [InlineData("feedback-check --file t.json --other x")]
    [InlineData("feedback-check --file t.json --file t.json")]
    public void A_usage_error_blocks(string arguments) =>
        Assert.Equal((1, "block usage"), Run(arguments.Split(' '), new() { ["t.json"] = Json("App closes on start") }));

    [Fact]
    public void A_file_that_cannot_be_read_blocks() =>
        Assert.Equal((1, "block internal"), Run(["feedback-check", "--file", "missing.json"], []));
}
