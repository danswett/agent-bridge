using System.Globalization;
using System.Text;
using System.Text.Json;
using AgentBridge.Host.Core.Parsing;
using AgentBridge.Protocol;

namespace AgentBridge.Host.Delivery.Launch;

// Recent sessions that could be resumed, from each agent's own store, as agent-ha-bridge reads
// them (Get-BridgeResumableSessions and the per-agent readers in hooks/session-launch.ps1):
//   * Copilot: ~/.copilot/session-state/<id>/, workspace.yaml's cwd, summary and updated_at,
//     else the first prompt in events.jsonl;
//   * Claude: ~/.claude/projects/<folder>/<id>.jsonl, its custom title, else its AI title, else
//     the first prompt, and the cwd its prompts record;
//   * Codex: ~/.codex/sessions/**/rollout-*.jsonl, its session_meta's id and cwd, and the thread
//     name from session_index.jsonl, else the first prompt.
// A session with nothing to call it by was opened and closed without a prompt, and is left
// out. Only the newest ScanLimit of each are read: a Claude or Codex session records its folder
// inside its transcript, so judging whether it is in an approved folder means opening it.
public sealed class ResumableStore(string copilotHome, string claudeHome, string codexHome) : IDisposable
{
    public const int ScanLimit = 200;
    const int Ends = 64 * 1024;

    // #7698: each agent's list, read once and kept until a watcher on that agent's store reports a change; no age ends it.
    // A watcher's error or overflow drops it and the watch, and a store that cannot be watched (not there yet) is read on each ask.
    sealed class Kept
    {
        public readonly Lock Reading = new();
        public int Version;
        public IReadOnlyList<ResumeEntry>? Entries;
        public FileSystemWatcher[]? Watchers;
        public int Scans;
        public int Losses;
    }

    readonly Lock gate = new();
    readonly Dictionary<string, Kept> kept = new(StringComparer.Ordinal) { ["claude"] = new(), ["codex"] = new(), ["copilot"] = new() };
    bool disposed;

    // The IO failures the readers below have passed over on this thread; a read that passed any over is not kept (#10011).
    [ThreadStatic] static int failures;

    internal Action<string>? Scanned { get; set; }
    internal Action<string, FileSystemWatcher[]>? Watching { get; set; }
    // #7697: each change a watcher reports or a Forget makes, with the session it is of when its path names one.
    internal Action<string?>? Touched { get; set; }

    internal int Scans(string agent) => Volatile.Read(ref kept[agent].Scans);

    // #10068.5: moves with each read that passed a failure over, so a caller can tell a list that may have left a session out
    // (and that a later full read could not tell apart by its mark) from a whole one. A change alone needs no count: a read after
    // it lists what the next mark lists.
    long moves;
    internal long Moves => Interlocked.Read(ref moves);

    // Every agent's candidates, each list newest first. Reading them opens hundreds of files, so
    // concurrent askers wait for the one read and share it, and nothing is read again until it changes.
    public IReadOnlyList<ResumeEntry> Read(IReadOnlyCollection<string> agents)
    {
        var entries = new List<ResumeEntry>();
        foreach (var agent in (string[])["claude", "codex", "copilot"])
        {
            if (agents.Contains(agent)) { entries.AddRange(ReadKept(agent)); }
        }
        return entries;
    }

    IReadOnlyList<ResumeEntry> ReadKept(string agent)
    {
        var k = kept[agent];
        lock (k.Reading)
        {
            int version;
            lock (gate)
            {
                if (k.Entries is { } entries) { return entries; }
                version = k.Version;
            }
            // Watched before the read, so a change made during it is seen and the read not kept.
            var watched = Watch(agent, k);
            Interlocked.Increment(ref k.Scans);
            var failed = failures;
            IReadOnlyList<ResumeEntry> read = [.. agent switch { "claude" => Claude(), "codex" => Codex(), _ => Copilot() }];
            Scanned?.Invoke(agent);
            lock (gate)
            {
                if (watched && !disposed && k.Version == version && failures == failed) { k.Entries = read; }
                if (failures != failed) { Interlocked.Increment(ref moves); }
            }
            return read;
        }
    }

    bool Watch(string agent, Kept k)
    {
        int losses;
        lock (gate)
        {
            if (disposed) { return false; }
            if (k.Watchers is not null) { return true; }
            losses = k.Losses;
        }
        (string Folder, string Filter, bool Subdirectories)[] roots = agent switch
        {
            "claude" => [(Path.Combine(claudeHome, "projects"), "", true)],
            "codex" => [(Path.Combine(codexHome, "sessions"), "", true), (codexHome, "session_index.jsonl", false)],
            _ => [(Path.Combine(copilotHome, "session-state"), "", true)],
        };
        var watchers = new List<FileSystemWatcher>();
        try
        {
            foreach (var (folder, filter, subdirectories) in roots)
            {
                if (!Directory.Exists(folder)) { break; }
                var w = new FileSystemWatcher(folder, filter)
                {
                    IncludeSubdirectories = subdirectories,
                    InternalBufferSize = 64 * 1024,
                    NotifyFilter = NotifyFilters.FileName | NotifyFilters.DirectoryName | NotifyFilters.LastWrite | NotifyFilters.Size,
                };
                watchers.Add(w);
                w.Changed += (_, e) => Changed(agent, e.FullPath);
                w.Created += (_, e) => Changed(agent, e.FullPath);
                w.Deleted += (_, e) => Changed(agent, e.FullPath);
                w.Renamed += (_, e) => Changed(agent, e.FullPath);
                w.Error += (_, _) => Lost(agent);
                w.EnableRaisingEvents = true;
            }
            if (watchers.Count == roots.Length) { Watching?.Invoke(agent, [.. watchers]); }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException or PlatformNotSupportedException) { }
        if (watchers.Count == roots.Length)
        {
            lock (gate)
            {
                // A watcher that errored while starting is not trusted.
                if (!disposed && k.Watchers is null && k.Losses == losses) { k.Watchers = [.. watchers]; return true; }
            }
        }
        foreach (var w in watchers) { w.Dispose(); }
        lock (gate) { return !disposed && k.Watchers is not null; }
    }

    internal void Changed(string agent, string? path = null)
    {
        var k = kept[agent];
        bool open;
        lock (gate) { k.Version++; k.Entries = null; open = !disposed; }
        if (open) { Touched?.Invoke(path is null ? null : SessionOf(agent, path)); }
    }

    internal void Lost(string agent)
    {
        var k = kept[agent];
        FileSystemWatcher[]? watchers;
        bool open;
        lock (gate) { k.Version++; k.Losses++; k.Entries = null; watchers = k.Watchers; k.Watchers = null; open = !disposed; }
        foreach (var w in watchers ?? []) { w.Dispose(); }
        if (open) { Touched?.Invoke(null); }
    }

    // The session a store path is of: session-state/<id>/..., projects/<folder>/<id>.jsonl (or <id>/...), rollout-...-<id>.jsonl.
    // Null for anything else (codex's session_index.jsonl, a dated folder), which may be of any session.
    string? SessionOf(string agent, string path)
    {
        var root = agent switch
        {
            "claude" => Path.Combine(claudeHome, "projects"),
            "codex" => Path.Combine(codexHome, "sessions"),
            _ => Path.Combine(copilotHome, "session-state"),
        };
        var relative = Path.GetRelativePath(root, path);
        if (Path.IsPathRooted(relative) || relative.StartsWith("..", StringComparison.Ordinal)) { return null; }
        var parts = relative.Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        var name = agent switch
        {
            "copilot" => parts[0],
            "claude" => parts.Length > 1 ? Path.GetFileNameWithoutExtension(parts[1]) : null,
            _ => Path.GetFileNameWithoutExtension(parts[^1]) is { Length: > 36 } file && file.StartsWith("rollout-", StringComparison.Ordinal) ? file[^36..] : null,
        };
        return Guid.TryParseExact(name, "D", out _) ? name : null;
    }

    public void Forget()
    {
        foreach (var agent in kept.Keys) { Changed(agent); }
    }

    public void Dispose()
    {
        lock (gate) { disposed = true; }
        foreach (var agent in kept.Keys) { Lost(agent); }
    }
    // One session by its id, whatever its age, uncached: a restore after a reboot (#780) names the
    // session it wants, and Read keeps only the newest ScanLimit of each agent, which an older one
    // falls outside.
    public ResumeEntry? Find(string id, IReadOnlyCollection<string> agents)
    {
        if (!Guid.TryParseExact(id, "D", out _)) { return null; }
        var found = Enumerable.Empty<ResumeEntry>();
        if (agents.Contains("claude")) { found = found.Concat(Claude(id)); }
        if (agents.Contains("codex")) { found = found.Concat(Codex(id)); }
        if (agents.Contains("copilot")) { found = found.Concat(Copilot(id)); }
        return found.FirstOrDefault(e => string.Equals(e.Id, id, StringComparison.OrdinalIgnoreCase));
    }

    // Only: the one session's, read whatever its age.
    IEnumerable<ResumeEntry> Copilot(string? only = null)
    {
        var root = Path.Combine(copilotHome, "session-state");
        var dirs = SafeDirectories(root).Where(d => only is null || string.Equals(Path.GetFileName(d), only, StringComparison.OrdinalIgnoreCase));
        foreach (var dir in Newest(dirs, CopilotActivity, only is null))
        {
            var id = Path.GetFileName(dir);
            if (!Guid.TryParseExact(id, "D", out _)) { continue; }
            string? summary = null, folder = null;
            DateTimeOffset updated = Directory.GetLastWriteTimeUtc(dir);
            var yaml = ReadYaml(Path.Combine(dir, "workspace.yaml"));
            if (yaml.TryGetValue("cwd", out var cwd)) { folder = cwd; }
            if (yaml.TryGetValue("summary", out var s)) { summary = s; }
            else if (yaml.TryGetValue("name", out var n)) { summary = n; }
            if (yaml.TryGetValue("updated_at", out var u) && DateTimeOffset.TryParse(u, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var t)) { updated = t; }
            var events = Path.Combine(dir, "events.jsonl");
            if (File.Exists(events))
            {
                updated = File.GetLastWriteTimeUtc(events);
                if (string.IsNullOrWhiteSpace(summary)) { summary = FirstPrompt(events, Ends); }
            }
            if (string.IsNullOrWhiteSpace(summary))
            {
                // Listed, one with nothing to call it by was never used. Asked for by its id (a
                // restore after a reboot), it is known live once, so it is still resumable: refused
                // as "No resumable session", it was never restored (Copilot on #837).
                if (only is null) { continue; }
                summary = "Copilot session";
            }
            yield return new ResumeEntry(id.ToLowerInvariant(), AgentKind.Copilot, "copilot", summary, folder, updated);
        }
    }

    // A Copilot session's first prompt as a title, from the user.message lines in the first and
    // last `ends` bytes of its events.jsonl; "" when none is one.
    public static string FirstPrompt(string events, int ends) => FirstPrompt(events, ends, out _);

    // The same, and whether the file could be read at all: "" is also what an unreadable one gives.
    public static string FirstPrompt(string events, int ends, out bool read)
    {
        foreach (var line in FileEnds(events, ends, out read))
        {
            if (!line.Contains("\"user.message\"", StringComparison.Ordinal)) { continue; }
            if (Parse(line) is { } r && Str(r, "type") == "user.message"
                && r.TryGetProperty("data", out var data) && data.ValueKind == JsonValueKind.Object && data.TryGetProperty("content", out var content)
                && PromptSummary(content) is { Length: > 0 } prompt)
            {
                return prompt;
            }
        }
        return "";
    }

    // When a Copilot session was last used: its transcript is appended to in place, which does
    // not touch the folder's own time, so a session reopened yesterday after a year would rank
    // by the year and fall outside the scan.
    static DateTime CopilotActivity(string dir)
    {
        var events = File.GetLastWriteTimeUtc(Path.Combine(dir, "events.jsonl"));
        var folder = Directory.GetLastWriteTimeUtc(dir);
        return events > folder ? events : folder;
    }

    IEnumerable<ResumeEntry> Claude(string? only = null)
    {
        var projects = Path.Combine(claudeHome, "projects");
        // Only each project folder's own files: subagent transcripts live in folders below.
        var files = SafeDirectories(projects).SelectMany(d => SafeFiles(d, "*.jsonl", recurse: false))
            .Where(f => only is null || string.Equals(Path.GetFileNameWithoutExtension(f), only, StringComparison.OrdinalIgnoreCase));
        foreach (var file in Newest(files, File.GetLastWriteTimeUtc, only is null))
        {
            var id = Path.GetFileNameWithoutExtension(file);
            if (!Guid.TryParseExact(id, "D", out _)) { continue; }
            string custom = "", ai = "", prompt = "", folder = "";
            foreach (var line in FileEnds(file))
            {
                if (!line.Contains("\"custom-title\"", StringComparison.Ordinal) && !line.Contains("\"ai-title\"", StringComparison.Ordinal) && !line.Contains("\"user\"", StringComparison.Ordinal)) { continue; }
                if (Parse(line) is not { } r || Str(r, "type") is not { } type) { continue; }
                // A title as the host's parser takes it (ClaudeTitle, #4795): a sidechain's is not the session's, a blank one changes nothing.
                var sidechain = r.TryGetProperty("isSidechain", out var side) && side.ValueKind == JsonValueKind.True;
                switch (type)
                {
                    case "custom-title" when !sidechain: custom = ClaudeTitle.Clean(Str(r, "customTitle")) ?? custom; break;
                    case "ai-title" when !sidechain: ai = ClaudeTitle.Clean(Str(r, "aiTitle")) ?? ai; break;
                    case "user":
                        if (folder.Length == 0) { folder = Str(r, "cwd") ?? ""; }
                        var meta = r.TryGetProperty("isMeta", out var m) && m.ValueKind == JsonValueKind.True;
                        if (prompt.Length == 0 && !meta && r.TryGetProperty("message", out var msg) && msg.ValueKind == JsonValueKind.Object && msg.TryGetProperty("content", out var content))
                        {
                            prompt = PromptSummary(content);
                        }
                        break;
                }
            }
            var summary = custom.Length > 0 ? custom : ai.Length > 0 ? ai : prompt;
            if (summary.Length == 0) { continue; }
            yield return new ResumeEntry(id.ToLowerInvariant(), AgentKind.Claude, "claude", summary, folder.Length > 0 ? folder : null, File.GetLastWriteTimeUtc(file));
        }
    }

    IEnumerable<ResumeEntry> Codex(string? only = null)
    {
        var names = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var index = Path.Combine(codexHome, "session_index.jsonl");
        if (File.Exists(index))
        {
            foreach (var line in FileEnds(index))
            {
                if (Parse(line) is { } r && Str(r, "id") is { } id && Str(r, "thread_name") is { Length: > 0 } name) { names[id] = name; }
            }
        }
        // A rollout's name ends with its session's id.
        var files = SafeFiles(Path.Combine(codexHome, "sessions"), "rollout-*.jsonl", recurse: true)
            .Where(f => only is null || Path.GetFileNameWithoutExtension(f).EndsWith(only, StringComparison.OrdinalIgnoreCase));
        foreach (var file in Newest(files, File.GetLastWriteTimeUtc, only is null))
        {
            string id = "", folder = "", prompt = "";
            foreach (var line in FileEnds(file))
            {
                // The prompt is in the older user_message event, or the newer item_completed
                // one carrying a UserMessage (as CodexParser reads both).
                if (!line.Contains("\"session_meta\"", StringComparison.Ordinal) && !line.Contains("\"user_message\"", StringComparison.Ordinal)
                    && !line.Contains("\"UserMessage\"", StringComparison.Ordinal)) { continue; }
                if (Parse(line) is not { } r || !r.TryGetProperty("payload", out var payload) || payload.ValueKind != JsonValueKind.Object) { continue; }
                if (Str(r, "type") == "session_meta")
                {
                    id = Str(payload, "id") ?? id;
                    folder = Str(payload, "cwd") ?? folder;
                }
                else if (prompt.Length == 0 && Str(payload, "type") == "user_message" && payload.TryGetProperty("message", out var message))
                {
                    prompt = PromptSummary(message);
                }
                else if (prompt.Length == 0 && Str(payload, "type") == "item_completed" && payload.TryGetProperty("item", out var item) && item.ValueKind == JsonValueKind.Object
                    && Str(item, "type") == "UserMessage" && item.TryGetProperty("content", out var content))
                {
                    prompt = PromptSummary(content);
                }
            }
            if (!Guid.TryParseExact(id, "D", out _)) { continue; }
            var summary = names.TryGetValue(id, out var n) ? n : prompt;
            if (summary.Length == 0) { continue; }
            yield return new ResumeEntry(id.ToLowerInvariant(), AgentKind.Codex, "codex", summary, folder.Length > 0 ? folder : null, File.GetLastWriteTimeUtc(file));
        }
    }

    // A prompt as a title, or "" for text that is not one: the wrappers the CLIs record around
    // slash commands, environment context and caveats all start with a tag.
    internal static string PromptSummary(JsonElement content)
    {
        var text = "";
        if (content.ValueKind == JsonValueKind.String) { text = content.GetString() ?? ""; }
        else if (content.ValueKind == JsonValueKind.Array)
        {
            foreach (var part in content.EnumerateArray())
            {
                if (part.ValueKind != JsonValueKind.Object || Str(part, "text") is not { } t) { continue; }
                if (Str(part, "type") is { } type && type is not ("text" or "input_text")) { continue; }
                text = t;
                break;
            }
        }
        text = Collapse(text);
        return text.StartsWith('<') ? "" : text;
    }

    internal static string Collapse(string text)
    {
        var b = new StringBuilder(text.Length);
        var space = false;
        foreach (var c in text)
        {
            if (char.IsWhiteSpace(c) || char.IsControl(c)) { space = b.Length > 0; continue; }
            if (space) { b.Append(' '); space = false; }
            b.Append(c);
        }
        return b.ToString();
    }

    static IEnumerable<string> Newest(IEnumerable<string> paths, Func<string, DateTime> written, bool limited = true)
    {
        var list = new List<(string Path, DateTime At)>();
        foreach (var p in paths)
        {
            try { list.Add((p, written(p))); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { failures++; }
        }
        return list.OrderByDescending(x => x.At).Take(limited ? ScanLimit : int.MaxValue).Select(x => x.Path);
    }

    static IEnumerable<string> SafeDirectories(string root)
    {
        try { return Directory.Exists(root) ? Directory.EnumerateDirectories(root).ToList() : []; }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { failures++; return []; }
    }

    static IEnumerable<string> SafeFiles(string root, string pattern, bool recurse)
    {
        try
        {
            return Directory.Exists(root)
                ? Directory.EnumerateFiles(root, pattern, new EnumerationOptions { RecurseSubdirectories = recurse, IgnoreInaccessible = true, AttributesToSkip = FileAttributes.ReparsePoint }).ToList()
                : [];
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { failures++; return []; }
    }

    // The complete lines in the first and last 64 KiB of a file, without reading the middle:
    // transcripts run to tens of megabytes, and what a resume list needs sits at either end.
    internal static IEnumerable<string> FileEnds(string path, int ends = Ends) => FileEnds(path, ends, out _);

    internal static IEnumerable<string> FileEnds(string path, int ends, out bool read)
    {
        byte[] head, tail;
        long length;
        read = false;
        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            length = stream.Length;
            head = new byte[(int)Math.Min(length, ends)];
            stream.ReadExactly(head);
            if (length <= ends * 2L)
            {
                tail = new byte[length - head.Length];
                stream.ReadExactly(tail);
                read = true;
                return Lines(Encoding.UTF8.GetString([.. head, .. tail]), dropFirst: false, dropLast: false);
            }
            tail = new byte[ends];
            stream.Seek(-ends, SeekOrigin.End);
            stream.ReadExactly(tail);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { failures++; return []; }
        read = true;
        return Lines(Encoding.UTF8.GetString(head), dropFirst: false, dropLast: true).Concat(Lines(Encoding.UTF8.GetString(tail), dropFirst: true, dropLast: false));
    }

    static List<string> Lines(string text, bool dropFirst, bool dropLast)
    {
        var lines = text.Split('\n').Select(l => l.TrimEnd('\r')).ToList();
        if (dropFirst && lines.Count > 0) { lines.RemoveAt(0); }
        if (dropLast && lines.Count > 0) { lines.RemoveAt(lines.Count - 1); }
        return lines.Where(l => l.Length > 0).ToList();
    }

    static JsonElement? Parse(string line)
    {
        try
        {
            using var doc = JsonDocument.Parse(line);
            return doc.RootElement.ValueKind == JsonValueKind.Object ? doc.RootElement.Clone() : null;
        }
        catch (JsonException) { return null; }
    }

    static string? Str(JsonElement o, string name) => o.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

    // workspace.yaml's flat top-level `key: value` lines, as Host.Core reads them.
    public static Dictionary<string, string> ReadYaml(string path)
    {
        var values = new Dictionary<string, string>(StringComparer.Ordinal);
        string text;
        try
        {
            if (!File.Exists(path) || new FileInfo(path).Length > 256 * 1024) { return values; }
            text = File.ReadAllText(path);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { failures++; return values; }
        var lines = text.Split('\n');
        for (var i = 0; i < lines.Length; i++)
        {
            var line = lines[i].TrimEnd('\r');
            if (line.Length == 0 || char.IsWhiteSpace(line[0]) || line[0] is '#' or '-') { continue; }
            var colon = line.IndexOf(": ", StringComparison.Ordinal);
            if (colon <= 0) { continue; }
            var value = line[(colon + 2)..].Trim();
            if (AgentBridge.Host.Core.Parsing.Workspace.Block(lines, i, value) is { } block)
            {
                // A block is a string as written, even "null".
                if (block.Length > 0) { values[line[..colon]] = block; }
                continue;
            }
            if (value.Length >= 2 && value[0] == '\'' && value[^1] == '\'') { value = value[1..^1].Replace("''", "'"); }
            else if (value.Length >= 2 && value[0] == '"' && value[^1] == '"')
            {
                try { value = JsonSerializer.Deserialize<string>(value) ?? ""; }
                catch (JsonException) { value = value[1..^1]; }
            }
            if (value is "~" or "null") { value = ""; }
            if (value.Length > 0) { values[line[..colon]] = value; }
        }
        return values;
    }
}
