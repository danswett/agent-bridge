using System.Text.Json;
using System.Text.Json.Serialization;
using AgentBridge.Host.Core.Processes;
using AgentBridge.Local;
using AgentBridge.Protocol;
using AgentBridge.Transport;

namespace AgentBridge.App.Core;

public sealed partial class HostManager
{
    sealed record InstallHost(int Pid, DateTimeOffset? Started, string Machine, string? Instance,
        string Profile, string Folder, string? Account, string? ReadOnly)
    {
        [JsonIgnore] public (int Pid, DateTimeOffset? Started) Process => (Pid, Started);
    }
    sealed record InstallOwnership(string Id, string User, string Installation, string ProfileFolder, InstallHost? Host,
        bool Stopped = false, string? PriorStopMarker = null, string? Participants = null, string? Apps = null);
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

    // For the update's look at the package (PackageProcesses): hosts proved over their own profile's
    // user-checked pipe, this profile's and other profiles' signed in to the same account (#6497).
    public IReadOnlyDictionary<int, PackageProcesses.Participant> Participants { get; private set; } = new Dictionary<int, PackageProcesses.Participant>();

    public async Task ProveParticipantsAsync(CancellationToken ct = default)
    {
        var proven = new Dictionary<int, PackageProcesses.Participant>();
        var package = PackageHosts();
        if (await ProvedStatusAsync(connect, ct) is { } own)
        {
            Add(own, layout.Profile);
            foreach (var folder in OtherProfiles())
            {
                if (await ProvedStatusAsync(token => ConnectTo(folder, token), ct) is { } other
                    && other.Account?.AccountId == own.Account?.AccountId) { Add(other, Path.GetFileName(folder)); }
            }
        }
        Participants = proven;
        void Add(HostStatus status, string profile)
        {
            if (package.Contains(status.ProcessId) && processes.StartedAt(status.ProcessId) is { } at) { proven[status.ProcessId] = new(at, profile); }
        }
    }

    async Task<HostStatus?> ProvedStatusAsync(Func<CancellationToken, Task<LocalChannel>> open, CancellationToken ct)
    {
        try
        {
            var read = await ReadUpdateStatusAsync(await open(ct), open, ct);
            await read.Channel.DisposeAsync();
            return read.Status;
        }
        catch (Exception e) when (e is IOException or TimeoutException or HostErrorException or HostBusyException
            or OperationCanceledException && !ct.IsCancellationRequested) { return null; }
    }

    // Right before the hand-over: the same-account profiles whose hosts the update ends with this one's.
    void RecordParticipants(UpdateRecovery recovery, InstallOwnership owner)
    {
        RequireInstallOwnership(owner, marker: true);
        string? apps;
        lock (recovery.Left) { apps = recovery.Apps; }
        if (recovery.Participants == owner.Participants && apps == owner.Apps) { return; }
        recovery.Ownership = owner with { Participants = recovery.Participants, Apps = apps };
        WriteInstallOwnership(recovery.Ownership);
    }

    string? ReadParticipants() => File.Exists(InstallOwnershipPath) ? ReadInstallOwnership().Participants : null;
    string? ReadApps() => File.Exists(InstallOwnershipPath) ? ReadInstallOwnership().Apps : null;

    // Other same-account profiles' apps (#7004): asked to quit before the hand-over, started again after.
    public IProfileApps? ProfileApps { get; init; }

    // The bound of one participant's stop call, as this profile's (StopHostAsync).
    static readonly TimeSpan ParticipantStopCall = HostStopRequest.ReplacementCall;

    // Just before the hand-over each participant's host leaves through its own planned stop, which
    // waits for its deliveries and typing and prepares its hook intake, as this profile's does: a
    // probe hold alone let Update.exe end it mid-delivery (#6975 review). Recorded first, so an
    // app that ends before the hand-over leaves it to the next start. Only the generation held is
    // stopped, and only its confirmed exit lets the update go on: one that refuses (a delivery
    // outlasting its fence), cannot be reached or does not go keeps the update back, and those
    // asked are started again. Whether any was asked to stop or found gone.
    async Task<bool> StopParticipantsAsync(UpdateRecovery recovery, bool abandonUsageProbes, CancellationToken ct)
    {
        var any = false;
        // Apps next (#7004): Update.exe ends every app of the installation, so each one open now must
        // be a same-account participant's, and is asked to quit, recorded before it is asked so it is
        // started again whatever follows. Any other, one that will not close, or one opened again
        // during the update keeps the update back.
        if (ProfileApps is { } profileApps)
        {
            var proven = Participants.Values.Select(p => p.Profile).ToHashSet(StringComparer.OrdinalIgnoreCase);
            foreach (var open in profileApps.Open())
            {
                if (open is not { } name || !recovery.Joined.ContainsKey(name) && !proven.Contains(name)
                    || string.Equals(name, layout.Profile, StringComparison.OrdinalIgnoreCase))
                {
                    throw new HostBusyException($"{(open is null ? "an app" : $"profile {open}'s app")} that this update cannot ask to close is open from this installation, so nothing was installed");
                }
                if (recovery.AppsQuit.Contains(name)) { throw new HostBusyException($"profile {name}'s app opened again during the update, so nothing was installed"); }
                lock (recovery.Left) { recovery.AppsQuit.Add(name); }
                if (recovery.Ownership is { } recording) { WithStopMarkerLock(() => RecordParticipants(recovery, recording)); }
                var folder = recovery.Joined.TryGetValue(name, out var joined) ? joined.Folder : Path.Combine(layout.DataRoot, name);
                if (await profileApps.QuitForUpdateAsync(name, folder, ct) is { } why)
                {
                    throw new HostBusyException($"profile {name}'s app was not closed for the update because {why}, so nothing was installed");
                }
                any = true;
            }
        }
        // By generation: a participant's replacement held since gets its own fenced stop.
        var pending = recovery.Joined.Where(j => !(recovery.Left.TryGetValue(j.Key, out var asked) && asked == j.Value)).ToArray();
        if (pending.Length == 0) { return any; }
        if (recovery.Ownership is { } owner) { WithStopMarkerLock(() => RecordParticipants(recovery, owner)); }
        foreach (var (name, held) in pending)
        {
            var who = $"profile {name}'s host (pid {held.Pid})";
            bool Running() => processes.IsRunning(held.Pid) && processes.StartedAt(held.Pid) == held.Started;
            LocalChannel opened;
            try { opened = await ConnectTo(held.Folder, ct); }
            catch (LocalRefusedException e) { throw new HostRefusedException(e.Message); }
            catch (Exception e) when (e is IOException or TimeoutException)
            {
                if (Running()) { throw new HostBusyException($"{who} could not be reached to stop it and is still running, so nothing was installed", e); }
                // Gone already: settled for the transaction, and the package is looked at again for a replacement.
                lock (recovery.Left) { recovery.Left[name] = held; }
                any = true;
                continue;
            }
            var status = await ReadUpdateStatusAsync(opened, token => ConnectTo(held.Folder, token), ct);
            await using var ch = status.Channel;
            if (status.Status.ProcessId != held.Pid || processes.StartedAt(held.Pid) != held.Started || status.Status.Account?.AccountId != recovery.Ownership.Host?.Account)
            {
                throw new HostBusyException($"{who} is not the host held for the update, so nothing was installed");
            }
            // Before the ask: a stop the host may have accepted is waited out and restored.
            lock (recovery.Left) { recovery.Left[name] = held; }
            any = true;
            // A person's Update lets its turns finish, bounded as this profile's own stop (#8888).
            var turnWait = HostStopRequest.TurnWaitFor(recovery.TurnWait);
            try { await ch.CallAsync(HostOps.Stop, new HostStopRequest(abandonUsageProbes, PlannedReplacement: true, turnWait, recovery.OverTurns), timeout: ParticipantStopCall + (turnWait ?? TimeSpan.Zero), ct: ct); }
            catch (HostErrorException e)
            {
                lock (recovery.Left) { recovery.Left.Remove(name); }
                throw new HostRefusedException(e.Message, e.InTurn);
            }
            catch (Exception e) when (e is IOException or TimeoutException) { }
            var deadline = Time.GetUtcNow() + StopTimeout;
            while (Running() && Time.GetUtcNow() < deadline) { await Task.Delay(Poll, ct); }
            if (Running()) { throw new HostBusyException($"{who} did not exit after stopping; it was not forcibly ended because a delivery may still be active, so nothing was installed"); }
        }
        return any;
    }

    // After an update that did not go ahead, once: each participant asked to stop is waited for (a
    // stop it accepted may still be under way) and started again, unless stopped since.
    Task RestoreLeftAsync(UpdateRecovery recovery)
    {
        lock (recovery.Left)
        {
            return recovery.Restoring ??= Task.Run(async () =>
            {
                KeyValuePair<string, (string Folder, int Pid, DateTimeOffset? Started)>[] left;
                string? apps;
                lock (recovery.Left) { (left, apps) = ([.. recovery.Left], recovery.Apps); }
                RestoreApps(apps);
                if (left.Length == 0) { return; }
                // Its accepted stop may wait out its delivery fence, then its launcher's logon task ends
                // too: a task Run while that instance runs is ignored (IgnoreNew), as RunTaskAsync knows.
                bool Departing(KeyValuePair<string, (string Folder, int Pid, DateTimeOffset? Started)> p) =>
                    processes.IsRunning(p.Value.Pid) && processes.StartedAt(p.Value.Pid) == p.Value.Started
                    || Looks(() => tasks.Exists(LogonTaskXml.TaskName(p.Key, userSid)) && tasks.IsRunning(LogonTaskXml.TaskName(p.Key, userSid)));
                var deadline = Time.GetUtcNow() + ParticipantStopCall + StopTimeout;
                while (left.Any(Departing) && Time.GetUtcNow() < deadline) { await Task.Delay(Poll); }
                foreach (var p in left.Where(Departing)) { Log($"update: profile {p.Key}'s host had not finished stopping, so it was not started again; its next sign-in or Start brings it back"); }
                await RestoreParticipantsAsync(string.Join(',', left.Where(p => !Departing(p)).Select(p => p.Key)), CancellationToken.None);
            });
        }
    }

    // Each other profile's app quit for the update (#7004), started again unless it runs already.
    void RestoreApps(string? names)
    {
        if (ProfileApps is not { } profileApps) { return; }
        foreach (var name in names?.Split(',') ?? [])
        {
            if (!ProfileFolders.IsValidProfile(name) || string.Equals(name, layout.Profile, StringComparison.OrdinalIgnoreCase)) { continue; }
            try
            {
                if (profileApps.Open().Contains(name, StringComparer.OrdinalIgnoreCase)) { continue; }
                profileApps.Start(name);
                Log($"update: started profile {name}'s app again after the installation's update");
            }
            catch (Exception e) when (e is not (OutOfMemoryException or StackOverflowException))
            {
                Log($"update: profile {name}'s app was not started again: {e.Message}");
            }
        }
    }

    // The next start after the installation's update: each participant's host comes back as at
    // sign-in, unless that profile was stopped since or its pipe answers (or refuses) already.
    async Task RestoreParticipantsAsync(string? names, CancellationToken ct)
    {
        foreach (var name in names?.Split(',') ?? [])
        {
            if (!ProfileFolders.IsValidProfile(name) || string.Equals(name, layout.Profile, StringComparison.OrdinalIgnoreCase)) { continue; }
            var other = layout with { Profile = name };
            try
            {
                try { await (await ConnectTo(other.ProfileFolder, ct)).DisposeAsync(); continue; }
                catch (Exception e) when (e is IOException and not LocalRefusedException or TimeoutException) { }
                using var held = HostLauncherContract.LockStopMarker(other.ProfileFolder, StopMarkerLockWait);
                if (held is null || File.Exists(Path.Combine(other.ProfileFolder, HostLauncherContract.StopMarker))) { continue; }
                var task = LogonTaskXml.TaskName(name, userSid);
                if (tasks.Exists(task)) { tasks.Run(task); }
                else if (!Elevated()) { processes.Start(layout.LauncherExe, other.ServeArguments); }
                Log($"update: started profile {name}'s host again after the installation's update");
            }
            catch (Exception e) when (e is not (OutOfMemoryException or StackOverflowException or OperationCanceledException))
            {
                Log($"update: profile {name}'s host was not started again: {e.Message}");
            }
        }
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
