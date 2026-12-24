using System.Buffers.Binary;
using System.Globalization;
using System.IO.Compression;
using AgentBridge.App.Core;
using Xunit;

public sealed partial class SlotPreparationTests
{
    [Theory]
    [InlineData("CONIN$")]
    [InlineData("CONOUT$")]
    [InlineData("conin$.txt")]
    [InlineData("COM\u00b9")]
    [InlineData("lpt\u00b2.txt")]
    [InlineData("COM\u00b3.ext")]
    [InlineData("AGENTB~1.EXE")]
    [InlineData("ASSETS~12/resource.dat")]
    public void Console_devices_and_short_name_aliases_are_not_safe_payload_paths(string name)
    {
        MakePackage(extra: "lib/app/" + name);
        var failure = Assert.Throws<InvalidDataException>(ReadPayload);
        Assert.Contains("unsafe archive entry", failure.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("conin$")]
    [InlineData("conin$.txt")]
    public void Console_devices_are_refused_under_the_Turkish_culture(string name)
    {
        MakePackage(extra: "lib/app/" + name);
        var previous = CultureInfo.CurrentCulture;
        try
        {
            CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo("tr-TR");
            var failure = Assert.Throws<InvalidDataException>(ReadPayload);
            Assert.Contains("unsafe archive entry", failure.Message, StringComparison.Ordinal);
        }
        finally { CultureInfo.CurrentCulture = previous; }
    }

    [Theory]
    [InlineData("entries")]
    [InlineData("file-size")]
    [InlineData("expanded-size")]
    public void Archive_limits_are_enforced_before_creating_staging(string limit)
    {
        MakePackage();
        if (limit == "entries")
        {
            using var zip = ZipFile.Open(Package, ZipArchiveMode.Update);
            for (var i = 0; i < 10000; i++) zip.CreateEntry("ignored/" + i);
        }
        else
        {
            var bytes = File.ReadAllBytes(Package);
            var at = checked((int)BinaryPrimitives.ReadUInt32LittleEndian(bytes.AsSpan(bytes.Length - 6)));
            for (var i = 0; i < (limit == "file-size" ? 1 : 3); i++)
            {
                var size = limit == "file-size" ? 512u * 1024 * 1024 + 1 : 400u * 1024 * 1024;
                BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(at + 24), size);
                at += 46 + BinaryPrimitives.ReadUInt16LittleEndian(bytes.AsSpan(at + 28))
                    + BinaryPrimitives.ReadUInt16LittleEndian(bytes.AsSpan(at + 30))
                    + BinaryPrimitives.ReadUInt16LittleEndian(bytes.AsSpan(at + 32));
            }
            File.WriteAllBytes(Package, bytes);
        }
        var failure = Assert.Throws<InvalidDataException>(ReadPayload);
        Assert.Contains("Slot archive exceeds", failure.Message, StringComparison.Ordinal);
        Assert.False(Directory.Exists(Root));
    }

    void Preflight()
    {
        using var archive = File.OpenRead(Package);
        SlotPreparation.BoundArchive(archive);
        using var zip = new ZipArchive(archive, ZipArchiveMode.Read);
        SlotPreparation.Payload(zip, Version, static v => v);
    }

    [Theory, InlineData(3, false), InlineData(0, true), InlineData(1, false), InlineData(1, true), InlineData(2, false), InlineData(2, true)]
    public void Archive_preflight_accepts_bounded_zip32_and_zip64_but_counts_actual_headers(int oversized, bool zip64)
    {
        MakePackage();
        if (oversized == 1)
        {
            using var zip = ZipFile.Open(Package, ZipArchiveMode.Update);
            for (var i = 0; i < 10001; i++) { zip.CreateEntry($"padding/{i}"); }
        }
        using (var file = File.Open(Package, FileMode.Open, FileAccess.ReadWrite))
        {
            file.Position = file.Length - 22;
            var end = new byte[22]; file.ReadExactly(end); file.Position -= 22;
            var count = oversized switch { 1 or 3 => (ushort)1, 2 => (ushort)10001, _ => BinaryPrimitives.ReadUInt16LittleEndian(end.AsSpan(10)) };
            if (zip64)
            {
                var at = file.Position;
                using var writer = new BinaryWriter(file, System.Text.Encoding.UTF8, leaveOpen: true);
                writer.Write(0x06064b50u); writer.Write(44L); writer.Write(0x002D002Du); writer.Write(0L);
                writer.Write((long)count); writer.Write((long)count);
                writer.Write((long)BinaryPrimitives.ReadUInt32LittleEndian(end.AsSpan(12)));
                writer.Write((long)BinaryPrimitives.ReadUInt32LittleEndian(end.AsSpan(16)));
                writer.Write(0x07064b50u); writer.Write(0u); writer.Write(at); writer.Write(1u);
            }
            BinaryPrimitives.WriteUInt16LittleEndian(end.AsSpan(8), zip64 ? ushort.MaxValue : count);
            BinaryPrimitives.WriteUInt16LittleEndian(end.AsSpan(10), zip64 ? ushort.MaxValue : count);
            if (oversized == 3) { file.Position -= 4; file.Write("PK\u0001\u0002"u8); BinaryPrimitives.WriteUInt32LittleEndian(end.AsSpan(16), (uint)(file.Position - 4)); }
            file.Write(end);
        }
        if (oversized > 0) { var error = Assert.Throws<InvalidDataException>(Preflight); if (oversized != 3) { Assert.Contains("entry limit", error.Message); } }
        else Preflight();
    }

    [Fact]
    public void A_valid_archive_comment_can_end_with_footer_like_bytes()
    {
        MakePackage();
        using (var file = File.Open(Package, FileMode.Open, FileAccess.ReadWrite))
        {
            file.Position = file.Length - 2;
            file.Write([4, 0]);
            file.Write("PK\u0005\u0006"u8);
        }
        Preflight();
    }

    [Theory, InlineData(63, false), InlineData(65, true)]
    public void Actual_central_directory_bytes_are_bounded_even_when_the_footer_understates_them(int count, bool oversized)
    {
        MakePackage();
        using (var zip = ZipFile.Open(Package, ZipArchiveMode.Update))
            for (var i = 0; i < count; i++) zip.CreateEntry($"padding/{i}").Comment = new string('x', 65535);
        if (oversized)
        {
            using (var file = File.Open(Package, FileMode.Open, FileAccess.Write))
            {
                file.Position = file.Length - 10;
                file.Write([1, 0, 0, 0]);
            }
            Assert.Contains("directory byte limit", Assert.Throws<InvalidDataException>(Preflight).Message);
        }
        else Preflight();
    }
}
