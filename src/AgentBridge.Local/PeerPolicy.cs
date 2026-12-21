using System.ComponentModel;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Security.Principal;

namespace AgentBridge.Local;

// Who is on the other end of a pipe connection: the client process, its user and whether it
// runs elevated. The host serves only its own user, elevated or not, and never lets an
// unelevated process reach an elevated host. Ancestry is the
// process and its ancestors, nearest first (ProcessChain), from which the host tells its app
// from an agent session; unknown when they could not be traced, as on a Unix socket for now.
public sealed record PipePeer(int ProcessId, string? User, bool? Elevated, string? ProcessName)
{
    public ProcessAncestry Ancestry { get; init; } = ProcessAncestry.Unknown;
    public IReadOnlyList<PeerProcess> Chain => Ancestry.Processes;
}

// Why the host refused a connection. Code is stable for scripts and other agents to branch on;
// Reason is the sentence a person reads.
public sealed record PeerRefusal(string Code, string Reason)
{
    public const string Unverified = "unverified";
    public const string OtherUser = "other-user";
    public const string ElevationMismatch = "elevation-mismatch";
    // The pipe is not this user's: its server runs as another user, or its access list shut
    // this process out (an unelevated process reaching an elevated host's pipe).
    public const string PipeOwner = "pipe-owner";
}

public static class PeerPolicy
{
    // Whether this process runs elevated (as administrator under UAC). False off Windows.
    public static bool SelfElevated() => OperatingSystem.IsWindows() && WindowsPeers.CurrentElevated();

    // Null when the peer may use the host; otherwise a typed refusal (code plus why), which the
    // client is told. Not knowing who it is counts as a refusal: the check fails closed.
    public static PeerRefusal? Refuse(PipePeer peer, string selfUser, bool selfElevated)
    {
        if (peer.User is null || peer.Elevated is null) { return new(PeerRefusal.Unverified, "the host could not verify the connecting process"); }
        if (!string.Equals(peer.User, selfUser, StringComparison.OrdinalIgnoreCase)) { return new(PeerRefusal.OtherUser, "the host serves only the user it runs as"); }
        // The same user elevated is still that user (#9085): an admin shell's send reaches an
        // unelevated host. Only the reverse is refused, since it would hand an unelevated
        // process an administrator's host.
        if (peer.Elevated == false && selfElevated)
        {
            return new(PeerRefusal.ElevationMismatch, "the host runs as administrator and this process does not; start the host as the signed-in user, or run this process as administrator");
        }
        return null;
    }

    // The client's half: the process serving the pipe must run as this user, so a pipe another
    // user created under the name is never talked to. Its elevation does not matter.
    public static PeerRefusal? RefuseServer(string? serverUser, string selfUser) =>
        serverUser is null ? new(PeerRefusal.PipeOwner, "this process could not verify who serves the host's pipe")
        : !string.Equals(serverUser, selfUser, StringComparison.OrdinalIgnoreCase) ? new(PeerRefusal.PipeOwner, "the host's pipe is served by another user")
        : null;
}

[SupportedOSPlatform("windows")]
static class WindowsPeers
{
    public static string CurrentUser() => WindowsIdentity.GetCurrent().User!.Value;

    public static bool CurrentElevated()
    {
        using var identity = WindowsIdentity.GetCurrent();
        return IsElevated(identity.AccessToken.DangerousGetHandle()) ?? false;
    }

    public static PipePeer Of(NamedPipeServerStream pipe)
    {
        if (!GetNamedPipeClientProcessId(pipe.SafePipeHandle, out var pid)) { return new PipePeer(0, null, null, null); }
        string? name = null;
        try { using var p = System.Diagnostics.Process.GetProcessById((int)pid); name = p.ProcessName; }
        catch (Exception e) when (e is ArgumentException or InvalidOperationException or Win32Exception) { }
        var process = OpenProcess(ProcessQueryLimitedInformation, false, pid);
        if (process == IntPtr.Zero) { return new PipePeer((int)pid, null, null, name); }
        try
        {
            if (!OpenProcessToken(process, TokenQuery, out var token)) { return new PipePeer((int)pid, null, null, name); }
            try
            {
                using var identity = new WindowsIdentity(token);
                return new PipePeer((int)pid, identity.User?.Value, IsElevated(token), name) { Ancestry = ProcessChain.Read((int)pid) };
            }
            finally { CloseHandle(token); }
        }
        finally { CloseHandle(process); }
    }

    // The user the process serving a client's pipe runs as; null when it cannot be read.
    public static string? ServerUser(NamedPipeClientStream pipe)
    {
        if (!GetNamedPipeServerProcessId(pipe.SafePipeHandle, out var pid)) { return null; }
        var process = OpenProcess(ProcessQueryLimitedInformation, false, pid);
        if (process == IntPtr.Zero) { return null; }
        try
        {
            if (!OpenProcessToken(process, TokenQuery, out var token)) { return null; }
            try { using var identity = new WindowsIdentity(token); return identity.User?.Value; }
            finally { CloseHandle(token); }
        }
        finally { CloseHandle(process); }
    }

    static bool? IsElevated(IntPtr token)
    {
        var size = Marshal.SizeOf<int>();
        var buffer = Marshal.AllocHGlobal(size);
        try
        {
            if (!GetTokenInformation(token, TokenElevation, buffer, size, out _)) { return null; }
            return Marshal.ReadInt32(buffer) != 0;
        }
        finally { Marshal.FreeHGlobal(buffer); }
    }

    const uint ProcessQueryLimitedInformation = 0x1000;
    const uint TokenQuery = 0x0008;
    const int TokenElevation = 20;

    [DllImport("kernel32.dll", SetLastError = true)]
    static extern bool GetNamedPipeClientProcessId(Microsoft.Win32.SafeHandles.SafePipeHandle pipe, out uint processId);

    [DllImport("kernel32.dll", SetLastError = true)]
    static extern bool GetNamedPipeServerProcessId(Microsoft.Win32.SafeHandles.SafePipeHandle pipe, out uint processId);

    [DllImport("kernel32.dll", SetLastError = true)]
    static extern IntPtr OpenProcess(uint access, bool inherit, uint processId);

    [DllImport("advapi32.dll", SetLastError = true)]
    static extern bool OpenProcessToken(IntPtr process, uint access, out IntPtr token);

    [DllImport("advapi32.dll", SetLastError = true)]
    static extern bool GetTokenInformation(IntPtr token, int infoClass, IntPtr info, int length, out int returned);

    [DllImport("kernel32.dll", SetLastError = true)]
    static extern bool CloseHandle(IntPtr handle);
}
