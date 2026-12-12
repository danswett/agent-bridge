using System.Text.Json;
using System.Text.Json.Serialization;
using AgentBridge.Host.Core.Processes;
using AgentBridge.Local;
using AgentBridge.Protocol;

namespace AgentBridge.App.Core;

public sealed partial class HostManager
{
    sealed record InstallHost(int Pid, DateTimeOffset? Started, string Machine, string? Instance,
        string Profile, string Folder, string? Account, string? ReadOnly)
    {
        [JsonIgnore] public (int Pid, DateTimeOffset? Started) Process => (Pid, Started);
    }
    sealed record InstallOwnership(string Id, string User, string Installation, string ProfileFolder, InstallHost? Host,
        bool Stopped = false, string? PriorStopMarker = null);
    InstallOwnership? stoppingInstall;
    string InstallOwnershipPath => Path.Combine(layout.ProfileFolder, "host.update.json");
    internal Func<int, string?> InstallHostImage { get; init; } =
        pid => NativeHostProcesses.Running().FirstOrDefault(p => p.Pid == pid)?.Image;

    InstallHost InstallSnapshot(HelloResult hello, HostStatus status) => new(status.ProcessId,
        processes.StartedAt(status.ProcessId), hello.Machine.Id, hello.Machine.Instance,
        status.Profile, status.Folder, status.Account?.AccountId, status.ReadOnly ?? hello.Machine.ReadOnly);

    async Task ReadInstallHostAsync(UpdateRecovery recovery)
    {
        try
        {
            LocalChannel opened;
            try { opened = await connect(quit.Token); } catch (IOException e) when (e is not LocalRefusedException) { return; }
            var observed = await ReadStatusOrUnreadableAsync(opened);
            await using var ch = observed.Channel;
            if (observed.Hello.Machine.Id != observed.Status.Machine.Id) { throw new HostBusyException("the installation host identity changed before the update"); }
            recovery.Ownership = ObserveInstallHost(recovery.Ownership, observed.Hello, observed.Status);
        }
        catch (HostNotRunningException) { }
        catch (LocalRefusedException e) { recovery.Refused = true; throw new HostRefusedException(e.Message); }
        catch (HostErrorException e) when (TpmWaiting(e.Message)) { recovery.Refused = true; throw new HostRefusedException(e.Message); }
        catch (Exception e) when (e is IOException or HostErrorException or TimeoutException or HostBusyException)
        {
            recovery.Refused = true;
            // Only the read running out, before anything is held or stopped, may be waited out by an accepted press (#6608).
            throw new HostBusyException("the installation host identity could not be read; nothing was stopped", e) { StatusUnreadable = e is HostBusyException { StatusUnreadable: true } };
        }
    }

    async Task<(LocalChannel Channel, HelloResult Hello, HostStatus Status)> ReadStatusOrUnreadableAsync(LocalChannel opened)
    {
        try { return await ReadUpdateStatusAsync(opened, connect, quit.Token); }
        catch (HostBusyException e) { throw new HostBusyException(e.Message, e.InnerException) { StatusUnreadable = true }; }
    }

    InstallOwnership ReadInstallOwnership()
    {
        using var stream = File.OpenRead(InstallOwnershipPath);
        if (stream.Length > 16384) { throw new InvalidDataException("the installation ownership record is too large"); }
        InstallOwnership owner;
        try { owner = JsonSerializer.Deserialize<InstallOwnership>(stream) ?? throw new JsonException(); }
        catch (JsonException e) { throw new InvalidDataException("the installation ownership record is unreadable", e); }
        if (owner.User != userSid || owner.Installation != Path.GetFullPath(layout.AppFolder)
            || owner.ProfileFolder != Path.GetFullPath(layout.ProfileFolder))
        {
            throw new HostBusyException("the installation ownership record belongs to another account or installation");
        }
        return owner;
    }

    void RequireInstallOwnership(InstallOwnership owner, bool marker = false)
    {
        if (ReadInstallOwnership() != owner || ReadInstallStopMarker() != (marker || owner.Stopped ? owner.Id : owner.PriorStopMarker))
        {
            if (updateRecovery?.Ownership?.Id == owner.Id) { updateRecovery.Refused = true; }
            throw new OperationCanceledException("the installation ownership changed while updating");
        }
    }

    string? ReadInstallStopMarker()
    {
        try { return ReadRecoveryMarker(StopMarker); }
        catch (FileNotFoundException) { return null; }
        catch (DirectoryNotFoundException) { return null; }
    }

    void WriteInstallOwnership(InstallOwnership owner)
    {
        var temp = InstallOwnershipPath + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            using (var stream = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                JsonSerializer.Serialize(stream, owner);
                stream.Flush(flushToDisk: true);
            }
            File.Move(temp, InstallOwnershipPath, overwrite: true);
        }
        finally { File.Delete(temp); }
    }

    void ClearInstallOwnership(string? marker = null)
    {
        if (!File.Exists(InstallOwnershipPath)) { return; }
        var owner = ReadInstallOwnership();
        if (marker is not null && owner.Id != marker) { throw new OperationCanceledException(StoppedWhileStarting); }
        File.Delete(InstallOwnershipPath);
    }

    void AbandonInstallOwnership(string id)
    {
        try { WithStopMarkerLock(() => ClearInstallOwnership(id)); }
        catch (Exception e) when (e is not (OutOfMemoryException or StackOverflowException))
        {
            Log($"update: installation ownership cleanup failed: {e.Message}");
        }
    }

    InstallOwnership ObserveInstallHost(InstallOwnership owner, HelloResult hello, HostStatus status)
    {
        var next = InstallSnapshot(hello, status);
        var previous = owner.Host;
        if (previous is not null && (next.Machine != previous.Machine || status.Machine.Id != previous.Machine
            || next.Profile != previous.Profile || next.Folder != previous.Folder
            || next.Account != previous.Account || next.ReadOnly != previous.ReadOnly))
        {
            throw new HostBusyException("the replacement host does not match the installation transaction's identity or authority");
        }
        if (next == previous) { return owner; }
        if (previous is not null && (next.Started is null || InstallHostImage(next.Pid) is not { } image
            || !string.Equals(Path.GetFullPath(image), Path.GetFullPath(layout.HostExe), StringComparison.OrdinalIgnoreCase)
            || processes.StartedAt(next.Pid) != next.Started))
        {
            throw new HostBusyException("the replacement host's installation and process generation could not be confirmed");
        }
        var changed = owner with { Host = next };
        WithStopMarkerLock(() => { RequireInstallOwnership(owner); WriteInstallOwnership(changed); });
        return changed;
    }

    async Task<bool> ReconcileInstallHostAsync(UpdateRecovery recovery, DateTimeOffset deadline, CancellationToken ct, bool abandon)
    {
        ct.ThrowIfCancellationRequested();
        if (recovery.Ownership is not { Host: { } own } owner) { return false; }
        var package = PackageHosts();
        if (package.Count == 0 || package.Contains(own.Pid) && processes.StartedAt(own.Pid) == own.Started) { return false; }
        InstallOwnership observed;
        try
        {
            var status = await ReadUpdateStatusAsync(await connect(ct), connect, ct);
            await using var ch = status.Channel;
            observed = ObserveInstallHost(owner, status.Hello, status.Status);
        }
        catch (LocalRefusedException e) { recovery.Refused = true; throw new HostRefusedException(e.Message); }
        catch (HostBusyException) { recovery.Refused = true; throw; }
        catch (HostNotRunningException) { return false; }
        if (observed == owner) { return false; }
        if (Time.GetUtcNow() >= deadline) { throw new HostBusyException("the installation host kept restarting during the update"); }
        recovery.Ownership = observed;
        Log("update: reconciled the same installation host after its process changed");
        if (recovery.Stopped is not null)
        {
            await StopAsync(abandon ? null : deadline - Time.GetUtcNow(), ct, ct, observed.Host?.Process, recovery);
        }
        return true;
    }
}
