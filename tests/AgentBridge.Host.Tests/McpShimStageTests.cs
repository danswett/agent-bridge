using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text.Json;
using AgentBridge.Host;
using AgentBridge.Host.Delivery.Staging;
using AgentBridge.Transport.Tests;
using Xunit;

// #7455 P2: an installed host registers a private copy of the MCP shim, outside the installation, and points it at itself.
[System.Runtime.Versioning.SupportedOSPlatform("windows")]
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

    [NotWindowsFact("off Windows the host is registered directly")]
    public void Off_windows_an_installed_host_registers_itself_and_stages_nothing()
    {
        var command = Prepare();

        Assert.Equal(Path.Combine(Current, "agent-bridge-host.exe"), command.Command);
        Assert.Equal(["mcp"], command.Args);
        Assert.False(Directory.Exists(Path.Combine(Profile, "runtime", "mcp")));
        Assert.Empty(problems);
    }

    [WindowsFact("the MCP shim is staged only on Windows")]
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

    [WindowsFact("the MCP shim is staged only on Windows")]
    public void The_pointer_also_names_the_hosts_runtime_copy_so_an_update_need_not_wait_for_or_end_the_mcp_server()
    {
        var copy = Path.Combine(root, "session-console", "ABC123", "agent-bridge-host.exe");
        Directory.CreateDirectory(Path.GetDirectoryName(copy)!);
        File.WriteAllText(copy, "copied exe");
        File.WriteAllText(Path.Combine(Path.GetDirectoryName(copy)!, "agent-bridge-host.dll"), "copied dll");
        File.WriteAllText(Path.Combine(Current, "agent-bridge-host.runtimeconfig.json"), "{}");
        var pointer = Path.Combine(Profile, "runtime", "mcp", McpShimStage.PointerFile);

        McpShimStage.Prepare(Profile, Current, [], problems.Add, () => copy);
        using (var written = JsonDocument.Parse(File.ReadAllBytes(pointer)))
        {
            Assert.Equal(Path.Combine(Current, "agent-bridge-host.exe"), written.RootElement.GetProperty("host").GetString());
            var runtime = written.RootElement.GetProperty("runtime");
            Assert.Equal(copy, runtime.GetProperty("host").GetString());
            // The installed files' hashes (and its startup configuration's), never the copy's own: a copy altered before it was staged cannot vouch for itself.
            Assert.Equal(Hex("host exe"), runtime.GetProperty("sha256").GetProperty("agent-bridge-host.exe").GetString());
            Assert.Equal(Hex("host dll"), runtime.GetProperty("sha256").GetProperty("agent-bridge-host.dll").GetString());
            Assert.Equal(Hex("{}"), runtime.GetProperty("sha256").GetProperty("agent-bridge-host.runtimeconfig.json").GetString());
        }

        // No copy (it could not be prepared): the pointer names only the installed host, as before.
        McpShimStage.Prepare(Profile, Current, [], problems.Add, () => null);
        using (var written = JsonDocument.Parse(File.ReadAllBytes(pointer))) { Assert.False(written.RootElement.TryGetProperty("runtime", out _)); }
        Assert.Empty(problems);
    }

    [WindowsFact("the MCP shim is staged only on Windows")]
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

    [WindowsFact("the MCP shim is staged only on Windows")]
    public void A_copy_that_does_not_match_its_name_or_that_others_may_write_is_replaced_and_one_that_cannot_be_is_never_used()
    {
        var copy = Prepare().Command;
        File.WriteAllText(copy, "tampered");
        Assert.Equal(copy, Prepare().Command);
        Assert.Equal("shim one", File.ReadAllText(copy));

        var security = new FileInfo(copy).GetAccessControl();
        security.AddAccessRule(new FileSystemAccessRule(new SecurityIdentifier(WellKnownSidType.BuiltinUsersSid, null), FileSystemRights.Write, AccessControlType.Allow));
        new FileInfo(copy).SetAccessControl(security);
        Assert.Equal(copy, Prepare().Command);
        Assert.DoesNotContain(new FileInfo(copy).GetAccessControl().GetAccessRules(true, true, typeof(SecurityIdentifier)).Cast<FileSystemAccessRule>(),
            r => !r.IdentityReference.Equals(WindowsIdentity.GetCurrent().User));
        Assert.Empty(problems);

        File.WriteAllText(copy, "tampered");
        using (new FileStream(copy, FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            var command = Prepare();
            Assert.Equal(Path.Combine(Current, "agent-bridge-host.exe"), command.Command);
            Assert.Equal(["mcp"], command.Args);
        }
        Assert.Equal("tampered", File.ReadAllText(copy));
        Assert.Contains(problems, p => p.StartsWith("[mcp-shim-direct] ") && p.Contains("cannot be replaced"));
    }

    [WindowsFact("the MCP shim is staged only on Windows")]
    public void An_older_copy_goes_unless_a_registration_still_names_it_or_one_cannot_be_read()
    {
        var first = Prepare().Command;
        File.WriteAllText(Path.Combine(Current, "agent-bridge-mcp.exe"), "shim two");
        var second = Prepare(null, $$$"""{"entry":{"command":{{{JsonSerializer.Serialize(first)}}}}}""").Command;
        Assert.True(File.Exists(first));
        Assert.True(File.Exists(second));

        File.WriteAllText(Path.Combine(Current, "agent-bridge-mcp.exe"), "shim three");
        var third = McpShimStage.Prepare(Profile, Current, ["", null], problems.Add).Command;
        Assert.True(File.Exists(first));
        Assert.True(File.Exists(second));

        Assert.Equal(third, Prepare().Command);
        Assert.False(Directory.Exists(Path.GetDirectoryName(first)));
        Assert.False(Directory.Exists(Path.GetDirectoryName(second)));
        Assert.True(File.Exists(third));
    }
}
