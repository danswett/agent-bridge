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
    long reservationSequence = -1;

    static long PayloadBytes(string folder, bool launch) => new DirectoryInfo(folder)
        .EnumerateFiles((launch ? "launches-" : "agents-") + "*.jsonl", SearchOption.AllDirectories).Sum(f => f.Length);

    static bool Optional(JsonObject row) => row.All(p => p.Key is "at" or "direction" or "request" or "principal" or "chain" or
        "action" or "target" or "outcome" or "reason" or "dataSha256" or "textLength" or "v" or "previousSha256" or
        "previousTailIncomplete" or "gate" or "grant" or "roleAuthorization") &&
        row["previousTailIncomplete"]?.GetValue<bool>() != true &&
        !row.Any(p => p.Value is not null &&
        (p.Key.Equals("gate", StringComparison.OrdinalIgnoreCase) || p.Key.Equals("grant", StringComparison.OrdinalIgnoreCase) ||
            p.Key.Equals("roleAuthorization", StringComparison.OrdinalIgnoreCase))) &&
        row["action"]?.GetValue<string>() is "agent.send" or "agent.reply" or "send";

    long CompletionReserve(string folder, Line incoming)
    {
        var sequence = Math.Max(ReadHead(folder, false)?.Sequence ?? 0, ReadHead(folder, true)?.Sequence ?? 0);
        if (reservations is null || sequence != reservationSequence)
        {
            ReservationScans++;
            var found = new Dictionary<(string, Guid), long>();
            foreach (var raw in HasHeads(folder) ? Streams.SelectMany(s => Files(folder, s)).SelectMany(File.ReadLines) : [])
            {
                JsonDocument doc;
                try { doc = JsonDocument.Parse(raw); }
                catch (JsonException) { log("audit reservations skipped a fragment; evidence remains incomplete"); continue; }
                using (doc)
                {
                    if (doc.RootElement.ValueKind != JsonValueKind.Object ||
                        !Member(doc.RootElement, "gate", out var value) || value.ValueKind != JsonValueKind.Object) { continue; }
                    var metadata = value.Deserialize<GateAuditMetadata>(Json) ?? throw new IOException("invalid audit reservation");
                    Reserve(found, doc.RootElement.GetProperty("action").GetString()!, metadata,
                        doc.RootElement.GetProperty("outcome").GetString()!, Encoding.UTF8.GetByteCount(raw));
                }
            }
            reservations = found; reservationSequence = sequence;
        }
        var unresolved = new Dictionary<(string, Guid), long>(reservations);
        Reserve(unresolved, incoming.Action, incoming.Gate, incoming.Outcome, JsonSerializer.SerializeToUtf8Bytes(incoming, Json).Length);
        return unresolved.Values.Sum();
    }

    static void Reserve(Dictionary<(string, Guid), long> into, string action, GateAuditMetadata? gate, string outcome, long bytes)
    {
        if (gate is { Phase: "intent" }) { into[(action, gate.Operation)] = bytes * 2 + 4096; }
        else if (gate is { Phase: "terminal" } && outcome != "unconfirmed") { into.Remove((action, gate.Operation)); }
    }

    void RememberReservation(Line line)
    {
        if (line.Gate is not { } metadata || reservations is null) { return; }
        Reserve(reservations, line.Action, metadata, line.Outcome, JsonSerializer.SerializeToUtf8Bytes(line, Json).Length);
        reservationSequence = metadata.Sequence;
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

    void Compact(string folder, DateTimeOffset now)
    {
        if (DeviceKey is null || ReadHead(folder, false) is not { Fault: "none" } head ||
            VerifyProfile(profile, false, log, key: DeviceKey) is not (true, false)) { return; }
        var files = Files(folder, false).ToArray();
        var name = FileFor(now, false);
        if (files.Length == 0 || StringComparer.Ordinal.Compare(Path.GetFileName(files[^1]), name) > 0) { return; }
        var header = File.ReadLines(files[0]).First();
        JsonObject[] rows;
        try { rows = files.SelectMany(file => File.ReadLines(file).Skip(1)).Select(raw => JsonNode.Parse(raw)!.AsObject()).ToArray(); }
        catch (JsonException) { log("audit compaction skipped: partial evidence"); return; }
        if (!rows.Any(Optional)) { return; }
        var source = Measure(files);
        var rootHash = Hash(Encoding.UTF8.GetBytes(header));
        var previous = rootHash;
        using var image = new MemoryStream();
        void Write(string line) { image.Write(Encoding.UTF8.GetBytes(line + "\n")); }
        Write(header);
        foreach (var row in rows.Where(row => !Optional(row) && !(row["action"]!.GetValue<string>() == CheckpointAction &&
            row["coverage"] is not null && row.Count(p => p.Key.Equals("action", StringComparison.OrdinalIgnoreCase)) == 1)))
        {
            row["previousSha256"] = previous;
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
        if (image.Length >= source.Length || image.Length > maxBytes - PayloadBytes(folder, false) + source.Length) { return; }
        var data = image.ToArray();
        var next = head with { Root = name, RootSha256 = rootHash, Tail = name,
            TailSha256 = Hash(Encoding.UTF8.GetBytes(last)), Length = data.Length, RetiringRoot = null };
        var plan = new Compaction(name, Hash(data), next, head, "");
        plan = plan with { Mac = Mac(plan, "agent-bridge audit compaction v1") };
        Durable(CompactionImage(folder), stream => stream.Write(data));
        CompactionStep?.Invoke(0);
        Durable(CompactionFile(folder), stream => stream.Write(JsonSerializer.SerializeToUtf8Bytes(plan, Json)));
        CompactionStep?.Invoke(1);
        FinishCompaction(folder);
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
            File.Move(staged, target, true);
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
