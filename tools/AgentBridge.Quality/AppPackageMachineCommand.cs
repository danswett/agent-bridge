using System.Buffers.Binary;
using System.IO.Compression;

namespace AgentBridge.Quality;

static class AppPackageMachineCommand
{
    internal const string Usage = """
          app-package-machine (--pe FILE | --package FILE)
              Reads only PE/COFF architecture metadata; packages use exactly
              lib/app/AgentBridge.exe. Does not load, execute, extract or verify signatures.
              Exit 0: machine queried; 1: missing entry/non-PE; 2: arguments/input error.
        """;
    const string AppEntry = "lib/app/AgentBridge.exe";
    const string NotPe = "not a PE image";

    [QualityCommand("app-package-machine", Usage)]
    internal static int Run(IReadOnlyList<string> args, TextWriter output)
    {
        if (args.Count == 1 && args[0] is "--help" or "-h")
        {
            output.WriteLine(Usage);
            return 0;
        }
        if (args.Count != 2 || args[0] is not ("--pe" or "--package") ||
            string.IsNullOrWhiteSpace(args[1]) || args[1].StartsWith("--", StringComparison.Ordinal))
        {
            output.WriteLine("app-package-machine: expected exactly one --pe FILE or --package FILE.");
            return 2;
        }
        try
        {
            using var file = File.OpenRead(args[1]);
            string machine;
            if (args[0] == "--package")
            {
                using var zip = new ZipArchive(file, ZipArchiveMode.Read);
                var entries = zip.Entries.Where(entry => entry.FullName == AppEntry).Take(2).ToArray();
                if (entries.Length != 1)
                {
                    output.WriteLine(entries.Length == 0 ? $"no {AppEntry}" : $"duplicate {AppEntry}");
                    return 1;
                }
                using var entryStream = entries[0].Open();
                machine = PeMachine(entryStream, entries[0].Length);
            }
            else machine = PeMachine(file, file.Length);
            output.WriteLine(machine);
            return machine == NotPe ? 1 : 0;
        }
        catch (Exception e) when (e is IOException or InvalidDataException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            output.WriteLine("app-package-machine: input cannot be read or is not a valid archive.");
            return 2;
        }
    }

    static string PeMachine(Stream stream, long length)
    {
        if (length < 64) return NotPe;
        Span<byte> dos = stackalloc byte[64];
        stream.ReadExactly(dos);
        if (dos[0] != 0x4D || dos[1] != 0x5A) return NotPe;
        var offset = BinaryPrimitives.ReadInt32LittleEndian(dos[0x3C..]);
        if (offset < 0 || offset > length - 6) return NotPe;
        Span<byte> coff = stackalloc byte[6];
        if (stream.CanSeek)
        {
            stream.Position = offset;
            stream.ReadExactly(coff);
        }
        else
        {
            // Zip entry streams cannot seek; retain overlapping DOS bytes and skip without extraction.
            var buffered = offset < dos.Length ? Math.Min(coff.Length, dos.Length - offset) : 0;
            if (buffered > 0) dos.Slice(offset, buffered).CopyTo(coff);
            Span<byte> skip = stackalloc byte[4096];
            for (var remaining = offset - dos.Length; remaining > 0;)
            {
                var count = Math.Min(remaining, skip.Length);
                stream.ReadExactly(skip[..count]);
                remaining -= count;
            }
            stream.ReadExactly(coff[buffered..]);
        }
        if (BinaryPrimitives.ReadUInt32LittleEndian(coff) != 0x00004550) return NotPe;
        return BinaryPrimitives.ReadUInt16LittleEndian(coff[4..]) switch
        {
            0x8664 => "x64",
            0xAA64 => "arm64",
            0x014C => "x86",
            var machine => $"machine 0x{machine:X4}"
        };
    }
}
