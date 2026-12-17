namespace AgentBridge.Host.Core.Parsing;

// Copilot's workspace.yaml: flat `key: value` lines (id, cwd, git_root, repository,
// branch, name, user_named, created_at, updated_at). Only top-level scalars are read, which is all
// the CLI writes; anything nested or unrecognised is ignored rather than failing. A multi-line value is a block scalar
// (`name: |-` then indented lines: an ACP session's name is its whole first prompt), read whole, never as its `|-` header. UserNamed: the name is one a person
// gave the session (`user_named: true`), not one the CLI made up from the conversation.
internal sealed record Workspace(string? Name, string? Cwd, string? Repository, string? Branch, DateTimeOffset? CreatedAt, DateTimeOffset? UpdatedAt, bool UserNamed = false)
{
    public static Workspace? Read(string path)
    {
        string text;
        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            if (stream.Length > 256 * 1024) { return null; }
            using var reader = new StreamReader(stream);
            text = reader.ReadToEnd();
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return null; }
        return Parse(text);
    }

    public static Workspace Parse(string text)
    {
        var values = new Dictionary<string, string>(StringComparer.Ordinal);
        var userNamed = false;
        var lines = text.Split('\n');
        for (var i = 0; i < lines.Length; i++)
        {
            var line = lines[i].TrimEnd('\r');
            if (line.Length == 0 || char.IsWhiteSpace(line[0]) || line[0] is '#' or '-') { continue; }
            var colon = line.IndexOf(": ", StringComparison.Ordinal);
            if (colon <= 0) { continue; }
            values[line[..colon]] = Block(lines, i, line[(colon + 2)..]) ?? Scalar(line[(colon + 2)..]);
            // Only the YAML boolean, unquoted: a quoted "true" is a string, not a person's naming.
            if (line[..colon] == "user_named") { var flag = line[(colon + 2)..]; var hash = flag.IndexOf(" #", StringComparison.Ordinal); userNamed = (hash >= 0 ? flag[..hash] : flag).Trim() == "true"; }
        }
        string? Get(string key) => values.TryGetValue(key, out var v) && v.Length > 0 ? v : null;
        return new Workspace(Get("name"), Get("cwd"), Get("repository"), Get("branch"), Json.ParseTime(Get("created_at")), Json.ParseTime(Get("updated_at")),
            userNamed);
    }

    // The value of a block scalar whose header (`|`, `|-`, `>`, `>+`, `|2`, ...) ends line `at`: the indented lines after it, less
    // their indentation. Literal (`|`) keeps its line breaks; folded (`>`) joins lines with a space, a blank line being a break.
    // Trailing breaks are dropped whatever the chomping, as only display reads these. Null when the header is not one.
    internal static string? Block(string[] lines, int at, string header)
    {
        header = header.Trim();
        // A comment after the header follows a space or a tab.
        var comment = Enumerable.Range(1, Math.Max(0, header.Length - 1)).FirstOrDefault(k => header[k] == '#' && header[k - 1] is ' ' or '\t', -1);
        if (comment >= 0) { header = header[..comment].TrimEnd(); }
        if (header.Length is 0 or > 3 || header[0] is not ('|' or '>') || header[1..].Any(c => c is not ('+' or '-' or (>= '1' and <= '9')))) { return null; }
        // Its lines are indented as its header's digit says (a top-level key's), else as its first non-blank one is; a line indented
        // less (the next key, a comment) ends it.
        var kept = new List<string>();
        var indent = header.Skip(1).Where(char.IsAsciiDigit).Select(c => c - '0').FirstOrDefault();
        for (var i = at + 1; i < lines.Length; i++)
        {
            var line = lines[i].TrimEnd('\r');
            if (line.Trim().Length == 0) { kept.Add(""); continue; }
            var spaces = line.Length - line.TrimStart(' ').Length;
            if (indent == 0) { indent = spaces; }
            if (indent == 0 || spaces < indent) { break; }
            kept.Add(line[indent..]);
        }
        while (kept.Count > 0 && kept[^1].Trim().Length == 0) { kept.RemoveAt(kept.Count - 1); }
        if (header[0] == '|') { return string.Join('\n', kept); }
        var folded = new System.Text.StringBuilder();
        foreach (var l in kept)
        {
            if (l.Length == 0) { folded.Append('\n'); continue; }
            if (folded.Length > 0 && folded[^1] != '\n') { folded.Append(' '); }
            folded.Append(l);
        }
        return folded.ToString();
    }

    static string Scalar(string value)
    {
        value = value.Trim();
        if (value.Length >= 2 && value[0] == '\'' && value[^1] == '\'') { return value[1..^1].Replace("''", "'"); }
        if (value.Length >= 2 && value[0] == '"' && value[^1] == '"')
        {
            try { return System.Text.Json.JsonSerializer.Deserialize<string>(value) ?? ""; }
            // Half a surrogate pair throws InvalidOperationException: the text as written, as JSON
            // that isn't.
            catch (Exception e) when (e is System.Text.Json.JsonException or InvalidOperationException) { return value[1..^1]; }
        }
        // A plain scalar ends at a comment.
        var comment = value.IndexOf(" #", StringComparison.Ordinal);
        if (comment >= 0) { value = value[..comment].TrimEnd(); }
        return value is "~" or "null" ? "" : value;
    }
}
