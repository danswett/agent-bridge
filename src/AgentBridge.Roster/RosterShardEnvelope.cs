using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace AgentBridge.Roster;

public sealed record RosterShardFence(string Scope, string Generation, long Revision, bool Complete, string Snapshot, long Groups);

// Cut-3 envelope admission only. Group assembly/coverage and the incremental store follow separately.
public static class RosterShardEnvelope
{
    public const int MaxRecordBytes = 16 * 1024;
    static readonly string[] Members = ["v", "machine", "epoch", "seq", "at", "truncated", "page", "pages", "view", "groups", "manifest", "shards", "sig"];

    public static RosterShardFence? Fence(JsonElement record) => record.TryGetProperty("view", out var v)
        ? new(Id(v, "scope"), Id(v, "generation"), v.GetProperty("revision").GetInt64(), v.GetProperty("complete").GetBoolean(),
            Id(v.GetProperty("page"), "snapshot"), record.GetProperty("groups").GetInt64()) : null;

    public static string? Check(JsonElement record)
    {
        var bytes = Encoding.UTF8.GetBytes(record.GetRawText());
        if (bytes.Length > MaxRecordBytes) { return "too-large"; }
        try
        {
            using var strict = StrictJson.Parse(bytes, "shard envelope");
            Shape(record, Members);
            var sig = Codec.FromBase64Url(StrictJson.String(record.GetProperty("sig"), "sig"), "sig");
            P256.CheckRosterSignature(sig, "sig");
            var view = record.GetProperty("view");
            View(view);
            var complete = view.GetProperty("complete").GetBoolean();
            if (record.GetProperty("truncated").GetBoolean() == complete) { return "bad-record"; }
            var page = view.GetProperty("page");
            if (Natural(page, "index") != record.GetProperty("page").GetInt32()
                || !StrictJson.Bool(page.GetProperty("complete"), "page.complete")) { return "bad-record"; }
            var more = record.GetProperty("page").GetInt32() + 1 < record.GetProperty("pages").GetInt32();
            var hasNext = page.TryGetProperty("next", out var next) && next.ValueKind != JsonValueKind.Null;
            if (more != hasNext) { return "bad-record"; }
            var groups = Natural(record, "groups");
            var manifest = record.GetProperty("manifest");
            var shards = record.GetProperty("shards");
            if (manifest.ValueKind != JsonValueKind.Array || shards.ValueKind != JsonValueKind.Array
                || manifest.GetArrayLength() > 4 || manifest.GetArrayLength() != shards.GetArrayLength()
                || (groups == 0) != (manifest.GetArrayLength() == 0)
                || groups == 0 && record.GetProperty("pages").GetInt32() != 1) { return "bad-record"; }
            var seen = new HashSet<(string Group, long Part)>();
            for (var i = 0; i < manifest.GetArrayLength(); i++)
            {
                var descriptor = manifest[i]; var shard = shards[i];
                Shape(descriptor, ["group", "part", "parts", "bytes", "sha256"]);
                Shape(shard, ["view", "group", "part", "data"]);
                View(shard.GetProperty("view"));
                var group = Id(descriptor, "group"); var part = Natural(descriptor, "part");
                var parts = Natural(descriptor, "parts"); var count = Natural(descriptor, "bytes");
                if (parts is < 1 or > int.MaxValue || part >= parts || count is < 1 or > 8192
                    || !seen.Add((group, part)) || Id(shard, "group") != group || Natural(shard, "part") != part
                    || !JsonElement.DeepEquals(view, shard.GetProperty("view"))) { return "bad-record"; }
                var hash = StrictJson.String(descriptor.GetProperty("sha256"), "sha256");
                var encoded = StrictJson.String(shard.GetProperty("data"), "data");
                if (encoded.Length > 10924) { return "bad-record"; }
                var data = new byte[8192];
                if (!Convert.TryFromBase64String(encoded, data, out var length) || length != count
                    || Convert.ToBase64String(data, 0, length) != encoded
                    || Convert.ToHexStringLower(SHA256.HashData(data.AsSpan(0, length))) != hash) { return "bad-record"; }
            }
            return null;
        }
        catch (RosterFormatException) { return "bad-record"; }
        catch (InvalidOperationException) { return "bad-record"; }
    }

    static void View(JsonElement view)
    {
        Shape(view, ["scope", "generation", "revision", "complete", "page"]);
        _ = Id(view, "scope"); _ = Id(view, "generation"); _ = Natural(view, "revision");
        _ = StrictJson.Bool(view.GetProperty("complete"), "complete");
        var page = StrictJson.Object(view.GetProperty("page"), "page");
        StrictJson.Members(page, ["snapshot", "index", "next", "complete"], ["snapshot", "index", "complete"], "page");
        _ = Id(page, "snapshot"); _ = Natural(page, "index");
        _ = StrictJson.Bool(page.GetProperty("complete"), "page.complete");
        if (page.TryGetProperty("next", out var next) && next.ValueKind != JsonValueKind.Null) { _ = Id(page, "next"); }
    }

    static void Shape(JsonElement value, string[] members)
    {
        StrictJson.Object(value, "envelope");
        StrictJson.Members(value, members, members, "envelope");
    }

    static string Id(JsonElement value, string name)
    {
        var id = StrictJson.String(value.GetProperty(name), name);
        return id.Length is >= 1 and <= 128 && id.All(c => char.IsAsciiLetterOrDigit(c) || c is '_' or '-')
            ? id : throw new RosterFormatException(Refusal.Type, name);
    }

    static long Natural(JsonElement value, string name)
    {
        var number = value.GetProperty(name);
        return number.ValueKind == JsonValueKind.Number && number.TryGetInt64(out var n) && n >= 0
            && number.GetRawText().All(c => c is >= '0' and <= '9') ? n : throw new RosterFormatException(Refusal.Type, name);
    }
}
