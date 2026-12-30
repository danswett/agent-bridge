using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace AgentBridge.App.Core;

public sealed class OrderRecordException(string code) : Exception(code)
{
    public string Code { get; } = code;
}

// Plaintext only; JsonObject is the existing OrderMerge interchange type.
public static class OrderRecord
{
    public const int MaxPlaintextBytes = 65536 - 106;
    static readonly string[] Maps = ["r", "m", "g"];
    static readonly string[] MergeMaps = ["rows", "membership", "groups"];
    static void Refuse(string code) => throw new OrderRecordException(code);
    static string? Text(JsonNode? n) => n?.GetValueKind() == JsonValueKind.String ? n.GetValue<string>() : null;
    static bool IsTrue(JsonNode? n) => n?.GetValueKind() == JsonValueKind.True;
    static double Number(JsonNode? n) => n?.GetValueKind() == JsonValueKind.Number ? OrderMerge.Number(n) : double.NaN;
    static bool Integer(JsonNode? n) => Number(n) is var v && v >= 0 && v <= 9007199254740991 && Math.Truncate(v) == v;
    static bool Match(string? s, string pattern) => s is not null && Regex.IsMatch(s, "\\A(?:" + pattern + ")\\z", RegexOptions.CultureInvariant);
    static bool Uuid(string? s) => Match(s, "[0-9a-f]{8}(-[0-9a-f]{4}){3}-[0-9a-f]{12}");
    static bool BadText(string s) => s.EnumerateRunes().Any(r => r.Value < 32 || r.Value is >= 127 and < 160)
        || Enumerable.Range(0, s.Length).Any(i => char.IsSurrogate(s[i])
            && !(char.IsHighSurrogate(s[i]) && i + 1 < s.Length && char.IsLowSurrogate(s[i + 1]))
            && !(char.IsLowSurrogate(s[i]) && i > 0 && char.IsHighSurrogate(s[i - 1])));
    static bool Space(char c) => c is >= '\t' and <= '\r' or ' ' or '\u00a0' or '\u1680'
        or >= '\u2000' and <= '\u200a' or '\u2028' or '\u2029' or '\u202f' or '\u205f' or '\u3000' or '\ufeff';

    public static string Canonical(JsonNode? n) => n switch
    {
        null => "null",
        JsonObject o => "{" + string.Join(",", o.OrderBy(p => p.Key, StringComparer.Ordinal)
            .Select(p => OrderMerge.Quote(p.Key) + ":" + Canonical(p.Value))) + "}",
        JsonArray a => "[" + string.Join(",", a.Select(Canonical)) + "]",
        _ when Text(n) is { } s => OrderMerge.Quote(s),
        _ when n.GetValueKind() == JsonValueKind.Number => double.IsFinite(Number(n)) ? OrderMerge.NumberText(n) : "null",
        _ => n.ToJsonString(),
    };

    // GetString replaces/refuses lone surrogates; retain them until the protocol's range check.
    static string ReadString(ref Utf8JsonReader reader) => Regex.Replace(Encoding.UTF8.GetString(reader.ValueSpan),
        """\\(u[0-9a-fA-F]{4}|["\\/bfnrt])""", m => m.Groups[1].Value is var s && s[0] == 'u'
            ? ((char)int.Parse(s[1..], NumberStyles.HexNumber, CultureInfo.InvariantCulture)).ToString()
            : s switch { "\"" => "\"", "\\" => "\\", "/" => "/", "b" => "\b", "f" => "\f", "n" => "\n", "r" => "\r", _ => "\t" });

    static JsonNode? Read(ref Utf8JsonReader reader)
    {
        if (reader.CurrentDepth > 256) { Refuse("not-canonical"); }
        if (reader.TokenType == JsonTokenType.StartObject)
        {
            var o = new JsonObject();
            while (reader.Read() && reader.TokenType != JsonTokenType.EndObject)
            {
                var key = ReadString(ref reader);
                reader.Read();
                o[key] = Read(ref reader);
            }
            return o;
        }
        if (reader.TokenType == JsonTokenType.StartArray)
        {
            var a = new JsonArray();
            while (reader.Read() && reader.TokenType != JsonTokenType.EndArray) a.Add(Read(ref reader));
            return a;
        }
        return reader.TokenType switch
        {
            JsonTokenType.String => JsonValue.Create(ReadString(ref reader)),
            JsonTokenType.Number => JsonValue.Create(reader.GetDouble()),
            JsonTokenType.True => JsonValue.Create(true),
            JsonTokenType.False => JsonValue.Create(false),
            _ => null,
        };
    }

    static void Fields(JsonObject o, string[] fields)
    {
        if (o.Any(p => !fields.Contains(p.Key))) Refuse("unknown-field");
        if (fields.Any(k => !o.ContainsKey(k))) Refuse("missing-field");
    }
    static JsonArray Table(JsonNode? n, Func<string, bool> valid)
    {
        if (n is not JsonArray) Refuse("bad-shape");
        var a = n!.AsArray();
        if (a.Count > 64) Refuse("limit");
        foreach (var e in a) if (Text(e) is not { } s || !valid(s)) Refuse("range");
        for (var i = 1; i < a.Count; i++)
        {
            var c = string.CompareOrdinal(Text(a[i - 1]), Text(a[i]));
            if (c >= 0) Refuse(c == 0 ? "duplicate" : "unsorted");
        }
        return a;
    }
    static int RowHost(string key, int hosts)
    {
        var at = key.IndexOf('\n');
        if (at < 1 || !Match(key[..at], "0|[1-9][0-9]*")) Refuse("bad-key");
        var session = key[(at + 1)..];
        if (session.Length == 0 || session.EnumerateRunes().Count() > 128 || BadText(session)) Refuse("bad-key");
        if (!int.TryParse(key[..at], out var host) || host >= hosts) Refuse("index");
        return host;
    }

    // Valid JSON read as the protocol reads it, keeping lone surrogates for the caller's range checks.
    internal static JsonNode? ParseKeeping(byte[] bytes)
    {
        using var syntax = JsonDocument.Parse(bytes);
        var reader = new Utf8JsonReader(bytes);
        reader.Read();
        return Read(ref reader);
    }

    public static JsonObject ParseOrder(string? text)
    {
        if (text is null) { Refuse("bad-json"); }
        if (Encoding.UTF8.GetByteCount(text!) > MaxPlaintextBytes) Refuse("too-large");
        JsonNode? node;
        try
        {
            var bytes = Encoding.UTF8.GetBytes(text!);
            using var syntax = JsonDocument.Parse(bytes, new JsonDocumentOptions { MaxDepth = 65536 });
            var reader = new Utf8JsonReader(bytes, new JsonReaderOptions { MaxDepth = 65536 });
            reader.Read();
            node = Read(ref reader);
        }
        catch (JsonException) { throw new OrderRecordException("bad-json"); }
        if (Canonical(node) != text) Refuse("not-canonical");
        if (node is not JsonObject) Refuse("bad-shape");
        var rec = node!.AsObject();
        Fields(rec, ["d", "g", "h", "m", "r", "v", "x"]);
        if (Number(rec["v"]) != 1) Refuse("bad-version");
        var d = Table(rec["d"], s => Match(s, "[0-9a-f]{32}"));
        var h = Table(rec["h"], s => s.EnumerateRunes().Count() <= 64 && !BadText(s));
        if (new[] { "g", "m", "r", "x" }.Any(k => rec[k] is not JsonObject)) Refuse("bad-shape");
        var x = rec["x"]!.AsObject();
        Fields(x, ["g", "m", "r"]);
        if (Maps.Any(k => x[k] is not JsonObject)) Refuse("bad-shape");
        var usedD = new HashSet<int>();
        var usedH = new HashSet<int>();
        foreach (var dead in new[] { false, true })
            foreach (var map in Maps)
                foreach (var (key, value) in (dead ? x[map] : rec[map])!.AsObject())
                {
                    if (map != "g") usedH.Add(RowHost(key, h.Count));
                    else if (!Uuid(key)) Refuse("bad-key");
                    if (value is not JsonArray a || a.Count != (!dead && map == "r" ? 4 : 3)) Refuse("bad-shape");
                    var r = value!.AsArray();
                    if (!Integer(r[0]) || !Integer(r[1])) Refuse("range");
                    if (Number(r[1]) >= d.Count) Refuse("index");
                    usedD.Add((int)Number(r[1]));
                    var s = Text(r[2]);
                    var valid = dead ? Integer(r[2]) && Number(r[2]) <= 100000 : map switch
                    {
                        "r" => Match(s, "[0-9a-z]{1,32}") && Number(r[3]) is 0 or 1,
                        "m" => r[2] is null || Uuid(s),
                        _ => s is { Length: > 0 } && s.EnumerateRunes().Count() <= 40 && !BadText(s) && !Space(s[0]) && !Space(s[^1]),
                    };
                    if (!valid) Refuse("range");
                }
        foreach (var map in Maps)
            if (rec[map]!.AsObject().Any(p => x[map]!.AsObject().ContainsKey(p.Key))) Refuse("both-maps");
        if (rec["r"]!.AsObject().Count > 500 || rec["m"]!.AsObject().Count > 500 || rec["g"]!.AsObject().Count > 32) Refuse("limit");
        if (usedD.Count != d.Count || usedH.Count != h.Count) Refuse("unused");
        return rec;
    }

    public static JsonObject ToMergeForm(JsonObject rec)
    {
        var result = OrderMerge.EmptyOrder();
        for (var i = 0; i < Maps.Length; i++)
            foreach (var dead in new[] { false, true })
                foreach (var (k, value) in (dead ? rec["x"]![Maps[i]] : rec[Maps[i]])!.AsObject())
                {
                    var r = value!.AsArray();
                    var at = k.IndexOf('\n');
                    var key = i == 2 ? k : Text(rec["h"]![(int)double.Parse(k[..at], CultureInfo.InvariantCulture)]) + k[at..];
                    var reg = new JsonObject { ["counter"] = r[0]!.DeepClone(), ["deviceTag"] = rec["d"]![(int)Number(r[1])]!.DeepClone() };
                    if (dead) { reg["tombstone"] = true; reg["day"] = r[2]!.DeepClone(); }
                    else reg["value"] = i == 0 ? new JsonObject { ["key"] = r[2]!.DeepClone(), ["pinned"] = Number(r[3]) == 1 } : r[2]?.DeepClone();
                    result[MergeMaps[i]]![key] = reg;
                }
        return result;
    }

    public static JsonObject FromMergeForm(JsonObject merge, int nowDay, bool ageTombstones = false)
    {
        if (nowDay is < 0 or > 100000) throw new ArgumentOutOfRangeException(nameof(nowDay));
        var entries = Maps.SelectMany((map, i) => merge[MergeMaps[i]]!.AsObject()
            .Select(p => (map, row: i != 2, key: p.Key, reg: p.Value!.AsObject())))
            .Where(e => !ageTombstones || !IsTrue(e.reg["tombstone"])
                || nowDay - Math.Min(Number(e.reg["day"] ?? JsonValue.Create(nowDay)), nowDay) <= 30).ToArray();
        var devices = entries.Select(e => Text(e.reg["deviceTag"])!).Distinct().Order(StringComparer.Ordinal).ToArray();
        var hosts = entries.Where(e => e.row).Select(e => e.key[..e.key.IndexOf('\n')]).Distinct().Order(StringComparer.Ordinal).ToArray();
        var rec = new JsonObject { ["d"] = new JsonArray(devices.Select(s => (JsonNode?)JsonValue.Create(s)).ToArray()),
            ["h"] = new JsonArray(hosts.Select(s => (JsonNode?)JsonValue.Create(s)).ToArray()), ["v"] = 1, ["x"] = new JsonObject() };
        foreach (var map in Maps) { rec[map] = new JsonObject(); rec["x"]![map] = new JsonObject(); }
        foreach (var (map, row, key, reg) in entries)
        {
            var at = key.IndexOf('\n');
            var k = row ? Array.IndexOf(hosts, key[..at]).ToString(CultureInfo.InvariantCulture) + key[at..] : key;
            var r = new JsonArray(reg["counter"]!.DeepClone(), JsonValue.Create(Array.IndexOf(devices, Text(reg["deviceTag"]))));
            var dead = IsTrue(reg["tombstone"]);
            if (dead) r.Add(reg["day"]?.DeepClone() ?? JsonValue.Create(nowDay));
            else if (map == "r") { r.Add(reg["value"]!["key"]!.DeepClone()); r.Add(IsTrue(reg["value"]!["pinned"]) ? 1 : 0); }
            else r.Add(reg["value"]?.DeepClone());
            (dead ? rec["x"]![map] : rec[map])![k] = r;
        }
        return rec;
    }
}
