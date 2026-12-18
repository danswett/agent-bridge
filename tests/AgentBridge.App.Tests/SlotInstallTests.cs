using AgentBridge.App.Core;
using Xunit;

// D3c W2: once the setting is on, the app stages the coordinator from a slot-apply-v1 hostw and prepares the target's slot
// from the staged, verified package before handing over; off, nothing here is used.
public sealed class SlotInstallTests : IDisposable
{
    const string SlotApply = "fixture host launcher [slot-apply-v1] [slot-entry-v1] [coordinator-v1]";
    readonly string home = Path.Combine(Path.GetTempPath(), "ab-slot-install-" + Guid.NewGuid().ToString("N"));
    string Root => Path.Combine(home, "install");
    string Package => Path.Combine(Root, "packages", "target.nupkg");
    string Hostw => Path.Combine(Root, "current", "agent-bridge-hostw.exe");
    string Destination => Path.Combine(home, "private-handoff");
    public void Dispose() { if (Directory.Exists(home)) { Directory.Delete(home, recursive: true); } }

    public SlotInstallTests()
    {
        Directory.CreateDirectory(Path.GetDirectoryName(Package)!);
        Directory.CreateDirectory(Path.GetDirectoryName(Hostw)!);
        File.WriteAllBytes(Hostw, HostwBundleTests.Bundle());
        File.WriteAllText(Package, "target package");
    }

    UpdateCoordinatorRequest Request() => new(Root, Path.GetDirectoryName(Package)!, Package,
        HostwBundleTests.Digest(File.ReadAllBytes(Package)), "AgentBridgeApp", "0.2.0", ["--background", "--profile", "default"], 11, 123);

    [Theory]
    [InlineData(@"C:\AgentBridge\slots\0.2.0-abc\AgentBridge.exe", true)]
    [InlineData(@"C:\AgentBridge\current\AgentBridge.exe", false)]
    [InlineData(@"C:\slots\current\AgentBridge.exe", false)]
    [InlineData(null, false)]
    public void Only_an_app_started_from_a_slot_takes_the_slot_locator(string? image, bool slot) =>
        Assert.Equal(slot, SlotInstall.RunsFromSlot(OperatingSystem.IsWindows() || image is null ? image : image.Replace('\\', '/')));

    [Fact]
    public void Only_a_person_turning_the_setting_on_turns_slot_installs_on()
    {
        Directory.CreateDirectory(Root);
        Assert.False(SlotInstall.On(Root));
        Assert.False(SlotInstall.On(null));
        Assert.Null(SlotActivation.Set(Root, true, () => null));
        Assert.True(SlotInstall.On(Root));
    }

    // A package an earlier run downloaded comes back from Velopack without checksums: the digest is the mark's, and only for
    // the version and source it vouches for.
    [Fact]
    public void A_slot_install_takes_its_digest_from_the_download_mark_for_this_version_and_source()
    {
        var mark = new DownloadMark(Path.Combine(home, "update-downloaded.txt"));
        var digest = HostwBundleTests.Digest(File.ReadAllBytes(Package));
        Assert.Throws<PackageMismatchException>(() => SlotInstall.Digest(mark, "0.2.0", "feed|False"));

        mark.Accept(Package, "0.2.0", "feed|False", digest);

        Assert.Equal(digest, SlotInstall.Digest(mark, "0.2.0", "feed|False"));
        Assert.Throws<PackageMismatchException>(() => SlotInstall.Digest(mark, "0.2.0", "feed|True"));
        Assert.Throws<PackageMismatchException>(() => SlotInstall.Digest(mark, "0.3.0", "feed|False"));
    }

    [Fact]
    public void The_slot_is_prepared_from_the_staged_verified_target_and_the_coordinator_is_started_on_its_manifest()
    {
        var request = Request();
        (string Package, string Version, PackageDigest Digest)? prepared = null;

        var (copy, start) = SlotInstall.Stage(new CoordinatorHandoff(Destination, HostwBundleTests.Target, _ => SlotApply), request, Hostw,
            (package, version, digest) => prepared = (package, version, digest));
        using (copy)
        {
            Assert.Equal((Path.Combine(copy.Directory, "target.nupkg"), "0.2.0", request.Digest), prepared);
            Assert.Equal("target package", File.ReadAllText(prepared!.Value.Package));
            Assert.Equal((copy.ImagePath, copy.Directory, false), (start.FileName, start.WorkingDirectory, start.UseShellExecute));
            Assert.Equal(["--coordinator-v1", copy.ManifestPath], start.ArgumentList);
        }
    }

    [Fact]
    public void A_hostw_without_slot_apply_stages_nothing_and_prepares_no_slot()
    {
        var prepared = false;
        Assert.ThrowsAny<Exception>(() => SlotInstall.Stage(new CoordinatorHandoff(Destination, HostwBundleTests.Target, _ => "fixture host launcher [coordinator-v1]"),
            Request(), Hostw, (_, _, _) => prepared = true));
        Assert.False(prepared);
    }

    [Fact]
    public void A_slot_that_cannot_be_prepared_lets_the_staged_copy_go()
    {
        string? staged = null;
        Assert.Throws<InvalidDataException>(() => SlotInstall.Stage(new CoordinatorHandoff(Destination, HostwBundleTests.Target, _ => SlotApply), Request(), Hostw,
            (package, _, _) => { staged = package; throw new InvalidDataException("slot"); }));
        // Released and deleted: no coordinator runs on it.
        Assert.False(Directory.Exists(Path.GetDirectoryName(staged!)));
    }

    // U9 (#6842): a low-disk deferral, retried at every poll, never leaves a coordinator copy behind to fill the disk further.
    [Fact]
    public void Repeated_low_disk_deferrals_leave_no_coordinator_copies()
    {
        for (var i = 0; i < 3; i++)
        {
            Assert.Throws<LowDiskException>(() => SlotInstall.Stage(new CoordinatorHandoff(Destination, HostwBundleTests.Target, _ => SlotApply), Request(), Hostw,
                (_, _, _) => throw new LowDiskException("Not enough disk space to install the update (needs 1.2 GB, has 300 MB).")));
        }
        Assert.Empty(Directory.GetDirectories(Destination));
    }
}
