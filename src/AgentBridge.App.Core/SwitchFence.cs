using System.Text.Json;

namespace AgentBridge.App.Core;

// U7e of #6367 (no-restart-update-architecture.md, U7): the in-place install (Update.exe, which ends every process of the
// installation) and a host-only switch never overlap, whoever started either. Each side takes its own record before it
// reads the other's, so whichever comes second sees the first:
// * the in-place side (Enter) opens inplace-apply.lock alone, then reads the switch's records: a writer intent (a switch
//   being admitted) or an update transaction in any phase (published, pending health, recovering, aborting, or terminal
//   failed recovery, whose custody stays), or records that cannot be read, let the lock go and refuse. The handle is
//   inheritable: Update.exe, started while it is held, holds it too until it ends, even past its starter. The starter
//   lets it go before it starts anything else (the app again), so nothing longer-lived inherits it.
// * the switch's committer, its writer intent already standing, asks InPlaceUnderWay among its gates under the lock,
//   before its record and again at its commit point: a lock someone holds (or that cannot be looked at) refuses.
// The OS takes the lock for one opener at a time, so two in-place installs never both hold it. Refusal alone is a quick
// early answer, never the exclusion.
public static class SwitchFence
{
    public const string InPlaceFile = "inplace-apply.lock";

    // Null when no switch is under way; otherwise why the in-place install waits.
    public static string? Refusal(string root)
    {
        try
        {
            if (new WriterIntent(root).Read() is not null) { return "a host-only switch is being admitted"; }
            if (new UpdateTransaction(root).Read() is not null) { return "a host-only switch is under way"; }
            return null;
        }
        catch (Exception e) when (e is InvalidDataException or JsonException or IOException or UnauthorizedAccessException)
        { return "whether a host-only switch is under way can't be read"; }
    }

    // The in-place side: the lock, then the switch's records. Throws why not (the lock let go); otherwise the lock, let go
    // when disposed.
    // writable stands in for the root's own check in tests. Velopack's apply relaunches itself elevated (runas, which
    // inherits nothing) when the root is not writable (apply_windows_impl.rs is_directory_writable), and its parent gives
    // up on it after 10 minutes: never on this path, where the fence must outlast every worker.
    // The lock comes first: two installs probing at once could leave the probe file delete-pending, and the winner's
    // Update.exe would then find the root unwritable and elevate outside the fence. Every refusal lets the lock go.
    public static IDisposable Enter(string root, Func<string, bool>? writable = null)
    {
        FileStream held;
        try
        {
            held = new FileStream(Path.Combine(root, InPlaceFile), FileMode.OpenOrCreate, FileAccess.ReadWrite, Exclusive);
        }
        catch (IOException e) when (e is not FileNotFoundException and not DirectoryNotFoundException)
        { throw new InvalidOperationException("another in-place install is under way", e); }
        catch (UnauthorizedAccessException e) { throw new InvalidOperationException("this installation can only be updated in place as an administrator; nothing was installed", e); }
        if (!(writable ?? Writable)(root))
        {
            held.Dispose();
            throw new InvalidOperationException("this installation can only be updated in place as an administrator; nothing was installed");
        }
        if (Refusal(root) is { } switching)
        {
            held.Dispose();
            throw new InvalidOperationException(switching);
        }
        return held;
    }

    // Inheritable only on Windows (Update.exe holds it). Elsewhere .NET takes flock's exclusive lock only for exactly
    // FileShare.None: None | Inheritable becomes a shared one, which no other opener's shared probe is kept out by.
    static FileShare Exclusive => OperatingSystem.IsWindows() ? FileShare.None | FileShare.Inheritable : FileShare.None;

    // Exactly Velopack's own check (windows/util.rs is_directory_writable): .velopack_dir_test created or truncated for
    // writing, shared for reading, writing and deleting (Rust's default), deleted on close.
    static bool Writable(string root)
    {
        try
        {
            using var probe = new FileStream(Path.Combine(root, ".velopack_dir_test"), FileMode.Create, FileAccess.Write,
                FileShare.ReadWrite | FileShare.Delete, 1, FileOptions.DeleteOnClose);
            return true;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return false; }
    }

    // The switch's side: why the commit waits while an in-place install is under way, or null.
    public static string? InPlaceUnderWay(string root)
    {
        try
        {
            using var probe = new FileStream(Path.Combine(root, InPlaceFile), FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            return null;
        }
        catch (Exception e) when (e is FileNotFoundException or DirectoryNotFoundException) { return null; }
        catch (IOException) { return "an in-place install is under way"; }
        catch (UnauthorizedAccessException) { return "whether an in-place install is under way can't be read"; }
    }
}
