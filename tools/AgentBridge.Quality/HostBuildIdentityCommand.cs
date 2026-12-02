using System.IO.Compression;
using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;

namespace AgentBridge.Quality;

internal static class HostBuildIdentityCommand
{
    internal const string Usage = """
          host-build-identity --path FILE
              Prints release or dev from assembly metadata in a DLL or the exact
              lib/app/agent-bridge-host.dll entry of a nupkg. Never loads or executes
              the assembly; does not verify signing or publisher identity.
        """;

    [QualityCommand("host-build-identity", Usage, 12)]
    static int Dispatch(IReadOnlyList<string> args, TextWriter output) => Run([.. args], output);

    public static int Run(string[] args, TextWriter output)
    {
        if (args is ["--help"] or ["-h"])
        {
            output.WriteLine(Usage);
            return 0;
        }
        if (args is not ["--path", var path] || string.IsNullOrWhiteSpace(path) || path.StartsWith("--", StringComparison.Ordinal))
            return Error(output, "expected exactly --path FILE (or --help).");
        try
        {
            using var file = File.OpenRead(path);
            if (Path.GetExtension(path).Equals(".nupkg", StringComparison.OrdinalIgnoreCase))
            {
                using var archive = new ZipArchive(file, ZipArchiveMode.Read);
                var entry = archive.GetEntry("lib/app/agent-bridge-host.dll");
                if (entry is null)
                    return Error(output, "archive has no lib/app/agent-bridge-host.dll entry.");
                using var stream = entry.Open();
                using var memory = new MemoryStream();
                stream.CopyTo(memory);
                memory.Position = 0;
                output.WriteLine(ReadFlavor(memory));
            }
            else
                output.WriteLine(ReadFlavor(file));
            return 0;
        }
        catch (BadImageFormatException) { return Error(output, "invalid managed assembly metadata."); }
        catch (InvalidDataException) { return Error(output, "invalid archive."); }
        catch (IOException) { return Error(output, "cannot read input."); }
        catch (UnauthorizedAccessException) { return Error(output, "cannot access input."); }
        catch (ArgumentException) { return Error(output, "invalid input path or metadata."); }
        catch (InvalidOperationException) { return Error(output, "invalid assembly metadata."); }
        catch (NotSupportedException) { return Error(output, "unsupported input format."); }
    }

    static int Error(TextWriter output, string message)
    {
        output.WriteLine("host-build-identity: error: " + message);
        return 2;
    }

    static string ReadFlavor(Stream stream)
    {
        using var pe = new PEReader(stream);
        var md = pe.GetMetadataReader();
        var release = false;
        foreach (var handle in md.GetAssemblyDefinition().GetCustomAttributes())
        {
            var attribute = md.GetCustomAttribute(handle);
            if (attribute.Constructor.Kind != HandleKind.MemberReference) continue;
            var constructor = md.GetMemberReference((MemberReferenceHandle)attribute.Constructor);
            if (constructor.Parent.Kind != HandleKind.TypeReference) continue;
            var type = md.GetTypeReference((TypeReferenceHandle)constructor.Parent);
            // Match the script's case-insensitive metadata marker, not a signature or publisher.
            if (!md.GetString(type.Name).Equals("AssemblyMetadataAttribute", StringComparison.OrdinalIgnoreCase) ||
                !md.StringComparer.Equals(type.Namespace, "System.Reflection")) continue;
            var blob = md.GetBlobReader(attribute.Value);
            if (blob.ReadUInt16() != 1) throw new BadImageFormatException();
            var key = blob.ReadSerializedString();
            var value = blob.ReadSerializedString();
            // AssemblyMetadataAttribute has no settable named arguments.
            if (blob.ReadUInt16() != 0 || blob.RemainingBytes != 0) throw new BadImageFormatException();
            release |= string.Equals(key, "AgentBridgeRelease", StringComparison.OrdinalIgnoreCase) &&
                string.Equals(value, "true", StringComparison.OrdinalIgnoreCase);
        }
        return release ? "release" : "dev";
    }
}
