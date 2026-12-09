using System.Text.Json;

namespace AgentBridge.Quality;

static class ProductShardGateOfflineCommand
{
    const string Usage = """
          product-shard-gate-offline --context FILE --results DIR
              Validate local product shards using an explicit JSON context, never the environment.
              Context has eight string fields: GITHUB_SHA, GITHUB_RUN_ID, GITHUB_RUN_ATTEMPT,
              PLAN_RESULT, PRODUCT_SELECTED, WHOLE_RING, PRODUCT_OS (JSON text), PRODUCT_RESULT.
              Exit 0 accepts evidence, 1 refuses input/evidence, 2 rejects arguments.

        """;
    static readonly string[] Fields = ["GITHUB_SHA", "GITHUB_RUN_ID", "GITHUB_RUN_ATTEMPT",
        "PLAN_RESULT", "PRODUCT_SELECTED", "WHOLE_RING", "PRODUCT_OS", "PRODUCT_RESULT"];

    [QualityCommand("product-shard-gate-offline", Usage)]
    static int Run(IReadOnlyList<string> args, TextWriter output)
    {
        if (args.Count == 1 && args[0] is "--help" or "-h") { output.WriteLine(Usage); return 0; }
        var options = new Dictionary<string, string>(StringComparer.Ordinal);
        for (var i = 0; i < args.Count; i++)
        {
            if (args[i] is not ("--context" or "--results") || i + 1 == args.Count ||
                string.IsNullOrWhiteSpace(args[i + 1]) || args[i + 1].StartsWith("--", StringComparison.Ordinal) ||
                !options.TryAdd(args[i], args[++i]))
            {
                output.WriteLine("product-shard-gate-offline: expected exactly --context FILE and --results DIR (or --help).");
                return 2;
            }
        }
        if (options.Count != 2)
        {
            output.WriteLine("product-shard-gate-offline: expected exactly --context FILE and --results DIR (or --help).");
            return 2;
        }
        var context = new Dictionary<string, string?>(StringComparer.Ordinal);
        try
        {
            using var stream = File.OpenRead(options["--context"]);
            using var document = JsonDocument.Parse(stream);
            if (document.RootElement.ValueKind != JsonValueKind.Object)
                throw new InvalidDataException();
            foreach (var field in document.RootElement.EnumerateObject())
            {
                if (!Fields.Contains(field.Name, StringComparer.Ordinal) || field.Value.ValueKind != JsonValueKind.String ||
                    !context.TryAdd(field.Name, field.Value.GetString()))
                    throw new InvalidDataException();
            }
            if (context.Count != Fields.Length) throw new InvalidDataException();
        }
        catch (Exception e) when (e is JsonException or InvalidDataException or InvalidOperationException)
        {
            output.WriteLine("Invalid product shard context.");
            return 1;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            output.WriteLine("Cannot read product shard context.");
            return 1;
        }
        try
        {
            return ProductShardGateCommand.Run(["--results", options["--results"]], output, key => context.GetValueOrDefault(key));
        }
        catch (InvalidOperationException)
        {
            output.WriteLine("Invalid product shard evidence.");
            return 1;
        }
    }
}
