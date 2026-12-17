using System.Runtime.InteropServices;
using System.Runtime.InteropServices.WindowsRuntime;
using System.Security.Cryptography;
using System.Text;
using AgentBridge.App.Core;
using Windows.Graphics.Imaging;
using Windows.Storage.Streams;

namespace AgentBridge.App;

// Small copies of the images this device sent, kept so a sent bubble can show them when the file
// is on another machine (docs/design/sent-image-thumbnails.md, slice 1). Each is a PNG at most
// 240 px on its longer side, re-encoded so no metadata is kept, named by a hash of the reference
// the agent's prompt gives it. In the app's own data folder; never in a feedback bundle.
static class SentThumbnails
{
    const int Keep = 200;
    const int Side = 240;
    static readonly TimeSpan KeepFor = TimeSpan.FromDays(30);
    static int started;

    static string Folder => Path.Combine(Paths.AppData, "sent-thumbnails");

    public static void Start()
    {
        if (Interlocked.Exchange(ref started, 1) == 1) { return; }
        ReplyViewModel.ImagesSent += images => { if (images.Count > 0) { _ = Task.Run(() => SaveAsync(images)); } };
        _ = Task.Run(Prune);
    }

    static string For(string reference) =>
        Path.Combine(Folder, Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(reference.Replace('/', '\\').ToLowerInvariant()))) + ".png");

    // The kept copy for a reference the conversation shows, if there is one.
    public static string? Find(string reference)
    {
        try { var path = For(reference); return File.Exists(path) ? path : null; }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException) { return null; }
    }

    internal static async Task SaveAsync(IReadOnlyList<(string Ref, ReplyAttachment File)> images)
    {
        foreach (var (reference, file) in images)
        {
            try
            {
                Directory.CreateDirectory(Folder);
                using var input = new InMemoryRandomAccessStream();
                await input.WriteAsync(file.Bytes.AsBuffer());
                input.Seek(0);
                var decoder = await BitmapDecoder.CreateAsync(input);
                if (decoder.PixelWidth == 0 || decoder.PixelHeight == 0 || (ulong)decoder.PixelWidth * decoder.PixelHeight > 16_000_000) { continue; }
                var scale = Math.Min(1, (double)Side / Math.Max(decoder.PixelWidth, decoder.PixelHeight));
                var transform = new BitmapTransform
                {
                    ScaledWidth = (uint)Math.Max(1, Math.Round(decoder.PixelWidth * scale)),
                    ScaledHeight = (uint)Math.Max(1, Math.Round(decoder.PixelHeight * scale)),
                    InterpolationMode = BitmapInterpolationMode.Fant,
                };
                using var pixels = await decoder.GetSoftwareBitmapAsync(BitmapPixelFormat.Bgra8, BitmapAlphaMode.Premultiplied, transform,
                    ExifOrientationMode.IgnoreExifOrientation, ColorManagementMode.ColorManageToSRgb);
                using var output = new InMemoryRandomAccessStream();
                var encoder = await BitmapEncoder.CreateAsync(BitmapEncoder.PngEncoderId, output);
                encoder.SetSoftwareBitmap(pixels);
                await encoder.FlushAsync();
                var bytes = new byte[output.Size];
                output.Seek(0);
                await output.ReadAsync(bytes.AsBuffer(), (uint)bytes.Length, InputStreamOptions.None);
                await SentThumbnailFetcher.WriteAtomicAsync(For(reference), bytes);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or COMException or ArgumentException or NotSupportedException)
            {
                AppLog.Write($"sent image not kept: {e.GetType().Name}");
            }
        }
        Prune();
    }

    // A thumbnail the host made (slice 3), already checked, kept under the reference's key; its path, or null if not written.
    public static async Task<string?> SaveBytesAsync(string reference, byte[] bytes)
    {
        try
        {
            Directory.CreateDirectory(Folder);
            var path = For(reference);
            await SentThumbnailFetcher.WriteAtomicAsync(path, bytes);
            Prune();
            return path;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            AppLog.Write($"sent image from the host not kept: {e.GetType().Name}");
            return null;
        }
    }

    // At most Keep of them, none older than KeepFor; leftovers of an interrupted write go too.
    static void Prune()
    {
        try
        {
            if (!Directory.Exists(Folder)) { return; }
            var cutoff = DateTime.UtcNow - KeepFor;
            var files = new DirectoryInfo(Folder).GetFiles("*.png*").OrderByDescending(f => f.LastWriteTimeUtc).ToList();
            var removed = 0;
            for (var i = 0; i < files.Count; i++)
            {
                if (i < Keep && files[i].LastWriteTimeUtc >= cutoff && files[i].Extension == ".png") { continue; }
                try { files[i].Delete(); removed++; } catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
            }
            if (removed > 0) { AppLog.Write($"sent thumbnails removed: {removed}"); }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { AppLog.Write($"sent thumbnails not pruned: {e.GetType().Name}"); }
    }
}
