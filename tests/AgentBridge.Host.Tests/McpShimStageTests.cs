using System.Security.Cryptography;
using System.Text.Json;
using AgentBridge.Host;
using AgentBridge.Host.Delivery.Staging;
using Xunit;

// #7455 P2: an installed host registers a private copy of the MCP shim, outside the installation, and points it at itself.
public sealed class McpShimStageTests : IDisposable
{
    readonly string root = Path.Combine(Path.GetTempPath(), "ab-mcp-stage-" + Guid.NewGuid().ToString("N"));
    string Install => Path.Combine(root, "AgentBridgeApp");
    string Current => Path.Combine(Install, "current");
    string Profile => Path.Combine(root, "profiles", "default");
    readonly List<string> problems = [];

    public McpShimStageTests()
    {
        Directory.CreateDirectory(Current);
        Directory.CreateDirectory(Profile);
        File.WriteAllText(Path.Combine(Install, "Update.exe"), "fixture");
        File.WriteAllText(Path.Combine(Current, "agent-bridge-host.exe"), "host exe");
        File.WriteAllText(Path.Combine(Current, "agent-bridge-host.dll"), "host dll");
        File.WriteAllText(Path.Combine(Current, "agent-bridge-mcp.exe"), "shim one");
    }

    public void Dispose() => Directory.Delete(root, true);

    McpCommand Prepare(string? folder = null, params string[] keep) => McpShimStage.Prepare(Profile, folder ?? Current, keep, problems.Add);

    static string Hex(string text) => Convert.ToHexStringLower(SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(text)));

    [Fact]
    public void An_installed_host_registers_a_private_hash_named_copy_of_the_shim_pointed_at_itself()
    {
        var command = Prepare();

        var folder = Path.Combine(Profile, "runtime", "mcp");
        var pointer = Path.Combine(folder, McpShimStage.PointerFile);
        Assert.Equal(Path.Combine(folder, Hex("shim one"), "agent-bridge-mcp.exe"), command.Command);
        Assert.Equal(["--pointer", pointer, "--install", Install], command.Args);
        Assert.Equal("shim one", File.ReadAllText(command.Command));
        Assert.True(PrivateFolder.IsPrivate(folder));
        using var written = JsonDocument.Parse(File.ReadAllBytes(pointer));
        Assert.Equal(Path.Combine(Current, "agent-bridge-host.exe"), written.RootElement.GetProperty("host").GetString());
        var hashes = written.RootElement.GetProperty("sha256");
        Assert.Equal(Hex("host exe"), hashes.GetProperty("agent-bridge-host.exe").GetString());
        Assert.Equal(Hex("host dll"), hashes.GetProperty("agent-bridge-host.dll").GetString());
        Assert.Empty(problems);
        Assert.Empty(Directory.GetFiles(Path.GetDirectoryName(command.Command)!, "*.tmp"));
    }

    [Fact]
    public void A_slots_host_names_the_installation_above_the_slots_and_anything_uninstalled_registers_itself()
    {
        var slot = Path.Combine(Install, "slots", "1.2.3-" + new string('a', 64));
        Directory.CreateDirectory(slot);
        foreach (var file in Directory.GetFiles(Current)) { File.Copy(file, Path.Combine(slot, Path.GetFileName(file))); }
        Assert.Equal(Install, Prepare(slot).Args[^1]);

        var build = Path.Combine(root, "bin");
        Directory.CreateDirectory(build);
        Assert.Equal(Path.Combine(build, "agent-bridge-host.exe"), Prepare(build).Command);
        Assert.Equal(["mcp"], Prepare(build).Args);
        File.Delete(Path.Combine(Install, "Update.exe"));
        Assert.Equal(["mcp"], Prepare().Args);
    }

    [Fact]
    public void A_copy_that_does_not_match_its_name_is_never_used_or_overwritten()
    {
        var copy = Prepare().Command;
        File.WriteAllText(copy, "tampered");

        var command = Prepare();

        Assert.Equal(Path.Combine(Current, "agent-bridge-host.exe"), command.Command);
        Assert.Equal(["mcp"], command.Args);
        Assert.Equal("tampered", File.ReadAllText(copy));
        Assert.Contains(problems, p => p.Contains("does not match its name"));
    }

    [Fact]
    public void An_older_copy_goes_unless_a_registration_still_names_it()
    {
        var first = Prepare().Command;
        File.WriteAllText(Path.Combine(Current, "agent-bridge-mcp.exe"), "shim two");
        var second = Prepare(null, $$$"""{"entry":{"command":{{{JsonSerializer.Serialize(first)}}}}}""").Command;
        Assert.True(File.Exists(first));
        Assert.True(File.Exists(second));

        File.WriteAllText(Path.Combine(Current, "agent-bridge-mcp.exe"), "shim three");
        var third = Prepare().Command;

        Assert.False(Directory.Exists(Path.GetDirectoryName(first)));
        Assert.False(Directory.Exists(Path.GetDirectoryName(second)));
        Assert.True(File.Exists(third));
    }
}
