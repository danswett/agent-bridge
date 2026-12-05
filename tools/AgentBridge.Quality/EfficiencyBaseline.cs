using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace AgentBridge.Quality;

static class EfficiencyBaseline
{
    internal const string Usage = """
          efficiency-baseline --output-path FILE [--duration-seconds 30] [--sample-interval-seconds 2]
                              [--host-process-id N] [--desktop-process-id N]
              Read-only process baseline; writes only FILE. See quality/efficiency-baseline.md.
        """;
    static readonly string[] Names = ["host", "desktop", "pwa"];
    static readonly Dictionary<string, string> Aliases = new(StringComparer.OrdinalIgnoreCase)
    {
        ["-DurationSeconds"] = "duration-seconds", ["-SampleIntervalSeconds"] = "sample-interval-seconds",
        ["-OutputPath"] = "output-path", ["-HostProcessId"] = "host-process-id", ["-DesktopProcessId"] = "desktop-process-id"
    };
    static readonly JsonSerializerOptions Json = new() { PropertyNamingPolicy = JsonNamingPolicy.CamelCase, WriteIndented = true };
    internal record Target(int? ProcessId, string? Unavailable = null);
    internal record ThreadSample(int Id, string Identity, double CpuSeconds);
    internal record Snapshot
    {
        public string? Identity { get; init; }
        public double CpuSeconds { get; init; }
        public long WorkingSetBytes { get; init; }
        public long PrivateBytes { get; init; }
        public string? BuildVersion { get; init; }
        public ThreadSample[]? Threads { get; init; }
        public Dictionary<string, string> Unavailable { get; init; } = [];
    }
    internal record Sample(double ElapsedSeconds, Snapshot Data);
    static bool CounterFailure(Exception e) => e is Win32Exception or InvalidOperationException or NotSupportedException;

    [QualityCommand("efficiency-baseline", Usage, 12)]
    static int Dispatch(IReadOnlyList<string> args, TextWriter output)
        => Dispatch(args, options => Run(options));

    internal static int Dispatch(IReadOnlyList<string> args, Func<Dictionary<string, string>, int> run)
    {
        var options = new Dictionary<string, string>(StringComparer.Ordinal);
        string? pending = null;
        foreach (var arg in args)
        {
            var isAlias = Aliases.TryGetValue(arg, out var alias);
            if (pending is not null)
            {
                if (arg.StartsWith("--", StringComparison.Ordinal) || isAlias)
                    throw new ArgumentException($"--{pending} needs a value.");
                if (!options.TryAdd(pending, arg))
                    throw new ArgumentException($"--{pending} may only be specified once.");
                pending = null;
            }
            else if (isAlias)
                pending = alias;
            else if (arg.StartsWith("--", StringComparison.Ordinal) && Aliases.Values.Contains(arg[2..], StringComparer.Ordinal))
                pending = arg[2..];
            else
                throw new ArgumentException($"Unexpected argument '{arg}'.");
        }
        if (pending is not null) throw new ArgumentException($"--{pending} needs a value.");
        try { return run(options); }
        catch (UnauthorizedAccessException e)
        {
            Console.Error.WriteLine($"agent-bridge-quality: {e.Message}");
            return 2;
        }
    }

    internal static Snapshot ReadSnapshot(int id)
    {
        try
        {
            using var process = Process.GetProcessById(id);
            var result = new Snapshot
            {
                Identity = $"{id}/{process.StartTime.ToUniversalTime().Ticks}", CpuSeconds = process.TotalProcessorTime.TotalSeconds,
                WorkingSetBytes = process.WorkingSet64, PrivateBytes = process.PrivateMemorySize64
            };
            try { result = result with { BuildVersion = process.MainModule?.FileVersionInfo.ProductVersion }; }
            catch (Exception e) when (CounterFailure(e)) { result.Unavailable["buildVersion"] = e.Message; }
            if (string.IsNullOrWhiteSpace(result.BuildVersion)) result.Unavailable["buildVersion"] = "Executable has no readable product version.";
            try
            {
                var threads = new List<ThreadSample>();
                foreach (ProcessThread thread in process.Threads)
                    using (thread) threads.Add(ReadThread(thread));
                result = result with { Threads = threads.ToArray() };
            }
            catch (Exception e) when (CounterFailure(e)) { result.Unavailable["topThreads"] = $"Thread counters unavailable: {e.Message}"; }
            return result;
        }
        catch (Exception e) when (e is ArgumentException || CounterFailure(e))
        { return new() { Unavailable = new() { ["process"] = $"Process unavailable: {e.Message}" } }; }
    }
    static ThreadSample ReadThread(ProcessThread thread)
    {
        if (OperatingSystem.IsWindows() || OperatingSystem.IsLinux())
            return new(thread.Id, $"{thread.Id}/{thread.StartTime.ToUniversalTime().Ticks}", thread.TotalProcessorTime.TotalSeconds);
        throw new PlatformNotSupportedException("Thread start times are unavailable on this platform.");
    }

    internal static Target Resolve(int id, string name, Func<string, int[]>? find = null)
    {
        if (id != 0) return new(id);
        var hint = name == "agent-bridge-host" ? "--host-process-id" : "--desktop-process-id";
        try
        {
            var found = (find ?? Find)(name);
            return found.Length switch
            {
                1 => new(found[0]),
                > 1 => new(null, $"Multiple {name} processes; specify {hint} explicitly."),
                _ => new(null, $"No {name} process found; specify {hint} if it has another name.")
            };
        }
        catch (Exception e) when (CounterFailure(e))
        { return new(null, $"Process discovery unavailable: {e.Message} Specify {hint} explicitly."); }
    }
    static int[] Find(string name)
    {
        var processes = Process.GetProcessesByName(name);
        try { return processes.Select(p => p.Id).ToArray(); }
        finally { foreach (var process in processes) process.Dispose(); }
    }

    internal static JsonObject ConvertTarget(Target target, IReadOnlyList<Sample> samples)
    {
        var reasons = new JsonObject
        {
            ["gcAllocationBytesPerSecond"] = "No EventPipe/dotnet-counters collector in this process-only slice.",
            ["network"] = "No per-process ETW/proxy or browser HAR/CDP collector in this process-only slice."
        };
        var result = new JsonObject
        {
            ["status"] = "unavailable", ["processId"] = target.ProcessId, ["buildVersion"] = null, ["sampleCount"] = 0,
            ["cpuSecondsPerMinute"] = null, ["workingSetBytes"] = null, ["privateBytes"] = null, ["topThreads"] = null,
            ["gcAllocationBytesPerSecond"] = null, ["network"] = null, ["unavailable"] = reasons
        };
        if (target.ProcessId is null) { reasons["process"] = target.Unavailable; return result; }
        var valid = samples.Where(s => !s.Data.Unavailable.ContainsKey("process")).ToArray();
        result["sampleCount"] = valid.Length;
        if (valid.Length != samples.Count)
        {
            result["status"] = valid.Length > 0 ? "partial" : "unavailable";
            reasons["process"] = samples.First(s => s.Data.Unavailable.ContainsKey("process")).Data.Unavailable["process"];
            return result;
        }
        if (valid.Length < 2 || valid.Select(s => s.Data.Identity).Distinct().Count() != 1)
        { reasons["process"] = "Insufficient samples, or process identity changed during observation."; return result; }
        var first = valid[0]; var last = valid[^1];
        var seconds = last.ElapsedSeconds - first.ElapsedSeconds;
        var cpu = last.Data.CpuSeconds - first.Data.CpuSeconds;
        if (seconds <= 0 || cpu < 0)
        { reasons["process"] = "Elapsed time or CPU counters moved backwards."; return result; }
        result["status"] = "available";
        result["cpuSecondsPerMinute"] = cpu * 60 / seconds;
        result["workingSetBytes"] = last.Data.WorkingSetBytes;
        result["privateBytes"] = last.Data.PrivateBytes;
        result["buildVersion"] = last.Data.BuildVersion;
        foreach (var (key, value) in last.Data.Unavailable) reasons[key] = value;
        if (first.Data.Threads is null || last.Data.Threads is null)
            reasons["topThreads"] = "Thread counters unavailable at an interval endpoint.";
        else
        {
            var before = first.Data.Threads.ToDictionary(t => t.Identity, t => t.CpuSeconds);
            result["topThreads"] = JsonSerializer.SerializeToNode(last.Data.Threads
                .Where(t => before.TryGetValue(t.Identity, out var previous) && t.CpuSeconds >= previous)
                .Select(t => new { t.Id, CpuSeconds = t.CpuSeconds - before[t.Identity] })
                .OrderByDescending(t => t.CpuSeconds).Take(10), Json);
        }
        return result;
    }

    internal static JsonObject Collect(double duration, double interval, Dictionary<string, Target> targets,
        Func<int, Snapshot>? read = null, Func<double>? elapsed = null, Action<double>? wait = null, Func<DateTime>? utcNow = null)
    {
        var watch = Stopwatch.StartNew();
        read ??= ReadSnapshot; elapsed ??= () => watch.Elapsed.TotalSeconds;
        wait ??= s => Thread.Sleep(TimeSpan.FromSeconds(s)); utcNow ??= () => DateTime.UtcNow;
        var start = utcNow();
        var samples = Names.ToDictionary(n => n, _ => new List<Sample>());
        var count = 0;
        double seconds;
        while (true)
        {
            foreach (var name in Names)
                if (targets[name].ProcessId is int id)
                {
                    var data = read(id);
                    samples[name].Add(new(elapsed(), data));
                }
            count++;
            seconds = elapsed();
            if (seconds >= duration) break;
            wait(Math.Min(interval, duration - seconds));
        }
        var end = utcNow();
        var results = new JsonObject();
        foreach (var name in Names) results[name] = ConvertTarget(targets[name], samples[name]);
        return new()
        {
            ["schemaVersion"] = 1, ["machine"] = Environment.MachineName, ["os"] = RuntimeInformation.OSDescription,
            ["startUtc"] = start.ToUniversalTime().ToString("o"), ["endUtc"] = end.ToUniversalTime().ToString("o"),
            ["elapsedSeconds"] = seconds, ["sampleCount"] = count, ["targets"] = results
        };
    }

    internal static int Run(Dictionary<string, string> options,
        Func<double, double, Dictionary<string, Target>, JsonObject>? collect = null)
    {
        double Seconds(string key, double fallback, double maximum)
        {
            if (!options.TryGetValue(key, out var text)) return fallback;
            if (!double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var value) ||
                !double.IsFinite(value) || value < 0.01 || value > maximum) throw new ArgumentException($"Invalid --{key}.");
            return value;
        }
        int Id(string key)
        {
            if (!options.TryGetValue(key, out var text)) return 0;
            if (!int.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out var value) || value < 0)
                throw new ArgumentException($"Invalid --{key}.");
            return value;
        }
        var duration = Seconds("duration-seconds", 30, 86400); var interval = Seconds("sample-interval-seconds", 2, 3600);
        var host = Id("host-process-id"); var desktop = Id("desktop-process-id");
        if (!options.TryGetValue("output-path", out var path) || string.IsNullOrWhiteSpace(path)) throw new ArgumentException("--output-path is required.");
        path = Path.GetFullPath(path);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        using var stream = File.Open(path, FileMode.OpenOrCreate, FileAccess.Write, FileShare.None);
        var targets = new Dictionary<string, Target>
        {
            ["host"] = Resolve(host, "agent-bridge-host"), ["desktop"] = Resolve(desktop, "AgentBridge"),
            ["pwa"] = new(null, "Browser target requires a separate collector.")
        };
        var result = collect is null ? Collect(duration, interval, targets) : collect(duration, interval, targets);
        Validate(result);
        var bytes = System.Text.Encoding.UTF8.GetBytes(result.ToJsonString(Json) + Environment.NewLine);
        stream.SetLength(0);
        stream.Write(bytes);
        return 0;
    }

    internal static void Validate(JsonNode result)
    {
        using var stream = typeof(EfficiencyBaseline).Assembly.GetManifestResourceStream("AgentBridge.Quality.efficiency-baseline.schema.json")
            ?? throw new InvalidOperationException("Baseline schema is missing.");
        using var schema = JsonDocument.Parse(stream);
        Check(JsonSerializer.SerializeToElement(result), schema.RootElement);
        void Check(JsonElement value, JsonElement rule)
        {
            void Require(bool ok) { if (!ok) throw new InvalidOperationException("Baseline failed schema validation."); }
            if (rule.TryGetProperty("$ref", out var reference))
            { Check(value, schema.RootElement.GetProperty("$defs").GetProperty(reference.GetString()!.Split('/')[^1])); return; }
            if (rule.TryGetProperty("type", out var type))
            {
                bool Matches(string? name) => name switch
                {
                    "null" => value.ValueKind == JsonValueKind.Null, "object" => value.ValueKind == JsonValueKind.Object,
                    "array" => value.ValueKind == JsonValueKind.Array, "string" => value.ValueKind == JsonValueKind.String,
                    "number" => value.ValueKind == JsonValueKind.Number,
                    "integer" => value.ValueKind == JsonValueKind.Number && value.TryGetInt64(out _), _ => false
                };
                Require(type.ValueKind == JsonValueKind.Array ? type.EnumerateArray().Any(t => Matches(t.GetString())) : Matches(type.GetString()));
            }
            if (rule.TryGetProperty("const", out var constant)) Require(JsonElement.DeepEquals(value, constant));
            if (rule.TryGetProperty("enum", out var choices)) Require(choices.EnumerateArray().Any(c => JsonElement.DeepEquals(value, c)));
            if (value.ValueKind == JsonValueKind.Number && rule.TryGetProperty("minimum", out var minimum)) Require(value.GetDouble() >= minimum.GetDouble());
            if (value.ValueKind == JsonValueKind.String)
            {
                if (rule.TryGetProperty("minLength", out var length)) Require(value.GetString()!.Length >= length.GetInt32());
                if (rule.TryGetProperty("format", out _)) Require(DateTimeOffset.TryParse(value.GetString(), CultureInfo.InvariantCulture, DateTimeStyles.None, out _));
            }
            if (value.ValueKind == JsonValueKind.Array)
            {
                if (rule.TryGetProperty("maxItems", out var max)) Require(value.GetArrayLength() <= max.GetInt32());
                foreach (var item in value.EnumerateArray()) Check(item, rule.GetProperty("items"));
            }
            if (value.ValueKind != JsonValueKind.Object) return;
            if (rule.TryGetProperty("required", out var required))
                foreach (var key in required.EnumerateArray()) Require(value.TryGetProperty(key.GetString()!, out _));
            foreach (var property in value.EnumerateObject())
            {
                if (rule.TryGetProperty("properties", out var properties) && properties.TryGetProperty(property.Name, out var child)) Check(property.Value, child);
                else if (rule.TryGetProperty("additionalProperties", out var additional))
                { Require(additional.ValueKind != JsonValueKind.False); if (additional.ValueKind == JsonValueKind.Object) Check(property.Value, additional); }
            }
        }
    }
}
