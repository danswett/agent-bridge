using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using AgentBridge.Protocol;

namespace AgentBridge.App.Core;

public enum SentThumbnailState { Ready, NotFound, TooLarge, Busy, Failed }

// Bytes: a PNG or JPEG of at most ThumbnailProtocol.MaxBytes, when Ready.
public sealed record SentThumbnail(SentThumbnailState State, byte[]? Bytes = null, string? Type = null)
{
    // What a box without a picture says under the file's name.
    public string Note => State switch
    {
        SentThumbnailState.NotFound => "No longer on the host",
        SentThumbnailState.TooLarge => "Preview too large",
        _ => "Not available on this device",
    };
}

// A sent image's thumbnail from the host, for one neither on this device nor kept by it (session.attachment.thumbnail,
// docs/design/sent-image-thumbnails.md slice 3). One request per (host, ref) per run: shared while in flight and its
// outcome kept, failures included; a busy host may be asked once more, by a later call. At most PerHost at once per host.
public sealed class SentThumbnailFetcher
{
    public const int PerHost = 2;
    public static SentThumbnailFetcher Shared { get; } = new();

    readonly Lock gate = new();
    readonly Dictionary<(object Host, string Ref), Task<SentThumbnail>> asked = [];
    readonly HashSet<(object Host, string Ref)> retried = [];
    readonly Dictionary<object, SemaphoreSlim> slots = [];

    public Task<SentThumbnail> FetchAsync(object host, string reference, Func<CancellationToken, Task<ThumbnailResult?>> ask)
    {
        var key = (host, reference);
        lock (gate)
        {
            if (asked.TryGetValue(key, out var known)) { return known; }
            if (!slots.TryGetValue(host, out var slot)) { slots[host] = slot = new SemaphoreSlim(PerHost); }
            var task = Run(key, slot, ask);
            asked[key] = task;
            return task;
        }
    }

    async Task<SentThumbnail> Run((object Host, string Ref) key, SemaphoreSlim slot, Func<CancellationToken, Task<ThumbnailResult?>> ask)
    {
        // Never on the caller's turn (a bubble's Loaded), and never on the UI thread.
        await Task.CompletedTask.ConfigureAwait(ConfigureAwaitOptions.ForceYielding);
        await slot.WaitAsync().ConfigureAwait(false);
        SentThumbnail outcome;
        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
            outcome = Check(await ask(timeout.Token).ConfigureAwait(false));
        }
        catch (Exception e) when (e is not OutOfMemoryException) { outcome = new(SentThumbnailState.Failed); }
        finally { slot.Release(); }
        if (outcome.State == SentThumbnailState.Busy)
        {
            lock (gate) { if (retried.Add(key)) { asked.Remove(key); } }
        }
        return outcome;
    }

    // The host's answer, checked: an outcome it names, or an image of an allowed type and size whose bytes are what it says.
    public static SentThumbnail Check(ThumbnailResult? r)
    {
        switch (r?.Outcome)
        {
            case ThumbnailProtocol.NotFound: return new(SentThumbnailState.NotFound);
            case ThumbnailProtocol.TooLarge: return new(SentThumbnailState.TooLarge);
            case ThumbnailProtocol.Busy: return new(SentThumbnailState.Busy);
            case not null: return new(SentThumbnailState.Failed);
        }
        if (r is not { Type: "image/png" or "image/jpeg", Width: > 0, Height: > 0, Data: { } data } || data.Length > (ThumbnailProtocol.MaxBytes + 2) / 3 * 4)
        {
            return new(SentThumbnailState.Failed);
        }
        var bytes = new byte[ThumbnailProtocol.MaxBytes];
        if (!Convert.TryFromBase64String(data, bytes, out var count) || ExtensionOf(bytes.AsSpan(0, count)) != (r.Type == "image/png" ? ".png" : ".jpg"))
        {
            return new(SentThumbnailState.Failed);
        }
        return new(SentThumbnailState.Ready, bytes[..count], r.Type);
    }

    // The name a thumbnail is kept under: this device's own copy by its reference; one a host made by (host, reference),
    // so the same path on two hosts never shares a file.
    public static string CacheName(string reference, string? host = null) => Convert.ToHexStringLower(SHA256.HashData(
        Encoding.UTF8.GetBytes((host is null ? "" : $"host\n{host}\n") + reference.Replace('/', '\\').ToLowerInvariant()))) + ".png";

    // ".png" or ".jpg" by the bytes' signature; null for anything else.
    public static string? ExtensionOf(ReadOnlySpan<byte> head) =>
        head.StartsWith((ReadOnlySpan<byte>)[0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A]) ? ".png"
        : head.StartsWith((ReadOnlySpan<byte>)[0xFF, 0xD8, 0xFF]) ? ".jpg" : null;

    // Written beside the target and moved over it, so a reader never sees half a file; a failed write leaves no part behind.
    public static async Task WriteAtomicAsync(string path, byte[] bytes, Action<string, string>? move = null)
    {
        var part = Path.GetFullPath($"{path}.{Guid.NewGuid():N}.part");
        InFlight.TryAdd(part, 0);
        try
        {
            await File.WriteAllBytesAsync(part, bytes).ConfigureAwait(false);
            (move ?? ((from, to) => File.Move(from, to, overwrite: true)))(part, path);
        }
        catch
        {
            try { File.Delete(part); } catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
            throw;
        }
        finally { InFlight.TryRemove(part, out _); }
    }

    // Parts this process is writing and has not moved yet: never pruned, however old (a machine may sleep between).
    static readonly ConcurrentDictionary<string, byte> InFlight = new(StringComparer.OrdinalIgnoreCase);

    // A part no save here owns, younger than this, may be another app instance's in flight; older, a leftover.
    public static readonly TimeSpan PartGrace = TimeSpan.FromMinutes(10);

    // At most keep thumbnails, none older than keepFor; leftovers of an interrupted write go too, never a part still
    // in flight (#8393). How many went.
    public static int Prune(string folder, DateTime nowUtc, int keep, TimeSpan keepFor)
    {
        if (!Directory.Exists(folder)) { return 0; }
        var cutoff = nowUtc - keepFor;
        var files = new DirectoryInfo(folder).GetFiles("*.png*").OrderByDescending(f => f.LastWriteTimeUtc).ToList();
        var removed = 0;
        var kept = 0;
        foreach (var file in files)
        {
            if (file.Extension == ".png" ? kept++ < keep && file.LastWriteTimeUtc >= cutoff : InFlight.ContainsKey(file.FullName) || file.LastWriteTimeUtc >= nowUtc - PartGrace) { continue; }
            try { file.Delete(); removed++; } catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        }
        return removed;
    }
}
