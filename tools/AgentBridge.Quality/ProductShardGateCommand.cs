using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace AgentBridge.Quality;

internal static class ProductShardGateCommand
{
    internal const string Usage = """
          product-shard-gate --results DIR
              Validate every planned product shard against the CI identity and result.
              Reads the existing CI environment; no network or child processes. Exit 1 refuses evidence.

        """;
    [QualityCommand("product-shard-gate", Usage)]
    static int Dispatch(IReadOnlyList<string> args, TextWriter output) => Run(args, output, Environment.GetEnvironmentVariable);

    internal static int Run(IReadOnlyList<string> args, TextWriter output, Func<string, string?> env)
    {
        if (args.Count == 1 && args[0] is "--help" or "-h") { output.WriteLine(Usage); return 0; }
        if (args.Count != 2 || args[0] != "--results" || string.IsNullOrWhiteSpace(args[1]) || args[1].StartsWith("--", StringComparison.Ordinal))
        {
            output.WriteLine("product-shard-gate: expected exactly --results DIR (or --help).");
            return 2;
        }
        const string invalidRow = "Stale, duplicate, foreign or failed product shard evidence.";
        try
        {
            void Require(bool valid, string message) { if (!valid) throw new InvalidDataException(message); }
            bool Positive(string? value) => Regex.IsMatch(value ?? "", @"\A[1-9][0-9]*\z");
            Require(Regex.IsMatch(env("GITHUB_SHA") ?? "", @"\A[0-9a-f]{40}\z") && Positive(env("GITHUB_RUN_ID")) &&
                Positive(env("GITHUB_RUN_ATTEMPT")), "Missing CI identity.");
            Require(env("PLAN_RESULT") == "success" && env("PRODUCT_SELECTED") is "true" or "false" &&
                env("WHOLE_RING") is "true" or "false", "The product selection is unavailable.");
            var files = Directory.Exists(args[1]) ? Directory.GetFiles(args[1], "result.json",
                new EnumerationOptions { RecurseSubdirectories = true, IgnoreInaccessible = false }) : [];
            if (env("PRODUCT_SELECTED") == "false" && env("WHOLE_RING") == "false")
            {
                Require(files.Length == 0 && env("PRODUCT_RESULT") == "skipped", "Unselected product work ran.");
                output.WriteLine("No product work was selected.");
                return 0;
            }
            // A release whose plan left every x64 shard to R0's evidence (release-evidence, design 3.10 E2) and planned no leg at all.
            if (env("PRODUCT_EVIDENCED") == "true" && env("PRODUCT_OS") == "[]")
            {
                Require(files.Length == 0 && env("PRODUCT_RESULT") == "skipped", "Product work ran that the plan left to R0's evidence.");
                output.WriteLine("No product leg was planned: R0 ran every x64 shard green at this commit.");
                return 0;
            }
            using var plan = JsonDocument.Parse(env("PRODUCT_OS") ?? "null");
            var oses = plan.RootElement.ValueKind == JsonValueKind.Array ? plan.RootElement.EnumerateArray().ToArray() :
                plan.RootElement.ValueKind == JsonValueKind.Null ? [] : new[] { plan.RootElement };
            Require(oses.Length > 0 && oses.Select(Value).Distinct(StringComparer.OrdinalIgnoreCase).Count() == oses.Length,
                "Missing or duplicate product OS plan.");
            var expected = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var os in oses.Select(Value))
            {
                Require(os is "ubuntu-latest" or "windows-latest" or "windows-11-arm", "Unknown product OS.");
                foreach (var shard in Enumerable.Range(1, os == "windows-11-arm" ? 1 : CiPlan.ProductShards(os))) expected.Add($"{os}/{shard}");
            }
            Require(files.Length == expected.Count, "Missing or extra product shard evidence.");
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var armFailure = false;
            foreach (var file in files)
            {
                using var document = JsonDocument.Parse(File.ReadAllText(file));
                var row = document.RootElement;
                string Text(string name) => row.ValueKind == JsonValueKind.Object ?
                    Value(row.EnumerateObject().LastOrDefault(p => p.Name.Equals(name, StringComparison.OrdinalIgnoreCase)).Value) : "";
                var os = Text("os"); var status = Text("status"); var attempt = Text("attempt");
                Require(expected.Contains($"{os}/{Text("shard")}") && seen.Add($"{os}/{Text("shard")}") &&
                    Text("sha") == env("GITHUB_SHA") && Text("run") == env("GITHUB_RUN_ID") && Positive(attempt) &&
                    long.TryParse(attempt, NumberStyles.None, CultureInfo.InvariantCulture, out var number) &&
                    long.TryParse(env("GITHUB_RUN_ATTEMPT"), NumberStyles.None, CultureInfo.InvariantCulture, out var current) && number <= current &&
                    (status == "success" || os == "windows-11-arm" && status == "failure"), invalidRow);
                armFailure |= status == "failure";
            }
            // On a release dispatch ci.yml's Arm64 leg is continue-on-error (PRODUCT_ARM_NONFATAL), and GitHub may then report the
            // job's result as success though that leg failed. It is the same waived failure either way; nothing else is let through.
            var nonFatal = armFailure && env("PRODUCT_ARM_NONFATAL") == "true" && env("PRODUCT_RESULT") == "success";
            Require(nonFatal || env("PRODUCT_RESULT") == (armFailure ? "failure" : "success"), "Product result disagrees with shard evidence.");
            output.WriteLine("Every planned product shard completed; only the exact existing Arm64 failure waiver is permitted.");
            return 0;
        }
        catch (InvalidDataException e) { output.WriteLine(e.Message); return 1; }
        catch (JsonException) { output.WriteLine(invalidRow); return 1; }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            output.WriteLine("Cannot read product shard evidence.");
            return 1;
        }
    }

    static string Value(JsonElement value) => value.ValueKind switch
    {
        JsonValueKind.String => value.GetString()!,
        JsonValueKind.Number => value.ToString(),
        _ => ""
    };
}
