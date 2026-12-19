using AgentBridge.App.Core;
using Xunit;

// Pointer generations and the generation-checked choice of the app's slot.
public sealed partial class SlotPreparationTests
{
    [Fact]
    public void Every_pointer_change_carries_a_newer_generation()
    {
        var pointer = new SlotPointer(Root);
        Assert.Null(pointer.Generation());
        var old = PointerTarget("old");
        pointer.Publish(old);
        Assert.Equal(1, pointer.Generation());
        pointer.Publish(PointerTarget("new"), generation: 5);
        Assert.Equal(5, pointer.Generation());
        Assert.Equal("pointer-generation-not-newer",
            Assert.Throws<InvalidOperationException>(() => pointer.Publish(old, generation: 5)).Message);
        pointer.Rollback();
        using (var snapshot = pointer.Read()!)
        {
            Assert.Equal(old, snapshot.Target);
            Assert.Equal(6, snapshot.Generation);
        }
        File.WriteAllText(PointerFile, File.ReadAllText(PointerFile).Replace("\"Generation\":6", "\"Generation\":0"));
        Assert.Throws<InvalidDataException>(() => pointer.Read());
    }

    [Fact]
    public void A_choice_the_pointer_moved_under_is_dropped_and_made_again()
    {
        var old = PointerTarget("old");
        new SlotPointer(Root).Publish(old);
        var next = PointerTarget("new");
        var leases = 0;

        using var app = SlotEntry.Resolve(Root, "AgentBridge.exe", () => { if (leases++ == 0) { new SlotPointer(Root).Publish(next); } });

        Assert.Equal(2, leases);
        Assert.Equal(next, app.Target);
    }

    [Fact]
    public void A_choice_that_never_settles_starts_nothing_and_holds_nothing()
    {
        var old = PointerTarget("old");
        var next = PointerTarget("new");
        new SlotPointer(Root).Publish(old);
        var flip = false;

        Assert.Throws<IOException>(() => SlotEntry.Resolve(Root, "AgentBridge.exe",
            () => new SlotPointer(Root).Publish((flip = !flip) ? next : old)));

        AssertReleased(old, next);
    }

    [Fact]
    public void A_failed_recheck_drops_the_lease_it_took()
    {
        var old = PointerTarget("old");
        new SlotPointer(Root).Publish(old);

        Assert.Throws<IOException>(() => SlotEntry.Resolve(Root, "AgentBridge.exe", () => throw new IOException("injected")));

        AssertReleased(old);
    }

    // A lease holds every slot file and the package shared for reading only; each must be writable exclusively again.
    void AssertReleased(params SlotPointer.Target[] targets)
    {
        if (!OperatingSystem.IsWindows()) { return; }
        foreach (var target in targets)
        {
            using (new FileStream(Path.Combine(Root, target.Slot.RelativePath, "AgentBridge.exe"), FileMode.Open, FileAccess.ReadWrite, FileShare.None)) { }
            using (new FileStream(Path.Combine(Root, target.Package), FileMode.Open, FileAccess.ReadWrite, FileShare.None)) { }
        }
        using (new FileStream(PointerFile, FileMode.Open, FileAccess.ReadWrite, FileShare.None)) { }
    }

    // #8406: nothing writes update-txn.json, so one left on disk must not choose where the app starts. Before, a readable
    // one pinned the app to its previous slot (or legacy current) and an unreadable one failed the start.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void A_leftover_update_record_does_not_change_where_the_app_starts(bool readable)
    {
        LegacyFile();
        var old = PointerTarget("old");
        new SlotPointer(Root).Publish(old);
        var next = PointerTarget("new");
        new SlotPointer(Root).Publish(next);
        LeftoverUpdateRecord.Write(Root, readable, next, old);

        using var app = SlotEntry.Resolve(Root, "AgentBridge.exe");
        using var host = SlotEntry.Resolve(Root, "agent-bridge-hostw.exe");

        Assert.Equal(next, app.Target);
        Assert.Equal(Path.Combine(Root, next.Slot.RelativePath, "AgentBridge.exe"), app.Executable);
        Assert.Equal(next, host.Target);
    }
}
