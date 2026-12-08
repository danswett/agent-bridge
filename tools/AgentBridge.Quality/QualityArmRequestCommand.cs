using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace AgentBridge.Quality;

static class QualityArmRequestCommand
{
    internal const string Usage = """
          quality-arm-request --draft FILE --checks FILE
              Offline SHADOW ARM REQUEST formatter for SG Quality Lead; never sends or arms.
              Draft uses the existing PascalCase receipt fields. Checks requires CurrentHead,
              ChecksHead, ChecksState, HoldState and ChecksEvidence.
              Supplied metadata is not authenticated; Quality independently rechecks and decides. Exit 1 = refused,
              2 = invalid arguments, JSON or unreadable input. No usable request on failure.
        """;
    const string Recipient = "SG Quality Lead";
    const string Session = @"\A[Ss][Gg] [A-Za-z0-9 .()+-]+\z";
    const string Head = @"\A[a-f0-9]{40}\z";

    [QualityCommand("quality-arm-request", Usage)]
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
                if (name is not ("--draft" or "--checks") || options.ContainsKey(name) ||
                    ++i >= args.Count || string.IsNullOrWhiteSpace(args[i]) || args[i].StartsWith("--", StringComparison.Ordinal))
                    throw new ArgumentException();
                options.Add(name, args[i]);
            }
            if (!options.ContainsKey("--draft") || !options.ContainsKey("--checks")) throw new ArgumentException();
            using var draft = JsonDocument.Parse(File.ReadAllText(options["--draft"], new UTF8Encoding(false, true)));
            using var checks = JsonDocument.Parse(File.ReadAllText(options["--checks"], new UTF8Encoding(false, true)));
            Unambiguous(draft.RootElement);
            Unambiguous(checks.RootElement);
            var message = Format(draft.RootElement, checks.RootElement, out var head);
            output.WriteLine(JsonSerializer.Serialize(new
            {
                Status = "REQUEST", Reason = "Quality-verification-required", Mode = "shadow",
                RequestOnly = true, Recipient, Message = message, MatchHeadCommit = head
            }));
            return 0;
        }
        catch (FormatException e) { output.WriteLine($"quality-arm-request: refused: {e.Message}"); return 1; }
        catch (DecoderFallbackException) { output.WriteLine("quality-arm-request: malformed snapshot encoding."); return 2; }
        catch (ArgumentException) { output.WriteLine("quality-arm-request: expected unique --draft FILE and --checks FILE."); return 2; }
        catch (JsonException) { output.WriteLine("quality-arm-request: malformed JSON snapshot."); return 2; }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or NotSupportedException or System.Security.SecurityException)
        {
            output.WriteLine("quality-arm-request: cannot read snapshot.");
            return 2;
        }
    }

    static void Require(bool condition, string reason = "incomplete-receipt")
    {
        if (!condition) throw new FormatException(reason);
    }

    static JsonElement Field(JsonElement value, string name)
    {
        Require(value.ValueKind == JsonValueKind.Object && value.TryGetProperty(name, out _));
        return value.GetProperty(name);
    }

    static string Text(JsonElement value, string name)
    {
        var field = Field(value, name);
        Require(field.ValueKind == JsonValueKind.String);
        return field.GetString()!;
    }

    static bool Boolean(JsonElement value, string name)
    {
        var field = Field(value, name);
        Require(field.ValueKind is JsonValueKind.True or JsonValueKind.False);
        return field.GetBoolean();
    }

    static JsonElement Array(JsonElement value, string name)
    {
        var field = Field(value, name);
        Require(field.ValueKind == JsonValueKind.Array);
        return field;
    }

    static bool Matches(string value, string pattern) => Regex.IsMatch(value, pattern, RegexOptions.CultureInvariant);
    static string Normalize(string name) => Regex.Replace(name, " +", " ").Trim();

    static void Unambiguous(JsonElement value)
    {
        if (value.ValueKind == JsonValueKind.Object)
        {
            var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var property in value.EnumerateObject())
            {
                Require(names.Add(property.Name), "ambiguous-snapshot");
                Unambiguous(property.Value);
            }
        }
        else if (value.ValueKind == JsonValueKind.Array)
            foreach (var item in value.EnumerateArray()) Unambiguous(item);
    }

    static string Format(JsonElement d, JsonElement c, out string head)
    {
        Require(Text(d, "Kind") == "DRAFT" && Text(d, "Mode") == "shadow" &&
            Boolean(d, "RequestOnly") && Text(d, "Recipient") == Recipient &&
            Text(d, "ReviewState") == "CLEAN" && Array(d, "MissingFamilies").GetArrayLength() == 0);
        var sensitive = Boolean(d, "Sensitive");
        var url = Text(d, "PrUrl");
        head = Text(d, "Head");
        var builder = Text(d, "BuilderSession");
        Require(Matches(url, @"\Ahttps://github\.com/[A-Za-z0-9_.-]+/[A-Za-z0-9_.-]+/pull/[1-9][0-9]*\z") &&
            Matches(head, Head) && Matches(builder, Session));
        var current = Text(c, "CurrentHead");
        Require(Matches(current.ToLowerInvariant(), Head) && head == current.ToLowerInvariant() &&
            Text(d, "CurrentHead") == head, "moved-head");
        builder = Normalize(builder);
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var evidence = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var families = new HashSet<string>(StringComparer.Ordinal);
        var lines = new List<string> { $"ARM REQUEST (shadow, request only): {url}", $"Head: {head}", $"Builder: {builder}" };
        foreach (var r in Array(d, "Readers").EnumerateArray())
        {
            var name = Text(r, "Reviewer");
            var model = Text(r, "Model");
            var family = Text(r, "Family");
            var link = Text(r, "Evidence");
            Require(Matches(name, Session) && ((family == "Claude" && Matches(model, @"\Aclaude-[a-z0-9.-]+\z")) ||
                (family == "OpenAI" && Matches(model, @"\Agpt-[a-z0-9.-]+\z"))) &&
                Text(r, "Head") == head && Text(r, "Verdict") == "CLEAN" && Text(r, "Reason") == "" &&
                Array(r, "Findings").GetArrayLength() == 0 &&
                Matches(link, @"\A" + Regex.Escape(url) + @"#(?:issuecomment|pullrequestreview)-[1-9][0-9]*\z"));
            name = Normalize(name);
            Require(!name.Equals(builder, StringComparison.OrdinalIgnoreCase) && names.Add(name) && evidence.Add(link));
            families.Add(family);
            lines.Add($"Reader: {name}, {model}, {family}, CLEAN at {head}; {link}");
        }
        Require(families.Count > 0 && (!sensitive || (families.Contains("Claude") && families.Contains("OpenAI"))));
        Require(Text(c, "HoldState") == "CLEAR", "held-or-unknown");
        var checksHead = Text(c, "ChecksHead").ToLowerInvariant();
        Require(Matches(checksHead, Head) && checksHead == head, "checks-head-mismatch");
        Require(Text(c, "ChecksState") == "SUCCESS", "checks-not-green");
        var checksEvidence = Text(c, "ChecksEvidence");
        var repo = url[..url.LastIndexOf("/pull/", StringComparison.Ordinal)];
        Require(Matches(checksEvidence, @"\A" + Regex.Escape(repo) +
            @"/(?:actions/runs/[1-9][0-9]*(?:/job/[1-9][0-9]*)?|pull/[1-9][0-9]*/checks)\z") &&
            (!checksEvidence.Contains("/pull/", StringComparison.Ordinal) || checksEvidence == url + "/checks"), "missing-check-evidence");
        lines.Add($"Checks: SUCCESS on {head}; {checksEvidence}");
        lines.Add($"Quality alone decides whether to arm; independently recheck receipts, current head, checks and holds, and require --match-head-commit {head}. This shadow request is not approval.");
        var message = string.Join("\n", lines);
        Require(Encoding.UTF8.GetByteCount(message) <= 60000, "message-too-large");
        return message;
    }
}
