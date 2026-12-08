using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace AgentBridge.Quality;

static class SliceFormCheckCommand
{
    internal const string Usage = """
          slice-form-check --body FILE --size-lines N
              Offline nine-field form linter. N is a caller-supplied normalized integer
              estimate (1..400), not cross-checked against the nonblank body size field.
              JSON missingFields are ordered; exit 0 = complete, 1 = missing/invalid fields,
              2 = invalid arguments or unreadable input. Non-authoritative: no placement,
              grant, label authority or verified size of a future PR. No live reads/writes.
        """;

    static readonly (string Name, string Pattern)[] Rules =
    [
        ("outcome", "(one )?outcome"),
        ("size (400 lines or fewer)", @"size( estimate)?( \(.*?\))?"),
        ("acceptance criteria", "acceptance( criteria)?"),
        ("failing-first test", "failing[- ]first test( named)?"),
        ("files or area", "files( expected( to change)?)?|area"),
        ("hold group", "(hold|parallel) group"),
        ("sensitive yes or no", @"sensitive\??"),
        ("model", "model"),
        ("end-when", "end[- ]when")
    ];
    const RegexOptions Options = RegexOptions.IgnoreCase | RegexOptions.CultureInvariant;
    static readonly Regex Heading = new(@"^#{2,3}\s+(.+?)\s*$", Options);
    static readonly Regex Inline = new(@"^\s*(?:\*\*)?(?<heading>" +
        string.Join("|", Rules.Select(r => r.Pattern)) + @"):(?:\*\*)?\s*(?<text>.*)$", Options);
    static readonly Regex[] Names = Rules.Select(r => new Regex("^(?:" + r.Pattern + ")$", Options)).ToArray();
    static readonly Regex Placeholder = new(@"^(_?No response_?|```.*)$", Options);
    static readonly Regex Sensitivity = new(@"^(yes|no|true|false)\b", Options);

    [QualityCommand("slice-form-check", Usage, 12)]
    static int Dispatch(IReadOnlyList<string> args, TextWriter output) => Run(args, output);

    public static int Run(IReadOnlyList<string> args, TextWriter output)
    {
        if (args.Count == 1 && args[0] is "-h" or "--help")
        {
            output.WriteLine(Usage);
            return 0;
        }
        try
        {
            var options = new Dictionary<string, string>(StringComparer.Ordinal);
            for (var i = 0; i < args.Count; i++)
            {
                var name = args[i];
                if (name is not ("--body" or "--size-lines") || options.ContainsKey(name))
                    throw new ArgumentException("Expected unique --body and --size-lines options.");
                if (++i >= args.Count || string.IsNullOrWhiteSpace(args[i]) ||
                    args[i].StartsWith("--", StringComparison.Ordinal))
                    throw new ArgumentException("Each option needs a nonblank value.");
                options.Add(name, args[i]);
            }
            if (!options.TryGetValue("--body", out var path) ||
                !options.TryGetValue("--size-lines", out var sizeText) ||
                !int.TryParse(sizeText, NumberStyles.Integer, CultureInfo.InvariantCulture, out var size))
                throw new ArgumentException("Required: --body FILE and --size-lines INTEGER.");
            var missing = MissingFields(File.ReadAllText(path), size);
            output.WriteLine(JsonSerializer.Serialize(new
            {
                missingFields = missing,
                normalizedSizeLines = size,
                assumption = "Local non-authoritative form check; caller-supplied normalized size estimate, " +
                    "not cross-checked against body text. No placement, grant, label authority or verified size of a future PR."
            }));
            return missing.Length == 0 ? 0 : 1;
        }
        catch (ArgumentException)
        {
            output.WriteLine("slice-form-check: invalid arguments; expected unique --body FILE and --size-lines INTEGER.");
            return 2;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or NotSupportedException or System.Security.SecurityException)
        {
            output.WriteLine("slice-form-check: cannot read the body file.");
            return 2;
        }
    }

    static string[] MissingFields(string body, int size)
    {
        var values = new string?[Rules.Length];
        var current = -1;
        foreach (var line in Regex.Split(body, @"\r?\n"))
        {
            var heading = Heading.Match(line);
            var inline = heading.Success ? Match.Empty : Inline.Match(line);
            var text = line;
            if (heading.Success || inline.Success)
            {
                var name = heading.Success ? heading.Groups[1].Value : inline.Groups["heading"].Value;
                current = Array.FindIndex(Names, r => r.IsMatch(name));
                text = heading.Success ? "" : inline.Groups["text"].Value;
            }
            text = text.Trim();
            if (current >= 0 && text.Length > 0 && !Placeholder.IsMatch(text))
                values[current] = (values[current] + " " + text).Trim();
        }
        return Rules.Where((rule, i) => string.IsNullOrEmpty(values[i]) ||
            (i == 1 && size is < 1 or > 400) || (i == 6 && !Sensitivity.IsMatch(values[i]!)))
            .Select(rule => rule.Name).ToArray();
    }
}
