using System.Buffers.Binary;
using System.IO.Compression;

namespace AgentBridge.Quality.Tests;

public sealed class AppPackageMachineCommandTests : IDisposable
{
    readonly string directory = Path.Combine(Path.GetTempPath(), "app-machine-" + Guid.NewGuid().ToString("N"));
    int sequence;

    public AppPackageMachineCommandTests() => Directory.CreateDirectory(directory);

    string Write(byte[] bytes)
    {
        var path = Path.Combine(directory, $"input,{++sequence}");
        File.WriteAllBytes(path, bytes);
        return path;
    }

    static byte[] Pe(ushort machine = 0x8664, int offset = 128)
    {
        var bytes = new byte[Math.Max(64, offset + 6)];
        bytes[0] = 0x4D;
        bytes[1] = 0x5A;
        BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(0x3C), offset);
        BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(offset), 0x00004550);
        BinaryPrimitives.WriteUInt16LittleEndian(bytes.AsSpan(offset + 4), machine);
        return bytes;
    }

    string Package(params (string Name, byte[] Bytes)[] entries)
    {
        var path = Write([]);
        using var file = File.OpenWrite(path);
        using var zip = new ZipArchive(file, ZipArchiveMode.Create);
        foreach (var (name, bytes) in entries)
        {
            using var stream = zip.CreateEntry(name).Open();
            stream.Write(bytes);
        }
        return path;
    }

    static (int Code, string Text) Run(params string[] args)
    {
        using var output = new StringWriter();
        var code = Program.Run(["app-package-machine", .. args], output);
        return (code, output.ToString().Trim());
    }

    [Theory]
    [InlineData(0x8664, "x64")]
    [InlineData(0xAA64, "arm64")]
    [InlineData(0x014C, "x86")]
    [InlineData(0xABCD, "machine 0xABCD")]
    public void Machines_are_queried_from_synthetic_executables_and_the_exact_app_entry(int machine, string expected)
    {
        var bytes = Pe((ushort)machine);
        Assert.Equal((0, expected), Run("--pe", Write(bytes)));
        Assert.Equal((0, expected), Run("--package", Package(
            ("lib/app/agent-bridge-host.dll", Pe(0x014C)), ("lib/app/AgentBridge.exe", bytes))));
    }

    [Theory]
    [InlineData("short")]
    [InlineData("mz")]
    [InlineData("pe")]
    [InlineData("negative")]
    [InlineData("overflow")]
    [InlineData("past-end")]
    [InlineData("truncated")]
    public void Invalid_signatures_offsets_and_truncated_headers_are_not_architectures(string fault)
    {
        var bytes = Pe();
        switch (fault)
        {
            case "short": bytes = new byte[63]; break;
            case "mz": bytes[0] = 0; break;
            case "pe": bytes[130] = 1; break;
            case "negative": BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(0x3C), -1); break;
            case "overflow": BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(0x3C), int.MaxValue); break;
            case "past-end": BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(0x3C), bytes.Length); break;
            case "truncated": bytes = bytes[..^1]; break;
        }
        Assert.Equal((1, "not a PE image"), Run("--pe", Write(bytes)));
        Assert.Equal((1, "not a PE image"), Run("--package", Package(("lib/app/AgentBridge.exe", bytes))));
    }

    [Theory]
    [InlineData(4)]
    [InlineData(52)]
    [InlineData(64)]
    [InlineData(65)]
    [InlineData(8192)]
    public void Seekable_files_and_compressed_entry_streams_agree_at_header_boundaries(int offset)
    {
        var bytes = Pe(offset: offset);
        Assert.Equal((0, "x64"), Run("--pe", Write(bytes)));
        Assert.Equal((0, "x64"), Run("--package", Package(("lib/app/AgentBridge.exe", bytes))));
    }

    [Theory]
    [InlineData("lib/app/agent-bridge-host.dll")]
    [InlineData("lib/app/agentbridge.exe")]
    [InlineData("AgentBridge.exe")]
    [InlineData("lib\\app\\AgentBridge.exe")]
    public void Near_matches_and_host_libraries_do_not_replace_the_app_entry(string entry)
    {
        Assert.Equal((1, "no lib/app/AgentBridge.exe"), Run("--package", Package((entry, Pe()))));
    }

    [Fact]
    public void Duplicate_app_entries_are_not_silently_selected()
    {
        Assert.Equal((1, "duplicate lib/app/AgentBridge.exe"), Run("--package", Package(
            ("lib/app/AgentBridge.exe", Pe()), ("lib/app/AgentBridge.exe", Pe(0xAA64)))));
    }

    [Fact]
    public void Malformed_archives_and_missing_directory_or_locked_inputs_fail_visibly()
    {
        var path = Write(Pe());
        Assert.Equal(2, Run("--package", path).Code);
        Assert.Equal(2, Run("--pe", Path.Combine(directory, "missing")).Code);
        Assert.Equal(2, Run("--pe", directory).Code);
        using var locked = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
        var result = Run("--pe", path);
        Assert.Equal(2, result.Code);
        Assert.Contains("input cannot be read", result.Text);
        Assert.DoesNotContain(path, result.Text);
    }

    [Theory]
    [InlineData()]
    [InlineData("--pe")]
    [InlineData("--pe", "")]
    [InlineData("--pe", "--package")]
    [InlineData("--dll", "file")]
    [InlineData("--pe", "one", "--pe", "two")]
    [InlineData("--pe", "one", "--package", "two")]
    public void The_dedicated_parser_rejects_missing_unknown_and_repeated_arguments(params string[] args)
    {
        var result = Run(args);
        Assert.Equal(2, result.Code);
        Assert.Contains("expected exactly one", result.Text);
    }

    [Fact]
    public void Standalone_and_global_help_expose_the_probe_without_catalog_or_app_dependencies()
    {
        Assert.Equal(0, Run("--help").Code);
        Assert.Equal(0, Run("-h").Code);
        Assert.Contains("lib/app/AgentBridge.exe", Run("--help").Text);
        using var output = new StringWriter();
        Assert.Equal(0, Program.Run(["--help"], output));
        Assert.Contains("app-package-machine", output.ToString());
    }

    public void Dispose() => Directory.Delete(directory, recursive: true);
}
