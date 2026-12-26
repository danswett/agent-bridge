using System.Runtime.InteropServices;
using System.Text.RegularExpressions;
using AgentBridge.Host.Core.Updates;
using AgentBridge.Protocol;

namespace AgentBridge.App.Core;

// #2756: an installer of the other architecture (the Intel/AMD one on an Arm PC, which Windows runs emulated and slower)
// stops with a plain message and this version's installer for this PC. Arm on Intel/AMD never starts at all (Windows
// refuses it), so that direction is said only for completeness. Anything else, or a match, goes ahead.
public static partial class ArchitectureCheck
{
    public sealed record Mismatch(string Message, string Button, Uri Installer);

    public static Mismatch? Check(Architecture build, Architecture machine, string version) => (build, machine) switch
    {
        (Architecture.X64, Architecture.Arm64) => new(
            $"This is the Intel/AMD (x64) build of {Product.Name}, but this PC is Arm. Install the Arm build instead: it runs natively, not emulated.",
            "Get the Arm installer", Installer("win-arm64", version)),
        (Architecture.Arm64, Architecture.X64) => new(
            $"This is the Arm build of {Product.Name}, but this PC is Intel/AMD (x64). Install the Intel/AMD build instead.",
            "Get the Intel/AMD installer", Installer("win", version)),
        _ => null,
    };

    // The installer each channel publishes (build/app-channels.ps1, named after the App project's Product, the brand
    // name), from the release of this version; a version that is not a release links the releases page.
    static Uri Installer(string channel, string version) => ReleaseVersion().IsMatch(version)
        ? new($"{ReleaseDiscovery.DownloadPrefix}v{version}/{Product.Name}-{channel}-Setup.exe")
        : new($"{ReleaseDiscovery.Repository}/releases");

    // The PC's own architecture from IsWow64Process2's native machine (IMAGE_FILE_MACHINE_*); null for any other, so an
    // unknown machine is never warned about.
    public static Architecture? Machine(ushort nativeMachine) => nativeMachine switch
    {
        0x8664 => Architecture.X64,
        0xAA64 => Architecture.Arm64,
        _ => null,
    };

    // The version whose notice was answered, either way, so it is not said again for that version. A store that cannot be
    // read or written only means the notice is said again.
    public static bool Remembered(string file, string version)
    {
        try { return File.ReadAllText(file).Trim() == version; }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return false; }
    }

    public static void Remember(string file, string version)
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(file)!);
            File.WriteAllText(file, version);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    }

    [GeneratedRegex(@"^[0-9]{1,9}\.[0-9]{1,9}\.[0-9]{1,9}$")]
    private static partial Regex ReleaseVersion();
}

// #2756: a start-up notice shown in its turn: taken only when the screen is free, back again if it was not answered (it
// could not be shown), and anything else that asked for the screen meanwhile (Send feedback) goes once it closes.
public sealed class StartupNotice<T> where T : class
{
    T? pending;
    Action? after;

    public bool Showing { get; private set; }
    public bool Pending => pending is not null;

    public void Offer(T notice) => pending = notice;

    public T? Take(bool screenFree)
    {
        if (pending is not { } notice || Showing || !screenFree) { return null; }
        (pending, Showing) = (null, true);
        return notice;
    }

    // True when it is showing, and next goes once it closes (the latest asked).
    public bool Defer(Action next)
    {
        if (!Showing) { return false; }
        after = next;
        return true;
    }

    public Action? Closed(T notice, bool answered)
    {
        Showing = false;
        if (!answered) { pending ??= notice; }
        var next = after;
        after = null;
        return next;
    }
}