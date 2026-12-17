using System.Diagnostics;

namespace AgentBridge.App.Core;

// D3c W2 (update-coordinator.md C2/C3, U3 of #6637): the app's install once the activation setting is on. Off, the legacy
// InPlaceHandoff installs exactly as before. On, the app stages the coordinator copy of the installed hostw (it must carry
// slot-apply-v1), prepares the target's slot and the root aliases from the staged, verified package (SlotMigration.Prepare:
// nothing is published, legacy current stays intact), and hands over to the coordinator (--coordinator-v1), which publishes
// the slot once this app has exited and starts the app from it. The hosts keep running (IUpdater.KeepsHostRunning).
public static class SlotInstall
{
    public static bool On(string? root) => root is { Length: > 0 } && SlotActivation.IsOn(root);

    // An app started from root\slots\<name>\ by the coordinator, which needs the slot-aware locator (D3b) for its installed
    // identity. Legacy current never counts, even in an installation whose root is named slots.
    public static bool RunsFromSlot(string? image) => image is not null
        && Path.GetDirectoryName(Path.GetFullPath(image)) is { } folder
        && !string.Equals(Path.GetFileName(folder), "current", StringComparison.OrdinalIgnoreCase)
        && string.Equals(Path.GetFileName(Path.GetDirectoryName(folder)), "slots", StringComparison.OrdinalIgnoreCase);

    // The digest a slot install verifies the package against: the mark's, bound to the version and the source selected now,
    // as the legacy hand-over takes it (PackageHandoff.Prepare). Never the release asset's own checksums: Velopack builds a
    // package an earlier run downloaded (#516) without them, and they carry no source.
    public static PackageDigest Digest(DownloadMark mark, string version, string source) => mark.DigestFor(version, source)
        ?? throw new PackageMismatchException($"no package downloaded for {version} from the source selected now has been checked; nothing was installed");

    // The staged copy (held until this process exits) and the coordinator's start. prepareSlot is SlotMigration.Prepare.
    public static (CoordinatorHandoff.Copy Copy, ProcessStartInfo Start) Stage(CoordinatorHandoff handoff, UpdateCoordinatorRequest request,
        string installedHostw, Action<string, string, PackageDigest> prepareSlot)
    {
        var copy = handoff.Prepare(request, installedHostw, requireSlotApply: true);
        try
        {
            prepareSlot(Path.Combine(copy.Directory, "target.nupkg"), request.TargetVersion, request.Digest);
            var start = new ProcessStartInfo(copy.ImagePath) { UseShellExecute = false, CreateNoWindow = true, WorkingDirectory = copy.Directory };
            start.ArgumentList.Add("--coordinator-v1");
            start.ArgumentList.Add(copy.ManifestPath);
            return (copy, start);
        }
        catch { copy.Discard(); throw; }
    }
}
