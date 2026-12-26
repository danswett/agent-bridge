using System.Text.Json;
using AgentBridge.Protocol;
using AgentBridge.Roster;

namespace AgentBridge.Host.Fleet;

// Roster cut 6 (#6121): the host's reader for the shard carrier (docs/protocol/roster-views.md). A machine's pages are one
// immutable unit of one revision: every page must carry the same signed fence, sit at its own index, pass the carrier
// check and, when the device roster is known, verify under that machine's serving host key. A page set that mixes
// revisions, names another projection or comes from a revoked or unknown signer yields no rows at all, and the machine
// reads incomplete, never as a negative answer. Completeness is the machine's own and each page's, never fleet-wide.
public sealed partial class RelayFleetRoster
{
    // The projection FleetPublisher publishes (cut 5, #6129).
    internal const string ShardScope = "fleet-roster";

    internal sealed record ShardAssembly(IReadOnlyList<JsonElement> Rows, JsonElement? Launch, bool Complete, IReadOnlyList<bool> PageComplete);

    internal static ShardAssembly? AssembleShards(string id, JsonElement record, RosterVerifier? roster)
    {
        List<JsonElement> pages = record.TryGetProperty("shardPages", out var held) && held.ValueKind == JsonValueKind.Array
            ? [.. held.EnumerateArray()] : [record];
        if (pages.Count == 0) { return null; }
        Func<JsonElement, bool>? verify = null;
        if (roster is not null)
        {
            lock (roster)
            {
                if (roster.AcceptHostSign && roster.Serving.TryGetValue(id, out var add) && !roster.SignerKeyCollides(add)
                    && roster.Graph[add].Body.Device is { Kind: RosterKinds.Host, HostSign: { } key })
                { verify = page => FleetRecordSigning.Verify(page, key); }
            }
            // Revocation fence: a roster that no longer serves this host's key admits none of its pages.
            if (verify is null) { return null; }
        }
        var first = pages[0];
        for (var i = 0; i < pages.Count; i++)
        {
            var page = pages[i];
            if (page.ValueKind != JsonValueKind.Object || RosterShardEnvelope.Check(page) is not null
                || page.GetProperty("machine").GetString() != id || page.GetProperty("page").GetInt32() != i
                || page.GetProperty("pages").GetInt32() != pages.Count || !SameRevision(first, page)
                || verify is not null && !verify(page)) { return null; }
        }
        // Scope fence: only the projection the host publishes is a roster.
        if (first.GetProperty("view").GetProperty("scope").GetString() != ShardScope) { return null; }

        var parts = new Dictionary<string, (long Parts, SortedDictionary<long, byte[]> Data)>(StringComparer.Ordinal);
        var order = new List<string>();
        foreach (var page in pages)
        {
            var manifest = page.GetProperty("manifest"); var shards = page.GetProperty("shards");
            for (var i = 0; i < manifest.GetArrayLength(); i++)
            {
                var group = manifest[i].GetProperty("group").GetString()!;
                var count = manifest[i].GetProperty("parts").GetInt64();
                if (!parts.TryGetValue(group, out var entry)) { parts[group] = entry = (count, new()); order.Add(group); }
                if (entry.Parts != count || !entry.Data.TryAdd(manifest[i].GetProperty("part").GetInt64(),
                    Convert.FromBase64String(shards[i].GetProperty("data").GetString()!))) { return null; }
            }
        }
        var rows = new List<JsonElement>();
        JsonElement? launch = null;
        foreach (var group in order)
        {
            var (count, data) = parts[group];
            if (data.Count != count) { return null; }
            JsonElement value;
            try { using var doc = StrictJson.Parse(data.Values.SelectMany(b => b).ToArray(), "field group"); value = doc.RootElement.Clone(); }
            catch (RosterFormatException) { return null; }
            catch (InvalidOperationException) { return null; }
            if (group.StartsWith("session-", StringComparison.Ordinal))
            {
                // The checks the relay applies to a legacy row, plus the members every row needs; anything else refuses the set.
                if (!SessionRow(value)) { return null; }
                rows.Add(value);
            }
            else if (group == "launch") { launch = value; }
        }
        var view = first.GetProperty("view");
        var pageComplete = pages.Select(p => p.GetProperty("view").GetProperty("page").GetProperty("complete").GetBoolean()).ToList();
        var complete = view.GetProperty("complete").GetBoolean() && pageComplete.All(c => c) && parts.Count == first.GetProperty("groups").GetInt64();
        return new(rows, launch, complete, pageComplete);
    }

    static readonly HashSet<string> SessionMembers = [.. RosterFieldCatalog.Fields.Select(f => f.Name)];

    // The catalog's checks, except that metadata takes every group the host validates, as ReadSession does: the catalog's
    // metadata check is relay ingress, which admits only advertised groups (#4969 R2). Shard rows are the relay's own bytes, not
    // re-encoded, so the budget is on those bytes.
    static readonly Func<JsonElement, bool> IngressMetadata = RosterFieldCatalog.Fields.Single(f => f.Name == "metadata").Valid;
    static readonly IReadOnlyList<Func<JsonElement, bool>> RowChecks = [.. RosterFieldCatalog.Checks.Where(c => c != IngressMetadata),
        row => !row.TryGetProperty("metadata", out var m) || RosterRoleMetadata.Read(m, row.TryGetProperty("name", out _), RosterRoleMetadata.Groups, retain: true) is var _];

    static bool SessionRow(JsonElement row)
    {
        try
        {
            return row.ValueKind == JsonValueKind.Object
                && row.TryGetProperty("node", out var node) && node.ValueKind == JsonValueKind.String
                && row.TryGetProperty("since", out var since) && since.ValueKind == JsonValueKind.String
                && row.EnumerateObject().All(p => SessionMembers.Contains(p.Name))
                && RowChecks.All(check => check(row));
        }
        catch (Exception e) when (e is InvalidOperationException or InvalidDataException or FormatException or ArgumentException) { return false; }
    }

    // One revision: the transport order and the view fence, but not the page's own index or continuation.
    static bool SameRevision(JsonElement a, JsonElement b)
    {
        static string? Raw(JsonElement e, params string[] path)
        {
            foreach (var key in path) { if (e.ValueKind != JsonValueKind.Object || !e.TryGetProperty(key, out e)) { return null; } }
            return e.GetRawText();
        }
        string[][] members = [["epoch"], ["seq"], ["at"], ["groups"], ["view", "scope"], ["view", "generation"], ["view", "revision"],
            ["view", "complete"], ["view", "page", "snapshot"]];
        return members.All(path => Raw(a, path) is { } x && x == Raw(b, path));
    }
}
