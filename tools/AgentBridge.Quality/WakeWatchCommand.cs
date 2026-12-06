using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace AgentBridge.Quality;

class WakeWatchEnvironment
{
    public virtual DateTimeOffset Now => DateTimeOffset.UtcNow;
    public virtual string Home => Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
    public virtual void Sleep(int seconds) => Thread.Sleep(TimeSpan.FromSeconds(seconds));
    public virtual string ReadApi(string path, string? etag, TimeSpan remaining) => GhCli.Instance.RestHeaders(path, etag, remaining);
    public virtual string? ReadState(string path)
    {
        try { return File.ReadAllText(path); }
        catch (FileNotFoundException) { return null; }
        catch (DirectoryNotFoundException) { return null; }
    }
    public virtual void SaveState(string path, string json)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var temporary = $"{path}.{Guid.NewGuid():N}.tmp";
        try { File.WriteAllText(temporary, json); File.Move(temporary, path, overwrite: true); }
        finally { File.Delete(temporary); }
    }
}

static class WakeWatchCommand
{
    internal const string Usage = """
          wake-watch --team TEAM [--prs 1,2] [--since ISO-TIMESTAMP] [--ignore-ids 1,2]
                     [--comment-seconds 60] [--ci-seconds 180] [--max-minutes 120]
                     [--async] [--state-path FILE]
              Native port of tools/agents/wake-watch.ps1. Exits 0 on a tagged comment,
              PR close/merge/head move, running CI finishing, or timeout. State schema
              and default ~/.copilot/wake-watch location are shared with the script.
              Without --async polling is capped at one minute, including startup retries,
              sleeps and gh reads; each uses the remaining deadline budget.
              This command does not grant permission to start a polling watcher.
        """;
    const string Repo = "danswett/agent-bridge";
    static readonly HashSet<string> Valued = ["team", "prs", "since", "ignore-ids", "comment-seconds", "ci-seconds", "max-minutes", "state-path"];
    sealed record State(int version, string repo, string team, string since, Dictionary<string, string> handled);
    sealed record Pr(string Sha, string Status);
    sealed record Ci(bool Pending, string[] Failed);
    static int ParseInt(string value) => int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var number)
        ? number : throw new ArgumentException($"Invalid 32-bit integer '{value}'.");
    static long ParseLong(string value) => long.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var number)
        ? number : throw new ArgumentException($"Invalid 64-bit integer '{value}'.");
    static DateTimeOffset Time(string value) => DateTimeOffset.Parse(value, CultureInfo.InvariantCulture).ToUniversalTime();
    static string Stamp(string value) => Stamp(Time(value));
    static string Stamp(DateTimeOffset value) => value.UtcDateTime.ToString("yyyy-MM-ddTHH:mm:ssZ", CultureInfo.InvariantCulture);
    static string Text(JsonElement element, string name) => element.GetProperty(name).GetString() ?? "";
    static string Author(JsonElement comment) =>
        comment.TryGetProperty("user", out var user) && user.ValueKind == JsonValueKind.Object &&
        user.TryGetProperty("login", out var login) && login.ValueKind == JsonValueKind.String ? login.GetString()! : "ghost";
    static bool ReadError(Exception e) => e is IOException or UnauthorizedAccessException or JsonException or
        ArgumentException or InvalidOperationException or FormatException or KeyNotFoundException or System.ComponentModel.Win32Exception;

    [QualityCommand("wake-watch", Usage, 12)]
    static int Dispatch(IReadOnlyList<string> args, TextWriter output) => Run(args, output);

    public static int Run(IReadOnlyList<string> args, TextWriter output, WakeWatchEnvironment? environment = null)
    {
        var options = new Dictionary<string, string>(StringComparer.Ordinal);
        var async = false;
        for (var i = 0; i < args.Count; i++)
        {
            if (args[i] == "--async") { async = true; continue; }
            if (!args[i].StartsWith("--", StringComparison.Ordinal) || !Valued.Contains(args[i][2..]))
                throw new ArgumentException($"Unexpected argument '{args[i]}'.");
            var name = args[i][2..];
            if (++i == args.Count || args[i].StartsWith("--", StringComparison.Ordinal))
                throw new ArgumentException($"--{name} needs a value.");
            options[name] = args[i];
        }
        if (!options.TryGetValue("team", out var team) || string.IsNullOrWhiteSpace(team))
            throw new ArgumentException("wake-watch needs --team.");
        int Count(string key, int fallback) => options.TryGetValue(key, out var value) ? ParseInt(value) : fallback;
        var prs = (options.GetValueOrDefault("prs") ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries).Select(ParseInt).ToArray();
        var ignore = (options.GetValueOrDefault("ignore-ids") ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries).Select(ParseLong).ToHashSet();
        return new Watch(environment ?? new(), output, team.ToLowerInvariant(), prs, ignore,
            options, Count("comment-seconds", 60), Count("ci-seconds", 180), Count("max-minutes", 120), async).Run();
    }

    sealed class Watch(WakeWatchEnvironment env, TextWriter output, string team, int[] prs, HashSet<long> ignore,
        Dictionary<string, string> options, int commentSeconds, int ciSeconds, int maxMinutes, bool async)
    {
        readonly Dictionary<string, (string ETag, JsonElement Body)> cache = [];
        readonly Dictionary<int, string?> heads = [];
        readonly Dictionary<int, bool> running = [];
        Dictionary<string, string> handled = [];
        string since = "", statePath = "";
        bool stateWritable = true;
        DateTimeOffset deadline;

        public int Run()
        {
            var capped = !async && maxMinutes > 1;
            if (capped)
            {
                output.WriteLine($"wake-watch: no --async, so polling is capped at 1 minute, including startup retries, sleeps and gh reads; each uses the remaining deadline budget; run me async with --async to wait up to {maxMinutes} min");
                maxMinutes = 1;
            }
            deadline = env.Now.AddMinutes(maxMinutes);
            try { return Poll(); }
            catch (TimeoutException)
            {
                output.WriteLine($"WAKE timeout after {maxMinutes} min (restart the watcher){(capped ? "; not async, so capped: run it with --async" : "")}");
                return 0;
            }
        }

        int Poll()
        {
            since = Stamp(options.GetValueOrDefault("since") ?? Stamp(env.Now));
            var key = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes($"{Repo}/{team}"))).ToLowerInvariant();
            statePath = Path.GetFullPath(options.GetValueOrDefault("state-path") ?? Path.Combine(env.Home, ".copilot", "wake-watch", $"{key}.json"));
            if (!options.ContainsKey("since"))
            {
                try
                {
                    if (env.ReadState(statePath) is { } json)
                    {
                        var saved = JsonSerializer.Deserialize<State>(json);
                        if (saved is null || saved.version != 1 || saved.repo != Repo || saved.team != team ||
                            string.IsNullOrEmpty(saved.since) || saved.handled is null)
                            throw new FormatException("Invalid state schema");
                        var restored = new Dictionary<string, string>();
                        foreach (var (id, at) in saved.handled)
                        {
                            if (!Regex.IsMatch(id, @"^\d+$", RegexOptions.CultureInvariant)) throw new FormatException("Invalid handled comment id");
                            restored[id] = Stamp(at);
                        }
                        var restoredSince = Stamp(saved.since);
                        handled = restored; since = restoredSince;
                    }
                }
                catch (Exception e) when (ReadError(e))
                {
                    stateWritable = false;
                    output.WriteLine($"STATE WARNING: cannot read or validate '{statePath}'; leaving it untouched and continuing in memory only from {since}, without retrying state access this run. Restore that file, or replay history with an earlier --since and a writable --state-path.");
                }
            }
            Save(since, handled);
            output.WriteLine($"watching comments since {since}");
            foreach (var p in prs)
            {
                try { heads[p] = Retry(() => GetPr(p)).Sha; running[p] = Retry(() => GetCi(heads[p]!)).Pending; }
                catch (Exception e) when (ReadError(e))
                {
                    output.WriteLine($"start-up read for #{p} failed (continuing, CI treated as not running): {e.Message}");
                    heads.TryAdd(p, null); running[p] = false;
                }
            }
            var nextCi = env.Now;
            while (env.Now < deadline)
            {
                try
                {
                    var watermark = Stamp(env.Now);
                    if (Time(watermark) < Time(since)) watermark = since;
                    var comments = Comments();
                    var hits = comments.Where(c => Text(c, "body") is { Length: > 0 } body &&
                        !ignore.Contains(c.GetProperty("id").GetInt64()) &&
                        (body.Contains($"[to:{team}]", StringComparison.OrdinalIgnoreCase) || body.Contains("[to:all]", StringComparison.OrdinalIgnoreCase)) &&
                        handled.GetValueOrDefault(Id(c)) != Stamp(Text(c, "updated_at"))).ToArray();
                    var nextHandled = new Dictionary<string, string>();
                    foreach (var comment in comments)
                        if (Time(Text(comment, "updated_at")) >= Time(watermark))
                            nextHandled[Id(comment)] = Stamp(Text(comment, "updated_at"));
                    foreach (var hit in hits)
                        output.WriteLine($"WAKE comment {Text(hit, "html_url")} by {Author(hit)} at {Stamp(Text(hit, "updated_at"))}");
                    Save(watermark, nextHandled);
                    foreach (var comment in comments) handled[Id(comment)] = Stamp(Text(comment, "updated_at"));
                    if (hits.Length > 0) return 0;
                    if (prs.Length > 0 && env.Now >= nextCi)
                    {
                        nextCi = env.Now.AddSeconds(ciSeconds);
                        foreach (var p in prs)
                        {
                            var pr = GetPr(p);
                            if (pr.Status != "OPEN") { output.WriteLine($"WAKE pr #{p} is {pr.Status}"); return 0; }
                            heads[p] ??= pr.Sha;
                            if (pr.Sha != heads[p]) { output.WriteLine($"WAKE pr #{p} head moved {heads[p]![..8]} -> {pr.Sha[..8]}"); return 0; }
                            var ci = GetCi(pr.Sha);
                            if (running[p] && !ci.Pending)
                            {
                                output.WriteLine($"WAKE ci #{p} done at {pr.Sha[..8]}: " + (ci.Failed.Length > 0 ? $"FAILED: {string.Join(", ", ci.Failed)}" : "all passed or skipped"));
                                return 0;
                            }
                            running[p] = ci.Pending;
                        }
                    }
                }
                catch (Exception e) when (ReadError(e))
                {
                    output.WriteLine($"watch error (continuing): {e.Message}");
                    Sleep(60);
                }
                Sleep(commentSeconds);
            }
            throw new TimeoutException();
        }

        TimeSpan Remaining()
        {
            var remaining = deadline - env.Now;
            return remaining > TimeSpan.Zero ? remaining : throw new TimeoutException();
        }
        void Sleep(int seconds)
        {
            var remaining = (int)Math.Min(int.MaxValue, Remaining().TotalSeconds);
            if (remaining == 0) throw new TimeoutException();
            env.Sleep(Math.Min(seconds, remaining));
        }

        static string Id(JsonElement comment) => comment.GetProperty("id").GetInt64().ToString(CultureInfo.InvariantCulture);
        void Save(string watermark, Dictionary<string, string> seen)
        {
            if (!stateWritable) return;
            try { env.SaveState(statePath, JsonSerializer.Serialize(new State(1, Repo, team, watermark, seen))); }
            catch (Exception e) when (ReadError(e))
            {
                stateWritable = false;
                output.WriteLine($"STATE WARNING: cannot save '{statePath}'; continuing in memory only, without retrying saves this run. Repair write access or choose a writable --state-path; next restart replay with --since {watermark}.");
            }
        }
        JsonElement Api(string path)
        {
            var cached = cache.GetValueOrDefault(path);
            var raw = env.ReadApi(path, cached.ETag, Remaining());
            var status = Regex.Match(raw, @"^HTTP/\S+\s+(\d{3})", RegexOptions.CultureInvariant);
            var code = status.Success ? int.Parse(status.Groups[1].Value, CultureInfo.InvariantCulture) : 0;
            if (code == 304 && cached.ETag is not null) return cached.Body;
            if (code != 200) throw new InvalidOperationException($"GET {path} answered HTTP {code}");
            var parts = Regex.Split(raw, @"\r?\n\r?\n", RegexOptions.None, TimeSpan.FromSeconds(1));
            if (parts.Length < 2) throw new FormatException($"GET {path} has no body");
            using var doc = JsonDocument.Parse(string.Join("\n\n", parts.Skip(1)));
            var body = doc.RootElement.Clone();
            var etag = Regex.Match(parts[0], @"(?mi)^etag:\s*(.+?)\s*$", RegexOptions.CultureInvariant);
            if (etag.Success) cache[path] = (etag.Groups[1].Value, body);
            return body;
        }
        List<JsonElement> Comments()
        {
            var all = new List<JsonElement>();
            for (var page = 1; ; page++)
            {
                var items = Api($"repos/{Repo}/issues/comments?since={since}&per_page=100&page={page}").EnumerateArray().ToArray();
                all.AddRange(items);
                if (items.Length < 100) return all;
            }
        }
        T Retry<T>(Func<T> read)
        {
            for (var i = 1; ; i++)
                try { return read(); }
                catch (Exception e) when (ReadError(e) && i < 3)
                {
                    output.WriteLine($"start-up read failed (retrying): {e.Message}"); Sleep(5);
                }
        }
        Pr GetPr(int p)
        {
            var pr = Api($"repos/{Repo}/pulls/{p}");
            var sha = Text(pr.GetProperty("head"), "sha");
            if (string.IsNullOrEmpty(sha)) throw new InvalidOperationException($"pr #{p} state unreadable");
            return new(sha, pr.GetProperty("merged").GetBoolean() ? "MERGED" : Text(pr, "state") == "closed" ? "CLOSED" : "OPEN");
        }
        Ci GetCi(string sha)
        {
            var ci = Api($"repos/{Repo}/commits/{sha}/check-runs?per_page=100").GetProperty("check_runs").EnumerateArray()
                .Where(c => Text(c, "name") is not ("merge-rule" or "evaluate" or "independent-review")).ToArray();
            return new(ci.Length == 0 || ci.Any(c => Text(c, "status") != "completed"),
                ci.Where(c => Text(c, "conclusion") is "failure" or "cancelled" or "timed_out" or "action_required").Select(c => Text(c, "name")).ToArray());
        }
    }
}
