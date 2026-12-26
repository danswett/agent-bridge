using AgentBridge.App.Core;
using AgentBridge.Transport.Tests;
using Xunit;

// #6494's sharing violations (Velopack's in-place apply failing with code 32 on files a running app or host holds, so
// the update "did not take") cannot arise in the slot flow: activation writes a new slot and switches the pointer,
// never replacing a file in use.
public sealed partial class SlotPreparationTests
{
    [WindowsFact("sharing violations are Windows file-sharing semantics")]
    public void Activation_succeeds_while_every_file_of_the_running_slot_is_held_open()
    {
        MigrationLegacy();
        var first = MigrationPackage("first");
        var running = Migration().Activate(first.File, Version, first.Digest);
        var held = new List<FileStream>();
        try
        {
            // Held as a running app and host hold their files: writes and deletes refused, reads shared.
            foreach (var path in Directory.EnumerateFiles(Path.Combine(Root, running.Slot.RelativePath), "*", SearchOption.AllDirectories))
            { held.Add(new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read)); }
            var second = MigrationPackage("second");

            var activated = Migration().Activate(second.File, Version, second.Digest);

            using var active = new SlotPointer(Root).Read()!;
            Assert.Equal((activated, (long?)2), (active.Target, active.Generation));
            Assert.NotEqual(running.Slot.RelativePath, activated.Slot.RelativePath);
            // The running slot is untouched and still open: nothing had to close.
            Assert.All(held, file => Assert.True(file.CanRead));
            Assert.True(Directory.Exists(Path.Combine(Root, running.Slot.RelativePath)));
        }
        finally { held.ForEach(file => file.Dispose()); }
    }

    // #7820: an apply admitted before slots were turned off publishes no slot over that.
    [WindowsFact("the install lock is a Windows file-sharing lock")]
    public void Activation_publishes_no_slot_once_slots_are_turned_off()
    {
        MigrationLegacy();
        var package = MigrationPackage("first");
        var migration = Migration();
        Assert.Null(SlotActivation.Set(Root, false, () => null));

        Assert.Throws<InvalidOperationException>(() => migration.Activate(package.File, Version, package.Digest));

        Assert.Null(new SlotPointer(Root).Generation());
        Assert.False(File.Exists(Path.Combine(Root, "stable-entry.json")));
    }
}
