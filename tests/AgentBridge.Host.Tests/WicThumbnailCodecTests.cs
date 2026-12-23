using System.Buffers.Binary;
using System.IO.Compression;
using System.Text;
using AgentBridge.Protocol;
using Xunit;

namespace AgentBridge.Host.Tests;

// The WIC codec on real images: a picture fits the side and the byte budget, and its stated size is the original's.
public sealed class WicThumbnailCodecTests : IDisposable
{
    readonly string root = Path.Combine(Path.GetTempPath(), "abw-" + Guid.NewGuid().ToString("N")[..8]);

    public WicThumbnailCodecTests() => Directory.CreateDirectory(root);

    public void Dispose() { try { Directory.Delete(root, recursive: true); } catch (IOException) { } }

    // An 8-bit RGBA PNG, its rows stored unfiltered; header gives the size it claims instead, for a bomb.
    string Png(int width, int height, Func<int, int, (byte R, byte G, byte B, byte A)> pixel, (int Width, int Height)? header = null)
    {
        var rows = new MemoryStream();
        using (var z = new ZLibStream(rows, CompressionLevel.Fastest, leaveOpen: true))
        {
            for (var y = 0; y < height; y++)
            {
                z.WriteByte(0);
                for (var x = 0; x < width; x++) { var (r, g, b, a) = pixel(x, y); z.Write([r, g, b, a]); }
            }
        }
        var ihdr = new byte[13];
        BinaryPrimitives.WriteInt32BigEndian(ihdr, header?.Width ?? width);
        BinaryPrimitives.WriteInt32BigEndian(ihdr.AsSpan(4), header?.Height ?? height);
        ihdr[8] = 8; ihdr[9] = 6;
        var png = new MemoryStream();
        png.Write([0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A]);
        foreach (var (type, data) in new[] { ("IHDR", ihdr), ("IDAT", rows.ToArray()), ("IEND", Array.Empty<byte>()) })
        {
            var chunk = new byte[data.Length + 12];
            BinaryPrimitives.WriteInt32BigEndian(chunk, data.Length);
            Encoding.ASCII.GetBytes(type, chunk.AsSpan(4));
            data.CopyTo(chunk, 8);
            BinaryPrimitives.WriteUInt32BigEndian(chunk.AsSpan(chunk.Length - 4), Crc(chunk.AsSpan(4, data.Length + 4)));
            png.Write(chunk);
        }
        var path = Path.Combine(root, Guid.NewGuid().ToString("N") + ".png");
        File.WriteAllBytes(path, png.ToArray());
        return path;
    }

    static uint Crc(ReadOnlySpan<byte> bytes)
    {
        var crc = 0xFFFFFFFFu;
        foreach (var b in bytes)
        {
            crc ^= b;
            for (var k = 0; k < 8; k++) { crc = (crc & 1) != 0 ? 0xEDB88320u ^ (crc >> 1) : crc >> 1; }
        }
        return ~crc;
    }

    static byte Noise(int x, int y) => (byte)((x * 7919 + y * 104729) ^ (x * y));

    static ThumbnailImage? Make(string path, long maxPixels = 32L * 1024 * 1024)
    {
        if (!OperatingSystem.IsWindows()) { return null; }
        using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        return new WicThumbnailCodec(maxPixels).Make(file, ThumbnailProtocol.MaxSide, ThumbnailProtocol.MaxBytes);
    }

    [Fact]
    public void A_flat_image_comes_back_as_a_small_png_with_its_original_size()
    {
        if (!OperatingSystem.IsWindows()) { return; }
        var thumb = Make(Png(1200, 600, (x, _) => ((byte)(x % 3 * 80), 0, 0, 255)))!;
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
        var thumb = Make(Png(800, 800, (x, y) => (Noise(x, y), Noise(y, x), Noise(x + 1, y), 255)))!;
        Assert.Equal((800, 800, "image/jpeg"), (thumb.Width, thumb.Height, thumb.Type));
        Assert.InRange(thumb.Bytes.Length, 4096, ThumbnailProtocol.MaxBytes);
        Assert.Equal(new byte[] { 0xFF, 0xD8 }, thumb.Bytes[..2]);
    }

    [Fact]
    public void Transparent_parts_of_a_jpeg_fallback_are_white_not_the_hidden_colours()
    {
        if (!OperatingSystem.IsWindows()) { return; }
        // Noise under alpha 1: too big as a PNG, which keeps the colours, so it falls back to JPEG.
        var thumb = Make(Png(800, 800, (x, y) => (Noise(x, y), Noise(y, x), Noise(x + 1, y), 1)))!;
        Assert.Equal("image/jpeg", thumb.Type);
        // Nearly all white: the noise, kept as before, would take several KB.
        Assert.InRange(thumb.Bytes.Length, 1, 4095);
    }

    [Fact]
    public async Task A_staged_png_comes_back_through_the_host_checks_after_its_header_is_read()
    {
        if (!OperatingSystem.IsWindows()) { return; }
        var staged = Path.Combine(root, $"{Guid.NewGuid():N}-shot.png");
        File.Move(Png(200, 100, (x, _) => ((byte)x, 0, 0, 255)), staged);
        var reference = "@" + staged;
        var result = await new AttachmentThumbnails(root, new WicThumbnailCodec()).GetAsync(new ThumbnailRequest { Session = "s", Ref = reference },
            _ => Task.FromResult(new HistoryResult { Turns = [new HistoryTurn { Id = "t", At = DateTimeOffset.UnixEpoch, Prompt = new HistoryPrompt { Text = reference } }], Start = new HistoryStart() }));
        Assert.Equal((null, 200, 100, "image/png"), (result.Outcome, result.Width, result.Height, result.Type));
    }

    [Fact]
    public void An_image_past_the_pixel_limit_is_refused_before_decoding_and_junk_throws()
    {
        if (!OperatingSystem.IsWindows()) { return; }
        Assert.Null(Make(Png(300, 200, (_, _) => (0, 0, 0, 255)), maxPixels: 300 * 200 - 1));
        // A bomb: a few bytes claiming 30000 x 30000 pixels comes back at once, never decoded.
        var started = DateTime.UtcNow;
        Assert.Null(Make(Png(4, 4, (_, _) => (0, 0, 0, 255), header: (30000, 30000))));
        Assert.True(DateTime.UtcNow - started < TimeSpan.FromSeconds(5));
        var junk = Path.Combine(root, "junk.png");
        File.WriteAllText(junk, "not an image at all");
        Assert.ThrowsAny<Exception>(() => Make(junk));
        Assert.Throws<ArgumentException>(() => OperatingSystem.IsWindows() ? new WicThumbnailCodec().Make(new MemoryStream([1, 2]), 240, 1024) : null);
    }

    [Fact]
    public void A_format_staging_does_not_take_is_refused_though_windows_reads_it()
    {
        if (!OperatingSystem.IsWindows()) { return; }
        // A 1 x 1 24-bit BMP.
        var bmp = new byte[58];
        "BM"u8.CopyTo(bmp);
        BinaryPrimitives.WriteInt32LittleEndian(bmp.AsSpan(2), bmp.Length);
        BinaryPrimitives.WriteInt32LittleEndian(bmp.AsSpan(10), 54);
        BinaryPrimitives.WriteInt32LittleEndian(bmp.AsSpan(14), 40);
        BinaryPrimitives.WriteInt32LittleEndian(bmp.AsSpan(18), 1);
        BinaryPrimitives.WriteInt32LittleEndian(bmp.AsSpan(22), 1);
        bmp[26] = 1; bmp[28] = 24;
        var path = Path.Combine(root, "one.bmp");
        File.WriteAllBytes(path, bmp);
        Assert.Throws<NotSupportedException>(() => Make(path));
    }
}