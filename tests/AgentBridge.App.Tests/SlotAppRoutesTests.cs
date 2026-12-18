using AgentBridge.App.Core;
using Xunit;

// Dec 18, 2026: a shortcut started current\AgentBridge.exe, the release from before slots, on a machine whose slots were
// on; the slot's host refused it and it could install nothing.
public sealed partial class SlotPreparationTests
{
    string LegacyApp => Path.Combine(Root, "current", "AgentBridge.exe");
    string Launcher => Path.Combine(Root, "AgentBridge.exe");

    SlotPointer.Target ActiveSlot()
    {
        MigrationLegacy();
        var package = MigrationPackage("active");
        return Migration().Activate(package.File, Version, package.Digest);
    }

    [Fact]
    public void A_legacy_app_beside_an_active_slot_hands_over_to_the_root_launcher_with_its_arguments()
    {
        var target = ActiveSlot();
        var logs = new List<string>();
        var start = SlotAppRoutes.Handover(LegacyApp, ["--background", "--profile", "work"], null, () => null, logs.Add)!;
        Assert.Equal((Launcher, Root, false), (start.FileName, start.WorkingDirectory, start.UseShellExecute));
        Assert.Equal(["--background", "--profile", "work"], start.ArgumentList);
        Assert.Equal("1", start.Environment[SlotAppRoutes.HandedOver]);
        Assert.Empty(logs);
        // Neither the slot's own app nor the launcher hands over.
        Assert.Null(SlotAppRoutes.Handover(Path.Combine(Root, target.Slot.RelativePath, "AgentBridge.exe"), [], null, () => null, logs.Add));
        Assert.Null(SlotAppRoutes.Handover(Launcher, [], null, () => null, logs.Add));
        Assert.Null(SlotAppRoutes.Handover(null, [], null, () => null, logs.Add));
        Assert.Empty(logs);
        // Started inside an agent session it stays: handing over would end the process the host tells an agent by.
        Assert.Null(SlotAppRoutes.Handover(LegacyApp, [], null, () => "inside the copilot session 1a2b3c4d", logs.Add));
        Assert.Equal("stable entry: not handed over to the root launcher, as this is running inside the copilot session 1a2b3c4d; the app from before slots stays", Assert.Single(logs));
    }

    [Fact]
    public void A_launcher_that_falls_back_to_the_legacy_app_is_not_handed_over_to_again()
    {
        ActiveSlot();
        var first = SlotAppRoutes.Handover(LegacyApp, [], null, () => null, _ => { })!;
        // A pointer the launcher refuses (its generation), though it still names the slot: the launcher starts legacy current.
        File.WriteAllText(PointerFile, File.ReadAllText(PointerFile).Replace("\"Generation\":1", "\"Generation\":0", StringComparison.Ordinal));
        using (var launch = SlotEntry.Resolve(Root, "AgentBridge.exe")) { Assert.Equal(LegacyApp, launch.Executable); }
        Assert.Equal(Root, SlotAppRoutes.LegacyBesideSlot(LegacyApp));
        var logs = new List<string>();
        Assert.Null(SlotAppRoutes.Handover(LegacyApp, [], first.Environment[SlotAppRoutes.HandedOver], () => null, logs.Add));
        Assert.Contains("it stays, and is not handed over again", Assert.Single(logs), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("no-pointer")]
    [InlineData("unreadable-pointer")]
    [InlineData("no-launcher")]
    public void A_legacy_app_stays_where_no_slot_is_active_or_no_launcher_can_take_it(string state)
    {
        ActiveSlot();
        if (state == "no-pointer") { File.Delete(PointerFile); }
        else if (state == "unreadable-pointer") { File.WriteAllText(PointerFile, "{"); }
        else { File.Delete(Launcher); }
        var logs = new List<string>();
        Assert.Null(SlotAppRoutes.Handover(LegacyApp, ["--background"], null, () => null, logs.Add));
        Assert.Equal(state == "no-launcher", SlotAppRoutes.LegacyBesideSlot(LegacyApp) is not null);
        Assert.Equal(state == "no-launcher" ? 1 : 0, logs.Count);
    }

    sealed class FakeShortcuts : SlotAppRoutes.IShortcuts
    {
        public readonly Dictionary<string, (string Target, string Folder)> All = new();
        public IEnumerable<string> Links() => All.Keys.ToArray();
        public string? Target(string link) => All[link].Target is "unreadable" ? throw new IOException("the link can't be read") : All[link].Target;
        public void Point(string link, string target, string workingDirectory) => All[link] = (target, workingDirectory);
    }

    [Fact]
    public void Shortcuts_follow_the_root_launcher_while_a_slot_is_active_and_go_back_when_slots_are_off()
    {
        ActiveSlot();
        var current = Path.Combine(Root, "current");
        var stub = Path.Combine(Root, "Slipgates.exe");
        var shortcuts = new FakeShortcuts
        {
            All =
            {
                ["start"] = (LegacyApp.ToUpperInvariant(), current), ["desktop"] = (stub, Root), ["broken"] = ("unreadable", ""),
                ["host"] = (Path.Combine(current, "agent-bridge-host.exe"), current), ["other"] = (@"C:\Elsewhere\AgentBridge.exe", @"C:\Elsewhere"), ["empty"] = ("", ""),
            },
        };
        var untouched = new[] { "broken", "host", "other", "empty" }.ToDictionary(k => k, k => shortcuts.All[k]);
        var logs = new List<string>();
        Assert.Equal(2, SlotAppRoutes.RouteShortcuts(Root, shortcuts, logs.Add));
        Assert.Equal((Launcher, Root), shortcuts.All["start"]);
        Assert.Equal((Launcher, Root), shortcuts.All["desktop"]);
        Assert.All(untouched, kept => Assert.Equal(kept.Value, shortcuts.All[kept.Key]));
        Assert.Equal(["stable-entry routes: shortcut broken left as it is (the link can't be read)", "stable-entry routes: 2 shortcut(s) now start the root launcher"], logs);
        Assert.Equal(0, SlotAppRoutes.RouteShortcuts(Root, shortcuts));

        // Slots turned off (the pointer removed, SlotPointer.RestoreLegacy): back to current, which a legacy install replaces.
        File.Delete(PointerFile);
        Assert.Equal(2, SlotAppRoutes.RouteShortcuts(Root, shortcuts));
        Assert.Equal((LegacyApp, current), shortcuts.All["start"]);
        Assert.Equal((LegacyApp, current), shortcuts.All["desktop"]);
        Assert.All(untouched, kept => Assert.Equal(kept.Value, shortcuts.All[kept.Key]));
    }

    [Theory]
    [InlineData("stable-entry.json")]
    [InlineData("AgentBridge.exe")]
    [InlineData("agent-bridge-hostw.exe")]
    public void No_shortcut_is_touched_in_an_installation_without_its_slot_bootstrap(string missing)
    {
        ActiveSlot();
        File.Delete(Path.Combine(Root, missing));
        var shortcuts = new FakeShortcuts { All = { ["start"] = (LegacyApp, Path.Combine(Root, "current")), ["launcher"] = (Launcher, Root) } };
        Assert.Equal(0, SlotAppRoutes.RouteShortcuts(Root, shortcuts));
        File.Delete(PointerFile);
        Assert.Equal(missing == "agent-bridge-hostw.exe" ? 1 : 0, SlotAppRoutes.RouteShortcuts(Root, shortcuts));
        Assert.Equal(LegacyApp, shortcuts.All["start"].Target);
    }

    [Fact, System.Runtime.Versioning.SupportedOSPlatform("windows")]
    public void A_real_shortcut_is_found_read_and_pointed_at_the_root_launcher()
    {
        if (!OperatingSystem.IsWindows()) { return; }
        ActiveSlot();
        var folder = Directory.CreateDirectory(Path.Combine(temp, "links", "Programs")).FullName;
        var link = Path.Combine(folder, "Slipgates.lnk");
        var shell = new ShellShortcuts((Path.GetDirectoryName(folder)!, true), (Path.Combine(temp, "absent"), false));
        shell.Point(link, LegacyApp, Path.Combine(Root, "current"));
        Assert.Equal(new[] { link }, shell.Links());
        Assert.Equal(LegacyApp, shell.Target(link), ignoreCase: true);
        Assert.Empty(new ShellShortcuts((Path.GetDirectoryName(folder)!, false)).Links());
        // As another writer leaves one (Velopack sets more than the target): what is not the target stays.
        dynamic written = ((dynamic)Activator.CreateInstance(Type.GetTypeFromProgID("WScript.Shell")!)!).CreateShortcut(link);
        written.Arguments = "--profile work";
        written.Save();
        Assert.Equal(1, SlotAppRoutes.RouteShortcuts(Root, shell));
        Assert.Equal(Launcher, shell.Target(link), ignoreCase: true);
        Assert.Equal("--profile work", (string)((dynamic)Activator.CreateInstance(Type.GetTypeFromProgID("WScript.Shell")!)!).CreateShortcut(link).Arguments);
        File.WriteAllText(link, "not a shortcut");
        Assert.Throws<IOException>(() => shell.Target(link));
    }
}
