using AgentBridge.App.Core;
using Xunit;

// U9 of #6842: staging refuses, before writing anything, when the install root's volume lacks room.
public sealed partial class SlotPreparationTests
{
    LowDiskException Refused(Func<string, long> probe, Action stage)
    {
        SlotDiskBudget.Probe = probe;
        try { return Assert.Throws<LowDiskException>(stage); }
        finally { SlotDiskBudget.Probe = null; }
    }

    void NothingStaged()
    {
        Assert.False(Directory.Exists(Slot));
        var slots = Path.Combine(Root, "slots");
        Assert.True(!Directory.Exists(slots) || Directory.GetDirectories(slots, ".preparing-*").Length == 0);
    }

    [Fact]
    public void Low_disk_refuses_before_extraction_and_enough_proceeds()
    {
        MakePackage();
        var low = Refused(_ => 100L << 20, () => Prepare());
        Assert.Equal("low-disk", low.Code);
        Assert.Matches(@"^Not enough disk space to install the update \(needs \d+ MB, has 100 MB\)\.$", low.Message);
        NothingStaged();

        SlotDiskBudget.Probe = _ => 1L << 40;
        try { Prepare(); }
        finally { SlotDiskBudget.Probe = null; }
        Assert.True(Directory.Exists(Slot));
    }

    [Fact]
    public void An_existing_slot_in_use_is_not_counted_as_room()
    {
        MakePackage();
        var other = Directory.CreateDirectory(Path.Combine(Root, "slots", "0.1.0-" + new string('a', 64))).FullName;
        using var held = new FileStream(Path.Combine(other, "AgentBridge.exe"), FileMode.Create, FileAccess.ReadWrite, FileShare.None);
        held.SetLength(4L << 20);
        // Free space exactly the reserve: the payload does not fit, and the held slot's bytes are not offered as room.
        Refused(_ => SlotDiskBudget.Required(0), () => Prepare());
        NothingStaged();
        Assert.Equal(4L << 20, new FileInfo(Path.Combine(other, "AgentBridge.exe")).Length);
    }

    [Fact]
    public void A_free_space_read_that_fails_defers_with_a_named_reason()
    {
        MakePackage();
        var failed = Refused(_ => throw new IOException("fixture volume gone"), () => Prepare());
        Assert.Equal(SlotDiskBudget.LowDisk, failed.Code);
        Assert.Contains("couldn't be read (IOException)", failed.Message);
        NothingStaged();
    }

    [Fact]
    public void Migration_refuses_low_disk_before_caching_the_package()
    {
        MigrationLegacy();
        var package = MigrationPackage("low");
        Refused(_ => SlotDiskBudget.Required(0), () => Migration().Prepare(package.File, Version, package.Digest));
        var packages = Path.Combine(Root, "packages");
        Assert.True(!Directory.Exists(packages) || Directory.GetFiles(packages, "slot-*").Length == 0);
        Assert.False(File.Exists(Path.Combine(Root, "agent-bridge-hostw.exe")));
        NothingStaged();
    }
}
