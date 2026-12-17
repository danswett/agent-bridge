using System.Buffers.Binary;
using AgentBridge.Protocol;
using Xunit;

namespace AgentBridge.Host.Tests;

// The WIC codec on real images: a picture fits the side and the byte budget, and its stated size is the original's.
public sealed class WicThumbnailCodecTests : IDisposable
{
    readonly string root = Path.Combine(Path.GetTempPath(), "abw-" + Guid.NewGuid().ToString("N")[..8]);

    public WicThumbnailCodecTests() => Directory.CreateDirectory(root);

    public void Dispose() { try { Directory.Delete(root, recursive: true); } catch (IOException) { } }

    // A 24-bit bottom-up BMP: the one format simple enough to write here, and WIC reads it like any other.
    string Bmp(int width, int height, Func<int, int, byte> pixel)
    {
        var stride = (width * 3 + 3) & ~3;
        var size = 54 + stride * height;
        var bytes = new byte[size];
        bytes[0] = (byte)'B'; bytes[1] = (byte)'M';
        BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(2), size);
        BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(10), 54);
        BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(14), 40);
        BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(18), width);
        BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(22), height);
        bytes[26] = 1; bytes[28] = 24;
        for (var y = 0; y < height; y++)
        {
            for (var x = 0; x < width * 3; x++) { bytes[54 + y * stride + x] = pixel(x, y); }
        }
        var path = Path.Combine(root, Guid.NewGuid().ToString("N") + ".bmp");
        File.WriteAllBytes(path, bytes);
        return path;
    }

    static ThumbnailImage? Make(string path, long maxPixels = 64L * 1024 * 1024)
    {
        if (!OperatingSystem.IsWindows()) { return null; }
        using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        return new WicThumbnailCodec(maxPixels).Make(file, ThumbnailProtocol.MaxSide, ThumbnailProtocol.MaxBytes);
    }

    [Fact]
    public void A_flat_image_comes_back_as_a_small_png_with_its_original_size()
    {
        if (!OperatingSystem.IsWindows()) { return; }
        var thumb = Make(Bmp(1200, 600, (x, _) => (byte)(x % 3 * 80)))!;
        Assert.Equal((1200, 600, "image/png"), (thumb.Width, thumb.Height, thumb.Type));
        Assert.True(thumb.Bytes.Length <= ThumbnailProtocol.MaxBytes);
        // The PNG it made decodes again, at the scaled size.
        var png = Path.Combine(root, "thumb.png");
        File.WriteAllBytes(png, thumb.Bytes);
        Assert.Equal((240, 120), (Make(png)!.Width, Make(png)!.Height));
    }

    [Fact]
    public void Noise_too_big_for_a_png_falls_back_to_jpeg_within_the_budget()
    {
        if (!OperatingSystem.IsWindows()) { return; }
        var thumb = Make(Bmp(800, 800, (x, y) => (byte)((x * 7919 + y * 104729) ^ (x * y))))!;
        Assert.Equal((800, 800, "image/jpeg"), (thumb.Width, thumb.Height, thumb.Type));
        Assert.InRange(thumb.Bytes.Length, 1, ThumbnailProtocol.MaxBytes);
        Assert.Equal(new byte[] { 0xFF, 0xD8 }, thumb.Bytes[..2]);
    }

    [Fact]
    public async Task A_staged_png_comes_back_through_the_host_checks_after_its_header_is_read()
    {
        if (!OperatingSystem.IsWindows()) { return; }
        var staged = Path.Combine(root, $"{Guid.NewGuid():N}-shot.png");
        File.WriteAllBytes(staged, Make(Bmp(200, 100, (x, _) => (byte)x))!.Bytes);
        var reference = "@" + staged;
        var result = await new AttachmentThumbnails(root, new WicThumbnailCodec()).GetAsync(new ThumbnailRequest { Session = "s", Ref = reference },
            _ => Task.FromResult(new HistoryResult { Turns = [new HistoryTurn { Id = "t", At = DateTimeOffset.UnixEpoch, Prompt = new HistoryPrompt { Text = reference } }], Start = new HistoryStart() }));
        Assert.Equal((null, 200, 100, "image/png"), (result.Outcome, result.Width, result.Height, result.Type));
    }

    [Fact]
    public void An_image_past_the_pixel_limit_is_refused_before_decoding_and_junk_throws()
    {
        if (!OperatingSystem.IsWindows()) { return; }
        Assert.Null(Make(Bmp(300, 200, (_, _) => 0), maxPixels: 300 * 200 - 1));
        var junk = Path.Combine(root, "junk.png");
        File.WriteAllText(junk, "not an image at all");
        Assert.ThrowsAny<Exception>(() => Make(junk));
        Assert.Throws<ArgumentException>(() => OperatingSystem.IsWindows() ? new WicThumbnailCodec().Make(new MemoryStream([1, 2]), 240, 1024) : null);
    }
}
