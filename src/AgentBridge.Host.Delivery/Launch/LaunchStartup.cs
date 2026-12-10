using System.ComponentModel;
using System.Text.Json;
using AgentBridge.Host.Delivery.Staging;

namespace AgentBridge.Host.Delivery.Launch;

internal enum StartupProof { Unverified, NoProcess, NaturalExit, Aborted, Exited, Refused }
internal sealed record StartupOwnership(Started? Identity, StartupProof Proof = StartupProof.Unverified, bool AbortAsked = false, bool AbortConfirmed = false);
internal interface IStartupTree : IDisposable
{
    Started Identity { get; }
    uint ActiveProcesses();
    void Terminate();
    void ExitVerified();
    Task<bool> WaitForExitAsync(TimeSpan timeout);
}

// Separate from discovery provenance and receipt retention. Unverified always means keep the
// live reservation; only an explicit creation refusal can establish NoProcess.
internal sealed class LaunchStartup
{
    readonly string path;
    readonly Func<Started, IStartupTree?> open;
    readonly Action<string> log;
    readonly Lock gate = new();
    readonly SemaphoreSlim effects = new(1, 1);
    Dictionary<Guid, StartupOwnership> rows = [];
    bool unavailable;
    sealed record FileState(int Version, Dictionary<Guid, StartupOwnership> Rows);
    public LaunchStartup(string path, Func<Started, IStartupTree?> open, Action<string> log)
    {
        (this.path, this.open, this.log) = (path, open, log);
        try
        {
            using var stream = File.OpenRead(path);
            if (stream.Length > 4 * 1024 * 1024) { throw new InvalidDataException(); }
            var file = JsonSerializer.Deserialize<FileState>(stream);
            if (file is not { Version: 1, Rows: not null } || file.Rows.Count > 4096 ||
                file.Rows.Any(r => r.Key == Guid.Empty || !Valid(r.Value))) { throw new InvalidDataException(); }
            rows = file.Rows;
        }
        catch (Exception e) when (e is FileNotFoundException or DirectoryNotFoundException) { }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException or InvalidDataException)
        { unavailable = true; log("startup ownership is unreadable; new launches are refused and unresolved trees remain held"); }
    }
    static bool Valid(StartupOwnership? row) => row is not null && row.Proof is >= StartupProof.Unverified and <= StartupProof.Exited && (!row.AbortConfirmed || row.AbortAsked)
        && (row.Identity is { ProcessId: > 0, StartedAt: var at, Tree: { } tree } && at != default
            && tree.StartsWith("AgentBridge.Startup.", StringComparison.Ordinal) && Guid.TryParseExact(tree[20..], "N", out _)
            ? row.Proof != StartupProof.NoProcess : row.Identity is null && row.Proof is StartupProof.Unverified or StartupProof.NoProcess && !row.AbortAsked);
    internal Action<Started?> Begin(Guid request)
    {
        lock (gate)
        {
            if (unavailable || request == Guid.Empty || rows.ContainsKey(request)) { throw new InvalidOperationException("startup ownership is unavailable or the request is already used"); }
            Save(request, new(null));
        }
        return identity =>
        {
            lock (gate)
            {
                if (rows[request] != new StartupOwnership(null)) { throw new InvalidOperationException("startup identity is already captured"); }
                Save(request, new(identity, identity is null ? StartupProof.NoProcess : StartupProof.Unverified));
            }
        };
    }
    internal StartupOwnership? Read(Guid request) { lock (gate) { return unavailable ? null : rows.GetValueOrDefault(request); } }
    internal static void VerifyRoot(Started identity, bool absent, DateTimeOffset? started, bool member)
    {
        if (!absent && (started != identity.StartedAt || !member)) { throw new IOException("startup root is unavailable or reused"); }
    }
    internal void ReleaseVerified(Guid request)
    {
        lock (gate)
        {
            if (Read(request)?.Proof is not (StartupProof.NoProcess or StartupProof.NaturalExit or StartupProof.Aborted or StartupProof.Exited))
            { throw new InvalidOperationException("unverified startup ownership must remain held"); }
            Save(request, null);
        }
    }
    internal async Task<Started> StartAsync(Guid request, IAgentStarter starter, StartSpec spec, Action<Started> register, SemaphoreSlim? creation = null)
    {
        var client = await starter.StartAsync(spec with { CaptureStartup = Begin(request) }, register, creation);
        if (Read(request)?.Identity is null) { throw new IOException("startup abort-unverified: the starter returned without durable ownership"); }
        return client;
    }
    internal async Task<StartupProof> CheckAsync(Guid request, bool abort, Func<(bool? Question, bool? Turn)> activity)
    {
        await effects.WaitAsync();
        try
        {
            var row = Read(request);
            if (row is { Proof: StartupProof.NoProcess or StartupProof.NaturalExit or StartupProof.Aborted or StartupProof.Exited }) { return row.Proof; }
            if (row?.Identity is not { } identity) { log("startup abort-unverified: no durable identity"); return StartupProof.Unverified; }
            using var tree = open(identity);
            if (tree is null || tree.Identity != identity) { log("startup abort-unverified: exact tree ownership is unavailable or reused"); return StartupProof.Unverified; }
            var proof = row.AbortConfirmed ? StartupProof.Aborted : row.AbortAsked ? StartupProof.Exited : StartupProof.NaturalExit;
            if (tree.ActiveProcesses() != 0)
            {
                if (!abort) { return StartupProof.Unverified; }
                if (activity() != (false, false)) { log("startup abort refused: a question, prior turn or activity uncertainty remains"); return StartupProof.Refused; }
                lock (gate) { Save(request, row with { AbortAsked = true }); }
                if (activity() != (false, false))
                { lock (gate) { Save(request, row); } log("startup abort refused: activity changed before dispatch"); return StartupProof.Refused; }
                tree.Terminate();
                lock (gate) { Save(request, row = row with { AbortAsked = true, AbortConfirmed = true }); }
                if (!await tree.WaitForExitAsync(TimeSpan.FromSeconds(5)) || tree.ActiveProcesses() != 0)
                { log("startup abort-unverified: descendants have not all exited"); return StartupProof.Unverified; }
                proof = StartupProof.Aborted;
            }
            lock (gate) { Save(request, row with { Proof = proof }); }
            tree.ExitVerified();
            return proof;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or Win32Exception or InvalidOperationException)
        { log($"startup abort-unverified: {e.GetType().Name}"); return StartupProof.Unverified; }
        finally { effects.Release(); }
    }
    void Save(Guid request, StartupOwnership? row)
    {
        if (unavailable || row is not null && !Valid(row)) { throw new InvalidOperationException("invalid or unavailable startup ownership"); }
        var next = new Dictionary<Guid, StartupOwnership>(rows);
        if (row is null) { next.Remove(request); } else { next[request] = row; }
        if (next.Count > 4096) { throw new IOException("startup ownership capacity reached; unresolved trees are kept"); }
        var bytes = JsonSerializer.SerializeToUtf8Bytes(new FileState(1, next));
        var temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            PrivateFolder.Ensure(Path.GetDirectoryName(Path.GetFullPath(path))!, "startup ownership folder", "no agent is resumed");
            using (var stream = PrivateFolder.CreateNew(temp)) { stream.Write(bytes); stream.Flush(true); }
            File.Move(temp, path, overwrite: true);
            rows = next;
        }
        finally { if (File.Exists(temp)) { File.Delete(temp); } }
    }
}
