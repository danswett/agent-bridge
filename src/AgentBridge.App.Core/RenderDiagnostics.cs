namespace AgentBridge.App.Core;

/// <summary>
/// What the conversation could not draw, written down so a real failure can be told apart from the others (#2738, Slice 1).
/// Each line holds counts, ids and an exception's type and HRESULT only: never a reply's words, which may be private.
/// A failure is written once (per session, stage, type and HRESULT); a newest reply that is not drawn is written once until it draws.
/// </summary>
public sealed class RenderDiagnostics
{
    readonly HashSet<string> failures = [];
    readonly HashSet<string> missing = [];

    /// <summary>The line for a draw that threw at <paramref name="stage"/>, or null when this failure has been written already.</summary>
    public string? Failure(string? session, string stage, IReadOnlyList<string> replies, int blocks, Exception e)
    {
        var type = e.GetType().FullName ?? e.GetType().Name;
        if (!failures.Add($"{session}\n{stage}\n{type}\n{e.HResult}")) { return null; }
        var lines = replies.SelectMany(r => r.Split('\n')).ToArray();
        var tables = lines.Count(l => l.TrimStart().StartsWith('|') && l.Contains("---", StringComparison.Ordinal));
        var fences = (lines.Count(l => l.TrimStart().StartsWith("```", StringComparison.Ordinal)) + 1) / 2;
        return $"render-failure session={session} stage={stage} replies={replies.Count} chars={replies.Sum(r => r.Length)} tables={tables} fences={fences} "
            + $"longest-line={(lines.Length == 0 ? 0 : lines.Max(l => l.TrimEnd('\r').Length))} blocks={blocks} exception={type} hresult=0x{e.HResult:X8}";
    }

    /// <summary>
    /// The line for a newest reply with words that read to no blocks (<paramref name="newestBlocks"/>), or whose blocks did not all reach the list
    /// (<paramref name="drawn"/> short of <paramref name="read"/>); null when it is drawn, or when this miss has been written already.
    /// </summary>
    public string? NewestMissing(string? session, IReadOnlyList<string> replies, int newestBlocks, int read, int drawn)
    {
        var key = session ?? "";
        if (replies.Count == 0 || string.IsNullOrWhiteSpace(replies[^1]) || (newestBlocks > 0 && drawn >= read))
        {
            missing.Remove(key);
            return null;
        }
        return missing.Add(key)
            ? $"render-missing-newest session={session} replies={replies.Count} newest-chars={replies[^1].Length} newest-blocks={newestBlocks} read={read} drawn={drawn}"
            : null;
    }
}
