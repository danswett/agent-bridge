using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using AgentBridge.Host.Core.Diagnostics;
using AgentBridge.Protocol;

namespace AgentBridge.App.Core.Feedback;

// Builds the allow-listed, bounded bundle. Nothing is read that is not named here: free text from
// a source (config values, journal, crash records, turns) is redacted and cut before it is written,
// and the bytes written are the bytes previewed and sent.
public sealed partial class FeedbackBundleSource : IFeedbackBundleSource
{
    // Config keys whose values are safe to show once redacted; every other key is only counted.
    public static readonly IReadOnlySet<string> ConfigAllowList = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
    {
        "channel", "theme", "startOnLogin", "runInBackground", "notifications", "toasts", "language",
        "updateChannel", "autoUpdate", "reduceMotion", "relayEnabled",
    };

    const int MaxLineChars = 400;
    const int MaxCrashChars = 8000;
    const int MaxConfigValueChars = 100;

    internal const string JournalOmitted = "Recent activity log left out: it may contain passwords or tokens, or could not be checked completely.";
    internal const string CrashOmitted = "Crash records left out: they may contain passwords or tokens, or could not be checked completely.";
    internal const string TextOmitted = "Text left out: it may contain passwords or tokens.";
    internal const string LineTooLong = "Line left out: too long to mask.";
    // A log entry that names a credential, in place of all its lines (Eng ruling m266). Free of the words the sender refuses.
    internal const string LineMasked = "<line masked: sensitive>";
    const int MaxCrashFrames = 20;
    const int MaxCrashTypes = 10;
    const int MaxFrameChars = 256;
    internal const string NoteOmitted = "Your note was left out: it may contain passwords or tokens. Reword it and preview again.";
    // The last entry of werRecords when some report of ours could not be read: the records before it are only part of them.
    internal const string WerUnreadable = "Some Windows error reports could not be read; this list is partial.";
    internal const string TurnsOmitted = "Session turns left out: they may contain passwords or tokens, or could not be checked completely. Deselect them, or choose another session.";

    static readonly byte[] PngSignature = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A];

    readonly IFeedbackSources sources;
    readonly Func<DateTimeOffset> now;
    readonly TimeSpan timeout;
    readonly IReadOnlyList<string> privateNames;
    readonly IReadOnlyList<string> users;
    readonly IReadOnlyList<string> machines;

    internal Func<byte[]> NewBundleId { get; init; } = () => RandomNumberGenerator.GetBytes(16);

    // The public masking (Eng ruling m242) every log line goes through; a test can make it fail.
    internal Func<string, string>? Masker { get; init; }

    public FeedbackBundleSource(IFeedbackSources sources, Func<DateTimeOffset>? now = null, TimeSpan? timeout = null, IReadOnlyList<string>? privateNames = null)
    {
        this.privateNames = privateNames ?? [System.Environment.UserName, System.Environment.MachineName];
        users = privateNames ?? [System.Environment.UserName];
        machines = privateNames is null ? [System.Environment.MachineName] : [];
        this.sources = sources;
        this.now = now ?? (() => DateTimeOffset.UtcNow);
        this.timeout = timeout ?? FeedbackLimits.GatherTimeout;
    }

    public async Task<FeedbackGatherResult> GatherAsync(FeedbackRequest request, IProgress<FeedbackGatherStage>? progress, CancellationToken cancellationToken)
    {
        if (request.Recovery is { } recovery)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var result = RecoveryFeedback.Build(recovery.Run, now());
            progress?.Report(FeedbackGatherStage.Done);
            return result;
        }
        var note = request.Note ?? "";
        if (note.Length > FeedbackLimits.MaxNoteChars) { return new FeedbackGatherResult.Refused(FeedbackRefusalReason.NoteTooLong); }
        if (request.ScreenshotPng is { } shot)
        {
            if (shot.Length > FeedbackLimits.MaxScreenshotBytes) { return new FeedbackGatherResult.Refused(FeedbackRefusalReason.ScreenshotTooLarge); }
            if (shot.Length < PngSignature.Length || !shot.AsSpan(0, PngSignature.Length).SequenceEqual(PngSignature)) { return new FeedbackGatherResult.Refused(FeedbackRefusalReason.ScreenshotNotPng); }
        }

        using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        limit.CancelAfter(timeout);
        // Never on the caller's thread: the dialog gathers from the UI thread, and reading, redacting and encoding the
        // journal, crash records, a screenshot and a long session's turns must not freeze typing (#6312 owner hang).
        try { return await Task.Run(() => BuildAsync(request, note, progress, limit.Token), limit.Token).ConfigureAwait(false); }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new TimeoutException("Gathering feedback took too long.");
        }
    }

    async Task<FeedbackGatherResult> BuildAsync(FeedbackRequest request, string note, IProgress<FeedbackGatherStage>? progress, CancellationToken ct)
    {
        var items = new List<FeedbackItem>();
        var gatheredAt = now();
        var createdAt = request.ReportedAt ?? gatheredAt;
        var bundleId = CreateBundleId();

        progress?.Report(FeedbackGatherStage.Versions);
        FeedbackEnvironment env;
        try { env = await Task.Run(sources.Environment, ct).WaitAsync(ct).ConfigureAwait(false); }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception) { env = new FeedbackEnvironment("unavailable", "unavailable", "unavailable", "unavailable", 0, []); }
        env = env with { HostVersions = env.HostVersions ?? [] };
        progress?.Report(FeedbackGatherStage.Agents);
        var agents = await Safe(sources.DetectAgentsAsync, ct).ConfigureAwait(false);
        progress?.Report(FeedbackGatherStage.Config);
        var config = await Safe(sources.ConfigAsync, ct).ConfigureAwait(false);
        progress?.Report(FeedbackGatherStage.Journal);
        var window = await Safe(c => sources.LogWindowAsync(createdAt, false, c), ct).ConfigureAwait(false);
        // Sampled after the read, so no entry the read could have seen is later than the window's recorded end.
        var logEnd = Min(createdAt + FeedbackLimits.LogAfter, now());
        var wideWindow = request.IncludeAdditional ? await Safe(c => sources.LogWindowAsync(createdAt, true, c), ct).ConfigureAwait(false) : null;
        IReadOnlyList<string>? journal;
        IReadOnlyList<string>? additionalLog = null;
        string? lastState;
        // Eng ruling m266: every line is masked before anything else sees it; if masking fails, nothing is sent.
        try
        {
            // Entries are judged whole before the line cap, so a cut never separates a credential's name from its value.
            journal = window is null ? null : [.. MaskEntries(window.Lines).TakeLast(FeedbackLimits.MaxJournalLines)];
            lastState = window?.LastState is { } state ? (state == LineMasked ? state : MaskLine(state)) : null;
            if (wideWindow is not null) { additionalLog = [.. MaskEntries(wideWindow.Lines).TakeLast(FeedbackLimits.MaxAdditionalLogLines)]; }
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            return new FeedbackGatherResult.Refused(FeedbackRefusalReason.RedactionFailed);
        }
        progress?.Report(FeedbackGatherStage.Crashes);
        var crashes = (await Safe(c => sources.CrashRecordsAsync(FeedbackLimits.MaxCrashRecords, c), ct).ConfigureAwait(false))?.Select(c => c == CrashOmitted ? c : CrashFields(c)).ToList();
        var diagnostics = await Safe(c => sources.DiagnosticsAsync(FeedbackLimits.MaxDiagnosticsEntries, c), ct).ConfigureAwait(false);
        var wer = request.IncludeAdditional ? await Safe(c => sources.WerRecordsAsync(FeedbackLimits.MaxWerRecords, c), ct).ConfigureAwait(false) : null;
        var events = request.IncludeAdditional ? await Safe(c => sources.EventLogRecordsAsync(FeedbackLimits.MaxEventLogRecords, c), ct).ConfigureAwait(false) : null;
        var updateRaw = request.IncludeAdditional ? await Safe(sources.UpdateLogAsync, ct).ConfigureAwait(false) : null;
        var hostRaw = request.IncludeAdditional ? await Safe(sources.HostLogAsync, ct).ConfigureAwait(false) : null;
        IReadOnlyList<string>? updateLog;
        IReadOnlyList<string>? hostLog;
        // The update log is masked like the activity log, by its own line format, over all that was read and only then cut to
        // the newest lines; the host log keeps only its state lines as fixed labels (HostStateLines). If masking fails, nothing
        // is sent (Eng ruling m266).
        try
        {
            updateLog = updateRaw is null ? null : [.. MaskEntries([.. updateRaw.Lines.Select(l => UpdatePath().Replace(l, "<path>"))], UpdateEntryStart(), updateRaw.StartsInside).TakeLast(FeedbackLimits.MaxStateLogLines)];
            hostLog = hostRaw is null ? null : [.. hostRaw.Lines.Select(HostStateLines.Project).OfType<string>().TakeLast(FeedbackLimits.MaxStateLogLines)];
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            return new FeedbackGatherResult.Refused(FeedbackRefusalReason.RedactionFailed);
        }

        IReadOnlyList<FeedbackSessionTurn>? turns = null;
        if (request.SessionTurnsFor is { } session)
        {
            progress?.Report(FeedbackGatherStage.SessionTurns);
            try { turns = await sources.SessionTurnsAsync(session, FeedbackLimits.MaxSessionTurns, ct).WaitAsync(ct).ConfigureAwait(false); }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            catch (Exception) { turns = [new FeedbackSessionTurn("user", TurnsOmitted, DateTimeOffset.UnixEpoch)]; }
            if (turns is null) { return new FeedbackGatherResult.Refused(FeedbackRefusalReason.SessionNotFound); }
        }
        if (request.ScreenshotPng is not null) { progress?.Report(FeedbackGatherStage.Screenshot); }

        var metadataOmitted = false;
        string CleanMetadata(string? value, int max)
        {
            var cleaned = Clean(value, max);
            metadataOmitted |= cleaned == TextOmitted;
            return cleaned;
        }
        string MetadataSummary(string summary) => metadataOmitted ? summary + " Some values were left out; check the preview." : summary;

        var buffer = new MemoryStream();
        using (var w = new Utf8JsonWriter(buffer, new JsonWriterOptions { Indented = true, NewLine = "\n", Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping }))
        {
            w.WriteStartObject();
            w.WriteString("schema", FeedbackLimits.Schema);
            w.WriteString("bundleId", Base64Url(bundleId));
            w.WriteString("createdAt", createdAt.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'"));
            w.WriteString("platform", "Windows");
            // The person's choice for this report alone (Eng ruling m266, consent recorded in the report).
            w.WriteBoolean("additionalDiagnostics", request.IncludeAdditional);

            long mark = Mark(w, buffer);
            w.WriteStartObject("versions");
            var appVersion = CleanMetadata(env.AppVersion, 128);
            var channel = CleanMetadata(env.Channel, 64);
            var os = CleanMetadata(env.OsDescription, 128);
            w.WriteString("app", appVersion);
            w.WriteString("channel", channel);
            w.WriteString("os", os);
            w.WriteString("architecture", CleanMetadata(env.Architecture, 32));
            w.WriteNumber("protocol", env.ProtocolVersion);
            w.WriteStartArray("hosts");
            foreach (var v in env.HostVersions.Select(h => CleanMetadata(h, 64)).Distinct().Order(StringComparer.Ordinal).Take(20)) { w.WriteStringValue(v); }
            w.WriteEndArray();
            w.WriteEndObject();
            items.Add(Item("versions", "App and host versions", MetadataSummary($"App {appVersion}, {channel} channel, {os}"), w, buffer, ref mark, false));

            metadataOmitted = false;
            w.WritePropertyName("agents");
            if (agents is null) { w.WriteStringValue("unavailable"); }
            else
            {
                w.WriteStartArray();
                foreach (var a in agents.OrderBy(a => a.Name, StringComparer.Ordinal).Take(20))
                {
                    w.WriteStartObject();
                    w.WriteString("name", CleanMetadata(a.Name, 64));
                    if (a.Version is not null) { w.WriteString("version", CleanMetadata(a.Version, 64)); }
                    w.WriteEndObject();
                }
                w.WriteEndArray();
            }
            items.Add(Item("agents", "Agents detected", MetadataSummary(agents is null ? "Unavailable" : $"{Math.Min(agents.Count, 20)} found, with versions"), w, buffer, ref mark, false));

            metadataOmitted = false;
            w.WritePropertyName("config");
            if (config is null) { w.WriteStringValue("unavailable"); }
            else
            {
                var shown = config.Where(kv => ConfigAllowList.Contains(kv.Key)).OrderBy(kv => kv.Key, StringComparer.Ordinal).ToList();
                w.WriteStartObject();
                foreach (var (key, value) in shown) { w.WriteString(key, CleanMetadata(value, MaxConfigValueChars)); }
                w.WriteNumber("otherSettingsNotIncluded", config.Count - shown.Count);
                w.WriteEndObject();
            }
            items.Add(Item("config", "Settings summary", MetadataSummary(config is null ? "Unavailable" : "A short list of safe settings; the rest are not sent"), w, buffer, ref mark, false));

            var journalCount = WriteLog(w, "journal", journal, int.MaxValue);
            // The window the log was read for: it ends when the log was read if that came before LogAfter had passed.
            w.WriteStartObject("logWindow");
            w.WriteString("from", (createdAt - FeedbackLimits.LogBefore).UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'"));
            w.WriteString("to", logEnd.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'"));
            w.WriteEndObject();
            items.Add(Item("journal", "Recent activity log", journal is null ? "Unavailable" : journalCount < 0 ? JournalOmitted
                : $"{journalCount} of up to {FeedbackLimits.MaxJournalLines} lines ({MaxLineChars} characters each), from {FeedbackLimits.LogBefore.TotalSeconds:0} s before you asked to report to {FeedbackLimits.LogAfter.TotalSeconds:0} s after, or to when it was gathered if sooner; {MaskedKinds}",
                w, buffer, ref mark, false));

            w.WriteString("lastState", lastState is null ? "none recorded" : lastState == LineMasked ? lastState : CleanLog(lastState, MaxLineChars));
            items.Add(Item("lastState", "Last UI state", lastState is null ? "None recorded" : "The last state the app recorded before a freeze, masked", w, buffer, ref mark, false));

            w.WritePropertyName("crashes");
            var crashRecords = crashes?.Take(FeedbackLimits.MaxCrashRecords).ToArray();
            var crashesOmitted = crashes is not null && (crashes.Count > FeedbackLimits.MaxCrashRecords
                || crashes.Any(crash => crash == CrashOmitted || crash.Length > MaxCrashChars || FeedbackRedactor.MentionsSensitiveField(crash))
                || FeedbackRedactor.MentionsSensitiveField(string.Concat(crashes)));
            if (crashes is null) { w.WriteStringValue("unavailable"); }
            else if (crashesOmitted) { w.WriteStringValue(CrashOmitted); }
            else
            {
                w.WriteStartArray();
                foreach (var crash in crashRecords!) { w.WriteStringValue(CleanLog(crash, MaxCrashChars)); }
                w.WriteEndArray();
            }
            items.Add(Item("crashes", "Crash records", crashes is null ? "Unavailable" : crashesOmitted
                ? CrashOmitted
                : $"{crashRecords!.Length} recent: when, each exception's type and code, and up to {MaxCrashFrames} frames in the app's own code; nothing else from the record", w, buffer, ref mark, false));

            // #737: the journal's records exactly as its codec writes them, newest first. One the sender's checks would refuse
            // (a name that reads as a credential field, or one Redact would change) is left out and counted, never sent.
            // The item is written compact, so its whole value is within MaxDiagnosticsBytes.
            w.WritePropertyName("diagnostics");
            var diagnosticsKept = 0;
            if (diagnostics is null) { w.WriteStringValue("unavailable"); }
            else
            {
                List<byte[]> records = [];
                // {"entries":[ ],"omitted":<10 digits>} and one comma a record: an upper bound on the value's length.
                var size = 35;
                foreach (var entry in diagnostics.Entries.Take(FeedbackLimits.MaxDiagnosticsEntries))
                {
                    if (Record(entry) is not { } record || size + record.Length + 1 > FeedbackLimits.MaxDiagnosticsBytes) { continue; }
                    records.Add(record);
                    size += record.Length + 1;
                }
                diagnosticsKept = records.Count;
                var value = new System.Buffers.ArrayBufferWriter<byte>(size);
                using (var item = new Utf8JsonWriter(value))
                {
                    item.WriteStartObject();
                    item.WriteStartArray("entries");
                    foreach (var record in records) { item.WriteRawValue(record); }
                    item.WriteEndArray();
                    item.WriteNumber("omitted", Math.Max(0, diagnostics.Omitted) + diagnostics.Entries.Count - diagnosticsKept);
                    item.WriteEndObject();
                }
                w.WriteRawValue(value.WrittenSpan);
            }
            items.Add(Item("diagnostics", "Diagnostics journal", diagnostics is null ? "Unavailable"
                : $"The last {diagnosticsKept} app events: kinds, outcomes, codes, timings, versions and our own exception types; never text", w, buffer, ref mark, false));

            if (note.Trim().Length > 0)
            {
                var noteOmitted = FeedbackRedactor.MentionsSensitiveField(note);
                var cleaned = noteOmitted ? NoteOmitted : Sanitize(FeedbackRedactor.Redact(note, privateNames));
                w.WriteString("note", cleaned);
                items.Add(Item("note", "Your note", noteOmitted ? NoteOmitted : cleaned == note ? "Exactly what you typed" : "What you typed, with redactions; check the preview", w, buffer, ref mark, true));
            }

            if (request.ScreenshotPng is { } png)
            {
                w.WriteString("screenshotPng", Convert.ToBase64String(png));
                items.Add(Item("screenshot", "Screenshot", $"{png.Length / 1024 + 1} KB image you attached", w, buffer, ref mark, true));
            }

            if (turns is not null)
            {
                var turnsOmitted = turns.Count > FeedbackLimits.MaxSessionTurns || turns.Any(t =>
                    t.Text == TurnsOmitted || t.Text.Length > FeedbackLimits.MaxTurnChars || t.Role.Length > 32
                    || FeedbackRedactor.MentionsSensitiveField(t.Text) || FeedbackRedactor.MentionsSensitiveField(t.Role))
                    || FeedbackRedactor.MentionsSensitiveField(string.Concat(turns.Select(t => t.Text)));
                if (turnsOmitted) { w.WriteString("sessionTurns", TurnsOmitted); }
                else
                {
                    w.WriteStartObject("sessionTurns");
                    w.WriteStartArray("turns");
                    foreach (var t in turns.TakeLast(FeedbackLimits.MaxSessionTurns))
                    {
                        w.WriteStartObject();
                        w.WriteString("role", Clean(t.Role, 32));
                        w.WriteString("at", t.At.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'"));
                        w.WriteString("text", Clean(t.Text, FeedbackLimits.MaxTurnChars));
                        w.WriteEndObject();
                    }
                    w.WriteEndArray();
                    w.WriteEndObject();
                }
                items.Add(Item("sessionTurns", "Session turns", turnsOmitted ? TurnsOmitted : $"The last {Math.Min(turns.Count, FeedbackLimits.MaxSessionTurns)} turns of the session you chose, redacted", w, buffer, ref mark, true));
            }

            if (request.IncludeAdditional)
            {
                var count = WriteLog(w, "additionalLog", additionalLog, FeedbackLimits.MaxAdditionalLogBytes);
                items.Add(Item("additionalLog", "Additional activity log", additionalLog is null ? "Unavailable" : count < 0 ? JournalOmitted
                    : $"{count} of up to {FeedbackLimits.MaxAdditionalLogLines} lines and {FeedbackLimits.MaxAdditionalLogBytes / 1024} KB of the activity log before this report; {MaskedKinds}",
                    w, buffer, ref mark, true));

                w.WritePropertyName("werRecords");
                var werPartial = wer?.Contains(WerUnreadable) == true;
                var werRecords = wer?.Where(r => r != WerUnreadable).Take(FeedbackLimits.MaxWerRecords).Select(r => CleanLog(WerReport.Fields(r), MaxCrashChars)).ToList();
                if (werRecords is null) { w.WriteStringValue("unavailable"); }
                else
                {
                    w.WriteStartArray();
                    foreach (var record in werRecords) { w.WriteStringValue(record); }
                    if (werPartial) { w.WriteStringValue(WerUnreadable); }
                    w.WriteEndArray();
                }
                items.Add(Item("werRecords", "Windows error reports", werRecords is null ? "Unavailable"
                    : $"{werRecords.Count} recent Windows error reports of the {Product.Name} programs: when, the event, versions, module and code; nothing else from the report"
                        + (werPartial ? ". Partial: some reports could not be read" : ""),
                    w, buffer, ref mark, true));

                w.WritePropertyName("eventLog");
                var eventLog = events?.Take(FeedbackLimits.MaxEventLogRecords).Select(r => CleanLog(EventLogReport.Fields(r), MaxCrashChars)).ToList();
                if (eventLog is null) { w.WriteStringValue("unavailable"); }
                else
                {
                    w.WriteStartArray();
                    foreach (var entry in eventLog) { w.WriteStringValue(entry); }
                    w.WriteEndArray();
                }
                items.Add(Item("eventLog", "Windows event log", eventLog is null ? "Unavailable"
                    : $"{eventLog.Count} recent Windows event-log entries about the {Product.Name} programs: when, the event, versions, module, code and error type; no messages or paths",
                    w, buffer, ref mark, true));

                var updates = WriteLog(w, "updateLog", updateLog, FeedbackLimits.MaxStateLogBytes);
                items.Add(Item("updateLog", "Update log", updateLog is null ? "Unavailable" : updates < 0 ? JournalOmitted
                    : $"The last {updates} of up to {FeedbackLimits.MaxStateLogLines} lines and {FeedbackLimits.MaxStateLogBytes / 1024} KB of the update log; {MaskedKinds}",
                    w, buffer, ref mark, true));

                var hostLines = WriteLog(w, "hostLog", hostLog, FeedbackLimits.MaxStateLogBytes);
                items.Add(Item("hostLog", "Host log", hostLog is null ? "Unavailable" : hostLines < 0 ? JournalOmitted
                    : $"The last {hostLines} of up to {FeedbackLimits.MaxStateLogLines} state lines of this machine's host: when it started, signed in, connected, disconnected, restarted or stopped; no names, accounts, devices or messages",
                    w, buffer, ref mark, true));
            }

            w.WriteEndObject();
        }

        progress?.Report(FeedbackGatherStage.Done);
        if (buffer.Length > FeedbackLimits.MaxBundleBytes) { return new FeedbackGatherResult.Refused(FeedbackRefusalReason.BundleTooLarge); }
        return new FeedbackGatherResult.Ready(new FeedbackBundle(buffer.ToArray(), bundleId, createdAt, items));
    }

    byte[] CreateBundleId()
    {
        // Random base64url can spell a credential marker and fail the whole-bundle secret check.
        for (var attempt = 0; attempt < 8; attempt++)
        {
            var id = NewBundleId();
            if (!FeedbackRedactor.ContainsSecret(Base64Url(id))) { return id; }
        }
        throw new InvalidOperationException("Could not create a feedback bundle identifier.");
    }

    // A journal record as its codec writes it and reads it back, when every name and string in it passes the sender's checks.
    byte[]? Record(JournalEntry entry)
    {
        try
        {
            var record = JournalCodec.Write(entry);
            if (!JournalCodec.TryRead(record, out _)) { return null; }
            using var doc = JsonDocument.Parse(record);
            return Plain(doc.RootElement) ? record : null;
        }
        catch (Exception e) when (e is ArgumentException or JsonException or RegexMatchTimeoutException) { return null; }

        bool Plain(JsonElement e) => e.ValueKind switch
        {
            JsonValueKind.String => PlainText(e.GetString()!),
            JsonValueKind.Array => e.EnumerateArray().All(Plain),
            JsonValueKind.Object => e.EnumerateObject().All(p => PlainText(p.Name) && Plain(p.Value)),
            _ => true,
        };
        bool PlainText(string s) => !FeedbackRedactor.MentionsSensitiveField(s) && !FeedbackRedactor.ContainsSecret(s)
            && s == FeedbackRedactor.Redact(s, privateNames);
    }

    // A source that fails leaves its item out; the reason is not recorded since it could carry content.
    static async Task<T?> Safe<T>(Func<CancellationToken, Task<T>> read, CancellationToken ct, T? fallback = default)
    {
        try { return await read(ct).WaitAsync(ct).ConfigureAwait(false); }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception) { return fallback; }
    }

    const string MaskedKinds = "paths, names, emails, addresses, ids and secrets masked";

    // Quotes, comma, newline and the four-space indent of an array element in the bundle.
    const int JsonLineOverhead = 8;
    // The array's "[", and its closing newline, two-space indent and "]".
    const int JsonArrayOverhead = 5;

    // Writes a masked log as cleaned lines, the newest whose indented JSON fits in maxBytes; the count written, or -1 when it was left out whole.
    int WriteLog(Utf8JsonWriter w, string name, IReadOnlyList<string>? log, int maxBytes)
    {
        w.WritePropertyName(name);
        if (log is null) { w.WriteStringValue("unavailable"); return 0; }
        var lines = log is [JournalOmitted] ? null : log.Select(line => line == LineMasked ? line : CleanLog(line, MaxLineChars)).ToList();
        // The sender joins the kept lines and refuses if that names a credential; such a log is left out whole.
        if (lines is null || FeedbackRedactor.MentionsSensitiveField(
            string.Concat(lines.Where(l => l != TextOmitted)).Replace(FeedbackRedactor.EscapedMark, "", StringComparison.Ordinal)))
        {
            w.WriteStringValue(JournalOmitted);
            return -1;
        }
        var bytes = JsonArrayOverhead;
        var newest = lines.AsEnumerable().Reverse().TakeWhile(l => (bytes += JsonEncodedText.Encode(l, System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping).EncodedUtf8Bytes.Length + JsonLineOverhead) <= maxBytes).Reverse().ToList();
        w.WriteStartArray();
        foreach (var line in newest) { w.WriteStringValue(line); }
        w.WriteEndArray();
        return newest.Count;
    }

    // AppLog starts an entry with its time and continues a long one on lines without it, so a name and its value
    // can sit on different lines. An entry that names a credential anywhere, even across its lines, is masked in place
    // as one LineMasked line, and so is the entry after it, since a bare value can be logged as its own entry (or on a
    // continuation line that starts with a time). Other entries are masked line by line like the rest (Eng ruling m266).
    // startsInside: the lines begin inside a log, after an entry that was not read and may have named a credential, so the
    // first entry is masked, and when the first line continues that unread entry, the entry after it too.
    IReadOnlyList<string> MaskEntries(IReadOnlyList<string> lines, Regex? entryStart = null, bool startsInside = false)
    {
        entryStart ??= EntryStart();
        if (lines is [JournalOmitted]) { return lines; }
        var kept = new List<string>();
        var start = 0;
        var afterName = startsInside;
        while (start < lines.Count)
        {
            var end = start + 1;
            while (end < lines.Count && !entryStart.IsMatch(lines[end]) && lines[end] is not (TextOmitted or LineMasked)) { end++; }
            // A line the source already masked or left out stands alone.
            if (lines[start] is TextOmitted or LineMasked) { kept.Add(lines[start]); start++; continue; }
            var entry = lines.Skip(start).Take(end - start).ToList();
            var names = NamesCredential(entry) || (startsInside && start == 0 && !entryStart.IsMatch(lines[0]));
            if (names || afterName) { kept.Add(LineMasked); }
            else { kept.AddRange(entry.Select(MaskLine)); }
            afterName = names;
            start = end;
        }
        return kept;
    }

    internal static bool NamesCredential(IReadOnlyList<string> entry) =>
        FeedbackRedactor.MentionsSensitiveField(string.Concat(entry)) || FeedbackRedactor.MentionsSensitiveField(string.Join('\n', entry));

    [GeneratedRegex(@"^\d{4}-\d\d-\d\dT\d\d:\d\d:\d\d")]
    private static partial Regex EntryStart();

    // Velopack: "[<component>:<process id>] [<HH:mm:ss>] [<level>] <message>".
    [GeneratedRegex(@"^\[[A-Za-z0-9_-]+:\d+\] \[\d\d:\d\d:\d\d\] ")]
    private static partial Regex UpdateEntryStart();

    // Velopack logs paths unquoted, and a folder name with spaces in it (a person's name) would be masked a word at a time,
    // so a path is masked whole first: one in double quotes (which no Windows name holds) to its quote, any other to the end of
    // its line, since a name can hold an apostrophe.
    [GeneratedRegex(@"""[A-Za-z]:\\[^""]*""|(?:\\\\|[A-Za-z]:\\).*$")]
    private static partial Regex UpdatePath();

    static DateTimeOffset Min(DateTimeOffset a, DateTimeOffset b) => a < b ? a : b;

    // The default report keeps a crash record as closed fields only (Eng ruling m266): when, each exception's type and
    // code, and the frames in the app's own code as type and method. Other frames and any other text are not kept.
    internal static string CrashFields(string record)
    {
        var lines = record.Split('\n');
        var space = lines[0].IndexOf(' ');
        var fields = new List<string> { space > 0 && DateTimeOffset.TryParse(lines[0][..space], System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.RoundtripKind, out var at)
            ? at.UtcDateTime.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'") : "time unknown" };
        if (space > 0) { lines[0] = lines[0][(space + 1)..]; }
        var (frames, types) = (0, 0);
        foreach (var raw in lines)
        {
            var line = raw.TrimEnd('\r');
            if (CrashHeader().Match(line) is { Success: true } header && types++ < MaxCrashTypes)
            {
                var type = header.Groups[1].Value;
                var known = type.StartsWith("System.", StringComparison.Ordinal) || type.StartsWith("Microsoft.", StringComparison.Ordinal)
                    || type.StartsWith("Windows.", StringComparison.Ordinal) || type.StartsWith("AgentBridge.", StringComparison.Ordinal);
                fields.Add($"{(known && !FeedbackRedactor.MentionsSensitiveField(type) ? type : "<type masked>")} {header.Groups[2].Value}");
            }
            else if (OwnFrame().Match(line) is { Success: true } frame && frames++ < MaxCrashFrames)
            {
                var name = frame.Groups[1].Value;
                fields.Add("  at " + (name.Length > MaxFrameChars || FeedbackRedactor.MentionsSensitiveField(name) ? "<frame masked>" : name));
            }
        }
        if (fields.Count == 1) { fields.Add("no exception recognized"); }
        return string.Join('\n', fields);
    }

    [GeneratedRegex(@"^([A-Za-z_][A-Za-z0-9_.`+]{0,127}) (0x[0-9A-F]{8})$")]
    private static partial Regex CrashHeader();

    [GeneratedRegex(@"^\s+at (AgentBridge(?:\.{1,2}[A-Za-z_<][A-Za-z0-9_<>`|$]*){1,12})[\[(]")]
    private static partial Regex OwnFrame();

    // Masked with the public rules (m242). A secret becomes the client's own [redacted] mark, which the sender's
    // last check accepts; the typed placeholders for the rest stay as they are.
    string MaskLine(string line)
    {
        if (line == JournalOmitted) { return line; }
        if (line.Length > PublicFeedbackCheck.MaskMaxChars) { return LineTooLong; }
        var masked = Masker is { } masker ? masker(line) : PublicFeedbackCheck.Mask(line, users, machines);
        return masked.Replace("<secret>", FeedbackRedactor.Mark, StringComparison.Ordinal);
    }

    string CleanLog(string text, int max) => Clean(FeedbackRedactor.RedactLogLines(text, privateNames), max);

    internal string Clean(string? text, int max)
    {
        if (FeedbackRedactor.MentionsSensitiveField((text ?? "").Replace(FeedbackRedactor.EscapedMark, "", StringComparison.Ordinal))) { return TextOmitted; }
        var redacted = Sanitize(FeedbackRedactor.Redact(text ?? "", privateNames));
        if (redacted.Length <= max) { return redacted; }
        // Don't cut between the halves of a surrogate pair; the JSON writer rejects a lone half.
        var cut = char.IsHighSurrogate(redacted[max - 1]) ? max - 1 : max;
        var kept = redacted[..cut];
        // The cut must not leave half a placeholder or a key with its value gone: the bundle has to
        // pass the same secret check the sender runs, so back up to an earlier boundary until it does.
        for (var attempt = 0; attempt < 8; attempt++)
        {
            var fragment = DanglingPlaceholder(kept);
            if (fragment >= 0) { kept = kept[..fragment]; }
            if (!FeedbackRedactor.ContainsSecret(kept + "…")) { return kept + "…"; }
            var boundary = kept.TrimEnd().LastIndexOfAny([' ', '\t', '\r', '\n']);
            if (boundary < 0) { break; }
            kept = kept[..boundary];
        }
        return TruncatedMark;
    }

    const string TruncatedMark = "[redacted: truncated]";

    // Start of a trailing piece of a redaction or mask placeholder ([redacted], <user>, <path>, ...) that the cut
    // interrupted, or -1.
    static int DanglingPlaceholder(string text)
    {
        foreach (var placeholder in new[] { FeedbackRedactor.Mark, FeedbackRedactor.EscapedMark, "<user>", "<host>", "<path>", "<machine>", "<email>", "<url>", "<ip>", "<id>" })
        {
            var open = placeholder[0];
            var start = text.LastIndexOf(open);
            if (start >= 0 && text.Length - start < placeholder.Length && placeholder.StartsWith(text[start..], StringComparison.Ordinal)) { return start; }
        }
        return -1;
    }

    // Lone surrogates cannot be written as UTF-8 JSON.
    static string Sanitize(string text)
    {
        for (var i = 0; i < text.Length; i++)
        {
            var c = text[i];
            if (char.IsHighSurrogate(c) && i + 1 < text.Length && char.IsLowSurrogate(text[i + 1])) { i++; continue; }
            if (char.IsSurrogate(c))
            {
                var chars = text.ToCharArray();
                for (var j = 0; j < chars.Length; j++)
                {
                    if (char.IsHighSurrogate(chars[j]) && j + 1 < chars.Length && char.IsLowSurrogate(chars[j + 1])) { j++; }
                    else if (char.IsSurrogate(chars[j])) { chars[j] = '\uFFFD'; }
                }
                return new string(chars);
            }
        }
        return text;
    }

    static string Base64Url(byte[] bytes) => Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    // Sizes an item by the bytes written since the last one; flushing keeps the count exact.
    static long Mark(Utf8JsonWriter w, MemoryStream buffer) { w.Flush(); return buffer.Length; }

    static FeedbackItem Item(string id, string label, string summary, Utf8JsonWriter w, MemoryStream buffer, ref long mark, bool optional)
    {
        w.Flush();
        var bytes = buffer.Length - mark;
        mark = buffer.Length;
        return new FeedbackItem(id, label, summary, bytes, optional);
    }
}
