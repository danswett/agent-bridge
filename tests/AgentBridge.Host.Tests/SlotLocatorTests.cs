using System.Runtime.Versioning;
using AgentBridge.Host;
using Velopack.Locators;
using Xunit;

// D3b: a process running from an immutable slot keeps the legacy installation's identity but reports its own version.
// Windows-only, like the locator; each test returns at once elsewhere.
[SupportedOSPlatform("windows")]
public sealed class SlotLocatorTests : IDisposable
{
    readonly string root = Path.Combine(Path.GetTempPath(), "ab-locator-" + Guid.NewGuid().ToString("N"));
    string Current => Directory.CreateDirectory(Path.Combine(root, "current")).FullName;
    public void Dispose() { if (Directory.Exists(root)) { Directory.Delete(root, recursive: true); } }

    void LegacyInstall(string id = "AgentBridgeApp")
    {
        var current = Current;
        File.WriteAllText(Path.Combine(root, "Update.exe"), "fixture");
        File.WriteAllText(Path.Combine(current, "sq.version"),
            $"<package><metadata><id>{id}</id><version>0.1.100</version><mainExe>AgentBridge.exe</mainExe><channel>win-arm64</channel></metadata></package>");
    }

    [Theory]
    [InlineData("AgentBridge.exe")]
    [InlineData("agent-bridge-host.exe")]
    [InlineData("agent-bridge-hostw.exe")]
    public void A_running_slot_reports_its_own_version_not_legacy_or_the_latest_pointer(string entry)
    {
        if (!OperatingSystem.IsWindows()) { return; }
        LegacyInstall();
        var slot = Directory.CreateDirectory(Path.Combine(root, "slots", "0.1.200-preview.1-" + new string('a', 64))).FullName;
        File.WriteAllText(Path.Combine(root, "active-slot.json"), "a newer generation is deliberately unreadable here");
        var process = new Process(Path.Combine(slot, entry));

        var locator = SlotVelopackLocator.Create(process);

        Assert.Equal((root, slot, "0.1.200-preview.1"), (locator.RootAppDir, locator.AppContentDir, locator.CurrentlyInstalledVersion!.ToString()));
        Assert.Equal(("AgentBridgeApp", "win-arm64", Path.Combine(root, "packages")), (locator.AppId, locator.Channel, locator.PackagesDir));
        Assert.Equal(entry, locator.ThisExeRelativePath);
        Assert.Same(process, locator.Process);
    }

    [Fact]
    public void A_process_outside_the_slots_gets_velopacks_own_locator()
    {
        if (!OperatingSystem.IsWindows()) { return; }
        LegacyInstall();

        var locator = SlotVelopackLocator.Create(new Process(Path.Combine(Current, "AgentBridge.exe")));

        Assert.IsType<WindowsVelopackLocator>(locator);
        Assert.Equal(("0.1.100", Current), (locator.CurrentlyInstalledVersion!.ToString(), locator.AppContentDir));
    }

    [Theory]
    [InlineData("bad-slot", "AgentBridge.exe")]
    [InlineData("0.1.200-abc", "AgentBridge.exe")]
    [InlineData("not.a.version-aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa", "AgentBridge.exe")]
    [InlineData("0.1.200-aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa", "AgentBridge.exe")]
    [InlineData("0.1.200-AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA", "AgentBridge.exe")]
    [InlineData("0.1.200-aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa", "Update.exe")]
    public void A_malformed_slot_or_entry_fails_closed_instead_of_becoming_an_uninstalled_copy(string name, string entry)
    {
        if (!OperatingSystem.IsWindows()) { return; }
        LegacyInstall();
        var slot = Directory.CreateDirectory(Path.Combine(root, "slots", name)).FullName;

        Assert.Throws<InvalidDataException>(() => SlotVelopackLocator.Create(new Process(Path.Combine(slot, entry))));
    }

    [Fact]
    public void A_slot_without_the_retained_legacy_manifest_fails_closed()
    {
        if (!OperatingSystem.IsWindows()) { return; }
        LegacyInstall(id: "SomeoneElse");
        var slot = Directory.CreateDirectory(Path.Combine(root, "slots", "0.1.200-" + new string('b', 64))).FullName;

        Assert.Throws<InvalidDataException>(() => SlotVelopackLocator.Create(new Process(Path.Combine(slot, "AgentBridge.exe"))));
    }

    [Fact]
    public void A_slot_under_linked_ancestry_fails_closed()
    {
        if (!OperatingSystem.IsWindows()) { return; }
        LegacyInstall();
        var real = Directory.CreateDirectory(Path.Combine(root, "real-slots")).FullName;
        Directory.CreateDirectory(Path.Combine(real, "0.1.200-" + new string('c', 64)));
        var link = Path.Combine(root, "slots");
        // A junction needs no privilege, unlike a symbolic link.
        using (var mklink = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("cmd.exe", $"/c mklink /J \"{link}\" \"{real}\"") { CreateNoWindow = true, UseShellExecute = false })!)
        { mklink.WaitForExit(); Assert.Equal(0, mklink.ExitCode); }

        Assert.Throws<InvalidDataException>(() => SlotVelopackLocator.Create(new Process(Path.Combine(link, "0.1.200-" + new string('c', 64), "AgentBridge.exe"))));
        Directory.Delete(link);
    }

    sealed class Process(string path) : IProcessImpl
    {
        public string GetCurrentProcessPath() => path;
        public uint GetCurrentProcessId() => 1;
        public void StartProcess(string file, IEnumerable<string> args, string workingDirectory, bool silent) => throw new InvalidOperationException("No process execution in locator tests.");
        public void Exit(int code) => throw new InvalidOperationException("No process exit in locator tests.");
    }
}
