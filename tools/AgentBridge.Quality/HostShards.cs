using System.Globalization;
using System.Text.Json;

namespace AgentBridge.Quality;

static class HostShards
{
    const string Usage = """
          host-shards --shard N [--of M] [--weights FILE] [--repo DIR]
              The legacy host-class weights split (M is 1..64, defaults to 3): one filter line, empty
              for M=1. Unlisted classes run in the last shard; suffix collisions stay together.
              FILE defaults to quality/baselines/host-test-class-seconds.json in the repository.

        """;

    [QualityCommand("host-shards", Usage, 3)]
    static int Dispatch(IReadOnlyList<string> args, TextWriter output)
    {
        var options = new Dictionary<string, string>(StringComparer.Ordinal);
        for (var i = 0; i < args.Count; i++)
        {
            var name = args[i];
            if (name is not ("--shard" or "--of" or "--weights" or "--repo"))
                throw new ArgumentException($"Unexpected argument '{name}'.");
            if (i + 1 >= args.Count || args[i + 1].StartsWith("--", StringComparison.Ordinal))
                throw new ArgumentException($"{name} needs a value.");
            var value = args[++i];
            var key = name[2..];
            options[key] = options.TryGetValue(key, out var existing) && existing.Length > 0 ? existing + "," + value : value;
        }
        return Run(options, output);
    }

    public static int Run(Dictionary<string, string> options, TextWriter output)
    {
        var shard = int.Parse(options.GetValueOrDefault("shard") ??
            throw new ArgumentException("host-shards needs --shard."), CultureInfo.InvariantCulture);
        var of = int.Parse(options.GetValueOrDefault("of") ?? "3", CultureInfo.InvariantCulture);
        if (of > 64) { throw new ArgumentException("Shard count must be 1..64."); }
        if (of < 1 || shard < 1 || shard > of) { throw new ArgumentException($"Shard must be 1..{of}."); }
        if (of == 1) { output.WriteLine(""); return 0; }
        var path = options.GetValueOrDefault("weights") ?? Path.Combine(
            options.GetValueOrDefault("repo") ?? ChangedFiles.RepoRoot(Directory.GetCurrentDirectory()),
            "quality", "baselines", "host-test-class-seconds.json");
        try
        {
            using var data = JsonDocument.Parse(File.ReadAllText(path));
            output.WriteLine(Filter(data.RootElement, shard, of));
        }
        catch (JsonException e) { throw new FormatException("Invalid host shard weights JSON.", e); }
        return 0;
    }

    static string Filter(JsonElement data, int shard, int of)
    {
        // Keep the original host weights contract, not ShardPlanner's discovered-class/median policy.
        // PowerShell sorted names case-sensitively using the current culture, and group keys without case.
        var order = StringComparer.CurrentCulture;
        var weight = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);
        foreach (var p in data.GetProperty("classes").EnumerateObject()) { weight[p.Name] = p.Value.GetDouble(); }
        var names = weight.Keys.Order(order).ToArray();
        var parent = names.ToDictionary(n => n, n => n, StringComparer.OrdinalIgnoreCase);
        string Root(string n)
        {
            while (!string.Equals(parent[n], n, StringComparison.Ordinal)) { n = parent[n]; }
            return n;
        }
        foreach (var a in names)
            foreach (var b in names)
                if (a != b && (b + ".").Contains(a + ".", StringComparison.Ordinal)) { parent[Root(b)] = Root(a); }
        var groups = names.GroupBy(Root, StringComparer.CurrentCultureIgnoreCase)
            .Select(g => (Key: g.Key, Classes: g.ToArray(), Seconds: g.Sum(n => weight[n])))
            .OrderByDescending(g => g.Seconds).ThenBy(g => g.Key, StringComparer.CurrentCultureIgnoreCase);
        var load = new double[of];
        load[^1] = data.TryGetProperty("rest", out var rest) ? rest.GetDouble() : 0;
        var bins = Enumerable.Range(0, of).Select(_ => new List<string>()).ToArray();
        foreach (var group in groups)
        {
            var to = 0;
            for (var i = 1; i < of; i++) { if (load[i] < load[to]) { to = i; } }
            load[to] += group.Seconds;
            bins[to].AddRange(group.Classes);
        }
        var filter = shard < of
            ? string.Join('|', bins[shard - 1].Order(order).Select(n => $"FullyQualifiedName~{n}."))
            : string.Join('&', bins.Take(of - 1).SelectMany(b => b).Order(order).Select(n => $"FullyQualifiedName!~{n}."));
        if (filter.Length == 0)
            throw new InvalidOperationException($"Shard {shard} of {of} would have no filter; the weights file lists too few classes.");
        return filter;
    }
}
