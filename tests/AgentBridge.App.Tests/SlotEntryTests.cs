using AgentBridge.App.Core;
using Xunit;

public sealed partial class SlotPreparationTests
{
    [Theory]
    [InlineData("AgentBridge.exe")]
    [InlineData("agent-bridge-host.exe")]
    [InlineData("agent-bridge-hostw.exe")]
    public void Stable_entry_uses_legacy_current_until_the_pointer_commit(string entry)
    {
        LegacyFile();
        File.WriteAllText(Path.Combine(Root, "current", entry), "trusted legacy");
        using var launch = SlotEntry.Resolve(Root, entry);
        Assert.Equal(Path.Combine(Root, "current", entry), launch.Executable);
        Assert.Null(launch.Target);
        Assert.False(File.Exists(PointerFile));
    }

    [Fact]
    public void Stable_entry_resolves_all_entry_points_from_one_verified_generation()
    {
        var target = PointerTarget("new");
        new SlotPointer(Root).Publish(target);
        using var launch = SlotEntry.Resolve(Root, "AgentBridge.exe");
        Assert.Equal(target, launch.Target);
        Assert.Equal(Path.Combine(Root, target.Slot.RelativePath, "AgentBridge.exe"), launch.Executable);
        new SlotPointer(Root).Publish(PointerTarget("next"));
        Assert.Equal(target, launch.Target);
        if (OperatingSystem.IsWindows())
        {
            Assert.Throws<IOException>(() => File.WriteAllText(launch.Executable, "changed"));
        }
    }

    [Fact]
    public void An_invalid_active_pointer_falls_back_to_legacy_only_while_legacy_exists()
    {
        var legacy = LegacyFile();
        File.WriteAllText(PointerFile, "{}");
        var logs = new List<string>();
        using (var launch = SlotEntry.Resolve(Root, "AgentBridge.exe", logs.Add)) { Assert.Equal((legacy, (SlotPointer.Target?)null), (launch.Executable, launch.Target)); }
        Assert.StartsWith("stable-entry fallback: no usable slot (InvalidDataException", Assert.Single(logs));
        Assert.Throws<InvalidDataException>(() => SlotEntry.Resolve(Root, "../outside.exe"));
        File.Delete(legacy);
        Assert.Throws<InvalidDataException>(() => SlotEntry.Resolve(Root, "AgentBridge.exe"));
    }

    [Theory]
    [InlineData("tampered")]
    [InlineData("quarantined")]
    [InlineData("dropped-in")]
    public void A_damaged_active_slot_is_extracted_again_from_its_package(string damage)
    {
        var target = PointerTarget("new");
        new SlotPointer(Root).Publish(target);
        var slot = Path.Combine(Root, target.Slot.RelativePath);
        var original = File.ReadAllBytes(Path.Combine(slot, "AgentBridge.exe"));
        if (damage == "tampered") { File.WriteAllText(Path.Combine(slot, "AgentBridge.exe"), "tampered"); }
        else if (damage == "quarantined") { File.Delete(Path.Combine(slot, "AgentBridge.exe")); }
        else { File.WriteAllText(Path.Combine(slot, "dropped.txt"), "stray"); }
        var logs = new List<string>();
        using (var launch = SlotEntry.Resolve(Root, "agent-bridge-hostw.exe", logs.Add)) { Assert.Equal(target, launch.Target); }
        Assert.Equal(original, File.ReadAllBytes(Path.Combine(slot, "AgentBridge.exe")));
        Assert.False(File.Exists(Path.Combine(slot, "dropped.txt")));
        Assert.Empty(Directory.GetDirectories(Path.Combine(Root, "slots"), ".damaged-*"));
        Assert.StartsWith("stable-entry repair: slot ", Assert.Single(logs));
        using var strict = new SlotPointer(Root).Read();
        Assert.Equal(target, strict!.Target);
    }

    [Fact]
    public void An_unrepairable_active_slot_falls_back_to_previous_then_fails_closed_never_into_legacy()
    {
        var old = PointerTarget("old");
        var store = new SlotPointer(Root);
        store.Publish(old);
        var next = PointerTarget("next");
        store.Publish(next);
        File.Delete(Path.Combine(Root, next.Package));
        File.Delete(Path.Combine(Root, next.Slot.RelativePath, "agent-bridge-hostw.exe"));
        var logs = new List<string>();
        using (var launch = SlotEntry.Resolve(Root, "agent-bridge-hostw.exe", logs.Add)) { Assert.Equal(old, launch.Target); }
        Assert.Contains(logs, l => l.StartsWith("stable-entry fallback: active slot ", StringComparison.Ordinal));

        File.Delete(Path.Combine(Root, old.Package));
        File.WriteAllText(Path.Combine(Root, old.Slot.RelativePath, "dropped.txt"), "stray");
        var legacy = Path.Combine(Directory.CreateDirectory(Path.Combine(Root, "current")).FullName, "agent-bridge-hostw.exe");
        File.WriteAllText(legacy, "legacy host");
        // Both packages are gone and neither slot matches its kept verification: the release from before slots is
        // not started in their place (Dec 18, 2026).
        Assert.StartsWith("Slot package missing: repair needed", Assert.Throws<PackageMismatchException>(() => SlotEntry.Resolve(Root, "agent-bridge-hostw.exe")).Message);
    }

    [Fact]
    public void A_slot_whose_files_are_held_is_never_replaced()
    {
        if (!OperatingSystem.IsWindows()) { return; }
        var old = PointerTarget("old");
        var store = new SlotPointer(Root);
        store.Publish(old);
        var next = PointerTarget("next");
        store.Publish(next);
        var slot = Path.Combine(Root, next.Slot.RelativePath);
        using var running = new FileStream(Path.Combine(slot, "agent-bridge-hostw.exe"), FileMode.Open, FileAccess.Read, FileShare.Read);
        File.WriteAllText(Path.Combine(slot, "dropped.txt"), "stray");
        using (var launch = SlotEntry.Resolve(Root, "agent-bridge-hostw.exe")) { Assert.Equal(old, launch.Target); }
        Assert.True(File.Exists(Path.Combine(slot, "dropped.txt")));
    }

    [Fact]
    public void A_slot_another_launcher_holds_after_a_transient_failure_is_used_not_abandoned()
    {
        if (!OperatingSystem.IsWindows()) { return; }
        var target = PointerTarget("new");
        new SlotPointer(Root).Publish(target);
        var blocker = new FileStream(Path.Combine(Root, target.Slot.RelativePath, "agent-bridge-hostw.exe"), FileMode.Open, FileAccess.Read, FileShare.None);
        SlotEntry.Launch? other = null;
        try
        {
            using var launch = SlotEntry.Resolve(Root, "agent-bridge-hostw.exe", _ =>
            {
                blocker.Dispose();
                other ??= SlotEntry.Resolve(Root, "agent-bridge-hostw.exe");
            });
            Assert.Equal(target, launch.Target);
            Assert.Equal(target, other!.Target);
        }
        finally { blocker.Dispose(); other?.Dispose(); }
    }

    [Fact]
    public void The_apps_last_healthy_slot_is_repaired_during_an_update()
    {
        var old = PointerTarget("old");
        new SlotPointer(Root).Publish(old);
        var next = PointerTarget("new");
        Switching(next, old);
        new SlotPointer(Root).Publish(next);
        File.WriteAllText(Path.Combine(Root, old.Slot.RelativePath, "AgentBridge.exe"), "tampered");
        using var app = SlotEntry.Resolve(Root, "AgentBridge.exe");
        Assert.Equal(old, app.Target);
    }

    [Fact]
    public void Legacy_and_slot_payloads_register_the_same_stable_launcher_only_after_it_is_installed()
    {
        LegacyFile();
        File.WriteAllText(Path.Combine(Root, "Update.exe"), "fixture");
        var target = PointerTarget("new");
        var legacy = Path.Combine(Root, "current");
        var slot = Path.Combine(Root, target.Slot.RelativePath);
        Assert.Null(SlotEntry.StablePath(legacy, "agent-bridge-hostw.exe"));
        File.WriteAllText(Path.Combine(Root, "agent-bridge-hostw.exe"), "installed stable helper");
        Assert.Equal(Path.Combine(Root, "agent-bridge-hostw.exe"), SlotEntry.StablePath(legacy, "agent-bridge-hostw.exe"));
        Assert.Equal(SlotEntry.StablePath(legacy, "agent-bridge-hostw.exe"), SlotEntry.StablePath(slot, "agent-bridge-hostw.exe"));
        Assert.Null(SlotEntry.RootForPayload(temp));
    }

    [Fact]
    [Trait("Category", "Process")]   // the junction is made by cmd.exe /c mklink /J, a real child process
    public void The_hosts_installation_root_agrees_with_the_apps_on_every_layout()
    {
        var current = Path.Combine(Root, "current");
        var slot = Path.Combine(Root, "slots", "0.1.2-a");
        Directory.CreateDirectory(current);
        // Laid out as an installation with no Update.exe: the app treats it as no installation, the host refuses to guess.
        Assert.Null(SlotEntry.RootForPayload(slot));
        Assert.Throws<IOException>(() => AgentBridge.Host.Core.Updates.InstallRoot.For(slot));
        File.WriteAllText(Path.Combine(Root, "Update.exe"), "fixture");
        foreach (var payload in new[] { current, current + Path.DirectorySeparatorChar, slot, temp })
        {
            Assert.Equal(SlotEntry.RootForPayload(payload), AgentBridge.Host.Core.Updates.InstallRoot.For(payload));
        }
        Assert.NotNull(AgentBridge.Host.Core.Updates.InstallRoot.For(slot));
        // Reached through a link above the root: both refuse it.
        var link = Root + "-link";
        if (OperatingSystem.IsWindows())
        {
            using var mklink = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("cmd.exe", ["/c", "mklink", "/J", link, Root])
                { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true })!;
            mklink.StandardOutput.ReadToEnd();
            mklink.WaitForExit();
            Assert.Equal(0, mklink.ExitCode);
        }
        else { Directory.CreateSymbolicLink(link, Root); }
        try
        {
            Assert.Throws<InvalidDataException>(() => SlotEntry.RootForPayload(Path.Combine(link, "current")));
            Assert.Throws<IOException>(() => AgentBridge.Host.Core.Updates.InstallRoot.For(Path.Combine(link, "current")));
        }
        finally { Directory.Delete(link); }
    }

    [Fact]
    public void Missing_root_launcher_after_activation_is_unavailable_not_legacy()
    {
        LegacyFile();
        File.WriteAllText(Path.Combine(Root, "Update.exe"), "fixture");
        new SlotPointer(Root).Publish(PointerTarget("new"));
        Assert.Throws<FileNotFoundException>(() => SlotEntry.StablePath(Path.Combine(Root, "current"), "agent-bridge-hostw.exe"));
    }

    // #8860: with slots off the hosts run from current\ and an older one there admits only current\AgentBridge.exe, so
    // an app running from a slot moves onto current\; one already there, or not in an installation, has nowhere to go.
    [Fact]
    public void Only_an_app_running_from_a_slot_moves_onto_legacy_current()
    {
        var legacy = LegacyFile();
        File.WriteAllText(Path.Combine(Root, "Update.exe"), "fixture");
        var slot = Path.Combine(Root, "slots", "0.2.0-abc");
        Directory.CreateDirectory(slot);

        Assert.Equal(legacy, SlotEntry.LegacyAppFor(slot));
        Assert.Null(SlotEntry.LegacyAppFor(Path.Combine(Root, "current")));
        Assert.Null(SlotEntry.LegacyAppFor(Path.GetTempPath()));
        File.Delete(legacy);
        Assert.Null(SlotEntry.LegacyAppFor(slot));
    }

    [Theory]
    [InlineData("fixture host launcher [coordinator-v1]")]
    [InlineData("fixture host launcher [slot-entry-v2] [coordinator-v1]")]
    public void An_older_helper_cannot_be_used_as_a_stable_bootstrap(string description)
    {
        using var bytes = new MemoryStream();
        Assert.Throws<InvalidDataException>(() => CoordinatorImage.RequireSlotEntryV1(bytes, _ => description));
    }
}
