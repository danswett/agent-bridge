using AgentBridge.Host.Delivery;
using Xunit;

namespace AgentBridge.Host.Delivery.Tests;

public sealed class WorkerMcpSchemaTests : IDisposable
{
    readonly string home = Directory.CreateTempSubdirectory("worker-mcp-schema-").FullName;

    public void Dispose() => Directory.Delete(home, recursive: true);

    WorkerMcp.Result Read(string? json)
    {
        if (json is not null) { File.WriteAllText(Path.Combine(home, WorkerMcp.File), json); }
        return WorkerMcp.For(home, new Dictionary<string, IReadOnlyList<string>> { ["review"] = ["kept"] }, "review");
    }

    [Theory]
    [InlineData("""[{"mcpServers":{"private-server":{}}}]""")]
    [InlineData("null")]
    [InlineData("\"private-value\"")]
    [InlineData("""{"mcpServers":[{"private-server":{}}]}""")]
    [InlineData("""{"mcpServers":null,"private-value":"private-value"}""")]
    [InlineData("""{"mcpServers":"private-value"}""")]
    [InlineData("""{"mcpServers":{broken private-value""")]
    public void An_unreadable_server_list_refuses_without_returning_launch_arguments_or_private_data(string json)
    {
        var result = Read(json);

        Assert.Equal("could not read the MCP server list to narrow it for this role; nothing was started", result.Refusal);
        Assert.Empty(result.Arguments);
        Assert.Equal(0, result.Disabled);
        Assert.Equal(0, result.Kept);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("{}")]
    [InlineData("""{"otherSetting":true}""")]
    [InlineData("""{"mcpServers":{}}""")]
    public void An_absent_or_valid_empty_server_list_still_disables_the_built_ins(string? json)
    {
        var result = Read(json);

        Assert.Null(result.Refusal);
        Assert.Equal(["--disable-builtin-mcps"], result.Arguments);
        Assert.Equal(0, result.Disabled);
        Assert.Equal(0, result.Kept);
    }

    [Fact]
    public void A_valid_list_keeps_role_filtering_comments_and_trailing_commas()
    {
        var result = Read("""
            {
                // The definitions are opaque to the launch planner.
                "mcpServers": {
                    "kept": {"command":"not-run"},
                    "disabled": {"command":"also-not-run"},
                },
            }
            """);

        Assert.Null(result.Refusal);
        Assert.Equal(["--disable-mcp-server", "disabled", "--disable-builtin-mcps"], result.Arguments);
        Assert.Equal(1, result.Disabled);
        Assert.Equal(1, result.Kept);
    }
}
