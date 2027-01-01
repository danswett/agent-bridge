using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using AgentBridge.Host.Delivery.Staging;

namespace AgentBridge.Host;

public sealed partial class AgentAuditLog
{
    const string CheckpointAction = "audit.checkpoint";
    sealed record Coverage(string Root, string SourceSha256, string PreviousSha256, string Mac);
    sealed record Compaction(string File, string Sha256, Head Head, Head From, string Mac);
    static string CompactionFile(string folder) => Path.Combine(folder, "compaction.pending");
    static string CompactionImage(string folder) => Path.Combine(folder, "compaction.image");
    internal Action<int>? CompactionStep { get; init; }
    internal int ReservationScans { get; private set; }
    Dictionary<(string, Guid), long>? reservations;
    string? reservationStamp;
    bool grantHistory;
    HashSet<string> gatedDays = new(StringComparer.Ordinal);
    // Include uncheckpointed durable bytes, not just the head sequence.
    static string ReservationStamp(string folder) => string.Join("|", Streams.Select(s => $"{ReadHead(folder, s)?.Sequence}:" +
        string.Join(",", Files(folder, s).Select(f => $"{Path.GetFileName(f)}={new FileInfo(f).Length}"))));
    static long PayloadBytes(string folder, bool launch) => new DirectoryInfo(folder)
        .EnumerateFiles((launch ? "launches-" : "agents-") + "*.jsonl", SearchOption.AllDirectories).Sum(f => f.Length);

    static bool Known(JsonObject row) => row.All(p => p.Key is "at" or "direction" or "request" or "principal" or "chain" or
        "action" or "target" or "outcome" or "reason" or "dataSha256" or "textLength" or "v" or "previousSha256" or
        "previousTailIncomplete" or "gate" or "grant" or "roleAuthorization" or "coverage" or "files") &&
        (row["previousTailIncomplete"] is null || row["previousTailIncomplete"] is JsonValue marker &&
            marker.TryGetValue<bool>(out var incomplete) && !incomplete) &&
        (row["coverage"] is not JsonObject proof || proof.All(p => p.Key is "root" or "sourceSha256" or "previousSha256" or "mac")) &&
        // Read before any host writes it (#8059 writes `files` on agent.send rows), so a rollback still retires those days.
        (row["files"] is null || row["files"] is JsonArray sent && sent.All(f => f is JsonObject file && file.All(p => p.Key is "name" or "size" or "sha256")));

    static bool Has(JsonObject row, string name) => row.Any(p => p.Value is not null && p.Key.Equals(name, StringComparison.OrdinalIgnoreCase));
    static bool Has(JsonElement row, string name) => Member(row, name, out var value) && value.ValueKind != JsonValueKind.Null;
    static bool Gated(JsonObject row) => Has(row, "gate") || Has(row, "grant") || Has(row, "roleAuthorization");
    static bool GrantRow(JsonObject row) => Has(row, "grant") || row.Any(p => p.Key.Equals("action", StringComparison.OrdinalIgnoreCase) &&
        p.Value is JsonValue v && v.TryGetValue<string>(out var a) && a.StartsWith("grant.", StringComparison.OrdinalIgnoreCase));

    bool Retirable(string file, JsonObject[] rows, bool grants, HashSet<string> held, DateTimeOffset now) =>
        reservations is not null && !reservations.Keys.Any(k => !LaunchAction(k.Item1)) && TryDay(Path.GetFileName(file), out var day) &&
        day < now.UtcDateTime.Date && !held.Contains(Path.GetFileName(file)) && !batchDays.Contains(Path.GetFileName(file)) &&
        rows.All(Classified) && !(grants && rows.Any(Gated));

    static Dictionary<string, JsonObject[]> Rows(string[] files) => files.ToDictionary(file => file, file => File.ReadLines(file).Skip(1)
        .Select(raw => JsonNode.Parse(raw) as JsonObject ?? throw new JsonException("invalid audit row")).ToArray());

    // fleet.find is a roster read like fleet.list: no longer written (#10743), but a host's retained days still hold its rows.
    static bool Optional(JsonObject row) => Known(row) && !Gated(row) &&
        row["action"] is JsonValue action && action.TryGetValue<string>(out var name) &&
        (name is "agent.send" or "agent.reply" or "send" or "fleet.list" or "fleet.find" or "agent.renew" or "lookup" && row["coverage"] is null ||
            name == CheckpointAction && row["coverage"] is JsonObject);

    static bool Classified(JsonObject row) => Known(row) && (Optional(row) ||
        row["action"] is JsonValue action && action.TryGetValue<string>(out var name) &&
        name is "session.stop" or "session.answer" or "session.queue.action" or "gate.start" or "gate.pause" or "gate.reset" or "gate.seal" or
            "push" or "audit_write_failed" or "fleet.resume" or "fleet.limit.raise" or "fleet.launch.cap" or
            "scripts.admit" or "scripts.finished" or "scripts.add" or "scripts.revoke" or
            "scripts.grant-fleet" or "scripts.revoke-fleet" or
            "grant.issue" or "grant.revoke" or "grant.reserve" or "grant.update");

    readonly Dictionary<string, (long Length, DateTime Write)> unclassifiedDays = [];
    bool ClassifiedDay(string file)
    {
        var info = new FileInfo(file);
        var stamp = (info.Length, info.LastWriteTimeUtc);
        if (unclassifiedDays.TryGetValue(file, out var held) && held == stamp) { return false; }
        bool classified;
        try
        {
            classified = File.ReadLines(file).Skip(1).All(raw => JsonNode.Parse(raw) is JsonObject row && Classified(row));
        }
        catch (Exception e) when (e is JsonException or ArgumentException or InvalidOperationException) { classified = false; }
        if (!classified) { unclassifiedDays[file] = stamp; }
        return classified;
    }

    static bool LaunchAction(string action) => action is "session.launch" or "fleet.role.accounting";

    long CompletionReserve(string folder, Line incoming)
    {
        var stamp = ReservationStamp(folder);
        if (reservations is null || stamp != reservationStamp)
        {
            ReservationScans++;
            var found = new Dictionary<(string, Guid), long>();
            var gated = new HashSet<string>(StringComparer.Ordinal);
            var grants = false;
            foreach (var file in HasHeads(folder) ? Streams.SelectMany(s => Files(folder, s)) : [])
            foreach (var raw in File.ReadLines(file))
            {
                JsonDocument doc;
                try { doc = JsonDocument.Parse(raw); }
                catch (JsonException) { log("audit reservations skipped a fragment; evidence remains incomplete"); continue; }
                using (doc)
                {
                    var root = doc.RootElement;
                    if (root.ValueKind != JsonValueKind.Object) { continue; }
                    if (Has(root, "gate") || Has(root, "grant") || Has(root, "roleAuthorization")) { gated.Add(file); }
                    grants |= Has(root, "grant") || Member(root, "action", out var kind) && kind.ValueKind == JsonValueKind.String &&
                        kind.GetString()!.StartsWith("grant.", StringComparison.OrdinalIgnoreCase);
                    if (!Member(root, "gate", out var value) || value.ValueKind != JsonValueKind.Object) { continue; }
                    var metadata = value.Deserialize<GateAuditMetadata>(Json) ?? throw new IOException("invalid audit reservation");
                    if (!Member(doc.RootElement, "action", out var action) || !Member(doc.RootElement, "outcome", out var outcome))
                    { throw new IOException("invalid audit reservation"); }
                    Reserve(found, action.GetString()!, metadata, outcome.GetString()!, Encoding.UTF8.GetByteCount(raw));
                }
            }
            reservations = found; reservationStamp = stamp; grantHistory = grants; gatedDays = gated;
        }
        var unresolved = new Dictionary<(string, Guid), long>(reservations);
        Reserve(unresolved, incoming.Action, incoming.Gate, incoming.Outcome, JsonSerializer.SerializeToUtf8Bytes(incoming, Json).Length);
        return unresolved.Where(p => LaunchAction(p.Key.Item1) == LaunchAction(incoming.Action)).Sum(p => p.Value);
    }

    static void Reserve(Dictionary<(string, Guid), long> into, string action, GateAuditMetadata? gate, string outcome, long bytes)
    {
        if (gate is { Phase: "intent" }) { into[(action, gate.Operation)] = bytes * 2 + 4096; }
        // A terminal that GateAuditProjection still reads as unresolved spends only its own allowance.
        else if (gate is { Phase: "terminal" } && into.TryGetValue((action, gate.Operation), out var left))
        { if (outcome is "attempted" or "reserved" or "unconfirmed") { into[(action, gate.Operation)] = Math.Max(0, left - bytes - 1); } else { into.Remove((action, gate.Operation)); } }
    }

    void RememberReservation(string folder, string file, Line line)
    {
        if (reservations is null) { return; }
        grantHistory |= line.Grant is not null || line.Action.StartsWith("grant.", StringComparison.OrdinalIgnoreCase);
        if (line.Gate is not null || line.Grant is not null || line.RoleAuthorization is not null) { gatedDays.Add(file); }
        if (line.Gate is { } metadata) { Reserve(reservations, line.Action, metadata, line.Outcome, JsonSerializer.SerializeToUtf8Bytes(line, Json).Length); }
        reservationStamp = ReservationStamp(folder);
    }

    string Mac<T>(T value, string domain) => DeviceKey is { } key
        ? Convert.ToHexString(DeviceMacFile.Mac(JsonSerializer.SerializeToUtf8Bytes(value, Json), key, Encoding.UTF8.GetBytes(domain)))
        : throw new IOException("audit compaction requires the device key");

    static bool CoverageValid(Coverage proof, string previous, string root, AgentBridge.Transport.P256KeyPair key)
    {
        if (proof is not { Mac.Length: 64, SourceSha256.Length: 64 }) { return false; }
        var expected = Convert.ToHexString(DeviceMacFile.Mac(JsonSerializer.SerializeToUtf8Bytes(proof with { Mac = "" }, Json),
            key, "agent-bridge audit coverage v1"u8));
        return proof.PreviousSha256 == previous && proof.Root == root &&
            proof.SourceSha256 is { Length: 64 } digest && digest.All(char.IsAsciiHexDigit) &&
            CryptographicOperations.FixedTimeEquals(Encoding.ASCII.GetBytes(expected), Encoding.ASCII.GetBytes(proof.Mac));
    }

    // #10743: a compaction that freed nothing (no optional rows, nothing retirable, a chain it cannot vouch for) ran again,
    // with its whole-history verify and parse under the audit lock, on every later append that was then refused for quota.
    // Only a compaction that verified the history and then found nothing to free is remembered: its answer is kept while every
    // payload file and both heads are unchanged (FutileKey), the day and the grant hold too, and an append needing at least as
    // much room cannot fare better. A compaction that stopped before that
    // decision (no key, a fault, a check that could not read the files) is never remembered, so the next append tries again.
    (string Stamp, DateTime Day, bool Grant, long Required)? futile;
    void CompactUnlessFutile(string folder, DateTimeOffset now, long required, bool grant)
    {
        var stamp = FutileKey(folder);
        if (stamp is not null && futile is { } f && f.Stamp == stamp && f.Day == now.UtcDateTime.Date && (grant || !f.Grant) && required >= f.Required) { return; }
        futile = null;
        if (Compact(folder, now, required, grant) && stamp is not null) { futile = (stamp, now.UtcDateTime.Date, grant, required); }
    }

    // Both heads in full and every payload file's identity, change time and length (archived and retired copies too), so a
    // same-size rewrite is a change (#10754 review); null, and nothing remembered, when any stamp cannot be read.
    static string? FutileKey(string folder)
    {
        var key = new StringBuilder();
        foreach (var launch in Streams) { key.Append(File.Exists(HeadFile(folder, launch)) ? File.ReadAllText(HeadFile(folder, launch)) : "-").Append('|'); }
        foreach (var file in Directory.EnumerateFiles(folder, "*.jsonl", SearchOption.AllDirectories).Order(StringComparer.Ordinal))
        {
            (string Id, string Changed)? stamp;
            try { stamp = StampOf(file); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return null; }
            if (stamp is not { } s) { return null; }
            key.Append(Path.GetRelativePath(folder, file)).Append('=').Append(s.Id).Append(':').Append(s.Changed).Append(':').Append(new FileInfo(file).Length).Append('|');
        }
        return key.ToString();
    }

    // True only when it read and verified the whole history and found nothing it may free.
    bool Compact(string folder, DateTimeOffset now, long required, bool grant)
    {
        // The profile answer: compaction waits for both streams, as when one head carried both (#7041 A2).
        if (DeviceKey is null || ReadHead(folder, false) is not { Fault: "none" } head || Continuity(profile, true, log) != "none" ||
            VerifyProfile(profile, false, log, key: DeviceKey) is not (true, false)) { return false; }
        var emptyAdoption = head.Adopted && head.AdoptedGatedRows == 0 && head.AdoptedPrefix is { } adopted &&
            TryCountAdoptedRows(folder, false, adopted, out var count) && count == 0;
        var files = Files(folder, false).ToArray();
        var name = FileFor(now, false);
        if (files.Length == 0 || StringComparer.Ordinal.Compare(Path.GetFileName(files[^1]), name) > 0) { return false; }
        var header = File.ReadLines(files[0]).First();
        Dictionary<string, JsonObject[]> days;
        try { days = Rows(files); }
        catch (JsonException) { log("audit compaction skipped: partial evidence"); return false; }
        var grants = grant || days.Values.SelectMany(r => r).Any(GrantRow);
        var retired = new HashSet<string>(StringComparer.Ordinal);
        var held = ScanRuns(folder, now).Held;
        var source = Measure(files);
        var otherBytes = PayloadBytes(folder, false) - source.Length;
        var rootHash = Hash(Encoding.UTF8.GetBytes(header));
        while (true)
        {
            var previous = rootHash;
            using var image = new MemoryStream();
            void Write(string line) { image.Write(Encoding.UTF8.GetBytes(line + "\n")); }
            Write(header);
            foreach (var row in files.Where(f => !retired.Contains(f)).SelectMany(f => days[f]).Where(row => !Optional(row)))
            {
                row["previousSha256"] = previous;
                if (row["coverage"] is JsonObject covered)
                {
                    var retained = covered.Deserialize<Coverage>(Json)! with { PreviousSha256 = previous, Mac = "" };
                    var mac = Mac(retained, "agent-bridge audit coverage v1");
                    foreach (var field in covered.Select(p => p.Key).Where(k => k.Equals("previousSha256", StringComparison.OrdinalIgnoreCase)).ToArray()) { covered[field] = previous; }
                    foreach (var field in covered.Select(p => p.Key).Where(k => k.Equals("mac", StringComparison.OrdinalIgnoreCase)).ToArray()) { covered[field] = mac; }
                }
                var raw = row.ToJsonString(Json);
                Write(raw);
                previous = Hash(Encoding.UTF8.GetBytes(raw));
            }
            var proof = new Coverage(rootHash, source.Sha256, previous, "");
            proof = proof with { Mac = Mac(proof, "agent-bridge audit coverage v1") };
            var checkpoint = new Line(now, "local", Guid.NewGuid().ToString(), "host:local", [], CheckpointAction,
                "profile", "compacted", "", null, null, PreviousSha256: previous, Coverage: proof);
            var last = JsonSerializer.Serialize(checkpoint, Json);
            Write(last);
            // #10743: compaction re-verifies and rewrites the whole history, so it frees room down to a low-water mark (a
            // quarter of the cap below it) where retirable days allow, and the appends after it do not cross the cap again
            // at once. Days that cannot be retired stay; the image is still written once it fits under the cap.
            if (image.Length > maxBytes - otherBytes - required - maxBytes / 4)
            {
                var file = files.FirstOrDefault(f => !retired.Contains(f));
                if (file is not null && Retirable(file, days[file], grants, held, now)) { retired.Add(file); continue; }
                if (image.Length > maxBytes - otherBytes - required) { return true; }
            }
            if (image.Length >= source.Length) { return true; }
            var data = image.ToArray();
            var next = head with { Root = name, RootSha256 = rootHash, Tail = name,
                TailSha256 = Hash(Encoding.UTF8.GetBytes(last)), Length = data.Length, RetiringRoot = null,
                RetainedThrough = retired.Select(f => LastGateSequence(folder, false, f)).Append(head.RetainedThrough).Max(),
                AdoptedPrefix = emptyAdoption ? new("", "", "", "", 0, 0, Empty: true) : head.AdoptedPrefix };
            var plan = new Compaction(name, Hash(data), next, head, "");
            plan = plan with { Mac = Mac(plan, "agent-bridge audit compaction v1") };
            Durable(CompactionImage(folder), stream => stream.Write(data));
            CompactionStep?.Invoke(0);
            Durable(CompactionFile(folder), stream => stream.Write(JsonSerializer.SerializeToUtf8Bytes(plan, Json)));
            CompactionStep?.Invoke(1);
            FinishCompaction(folder);
            reservations = null;
            return false;
        }
    }

    void FinishCompaction(string folder)
    {
        if (!File.Exists(CompactionFile(folder)))
        {
            File.Delete(CompactionImage(folder)); File.Delete(CompactionImage(folder) + ".new");
            File.Delete(CompactionFile(folder) + ".new");
            return;
        }
        var plan = JsonSerializer.Deserialize<Compaction>(File.ReadAllBytes(CompactionFile(folder)), Json)
            ?? throw new IOException("missing audit compaction plan");
        if (plan is not { File: not null, Sha256.Length: 64, Mac.Length: 64, Head: not null, From: not null } ||
            !TryDay(plan.File, out _) || plan.Head.Root != plan.File || plan.Head.Tail != plan.File ||
            plan.Sha256.Length != 64 || !CryptographicOperations.FixedTimeEquals(Encoding.ASCII.GetBytes(plan.Mac),
                Encoding.ASCII.GetBytes(Mac(plan with { Mac = "" }, "agent-bridge audit compaction v1"))))
        { throw new IOException("audit compaction plan cannot be verified"); }
        var current = ReadHead(folder, false);
        if (current != plan.From && current != plan.Head) { throw new IOException("audit compaction plan is stale"); }
        var target = Path.Combine(folder, plan.File);
        var staged = CompactionImage(folder);
        if (File.Exists(staged))
        {
            if (Hash(File.ReadAllBytes(staged)) != plan.Sha256) { throw new IOException("audit compaction image changed"); }
            // Not a replacing move: Windows refuses one onto a day a snapshot reader holds open, while a delete succeeds and,
            // with POSIX delete semantics (NTFS, Windows 10 1809 on), frees the name at once. Without them the move fails and
            // the plan stays pending until the reader closes. The staged image stays until it is moved, so a crash between
            // the two still resumes here.
            File.Delete(target);
            File.Move(staged, target);
        }
        else if (!File.Exists(target) || Hash(File.ReadAllBytes(target)) != plan.Sha256)
        { throw new IOException("audit compaction image is missing"); }
        CompactionStep?.Invoke(2);
        SaveHead(folder, false, plan.Head);
        foreach (var file in Files(folder, false).Where(f => f != target &&
            StringComparer.Ordinal.Compare(Path.GetFileName(f), plan.File) < 0).ToArray()) { File.Delete(file); }
        CompactionStep?.Invoke(3);
        File.Delete(CompactionFile(folder));
    }
}
