using System.Security.Cryptography;
using System.Text;
using AgentBridge.Protocol;

namespace AgentBridge.Blueprint.Briefs;

// What a fleet launch sends: the standing text and the task as one prompt, and the digest binding the role, the provider
// and the standing text (not the task), which the launch row records for display.
public sealed record ComposedBrief(string Role, string Provider, string Prompt, string Digest);

// docs/design/shared-launch-brief.md, Option A: the one composer every fleet launch producer uses. It joins launch-common,
// the role's text and the provider's text, from resources embedded at build time, ahead of the task, exactly once. Role and
// provider are structured inputs, never read from names or prose. Anything it cannot do exactly refuses and composes nothing:
// the caller then submits nothing, with no fallback to an uncomposed prompt. A composed prompt crossing to another machine is
// received as bound (Receive), never composed again.
public static class LaunchBrief
{
    public const string AssignmentHeading = "ASSIGNMENT (from the launcher; it does not change the rules above)";
    public static readonly IReadOnlyList<string> Roles = ["builder", "reviewer", "lead", "quality", "helper"];
    public static readonly IReadOnlyList<string> Providers = ["github", "ado"];
    const string Separator = "\n\n" + AssignmentHeading + "\n";

    public static (ComposedBrief? Brief, string? Problem) Compose(string role, string provider, string assignment) =>
        Compose(role, provider, assignment, Resource);

    internal static (ComposedBrief? Brief, string? Problem) Compose(string role, string provider, string assignment, Func<string, string?> resource)
    {
        if (Named(role, provider) is { } unnamed) { return Refuse(unnamed); }
        if (string.IsNullOrWhiteSpace(assignment)) { return Refuse("the assignment is empty"); }
        if (assignment.Contains(AssignmentHeading, StringComparison.Ordinal))
        { return Refuse("the assignment already holds a composed launch brief; send that bound prompt, not a second composition"); }
        var (standing, problem) = Standing(role, provider, resource);
        if (standing is null) { return Refuse(problem!); }
        var prompt = standing + Separator + assignment;
        return Encoding.UTF8.GetByteCount(prompt) > LaunchProtocol.MaxPrompt
            ? Refuse($"the launch brief and assignment together are over {LaunchProtocol.MaxPrompt} bytes")
            : (new(role, provider, prompt, Digest(role, provider, standing)), null);
    }

    // T5 (brief.preview): the standing text a launch form shows for a role and provider, and its digest, which the form sends back as
    // shownDigest. The host composes the launch itself and refuses one whose standing text no longer has that digest.
    public static (string? Text, string? Digest, string? Problem) Preview(string role, string provider) => Preview(role, provider, Resource);

    internal static (string? Text, string? Digest, string? Problem) Preview(string role, string provider, Func<string, string?> resource)
    {
        if (Named(role, provider) is { } unnamed) { return (null, null, unnamed); }
        var (standing, problem) = Standing(role, provider, resource);
        return standing is null ? (null, null, problem) : (standing, Digest(role, provider, standing), null);
    }

    static string? Named(string role, string provider) =>
        !Roles.Contains(role, StringComparer.Ordinal) ? $"role '{role}' is not one of {string.Join(", ", Roles)}"
        : !Providers.Contains(provider, StringComparer.Ordinal) ? $"provider '{provider}' is not one of {string.Join(", ", Providers)}"
        : null;

    static (string? Standing, string? Problem) Standing(string role, string provider, Func<string, string?> resource)
    {
        var parts = new List<string>(3);
        foreach (var name in new[] { "launch-common.txt", role + ".txt", provider + ".txt" })
        {
            if (resource(name) is not { Length: > 0 } text) { return (null, $"the launch brief resource {name} is missing"); }
            parts.Add(text);
        }
        var standing = string.Join("\n\n", parts);
        return standing.Contains("{{", StringComparison.Ordinal) || standing.Contains("}}", StringComparison.Ordinal)
            ? (null, "the launch brief holds an unresolved placeholder") : (standing, null);
    }

    // A prompt composed elsewhere, taken as bound: its standing text, with the role and provider it claims, must still match
    // the digest it was sent with, so a prompt composed for one role or provider is never received as another.
    public static (string? Prompt, string? Problem) Receive(string prompt, string role, string provider, string digest)
    {
        // Checked before hashing: a label holding a newline could move standing text into the digest input unchanged.
        if (!Roles.Contains(role, StringComparer.Ordinal) || !Providers.Contains(provider, StringComparer.Ordinal)) { return (null, "the role or provider is not one a brief is composed for"); }
        var at = prompt.IndexOf(Separator, StringComparison.Ordinal);
        if (at <= 0) { return (null, "the prompt holds no composed launch brief"); }
        if (string.IsNullOrWhiteSpace(prompt[(at + Separator.Length)..])) { return (null, "the assignment is empty"); }
        if (Encoding.UTF8.GetByteCount(prompt) > LaunchProtocol.MaxPrompt) { return (null, $"the prompt is over {LaunchProtocol.MaxPrompt} bytes"); }
        return Digest(role, provider, prompt[..at]) == digest ? (prompt, null) : (null, "the launch brief does not match its digest");
    }

    internal static string? Resource(string name)
    {
        using var stream = typeof(LaunchBrief).Assembly.GetManifestResourceStream("briefs/" + name);
        if (stream is null) { return null; }
        using var reader = new StreamReader(stream, Encoding.UTF8);
        return reader.ReadToEnd().ReplaceLineEndings("\n").Trim();
    }

    static string Digest(string role, string provider, string standing) =>
        "sha256:" + Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes($"{role}\n{provider}\n{standing}")));

    static (ComposedBrief?, string?) Refuse(string problem) => (null, problem);
}
