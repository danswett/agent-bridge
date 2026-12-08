using System.Globalization;
using System.Text.Json;

namespace AgentBridge.Quality;

static class AppSelfTestTraceSummaryCommand
{
    internal const string Usage = """
          app-self-test-trace-summary --path FILE [--head N] [--tail N]
              Optional offline bounce-trace diagnostic, not a self-test assertion. Reads one JSON
              frame or an array; emits summary/reason JSON, with independent head 12/tail 6 windows.
              Missing, unreadable or malformed optional data emits summary:null with a reason (exit 0).
        """;
    static readonly string[] Numbers = ["ms", "offset", "extent", "viewport", "width", "rows", "storedRows",
        "requiredRows", "extentFloor", "growthFloor", "drawnHistory", "visibleHistory", "visibleResponse"];
    static readonly string[] Fields = ["ms", "phase", "kind", "offset", "extent", "viewport", "rows",
        "requiredRows", "floor", "drawnHistory", "visibleHistory", "visibleResponse", "valid", "arrived"];

    [QualityCommand("app-self-test-trace-summary", Usage, 12)]
    static int Dispatch(IReadOnlyList<string> args, TextWriter output) => Run(args, output);

    internal static int Run(IReadOnlyList<string> args, TextWriter output)
    {
        if (args.Count == 1 && args[0] is "--help" or "-h")
        {
            output.WriteLine(Usage);
            return 0;
        }
        string? path = null;
        var head = 12; var tail = 6;
        HashSet<string> seen = [];
        for (var i = 0; i < args.Count; i += 2)
        {
            var option = args[i];
            if (i + 1 >= args.Count || !seen.Add(option))
                throw new ArgumentException("app-self-test-trace-summary needs --path FILE and optional nonnegative --head/--tail counts.");
            var value = args[i + 1];
            if (option == "--path" && !string.IsNullOrWhiteSpace(value) && !value.StartsWith("--", StringComparison.Ordinal))
                path = value;
            else if (option is "--head" or "--tail" &&
                int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var count))
            {
                if (option == "--head") head = count; else tail = count;
            }
            else throw new ArgumentException("app-self-test-trace-summary needs --path FILE and optional nonnegative --head/--tail counts.");
        }
        if (path is null) throw new ArgumentException("app-self-test-trace-summary needs --path FILE.");

        object? summary = null;
        string? reason;
        try
        {
            using var stream = File.OpenRead(path);
            using var document = JsonDocument.Parse(stream);
            (summary, reason) = Summarize(document.RootElement, head, tail);
        }
        catch (FileNotFoundException) { reason = "missing"; }
        catch (DirectoryNotFoundException) { reason = Directory.Exists(path) ? "unreadable" : "missing"; }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        { reason = "unreadable"; }
        catch (Exception e) when (e is JsonException or InvalidOperationException) { reason = "malformed-json"; }
        output.WriteLine(JsonSerializer.Serialize(new { summary, reason }));
        return 0;
    }

    static (object? Summary, string? Reason) Summarize(JsonElement root, int head, int tail)
    {
        if (root.ValueKind is not (JsonValueKind.Object or JsonValueKind.Array))
            return (null, "invalid-trace");
        var frames = (root.ValueKind == JsonValueKind.Array ? root.EnumerateArray().ToArray() : [root])
            .Where(f => f.ValueKind == JsonValueKind.Object && f.TryGetProperty("surfaceValid", out _)).ToArray();
        if (frames.Length == 0) return (null, "no-surface-frames");
        if (frames.Any(f => !WellFormed(f))) return (null, "invalid-frame");
        var first = frames.FirstOrDefault(f => Field(f, "invalidSurface").ValueKind == JsonValueKind.True);
        return (new
        {
            frames = frames.Length,
            firstInvalid = first.ValueKind == JsonValueKind.Undefined ? null : Brief(first),
            why = first.ValueKind == JsonValueKind.Undefined ? [] : Why(first),
            head = frames.Take(head).Select(Brief).ToArray(),
            tail = frames.TakeLast(tail).Select(Brief).ToArray()
        }, null);
    }

    static JsonElement Field(JsonElement frame, string name) =>
        frame.TryGetProperty(name, out var value) ? value : default;

    static bool WellFormed(JsonElement frame)
    {
        if (Field(frame, "surfaceValid").ValueKind is not (JsonValueKind.True or JsonValueKind.False)) return false;
        foreach (var name in Numbers)
        {
            var value = Field(frame, name);
            if (value.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined) continue;
            if (value.ValueKind != JsonValueKind.Number || !value.TryGetDouble(out var number) || !double.IsFinite(number)) return false;
        }
        foreach (var name in new[] { "invalidSurface", "arrived" })
            if (Field(frame, name).ValueKind is not (JsonValueKind.True or JsonValueKind.False or JsonValueKind.Null or JsonValueKind.Undefined)) return false;
        foreach (var name in new[] { "phase", "kind" })
        {
            var value = Field(frame, name);
            if (value.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined) continue;
            if (value.ValueKind != JsonValueKind.String) return false;
            try { _ = value.GetString(); }
            catch (InvalidOperationException) { return false; }
        }
        return true;
    }

    static Dictionary<string, object?> Brief(JsonElement frame) => Fields.ToDictionary(name => name, name =>
    {
        var value = Field(frame, name switch { "valid" => "surfaceValid", "floor" => "extentFloor", _ => name });
        return value.ValueKind switch
        {
            JsonValueKind.Number => (object)value.GetDouble(),
            JsonValueKind.True => true,
            JsonValueKind.False => false,
            JsonValueKind.String => value.GetString() is { } text ? text[..Math.Min(text.Length, 160)] : null,
            _ => null
        };
    });

    static string[] Why(JsonElement frame)
    {
        double? N(string name) => Field(frame, name) is { ValueKind: JsonValueKind.Number } value ? value.GetDouble() : null;
        static string S(double? value) => value?.ToString(CultureInfo.InvariantCulture) ?? "";
        var viewport = N("viewport"); var width = N("width"); var extent = N("extent");
        var offset = N("offset"); var floor = N("extentFloor"); var growth = N("growthFloor");
        var rows = N("rows"); var stored = N("storedRows"); var required = N("requiredRows");
        var drawn = N("drawnHistory"); var vh = N("visibleHistory"); var vr = N("visibleResponse");
        List<string> why = [];
        if (viewport.HasValue && !(viewport > 0)) why.Add($"viewport height {S(viewport)} is not positive");
        if (width.HasValue && !(width > 0)) why.Add($"viewport width {S(width)} is not positive");
        if (extent.HasValue && viewport.HasValue && !(extent > 2 * viewport)) why.Add($"extent {S(extent)} is not over twice the viewport {S(viewport)}");
        if (extent.HasValue && floor.HasValue && extent < floor) why.Add($"extent {S(extent)} is below its floor {S(floor)}");
        if (extent.HasValue && growth.HasValue && !(extent > growth)) why.Add($"extent {S(extent)} is not above the growth floor {S(growth)}");
        if (offset.HasValue && offset < 0) why.Add($"offset {S(offset)} is negative");
        if (offset.HasValue && extent.HasValue && extent - offset < -1.5) why.Add($"offset {S(offset)} is past the extent {S(extent)}");
        if (required.HasValue && (stored != required || rows != required)) why.Add($"rows {S(rows)} / stored {S(stored)} are not the {S(required)} required");
        if (drawn.HasValue && !(drawn > 0)) why.Add($"drawn history {S(drawn)} (no history row drawn)");
        if (vh.HasValue && vr.HasValue && !(vh + vr > 0)) why.Add($"nothing in view (history {S(vh)}, response {S(vr)})");
        if (why.Count == 0) why.Add("no single term named: the frame read as valid when the latch was set");
        return why.ToArray();
    }
}
