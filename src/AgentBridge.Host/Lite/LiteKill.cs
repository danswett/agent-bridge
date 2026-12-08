using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using AgentBridge.Host.Core.AgentMessaging;
using AgentBridge.Transport;

namespace AgentBridge.Host.Lite;

// The fleet kill switch for own-agents messaging (L6, #1354). Only ever turns the mode OFF: the
// mode is on when config.json's agentMessaging.remote reads own-account (also when the key is absent,
// unless a kill was ever seen here), and every path here writes "off" there or does nothing. Turning
// it on again is a person running `config set` at the machine, so a peer, a message or an agent can never switch it on.
//
// The epoch (Unix seconds of the latest kill) is kept in its own host-written file, never settable
// by `config set`, and read afresh each time like the config, so `agents lite kill` run in another
// process takes effect in a running host with no restart. It rides unsigned on lite sends and acks
// on purpose: a higher one can only turn the mode off.
public sealed class LiteKill : ILiteMode
{
    public const string Op = "agent.lite.kill";
    public const string FileName = "lite-kill-epoch.json";
    const long MaxSkewSeconds = 86400;

    readonly string folder;
    readonly Action<string> log;
    readonly TimeProvider time;
    readonly ConcurrentDictionary<CancellationTokenSource, byte> inFlight = new();
    readonly SemaphoreSlim pushGate = new(1, 1);
    readonly Dictionary<string, (long Epoch, long Generation)> told = new(StringComparer.Ordinal);
    volatile bool off;
    volatile bool latched;
    // A kill whose "off" the setting did not take, kept in the epoch file so a restart cannot undo it.
    volatile bool held;
    // Received kills are not forwarded; successful local pushes are remembered per peer instead.
    long pushed;
    long pushGeneration;
    long seen;

    public LiteKill(string folder, Action<string>? log = null, TimeProvider? time = null)
    {
        this.folder = folder;
        this.log = log ?? (_ => { });
        this.time = time ?? TimeProvider.System;
        // The epoch already on disk is the baseline; only a higher one later is a new kill.
        ReadEpoch(baseline: true);
        if (held) { TurnOff("a kill that had not set agentMessaging.remote off before the restart"); }
    }

    // Reading the record each time lets an unreadable one latch the mode off, and a kill made by
    // another process (`agents lite kill`) cancel the sends in flight here. Once any kill is recorded,
    // the default (an absent key) does not count: unsetting the "off" a kill wrote keeps the mode off. Neither does agentMessaging.scope:
    // only an explicit remote "own-account" turns it back on (docs/design/beta-messaging.md section 3).
    public bool On => CaptureMode()(HostSettings.CurrentAgentMessaging(folder));

    internal Func<AgentMessagingSettings, bool> CaptureMode()
    {
        var checkpoint = ReadEpoch(out var open);
        var inhibited = open < checkpoint || off || latched || held;
        return settings => ReadEpoch(out var live) == checkpoint && live == checkpoint && !inhibited && !off && !latched && !held
            && settings.RemoteEnabled && (settings.RemoteKeyOn || checkpoint == 0);
    }

    // The same answer for a one-shot reader (a command at the machine, a post-check) that has none of a running host's state, and no side
    // effect: a kill record that is there but unreadable, not a file, or held means off; once a kill is recorded only an explicit
    // remote own-account counts, never the default or a scope; no record at all is the default. Anything unclear is off. Quality's P2 on #4316.
    public static bool IsOn(string folder) => IsOn(folder, HostSettings.CurrentAgentMessaging(folder));

    // The same, for settings the caller already holds (a file about to be saved, or one read once for several answers).
    public static bool IsOn(string folder, AgentMessagingSettings settings)
    {
        if (!settings.RemoteEnabled) { return false; }
        var path = Path.Combine(folder, FileName);
        try
        {
            if (!Path.Exists(path)) { return true; }
            if (!File.Exists(path)) { return false; }
            using var doc = JsonDocument.Parse(File.ReadAllText(path));
            if (!TryParse(doc.RootElement, out var epoch, out var kept) || kept) { return false; }
            return settings.RemoteKeyOn || epoch == 0;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException) { return false; }
    }

    public long KillEpoch => ReadEpoch();

    // The epoch the record on disk holds, with no side effect; 0 when there is none or it is unreadable. The running host
    // reads and pushes only this, so a kill whose epoch is not here reaches no other machine.
    public static long RecordedEpoch(string folder)
    {
        try
        {
            var path = Path.Combine(folder, FileName);
            if (!File.Exists(path)) { return 0; }
            using var doc = JsonDocument.Parse(File.ReadAllText(path));
            return TryParse(doc.RootElement, out var epoch, out _) ? epoch : 0;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException) { return 0; }
    }

    public void TurnOff(string why)
    {
        // Latched first so a send starting now is refused, then released if the setting took:
        // the setting alone says whether the mode is on, so a person turning it on needs no restart.
        off = true;
        // Callers waiting on a send stop now; they fall back to Home Assistant.
        CancelFlights();
        var error = new StringWriter();
        var failed = ConfigCommands.Run(["config", "set", "agentMessaging.remote", "off"], folder, TextWriter.Null, error) != 0;
        off = failed;
        if (failed)
        {
            log($"lite: could not write agentMessaging.remote=off ({error.ToString().Trim()}); held off, also across a restart");
        }
        if (failed != held)
        {
            try { Locked(() => { if (ReadEpoch() is > 0 and var epoch) { WriteEpoch(epoch, failed); } return 0; }); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { log($"lite: could not save the held kill ({e.GetType().Name})"); }
        }
        log($"lite: own-agents messaging turned off ({why})");
    }

    void CancelFlights()
    {
        foreach (var flight in inFlight.Keys) { try { flight.Cancel(); } catch (ObjectDisposedException) { } }
    }

    // Monotonic: an equal or lower epoch does nothing.
    public void RaiseEpoch(long epoch) => TryRaise(epoch);

    bool TryRaise(long epoch)
    {
        // An epoch far ahead of the clock would block every later kill, so it is not believed.
        if (epoch > time.GetUtcNow().ToUnixTimeSeconds() + MaxSkewSeconds)
        {
            log($"lite: ignored kill epoch {epoch}, which is too far ahead");
            return false;
        }
        var raised = Locked(() =>
        {
            if (epoch <= ReadEpoch()) { return false; }
            off = true;
            TryWrite(epoch);
            return true;
        });
        if (raised) { TurnOff($"kill epoch {epoch}"); }
        return raised;
    }

    // `agents lite kill`: a new epoch, always above the last, and the mode off at once.
    public long Kill()
    {
        var epoch = Locked(() =>
        {
            var next = Math.Max(time.GetUtcNow().ToUnixTimeSeconds(), ReadEpoch() + 1);
            off = true;
            TryWrite(next);
            return next;
        });
        TurnOff($"killed at this machine, epoch {epoch}");
        return epoch;
    }

    // What a lite send or ack carried (killEpoch). Believed only on a channel LiteChannel.Untrusted admits, as sends are.
    public bool Observe(LiteChannel from, long epoch)
    {
        if (epoch <= KillEpoch) { return false; }
        if (from.Untrusted is { } why)
        {
            log($"lite: ignored a kill epoch from {Short(from.PeerId)} ({why})");
            return false;
        }
        return TryRaise(epoch);
    }

    // The send runs under a token the kill cancels. A send cut short that way may already have
    // been typed on the other side, so it is Unconfirmed, never a silent drop.
    public async Task<LiteOutcome> GuardAsync(string request, Func<CancellationToken, Task<LiteOutcome>> send, CancellationToken ct)
    {
        using var flight = CancellationTokenSource.CreateLinkedTokenSource(ct);
        using var watch = new CancellationTokenSource();
        inFlight[flight] = 0;
        try
        {
            if (!On) { return new LiteOutcome(LiteKind.Off, "off", request); }
            // Arm the first tick before sending, not in a queued thread-pool work item.
            _ = WatchAsync(watch.Token);
            return await send(flight.Token);
        }
        catch (OperationCanceledException) when (flight.IsCancellationRequested && !ct.IsCancellationRequested)
        {
            return new LiteOutcome(LiteKind.Unconfirmed, "killed", request);
        }
        finally { watch.Cancel(); inFlight.TryRemove(flight, out _); }
    }

    async Task WatchAsync(CancellationToken token)
    {
        try
        {
            using var tick = new PeriodicTimer(TimeSpan.FromSeconds(1), time);
            while (await tick.WaitForNextTickAsync(token).ConfigureAwait(false)) { if (!On) { CancelFlights(); } }
        }
        catch (Exception e) when (e is OperationCanceledException or ObjectDisposedException) { }
    }

    // agent.lite.kill, through SessionService after the trusted-peer role check: only a present same-account host
    // (no pin), and only to turn the mode off.
    public object HandleKill(LiteChannel from, JsonElement data)
    {
        if (from.Untrusted is { } why)
        {
            log($"lite: ignored {Op} from {Short(from.PeerId)} ({why})");
            return new { applied = false };
        }
        if (data.ValueKind != JsonValueKind.Object || !data.TryGetProperty("epoch", out var e) || e.ValueKind != JsonValueKind.Number || !e.TryGetInt64(out var epoch))
        {
            throw new ArgumentException($"{Op} needs a numeric epoch");
        }
        var applied = TryRaise(epoch);
        // The sender told the other hosts itself, so this one does not push it on.
        if (applied) { Interlocked.Exchange(ref pushed, Math.Max(Interlocked.Read(ref pushed), epoch)); }
        return new { applied, epoch = KillEpoch };
    }

    // Tells every present host of the account the latest epoch (the hub checks each static key), when it is newer than that
    // host's last acknowledgement. Called on a short tick, which is also how a kill made by the command in another
    // process reaches the other machines.
    public Task PushAsync(RelayClient relay, ChannelHub hub, CancellationToken ct = default) =>
        PushAsync(relay.Snapshot.Presence.Where(p => p.Kind == UsagePeers.HostKind && p.Id != relay.DeviceId).Select(p => p.Id).ToArray(), async (peer, epoch, token) =>
        {
            SecureChannel? ch = null;
            try
            {
                ch = await hub.OpenAsync(peer, TimeSpan.FromSeconds(10));
                if (LiteChannel.Of(ch).Untrusted is { } why) { log($"lite: did not tell {Short(peer)} of the kill ({why})"); return false; }
                // A refusal without an epoch proves no kill; retry after the peer's presence/trust view recovers.
                var answer = await ch.RequestAsync(Op, new { epoch }, TimeSpan.FromSeconds(10), token);
                if (answer.TryGetProperty("ok", out var ok) && ok.ValueKind == JsonValueKind.True && answer.TryGetProperty("result", out var result)
                    && result.ValueKind == JsonValueKind.Object && result.TryGetProperty("applied", out var judged) && judged.ValueKind is JsonValueKind.True or JsonValueKind.False
                    && result.TryGetProperty("epoch", out var known) && known.ValueKind == JsonValueKind.Number
                    && known.TryGetInt64(out var at) && at >= epoch) { return true; }
                log($"lite: {Short(peer)} did not take the kill");
                return false;
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
            catch (Exception e) { log($"lite: could not tell {Short(peer)} of the kill ({e.GetType().Name})"); return false; }
            finally { if (ch is not null) { try { await hub.CloseAsync(ch); } catch (Exception) { } } }
        }, ct);

    internal async Task PushAsync(IReadOnlyCollection<string> peers, Func<string, long, CancellationToken, Task<bool>> tell, CancellationToken ct = default)
    {
        await pushGate.WaitAsync(ct);
        try
        {
            var present = peers.ToHashSet(StringComparer.Ordinal);
            foreach (var peer in told.Keys.Where(peer => !present.Contains(peer)).ToArray()) { told.Remove(peer); }
            var epoch = ReadEpoch();
            if (epoch == 0 || epoch <= Interlocked.Read(ref pushed)) { return; }
            var generation = Interlocked.Read(ref pushGeneration);
            foreach (var peer in present)
            {
                ct.ThrowIfCancellationRequested();
                if (told.TryGetValue(peer, out var previous) && previous.Generation == generation && previous.Epoch >= epoch) { continue; }
                // A reset during the await must not count this acknowledgement toward the next push round.
                if (await tell(peer, epoch, ct)) { told[peer] = (epoch, generation); }
            }
        }
        finally { pushGate.Release(); }
    }

    public void ForgetPushed()
    {
        Interlocked.Exchange(ref pushed, 0);
        Interlocked.Increment(ref pushGeneration);
    }

    // The one reading of a kill record, shared by the host and the one-shot reader: an object with a positive whole epoch; zero, negative or anything else is malformed.
    static bool TryParse(JsonElement root, out long epoch, out bool held)
    {
        epoch = 0;
        held = root.ValueKind == JsonValueKind.Object && root.TryGetProperty("held", out var h) && h.ValueKind == JsonValueKind.True;
        return root.ValueKind == JsonValueKind.Object && root.TryGetProperty("epoch", out var e) && e.ValueKind == JsonValueKind.Number && e.TryGetInt64(out epoch) && epoch > 0;
    }

    long ReadEpoch(bool baseline = false) => ReadEpoch(out _, baseline);
    long ReadEpoch(out long open, bool baseline = false)
    {
        long n;
        open = 0; // The epoch of this read's own record if readable and not held; below the result means not to be trusted as open.
        try
        {
            var path = Path.Combine(folder, FileName);
            if (!File.Exists(path))
            {
                // Missing is normal only before any kill; after one it means the record was lost. A path that is
                // there but not a file is a kill whose record could not be written, so the default stays off.
                if (Interlocked.Read(ref seen) > 0 || Path.Exists(path)) { Unreadable("missing"); }
                return Interlocked.Read(ref seen);
            }
            using var doc = JsonDocument.Parse(File.ReadAllText(path));
            if (!TryParse(doc.RootElement, out n, out var kept))
            {
                Unreadable("malformed");
                return Interlocked.Read(ref seen);
            }
            held = kept;
            open = kept ? 0 : n;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException)
        {
            Unreadable("unreadable");
            return Interlocked.Read(ref seen);
        }
        var raised = Raise(n);
        if (raised && !baseline)
        {
            // Another process killed: stop the sends in flight here too. Its own write turns the
            // setting off, so nothing is latched and a person can turn the mode on without a restart.
            CancelFlights();
            log($"lite: kill epoch {n} seen from another process; own-agents messaging is off");
        }
        return Math.Max(n, Interlocked.Read(ref seen));
    }

    // An unreadable record must not let an old kill replay: keep the highest seen and stay off.
    void Unreadable(string what)
    {
        if (latched) { return; }
        latched = true;
        log($"lite: kill epoch file {what}; off until a new kill writes it");
    }

    bool Raise(long n)
    {
        long cur;
        while ((cur = Interlocked.Read(ref seen)) < n)
        {
            if (Interlocked.CompareExchange(ref seen, n, cur) == cur) { return true; }
        }
        return false;
    }

    // One writer at a time across the host and `agents lite kill` processes, so a lower epoch
    // can never overwrite a higher one. A kill still applies if the lock times out.
    T Locked<T>(Func<T> body)
    {
        lock (inFlight)
        {
            var full = Path.GetFullPath(folder).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            if (OperatingSystem.IsWindows()) { full = full.ToUpperInvariant(); }
            using var mutex = new Mutex(false, "AgentBridgeLiteKill-" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(full)))[..16]);
            var held = false;
            try { held = mutex.WaitOne(TimeSpan.FromSeconds(5)); } catch (AbandonedMutexException) { held = true; }
            try { return body(); }
            finally { if (held) { mutex.ReleaseMutex(); } }
        }
    }

    // The mode is already latched off, so a failed write cannot leave a kill unapplied. Held until
    // the setting is off, so a stop in between cannot let a restart undo it.
    void TryWrite(long epoch)
    {
        Raise(epoch);
        try
        {
            WriteEpoch(epoch, hold: true);
            latched = false;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            latched = true;
            log($"lite: could not save kill epoch {epoch} ({e.GetType().Name}); off until restart");
        }
    }

    void WriteEpoch(long epoch, bool hold)
    {
        Directory.CreateDirectory(folder);
        var path = Path.Combine(folder, FileName);
        var temp = $"{path}.{Environment.ProcessId}.tmp";
        File.WriteAllText(temp, hold ? JsonSerializer.Serialize(new { epoch, held = true }) : JsonSerializer.Serialize(new { epoch }));
        File.Move(temp, path, overwrite: true);
        held = hold;
    }

    static string Short(string id) => id[..Math.Min(8, id.Length)];
}
