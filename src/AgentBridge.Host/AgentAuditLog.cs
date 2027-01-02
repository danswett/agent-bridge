using System.Collections.Immutable;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using AgentBridge.Host.Delivery.Staging;
using AgentBridge.Transport;
using Microsoft.Win32.SafeHandles;

namespace AgentBridge.Host;

// One agent action or person host-CLI management action (design/agent-principals.md §5.6). Direction is "out"
// (an agent here acted on another machine), "in" (an agent elsewhere acted here) or "local".
// Principal is "agent:<machine>/<session>" for agent rows, never the owner; person ingress uses
// "person:local" or "person:<device id>"; rows from the retired Home Assistant connector carry "ha-component:local" or "ha:connector".
// Reason says why in words and
// holds no prompt text, path or token: callers pass a short reason, and the log cuts it at
// MaxReason as well.
public sealed record AgentAuditEntry(string Direction, string Request, string Principal, string[] Chain, string Action,
    string Target, string Outcome, string Reason = "", GateAuditMetadata? Gate = null)
{
    public string? Grant { get; init; }
    public FleetRoleAuthorizationAudit? RoleAuthorization { get; init; }
    // The files an agent.send carries: their names (never their paths) and, once the sender has read them, size and sha256.
    public AgentAuditFile[]? Files { get; init; }
}

public sealed record AgentAuditFile(string Name,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] long? Size = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Sha256 = null);

internal sealed record AuditLockTiming(Func<long> TickCount, Action Wait);

// Agent actions and person host-CLI management, one JSON line per event in <profile>\audit\agents-YYYY-MM-DD.jsonl
// or launches-YYYY-MM-DD.jsonl for session.launch and fleet.role.accounting, with a separate 16 MiB launch-history quota,
// in a folder only this user can open. It keeps the SHA-256 and length of any text an event
// carried and never the text, so reading the log leaks nothing a prompt held. Agent files target
// 30 days and 64 MiB, oldest files first, never deleting the day's file being written.
// Retention skips coverage-break or unverified roots/chains with a host-log warning,
// but not audit-incomplete alone; blocked pruning can exceed the target.
//
// An unwritable log refuses the action (the #1401 row in design/agent-launch-scope.md): Append
// returns false and never throws, and the caller must then refuse the action it was auditing
// and release any slot. IO failures include diagnostics; other failures are said once in the host log and
// the next success says it recovered. agent.send appends before dispatch (#1985).
public sealed partial class AgentAuditLog
{
    public const string FolderName = "audit";
    public const int KeepDays = 30;
    public const long MaxBytes = 64L * 1024 * 1024;
    public const long MaxLaunchBytes = 16L * 1024 * 1024;
    public const int MaxReason = 200;
    public const int MaxField = 256;
    public const int MaxChain = 16;
    // How far back a clock may step and still append to the newest day file (#7814): at most the next UTC day's.
    internal static readonly TimeSpan AheadTolerance = TimeSpan.FromDays(1);

    static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { DefaultIgnoreCondition = JsonIgnoreCondition.Never };

    sealed record Line(DateTimeOffset At, string Direction, string Request, string Principal, string[] Chain, string Action,
        string Target, string Outcome, string Reason, string? DataSha256, int? TextLength, int V = 1, string PreviousSha256 = "",
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] GateAuditMetadata? Gate = null,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] bool PreviousTailIncomplete = false,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Grant = null,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] FleetRoleAuthorizationAudit? RoleAuthorization = null,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] Coverage? Coverage = null,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] AgentAuditFile[]? Files = null);

    static readonly string Genesis = new('0', 64);
    readonly object gate = new();
    readonly string profile;
    internal string Profile => profile;
    GateRunContext? controlWriterRun;
    internal GateRunContext? ControlWriterRun
    {
        get => Volatile.Read(ref controlWriterRun);
        set => Volatile.Write(ref controlWriterRun, value);
    }
    readonly TimeProvider time;
    readonly Action<string> log;
    readonly long maxBytes;
    internal AuditLockTiming? LockTiming { get; init; }
    internal Func<string, FileStreamOptions, FileStream> OpenAppendStream { get; init; } = (file, options) => new(file, options);
    bool failing;
    bool retentionFailing;
    readonly HashSet<string> batchDays = new(StringComparer.Ordinal);

    public AgentAuditLog(string profileFolder, TimeProvider? time = null, Action<string>? log = null, long maxBytes = MaxBytes)
    {
        profile = profileFolder;
        this.time = time ?? TimeProvider.System;
        // The diagnostic log is a fallback the audit relies on: if it throws, nothing may escape into the caller.
        this.log = s => { try { log?.Invoke(s); } catch (Exception) { } };
        this.maxBytes = maxBytes;
    }

    int unauditedPerson;
    // Every unaudited action awaiting its audit_write_failed row.
    internal int PendingUnaudited => Volatile.Read(ref unauditedPerson);

    // A host diagnostic line through this log's own sink (host.log on a host), for a caller that holds only the audit log.
    internal void Say(string line) => log(line);

    // Owner decision (A), Dec 12: a person's stop is performed although its audit cannot be read or written. The event goes to the
    // host diagnostic log, never to the audit file that just failed, and an in-memory count that the next successful write flushes
    // into the audit as one audit_write_failed row (principal person:client). Only a closed action kind and a sanitized session id
    // are logged: no token, no request body.
    internal void RecordUnauditedPerson(string kind, string? session) => RecordUnaudited(ref unauditedPerson, kind, session);

    void RecordUnaudited(ref int counter, string kind, string? session)
    {
        Interlocked.Increment(ref counter);
        var id = new string((session ?? "").Where(c => char.IsAsciiLetterOrDigit(c) || c is '.' or '_' or '-').Take(64).ToArray());
        log($"audit_write_failed kind={kind} session={(id.Length == 0 ? "unknown" : id)} at={time.GetUtcNow().ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'", CultureInfo.InvariantCulture)}");
    }

    // text is only measured and hashed, never kept. Returns whether the line was written. A successful write also flushes any pending
    // unaudited count, once. Keep it visible to evidence readers until the failure marker is durable.
    public bool Append(AgentAuditEntry entry, string? text = null) => Append(entry, retryableLock: false, text);
    internal bool Append(AgentAuditEntry entry, bool retryableLock, string? text = null, Action? onFailure = null)
    {
        var written = AppendCore(entry, text, retryableLock, onFailure);
        lock (gate)
        {
            if (written) { Flush(ref unauditedPerson, "person:client"); }
        }
        return written;
    }

    // Under gate: one audit_write_failed row per principal for its pending count, taken off only once written.
    void Flush(ref int counter, string principal)
    {
        var count = Volatile.Read(ref counter);
        if (count > 0 && AppendCore(new AgentAuditEntry("local", Guid.NewGuid().ToString(), principal, [], "audit_write_failed", count.ToString(CultureInfo.InvariantCulture), "recorded")))
        { Interlocked.Add(ref counter, -count); }
    }

    bool AppendCore(AgentAuditEntry entry, string? text = null, bool retryableLock = false, Action? onFailure = null)
    {
        var now = time.GetUtcNow();
        var acquiringLock = false;
        try
        {
            var bytes = text is null || entry.Gate is not null ? null : Encoding.UTF8.GetBytes(text);
            var chain = (entry.Chain ?? []).Take(MaxChain).Select(c => Cap(c, MaxField)).ToArray();
            var line = new Line(now, Cap(entry.Direction, MaxField), Cap(entry.Request, MaxField), Cap(entry.Principal, MaxField), chain,
                Cap(entry.Action, MaxField), Cap(entry.Target, MaxField), Cap(entry.Outcome, MaxField), Cap(entry.Reason, MaxReason),
                bytes is null ? null : Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant(), bytes?.Length,
                Grant: entry.Grant, RoleAuthorization: entry.RoleAuthorization,
                Files: entry.Files is { Length: > 0 } files ? [.. files.Take(MaxChain).Select(f => f with { Name = Cap(f.Name, MaxField), Sha256 = f.Sha256 is null ? null : Cap(f.Sha256, MaxField) })] : null);
            lock (gate)
            {
                var folder = PrivateFolder.Ensure(Path.Combine(profile, FolderName), "the agent audit folder", "agent actions are not recorded");
                acquiringLock = true;
                using var folderLock = Lock(folder, timing: LockTiming);
                acquiringLock = false;
                Resume(folder);
                // A first notice is evidence too, not a legacy prefix for the first answer to adopt.
                var evidence = entry.Gate is not null || entry.RoleAuthorization is not null
                    || entry.Action is "push" or FleetEndBatch.Op or "fleet.role.accounting";
                if (evidence) { Bootstrap(folder); }
                if (entry.Gate is { } metadata)
                {
                    metadata = metadata with { Sequence = checked(new[] { LastGateSequence(folder, false), LastGateSequence(folder, true),
                        ReadHead(folder, false)?.Sequence ?? 0, ReadHead(folder, true)?.Sequence ?? 0 }.Max() + 1) };
                    if (!metadata.Valid(entry.Action, entry.Target, entry.Outcome)) { throw new IOException("invalid gate audit metadata"); }
                    if (entry.Action == "session.launch" && metadata is { Phase: "intent", LaunchBinding: not null })
                    {
                        var prior = GateAuditProjection.Load(profile, alreadyLocked: true);
                        if (!prior.Complete || prior.Rows.Any(r => r.Action == entry.Action && r.Request == entry.Request))
                        { throw new IOException("the launch request is already audited or its evidence is incomplete"); }
                    }
                    line = line with { Gate = metadata, Reason = metadata.ReasonCode, DataSha256 = null, TextLength = null };
                }
                var launch = entry.Action is "session.launch" or "fleet.role.accounting";
                var reserve = CompletionReserve(folder, line);
                var required = JsonSerializer.SerializeToUtf8Bytes(line, Json).Length + 256L + reserve;
                var grant = line.Grant is not null || line.Action.StartsWith("grant.", StringComparison.OrdinalIgnoreCase);
                if (!launch && PayloadBytes(folder, false) > maxBytes - required)
                { Retain(folder, now, ageOnly: true); }
                if (!launch && PayloadBytes(folder, false) > maxBytes - required)
                { CompactUnlessFutile(folder, now, required, grant); reserve = CompletionReserve(folder, line); }
                var anchored = evidence || HasHeads(folder);
                var expected = ReadHead(folder, launch);
                // #7041 A2: each head keeps its own stream's fault; a fault in the other stream must not stick to this one.
                // Readers that answer for the profile still ask both streams.
                var fault = anchored ? Continuity(profile, launch, log) : "none";
                var file = Path.Combine(folder, FileFor(now, launch));
                // #7814: a clock once ahead across UTC midnight left tomorrow's file, and every audited action was refused until real
                // time reached it. A newest day file no later than the day AheadTolerance from now takes the line instead, so the chain
                // still runs in day order; one further ahead (a clock set back further) still refuses.
                if (Files(folder, launch).LastOrDefault() is { } newest && StringComparer.Ordinal.Compare(newest, file) > 0
                    && StringComparer.Ordinal.Compare(Path.GetFileName(newest), FileFor(now + AheadTolerance, launch)) <= 0)
                { file = newest; }
                if (!File.Exists(file) && Path.GetFileName(file) == expected?.Tail) { throw new IOException("missing audit evidence must not be recreated"); }
                if (Files(folder, launch).Any(f => StringComparer.Ordinal.Compare(f, file) > 0)) { throw new IOException("the agent audit clock moved backwards"); }
                var length = File.Exists(file) ? new FileInfo(file).Length : 0;
                // Only this file receives a separator; predecessor tails still require LF.
                var tail = TailHash(length > 0 ? file : null, promoteTail: true);
                var previousFile = tail.HasLine ? null : Files(folder, launch).LastOrDefault(f => StringComparer.Ordinal.Compare(f, file) < 0);
                var predecessor = TailHash(previousFile);
                if (previousFile is not null && !predecessor.HasLine) { throw new IOException("the previous agent audit day has no complete line"); }
                var previous = tail.HasLine ? tail.Hash : predecessor.Hash;
                var torn = length > 0 && EndsWithoutNewline(file);
                line = line with { PreviousTailIncomplete = torn };
                var header = tail.HasLine ? "" : JsonSerializer.Serialize(new { v = 1, previousSha256 = previous }, Json) + "\n";
                line = line with { PreviousSha256 = header.Length == 0 ? previous : Hash(Encoding.UTF8.GetBytes(header[..^1])) };
                // Charge the same serialized row that a later rescan will see.
                reserve = CompletionReserve(folder, line);
                var data = Encoding.UTF8.GetBytes(header + JsonSerializer.Serialize(line, Json) + "\n");
                // Include a separator after a torn line, and refuse before creating or changing any file.
                var used = PayloadBytes(folder, launch);
                var limit = launch ? MaxLaunchBytes : maxBytes;
                if (!launch && !anchored && used > limit - data.Length - (torn ? 1 : 0))
                {
                    Retain(folder, now, incoming: data.Length + (torn ? 1 : 0));
                    used = PayloadBytes(folder, false);
                }
                if (used > limit - data.Length - (torn ? 1 : 0) - reserve) { throw new IOException("the agent audit quota is full"); }
                var options = new FileStreamOptions { Mode = FileMode.Append, Access = FileAccess.Write, Share = FileShare.Read };
                if (!OperatingSystem.IsWindows()) { options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite; }
                // Taken before the write, so the append advances only a memo that still describes the file it is about to extend.
                var before = Exists(file) ? StampOf(file) : null;
                using (var stream = OpenForAppend(file, options, onFailure))
                {
                    // A crash mid-write can leave a partial line: start on a fresh one so it can't swallow this event.
                    if (torn) { stream.Write("\n"u8); }
                    stream.Write(data);
                    stream.Flush(flushToDisk: true);
                }
                if (OperatingSystem.IsWindows()) { NarrowFileWindows(file); }
                else { File.SetUnixFileMode(file, UnixFileMode.UserRead | UnixFileMode.UserWrite); }
                Advance(folder, launch, file, before, length);
                AdvanceReads(folder, launch, file, before, length);
                if (anchored) { WriteHead(folder, launch, expected, line.Gate?.Sequence ?? expected?.Sequence ?? 0, fault); }
                RememberReservation(folder, file, line);
                if (entry.Action == FleetEndBatch.Op) { batchDays.Add(Path.GetFileName(file)); }
                if (failing) { failing = false; log("agent audit log is writing again"); }
                // The line is already written: a retention fault is its own problem, not a lost event. Retention reuses this
                // append's own check of the agents chain (#10743) only when it proved the chain whole ("none"): checking it
                // again under the lock re-read the whole history. Any other answer is checked again, as before.
                try { if (!launch) { Retain(folder, now, chainProven: anchored && fault == "none"); retentionFailing = false; } }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException)
                {
                    if (!retentionFailing) { retentionFailing = true; log($"agent audit log could not trim old files: {e.GetType().Name}"); }
                }
            }
            return true;
        }
        catch (IOException e) when (retryableLock && acquiringLock
            && (OperatingSystem.IsWindows() ? (e.HResult & 0xffff) is 32 or 33 : e.HResult is 11 or 35))
        { onFailure?.Invoke(); log("agent audit append deferred: lock contention before writing"); throw; }
        // Other failures may follow a write: callers must refuse, never assume a safe retry.
        catch (Exception e)
        {
            onFailure?.Invoke();
            lock (gate)
            {
                // A failed write may have landed bytes without its head or cached reservation.
                reservations = null;
                if (!failing || e is IOException)
                {
                    log($"agent audit log could not write, so agent actions are not recorded until it can: {e.GetType().Name}"
                        + (e is IOException ? $": HResult=0x{e.HResult:X8}: {e.Message}" : ""));
                }
                failing = true;
            }
            return false;
        }
    }

    FileStream OpenForAppend(string file, FileStreamOptions options, Action? onFailure)
    {
        for (var attempt = 1; ; attempt++)
        {
            try { return OpenAppendStream(file, options); }
            catch (IOException e)
            {
                var retry = attempt < 3 && (e.HResult is unchecked((int)0x80070020) or unchecked((int)0x80070021)
                    || !OperatingSystem.IsWindows() && e.HResult is 11 or 35);
                if (!retry) { onFailure?.Invoke(); }
                log($"agent audit append open attempt {attempt}/3 failed: IOException HResult=0x{e.HResult:X8}: {e.Message}");
                if (!retry) { throw; }
                // Retry only before any bytes can be written; replaying Write/Flush could duplicate an audit row.
                Thread.Sleep(25);
            }
        }
    }

    public (bool Intact, bool LegacyPrefix) Verify(bool launch = false, bool readOnly = false, P256KeyPair? key = null)
    {
        // A read-only check takes neither lock: its caller may hold the folder lock, which Append takes after the gate.
        if (readOnly) { return VerifyProfile(profile, launch, log, synchronize: false, key: key ?? DeviceKey); }
        lock (gate) { return VerifyProfile(profile, launch, log, synchronize: true, key: key ?? DeviceKey); }
    }

    internal bool Bootstrap()
    {
        try
        {
            lock (gate)
            {
                var folder = PrivateFolder.Ensure(Path.Combine(profile, FolderName), "the agent audit folder", "agent actions are not recorded");
                using var held = Lock(folder);
                Resume(folder);
                Bootstrap(folder);
            }
            return true;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException or InvalidOperationException)
        { log($"agent audit bootstrap refused: {e.GetType().Name}"); return false; }
    }

    void Bootstrap(string folder)
    {
        if (HasHeads(folder)) { return; }
        var streams = new[] { false, true }.Where(launch => Files(folder, launch).Any()).ToArray();
        var candidates = new List<(bool Launch, string Fault)>();
        foreach (var launch in streams)
        {
            var verified = VerifyProfile(profile, launch, log, chainOnly: true);
            if (!verified.Intact) { throw new IOException("unanchored audit chain is broken"); }
            var fault = Files(folder, launch).Any(EndsWithoutNewline) ? "audit-incomplete" : "none";
            foreach (var raw in Files(folder, launch).SelectMany(File.ReadLines))
            {
                try
                {
                    using var doc = JsonDocument.Parse(raw);
                    if (BatchRow(doc.RootElement)) { throw new IOException("unanchored batch history"); }
                    if (doc.RootElement.TryGetProperty("previousTailIncomplete", out var incomplete) && incomplete.GetBoolean())
                    { fault = "audit-incomplete"; }
                }
                catch (JsonException) { fault = "audit-incomplete"; }
            }
            candidates.Add((launch, fault));
        }
        foreach (var (launch, fault) in candidates) { WriteHead(folder, launch, null, LastGateSequence(folder, launch), fault, adopted: true); }
    }

    // Chain-verification rows only, excluding retention's ScanRuns parsing under the same append lock.
    [ThreadStatic] internal static long ChainRowsRead;
    // Bytes read through Window on this thread: the chain check's rows, and before #10743 its prefix re-hash.
    [ThreadStatic] internal static long ChainBytesRead;

    // Parsing all retained days on every append made an append cost O(history). A chain check therefore remembers, per day
    // file, the state it proved at the file's last LF and the state entering the file, and a later check parses only the rows
    // after it. #10743: the memo used to be trusted only after re-hashing the file up to that LF, 2-3 passes over ~60 MB per
    // append under the audit lock, which held the lock half the time and failed other appenders closed. It is now trusted only
    // while the file is unchanged since it was proven: the same file (Stamp), the same length and change time, and the same
    // last proven line. Growth alone is never trusted, because an edit made beside it would hide in it (Copilot on #10750):
    // this host's own append instead carries the memo forward to the file it just wrote (Advance), and any other writer's
    // change parses the file from its first byte. A file whose identity or change time cannot be read is never trusted. This
    // check is integrity against damage, not authenticity: a same-user writer able to rewrite a middle row without changing
    // these could equally rewrite the chain and its head. Verify and compaction still parse every row in full.
    readonly record struct ChainState(string? Previous, bool Chained, bool Legacy, bool Gated, int Index, bool Fragment);
    sealed record ChainMemo(ChainState Entry, long Boundary, byte[] Tail, ChainState State, string Id, long Length, string Changed);
    static readonly Dictionary<string, Dictionary<bool, ImmutableDictionary<string, ChainMemo>>> Proven = new(StringComparer.Ordinal);
    static readonly Queue<string> ProvenOrder = new();

    // The same lines File.ReadLines gives for bytes [from, to): a BOM is detected only at the file's start, and every
    // window after the first starts just past an LF, so no line or UTF-8 sequence is split differently.
    static IEnumerable<string> Lines(Stream stream, long from, long to, IncrementalHash? sha)
    {
        if (from == to) { yield break; }
        stream.Position = from;
        using var reader = from == 0 ? new StreamReader(new Window(stream, to, sha), Encoding.UTF8, detectEncodingFromByteOrderMarks: true)
            : new StreamReader(new Window(stream, to - from, sha), new UTF8Encoding(false), detectEncodingFromByteOrderMarks: false);
        while (reader.ReadLine() is { } line) { yield return line; }
    }

    // Reads at most count bytes of a file from its position, hashing what it hands out; it never closes the file.
    internal sealed class Window(Stream inner, long count, IncrementalHash? sha) : Stream
    {
        long left = count;
        public override int Read(byte[] buffer, int offset, int length) => Read(buffer.AsSpan(offset, length));
        public override int Read(Span<byte> buffer)
        {
            if (left <= 0 || buffer.IsEmpty) { return 0; }
            var read = inner.Read(buffer[..(int)Math.Min(buffer.Length, left)]);
            if (read == 0) { throw new EndOfStreamException("the audit file shrank while it was read"); }
            left -= read;
            ChainBytesRead += read;
            sha?.AppendData(buffer[..read]);
            return read;
        }
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int length) => throw new NotSupportedException();
    }

    static (bool Intact, bool LegacyPrefix) VerifyProfile(string profile, bool launch, Action<string> log,
        bool synchronize = false, bool chainOnly = false, P256KeyPair? key = null)
    {
        var legacy = false;
        try
        {
            var folder = synchronize ? PrivateFolder.Ensure(Path.Combine(profile, FolderName), "the agent audit folder", "agent actions are not recorded")
                : Path.Combine(profile, FolderName);
            using (var folderLock = synchronize ? Lock(folder) : null)
            {
                if (Exists(CompactionFile(folder))) { return (false, legacy); }
                var gated = false;
                string? previous = null;
                var chained = false;
                var index = 0;
                var fragment = false;
                string? rootHash = null;
                var memoKey = Path.GetFullPath(folder);
                var known = ImmutableDictionary<string, ChainMemo>.Empty;
                if (chainOnly)
                {
                    lock (Proven)
                    {
                        if (Proven.TryGetValue(memoKey, out var streams) && streams.TryGetValue(launch, out var held)) { known = held; }
                    }
                }
                var proven = ImmutableDictionary.CreateBuilder<string, ChainMemo>(StringComparer.Ordinal);
                ChainState State() => new(previous, chained, legacy, gated, index, fragment);
                bool Row(string raw)
                {
                    ChainRowsRead++;
                    var reader = new Utf8JsonReader(Encoding.UTF8.GetBytes(raw), isFinalBlock: false, state: default);
                    using var doc = JsonDocument.TryParseValue(ref reader, out var parsed) ? parsed : null;
                    // Only the next valid link can prove this fragment was bypassed during crash recovery.
                    if (doc is null) { if (fragment) { return false; } fragment = true; return true; }
                    if (reader.Read() || reader.BytesConsumed != Encoding.UTF8.GetByteCount(raw)) { return false; }
                    var root = doc.RootElement;
                    if (root.TryGetProperty("coverage", out var covered))
                    {
                        var proof = covered.Deserialize<Coverage>(Json);
                        if (proof is null || rootHash is null || previous is null ||
                            !chainOnly && (key is null || !CoverageValid(proof, previous, rootHash, key))) { return false; }
                    }
                    // A genesis is only ever the stream's first record, and a full verify needs its signature.
                    if (root.TryGetProperty("rotation", out _) && (previous is not null
                        || !chainOnly && (key is null || GenesisOf(folder, launch, key, retired: true) is null))) { return false; }
                    if (root.TryGetProperty("gate", out var metadata) && metadata.ValueKind != JsonValueKind.Null) { gated = true; }
                    if (!root.TryGetProperty("v", out var version))
                    {
                        if (chained || fragment) { return false; }
                        legacy = true;
                    }
                    else
                    {
                        if (!version.TryGetInt32(out var v) || v != 1 || root.TryGetProperty("action", out _) == (index == 0)
                            || !root.TryGetProperty("previousSha256", out var link) || link.ValueKind != JsonValueKind.String
                            || link.GetString() is not { Length: 64 } hash || hash.Any(c => !char.IsAsciiHexDigitLower(c))
                            || previous is not null && previous != hash) { return false; }
                        chained = true;
                    }
                    fragment = false;
                    previous = Hash(Encoding.UTF8.GetBytes(raw));
                    rootHash ??= previous;
                    index++;
                    return true;
                }
                bool Whole(string file)
                {
                    foreach (var raw in ReadLines(file).SkipLast(LengthOf(file) > 0 && EndsWithoutNewline(file) ? 1 : 0))
                    { if (!Row(raw)) { return false; } }
                    return true;
                }
                bool Incremental(string file)
                {
                    using var stream = OpenRead(file);
                    // An LF byte is a line end only in UTF-8: a UTF-16 or UTF-32 byte-order mark keeps the whole-file read.
                    if (stream.Length == 0 || stream.ReadByte() is 0x00 or 0xFE or 0xFF) { stream.Dispose(); return Whole(file); }
                    var name = Path.GetFileName(file);
                    var length = stream.Length;
                    var boundary = PreviousNewline(stream, length) + 1;
                    var entry = State();
                    // A snapshot's day is read through the handle it holds, which keeps the file's identity.
                    var held = stream is FileStream opened ? opened.SafeFileHandle : Seen(file, out var day) is { } snapshot ? snapshot.Handle(day) : null;
                    var stamp = held is null ? null : Stamp(held);
                    var from = 0L;
                    if (stamp is { } current && known.TryGetValue(name, out var memo) && memo.Entry == entry && memo.Id == current.Id
                        && length == memo.Length && current.Changed == memo.Changed && memo.Boundary <= boundary
                        && LastLine(stream, memo.Boundary).AsSpan().SequenceEqual(memo.Tail))
                    { (previous, chained, legacy, gated, index, fragment) = memo.State; from = memo.Boundary; }
                    foreach (var raw in Lines(stream, from, boundary, null)) { if (!Row(raw)) { return false; } }
                    if (boundary > 0 && stamp is { } proved) { proven[name] = new(entry, boundary, LastLine(stream, boundary), State(), proved.Id, length, proved.Changed); }
                    // As File.ReadLines with SkipLast: a last line without its LF is not a record yet.
                    foreach (var raw in Lines(stream, boundary, length, null).SkipLast(boundary < length ? 1 : 0)) { if (!Row(raw)) { return false; } }
                    return true;
                }
                foreach (var file in Files(folder, launch))
                {
                    index = 0;
                    fragment = false;
                    rootHash ??= Hash(Encoding.UTF8.GetBytes(ReadLines(file).First()));
                    if (!(chainOnly ? Incremental(file) : Whole(file)) || index == 0 || fragment) { return (false, legacy); }
                }
                if (chainOnly)
                {
                    lock (Proven)
                    {
                        if (!Proven.TryGetValue(memoKey, out var streams))
                        {
                            if (Proven.Count >= 64) { Proven.Remove(ProvenOrder.Dequeue()); }
                            Proven[memoKey] = streams = [];
                            ProvenOrder.Enqueue(memoKey);
                        }
                        var fresh = proven.ToImmutable();
                        // A snapshot's proof can be older than a memo this host's append advanced after the snapshot was taken
                        // (Copilot on #10750): it never replaces a longer memo of the same file, nor drops one for a day the
                        // snapshot did not see, or the next append would parse that whole day again under the lock.
                        if (view is not null && streams.TryGetValue(launch, out var current))
                        {
                            foreach (var (day, memo) in current)
                            {
                                if (fresh.TryGetValue(day, out var mine) ? mine.Id == memo.Id && mine.Length < memo.Length
                                    : File.Exists(Path.Combine(folder, day))) { fresh = fresh.SetItem(day, memo); }
                            }
                        }
                        streams[launch] = fresh;
                    }
                }
                return ((chainOnly || !gated || ReadHead(folder, launch) is { Sequence: > 0 }) && (chainOnly || HeadFault(folder, launch) == "none"), legacy);
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException or InvalidOperationException)
        { log($"agent audit chain could not be verified: {e.GetType().Name}"); return (false, legacy); }
    }

    sealed record Head([property: JsonRequired] int V,
        [property: JsonRequired] string Root, [property: JsonRequired] string RootSha256,
        [property: JsonRequired] string Tail, [property: JsonRequired] string TailSha256,
        [property: JsonRequired] long Length, [property: JsonRequired] long Sequence = 0,
        [property: JsonRequired] string Fault = "none", long RetainedThrough = 0, string? RetiringRoot = null, bool Adopted = false,
        long? AdoptedGatedRows = null, AdoptionPrefix? AdoptedPrefix = null);
    sealed record AdoptionPrefix(string Root, string RootSha256, string Tail, string TailSha256, long Length, long Sequence, bool Empty = false);
    static string HeadFile(string folder, bool launch) => Path.Combine(folder, launch ? "launches.head" : "agents.head");
    internal static bool HasHeads(string folder) => Exists(HeadFile(folder, false)) || Exists(HeadFile(folder, true));
    static Head? ReadHead(string folder, bool launch)
    {
        try { return JsonSerializer.Deserialize<Head>(ReadAllText(HeadFile(folder, launch)), Json) is
                { V: 1, Root: not null, RootSha256: not null, Tail: not null, TailSha256: not null,
                    Length: > 0, Sequence: >= 0, RetainedThrough: >= 0, Fault: "none" or "audit-incomplete" or "coverage-break" } head
                && head.RetainedThrough <= head.Sequence && (head.RetiringRoot is null
                    || !launch && TryDay(head.RetiringRoot, out _) && StringComparer.Ordinal.Compare(head.RetiringRoot, head.Root) < 0)
                ? head : throw new IOException("invalid audit head"); }
        catch (FileNotFoundException) { return null; }
    }
    internal static long RetainedThrough(string folder) => ReadHead(folder, false)?.RetainedThrough ?? 0;
    internal static long RetainedThrough(string folder, bool launch) => ReadHead(folder, launch)?.RetainedThrough ?? 0;
    internal static bool Adopted(string folder) => ReadHead(folder, false)?.Adopted == true || ReadHead(folder, true)?.Adopted == true;
    static bool TryCountAdoptedRows(string folder, bool launch, AdoptionPrefix prefix, out long count)
    {
        count = 0;
        try
        {
            if (prefix.Empty) { return prefix is { Root: "", RootSha256: "", Tail: "", TailSha256: "", Length: 0, Sequence: 0 }; }
            var files = Files(folder, launch).Where(f => StringComparer.Ordinal.Compare(Path.GetFileName(f), prefix.Root) >= 0
                && StringComparer.Ordinal.Compare(Path.GetFileName(f), prefix.Tail) <= 0).ToArray();
            if (files.Length == 0 || Path.GetFileName(files[0]) != prefix.Root || Path.GetFileName(files[^1]) != prefix.Tail
                || prefix.Length <= 0 || prefix.Sequence < 0
                || files.Any(f => new FileInfo(f).Length == 0) || new FileInfo(files[^1]).Length < prefix.Length
                || Hash(Encoding.UTF8.GetBytes(File.ReadLines(files[0]).First())) != prefix.RootSha256
                || !PrefixIntact(files[^1], new(1, prefix.Root, prefix.RootSha256, prefix.Tail, prefix.TailSha256, prefix.Length)))
            { throw new IOException("adopted audit prefix does not match its snapshot"); }
            long sequence = 0;
            foreach (var file in files)
            {
                using var stream = File.OpenRead(file);
                var end = file == files[^1] ? prefix.Length : stream.Length;
                while (end > 0)
                {
                    var start = PreviousNewline(stream, end - 1) + 1;
                    var bytes = new byte[checked((int)(end - start))];
                    stream.Position = start; stream.ReadExactly(bytes); end = start;
                    using var doc = JsonDocument.Parse(bytes);
                    if (doc.RootElement.ValueKind != JsonValueKind.Object) { throw new IOException("invalid adopted audit row"); }
                    if (doc.RootElement.TryGetProperty("gate", out var metadata) && metadata.ValueKind != JsonValueKind.Null)
                    {
                        if (metadata.ValueKind != JsonValueKind.Object || !metadata.TryGetProperty("sequence", out var field)
                            || field.ValueKind != JsonValueKind.Number || !field.TryGetInt64(out var value) || value <= 0)
                        { throw new IOException("invalid adopted gate sequence"); }
                        count++; sequence = Math.Max(sequence, value);
                    }
                }
            }
            if (sequence != prefix.Sequence) { throw new IOException("adopted gate sequence does not match its snapshot"); }
            return true;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException or InvalidOperationException or OverflowException)
        { return false; }
    }
    static AdoptionPrefix? RetireAdoptedPrefix(string folder, Head head, string retiring, string next, string nextHash)
    {
        var prefix = head.AdoptedPrefix;
        if (!head.Adopted || prefix is null || prefix.Empty || prefix.Root != retiring) { return prefix; }
        if (!TryCountAdoptedRows(folder, false, prefix, out var count) || count != head.AdoptedGatedRows) { return null; }
        // A positive bootstrap count is never cleared, even after its evidence is retired.
        if (count != 0) { return prefix; }
        return prefix.Root == prefix.Tail ? new("", "", "", "", 0, 0, Empty: true)
            : prefix with { Root = next, RootSha256 = nextHash };
    }
    static Head CaptureHead(string folder, bool launch, string? retiringRoot = null)
    {
        var files = Files(folder, launch).Where(f => Path.GetFileName(f) != retiringRoot).ToArray();
        return new(1, Path.GetFileName(files.First()), Hash(Encoding.UTF8.GetBytes(ReadLines(files.First()).First())),
            Path.GetFileName(files.Last()), TailHash(files.Last(), promoteTail: true).Hash, LengthOf(files.Last()));
    }
    static string HeadFault(string folder, bool launch)
    {
        var expected = ReadHead(folder, launch);
        if (expected is null) { return "none"; }
        if (expected.Fault == "coverage-break" || !Exists(Path.Combine(folder, expected.Root))
            || !Exists(Path.Combine(folder, expected.Tail)) || !Files(folder, launch).Any()
            || Files(folder, launch).Any(f => LengthOf(f) == 0)) { return "coverage-break"; }
        var actual = CaptureHead(folder, launch, expected.RetiringRoot);
        if (actual.Root != expected.Root || actual.RootSha256 != expected.RootSha256) { return "coverage-break"; }
        var oldTail = Path.Combine(folder, expected.Tail);
        // #7041 A1: a stop between the append and the head write lost nothing, so a clean head behind a whole, chained suffix heals.
        if ((actual.Tail != expected.Tail || actual.Length > expected.Length)
            && Exists(oldTail) && PrefixIntact(oldTail, expected))
        { return expected.Fault == "none" && SuffixChains(folder, launch, expected) ? "none" : "audit-incomplete"; }
        if (actual.Tail != expected.Tail) { return "coverage-break"; }
        if (actual.TailSha256 != expected.TailSha256) { return "coverage-break"; }
        if (actual.Length == expected.Length) { return expected.Fault; }
        // Losing only LF does not prove that the complete JSON record's contents vanished.
        return actual.Length > expected.Length || actual.Length == expected.Length - 1
            && EndsWithoutNewline(Path.Combine(folder, actual.Tail)) ? "audit-incomplete" : "coverage-break";
    }
    // Every byte past the head's tail line must be a complete line chained from it: no torn or unparseable line, no row that
    // followed a torn tail, and the head's own tail line must have ended in LF.
    static bool SuffixChains(string folder, bool launch, Head expected)
    {
        var files = Files(folder, launch).SkipWhile(f => Path.GetFileName(f) != expected.Tail).ToArray();
        if (files.Length == 0) { return false; }
        var previous = expected.TailSha256;
        foreach (var file in files)
        {
            var bytes = File.ReadAllBytes(file);
            var start = 0;
            if (file == files[0])
            {
                if (expected.Length < 1 || bytes.Length < expected.Length || bytes[expected.Length - 1] != '\n') { return false; }
                start = checked((int)expected.Length);
            }
            if (bytes.Length > start && bytes[^1] != '\n') { return false; }
            while (start < bytes.Length)
            {
                var end = Array.IndexOf(bytes, (byte)'\n', start);
                var raw = bytes.AsSpan(start, end - start);
                try
                {
                    using var doc = JsonDocument.Parse(raw.ToArray());
                    var row = doc.RootElement;
                    if (row.ValueKind != JsonValueKind.Object || !row.TryGetProperty("v", out var v) || v.ValueKind != JsonValueKind.Number
                        || !row.TryGetProperty("previousSha256", out var link) || link.ValueKind != JsonValueKind.String
                        || link.GetString() != previous
                        || row.TryGetProperty("previousTailIncomplete", out var torn) && torn.ValueKind != JsonValueKind.False)
                    { return false; }
                }
                catch (JsonException) { return false; }
                previous = Hash(raw.ToArray());
                start = end + 1;
            }
        }
        return true;
    }
    static bool PrefixIntact(string file, Head expected)
    {
        using var stream = OpenRead(file);
        if (stream.Length < expected.Length) { return false; }
        var end = expected.Length - 1;
        stream.Position = end;
        if (stream.ReadByte() != '\n') { end++; }
        var start = PreviousNewline(stream, end) + 1;
        var bytes = new byte[checked((int)(end - start))];
        stream.Position = start;
        stream.ReadExactly(bytes);
        return Hash(bytes) == expected.TailSha256;
    }
    internal static string Continuity(string profile, bool launch, Action<string> log)
    {
        try
        {
            var folder = Path.Combine(profile, FolderName);
            var fault = HeadFault(folder, launch);
            if (ReadHead(folder, launch) is null && Files(folder, launch).SelectMany(ReadLines).Any(raw =>
                JsonSerializer.Deserialize<JsonElement>(raw, Json) is var row && (row.TryGetProperty("gate", out var gate) && gate.ValueKind != JsonValueKind.Null || BatchRow(row))))
            { return "audit-incomplete"; }
            return VerifyProfile(profile, launch, log, chainOnly: true).Intact ? fault
                : ReadHead(folder, launch) is null ? "audit-incomplete" : "coverage-break";
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException or InvalidOperationException)
        { log($"agent audit continuity unavailable: {e.GetType().Name}"); return "audit-incomplete"; }
    }
    static void WriteHead(string folder, bool launch, Head? previous, long sequence, string fault, bool adopted = false)
    {
        var head = CaptureHead(folder, launch);
        // Advancing the head must not bless a suffix after its original root was lost.
        head = head with { Root = previous?.Root ?? head.Root, RootSha256 = previous?.RootSha256 ?? head.RootSha256,
            Sequence = sequence, Fault = fault, RetainedThrough = previous?.RetainedThrough ?? 0,
            RetiringRoot = previous?.RetiringRoot, Adopted = previous?.Adopted ?? adopted,
            AdoptedGatedRows = previous?.AdoptedGatedRows, AdoptedPrefix = previous?.AdoptedPrefix };
        if (adopted && previous is null && fault == "none")
        {
            var prefix = new AdoptionPrefix(head.Root, head.RootSha256, head.Tail, head.TailSha256, head.Length, sequence);
            if (TryCountAdoptedRows(folder, launch, prefix, out var count))
            { head = head with { AdoptedPrefix = prefix, AdoptedGatedRows = count }; }
        }
        SaveHead(folder, launch, head);
    }
    static void SaveHead(string folder, bool launch, Head head)
    {
        var file = HeadFile(folder, launch);
        File.Delete(file + ".new");
        using (var stream = PrivateFolder.CreateNew(file + ".new"))
        { stream.Write(JsonSerializer.SerializeToUtf8Bytes(head, Json)); stream.Flush(flushToDisk: true); }
        File.Move(file + ".new", file, overwrite: true);
    }

    internal static FileStream Lock(string folder, bool read = false, AuditLockTiming? timing = null)
    {
        var options = new FileStreamOptions { Mode = read ? FileMode.Open : FileMode.OpenOrCreate,
            Access = read ? FileAccess.Read : FileAccess.ReadWrite, Share = read ? FileShare.Read : FileShare.None };
        if (!read && !OperatingSystem.IsWindows()) { options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite; }
        var deadline = (timing?.TickCount() ?? Environment.TickCount64) + 2000;
        while (true)
        {
            try { return new FileStream(folder + ".lock", options); }
            catch (IOException e) when ((OperatingSystem.IsWindows() ? (e.HResult & 0xffff) is 32 or 33 : e.HResult is 11 or 35)
                && (timing?.TickCount() ?? Environment.TickCount64) < deadline)
            {
                if (timing is null) { Thread.Sleep(20); }
                else { timing.Wait(); }
            }
        }
    }

    static IEnumerable<string> Files(string folder, bool launch) =>
        (Seen(Path.Combine(folder, "agents.head"), out _) is { } snapshot
            ? snapshot.Days.Where(n => n.StartsWith(launch ? "launches-" : "agents-", AuditSnapshot.Names)).Select(n => Path.Combine(folder, n))
            : Directory.EnumerateFiles(folder, $"{(launch ? "launches" : "agents")}-*.jsonl"))
            .Select(f => TryDay(Path.GetFileName(f).Replace("launches-", "agents-", StringComparison.Ordinal), out _)
                ? f : throw new IOException("the agent audit folder contains an invalid day name")).Order(StringComparer.Ordinal);

    // While a reader works on a snapshot, every read of a file directly in its folder on this thread reads the snapshot
    // instead of the disk; writers never enter one. Synchronous code only: the view is per thread.
    [ThreadStatic] static AuditSnapshot? view;
    internal static T Within<T>(AuditSnapshot snapshot, Func<T> read)
    {
        var outer = view;
        view = snapshot;
        try { return read(); }
        finally { view = outer; }
    }
    static AuditSnapshot? Seen(string path, out string name)
    {
        name = view?.NameOf(path) ?? "";
        return name.Length > 0 ? view : null;
    }
    static Stream OpenRead(string file) => Seen(file, out var name) is { } snapshot ? snapshot.Open(name) : File.OpenRead(file);
    static bool Exists(string file) => Seen(file, out var name) is { } snapshot ? snapshot.Exists(name) : File.Exists(file);
    static long LengthOf(string file) => Seen(file, out var name) is { } snapshot ? snapshot.Length(name) : new FileInfo(file).Length;
    static string ReadAllText(string file)
    {
        if (Seen(file, out var name) is not { } snapshot) { return File.ReadAllText(file); }
        using var reader = new StreamReader(snapshot.Open(name), Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
        return reader.ReadToEnd();
    }
    static IEnumerable<string> ReadLines(string file)
    {
        if (Seen(file, out var name) is not { } snapshot) { return File.ReadLines(file); }
        return Text(snapshot.Open(name));
        static IEnumerable<string> Text(Stream stream)
        {
            using var reader = new StreamReader(stream, Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
            while (reader.ReadLine() is { } line) { yield return line; }
        }
    }

    // #10743: the scan back to the last gated row could parse a whole day of ungated sends under the lock on every gated
    // append. A stream's newest day remembers its answer up to a length, trusted as the chain memo is: only while the day is
    // unchanged since it was stamped (same Stamp and length, the same line ending there), this host's own appends carrying
    // the stamp forward (AdvanceReads); only rows past the remembered length are scanned. The head is no floor: a lost head
    // write followed by an ungated append leaves a head whose sequence misses a gated row.
    sealed record GateMark(string Name, string Id, string Changed, long Stamped, long Length, byte[] Tail, long Sequence);
    static readonly Dictionary<string, GateMark> GateMarks = new(StringComparer.Ordinal);
    long LastGateSequence(string folder, bool launch, string? onlyFile = null)
    {
        var warned = false;
        var key = Path.GetFullPath(folder) + (launch ? "|launches" : "|agents");
        GateMark? mark = null;
        if (onlyFile is null) { lock (GateMarks) { mark = GateMarks.GetValueOrDefault(key); } }
        IEnumerable<string> selected = onlyFile is { } path ? new[] { path } : Files(folder, launch).Reverse();
        GateMark? newest = null;
        var result = 0L;
        var first = onlyFile is null;
        foreach (var file in selected)
        {
            using var stream = File.OpenRead(file);
            var end = stream.Length;
            var floor = 0L;
            if (first && end > 0 && Stamp(stream.SafeFileHandle) is { } stamp)
            {
                if (mark is { } m && m.Name == Path.GetFileName(file) && m.Id == stamp.Id && m.Stamped == end && m.Changed == stamp.Changed
                    && m.Length <= end && LastLine(stream, m.Length).AsSpan().SequenceEqual(m.Tail))
                { floor = m.Length; result = m.Sequence; }
                newest = new(Path.GetFileName(file), stamp.Id, stamp.Changed, end, end, LastLine(stream, end), 0);
            }
            first = false;
            var found = 0L;
            while (end > floor && found == 0)
            {
                var start = PreviousNewline(stream, end - 1) + 1;
                var bytes = new byte[checked((int)(end - start))];
                stream.Position = start;
                stream.ReadExactly(bytes);
                end = start;
                try
                {
                    using var doc = JsonDocument.Parse(bytes);
                    if (doc.RootElement.ValueKind == JsonValueKind.Object && doc.RootElement.TryGetProperty("gate", out var gate)
                        && gate.ValueKind == JsonValueKind.Object && gate.TryGetProperty("sequence", out var sequence)
                        && sequence.ValueKind == JsonValueKind.Number && sequence.TryGetInt64(out var value) && value > 0) { found = value; }
                }
                catch (JsonException)
                {
                    if (!warned) { warned = true; log("gate audit sequence scan skipped a malformed record; evidence remains incomplete"); }
                }
            }
            if (found > 0) { result = found; break; }
            if (floor > 0) { break; }
        }
        if (newest is not null) { lock (GateMarks) { if (GateMarks.Count >= 128) { GateMarks.Clear(); } GateMarks[key] = newest with { Sequence = result }; } }
        return result;
    }
    static string Hash(byte[] bytes) => Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();
    static bool CompleteObject(byte[] bytes)
    {
        var reader = new Utf8JsonReader(bytes, isFinalBlock: false, state: default);
        using var doc = JsonDocument.TryParseValue(ref reader, out var parsed) ? parsed : null;
        return doc is not null && doc.RootElement.ValueKind == JsonValueKind.Object
            && !reader.Read() && reader.BytesConsumed == bytes.Length;
    }

    static (string Hash, bool HasLine) TailHash(string? file, bool promoteTail = false)
    {
        if (file is null) { return (Genesis, false); }
        using var stream = OpenRead(file);
        var end = PreviousNewline(stream, stream.Length);
        stream.Position = end + 1;
        if (promoteTail && (stream.ReadByte() is '{' or ' ' or '\t' or '\r'))
        {
            var tail = new byte[checked((int)(stream.Length - end - 1))];
            stream.Position = end + 1;
            stream.ReadExactly(tail);
            if (CompleteObject(tail)) { return (Hash(tail), true); }
        }
        if (end < 0) { return (Genesis, false); }
        var start = PreviousNewline(stream, end) + 1;
        var bytes = new byte[checked((int)(end - start))];
        stream.Position = start;
        stream.ReadExactly(bytes);
        if (!CompleteObject(bytes)) { throw new IOException("the agent audit day ends with an incomplete terminated line"); }
        return (Hash(bytes), true);
    }

    // A day file's identity and the time of its last change, or null where either cannot be read, so its memo is never trusted.
    // Windows: volume, file index (its sequence half changes when a record is reused) and creation time, then last-write and
    // change time. Linux: device and inode, then mtime and ctime. ext4 hands a freed inode straight to the next new file, so a
    // day deleted and written again keeps its number (#10743, found on Linux CI); ctime, which no caller can set back, still
    // tells them apart, and so does Windows' change time, which an edit moves even when the write time is restored.
    internal static (string Id, string Changed)? Stamp(SafeFileHandle handle)
    {
        try
        {
            if (OperatingSystem.IsWindows())
            {
                return GetFileInformationByHandle(handle, out var info) && GetFileInformationByHandleEx(handle, 0, out var basic, (uint)Marshal.SizeOf<FileBasicInfo>())
                    ? ($"{info.VolumeSerialNumber:x8}:{info.FileIndexHigh:x8}{info.FileIndexLow:x8}:{info.CreationHigh:x8}{info.CreationLow:x8}",
                        $"{basic.LastWriteTime:x}:{basic.ChangeTime:x}") : null;
            }
            if (!OperatingSystem.IsLinux()) { return null; }
            // struct stat on x64 and arm64 alike: st_dev at 0, st_ino at 8, st_mtim at 88 and st_ctim at 104 (seconds, nanoseconds).
            var stat = new byte[256];
            if (FStat((int)handle.DangerousGetHandle(), stat) != 0) { return null; }
            long At(int offset) => BitConverter.ToInt64(stat, offset);
            return ($"{BitConverter.ToUInt64(stat, 0):x}:{BitConverter.ToUInt64(stat, 8):x}", $"{At(88)}.{At(96)}:{At(104)}.{At(112)}");
        }
        catch (Exception e) when (e is EntryPointNotFoundException or DllNotFoundException) { return null; }
    }

    // BY_HANDLE_FILE_INFORMATION: each FILETIME is two DWORDs, so nothing in it is padded.
    [StructLayout(LayoutKind.Sequential)]
    struct FileInformation
    {
        public uint FileAttributes, CreationLow, CreationHigh, AccessLow, AccessHigh, WriteLow, WriteHigh;
        public uint VolumeSerialNumber, FileSizeHigh, FileSizeLow, NumberOfLinks, FileIndexHigh, FileIndexLow;
    }

    [StructLayout(LayoutKind.Sequential)]
    struct FileBasicInfo
    {
        public long CreationTime, LastAccessTime, LastWriteTime, ChangeTime;
        public uint FileAttributes;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    static extern bool GetFileInformationByHandle(SafeFileHandle file, out FileInformation information);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    static extern bool GetFileInformationByHandleEx(SafeFileHandle file, int informationClass, out FileBasicInfo information, uint size);

    [DllImport("libc", EntryPoint = "fstat", SetLastError = true)]
    static extern int FStat(int descriptor, byte[] stat);

    static (string Id, string Changed)? StampOf(string file)
    {
        using var handle = File.OpenHandle(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        return Stamp(handle);
    }

    // As Advance, for the other memos the exact-match rule governs: the gate sequence mark and the projection's parsed prefix.
    // Each moves to the file as written only if it still described the file just before this host's own write.
    static void AdvanceReads(string folder, bool launch, string file, (string Id, string Changed)? before, long length)
    {
        if (before is not { } was) { return; }
        var after = StampOf(file) is { } now && now.Id == was.Id ? now : ((string Id, string Changed)?)null;
        var written = new FileInfo(file).Length;
        var key = Path.GetFullPath(folder) + (launch ? "|launches" : "|agents");
        lock (GateMarks)
        {
            if (GateMarks.TryGetValue(key, out var mark) && mark.Name == Path.GetFileName(file))
            {
                if (after is { } a && mark.Id == was.Id && mark.Changed == was.Changed && mark.Stamped == length)
                { GateMarks[key] = mark with { Changed = a.Changed, Stamped = written }; }
                else { GateMarks.Remove(key); }
            }
        }
        AuditCommands.Advance(folder, Path.GetFileName(file), was, length, after, written);
    }

    // Under the append lock, after this host appended to file: a memo that still matched the file just before the write now
    // describes the file as written, so the rows past its boundary are parsed next time and nothing before it is. A memo that
    // no longer matched stays as it was, and never matches again. What another writer changes between the write and the stamp
    // taken after it is blessed with the write: that window is this process's own, inside the lock.
    static void Advance(string folder, bool launch, string file, (string Id, string Changed)? before, long length)
    {
        if (before is null) { return; }
        var key = Path.GetFullPath(folder);
        var name = Path.GetFileName(file);
        lock (Proven)
        {
            if (!Proven.TryGetValue(key, out var streams) || !streams.TryGetValue(launch, out var known)
                || !known.TryGetValue(name, out var memo) || memo.Id != before.Value.Id || memo.Changed != before.Value.Changed
                || memo.Length != length) { return; }
            var after = StampOf(file);
            streams[launch] = after is { } now && now.Id == memo.Id
                ? known.SetItem(name, memo with { Length = new FileInfo(file).Length, Changed = now.Changed }) : known.Remove(name);
        }
    }

    // The SHA-256 of the line that ends at end (its LF included), for a chain memo's boundary.
    internal static byte[] LastLine(Stream stream, long end)
    {
        var start = PreviousNewline(stream, end - 1) + 1;
        stream.Position = start;
        using var sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        new Window(stream, end - start, sha).CopyTo(Stream.Null);
        return sha.GetHashAndReset();
    }

    static long PreviousNewline(Stream stream, long position)
    {
        Span<byte> buffer = stackalloc byte[4096];
        while (position > 0)
        {
            var count = (int)Math.Min(buffer.Length, position);
            stream.Position = position -= count;
            stream.ReadExactly(buffer[..count]);
            var index = buffer[..count].LastIndexOf((byte)'\n');
            if (index >= 0) { return position + index; }
        }
        return -1;
    }

    // The folder's DACL is inherited by new files, but a file already there can carry a looser one.
    [SupportedOSPlatform("windows")]
    internal static void NarrowFileWindows(string file)
    {
        var me = WindowsIdentity.GetCurrent().User!;
        var info = new FileInfo(file);
        var current = info.GetAccessControl(AccessControlSections.Access | AccessControlSections.Owner);
        var rules = current.GetAccessRules(true, true, typeof(SecurityIdentifier));
        if (current.AreAccessRulesProtected && me.Equals(current.GetOwner(typeof(SecurityIdentifier))) && rules.Count == 1
            && rules.Cast<FileSystemAccessRule>().Single().IdentityReference.Equals(me)) { return; }
        var security = new FileSecurity();
        security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
        security.AddAccessRule(new FileSystemAccessRule(me, FileSystemRights.FullControl, AccessControlType.Allow));
        security.SetOwner(me);
        info.SetAccessControl(security);
    }

    static string Cap(string? value, int max) => value is null ? "" : value.Length > max ? value[..max] : value;

    static bool EndsWithoutNewline(string file)
    {
        using var peek = Seen(file, out var name) is { } snapshot ? snapshot.Open(name) : new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        peek.Seek(-1, SeekOrigin.End);
        return peek.ReadByte() != '\n';
    }

    static string FileFor(DateTimeOffset day, bool launch) =>
        (launch ? "launches-" : "agents-") + day.UtcDateTime.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) + ".jsonl";

    static bool TryDay(string name, out DateTime day)
    {
        day = default;
        return name.StartsWith("agents-", StringComparison.Ordinal) && name.EndsWith(".jsonl", StringComparison.Ordinal)
            && DateTime.TryParseExact(name[7..^6], "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out day);
    }

    internal int Archive(DateTimeOffset now)
    {
        lock (gate)
        {
            var folder = Path.Combine(profile, FolderName);
            if (!HasHeads(folder)) { throw new IOException("missing durable audit head"); }
            using var held = Lock(folder);
            // A pending rotation retires these bytes: finish it before any day moves.
            Resume(folder);
            foreach (var launch in new[] { false, true })
            {
                if (Files(folder, launch).Any() && ReadHead(folder, launch) is null
                    || Continuity(profile, launch, log) != "none")
                { throw new IOException("audit evidence is incomplete"); }
            }
            return Retain(folder, now, archive: true);
        }
    }

    // Files older than KeepDays go, then the oldest until the rest fit, and the one being written
    // is never a candidate. The age cutoff never runs ahead of the newest earlier file by more
    // than a day, so a clock that jumped forward can't age out the whole history. Deleting stops
    // at the first file that can't be deleted, so newer days are never lost while an older one stays.
    // A run is ACTIVE when any row carries its run id and no gate.seal row for it exists; a run unsealed this long is counted as abandoned
    // (counted and shown only, never expired here). A row whose run or seal cannot be read, or a file that cannot be read, holds its day.
    static readonly TimeSpan AbandonedAfter = TimeSpan.FromDays(7);
    sealed record ActiveRuns(int Active, int Abandoned, HashSet<string> Held);
    static bool Member(JsonElement element, string name, out JsonElement value)
    {
        foreach (var property in element.EnumerateObject()) { if (string.Equals(property.Name, name, StringComparison.OrdinalIgnoreCase)) { value = property.Value; return true; } }
        value = default;
        return false;
    }
    // The case-insensitive reader keeps the last of duplicate "action" aliases; any alias naming the batch op is batch evidence.
    static bool BatchRow(JsonElement row) => row.ValueKind == JsonValueKind.Object && row.EnumerateObject().Any(p => p.Name.Equals("action", StringComparison.OrdinalIgnoreCase) && p.Value.ValueKind == JsonValueKind.String && string.Equals(p.Value.GetString(), FleetEndBatch.Op, StringComparison.OrdinalIgnoreCase));
    // Said when it changes, not on every append (Retain runs after each one).
    string? runsSaid;
    void SayOnce(string line)
    {
        if (runsSaid != line) { runsSaid = line; log(line); }
    }
    ActiveRuns ScanRuns(string folder, DateTimeOffset now)
    {
        var days = new Dictionary<Guid, HashSet<string>>();
        var newest = new Dictionary<Guid, DateTimeOffset>();
        var sealedRuns = new HashSet<Guid>();
        var unreadable = new HashSet<string>(StringComparer.Ordinal);
        foreach (var launch in new[] { false, true })
        {
            foreach (var file in Files(folder, launch))
            {
                var name = Path.GetFileName(file);
                try
                {
                    foreach (var line in File.ReadLines(file).Where(l => l.Length > 0))
                    {
                        try
                        {
                            using var doc = JsonDocument.Parse(line);
                            // Batch bindings never expire, including refusals without a single-stop intent.
                            if (BatchRow(doc.RootElement)) { unreadable.Add(name); batchDays.Add(name); }
                            // The reader's own rules (Web defaults) match property names whatever their letter case, so this does too.
                            if (!Member(doc.RootElement, "gate", out var gate)) { continue; }
                            if (gate.ValueKind != JsonValueKind.Object || !Member(gate, "run", out var id) || !id.TryGetGuid(out var run)) { unreadable.Add(name); continue; }
                            if (run == Guid.Empty) { continue; }
                            (days.TryGetValue(run, out var set) ? set : days[run] = new(StringComparer.Ordinal)).Add(name);
                            var at = Member(doc.RootElement, "at", out var when) && when.TryGetDateTimeOffset(out var parsed) ? parsed : now;
                            if (!newest.TryGetValue(run, out var seen) || at > seen) { newest[run] = at; }
                            // Any gate.seal control row for the run ends it, whatever its outcome (sealed or invalidated: a new run is needed either way).
                            if (Member(gate, "phase", out var phase) && phase.GetString() == "control"
                                && Member(doc.RootElement, "action", out var action) && action.GetString() == "gate.seal") { sealedRuns.Add(run); }
                        }
                        catch (Exception e) when (e is JsonException or InvalidOperationException or FormatException) { unreadable.Add(name); }
                    }
                }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException) { unreadable.Add(name); }
            }
        }
        var active = days.Keys.Where(r => !sealedRuns.Contains(r)).ToArray();
        var held = new HashSet<string>(unreadable, StringComparer.Ordinal);
        foreach (var run in active) { held.UnionWith(days[run]); }
        return new(active.Length, active.Count(r => now - newest[r] > AbandonedAfter), held);
    }

    // chainProven: the caller's Continuity of the agents stream, under this lock just before it wrote one row of its own, was
    // "none", which needs both a clean head and an intact chain.
    int Retain(string folder, DateTimeOffset now, bool archive = false, long incoming = 0, bool ageOnly = false, bool chainProven = false)
    {
        var expected = ReadHead(folder, false);
        // The profile answer: a break in either stream holds retention, as when one head carried both (#7041 A2). The launches stream
        // is asked live, as Compact does: its head stores a break only on its next append.
        if (expected is not null && (!chainProven && HeadFault(folder, false) == "coverage-break" || Continuity(profile, true, log) == "coverage-break"
            || !chainProven && !VerifyProfile(profile, false, log, chainOnly: true).Intact))
        { log("agent audit retention skipped: coverage-break or unverifiable chain"); return 0; }
        var today = now.UtcDateTime.Date;
        var files = new List<(DateTime Day, FileInfo Info)>();
        foreach (var f in new DirectoryInfo(folder).EnumerateFiles("agents-*.jsonl"))
        {
            if (TryDay(f.Name, out var day)) { files.Add((day, f)); }
            else { throw new IOException("the agent audit folder contains an invalid day name"); }
        }
        files.Sort((a, b) => a.Day.CompareTo(b.Day));
        // A future-dated file (clock stepped back) is never deleted, so it must not count or it would wipe every real day.
        var total = files.Where(f => f.Day <= today).Sum(f => f.Info.Length) + incoming;
        var earlier = files.Where(f => f.Day < today).Select(f => f.Day).DefaultIfEmpty(today).Max();
        var anchor = earlier.AddDays(1) < today ? earlier.AddDays(1) : today;
        var count = 0;
        // Read only once a day is a candidate: most appends have nothing to retire.
        ActiveRuns? scanned = null;
        Dictionary<string, System.Text.Json.Nodes.JsonObject[]>? days = null;
        foreach (var (day, info) in files)
        {
            if (day >= today) { break; }
            if (day > anchor.AddDays(-KeepDays) && (ageOnly || archive || total <= maxBytes)) { break; }
            if (batchDays.Contains(info.Name)) { SayOnce($"agent audit retention kept {info.Name}: it holds batch replay evidence"); break; }
            // Quota pressure keeps grant-required history; age expiry retires it and grants then refuse as AuditIncomplete.
            var grantHold = grantHistory && day > anchor.AddDays(-KeepDays);
            if (expected is not null && !archive && (reservations is null ||
                reservations.Keys.Any(k => !LaunchAction(k.Item1)) || grantHold && gatedDays.Contains(info.FullName)))
            { SayOnce($"agent audit retention kept {info.Name}: it holds reserved or grant-required evidence"); break; }
            if (expected is not null && !archive && !ClassifiedDay(info.FullName))
            {
                SayOnce($"agent audit retention kept {info.Name}: it holds unknown or incomplete evidence");
                break;
            }
            // Active-run evidence never leaves the live files (#2971): not deleted and not archived. Stopping here keeps the oldest-first order.
            var runs = scanned ??= ScanRuns(folder, now);
            if (runs.Active > 0) { SayOnce($"agent audit: {runs.Active} active gate run(s), {runs.Abandoned} abandoned (no seal after {AbandonedAfter.TotalDays:0} days); none is expired"); }
            if (runs.Held.Contains(info.Name)) { SayOnce($"agent audit retention kept {info.Name}: it holds rows of an active gate run or unreadable/batch replay evidence ({runs.Active} active, {runs.Abandoned} abandoned)"); break; }
            if (expected is not null && !archive)
            {
                try { days ??= Rows(files.Select(f => f.Info.FullName).ToArray()); }
                catch (Exception e) when (e is System.Text.Json.JsonException or ArgumentException or InvalidOperationException)
                { SayOnce("agent audit retention kept partial or unclassifiable evidence"); break; }
                if (!Retirable(info.FullName, days[info.FullName], grantHold, runs.Held, now))
                { SayOnce($"agent audit retention kept {info.Name}: it holds required or unknown evidence"); break; }
            }
            var size = info.Length;
            string? destination = null;
            if (archive)
            {
                var archiveFolder = PrivateFolder.Ensure(Path.Combine(folder, "archive"), "the audit archive", "nothing is archived");
                destination = Path.Combine(archiveFolder, info.Name);
                if (Path.Exists(destination)) { throw new IOException("audit archive destination already exists"); }
            }
            if (expected is not null)
            {
                var next = files.Where(f => f.Day > day).Select(f => f.Info).FirstOrDefault();
                if (next is null) { break; }
                var removed = LastGateSequence(folder, false, info.FullName);
                var nextHash = Hash(Encoding.UTF8.GetBytes(File.ReadLines(next.FullName).First()));
                expected = expected with { Root = next.Name, RootSha256 = nextHash,
                    AdoptedPrefix = RetireAdoptedPrefix(folder, expected, info.Name, next.Name, nextHash),
                    RetiringRoot = info.Name, RetainedThrough = Math.Max(expected.RetainedThrough, removed), Sequence = Math.Max(expected.Sequence, removed) };
                // Commit the exact authorized retirement before removing evidence; a crash may leave this one file present.
                SaveHead(folder, false, expected);
            }
            if (destination is null) { info.Delete(); }
            else { File.Move(info.FullName, destination); }
            if (expected is not null) { expected = expected with { RetiringRoot = null }; SaveHead(folder, false, expected); }
            total -= size;
            reservationStamp = null;
            count++;
        }
        return count;
    }
}
