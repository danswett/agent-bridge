using System.Text;
using System.Text.RegularExpressions;

namespace AgentBridge.App.Core;

/// <summary>One element of the UI as the snapshot sees it: its type name and its x:Name. No text, no content.</summary>
public sealed record UiElementInfo(string Type, string? Name);

/// <summary>
/// The elements holding a pointer capture, searched for in the window's and the open popups' visual trees, not only on the focused element and
/// the popup roots: a pane divider captures the pointer without taking focus. <see cref="StoppedAfter"/> is how many elements were searched when
/// the search stopped early, so a short answer says it may be incomplete instead of reading as "none".
/// </summary>
public sealed record CaptureHolders(IReadOnlyList<UiElementInfo> Found, int? StoppedAfter)
{
    // The search runs on the UI thread at every ping (every 3 s), so it is bounded by elements visited, not only by holders found.
    public const int MostVisited = 4096;
    const int MostFound = 64;

    public static readonly CaptureHolders None = new([], null);

    /// <summary>Walks the trees from <paramref name="roots"/> depth first; <paramref name="holder"/> names an element that holds the pointer, or is null.</summary>
    /// <remarks>Children are fetched one at a time, so a wide element costs no more than the budget: each fetch is a call into XAML.</remarks>
    public static CaptureHolders Find<T>(IEnumerable<T> roots, Func<T, IEnumerable<T>> children, Func<T, UiElementInfo?> holder,
        int mostVisited = MostVisited) where T : class
    {
        var found = new List<UiElementInfo>();
        var seen = new HashSet<T>(ReferenceEqualityComparer.Instance);
        var pending = new Stack<IEnumerator<T>>();
        pending.Push(roots.GetEnumerator());
        try
        {
            while (pending.TryPeek(out var level))
            {
                if (!level.MoveNext()) { pending.Pop().Dispose(); continue; }
                var element = level.Current;
                if (seen.Contains(element)) { continue; }
                if (seen.Count == mostVisited || found.Count == MostFound) { return new(found, seen.Count); }
                seen.Add(element);
                if (holder(element) is { } info) { found.Add(info); }
                pending.Push(children(element).GetEnumerator());
            }
            return new(found, null);
        }
        finally
        {
            while (pending.TryPop(out var level)) { level.Dispose(); }
        }
    }
}

/// <summary>
/// What the UI looked like at its last answered ping: open popup children, focus, and the elements holding pointer captures.
/// NAMES ONLY. A type must be a plain type name and a name a plain identifier, or it is not shown (a name someone typed into a field never is);
/// the list is cut so the line stays short.
/// </summary>
public static partial class UiStateSnapshot
{
    const int MostPopups = 8;
    const int LongestName = 40;

    [GeneratedRegex(@"\A[A-Za-z_][A-Za-z0-9_.`+]{0,79}\z")]
    private static partial Regex PlainType();

    [GeneratedRegex(@"\A[A-Za-z_][A-Za-z0-9_]*\z")]
    private static partial Regex PlainName();

    public static string Describe(IReadOnlyList<UiElementInfo> popups, UiElementInfo? focused, CaptureHolders captures)
    {
        var shown = popups.Take(MostPopups).Select(Label).ToList();
        if (popups.Count > MostPopups) { shown.Add($"+{popups.Count - MostPopups} more"); }
        var captured = captures.Found;
        var holders = captured.Take(MostPopups).Select(Label).ToList();
        if (captured.Count > MostPopups) { holders.Add($"+{captured.Count - MostPopups} more"); }
        var text = new StringBuilder()
            .Append("popups: ").Append(popups.Count == 0 ? "none" : $"{popups.Count} ({string.Join(", ", shown)})")
            .Append("; focus: ").Append(focused is null ? "none" : Label(focused))
            .Append("; pointer capture: ").Append(holders.Count == 0 ? "none" : string.Join(", ", holders));
        if (captures.StoppedAfter is { } searched) { text.Append($" (searched only the first {searched} elements)"); }
        return text.ToString();
    }

    static string Label(UiElementInfo element)
    {
        var type = PlainType().IsMatch(element.Type) ? element.Type : "Unknown";
        return element.Name is { } name && PlainName().IsMatch(name) ? $"{type} '{(name.Length > LongestName ? name[..LongestName] : name)}'" : type;
    }
}
