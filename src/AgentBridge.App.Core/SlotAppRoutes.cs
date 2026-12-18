using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.ComTypes;
using System.Runtime.Versioning;
using AgentBridge.Local;
using AgentBridge.Protocol;

namespace AgentBridge.App.Core;

// Dec 18, 2026: with slots on, Velopack's Start-menu and desktop shortcuts still started current\AgentBridge.exe, which
// a slot install never writes: the release from before slots, an app the slot's host refuses (it is not the app beside
// it) and which can install nothing. A slot install routed only the logon task, the Run entry and PATH through the root
// launcher (StableEntryRoutes). Here: the shortcuts follow, and a legacy app started while a slot is active hands over.
public static class SlotAppRoutes
{
    // Set for the root launcher a legacy app hands over to, and so for what that launcher starts: a launcher that finds
    // no usable slot starts legacy current again, which must then stay rather than hand over for ever. Program clears it.
    public const string HandedOver = "AGENT_BRIDGE_SLOT_HANDOVER";

    // The installation's root when image is its current\AgentBridge.exe while a slot is active (a pointer that can be
    // read, whose slot holds the app); null for anything else.
    public static string? LegacyBesideSlot(string? image) => image is not null
        && Path.GetDirectoryName(Path.GetFullPath(image)) is { } folder
        && string.Equals(Path.GetFileName(folder), "current", StringComparison.OrdinalIgnoreCase)
        && SlotLayout.ActiveEntry(folder, "AgentBridge.exe") is not null ? Path.GetDirectoryName(folder) : null;

    // What a legacy app starts in its place, before it looks for updates or its host: the root launcher, with the same
    // arguments and the marker. Null to stay: not legacy beside a slot, already handed over once, no launcher, or
    // started inside an agent session (insideAgent, LifecycleGuard.Refusal): this process ends once it has handed over,
    // which would cut the ancestry the host tells an agent by, so what an agent starts stays what the host refuses.
    public static ProcessStartInfo? Handover(string? image, IReadOnlyList<string> args, string? handedOver, Func<string?> insideAgent, Action<string> log)
    {
        if (LegacyBesideSlot(image) is not { } root) { return null; }
        if (!string.IsNullOrEmpty(handedOver))
        {
            log("stable entry: the root launcher started the app from before slots although a slot is active (the slot is unusable); it stays, and is not handed over again");
            return null;
        }
        var alias = Path.Combine(root, "AgentBridge.exe");
        if (!File.Exists(alias)) { log("stable entry: a slot is active but the root launcher is missing; the app from before slots stays"); return null; }
        if (insideAgent() is { } why) { log($"stable entry: not handed over to the root launcher, as this is running {why}; the app from before slots stays"); return null; }
        var start = new ProcessStartInfo(alias) { UseShellExecute = false, WorkingDirectory = root };
        foreach (var arg in args) { start.ArgumentList.Add(arg); }
        start.Environment[HandedOver] = "1";
        return start;
    }

    public interface IShortcuts
    {
        IEnumerable<string> Links();
        string? Target(string link);
        void Point(string link, string target, string workingDirectory);
    }

    // At each start of the installed app. Slots active: every shortcut that targets current\AgentBridge.exe, or the
    // root's own launch stub, targets the root launcher. No pointer (slots turned off, SlotPointer.RestoreLegacy): those
    // go back to current. Only shortcuts that exist and target exactly those files, and nothing at all in an
    // installation that never bootstrapped slots (no ledger). Velopack's own update leaves a shortcut whose target
    // exists as it is (shortcuts.rs, 1.2.161), so one routed here stays routed. Returns how many changed.
    public static int RouteShortcuts(string root, IShortcuts shortcuts, Action<string>? log = null)
    {
        root = Path.GetFullPath(root);
        var alias = Path.Combine(root, "AgentBridge.exe");
        var legacy = Path.Combine(root, "current", "AgentBridge.exe");
        var active = File.Exists(Path.Combine(root, "active-slot.json"));
        if (!File.Exists(Path.Combine(root, "stable-entry.json")) || !File.Exists(alias) || !File.Exists(active ? Path.Combine(root, "agent-bridge-hostw.exe") : legacy)) { return 0; }
        string[] from = active ? [legacy, Path.Combine(root, Product.Name + ".exe")] : [alias];
        var changed = 0;
        foreach (var link in shortcuts.Links())
        {
            try
            {
                if (shortcuts.Target(link) is not { Length: > 0 } target || !from.Contains(Path.GetFullPath(target), StringComparer.OrdinalIgnoreCase)) { continue; }
                shortcuts.Point(link, active ? alias : legacy, active ? root : Path.GetDirectoryName(legacy)!);
                changed++;
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
            { log?.Invoke($"stable-entry routes: shortcut {Path.GetFileName(link)} left as it is ({e.Message})"); }
        }
        if (changed > 0) { log?.Invoke($"stable-entry routes: {changed} shortcut(s) now start {(active ? "the root launcher" : "legacy current")}"); }
        return changed;
    }
}

// The person's shortcuts (.lnk) where Velopack puts and looks for the app's: the desktop, the Start menu and the pins.
// Shell links are apartment-threaded COM objects, so each call runs on its own STA thread; a failure is an IOException.
[SupportedOSPlatform("windows")]
public sealed class ShellShortcuts(params (string Folder, bool Deep)[] folders) : SlotAppRoutes.IShortcuts
{
    public static ShellShortcuts ForUser() => new(
        (Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory), false),
        (Environment.GetFolderPath(Environment.SpecialFolder.StartMenu), true),
        (Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "Microsoft", "Internet Explorer", "Quick Launch", "User Pinned"), true));

    public IEnumerable<string> Links() => folders.Where(f => f.Folder.Length > 0 && Directory.Exists(f.Folder))
        .SelectMany(f => Directory.EnumerateFiles(f.Folder, "*.lnk", new EnumerationOptions { RecurseSubdirectories = f.Deep, IgnoreInaccessible = true }));

    public string? Target(string link) => OnSta(shell =>
    {
        ((IPersistFile)shell).Load(link, 0);
        var path = new System.Text.StringBuilder(1024);
        shell.GetPath(path, path.Capacity, 0, 0);
        return path.ToString();
    });

    // Only the target and the working directory change: the icon, the arguments and the app id Velopack gave it stay.
    public void Point(string link, string target, string workingDirectory) => OnSta(shell =>
    {
        var file = (IPersistFile)shell;
        if (File.Exists(link)) { file.Load(link, 2); }
        shell.SetPath(target);
        shell.SetWorkingDirectory(workingDirectory);
        file.Save(link, true);
        return "";
    });

    static string OnSta(Func<IShellLinkW, string> work)
    {
        string? result = null;
        Exception? failure = null;
        var thread = new Thread(() =>
        {
            var shell = (IShellLinkW)(object)new ShellLink();
            try { result = work(shell); }
            catch (Exception e) { failure = e; }
            finally { Marshal.FinalReleaseComObject(shell); }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        thread.Join();
        return failure is null ? result! : throw new IOException(failure.Message, failure);
    }

    [ComImport, Guid("00021401-0000-0000-C000-000000000046")]
    sealed class ShellLink;

    // IShellLinkW in vtable order; the slots never called here are placeholders.
    [ComImport, Guid("000214F9-0000-0000-C000-000000000046"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IShellLinkW
    {
        void GetPath([Out, MarshalAs(UnmanagedType.LPWStr)] System.Text.StringBuilder file, int size, nint findData, uint flags);
        void GetIDList(); void SetIDList(); void GetDescription(); void SetDescription(); void GetWorkingDirectory();
        void SetWorkingDirectory([MarshalAs(UnmanagedType.LPWStr)] string directory);
        void GetArguments(); void SetArguments(); void GetHotkey(); void SetHotkey(); void GetShowCmd(); void SetShowCmd();
        void GetIconLocation(); void SetIconLocation(); void SetRelativePath(); void Resolve();
        void SetPath([MarshalAs(UnmanagedType.LPWStr)] string file);
    }
}
