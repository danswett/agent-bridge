using System.Diagnostics;
using AgentBridge.App.Core;
using AgentBridge.HostLauncher;
using Microsoft.Extensions.Time.Testing;
using Xunit;

// The coordinator's slot path: it respawns only from the slot it activated and verified.
public sealed partial class SlotPreparationTests
{
    sealed class SlotChild : IUpdateCoordinatorProcess
    {
        public int Id => 33;
        public long StartedUtcTicks => 123;
        public int ExitCode => 0;
        public Task WaitForExitAsync(CancellationToken cancel) => Task.CompletedTask;
        public void Dispose() { }
    }

    UpdateCoordinatorRequest SlotRequest((string File, PackageDigest Digest) package) =>
        new(Root, Directory.CreateDirectory(Path.Combine(Root, "packages")).FullName, package.File, package.Digest,
            "AgentBridgeApp", Version, ["--background"], 11, 123);

    UpdateCoordinatorAdapter SlotAdapter(UpdateCoordinatorRequest request, List<ProcessStartInfo> starts,
        Func<UpdateCoordinatorRequest, CancellationToken, Task>? slotApply) =>
        new(request, _ => null, info => { starts.Add(info); return new SlotChild(); }, new FakeTimeProvider(Make.T0),
            _ => throw new InvalidOperationException("the slot path never pins Update.exe"), slotApply);

    [Fact]
    public async Task Slot_apply_respawns_through_the_root_launcher_once_the_verified_slot_is_active_and_releases_it_after()
    {
        MigrationLegacy();
        var package = MigrationPackage("new");
        var starts = new List<ProcessStartInfo>();
        var request = SlotRequest(package);
        Assert.Null(SlotActivation.Set(Root, true, () => null));
        var adapter = CoordinatorMode.SlotAdapter(request, HostwBundleTests.Target, _ => EntryDescription,
            _ => null, info => { starts.Add(info); return new SlotChild(); }, new FakeTimeProvider(Make.T0));

        var result = await adapter.RunAsync().WaitAsync(TimeSpan.FromSeconds(10));
        await adapter.Ownership.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Equal(UpdateApplyEnd.Completed, result.End);
        Assert.Equal(Path.Combine(Root, "active-slot.json"), adapter.ApplyPath);
        using (var active = new SlotPointer(Root).Read()!)
        {
            Assert.Equal(package.Digest.Hex, active.Target.Slot.Digest.Hex, ignoreCase: true);
            var start = Assert.Single(starts);
            // Through the root launcher, as at sign-in: it holds the slot and its package for as long as the app runs.
            Assert.Equal(Path.Combine(Root, "AgentBridge.exe"), start.FileName);
            Assert.Equal(Root, start.WorkingDirectory);
            Assert.Equal(["--background"], start.ArgumentList);
        }
        // The drained run holds no slot pin: the pointer can be taken exclusively again.
        using (new FileStream(PointerFile, FileMode.Open, FileAccess.ReadWrite, FileShare.None)) { }
    }

    [Fact]
    public async Task Without_a_root_launcher_a_slot_apply_respawns_from_the_slot_itself()
    {
        MigrationLegacy();
        var package = MigrationPackage("new");
        var starts = new List<ProcessStartInfo>();
        var adapter = SlotAdapter(SlotRequest(package), starts, (_, _) =>
        {
            Migration().Activate(package.File, Version, package.Digest);
            File.Delete(Path.Combine(Root, "AgentBridge.exe"));
            return Task.CompletedTask;
        });

        Assert.Equal(UpdateApplyEnd.Completed, (await adapter.RunAsync().WaitAsync(TimeSpan.FromSeconds(10))).End);
        await adapter.Ownership.WaitAsync(TimeSpan.FromSeconds(5));

        using var active = new SlotPointer(Root).Read()!;
        var start = Assert.Single(starts);
        Assert.Equal((Path.Combine(active.Directory, "AgentBridge.exe"), active.Directory), (start.FileName, start.WorkingDirectory));
    }

    [Fact]
    public async Task An_activated_slot_other_than_the_verified_package_is_never_started()
    {
        MigrationLegacy();
        var other = MigrationPackage("other");
        var package = MigrationPackage("new");
        var starts = new List<ProcessStartInfo>();

        var result = await SlotAdapter(SlotRequest(package), starts,
            (_, _) => { Migration().Activate(other.File, Version, other.Digest); return Task.CompletedTask; }).RunAsync();

        Assert.NotEqual(UpdateApplyEnd.Completed, result.End);
        Assert.Equal("active-version", result.Step);
        Assert.Equal(nameof(PackageMismatchException), result.ErrorType);
        Assert.Empty(starts);
    }

    [Fact]
    public async Task A_missing_activated_slot_is_never_replaced_by_the_legacy_app()
    {
        MigrationLegacy();
        var starts = new List<ProcessStartInfo>();

        var result = await SlotAdapter(SlotRequest(MigrationPackage("new")), starts, (_, _) => Task.CompletedTask).RunAsync();

        Assert.NotEqual(UpdateApplyEnd.Completed, result.End);
        Assert.Equal("active-version", result.Step);
        Assert.Equal(nameof(InvalidDataException), result.ErrorType);
        Assert.Empty(starts);
    }

    [Fact]
    public async Task A_failed_slot_activation_reports_its_own_step_and_starts_nothing()
    {
        MigrationLegacy();
        var starts = new List<ProcessStartInfo>();

        var result = await SlotAdapter(SlotRequest(MigrationPackage("new")), starts,
            (_, _) => throw new IOException("injected")).RunAsync();

        Assert.NotEqual(UpdateApplyEnd.Completed, result.End);
        Assert.Equal("slot-activation", result.Step);
        Assert.Equal(nameof(IOException), result.ErrorType);
        Assert.Empty(starts);
        Assert.False(File.Exists(PointerFile));
    }
}
