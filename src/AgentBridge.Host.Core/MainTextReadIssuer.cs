using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using AgentBridge.Host.Delivery.Staging;

namespace AgentBridge.Host.Core;

internal enum MainTextLineage { Missing, Unknown, Append, QualifiedReplay }
internal sealed record MainTextCheckpoint(string Lineage, long Position);
internal sealed record MainTextBoundary(int Version, string Generation, long Sequence);
internal sealed record MainTextEnvelope(string Text, MainTextBoundary Boundary);
internal sealed record MainTextReadEntry(string Generation, long Sequence, long? Ack, MainTextCheckpoint Checkpoint, string TextHash);
internal sealed record MainTextReadLedger(int Version, string Account, Dictionary<string, MainTextReadEntry> Entries);

// Unused until producer integration: a witness decision is NOT a parser epoch or native ID.
internal sealed class MainTextReadIssuer(string path, Func<string?> account, Action<string> log, Action<string>? before = null)
{
    internal const int MaxEntries = 1500, MaxBytes = 1024 * 1024;
    internal const long MaxSequence = 9007199254740991;
    static readonly JsonSerializerOptions Json = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        RespectRequiredConstructorParameters = true,
        MaxDepth = 8,
    };
    readonly object gate = new();
    readonly HashSet<string> active = new(StringComparer.Ordinal);
    MainTextReadLedger? committed;
    byte[]? observed;
    bool allowColdReplay = true;

    internal MainTextReadEntry? Committed(string session)
    {
        lock (gate) { return committed?.Entries.GetValueOrDefault(session); }
    }

    internal MainTextEnvelope? Issue(string session, string text, MainTextCheckpoint? checkpoint, MainTextLineage evidence)
    {
        lock (gate)
        {
            string? stage = null;
            try
            {
                var binding = account();
                if (!Within(binding, 256)) { throw new IOException("account"); }
                if (!Within(session, 512) || text is null || !Valid(checkpoint)
                    || evidence is not (MainTextLineage.Unknown or MainTextLineage.Append or MainTextLineage.QualifiedReplay))
                {
                    throw new IOException("provenance");
                }
                var disk = Read();
                var state = disk is null ? null : JsonSerializer.Deserialize<MainTextReadLedger>(disk, Json);
                if (disk is not null && !Valid(state)) { throw new IOException("state"); }
                if (committed is not null && (disk is null || observed is null || !disk.AsSpan().SequenceEqual(observed)))
                {
                    active.Clear();
                    allowColdReplay = false;
                }
                var sameAccount = state?.Account == binding && (committed is null || committed.Account == binding);
                var entries = sameAccount ? new Dictionary<string, MainTextReadEntry>(state!.Entries, StringComparer.Ordinal) : new(StringComparer.Ordinal);
                var old = entries.GetValueOrDefault(session);
                var hash = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(text)));
                if ((allowColdReplay || active.Contains(session)) && old is not null && evidence == MainTextLineage.QualifiedReplay
                    && old.Checkpoint == checkpoint && old.TextHash == hash)
                {
                    if (account() != binding) { throw new IOException("account"); }
                    committed = state;
                    observed = disk;
                    active.Add(session);
                    return new(text, new(2, old.Generation, old.Sequence));
                }
                if (old is null && entries.Count >= MaxEntries) { throw new IOException("entries"); }
                var append = sameAccount && old is not null && active.Contains(session)
                    && evidence == MainTextLineage.Append && old.Checkpoint.Lineage == checkpoint!.Lineage
                    && checkpoint.Position >= old.Checkpoint.Position && old.Sequence < MaxSequence;
                var entry = new MainTextReadEntry(append ? old!.Generation : Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(16)),
                    append ? old!.Sequence + 1 : 1, append ? old!.Ack : null, checkpoint!, hash);
                entries[session] = entry;
                var candidate = new MainTextReadLedger(2, binding!, entries);
                var bytes = JsonSerializer.SerializeToUtf8Bytes(candidate, Json);
                if (bytes.Length > MaxBytes) { throw new IOException("bytes"); }
                PrivateFolder.Ensure(Path.GetDirectoryName(Path.GetFullPath(path))!);
                var staging = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
                using (var stream = PrivateFolder.CreateNew(staging))
                {
                    stage = staging;
                    before?.Invoke("write");
                    stream.Write(bytes);
                    before?.Invoke("flush");
                    stream.Flush(flushToDisk: true);
                }
                before?.Invoke("replace");
                if (account() != binding) { throw new IOException("account"); }
                var current = Read();
                if (!(disk is null ? current is null : current is not null && disk.AsSpan().SequenceEqual(current)))
                {
                    throw new IOException("changed");
                }
                File.Move(stage, path, overwrite: true);
                stage = null;
                if (!sameAccount) { active.Clear(); }
                committed = candidate;
                observed = bytes;
                active.Add(session);
                return new(text, new(2, entry.Generation, entry.Sequence));
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException or NotSupportedException)
            {
                allowColdReplay = false;
                active.Clear();
                var reason = e is JsonException ? "state" : e.Message is "account" or "provenance" or "state" or "entries" or "bytes" or "changed"
                    ? e.Message : "persistence";
                log("main-text-boundary: " + reason);
                return null;
            }
            finally
            {
                if (stage is not null)
                {
                    try { File.Delete(stage); }
                    catch (Exception e) when (e is IOException or UnauthorizedAccessException) { log("main-text-boundary: staging-cleanup"); }
                }
            }
        }
    }

    byte[]? Read()
    {
        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
            if (stream.Length > MaxBytes) { throw new IOException("bytes"); }
            var bytes = new byte[checked((int)stream.Length)];
            stream.ReadExactly(bytes);
            if (stream.ReadByte() != -1) { throw new IOException("changed"); }
            using var document = JsonDocument.Parse(bytes, new JsonDocumentOptions { MaxDepth = 8 });
            if (!Unique(document.RootElement)) { throw new IOException("state"); }
            return bytes;
        }
        catch (FileNotFoundException) { return null; }
        catch (DirectoryNotFoundException) { return null; }
    }

    static bool Unique(JsonElement element) => element.ValueKind switch
    {
        JsonValueKind.Object => element.EnumerateObject().Select(p => p.Name).Distinct(StringComparer.Ordinal).Count() == element.EnumerateObject().Count()
            && element.EnumerateObject().All(p => Unique(p.Value)),
        JsonValueKind.Array => element.EnumerateArray().All(Unique),
        _ => true,
    };
    static bool Within(string? value, int bytes) => !string.IsNullOrWhiteSpace(value) && Encoding.UTF8.GetByteCount(value) <= bytes;
    static bool Hex(string? value, int length) => value?.Length == length && value.All(c => c is >= '0' and <= '9' or >= 'a' and <= 'f');
    static bool Valid(MainTextCheckpoint? value) => value is not null && Hex(value.Lineage, 64) && value.Position > 0;
    static bool Valid(MainTextReadLedger? value) => value is { Version: 2, Entries: not null } && Within(value.Account, 256)
        && value.Entries.Count <= MaxEntries && value.Entries.All(p => Within(p.Key, 512) && p.Value is { } e
            && Hex(e.Generation, 32) && e.Sequence is >= 1 and <= MaxSequence && (e.Ack is null || e.Ack >= 1 && e.Ack <= e.Sequence)
            && Valid(e.Checkpoint) && Hex(e.TextHash, 64));
}
