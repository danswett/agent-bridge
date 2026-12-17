namespace AgentBridge.Quality;

internal static class PayloadSizeCommand
{
    const string Usage = """
          payload-sizes [--vector-path DIR] [--repo DIR]
              Prints ordinal TSV minimum/maximum compact UTF-8 bytes and counts for valid/refused
              protocol vectors. Defaults to docs/protocol/vectors in the repository.
        """;

    [QualityCommand("payload-sizes", Usage, 2)]
    static int Dispatch(IReadOnlyList<string> args, TextWriter output)
    {
        var options = new Dictionary<string, string>(StringComparer.Ordinal);
        for (var i = 0; i < args.Count; i++)
        {
            var name = args[i];
            if (name is not ("--vector-path" or "--repo"))
                throw new ArgumentException($"Unexpected argument '{name}'.");
            if (++i == args.Count || args[i].StartsWith("--", StringComparison.Ordinal))
                throw new ArgumentException($"{name} needs a value.");
            options[name] = options.TryGetValue(name, out var existing) && existing.Length > 0
                ? existing + "," + args[i] : args[i];
        }
        var folder = options.GetValueOrDefault("--vector-path") ?? Path.Combine(
            options.GetValueOrDefault("--repo") ?? ChangedFiles.RepoRoot(Directory.GetCurrentDirectory()),
            "docs", "protocol", "vectors");
        PayloadSizeReport.Write(folder, output);
        return 0;
    }
}
