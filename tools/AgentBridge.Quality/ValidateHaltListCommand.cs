using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace AgentBridge.Quality;

static class ValidateHaltListCommand
{
    internal const string Usage = """
          validate-halt-list --path FILE
              Validate release halt policy offline without changing the file.
              Exit 0 = valid, 1 = invalid/unreadable policy, 2 = invalid arguments.
        """;

    [QualityCommand("validate-halt-list", Usage)]
    internal static int Run(IReadOnlyList<string> args, TextWriter output)
    {
        if (args is ["--help"] or ["-h"]) { output.WriteLine(Usage); return 0; }
        if (args is not ["--path", var path] || string.IsNullOrWhiteSpace(path) ||
            path.StartsWith("--", StringComparison.Ordinal))
        {
            output.WriteLine("validate-halt-list: expected --path FILE; use --help.");
            return 2;
        }
        try
        {
            Validate(path);
            return 0;
        }
        catch (Exception e) when (e is FormatException or JsonException or IOException or
            UnauthorizedAccessException or ArgumentException or NotSupportedException or InvalidOperationException)
        {
            output.WriteLine(e.Message);
            return 1;
        }
    }

    static void Validate(string path)
    {
        var size = new FileInfo(path).Length;
        if (size <= 0 || size > 65536)
            throw new FormatException("halt policy must be 1 through 65536 bytes");
        using var document = JsonDocument.Parse(File.ReadAllBytes(path), new JsonDocumentOptions { MaxDepth = 4 });
        var root = document.RootElement;
        if (root.ValueKind != JsonValueKind.Object)
            throw new FormatException("halt policy must be an object");
        var names = root.EnumerateObject().Select(property => property.Name).ToArray();
        if (names.Length != 2 || !names.Contains("v", StringComparer.Ordinal) ||
            !names.Contains("halted", StringComparer.Ordinal))
            throw new FormatException("halt policy must contain exactly v and halted");
        var version = root.GetProperty("v");
        if (version.ValueKind != JsonValueKind.Number || !version.TryGetInt32(out var schema) || schema != 1)
            throw new FormatException("halt policy v must be the integer 1");
        var halted = root.GetProperty("halted");
        if (halted.ValueKind != JsonValueKind.Array || halted.GetArrayLength() > 1024)
            throw new FormatException("halt policy halted must be a bounded array");
        foreach (var entry in halted.EnumerateArray())
        {
            if (entry.ValueKind != JsonValueKind.String)
                throw new FormatException("halted versions must be strings");
            var match = Regex.Match(entry.GetString()!, @"^0\.1\.(0|[1-9][0-9]{0,18})\z");
            if (!match.Success) throw new FormatException("invalid halted version");
            if (!long.TryParse(match.Groups[1].Value, NumberStyles.None, CultureInfo.InvariantCulture, out _))
                throw new FormatException("halted version run exceeds the client range");
        }
    }
}
