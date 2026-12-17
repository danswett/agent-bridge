using AgentBridge.Host.Delivery.Staging;
using AgentBridge.Protocol;

namespace AgentBridge.Host;

// Makes a thumbnail. Make: the image scaled to at most maxSide pixels on its longer side and
// re-encoded without its metadata, as PNG, then as JPEG at quality 80 and then 60, the first that
// fits maxBytes; null when none does. It throws when it cannot decode the stream.
public interface IThumbnailCodec
{
    ThumbnailImage? Make(Stream image, int maxSide, int maxBytes);
}

// Width and Height are the original image's.
public sealed record ThumbnailImage(int Width, int Height, string Type, byte[] Bytes);

// session.attachment.thumbnail: a staged image a prompt of the session names, read back as a small
// re-encoded copy. Every failed check is not-found, with no reason, so a reply never says which
// check failed; too-large comes only after all of them pass. Reading never touches the file's
// time, so the store's 24 h sweep is unchanged.
public sealed class AttachmentThumbnails(string stagingRoot, IThumbnailCodec codec, Action<string>? log = null)
{
    public const int Cached = 64;
    public const int Decodes = 4;
    static readonly ThumbnailResult NotFound = new() { Outcome = ThumbnailProtocol.NotFound };
    static readonly ThumbnailResult TooLarge = new() { Outcome = ThumbnailProtocol.TooLarge };
    static readonly ThumbnailResult Busy = new() { Outcome = ThumbnailProtocol.Busy };
    static readonly StringComparison PathCase = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;

    readonly SemaphoreSlim decodes = new(Decodes, Decodes);
    readonly Lock gate = new();
    readonly LinkedList<(string Key, ThumbnailResult Result)> order = new();
    readonly Dictionary<string, LinkedListNode<(string Key, ThumbnailResult Result)>> cache = new(StringComparer.Ordinal);

    // page(before): a page of the session's history, as session.history serves it.
    public async Task<ThumbnailResult> GetAsync(ThumbnailRequest request, Func<string?, Task<HistoryResult>> page, CancellationToken ct = default)
    {
        if (Confined(request.Ref) is not { } file) { return NotFound; }
        if (!await NamedAsync(request.Ref, page)) { return NotFound; }
        string key;
        try
        {
            var folder = new DirectoryInfo(Path.GetDirectoryName(file)!);
            var info = new FileInfo(file);
            if (!folder.Exists || folder.Attributes.HasFlag(FileAttributes.ReparsePoint)
                || !info.Exists || info.Attributes.HasFlag(FileAttributes.ReparsePoint) || info.Length > ThumbnailProtocol.MaxSourceBytes) { return NotFound; }
            key = $"{file}|{info.Length}|{info.LastWriteTimeUtc.Ticks}";
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return NotFound; }
        lock (gate)
        {
            if (cache.TryGetValue(key, out var hit)) { order.Remove(hit); order.AddFirst(hit); return hit.Value.Result; }
        }
        if (!decodes.Wait(0)) { return Busy; }
        try
        {
            var result = await Task.Run(() => Make(file), ct);
            if (result.Outcome is null or ThumbnailProtocol.TooLarge) { Remember(key, result); }
            return result;
        }
        finally { decodes.Release(); }
    }

    // The staged file a ref names, or null unless it is directly in the staging folder, under a
    // name the store gives, as an image by its extension. The path must already be in its full,
    // normal form: one GetFullPath would change (dots, doubled separators, \\?\) is refused.
    internal string? Confined(string reference)
    {
        if (!reference.StartsWith('@')) { return null; }
        var path = reference[1..];
        try
        {
            if (!Path.IsPathFullyQualified(path) || !string.Equals(Path.GetFullPath(path), path, StringComparison.Ordinal)) { return null; }
            var root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(stagingRoot));
            if (!string.Equals(Path.GetDirectoryName(path), root, PathCase)) { return null; }
        }
        catch (Exception e) when (e is ArgumentException or NotSupportedException or PathTooLongException) { return null; }
        var name = Path.GetFileName(path);
        return AttachmentFiles.IsStaged(name) && AttachmentFiles.MimeType(name).StartsWith("image/", StringComparison.Ordinal) ? path : null;
    }

    // Whether a prompt of the session, among the newest turns the host serves, names the ref.
    static async Task<bool> NamedAsync(string reference, Func<string?, Task<HistoryResult>> page)
    {
        string? before = null;
        for (var pages = 0; pages <= HistoryLimits.Kept / HistoryLimits.MaxTurns; pages++)
        {
            var result = await page(before);
            foreach (var turn in result.Turns ?? [])
            {
                if (turn.Prompt?.Text is { } text && Mentions(text, reference)) { return true; }
            }
            if (result.Before is not { } next) { return false; }
            before = next;
        }
        return false;
    }

    // The ref as a whole word: staged names have no spaces, so a prompt separates them by whitespace.
    internal static bool Mentions(string text, string reference)
    {
        for (var at = text.IndexOf(reference, StringComparison.Ordinal); at >= 0; at = text.IndexOf(reference, at + 1, StringComparison.Ordinal))
        {
            var end = at + reference.Length;
            if ((at == 0 || char.IsWhiteSpace(text[at - 1])) && (end == text.Length || char.IsWhiteSpace(text[end]))) { return true; }
        }
        return false;
    }

    ThumbnailResult Make(string file)
    {
        try
        {
            using var stream = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete, 64 * 1024, FileOptions.SequentialScan);
            var head = new byte[64];
            var n = stream.ReadAtLeast(head, head.Length, throwOnEndOfStream: false);
            // Its bytes must be the image its extension says.
            if (AttachmentFiles.Detect(head.AsSpan(0, n)) is not { } format || !format.Kind.EndsWith(" image", StringComparison.Ordinal)
                || !format.Extensions.Contains(Path.GetExtension(file).ToLowerInvariant())) { return NotFound; }
            stream.Position = 0;
            if (codec.Make(stream, ThumbnailProtocol.MaxSide, ThumbnailProtocol.MaxBytes) is not { } image
                || image.Bytes.Length > ThumbnailProtocol.MaxBytes) { return TooLarge; }
            if (image.Type is not ("image/png" or "image/jpeg") || image.Width < 1 || image.Height < 1) { return NotFound; }
            return new ThumbnailResult { Width = image.Width, Height = image.Height, Type = image.Type, Data = Convert.ToBase64String(image.Bytes) };
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            log?.Invoke($"thumbnail not made: {e.GetType().Name}");
            return NotFound;
        }
    }

    void Remember(string key, ThumbnailResult result)
    {
        lock (gate)
        {
            if (cache.ContainsKey(key)) { return; }
            cache[key] = order.AddFirst((key, result));
            while (cache.Count > Cached) { cache.Remove(order.Last!.Value.Key); order.RemoveLast(); }
        }
    }
}
