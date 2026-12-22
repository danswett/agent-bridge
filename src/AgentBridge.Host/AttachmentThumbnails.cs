using System.Runtime.InteropServices;
using AgentBridge.Host.Delivery.Staging;
using AgentBridge.Protocol;
using Microsoft.Win32.SafeHandles;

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
public sealed class AttachmentThumbnails(string stagingRoot, IThumbnailCodec codec, Action<string>? log = null, TimeSpan? timeout = null)
{
    public const int Cached = 64;
    public const int Decodes = 4;
    public static readonly TimeSpan Timeout = TimeSpan.FromSeconds(10);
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
        // A decode cannot be stopped, so its slot is freed only when it ends; one past the timeout answers
        // too-large and is remembered, so the same picture never takes another slot.
        var work = Task.Run(() => Make(file));
        _ = work.ContinueWith(_ => decodes.Release(), CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
        ThumbnailResult result;
        try { result = await work.WaitAsync(timeout ?? Timeout, ct); }
        catch (TimeoutException)
        {
            log?.Invoke("thumbnail not made in time");
            Remember(key, TooLarge);
            return TooLarge;
        }
        if (result.Outcome is null or ThumbnailProtocol.TooLarge) { Remember(key, result); }
        return result;
    }

    // The staged file a ref names, or null unless it is directly in the staging folder, under a
    // name the store gives, as an image by its extension. The folder may be named by its 8.3 short
    // name, as @ mentions carry a spaced one. The path must already be in its full,
    // normal form: one GetFullPath would change (dots, doubled separators, \\?\) is refused.
    internal string? Confined(string reference)
    {
        if (!reference.StartsWith('@')) { return null; }
        var path = reference[1..];
        try
        {
            if (!Path.IsPathFullyQualified(path)) { return null; }
            var root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(stagingRoot));
            var folder = Path.GetDirectoryName(path);
            if (string.Equals(folder, root, PathCase))
            {
                if (!string.Equals(Path.GetFullPath(path), path, StringComparison.Ordinal)) { return null; }
            }
            // GetFullPath expands a short name, so a short ref must be spelled exactly as the
            // short root plus the file name, and come out as the file in the root.
            else if (AgentBridge.Host.Delivery.Staging.AttachmentStore.ShortName(root) is not { } shortRoot
                || !string.Equals(folder, Path.TrimEndingDirectorySeparator(shortRoot), PathCase)
                || !string.Equals(path, Path.Combine(Path.TrimEndingDirectorySeparator(shortRoot), Path.GetFileName(path)), PathCase)
                || !string.Equals(Path.GetFullPath(path), Path.Combine(root, Path.GetFileName(path)), PathCase)) { return null; }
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
            using var stream = OpenStaged(file, stagingRoot);
            if (stream is null) { return NotFound; }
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

    // The file opened so the checks hold for what is read, not just for the path checked before:
    // on Windows a reparse point is opened, not followed, and the handle must be a plain file with
    // one link, within the size cap. The staging folder is held open (it cannot be renamed or swapped
    // for a junction meanwhile), must be no reparse point itself, and the file's final path must sit
    // directly in the folder's final path. Null when any of that fails.
    internal static FileStream? OpenStaged(string file, string root)
    {
        if (!OperatingSystem.IsWindows())
        {
            var plain = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete, 64 * 1024, FileOptions.SequentialScan);
            if (plain.Length <= ThumbnailProtocol.MaxSourceBytes && new FileInfo(file).LinkTarget is null) { return plain; }
            plain.Dispose();
            return null;
        }
        using var folder = CreateFile(root, ReadAttributes, (int)(FileShare.Read | FileShare.Write), IntPtr.Zero, OpenExisting, OpenReparsePoint | BackupSemantics, IntPtr.Zero);
        if (folder.IsInvalid || !GetFileInformationByHandle(folder, out var at)
            || (at.Attributes & (int)(FileAttributes.ReparsePoint | FileAttributes.Directory)) != (int)FileAttributes.Directory
            || FinalPath(folder) is not { } folderPath) { return null; }
        var handle = CreateFile(file, GenericRead, (int)(FileShare.Read | FileShare.Delete), IntPtr.Zero, OpenExisting, OpenReparsePoint | SequentialScan, IntPtr.Zero);
        if (handle.IsInvalid) { handle.Dispose(); throw new IOException("not opened", Marshal.GetHRForLastWin32Error()); }
        if (!GetFileInformationByHandle(handle, out var info) || (info.Attributes & (int)(FileAttributes.ReparsePoint | FileAttributes.Directory)) != 0
            || info.Links != 1 || ((long)info.SizeHigh << 32 | info.SizeLow) > ThumbnailProtocol.MaxSourceBytes
            || FinalPath(handle) is not { } filePath || !string.Equals(Path.GetDirectoryName(filePath), folderPath, StringComparison.OrdinalIgnoreCase))
        {
            handle.Dispose();
            return null;
        }
        return new FileStream(handle, FileAccess.Read, 64 * 1024);
    }

    // The path the handle really opened, as \\?\ form, without a trailing separator; null if unknown.
    static string? FinalPath(SafeFileHandle handle)
    {
        var buffer = new char[1024];
        var n = GetFinalPathNameByHandle(handle, buffer, buffer.Length, 0);
        return n is > 0 and < 1024 ? Path.TrimEndingDirectorySeparator(new string(buffer, 0, (int)n)) : null;
    }

    const uint GenericRead = 0x80000000, ReadAttributes = 0x80;
    const int OpenExisting = 3, OpenReparsePoint = 0x00200000, SequentialScan = 0x08000000, BackupSemantics = 0x02000000;

    [DllImport("kernel32", EntryPoint = "GetFinalPathNameByHandleW", CharSet = CharSet.Unicode, SetLastError = true)]
    static extern uint GetFinalPathNameByHandle(SafeFileHandle file, [Out] char[] path, int length, int flags);

    [DllImport("kernel32", EntryPoint = "CreateFileW", CharSet = CharSet.Unicode, SetLastError = true)]
    static extern SafeFileHandle CreateFile(string name, uint access, int share, IntPtr security, int disposition, int flags, IntPtr template);

    [DllImport("kernel32", SetLastError = true)]
    static extern bool GetFileInformationByHandle(SafeFileHandle file, out FileInformation info);

    [StructLayout(LayoutKind.Sequential, Pack = 4)]
    struct FileInformation
    {
        public int Attributes;
        public long Created, Accessed, Written;
        public uint Volume, SizeHigh, SizeLow, Links, IndexHigh, IndexLow;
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
