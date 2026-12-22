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
    static bool Gated(JsonObject row) => Has(row, "gate") || Has(row, "grant") || Has(row, "roleAuthorization");

    static Dictionary<string, JsonObject[]> Rows(string[] files) => files.ToDictionary(file => file, file => File.ReadLines(file).Skip(1)
        .Select(raw => JsonNode.Parse(raw) as JsonObject ?? throw new JsonException("invalid audit row")).ToArray());

    static bool Optional(JsonObject row) => Known(row) && !Gated(row) &&
        row["action"] is JsonValue action && action.TryGetValue<string>(out var name) &&
        (name is "agent.send" or "agent.reply" or "send" or "fleet.list" or "review.read" or "agent.renew" or "lookup" && row["coverage"] is null ||
            name == CheckpointAction && row["coverage"] is JsonObject);

    readonly Dictionary<string, (long Length, DateTime Write)> unclassifiedDays = [];
    bool ClassifiedDay(string file)
    {
        var info = new FileInfo(file);
        var stamp = (info.Length, info.LastWriteTimeUtc);
        if (unclassifiedDays.TryGetValue(file, out var held) && held == stamp) { return false; }
        bool classified;
        try
        {
            classified = File.ReadLines(file).Skip(1).All(raw =>
                JsonNode.Parse(raw) is JsonObject row && Known(row) && (Optional(row) ||
                    row["action"] is JsonValue action && action.TryGetValue<string>(out var name) &&
                    name is "session.stop" or "session.answer" or "gate.start" or "gate.pause" or "gate.reset" or "gate.seal" or
                        "push" or "audit_write_failed" or "fleet.resume" or "fleet.limit.raise" or "fleet.launch.cap" or
                        "scripts.admit" or "scripts.finished" or "scripts.add" or "scripts.revoke" or
                        "scripts.grant-fleet" or "scripts.revoke-fleet" or
                        "grant.issue" or "grant.revoke" or "grant.reserve" or "grant.update" or
                        "review.claim" or "review.release" or "review.verdict"));
        }
        catch (Exception e) when (e is JsonException or ArgumentException or InvalidOperationException) { classified = false; }
        if (!classified) { unclassifiedDays[file] = stamp; }
        return classified;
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

    void Compact(string folder, DateTimeOffset now, long required)
    {
        if (DeviceKey is null || ReadHead(folder, false) is not { Fault: "none" } head ||
            VerifyProfile(profile, false, log, key: DeviceKey) is not (true, false)) { return; }
        var emptyAdoption = head.Adopted && head.AdoptedGatedRows == 0 && head.AdoptedPrefix is { } adopted &&
            TryCountAdoptedRows(folder, false, adopted, out var count) && count == 0;
        var files = Files(folder, false).ToArray();
        var name = FileFor(now, false);
        if (files.Length == 0 || StringComparer.Ordinal.Compare(Path.GetFileName(files[^1]), name) > 0) { return; }
        var header = File.ReadLines(files[0]).First();
        Dictionary<string, JsonObject[]> days;
        try { days = Rows(files); }
        catch (JsonException) { log("audit compaction skipped: partial evidence"); return; }
        var source = Measure(files);
        var otherBytes = PayloadBytes(folder, false) - source.Length;
        var rootHash = Hash(Encoding.UTF8.GetBytes(header));
        while (true)
        {
            var previous = rootHash;
            using var image = new MemoryStream();
            void Write(string line) { image.Write(Encoding.UTF8.GetBytes(line + "\n")); }
            Write(header);
            foreach (var row in files.SelectMany(f => days[f]).Where(row => !Optional(row)))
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
            if (image.Length > maxBytes - otherBytes - required) { return; }
            if (image.Length >= source.Length) { return; }
            var data = image.ToArray();
            var next = head with { Root = name, RootSha256 = rootHash, Tail = name,
                TailSha256 = Hash(Encoding.UTF8.GetBytes(last)), Length = data.Length, RetiringRoot = null,
                AdoptedPrefix = emptyAdoption ? new("", "", "", "", 0, 0, Empty: true) : head.AdoptedPrefix };
            var plan = new Compaction(name, Hash(data), next, head, "");
            plan = plan with { Mac = Mac(plan, "agent-bridge audit compaction v1") };
            Durable(CompactionImage(folder), stream => stream.Write(data));
            CompactionStep?.Invoke(0);
            Durable(CompactionFile(folder), stream => stream.Write(JsonSerializer.SerializeToUtf8Bytes(plan, Json)));
            CompactionStep?.Invoke(1);
            FinishCompaction(folder);
            return;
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
