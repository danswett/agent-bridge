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
    public void Invalid_active_pointer_is_not_a_legacy_launch_fallback()
    {
        LegacyFile();
        File.WriteAllText(PointerFile, "{}");
        Assert.Throws<InvalidDataException>(() => SlotEntry.Resolve(Root, "AgentBridge.exe"));
        Assert.Throws<InvalidDataException>(() => SlotEntry.Resolve(Root, "../outside.exe"));
    }

    [Fact]
    public void Corrupt_active_slot_is_not_a_legacy_launch_fallback()
    {
        LegacyFile();
        var target = PointerTarget("new");
        new SlotPointer(Root).Publish(target);
        File.WriteAllText(Path.Combine(Root, target.Slot.RelativePath, "AgentBridge.exe"), "tampered");
        Assert.Throws<InvalidDataException>(() => SlotEntry.Resolve(Root, "AgentBridge.exe"));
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
    public void Missing_root_launcher_after_activation_is_unavailable_not_legacy()
    {
        LegacyFile();
        File.WriteAllText(Path.Combine(Root, "Update.exe"), "fixture");
        new SlotPointer(Root).Publish(PointerTarget("new"));
        Assert.Throws<FileNotFoundException>(() => SlotEntry.StablePath(Path.Combine(Root, "current"), "agent-bridge-hostw.exe"));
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
