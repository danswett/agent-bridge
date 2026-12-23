using System.Text.Json;
using AgentBridge.App.Core;
using Xunit;

// #8716: once uninstall has removed a profile's registrations, its shim and update copies outside the root go.
public sealed class UninstallLeftoversTests : IDisposable
{
    readonly string temp = Directory.CreateTempSubdirectory("uninstall-leftovers-").FullName;
    readonly List<string> log = [];
    string Root => Path.Combine(temp, "AgentBridgeApp");
    string Profile => Path.Combine(temp, "data", "default");
    string Mcp => Path.Combine(Profile, "runtime", "mcp");
    string Coordinator => Path.Combine(Profile, "app-update-coordinator");
    string Helper => Path.Combine(Profile, "app-update-helper");

    public UninstallLeftoversTests()
    {
        Directory.CreateDirectory(Path.Combine(Mcp, new string('a', 64)));
        File.WriteAllText(Path.Combine(Mcp, new string('a', 64), "agent-bridge-mcp-shim.exe"), "shim");
        Directory.CreateDirectory(Coordinator);
        File.WriteAllText(Path.Combine(Coordinator, "agent-bridge-hostw.exe"), "coordinator");
        Directory.CreateDirectory(Helper);
        File.WriteAllText(Path.Combine(Helper, "AgentBridge.exe"), "helper");
        foreach (var kept in new[] { "logs", "config.json", "account.json" })
        {
            if (kept.Contains('.')) { File.WriteAllText(Path.Combine(Profile, kept), "{}"); }
            else { Directory.CreateDirectory(Path.Combine(Profile, kept)); }
        }
    }

    public void Dispose()
    {
        // Remove the links first so the recursive delete never meets a junction.
        foreach (var link in new[] { Profile, Path.Combine(Profile, "runtime"), Path.GetDirectoryName(Profile)! })
        {
            if (new DirectoryInfo(link) is { Exists: true } d && d.Attributes.HasFlag(FileAttributes.ReparsePoint)) { d.Delete(); }
        }
        Directory.Delete(temp, recursive: true);
    }

    void Pointer(string host) => File.WriteAllText(Path.Combine(Mcp, "host.json"),
        JsonSerializer.Serialize(new Dictionary<string, object> { ["host"] = host, ["sha256"] = new Dictionary<string, string>() }));

    void Remove() => UninstallLeftovers.Remove(Profile, Root, log.Add);

    [Fact]
    public void A_shim_serving_this_install_and_the_update_copies_go_and_profile_data_stays()
    {
        Pointer(Path.Combine(Root, "current", "agent-bridge-host.exe"));
        Remove();
        Assert.False(Directory.Exists(Mcp));
        Assert.False(Directory.Exists(Coordinator));
        Assert.False(Directory.Exists(Helper));
        Assert.True(Directory.Exists(Path.Combine(Profile, "runtime")));
        Assert.True(Directory.Exists(Path.Combine(Profile, "logs")));
        Assert.True(File.Exists(Path.Combine(Profile, "config.json")));
        Assert.True(File.Exists(Path.Combine(Profile, "account.json")));
    }

    [Fact]
    public void A_slot_host_is_this_install_too()
    {
        Pointer(Path.Combine(Root, "slots", "b", "agent-bridge-host.exe"));
        Remove();
        Assert.False(Directory.Exists(Mcp));
    }

    [Theory]
    [InlineData("elsewhere")]
    [InlineData("prefix")]
    public void A_shim_serving_another_copy_stays(string where)
    {
        // "prefix": a sibling folder whose name only starts with the root's.
        var other = where == "prefix" ? Root + "-dev" : Path.Combine(temp, "build");
        Pointer(Path.Combine(other, "current", "agent-bridge-host.exe"));
        Remove();
        Assert.True(File.Exists(Path.Combine(Mcp, new string('a', 64), "agent-bridge-mcp-shim.exe")));
        Assert.False(Directory.Exists(Coordinator));
        Assert.Contains(log, l => l.Contains("MCP shim", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("not json")]
    [InlineData("{\"sha256\":{}}")]
    public void A_shim_whose_pointer_cannot_be_read_stays(string? pointer)
    {
        if (pointer is not null) { File.WriteAllText(Path.Combine(Mcp, "host.json"), pointer); }
        Remove();
        Assert.True(Directory.Exists(Path.Combine(Mcp, new string('a', 64))));
        Assert.False(Directory.Exists(Helper));
    }

    [Fact]
    public void Nothing_there_is_nothing_to_do()
    {
        Directory.Delete(Profile, recursive: true);
        Remove();
        Assert.False(Directory.Exists(Profile));
    }

    [Fact]
    public void A_linked_folder_is_left_and_its_target_untouched()
    {
        var target = Path.Combine(temp, "target");
        Directory.CreateDirectory(target);
        File.WriteAllText(Path.Combine(target, "keep.txt"), "keep");
        Directory.Delete(Coordinator, recursive: true);
        try { Directory.CreateSymbolicLink(Coordinator, target); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return; }
        Remove();
        Assert.True(File.Exists(Path.Combine(target, "keep.txt")));
        Assert.True(Directory.Exists(Coordinator));
    }

    // A junction needs no privilege on Windows; elsewhere a symlink does the same.
    static bool Link(string link, string target)
    {
        try
        {
            if (!OperatingSystem.IsWindows()) { Directory.CreateSymbolicLink(link, target); return true; }
            using var p = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("cmd.exe", ["/c", "mklink", "/J", link, target])
            { UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true })!;
            p.WaitForExit();
            return p.ExitCode == 0;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or System.ComponentModel.Win32Exception) { return false; }
    }

    [Fact]
    public void A_linked_runtime_ancestor_is_not_followed_to_the_shim_outside()
    {
        // The runtime folder links to a tree outside the profile whose mcp pointer names this install.
        var outside = Path.Combine(temp, "outside");
        var shim = Path.Combine(outside, "mcp", new string('a', 64), "agent-bridge-mcp-shim.exe");
        Directory.CreateDirectory(Path.GetDirectoryName(shim)!);
        File.WriteAllText(shim, "other");
        File.WriteAllText(Path.Combine(outside, "mcp", "host.json"), JsonSerializer.Serialize(
            new Dictionary<string, object> { ["host"] = Path.Combine(Root, "current", "agent-bridge-host.exe") }));
        Directory.Delete(Path.Combine(Profile, "runtime"), recursive: true);
        if (!Link(Path.Combine(Profile, "runtime"), outside)) { return; }
        Remove();
        Assert.True(File.Exists(shim));
        Assert.Contains(log, l => l.Contains("is a link", StringComparison.Ordinal));
        Assert.False(Directory.Exists(Coordinator));
    }

    [Fact]
    public void A_runtime_swapped_for_a_link_after_the_check_cannot_redirect_the_delete()
    {
        // Only Windows holds the checked folders open; elsewhere the check is by path.
        if (!OperatingSystem.IsWindows()) { return; }
        var outside = Path.Combine(temp, "outside");
        var shim = Path.Combine(outside, "mcp", new string('a', 64), "agent-bridge-mcp-shim.exe");
        Directory.CreateDirectory(Path.GetDirectoryName(shim)!);
        File.WriteAllText(shim, "other");
        File.WriteAllText(Path.Combine(outside, "mcp", "host.json"), JsonSerializer.Serialize(
            new Dictionary<string, object> { ["host"] = Path.Combine(Root, "current", "agent-bridge-host.exe") }));
        Pointer(Path.Combine(Root, "current", "agent-bridge-host.exe"));
        var runtime = Path.Combine(Profile, "runtime");
        var swapped = false;
        UninstallLeftovers.Remove(Profile, Root, log.Add, folder =>
        {
            if (folder != Mcp) { return; }
            try { Directory.Move(runtime, runtime + "-moved"); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return; }
            swapped = Link(runtime, outside);
        });
        Assert.True(File.Exists(shim), "the delete followed a link put in after the check");
        Assert.False(swapped, "the checked runtime folder could be swapped for a link");
    }

    [Fact]
    public void A_linked_profile_is_not_followed_to_the_copies_outside()
    {
        var outside = Path.Combine(temp, "outside-profile");
        Directory.Move(Profile, outside);
        if (!Link(Profile, outside)) { return; }
        Pointer(Path.Combine(Root, "current", "agent-bridge-host.exe"));
        Remove();
        Assert.True(File.Exists(Path.Combine(outside, "app-update-coordinator", "agent-bridge-hostw.exe")));
        Assert.True(File.Exists(Path.Combine(outside, "app-update-helper", "AgentBridge.exe")));
        Assert.True(Directory.Exists(Path.Combine(outside, "runtime", "mcp", new string('a', 64))));
    }

    [Fact]
    public void A_linked_parent_of_the_profile_is_not_followed_to_the_copies_outside()
    {
        // The profile's parent links outside, so the profile path itself is a plain folder seen through a link.
        var data = Path.GetDirectoryName(Profile)!;
        var outside = Path.Combine(temp, "outside-data");
        Directory.Move(data, outside);
        if (!Link(data, outside)) { return; }
        Pointer(Path.Combine(Root, "current", "agent-bridge-host.exe"));
        Remove();
        Assert.True(File.Exists(Path.Combine(outside, "default", "app-update-coordinator", "agent-bridge-hostw.exe")));
        Assert.True(File.Exists(Path.Combine(outside, "default", "app-update-helper", "AgentBridge.exe")));
        Assert.True(Directory.Exists(Path.Combine(outside, "default", "runtime", "mcp", new string('a', 64))));
        Assert.Contains(log, l => l.Contains($"{data} is a link", StringComparison.OrdinalIgnoreCase));
    }
}