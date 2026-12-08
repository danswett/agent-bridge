using System.Text.Json;
using AgentBridge.Host;
using AgentBridge.Host.Fleet;
using AgentBridge.Local;
using AgentBridge.Protocol;
using Xunit;

public sealed class FleetOptionsCommandsTests
{
    const string Device = "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa";
    static readonly string[] Args = ["fleet", "options", "--target", Device, "--json"];
    static JsonElement Reply(string machine = Device) => JsonSerializer.SerializeToElement(new
    {
        result = "found", machine, fleetScope = "account", privateText = "must not escape",
        launch = new FleetLaunchOffer(1, true, [new("copilot", ["gpt-6.1-sol"], ["high"], [])], [new("repo")]),
    }, ProtocolJson.Options);

    [Fact]
    public async Task The_native_command_only_authenticates_and_reads_the_exact_target_with_no_launch_or_private_output()
    {
        using var output = new StringWriter();
        using var error = new StringWriter();
        var calls = new List<string>();
        var code = await FleetOptionsCommands.ExecuteAsync(Args, output, error, "fixture-credential", (op, data) =>
        {
            calls.Add(op);
            if (op == FleetList.Op)
            {
                var request = JsonSerializer.SerializeToElement(data);
                Assert.Equal(Device, request.GetProperty("launchOptions").GetString());
                Assert.True(request.GetProperty("fresh").GetBoolean());
            }
            return Task.FromResult(op == FleetList.Op ? Reply() : JsonSerializer.SerializeToElement(new { }));
        });
        Assert.Equal(0, code);
        Assert.Equal([Ops.Hello, AgentProtocol.Hello, FleetList.Op], calls);
        Assert.Equal("found", JsonDocument.Parse(output.ToString()).RootElement.GetProperty("result").GetString());
        Assert.DoesNotContain("must not escape", output.ToString());
        Assert.Empty(error.ToString());
    }

    [Theory]
    [InlineData("unavailable")]
    [InlineData("wrongTarget")]
    [InlineData("missingCredential")]
    [InlineData("missingOffer")]
    public async Task Refusals_and_malformed_replies_never_become_success_or_leak_error_text(string condition)
    {
        using var output = new StringWriter();
        using var error = new StringWriter();
        var code = await FleetOptionsCommands.ExecuteAsync(Args, output, error, condition == "missingCredential" ? null : "fixture", (op, _) =>
        {
            if (op != FleetList.Op) { return Task.FromResult(JsonSerializer.SerializeToElement(new { })); }
            if (condition == "unavailable") { throw new HostErrorException("refused: private token path"); }
            return Task.FromResult(condition == "missingOffer" ? JsonSerializer.SerializeToElement(new { result = "found", machine = Device }) : Reply(new string('b', 32)));
        });
        Assert.Equal(condition is "missingCredential" or "unavailable" ? 5 : 6, code);
        Assert.DoesNotContain("found", output.ToString());
        Assert.DoesNotContain("private", output.ToString() + error);
    }

    [Theory]
    [InlineData("--name")]
    [InlineData("bad-id")]
    [InlineData("duplicate")]
    public async Task Invalid_selectors_are_refused_before_any_connection(string selector)
    {
        using var output = new StringWriter();
        using var error = new StringWriter();
        IReadOnlyList<string> args = selector == "duplicate" ? [.. Args, "--target", Device] : ["fleet", "options", "--target", selector];
        Assert.Equal(2, await FleetOptionsCommands.ExecuteAsync(args, output, error, "fixture", (_, _) => throw new Xunit.Sdk.XunitException("unexpected connection")));
        Assert.Empty(output.ToString());
    }
}
