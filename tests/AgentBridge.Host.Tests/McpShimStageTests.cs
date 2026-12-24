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
    public void An_installed_host_registers_a_private_copy_of_the_shim_at_its_stable_path_pointed_at_itself()
    {
        var command = Prepare();

        var folder = Path.Combine(Profile, "runtime", "mcp");
        var pointer = Path.Combine(folder, McpShimStage.PointerFile);
        Assert.Equal(Path.Combine(folder, "current", "agent-bridge-mcp.exe"), command.Command);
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

    // #8713 review: a runtime copy whose installed files cannot be hashed is left out of the pointer and said, so the caller does not keep it.
    [WindowsFact("the MCP shim is staged only on Windows")]
    public void A_runtime_copy_whose_files_cannot_be_hashed_is_said_not_silently_dropped()
    {
        var copy = Path.Combine(root, "session-console", "ABC123", "agent-bridge-host.exe");
        Directory.CreateDirectory(Path.GetDirectoryName(copy)!);
        File.WriteAllText(copy, "copied exe");
        var config = Path.Combine(Current, "agent-bridge-host.runtimeconfig.json");
        File.WriteAllText(config, "{}");
        var said = new List<string>();

        using (new FileStream(config, FileMode.Open, FileAccess.Read, FileShare.None))
        {
            McpShimStage.Prepare(Profile, Current, [], problems.Add, () => copy, said.Add);
        }

        using var written = JsonDocument.Parse(File.ReadAllBytes(Path.Combine(Profile, "runtime", "mcp", McpShimStage.PointerFile)));
        Assert.False(written.RootElement.TryGetProperty("runtime", out _));
        Assert.Single(said);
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

    // #8935: every registration names one path, so an update that changes the shim can never leave one naming a copy that is gone.
    [WindowsFact("the MCP shim is staged only on Windows")]
    public void A_new_shim_replaces_the_copy_at_the_same_path()
    {
        var copy = Prepare().Command;
        File.WriteAllText(Path.Combine(Current, "agent-bridge-mcp.exe"), "shim two");

        Assert.Equal(copy, Prepare().Command);
        Assert.Equal("shim two", File.ReadAllText(copy));
        Assert.Empty(Directory.GetFiles(Path.GetDirectoryName(copy)!, "*.tmp"));
        Assert.Empty(problems);
    }

    [WindowsFact("the MCP shim is staged only on Windows")]
    public void A_copy_a_CLI_still_runs_stays_registered_until_it_can_be_replaced()
    {
        var copy = Prepare().Command;
        File.WriteAllText(Path.Combine(Current, "agent-bridge-mcp.exe"), "shim two");
        using (new FileStream(copy, FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            Assert.Equal(copy, Prepare().Command);
            Assert.Equal("shim one", File.ReadAllText(copy));
        }
        Assert.Empty(problems);

        Assert.Equal(copy, Prepare().Command);
        Assert.Equal("shim two", File.ReadAllText(copy));
    }

    // #9563: an elevated host's token makes Administrators the owner of every file it creates, so it takes the copy before the
    // rename; else a copy a CLI holds is never trusted and the host registers itself. The owner rides an alternate data stream,
    // which the rename carries with the file, as the real owner is.
    sealed class ElevatedOwners : McpShimStage.IOwners
    {
        public SecurityIdentifier? Get(string path) =>
            File.Exists(path + ":owner") ? new SecurityIdentifier(File.ReadAllText(path + ":owner")) : new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null);

        public void Set(string path, SecurityIdentifier owner) => File.WriteAllText(path + ":owner", owner.Value);
    }

    [WindowsFact("the MCP shim is staged only on Windows")]
    public void An_elevated_host_owns_its_copy_so_one_a_CLI_still_runs_stays_registered()
    {
        McpShimStage.Owners.Value = new ElevatedOwners();
        try
        {
            var copy = Prepare().Command;
            File.WriteAllText(Path.Combine(Current, "agent-bridge-mcp.exe"), "shim two");
            using (new FileStream(copy, FileMode.Open, FileAccess.Read, FileShare.Read))
            {
                Assert.Equal(copy, Prepare().Command);
            }
            Assert.Empty(problems);
            Assert.Equal(WindowsIdentity.GetCurrent().User, new ElevatedOwners().Get(copy));
        }
        finally { McpShimStage.Owners.Value = null; }
    }

    [WindowsFact("the MCP shim is staged only on Windows")]
    public void A_copy_that_does_not_match_or_that_others_may_write_is_replaced_and_one_others_may_write_that_cannot_be_is_never_used()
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

        security = new FileInfo(copy).GetAccessControl();
        security.AddAccessRule(new FileSystemAccessRule(new SecurityIdentifier(WellKnownSidType.BuiltinUsersSid, null), FileSystemRights.Write, AccessControlType.Allow));
        new FileInfo(copy).SetAccessControl(security);
        using (new FileStream(copy, FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            var command = Prepare();
            Assert.Equal(Path.Combine(Current, "agent-bridge-host.exe"), command.Command);
            Assert.Equal(["mcp"], command.Args);
        }
        Assert.Contains(problems, p => p.StartsWith("[mcp-shim-direct] ") && p.Contains("cannot be replaced"));
    }

    // The hash-named copies hosts before #8935 registered.
    [WindowsFact("the MCP shim is staged only on Windows")]
    public void An_older_hash_named_copy_goes_unless_a_registration_still_names_it_or_one_cannot_be_read()
    {
        var folder = Path.Combine(Profile, "runtime", "mcp");
        string Old(string text)
        {
            var path = Path.Combine(folder, Hex(text), "agent-bridge-mcp.exe");
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, text);
            return path;
        }
        var first = Old("old one");
        var second = Old("old two");
        var current = Prepare(null, $$$"""{"entry":{"command":{{{JsonSerializer.Serialize(first)}}}}}""").Command;
        Assert.True(File.Exists(first));
        Assert.False(File.Exists(second));

        McpShimStage.Prepare(Profile, Current, ["", null], problems.Add);
        Assert.True(File.Exists(first));

        Assert.Equal(current, Prepare().Command);
        Assert.False(Directory.Exists(Path.GetDirectoryName(first)));
        Assert.True(File.Exists(current));
    }
}
