using System.Diagnostics;
using System.Text.Json;
using AgentBridge.App.Core;
using Microsoft.Extensions.Time.Testing;
using Xunit;

// U7e: the in-place install and a host-only switch never overlap; each side takes its own record, then reads the other's.
public sealed class SwitchFenceTests : IDisposable
{
    readonly string root = Directory.CreateTempSubdirectory("switch-fence-").FullName;
    readonly FakeTimeProvider time = new(DateTimeOffset.UtcNow);

    public void Dispose() => Directory.Delete(root, recursive: true);

    WriterIntent.Record Intent()
    {
        var now = time.GetUtcNow();
        var intent = new WriterIntent.Record(10, 20, "0123456789abcdef0123456789abcdef", 3, now, now + WriterIntent.UpdateBudget, now + WriterIntent.WriterBudget);
        File.WriteAllText(Path.Combine(root, "writer-intent.json"), JsonSerializer.Serialize(intent));
        return intent;
    }

    void Transaction(UpdateTransaction.Phase phase)
    {
        var intent = Intent();
        var next = new SlotPointer.Target(new SlotPreparation.Prepared($"slots/0.2.0-{new string('a', 64)}", "0.2.0",
            new(PackageDigest.Sha256, new string('a', 64)), "identity"), "packages/0.2.0.nupkg");
        var pending = new UpdateTransaction.Record(intent.Transaction, 3, UpdateTransaction.Phase.PendingHealth, "0.2.0", next, null,
            new(100, 200, 101, 201), intent.UpdateDeadline);
        using (var held = new WriterIntent(root, time).Lock(TimeSpan.FromSeconds(5))!)
        {
            var transactions = new UpdateTransaction(root, time);
            transactions.Publish(held, intent, pending);
            if (phase != UpdateTransaction.Phase.PendingHealth)
            {
                var recovering = pending with { Phase = UpdateTransaction.Phase.Recovering, RecoveryGeneration = 4 };
                transactions.Advance(held, pending, recovering);
                if (phase == UpdateTransaction.Phase.FailedRecovery)
                { transactions.Advance(held, recovering, recovering with { Phase = UpdateTransaction.Phase.FailedRecovery, Reason = "recovery-deadline-passed" }); }
            }
        }
        File.Delete(Path.Combine(root, "writer-intent.json"));
    }

    [Fact]
    public void With_nothing_under_way_the_in_place_install_holds_the_switch_off_until_it_ends()
    {
        Assert.Null(SwitchFence.InPlaceUnderWay(root));
        var fence = SwitchFence.Enter(root);
        // The switch's committer now refuses at its gate.
        Assert.Equal("an in-place install is under way", SwitchFence.InPlaceUnderWay(root));
        fence.Dispose();
        Assert.Null(SwitchFence.InPlaceUnderWay(root));
    }

    // A switch already registered: the in-place install lets the lock go and refuses, in every phase that keeps custody.
    [Fact]
    public void A_switch_being_admitted_refuses_the_in_place_install_and_holds_nothing()
    {
        Intent();

        Assert.Equal("a host-only switch is being admitted", Assert.Throws<InvalidOperationException>(() => SwitchFence.Enter(root)).Message);
        Assert.Null(SwitchFence.InPlaceUnderWay(root));
    }

    [Theory]
    [InlineData(UpdateTransaction.Phase.PendingHealth)]
    [InlineData(UpdateTransaction.Phase.Recovering)]
    [InlineData(UpdateTransaction.Phase.FailedRecovery)]
    public void A_switch_record_in_any_phase_refuses_the_in_place_install(UpdateTransaction.Phase phase)
    {
        Transaction(phase);

        Assert.Equal("a host-only switch is under way", Assert.Throws<InvalidOperationException>(() => SwitchFence.Enter(root)).Message);
        Assert.Null(SwitchFence.InPlaceUnderWay(root));
    }

    [Theory]
    [InlineData("writer-intent.json")]
    [InlineData("update-txn.json")]
    public void Switch_records_that_cannot_be_read_refuse_it(string file)
    {
        File.WriteAllText(Path.Combine(root, file), "{damaged");

        Assert.Throws<InvalidOperationException>(() => SwitchFence.Enter(root));
        Assert.Null(SwitchFence.InPlaceUnderWay(root));
    }

    // A root the person cannot write would make Update.exe relaunch itself elevated, outside the fence: refused, nothing held.
    [Fact]
    public void A_root_that_needs_an_administrator_is_refused_and_holds_nothing()
    {
        Assert.Contains("as an administrator", Assert.Throws<InvalidOperationException>(() => SwitchFence.Enter(root, _ => false)).Message);
        Assert.Null(SwitchFence.InPlaceUnderWay(root));
        using (SwitchFence.Enter(root)) { Assert.False(File.Exists(Path.Combine(root, ".velopack_dir_test"))); }
    }

    // Velopack's own check, not any file: its test name that cannot be opened for writing (here a folder in its place)
    // makes Update.exe elevate even where other files can be made, so it is refused too.
    [Fact]
    public void Velopacks_own_writable_check_decides()
    {
        Directory.CreateDirectory(Path.Combine(root, ".velopack_dir_test"));

        Assert.Contains("as an administrator", Assert.Throws<InvalidOperationException>(() => SwitchFence.Enter(root)).Message);
        Assert.Null(SwitchFence.InPlaceUnderWay(root));
    }

    // The lock comes before Velopack's writable probe: two installs probing at once could leave the probe file
    // delete-pending, so the winner's Update.exe would find the root unwritable and elevate outside the fence. A refusal
    // by the probe lets the lock go.
    [Fact]
    public void The_lock_is_taken_before_the_writable_probe_and_let_go_when_it_refuses()
    {
        if (!OperatingSystem.IsWindows()) { return; }
        var probed = false;
        using (SwitchFence.Enter(root))
        {
            Assert.Equal("another in-place install is under way",
                Assert.Throws<InvalidOperationException>(() => SwitchFence.Enter(root, _ => probed = true)).Message);
        }
        Assert.False(probed);

        Assert.Throws<InvalidOperationException>(() => SwitchFence.Enter(root, _ => { probed = true; Assert.NotNull(SwitchFence.InPlaceUnderWay(root)); return false; }));
        Assert.True(probed);
        using (SwitchFence.Enter(root)) { }
    }

    // One in-place install at a time: a second waits for the first to let go, however they interleave.
    [Fact]
    public void A_second_in_place_install_is_refused_while_the_first_holds_the_lock()
    {
        if (!OperatingSystem.IsWindows()) { return; }
        using (SwitchFence.Enter(root))
        {
            Assert.Equal("another in-place install is under way", Assert.Throws<InvalidOperationException>(() => SwitchFence.Enter(root)).Message);
            Assert.NotNull(SwitchFence.InPlaceUnderWay(root));
        }
        using (SwitchFence.Enter(root)) { Assert.NotNull(SwitchFence.InPlaceUnderWay(root)); }
    }

    // Update.exe, started while the lock is held, holds it too: its starter ending (or letting go) does not free the switch
    // while it runs. The child waits for a line on its input, so it outlives the assertion however slowly this runs.
    [Fact]
    [Trait("Category", "Process")]
    public async Task An_updater_started_under_the_lock_keeps_the_switch_off_until_it_ends()
    {
        if (!OperatingSystem.IsWindows()) { return; }
        Process child;
        using (SwitchFence.Enter(root))
        {
            child = Process.Start(new ProcessStartInfo("cmd.exe", "/c set /p release=")
                { UseShellExecute = false, CreateNoWindow = true, RedirectStandardInput = true })!;
        }
        using (child)
        {
            try { Assert.Equal("an in-place install is under way", SwitchFence.InPlaceUnderWay(root)); }
            finally
            {
                child.StandardInput.WriteLine("go");
                child.StandardInput.Close();
                // A deadlock guard only: the child ends as soon as it reads the line.
                await child.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(30));
            }
        }
        Assert.Null(SwitchFence.InPlaceUnderWay(root));
    }
}
