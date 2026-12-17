using AgentBridge.App.Core;
using Xunit;

// Pointer generations and launch pinning (no-restart-update-architecture.md section 5 step 2).
public sealed partial class SlotPreparationTests
{
    const string PinTxn = "0123456789abcdef0123456789abcdef";

    UpdateTransaction.Record Switching(SlotPointer.Target next, SlotPointer.Target? previous)
    {
        var now = DateTimeOffset.UtcNow;
        var intent = new WriterIntent.Record(10, 20, PinTxn, 3, now, now + WriterIntent.UpdateBudget, now + WriterIntent.WriterBudget);
        var record = new UpdateTransaction.Record(PinTxn, 3, UpdateTransaction.Phase.PendingHealth, next.Slot.Version, next, previous,
            new(100, 200, 101, 201), intent.UpdateDeadline);
        using var held = new WriterIntent(Root).Lock(TimeSpan.FromSeconds(5)) ?? throw new TimeoutException();
        new UpdateTransaction(Root).Publish(held, intent, record);
        return record;
    }

    void Cleared(UpdateTransaction.Record record)
    {
        using var held = new WriterIntent(Root).Lock(TimeSpan.FromSeconds(5)) ?? throw new TimeoutException();
        Assert.Null(new UpdateTransaction(Root).Clear(held, record));
    }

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
    public void While_a_transaction_exists_the_app_starts_from_its_last_healthy_slot_and_hosts_from_the_pointer()
    {
        var old = PointerTarget("old");
        new SlotPointer(Root).Publish(old);
        var next = PointerTarget("new");
        var record = Switching(next, old);
        new SlotPointer(Root).Publish(next);

        using (var app = SlotEntry.Resolve(Root, "AgentBridge.exe"))
        {
            Assert.Equal(old, app.Target);
            Assert.Equal(Path.Combine(Root, old.Slot.RelativePath, "AgentBridge.exe"), app.Executable);
        }
        using (var host = SlotEntry.Resolve(Root, "agent-bridge-hostw.exe")) { Assert.Equal(next, host.Target); }

        Cleared(record);
        using var after = SlotEntry.Resolve(Root, "AgentBridge.exe");
        Assert.Equal(next, after.Target);
    }

    [Fact]
    public void A_first_switch_pins_the_app_to_legacy_current()
    {
        var legacy = LegacyFile();
        var next = PointerTarget("new");
        Switching(next, null);
        new SlotPointer(Root).Publish(next);

        using var app = SlotEntry.Resolve(Root, "AgentBridge.exe");

        Assert.Equal(legacy, app.Executable);
        Assert.Null(app.Target);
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
    public void A_transaction_written_after_the_choice_pins_the_app_on_the_retry()
    {
        var old = PointerTarget("old");
        new SlotPointer(Root).Publish(old);
        var next = PointerTarget("new");
        var leases = 0;

        using var app = SlotEntry.Resolve(Root, "AgentBridge.exe", () =>
        {
            // The candidate is published between this reader's reads: it must never start.
            if (leases++ == 0) { Switching(next, old); new SlotPointer(Root).Publish(next); }
        });

        Assert.Equal(2, leases);
        Assert.Equal(old, app.Target);
    }

    [Fact]
    public void A_transaction_cleared_after_the_choice_releases_the_pin_on_the_retry()
    {
        var old = PointerTarget("old");
        new SlotPointer(Root).Publish(old);
        var next = PointerTarget("new");
        var record = Switching(next, old);
        new SlotPointer(Root).Publish(next);
        var leases = 0;

        using var app = SlotEntry.Resolve(Root, "AgentBridge.exe", () => { if (leases++ == 0) { Cleared(record); } });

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
    public void An_idle_app_moves_to_the_pointers_slot_only_once_no_transaction_pins_it()
    {
        Assert.False(IdleRelaunch.Moved(Root, LegacyFile()));
        var old = PointerTarget("old");
        new SlotPointer(Root).Publish(old);
        var oldFolder = Path.Combine(Root, old.Slot.RelativePath);
        Assert.False(IdleRelaunch.Moved(Root, oldFolder + Path.DirectorySeparatorChar));

        var next = PointerTarget("new");
        var record = Switching(next, old);
        new SlotPointer(Root).Publish(next);
        Assert.False(IdleRelaunch.Moved(Root, oldFolder));

        Cleared(record);
        Assert.True(IdleRelaunch.Moved(Root, oldFolder));
        Assert.True(IdleRelaunch.Moved(Root, Path.Combine(Root, "current")));
        Assert.False(IdleRelaunch.Moved(Root, Path.Combine(Root, next.Slot.RelativePath)));

        // The stable entry would start the old slot again when the new one cannot be used, so it is not a landing.
        Assert.True(IdleRelaunch.Lands(Root, oldFolder, null));
        Assert.False(IdleRelaunch.Lands(Root, Path.Combine(Root, next.Slot.RelativePath), null));
        File.Delete(Path.Combine(Root, next.Package));
        File.Delete(Path.Combine(Root, next.Slot.RelativePath, "AgentBridge.exe"));
        Assert.True(IdleRelaunch.Moved(Root, oldFolder));
        Assert.False(IdleRelaunch.Lands(Root, oldFolder, null));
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

    [Fact]
    public void An_unreadable_transaction_is_not_a_launch_from_the_pointer()
    {
        var target = PointerTarget("new");
        new SlotPointer(Root).Publish(target);
        File.WriteAllText(Path.Combine(Root, "update-txn.json"), "{}");

        Assert.ThrowsAny<System.Text.Json.JsonException>(() => SlotEntry.Resolve(Root, "AgentBridge.exe"));
        using var host = SlotEntry.Resolve(Root, "agent-bridge-hostw.exe");
        Assert.Equal(target, host.Target);
    }
}
