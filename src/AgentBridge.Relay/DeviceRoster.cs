using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using AgentBridge.Roster;

namespace AgentBridge.Relay;

// An account's signed device roster (docs/protocol/devices.md): an append-only log of entries
// signed by the account's own devices. The relay is an untrusted store (design §3.6): it keeps an
// entry only if it is valid against its own copy, so a stranger cannot fill the log, but a host
// verifies what it is given for itself and never takes the relay's word. Nothing here decides who
// may connect while an account is in "observe" (the start). "enforce" (#1359 R2) is set only by an active person's device on its
// own connection, never moves back, and tags each socket approved, pending or removed (Admission): defense in depth only.
//
// Kept apart from MachineRoster (the last-seen list of offline machines): that one is disposable
// and expires, this one is what an account's trust rests on.
public sealed class DeviceRoster(RelayOptions o, RelayMetrics metrics, ILogger<DeviceRoster> log, IRosterStore? store) : IRecordAdmission
{
    public const string Observe = "observe";
    public const string Enforce = "enforce";
    // Unavailable: the store could not answer for an account latched in enforce. Never Open: enforce does not fail open.
    public enum Admission { Open, Approved, Pending, Removed, Unavailable }
    // Accounts seen in enforce, in memory only: the mode moves one way, so for one of these a store error, a body that does not
    // read, a missing roster or a mode gone back is Unavailable, never Open.
    readonly ConcurrentDictionary<string, bool> latched = new();
    // One append carries a few entries (an add, its confirmation), never a whole history.
    public const int MaxPerAppend = 16;
    // The whole stored log: the library's own entry cap, in canonical form, bounded again by bytes.
    public const int MaxStoredBytes = 224 * 1024;
    public const int MaxRemovalAncestors = 4;
    public const int RemovalReserveBytes = Entry.MaxRemoveBytes + MaxRemovalAncestors * Entry.MaxBytes;
    // The 78 KiB fixed-content budget expands to base64url plus escaped wrapper JSON in storage.
    const int RemovalStoredReserveBytes = RemovalReserveBytes * 4 / 3 + 4 * 1024;
    // The append envelope must carry that same removal and its ancestors together.
    public const int MaxAppendFrameBytes = RemovalStoredReserveBytes;
    public const int MaxOrdinaryStoredBytes = MaxStoredBytes - RemovalStoredReserveBytes;
    const int Retries = 5;

    // Appends waiting on one account's lock, beyond the one running, are refused rather than queued.
    public const int MaxWaiters = 4;

    sealed class Gate { public readonly SemaphoreSlim Lock = new(1, 1); public int Waiting; }

    readonly ConcurrentDictionary<string, Gate> locks = new();
    readonly byte[] nameKey = DeriveKey(o, store);
    readonly long started = o.Roster.Time.GetTimestamp();
    readonly ConcurrentDictionary<(string Account, string Generation, string Hash), TimeSpan> firstAccepted = new();

    public bool Enabled => store is not null;

    static byte[] DeriveKey(RelayOptions o, IRosterStore? store)
    {
        if (store is not null and not MemoryRosterStore && string.IsNullOrEmpty(o.TokenKey))
        {
            // Names from a per-process key could never be found again after a restart.
            throw new InvalidOperationException("Relay:TokenKey is required for a stored device roster");
        }
        var root = string.IsNullOrEmpty(o.TokenKey) ? RandomNumberGenerator.GetBytes(32) : Convert.FromBase64String(o.TokenKey);
        return HMACSHA256.HashData(root, "agent-bridge device roster name v1"u8);
    }

    public static IRosterStore? CreateStore(RosterOptions o) => o.DevicesStore ?? o.Backend.ToLowerInvariant() switch
    {
        "" or "memory" => new MemoryRosterStore(),
        "off" or "none" => null,
        "azure" => new AzureRosterStore(o, o.DevicesContainer),
        var other => throw new InvalidOperationException($"Relay:Roster:Backend {other} is not one of azure, memory, off or empty"),
    };

    string NameOf(string accountId) =>
        "v1/" + Convert.ToHexStringLower(HMACSHA256.HashData(nameKey, Encoding.UTF8.GetBytes(accountId))) + ".json";

    // Reject the superseded split format instead of silently omitting signed ancestry.
    sealed record Stored(int V, string Generation, List<string> Entries, string? Mode = null, List<JsonElement>? Evidence = null);

    public sealed record Snapshot(string Mode, string? Generation, IReadOnlyList<string> Entries);
    public sealed record Result(string Hash, string Verdict, string? Reason);

    public async Task<Snapshot?> GetAsync(string accountId)
    {
        if (store is null) { return null; }
        try
        {
            using var cts = new CancellationTokenSource(o.Roster.StoreTimeout);
            var read = await store.ReadAsync(NameOf(accountId), cts.Token);
            var s = Decode(read);
            if (s?.Evidence is { Count: > 0 }) { throw new InvalidOperationException("split device roster requires migration"); }
            metrics.Roster("devices-get", "ok");
            return new Snapshot(s?.Mode == Enforce ? Enforce : Observe, s?.Generation, s?.Entries ?? []);
        }
        catch (Exception e)
        {
            metrics.Roster("devices-get", "error");
            log.LogWarning(e, "device roster read failed");
            return null;
        }
    }

    static Stored? Decode(StoredRoster? read) =>
        read is null ? null : JsonSerializer.Deserialize<Stored>(read.Body, Json) switch
        {
            { Entries: not null, Generation: not null } s => s,
            _ => throw new InvalidOperationException("stored device roster is malformed"),
        };

    // The reply with the property names docs/protocol/devices.md documents.
    public static object AppendReply(long id, IReadOnlyList<Result> results) => new
    {
        t = "roster-append-result",
        id,
        results = results.Select(r => new { hash = r.Hash, verdict = r.Verdict, reason = r.Reason }).ToList(),
    };

    static readonly JsonSerializerOptions Json = new() { PropertyNameCaseInsensitive = true, PropertyNamingPolicy = JsonNamingPolicy.CamelCase };

    // Offers the entries, in order, to the account's log; null when the store could not be reached
    // (the caller says so, and nothing was kept).
    public async Task<IReadOnlyList<Result>?> AppendAsync(string accountId, IReadOnlyList<string> wrappers)
    {
        if (store is null) { return null; }
        var gate = locks.GetOrAdd(accountId, _ => new Gate());
        if (Interlocked.Increment(ref gate.Waiting) > MaxWaiters + 1)
        {
            Interlocked.Decrement(ref gate.Waiting);
            metrics.Roster("devices-append", "busy");
            return null;
        }
        await gate.Lock.WaitAsync();
        try
        {
            for (var attempt = 0; attempt < Retries; attempt++)
            {
                using var cts = new CancellationTokenSource(o.Roster.StoreTimeout);
                var name = NameOf(accountId);
                StoredRoster? read;
                try { read = await store.ReadAsync(name, cts.Token); }
                catch (Exception e)
                {
                    metrics.Roster("devices-append", "error");
                    log.LogWarning(e, "device roster read failed");
                    return null;
                }
                IReadOnlyList<Result> results;
                Stored? next;
                try { (results, next) = Apply(accountId, Decode(read), wrappers); }
                catch (Exception e)
                {
                    metrics.Roster("devices-append", "corrupt");
                    log.LogError(e, "device roster failed to decode or reconstruct");
                    return null;
                }
                if (next is null)
                {
                    metrics.Roster("devices-append", "none");
                    return results;
                }
                var body = JsonSerializer.SerializeToUtf8Bytes(next, Json);
                if (body.Length > MaxStoredBytes)
                {
                    metrics.Roster("devices-append", "full");
                    return [.. results.Select(r => r.Verdict is "accepted" or "quarantined" ? r with { Verdict = "refused", Reason = Invalid.Cap } : r)];
                }
                try
                {
                    var written = await store.WriteAsync(name, body, read?.ETag, cts.Token);
                    if (written is not null)
                    {
                        Replay(accountId, next);
                        metrics.Roster("devices-append", "ok");
                        return results;
                    }
                }
                catch (Exception e)
                {
                    metrics.Roster("devices-append", "error");
                    log.LogWarning(e, "device roster write failed");
                    return null;
                }
            }
            metrics.Roster("devices-append", "conflict");
            return null;
        }
        finally
        {
            gate.Lock.Release();
            Interlocked.Decrement(ref gate.Waiting);
        }
    }

    // The stored log with the new entries offered to it. next is null when nothing is to be kept.
    (IReadOnlyList<Result> Results, Stored? Next) Apply(string accountId, Stored? stored, IReadOnlyList<string> wrappers)
    {
        if (stored?.Evidence is { Count: > 0 }) { throw new InvalidOperationException("split device roster requires migration"); }
        var results = new List<Result>(wrappers.Count);
        var parsed = new List<(int Index, Entry Entry)>();
        for (var i = 0; i < wrappers.Count; i++)
        {
            try
            {
                var e = Entry.Parse(Encoding.UTF8.GetBytes(wrappers[i]));
                parsed.Add((i, e));
                results.Add(new Result(Codec.Base64Url(e.Hash), "", null));
            }
            catch (RosterFormatException e)
            {
                results.Add(new Result("", "refused", e.Code));
            }
        }
        if (parsed.Count == 0) { return (results, null); }

        // Everything offered is already kept: nothing to verify, so skip the replay.
        if (stored is not null && parsed.Count == wrappers.Count)
        {
            var have = new HashSet<string>(stored.Entries);
            if (parsed.All(p => have.Contains(p.Entry.Canonical())))
            {
                return (parsed.Select(p => new Result(Codec.Base64Url(p.Entry.Hash), "duplicate", null)).ToList(), null);
            }
        }
        var generation = stored?.Generation;
        if (generation is null)
        {
            // The first entry fixes the log: it must be this account's genesis.
            var first = parsed[0].Entry.Body;
            if (first.Op != EntryOp.Genesis || first.Account != accountId)
            {
                return (Refuse(results, parsed, first.Op != EntryOp.Genesis ? Invalid.Genesis : Invalid.Account), null);
            }
            generation = first.Generation;
        }
        var kept = new List<string>(stored?.Entries ?? []);
        var replay = kept.Select(w => Entry.Parse(Encoding.UTF8.GetBytes(w))).ToList();
        var changed = false;
        // Entries set aside over a budget or cap: a later removal in this append may need them as
        // evidence, and then they are kept with it, ahead of it.
        var aside = new List<(List<int> Indices, Entry Entry)>();
        void SetAside(int index, Entry entry)
        {
            var previous = aside.FindIndex(a => a.Entry.Hash.AsSpan().SequenceEqual(entry.Hash));
            if (previous < 0) { aside.Add(([index], entry)); }
            else { aside[previous].Indices.Add(index); }
        }
        foreach (var (index, entry) in parsed)
        {
            if (replay.Any(e => e.Hash.AsSpan().SequenceEqual(entry.Hash)))
            { results[index] = new Result(Codec.Base64Url(entry.Hash), "duplicate", null); continue; }
            // Replay only this entry's unstored ancestors. Other refused branches must not affect
            // its heads, budgets or state, and a refused removal must not revoke anything in memory.
            var missing = entry.Body.Prev.Select(h => Codec.Base64Url(h)).ToHashSet(StringComparer.Ordinal);
            for (var a = aside.Count - 1; a >= 0; a--)
            {
                if (missing.Contains(Codec.Base64Url(aside[a].Entry.Hash)))
                {
                    missing.UnionWith(aside[a].Entry.Body.Prev.Select(h => Codec.Base64Url(h)));
                }
            }
            var evidence = aside.Where(a => missing.Contains(Codec.Base64Url(a.Entry.Hash))).ToList();
            var verifier = new RosterVerifier(accountId, generation, () => o.Roster.Time.GetUtcNow() - DateTimeOffset.UnixEpoch);
            OfferStored(verifier, replay);
            foreach (var a in evidence) { verifier.OfferCandidate(a.Entry); }
            var offered = verifier.Offer(entry)[0];
            var verdict = offered.Verdict.ToString().ToLowerInvariant();
            results[index] = new Result(Codec.Base64Url(offered.Hash), verdict, offered.Reason);
            if (offered.Verdict is Verdict.Accepted or Verdict.Quarantined)
            {
                var removal = entry.Body.Op == EntryOp.Remove;
                string? refusal = removal && (evidence.Count > MaxRemovalAncestors || evidence.Any(a => a.Entry.Size > Entry.MaxBytes))
                    ? "removal-ancestry" : null;
                var additions = evidence.Select(a => a.Entry).Append(entry).ToList();
                var next = new Stored(1, generation, kept.Concat(additions.Select(e => e.Canonical())).ToList(), stored?.Mode);
                if (refusal is null && ((!removal && evidence.Count > 0) ||
                    JsonSerializer.SerializeToUtf8Bytes(next, Json).Length > (removal ? MaxStoredBytes : MaxOrdinaryStoredBytes)))
                {
                    refusal = Invalid.Cap;
                }
                if (refusal is not null)
                {
                    results[index] = results[index] with { Verdict = "refused", Reason = refusal };
                    SetAside(index, entry);
                    continue;
                }
                if (evidence.Count > 0)
                {
                    // Reserve eligibility is relay-local. Persist/replay the signed protocol log
                    // normally, just as old relays and hosts do; byte caps cannot change its state.
                    verifier = new RosterVerifier(accountId, generation, () => o.Roster.Time.GetUtcNow() - DateTimeOffset.UnixEpoch);
                    OfferStored(verifier, replay);
                    offered = verifier.Offer(additions)[^1];
                    results[index] = new Result(Codec.Base64Url(offered.Hash), offered.Verdict.ToString().ToLowerInvariant(), offered.Reason);
                    if (offered.Verdict is not (Verdict.Accepted or Verdict.Quarantined))
                    {
                        SetAside(index, entry);
                        continue;
                    }
                }
                foreach (var (indices, ae) in evidence)
                {
                    foreach (var ai in indices) { results[ai] = new Result(Codec.Base64Url(ae.Hash), "accepted", Invalid.Evidence); }
                    aside.RemoveAll(a => a.Entry.Hash.AsSpan().SequenceEqual(ae.Hash));
                }
                foreach (var (indices, _) in aside.Where(a => a.Entry.Hash.AsSpan().SequenceEqual(entry.Hash)))
                {
                    foreach (var ai in indices) { results[ai] = results[index]; }
                }
                aside.RemoveAll(a => a.Entry.Hash.AsSpan().SequenceEqual(entry.Hash));
                kept = next.Entries;
                replay.AddRange(additions);
                changed = true;
            }
            else if (offered.Verdict == Verdict.Refused && verifier.Graph.Find(entry.Hash) is not null)
            {
                SetAside(index, entry);
            }
        }
        return (results, changed ? new Stored(1, generation, kept, stored?.Mode) : null);
    }

    // Where a device stands. Open: observe, no roster, or an outage for an account not latched. In enforce: Approved when the key is
    // active, Removed when an add of it was revoked, else Pending.
    public async Task<Admission> AdmissionAsync(string accountId, string deviceId) => (await KindedAdmissionAsync(accountId, deviceId)).Admission;

    // As AdmissionAsync, with the signed roster's kind for an approved device (null otherwise), for role seats, which must not
    // trust the kind a device names in its hello.
    internal async Task<(Admission Admission, string? Kind)> KindedAdmissionAsync(string accountId, string deviceId)
    {
        if (store is null) { return (Admission.Open, null); }
        try
        {
            using var cts = new CancellationTokenSource(o.Roster.StoreTimeout);
            if (Decode(await store.ReadAsync(NameOf(accountId), cts.Token)) is not { Mode: Enforce } s)
            {
                return (latched.ContainsKey(accountId) ? Admission.Unavailable : Admission.Open, null);
            }
            latched[accountId] = true;
            var verifier = Replay(accountId, s);
            if (verifier.State.Active.ContainsKey(deviceId)) { return (Admission.Approved, verifier.State.Device(deviceId)?.Kind); }
            for (var i = 0; i < verifier.Graph.Count; i++)
            {
                if (verifier.Graph[i].IsAdd && verifier.Graph[i].DeviceId == deviceId && verifier.State.IsRevoked(i)) { return (Admission.Removed, null); }
            }
            return (Admission.Pending, null);
        }
        catch (Exception e)
        {
            metrics.Roster("devices-admission", "error");
            log.LogWarning(e, "device roster admission read failed");
            return (latched.ContainsKey(accountId) ? Admission.Unavailable : Admission.Open, null);
        }
    }

    // Host devices the enforced roster has removed (an add of kind host, revoked); empty outside enforce, null when unreadable or not enforce once latched.
    internal async Task<IReadOnlySet<string>?> RemovedHostsAsync(string accountId)
    {
        if (store is null) { return new HashSet<string>(); }
        try
        {
            using var cts = new CancellationTokenSource(o.Roster.StoreTimeout);
            if (Decode(await store.ReadAsync(NameOf(accountId), cts.Token)) is not { Mode: Enforce } s) { return latched.ContainsKey(accountId) ? null : new HashSet<string>(); }
            latched[accountId] = true;
            var verifier = Replay(accountId, s);
            return Enumerable.Range(0, verifier.Graph.Count).Where(i => verifier.Graph[i].IsAdd && verifier.State.IsRevoked(i)
                && verifier.Graph[i].Body.Device?.Kind == RosterKinds.Host && verifier.Graph[i].DeviceId is not null)
                .Select(i => verifier.Graph[i].DeviceId!).ToHashSet(StringComparer.Ordinal);
        }
        catch (Exception e)
        {
            log.LogWarning(e, "device roster read for removed hosts failed");
            return null;
        }
    }

    RosterVerifier Replay(string accountId, Stored s)
    {
        if (s.V != 1 || s.Entries.Any(string.IsNullOrEmpty) || s.Evidence is { Count: > 0 }) { throw new InvalidOperationException("stored device roster is malformed"); }
        var entries = s.Entries.Select(w => Entry.Parse(Encoding.UTF8.GetBytes(w))).ToList();
        var verifier = new RosterVerifier(accountId, s.Generation, () => o.Roster.Time.GetElapsedTime(started));
        OfferStored(verifier, entries);
        // Revalidate the store each time; only locally authenticated acceptance times survive replay.
        foreach (var e in entries)
        {
            if (verifier.FirstAccepted(e.Hash) is not { } at) { continue; }
            verifier.AdoptFirstAccepted(e.Hash, firstAccepted.GetOrAdd((accountId, s.Generation, Codec.Base64Url(e.Hash)), at));
        }
        return verifier;
    }

    static void OfferStored(RosterVerifier verifier, List<Entry> entries)
    {
        verifier.Offer(entries);
        if (entries.Any(e => !verifier.Holds(e.Hash)))
        {
            throw new InvalidOperationException("stored device roster does not reconstruct");
        }
    }

    // Phase 1 of order roaming (#759) is grantless: until the account's device roster is enforced,
    // the account's own person sockets (the caller checks the kind) use its sealed records. Once it
    // is enforced, only an approved person device does. A malformed roster admits nobody. An account latched in enforce stays
    // strict, so a missing roster or a mode gone back admits nobody either.
    internal async Task<bool> AdmitOwnerRecordsAsync(string accountId, string deviceId, CancellationToken ct)
    {
        if (store is null) { return false; }
        if (!latched.ContainsKey(accountId))
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(o.Roster.StoreTimeout);
            try
            {
                if (Decode(await store.ReadAsync(NameOf(accountId), timeout.Token)) is not { Mode: Enforce }) { return true; }
                latched[accountId] = true;
            }
            catch (Exception e) when (e is JsonException or InvalidOperationException)
            {
                log.LogWarning("Account record admission refused: invalid-roster");
                return false;
            }
        }
        return await ((IRecordAdmission)this).AdmitAsync(accountId, deviceId, ct);
    }

    async Task<bool> IRecordAdmission.AdmitAsync(string accountId, string deviceId, CancellationToken ct)
    {
        if (store is null) { return false; }
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(o.Roster.StoreTimeout);
        try
        {
            if (Decode(await store.ReadAsync(NameOf(accountId), timeout.Token)) is not { V: 1, Mode: Enforce } s) { return false; }
            var verifier = Replay(accountId, s);
            return verifier.Serving.TryGetValue(deviceId, out var add) && !verifier.SignerKeyCollides(add)
                && verifier.State.Device(deviceId)?.IsPerson == true;
        }
        catch (Exception e) when (e is RosterFormatException or JsonException or InvalidOperationException)
        {
            log.LogWarning("Account record admission refused: invalid-roster");
            return false;
        }
    }

    internal async Task<bool> HostsApprovedAsync(string accountId, string sender, string target, CancellationToken ct)
    {
        if (store is null) { return false; }
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(o.Roster.StoreTimeout);
        try
        {
            if (Decode(await store.ReadAsync(NameOf(accountId), timeout.Token)) is not { V: 1, Mode: Enforce } s) { return false; }
            var verifier = Replay(accountId, s);
            bool Host(string id) => verifier.Serving.TryGetValue(id, out var add) && !verifier.SignerKeyCollides(add)
                && verifier.State.Device(id)?.Kind == RosterKinds.Host;
            return Host(sender) && Host(target);
        }
        catch (Exception e) when (e is RosterFormatException or JsonException or InvalidOperationException)
        {
            log.LogWarning("Relay message admission refused: invalid-roster");
            return false;
        }
    }

    // Moves the account to enforce, one way, when the asker is an active person device. False if not, there is no roster, or the
    // store cannot be written.
    public async Task<bool> EnforceAsync(string accountId, string deviceId)
    {
        if (store is null) { return false; }
        var gate = locks.GetOrAdd(accountId, _ => new Gate());
        await gate.Lock.WaitAsync();
        try
        {
            using var cts = new CancellationTokenSource(o.Roster.StoreTimeout);
            var read = await store.ReadAsync(NameOf(accountId), cts.Token);
            if (Decode(read) is not { } s) { return false; }
            if (s.Mode == Enforce) { latched[accountId] = true; return true; }
            if (!Replay(accountId, s).State.PersonDevices.Contains(deviceId)) { return false; }
            var body = JsonSerializer.SerializeToUtf8Bytes(s with { Mode = Enforce }, Json);
            var written = await store.WriteAsync(NameOf(accountId), body, read?.ETag, cts.Token) is not null;
            if (written) { latched[accountId] = true; }
            return written;
        }
        catch (Exception e)
        {
            metrics.Roster("devices-enforce", "error");
            log.LogWarning(e, "device roster enforce failed");
            return false;
        }
        finally { gate.Lock.Release(); }
    }

    static List<Result> Refuse(List<Result> results, List<(int Index, Entry Entry)> parsed, string reason)
    {
        foreach (var (index, entry) in parsed) { results[index] = new Result(Codec.Base64Url(entry.Hash), "refused", reason); }
        return results;
    }
}
