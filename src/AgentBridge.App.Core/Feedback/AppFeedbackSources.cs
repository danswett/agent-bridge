using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using AgentBridge.Local;
using AgentBridge.Protocol;

namespace AgentBridge.App.Core.Feedback;

// What the real "Send feedback" reads (#738 S3c): the app's own files and the sources it already
// has (the host's agent report, session.history). Every read is read-only and keeps nothing; a
// missing, locked or malformed file leaves that source empty rather than failing the bundle.
public sealed partial class AppFeedbackSources : IFeedbackSources
{
    // Fail closed rather than take an unchecked tail of a log that exceeds this bound.
    const int MaxLogFileChars = 4 * 1024 * 1024;

    readonly Func<FeedbackEnvironment> environment;
    readonly string appFolder;
    readonly string settingsFile;
    readonly Func<CancellationToken, Task<AgentReadinessReport?>> agents;
    readonly Func<string, int, CancellationToken, Task<HistoryResult?>> history;

    // appFolder holds app.log (and app.log.1) and crash.log, as AppLog and CrashLog write them.
    // agents: this machine's host report (null when the host cannot say). history: session.history
    // for one session, newest page; null when there is no host to ask.
    public AppFeedbackSources(
        Func<FeedbackEnvironment> environment,
        string appFolder,
        string settingsFile,
        Func<CancellationToken, Task<AgentReadinessReport?>> agents,
        Func<string, int, CancellationToken, Task<HistoryResult?>> history)
    {
        this.environment = environment;
        this.appFolder = appFolder;
        this.settingsFile = settingsFile;
        this.agents = agents;
        this.history = history;
    }

    // The parts that need no host: what the OS and the protocol say. channel is the update channel
    // the app follows, hostVersions the versions of the hosts it is connected to.
    public static FeedbackEnvironment Describe(string appVersion, string channel, IReadOnlyList<string> hostVersions) =>
        new(appVersion, channel, RuntimeInformation.OSDescription, RuntimeInformation.ProcessArchitecture.ToString(), ProtocolJson.Version, hostVersions);

    // The app's diagnostics journal (#737), the one its crashes and update steps go to; null leaves the item unavailable.
    // Opened on first use (its file is loaded then), so it is resolved off the caller's thread, within the gather's bound.
    public Func<AgentBridge.Host.Core.Diagnostics.IDiagnosticsJournalReader?>? Diagnostics { get; init; }

    public async Task<FeedbackDiagnostics?> DiagnosticsAsync(int max, CancellationToken cancellationToken)
    {
        if (Diagnostics is not { } open || await Task.Run(open, cancellationToken).WaitAsync(cancellationToken) is not { } journal) { return null; }
        var read = await journal.ReadAsync(max, FeedbackLimits.MaxDiagnosticsBytes * 4, cancellationToken);
        return new(read.Entries, read.OmittedByLimit);
    }

    // The folders Windows Error Reporting keeps reports in (ReportArchive and ReportQueue, the person's and the machine's).
    // Empty leaves the item unavailable.
    public IReadOnlyList<string> WerFolders { get; init; } = [];

    // A report folder holds one Report.wer; folders and files past these bounds are not read.
    const int MaxWerFolders = 4096;
    const long MaxWerFileBytes = 512 * 1024;

    public Task<IReadOnlyList<string>?> WerRecordsAsync(int max, CancellationToken cancellationToken)
    {
        if (WerFolders.Count == 0) { return Task.FromResult<IReadOnlyList<string>?>(null); }
        var found = new List<(DateTime At, string Text)>();
        var readable = false;
        var unreadable = false;
        foreach (var root in WerFolders)
        {
            List<string> folders;
            try { folders = [.. Directory.EnumerateDirectories(root).Take(MaxWerFolders)]; }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { continue; }
            readable = true;
            foreach (var folder in folders)
            {
                cancellationToken.ThrowIfCancellationRequested();
                // WER names a folder after the program (cut short), so most are skipped unread.
                var name = Path.GetFileName(folder);
                if (!name.Contains("agentbridge", StringComparison.OrdinalIgnoreCase) && !name.Contains("agent-bridge", StringComparison.OrdinalIgnoreCase)) { continue; }
                if (ReadWer(Path.Combine(folder, "Report.wer"), ref unreadable) is not { } text) { continue; }
                var pairs = WerReport.Parse(text);
                if (WerReport.Program(pairs) is { } program && WerReport.OwnPrograms.Contains(program))
                {
                    found.Add((WerReport.Time(pairs) ?? DateTime.MinValue, text));
                }
            }
        }
        // A report of ours that could not be read is not "no reports": with nothing read, the item is unavailable.
        if (!readable || (found.Count == 0 && unreadable)) { return Task.FromResult<IReadOnlyList<string>?>(null); }
        // With some read and some not, the list ends with the notice, so the item reads as partial rather than complete.
        IEnumerable<string> records = found.OrderByDescending(r => r.At).Take(Math.Max(0, max)).Select(r => r.Text);
        return Task.FromResult<IReadOnlyList<string>?>([.. unreadable ? records.Append(FeedbackBundleSource.WerUnreadable) : records]);
    }

    // Reads the Application event log with a query, newest first, as event XML, at most the given number of entries; null
    // when the log cannot be read. Unset leaves the item unavailable.
    public Func<string, int, CancellationToken, IReadOnlyList<string>?>? EventLog { get; init; }

    // Candidate entries scanned for ones about our programs.
    const int MaxEventScan = 200;

    public Task<IReadOnlyList<string>?> EventLogRecordsAsync(int max, CancellationToken cancellationToken)
    {
        if (EventLog?.Invoke(EventLogReport.Query, MaxEventScan, cancellationToken) is not { } events) { return Task.FromResult<IReadOnlyList<string>?>(null); }
        return Task.FromResult<IReadOnlyList<string>?>([.. events.Where(EventLogReport.IsOwn).Take(Math.Max(0, max))]);
    }

    // Velopack's log for this app (its update steps) and this machine's host log; unset leaves each item unavailable.
    public string? UpdateLogFile { get; init; }
    public string? HostLogFile { get; init; }

    // Only this much of a log's end is read.
    const int MaxTailBytes = 256 * 1024;

    public Task<FeedbackLogTail?> UpdateLogAsync(CancellationToken cancellationToken) => Task.FromResult(Tail(UpdateLogFile));

    public Task<FeedbackLogTail?> HostLogAsync(CancellationToken cancellationToken) => Task.FromResult(Tail(HostLogFile));

    // A log's whole lines in its last MaxTailBytes, oldest first: a line still being written is left out, and so is the first
    // piece when the read starts inside the file. Null when the file is missing or cannot be read.
    static FeedbackLogTail? Tail(string? path)
    {
        if (path is null) { return null; }
        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            var start = Math.Max(0, stream.Length - MaxTailBytes);
            stream.Seek(start, SeekOrigin.Begin);
            var bytes = new byte[(int)(stream.Length - start)];
            var read = stream.ReadAtLeast(bytes, bytes.Length, throwOnEndOfStream: false);
            var pieces = Encoding.UTF8.GetString(bytes, 0, read).TrimStart('\uFEFF').Split('\n');
            var first = start > 0 ? 1 : 0;
            if (pieces.Length - 1 <= first) { return new([], start > 0); }
            return new([.. pieces[first..^1].Select(l => l.TrimEnd('\r')).Where(l => l.Length > 0)], start > 0);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return null; }
    }

    // Report.wer is UTF-16 with a byte order mark. Read at most one byte past the bound, so a file still growing cannot pass it.
    // A folder with no Report.wer is skipped; any other read failure sets unreadable.
    static string? ReadWer(string path, ref bool unreadable)
    {
        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            var buffer = new byte[MaxWerFileBytes + 1];
            var read = 0;
            for (int n; read < buffer.Length && (n = stream.Read(buffer, read, buffer.Length - read)) > 0;) { read += n; }
            if (read > MaxWerFileBytes) { return null; }
            using var reader = new StreamReader(new MemoryStream(buffer, 0, read), Encoding.Unicode, true);
            return reader.ReadToEnd();
        }
        catch (Exception e) when (e is FileNotFoundException or DirectoryNotFoundException) { return null; }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { unreadable = true; return null; }
    }

    public FeedbackEnvironment Environment() => environment();

    public async Task<IReadOnlyList<FeedbackAgent>> DetectAgentsAsync(CancellationToken cancellationToken)
    {
        try
        {
            var report = await agents(cancellationToken);
            if (report is null) { return []; }
            return [.. report.Agents
                .Where(a => a.Executable is not null)
                .Select(a => new FeedbackAgent(a.Label, string.IsNullOrWhiteSpace(a.Version) ? null : a.Version))];
        }
        catch (Exception e) when (e is not OperationCanceledException) { return []; }
    }

    public Task<IReadOnlyDictionary<string, string>> ConfigAsync(CancellationToken cancellationToken)
    {
        var found = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        try
        {
            var text = ReadAll(settingsFile);
            if (text is not null)
            {
                using var doc = JsonDocument.Parse(text);
                if (doc.RootElement.ValueKind == JsonValueKind.Object)
                {
                    foreach (var p in doc.RootElement.EnumerateObject())
                    {
                        if (p.Value.ValueKind is JsonValueKind.String or JsonValueKind.Number or JsonValueKind.True or JsonValueKind.False)
                        {
                            found[p.Name] = p.Value.ToString();
                        }
                    }
                    // The app stores a flag; the bundle's allow-list names the channel.
                    if (!found.ContainsKey("updateChannel"))
                    {
                        found["updateChannel"] = !doc.RootElement.TryGetProperty("prereleases", out var pre) || pre.ValueKind != JsonValueKind.False ? "prerelease" : "stable";
                    }
                }
            }
        }
        catch (Exception e) when (e is JsonException or IOException or UnauthorizedAccessException or InvalidOperationException) { found.Clear(); }
        return Task.FromResult<IReadOnlyDictionary<string, string>>(found);
    }

    public Task<IReadOnlyList<string>> JournalTailAsync(int maxLines, CancellationToken cancellationToken)
    {
        if (maxLines <= 0) { return Task.FromResult<IReadOnlyList<string>>([]); }
        // The rotated file is older, so it comes first.
        var lines = new List<string>();
        foreach (var name in new[] { "app.log.1", "app.log" })
        {
            cancellationToken.ThrowIfCancellationRequested();
            var (text, tooLarge) = ReadBoundedLog(Path.Combine(appFolder, name));
            if (tooLarge || (text is not null && (IncompleteLine(text) || FeedbackRedactor.MentionsSensitiveField(text))))
            {
                return Task.FromResult<IReadOnlyList<string>>([FeedbackBundleSource.JournalOmitted]);
            }
            if (text is not null) { lines.AddRange(text.Split('\n', StringSplitOptions.RemoveEmptyEntries).Select(l => l.TrimEnd('\r'))); }
        }
        return Task.FromResult<IReadOnlyList<string>>(lines.Count > maxLines ? [FeedbackBundleSource.JournalOmitted] : lines);
    }

    // The default report's log (Eng ruling m266): the entries written from LogBefore ahead of `at` (wide: from the start) to LogAfter past it,
    // the newest whole entries within MaxJournalLines lines, and the newest last-state line in the log. An entry is a timed
    // line and the untimed lines AppLog continued it on; a line still being written (no newline yet) is left out. The
    // gather does not wait: `at` is when the person asked to report. An entry that names a credential is masked in
    // place as one LineMasked line, its continuations with it, and so is the entry after it, since a bare value can be
    // logged as its own entry; this is decided over the whole log before the window and line cap are cut (Eng ruling m266).
    // Raw: the gatherer masks every line before it is shown or sent.
    public Task<FeedbackLogWindow?> LogWindowAsync(DateTimeOffset at, bool wide, CancellationToken cancellationToken)
    {
        var from = wide ? DateTimeOffset.MinValue : at - FeedbackLimits.LogBefore;
        var cap = wide ? FeedbackLimits.MaxAdditionalLogLines : FeedbackLimits.MaxJournalLines;
        var to = at + FeedbackLimits.LogAfter;
        var entries = new List<(DateTimeOffset? At, List<string> Lines)>();
        foreach (var name in new[] { "app.log.1", "app.log" })
        {
            cancellationToken.ThrowIfCancellationRequested();
            var (text, tooLarge) = ReadBoundedLog(Path.Combine(appFolder, name));
            if (tooLarge) { return Task.FromResult<FeedbackLogWindow?>(new([FeedbackBundleSource.JournalOmitted], null)); }
            if (text is null) { continue; }
            var lines = text.Split('\n');
            // The last piece is "" after a final newline, or a line still being written.
            foreach (var raw in lines[..^1])
            {
                var line = raw.TrimEnd('\r');
                if (line.Length == 0) { continue; }
                var stamp = Stamp(line);
                if (stamp is not null || entries.Count == 0) { entries.Add((stamp, [line])); }
                else { entries[^1].Lines.Add(line); }
            }
        }
        var kept = new List<IReadOnlyList<string>>();
        string? lastState = null;
        var afterName = false;
        foreach (var (when, lines) in entries)
        {
            var names = FeedbackBundleSource.NamesCredential(lines);
            var omitted = names || afterName;
            afterName = names;
            var body = lines[0][(lines[0].IndexOf(' ') + 1)..];
            if (when is not null && body.StartsWith(UiHangWatchdog.LastStateLine, StringComparison.Ordinal)) { lastState = omitted ? FeedbackBundleSource.LineMasked : body; }
            if (when is { } t && t >= from && t <= to) { kept.Add(omitted ? [FeedbackBundleSource.LineMasked] : lines); }
        }
        var count = 0;
        var newest = kept.AsEnumerable().Reverse().TakeWhile(e => (count += e.Count) <= cap).Reverse().SelectMany(e => e).ToList();
        return Task.FromResult<FeedbackLogWindow?>(new(newest, lastState));
    }

    // AppLog begins an entry with the local time and its offset ("O"), then a space.
    static DateTimeOffset? Stamp(string line)
    {
        if (!RecordStart().IsMatch(line)) { return null; }
        var space = line.IndexOf(' ');
        var head = space < 0 ? line : line[..space];
        return DateTimeOffset.TryParse(head, System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.RoundtripKind, out var parsed) ? parsed : null;
    }

    public Task<IReadOnlyList<string>> CrashRecordsAsync(int max, CancellationToken cancellationToken)
    {
        if (max <= 0) { return Task.FromResult<IReadOnlyList<string>>([]); }
        var (text, tooLarge) = ReadBoundedLog(Path.Combine(appFolder, "crash.log"));
        // The gatherer keeps only closed fields of each record, so a sensitive word in the text no longer withholds them all.
        if (tooLarge || (text is not null && IncompleteLine(text)))
        {
            return Task.FromResult<IReadOnlyList<string>>([FeedbackBundleSource.CrashOmitted]);
        }
        if (text is null) { return Task.FromResult<IReadOnlyList<string>>([]); }
        // CrashLog writes "<ISO time> <exception text>\n"; the text spans lines, so a record
        // begins at a line that starts with a timestamp.
        var records = new List<StringBuilder>();
        foreach (var line in text.Split('\n'))
        {
            var l = line.TrimEnd('\r');
            if (RecordStart().IsMatch(l)) { records.Add(new StringBuilder(l)); }
            else if (records.Count > 0) { records[^1].Append('\n').Append(l); }
            else if (!string.IsNullOrWhiteSpace(l)) { return Task.FromResult<IReadOnlyList<string>>([FeedbackBundleSource.CrashOmitted]); }
        }
        return Task.FromResult<IReadOnlyList<string>>([.. records.Select(r => r.ToString().TrimEnd()).Reverse().Take(max)]);
    }

    public async Task<IReadOnlyList<FeedbackSessionTurn>?> SessionTurnsAsync(string sessionId, int max, CancellationToken cancellationToken)
    {
        // A failure to read propagates: the gatherer tells "the host could not say" (SessionUnavailable)
        // from "no such session" (null).
        var page = await history(sessionId, Math.Clamp(max, 1, HistoryLimits.MaxTurns), cancellationToken)
            ?? throw new InvalidOperationException("No host to ask for the session's history.");
        if (page.Missing == true) { return null; }
        if (page.Unavailable is not null || page.Stale == true || page.Turns is null) { throw new InvalidOperationException("The host has no history for this session."); }

        if (page.Partial == true || page.Before is not null || page.Start is null || page.Start.Limited == true || page.Turns.Count > max
            || page.Turns.Any(t => t.Unreadable == true || t.Truncated == true || t.PartsMore is > 0
                || t.Prompt?.Truncated == true || t.Parts.Any(p => p.Truncated == true || p.Kind == HistoryPartKind.Unknown
                    || (p.Kind == HistoryPartKind.Response && p.Text is null)))
            || FeedbackRedactor.MentionsSensitiveField(JsonSerializer.Serialize(page, ProtocolJson.Options)))
        {
            return [new FeedbackSessionTurn("user", FeedbackBundleSource.TurnsOmitted, DateTimeOffset.UnixEpoch)];
        }

        var turns = new List<FeedbackSessionTurn>();
        foreach (var t in page.Turns)
        {
            if (t.Prompt is { } p) { turns.Add(new FeedbackSessionTurn(p.From is null or UserMessageFrom.Person ? "user" : "other", p.Text, t.At)); }
            foreach (var part in t.Parts)
            {
                if (part.Kind == HistoryPartKind.Response && part.Text is { } text) { turns.Add(new FeedbackSessionTurn("assistant", text, part.At)); }
            }
        }
        if (turns.Count > max)
        {
            return [new FeedbackSessionTurn("user", FeedbackBundleSource.TurnsOmitted, DateTimeOffset.UnixEpoch)];
        }
        return turns;
    }

    static bool IncompleteLine(string text) => text.Length > 0 && !text.EndsWith('\n');

    static (string? Text, bool TooLarge) ReadBoundedLog(string path)
    {
        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var reader = new StreamReader(stream, new UTF8Encoding(false, true), true);
            var chars = new char[MaxLogFileChars + 1];
            var count = reader.ReadBlock(chars, 0, chars.Length);
            return count > MaxLogFileChars ? (null, true) : (new string(chars, 0, count), false);
        }
        catch (FileNotFoundException) { return (null, false); }
        catch (DirectoryNotFoundException) { return (null, false); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or DecoderFallbackException) { return (null, true); }
    }

    // Shared with the app, which appends while this reads.
    static string? ReadAll(string path)
    {
        try
        {
            if (!File.Exists(path)) { return null; }
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var reader = new StreamReader(stream, new UTF8Encoding(false), true);
            return reader.ReadToEnd();
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return null; }
    }

    [GeneratedRegex(@"^\d{4}-\d\d-\d\dT\d\d:\d\d:\d\d")]
    private static partial Regex RecordStart();
}
