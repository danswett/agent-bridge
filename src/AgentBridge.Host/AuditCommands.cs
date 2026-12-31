using System.Collections.Immutable;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using AgentBridge.Transport;

namespace AgentBridge.Host;

public static class AuditCommands
{
    static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    static readonly TimeZoneInfo Pacific = TimeZoneInfo.FindSystemTimeZoneById("America/Los_Angeles");
    internal sealed record Row([property: JsonRequired] DateTimeOffset At, [property: JsonRequired] string Principal,
        [property: JsonRequired] string Action, [property: JsonRequired] string Outcome, string? Direction = null,
        string? Request = null, string[]? Chain = null, string? Target = null, string? Reason = null,
        string? DataSha256 = null, int? TextLength = null,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] GateAuditMetadata? Gate = null,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] bool PreviousTailIncomplete = false,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Grant = null,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] AgentAuditFile[]? Files = null);

    public static int Run(IReadOnlyList<string> args, string profileRoot, TextWriter output, TextWriter error) =>
        args.ElementAtOrDefault(1) switch
        {
            "archive" => AuditArchiveCommand.Run(args, profileRoot, output, error),
            "gate" => AuditGateCommand.Run(args, profileRoot, output, error),
            "phone" => PhoneApprovalEvidenceCommand.Run(args, profileRoot, output, error),
            _ => Read(args, profileRoot, output, error, null),
        };

    // An ISO time with an offset, or Z: what --since takes here and in audit gate.
    internal static bool TryParseTime(string value, out DateTimeOffset parsed) =>
        DateTimeOffset.TryParseExact(value,
            ["yyyy-MM-dd'T'HH:mm:sszzz", "yyyy-MM-dd'T'HH:mm:ss.FFFFFFFzzz", "yyyy-MM-dd'T'HH:mm:ss'Z'", "yyyy-MM-dd'T'HH:mm:ss.FFFFFFF'Z'"],
            CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out parsed);

    // The folder is read from a snapshot taken under the shared lock (a caller's, or one taken here), and the lock is released
    // before any hashing or parsing, so a slow read never holds the lock a writer waits two seconds for (Eng audit-cost slice B).
    internal static int Read(IReadOnlyList<string> args, string profileRoot, TextWriter output, TextWriter error, Action<Row>? receive, Action<string>? fault = null, bool alreadyLocked = false, Action<long, bool>? boundary = null, AuditLockTiming? lockTiming = null, AuditSnapshot? snapshot = null,
        Action<long, DateTimeOffset?>? acknowledged = null)
    {
        var options = new Dictionary<string, string>(StringComparer.Ordinal);
        for (var i = 1; i < args.Count; i += 2)
        {
            if (args[i] is not ("--profile" or "--action" or "--outcome" or "--since")
                || i + 1 >= args.Count || string.IsNullOrWhiteSpace(args[i + 1]) || args[i + 1].StartsWith('-')
                || !options.TryAdd(args[i], args[i + 1])) { return Usage(error); }
        }
        var profile = options.GetValueOrDefault("--profile", "default");
        if (!Identity.IsValidProfile(profile)) { return Usage(error); }
        DateTimeOffset? since = null;
        if (options.TryGetValue("--since", out var value))
        {
            if (!TryParseTime(value, out var parsed)) { return Usage(error); }
            since = parsed;
        }

        try
        {
            var written = new Watched(error);
            error = written;
            var folder = Path.Combine(profileRoot, profile, AgentAuditLog.FolderName);
            // Directory.Exists also returns false for access failures: only genuinely missing data is empty.
            try { if ((File.GetAttributes(folder) & FileAttributes.Directory) == 0) { throw new IOException(); } }
            catch (Exception e) when (e is FileNotFoundException or DirectoryNotFoundException) { return 0; }
            var anchored = snapshot is null && AgentAuditLog.HasHeads(folder);
            using var owned = snapshot is null ? AuditSnapshot.Capture(folder,
                !alreadyLocked && (anchored || File.Exists(folder + ".lock")) ? true : null, lockTiming) : null;
            var seen = snapshot ?? owned!;
            anchored = seen.Exists("agents.head") || seen.Exists("launches.head");
            if (seen.Exists("compaction.pending"))
            { error.WriteLine("audit: compaction is pending; report incomplete."); return 1; }
            foreach (var launch in anchored ? new[] { false, true } : Array.Empty<bool>())
            {
                var status = AgentAuditLog.Within(seen, () => AgentAuditLog.Continuity(Path.Combine(profileRoot, profile), launch, error.WriteLine));
                if (status != "none") { fault?.Invoke(status); error.WriteLine($"audit: {status}; report incomplete."); }
            }
            if (anchored)
            {
                var (floor, adopted) = AgentAuditLog.Within(seen, () => (AgentAuditLog.RetainedThrough(folder), AgentAuditLog.Adopted(folder)));
                boundary?.Invoke(floor, adopted);
            }
            // #7041 A3: a stream whose head names an acknowledgement holds its gap errors (a torn record, a recovered tail) until
            // that acknowledgement row is read, which forgives them; a stream that ends first reports them, and the missing row.
            (string? Request, long Through, DateTimeOffset? At)[] acks = anchored
                ? AgentAuditLog.Within(seen, () => new[] { AgentAuditLog.Acknowledged(folder, false), AgentAuditLog.Acknowledged(folder, true) })
                : [(null, 0, null), (null, 0, null)];
            acknowledged?.Invoke(acks.Max(a => a.Through), acks.Max(a => a.At));
            List<string>? pending = null;
            var (pendingMalformed, forgiven, current) = (false, 0, -1);
            void Note(string text) { if (pending is not null) { pending.Add(text); } else { error.WriteLine(text); } }
            bool Release()
            {
                if (pending is null) { return true; }
                foreach (var text in pending) { error.WriteLine(text); }
                fault?.Invoke("audit-incomplete");
                error.WriteLine("audit: acknowledgement missing; report incomplete.");
                pending = null;
                return !pendingMalformed;
            }
            void Emit(Parsed line)
            {
                if (line.Error is { } text) { Note(text); return; }
                if (line.Row is not { } row) { return; }
                if ((row.Gate is not null || row.Action == FleetEndBatch.Op) && !anchored) { fault?.Invoke("audit-incomplete"); error.WriteLine("audit: missing durable head; report incomplete."); }
                if (pending is not null && row.Action == AgentAuditLog.AcknowledgeAction && row.Request == acks[current].Request)
                { pending = null; forgiven++; }
                else if (row.PreviousTailIncomplete) { Note("audit: recovered incomplete final record; report incomplete."); }
                if (since is { } start && row.At < start
                    || options.TryGetValue("--action", out var action) && row.Action != action
                    || options.TryGetValue("--outcome", out var outcome) && row.Outcome != outcome) { return; }
                // A copy: the remembered row is shared by later reads, and its chain is a mutable array.
                if (receive is not null) { receive(row with { Chain = row.Chain is { } chain ? [.. chain] : null }); }
                else { output.WriteLine(JsonSerializer.Serialize(row with { At = TimeZoneInfo.ConvertTime(row.At, Pacific) }, Json)); }
            }
            var key = Path.GetFullPath(folder);
            ImmutableDictionary<string, Prefix> known;
            lock (Prefixes) { known = Prefixes.GetValueOrDefault(key) ?? ImmutableDictionary<string, Prefix>.Empty; }
            var kept = ImmutableDictionary.CreateBuilder<string, Prefix>(StringComparer.Ordinal);
            foreach (var name in seen.Days.Where(IsDaily).Order(StringComparer.Ordinal))
            {
                // Agents days sort before launches days, so each stream is read whole before the next.
                if ((name.StartsWith("launches-", StringComparison.Ordinal) ? 1 : 0) is var next && next != current)
                {
                    if (!Release()) { return 1; }
                    current = next;
                    pending = acks[current].Request is null ? null : [];
                    pendingMalformed = false;
                }
                using var stream = seen.Open(name);
                var length = stream.Length;
                var terminated = true;
                if (length > 0) { stream.Seek(-1, SeekOrigin.End); terminated = stream.ReadByte() == '\n'; stream.Position = 0; }
                var held = known.GetValueOrDefault(name);
                if (terminated && Extend(stream, length, held, name) is { } prefix)
                {
                    kept[name] = prefix;
                    foreach (var line in prefix.Lines) { Emit(line); }
                    continue;
                }
                // Anything Extend could not prove (a torn tail, another encoding, a fault) is read from the first byte as always.
                if (held is not null) { kept[name] = held; }
                stream.Position = 0;
                using var reader = new StreamReader(stream, new UTF8Encoding(false, true));
                var number = 0;
                while (reader.ReadLine() is { } raw)
                {
                    number++;
                    if (reader.EndOfStream && !terminated) { Note("audit: unterminated final record; report incomplete."); }
                    try { Emit(Parse(raw, !reader.EndOfStream || terminated, name, number)); }
                    catch (JsonException)
                    {
                        var malformed = $"audit: {name} line {number}: malformed record or unsupported version; report incomplete.";
                        // Before an acknowledgement this may be the torn record it forgives: held, and the read goes on.
                        if (pending is not null) { pending.Add(malformed); pendingMalformed = true; continue; }
                        error.WriteLine(malformed);
                        return 1;
                    }
                }
            }
            if (!Release()) { return 1; }
            // The person's view (no receiver): say from when the audit is whole again, so the forgiven gap is not silent.
            if (receive is null && forgiven > 0 && !written.Used && acks.Max(a => a.At) is { } at)
            { error.WriteLine($"audit: complete since {TimeZoneInfo.ConvertTime(at, Pacific):yyyy-MM-dd HH:mm:ss zzz}; {forgiven} acknowledged gap(s)."); }
            lock (Prefixes)
            {
                // The least recently read folder goes first; only files still present are kept, so a day retention removed drops out.
                PrefixOrder.Remove(key);
                if (PrefixOrder.Count >= 64) { Prefixes.Remove(PrefixOrder[0]); PrefixOrder.RemoveAt(0); }
                PrefixOrder.Add(key);
                Prefixes[key] = kept.ToImmutable();
            }
            return 0;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or DecoderFallbackException or JsonException)
        {
            error.WriteLine("audit: could not read the audit files; report incomplete.");
            return 1;
        }
    }

    // Whether anything was written to the error stream, so a complete read can say so.
    sealed class Watched(TextWriter inner) : TextWriter
    {
        public bool Used { get; private set; }
        public override Encoding Encoding => inner.Encoding;
        public override void Write(char value) { Used = true; inner.Write(value); }
        public override void Write(string? value) { Used = true; inner.Write(value); }
        public override void WriteLine(string? value) { Used = true; inner.WriteLine(value); }
    }

    // One line before anchoring and filters: a row, an error to print, or neither (a header). Malformed throws JsonException.
    readonly record struct Parsed(Row? Row, string? Error);
    [ThreadStatic] internal static long LinesParsed;
    static Parsed Parse(string raw, bool final, string name, int number)
    {
        LinesParsed++;
        var bytes = Encoding.UTF8.GetBytes(raw);
        var jsonReader = new Utf8JsonReader(bytes, isFinalBlock: final, state: default);
        if (!JsonDocument.TryParseValue(ref jsonReader, out var document)) { return new(null, $"audit: {name} line {number}: incomplete final record ignored."); }
        using var doc = document!;
        if (jsonReader.Read() || jsonReader.BytesConsumed != bytes.Length) { throw new JsonException(); }
        return new(Read(doc.RootElement), null);
    }

    // Every launch confirmation and launch intent loads the whole projection, and re-parsing every retained day made each
    // one cost O(history), past the two seconds a writer waits for the lock. So, as the chain memo does, a read remembers
    // per day file what the lines up to its final LF parsed to, bound to the SHA-256 of exactly those bytes. A later read
    // hashes that prefix and parses only what follows; changed, shorter or torn files are read from the first byte as
    // before, so the rows, errors and verdict are exactly a cold read's. Rows are immutable records; callers get new lists.
    sealed record Prefix(long Length, byte[] Sha256, ImmutableArray<Parsed> Lines, int Count);
    static readonly Dictionary<string, ImmutableDictionary<string, Prefix>> Prefixes = new(StringComparer.Ordinal);
    static readonly List<string> PrefixOrder = [];
    internal static void ForgetPrefixes(string folder)
    {
        var key = Path.GetFullPath(folder);
        lock (Prefixes) { Prefixes.Remove(key); PrefixOrder.Remove(key); }
    }

    // A file that ends in LF, read from its remembered prefix when that still hashes the same. Null: read it whole.
    static Prefix? Extend(Stream stream, long length, Prefix? held, string name)
    {
        try
        {
            stream.Position = 0;
            // An LF byte is a line end only in UTF-8: a UTF-16 or UTF-32 byte-order mark keeps the whole-file read.
            if (length == 0 || stream.ReadByte() is 0x00 or 0xFE or 0xFF) { return null; }
            using var sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            var lines = ImmutableArray.CreateBuilder<Parsed>();
            var (from, number) = (0L, 0);
            if (held is not null && held.Length <= length)
            {
                stream.Position = 0;
                new AgentAuditLog.Window(stream, held.Length, sha).CopyTo(Stream.Null);
                if (sha.GetCurrentHash().AsSpan().SequenceEqual(held.Sha256))
                {
                    if (held.Length == length) { return held; }
                    (from, number) = (held.Length, held.Count);
                    lines.AddRange(held.Lines);
                }
                else { sha.GetHashAndReset(); }
            }
            stream.Position = from;
            // As the whole-file read: a byte-order mark is detected only at the file's start, and every later window starts just past an LF.
            using (var reader = from == 0 ? new StreamReader(new AgentAuditLog.Window(stream, length, sha), new UTF8Encoding(false, true))
                : new StreamReader(new AgentAuditLog.Window(stream, length - from, sha), new UTF8Encoding(false, true), detectEncodingFromByteOrderMarks: false))
            {
                while (reader.ReadLine() is { } raw)
                {
                    // Before the final LF every record is complete, so it is parsed as the final block, as the whole-file read does.
                    var line = Parse(raw, true, name, ++number);
                    if (line.Row is not null || line.Error is not null) { lines.Add(line); }
                }
            }
            return new(length, sha.GetHashAndReset(), lines.ToImmutable(), number);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or DecoderFallbackException or JsonException) { return null; }
    }

    static Row? Read(JsonElement root)
    {
        try
        {
            if (root.ValueKind != JsonValueKind.Object) { throw new JsonException(); }
            if (root.TryGetProperty("v", out var version)
                && (version.ValueKind != JsonValueKind.Number || !version.TryGetInt32(out var v) || v != 1)) { throw new JsonException(); }
            if (root.TryGetProperty("previousSha256", out var previous)
                && !root.EnumerateObject().Any(p => p.Name is "at" or "principal" or "action" or "outcome" or "direction"
                    or "request" or "chain" or "target" or "reason" or "dataSha256" or "textLength"))
            {
                if (!root.TryGetProperty("v", out _)
                    || previous.ValueKind != JsonValueKind.String
                    || previous.GetString() is not { } hash
                    || hash.Length != 0 && (hash.Length != 64 || !hash.All(Uri.IsHexDigit))) { throw new JsonException(); }
                return null;
            }
            var row = root.Deserialize<Row>(Json) ?? throw new JsonException();
            if (string.IsNullOrEmpty(row.Principal) || string.IsNullOrEmpty(row.Action) || string.IsNullOrEmpty(row.Outcome)) { throw new JsonException(); }
            if (row.Gate is { } gate && !gate.Valid(row.Action, row.Target, row.Outcome)) { throw new JsonException(); }
            return row;
        }
        // JsonDocument defers decoding escaped Unicode until a property name or string is read.
        catch (InvalidOperationException e) { throw new JsonException("Invalid audit metadata.", e); }
    }

    static bool IsDaily(string path)
    {
        var name = Path.GetFileName(path);
        var prefix = name.StartsWith("agents-", StringComparison.Ordinal) ? 7
            : name.StartsWith("launches-", StringComparison.Ordinal) ? 9 : 0;
        return prefix != 0 && name.EndsWith(".jsonl", StringComparison.Ordinal)
            && DateTime.TryParseExact(name[prefix..^6], "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out _);
    }

    static int Usage(TextWriter error)
    {
        error.WriteLine("usage: agent-bridge-host audit [--profile <name>] [--action <action>] [--outcome <outcome>] [--since <ISO time with offset>]");
        error.WriteLine("       agent-bridge-host audit gate --since <ISO time with offset> [--profile <name>] [--messages <file>] [--json]");
        error.WriteLine("       " + PhoneApprovalEvidenceCommand.Usage["usage: ".Length..]);
        return 2;
    }
}
