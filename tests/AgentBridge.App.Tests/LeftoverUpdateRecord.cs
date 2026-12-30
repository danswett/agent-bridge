using System.Text.Json;
using AgentBridge.App.Core;

// #8406: an update-txn.json, which nothing on main writes, left in an installation's root. Written as plain JSON, never
// through UpdateTransaction, so these tests do not keep that class alive. Readable, it is the well-formed record of a
// switch to next (from previous, or from legacy current when that is null) pending health; otherwise it is "{}", which
// the old readers refused as an update in an unknown state.
static class LeftoverUpdateRecord
{
    static readonly SlotPointer.Target Some = new(new($"slots/0.9.0-{new string('f', 64)}", "0.9.0",
        new(PackageDigest.Sha256, new string('f', 64)), "identity"), "packages/0.9.0.nupkg");

    public static void Write(string root, bool readable, SlotPointer.Target? next = null, SlotPointer.Target? previous = null) =>
        File.WriteAllText(Path.Combine(root, "update-txn.json"), !readable ? "{}" : JsonSerializer.Serialize(new
        {
            Transaction = "0123456789abcdef0123456789abcdef", Generation = 3, Phase = "pending-health", Release = (next ?? Some).Slot.Version,
            Next = next ?? Some, Previous = previous, OldPair = new { HostPid = 100, HostStarted = 200, LauncherPid = 101, LauncherStarted = 201 },
            UpdateDeadline = new DateTimeOffset(2099, 1, 1, 0, 0, 0, TimeSpan.Zero),
        }));
}
