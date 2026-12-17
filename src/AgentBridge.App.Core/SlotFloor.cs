using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;
using System.Text.Json;
using System.Text.Json.Serialization;
using AgentBridge.Local;
using AgentBridge.Protocol;

namespace AgentBridge.App.Core;

// U8b of #6640 (no-restart-update-architecture.md section 4): the oldest app release a slot's host serves, stamped at
// staging beside the slot (slots/<slot>.manifest.json, so the verified payload is never written) from the slot's own
// AgentBridge.Local.dll (PipeCompatibility.OldestApp, read from metadata, never loaded). A slot without a stamp is read
// from its library the same way; one whose library has no floor (a release before U8b) serves every app.
public static class SlotFloor
{
    const string Library = "AgentBridge.Local.dll";
    sealed record Manifest([property: JsonPropertyName("oldestApp")] string? OldestApp);
    static readonly JsonSerializerOptions Json = new()
    {
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow, AllowDuplicateProperties = false, RespectRequiredConstructorParameters = true,
    };

    public static string PathOf(string root, string relativePath) =>
        Path.GetFullPath(Path.Combine(Path.GetFullPath(root), relativePath)) + ".manifest.json";

    public static void Stamp(string root, string relativePath) =>
        WriteAtomic(PathOf(root, relativePath), JsonSerializer.SerializeToUtf8Bytes(new Manifest(FromLibrary(Path.Combine(Path.GetFullPath(root), relativePath, Library))), Json));

    // The slot's floor: null serves every app. Damage (a stamp or library that cannot be read) throws InvalidDataException.
    public static string? Of(string root, string relativePath)
    {
        var path = PathOf(root, relativePath);
        SlotPointer.NoLinks(path);
        byte[] bytes;
        try
        {
            using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
            if (file.Length is <= 0 or > 1024) { throw new InvalidDataException("Invalid slot manifest size."); }
            bytes = new byte[file.Length];
            file.ReadExactly(bytes);
        }
        catch (FileNotFoundException) { return FromLibrary(Path.Combine(Path.GetFullPath(root), relativePath, Library)); }
        Manifest? manifest;
        try { manifest = JsonSerializer.Deserialize<Manifest>(bytes, Json); }
        catch (JsonException e) { throw new InvalidDataException("Damaged slot manifest.", e); }
        return manifest is null ? throw new InvalidDataException("Damaged slot manifest.") : Checked(manifest.OldestApp);
    }

    internal static string? FromLibrary(string path)
    {
        SlotPointer.NoLinks(path);
        FileStream file;
        try { file = new(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete); }
        catch (FileNotFoundException) { return null; }
        catch (DirectoryNotFoundException) { return null; }
        try
        {
            using var image = new PEReader(file);
            var reader = image.GetMetadataReader();
            foreach (var type in reader.TypeDefinitions.Select(reader.GetTypeDefinition))
            {
                if (!reader.StringComparer.Equals(type.Name, nameof(PipeCompatibility)) || !reader.StringComparer.Equals(type.Namespace, "AgentBridge.Local")) { continue; }
                foreach (var field in type.GetFields().Select(reader.GetFieldDefinition))
                {
                    if (!reader.StringComparer.Equals(field.Name, nameof(PipeCompatibility.OldestApp))) { continue; }
                    if (field.GetDefaultValue() is { IsNil: false } handle && reader.GetConstant(handle) is { TypeCode: ConstantTypeCode.String } constant)
                    {
                        var blob = reader.GetBlobReader(constant.Value);
                        return Checked(blob.ReadUTF16(blob.Length));
                    }
                    throw new InvalidDataException("The slot's pipe floor is not a constant string.");
                }
            }
            return null;
        }
        catch (BadImageFormatException e) { throw new InvalidDataException("Unreadable slot pipe library.", e); }
        catch (InvalidOperationException e) { throw new InvalidDataException("Unreadable slot pipe library.", e); }
    }

    static string? Checked(string? floor) => floor is null || ReleaseVersions.TryRun(floor, out _) ? floor : throw new InvalidDataException("Invalid slot floor.");

    // Written whole or not at all: a temporary file beside it, then moved over it.
    internal static void WriteAtomic(string path, byte[] bytes)
    {
        SlotPointer.NoLinks(path);
        var temporary = Path.Combine(Path.GetDirectoryName(path)!, $".{Guid.NewGuid():N}.tmp");
        try
        {
            using (var file = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                file.Write(bytes);
                file.Flush(flushToDisk: true);
            }
            File.Move(temporary, path, overwrite: true);
        }
        finally { File.Delete(temporary); }
    }
}
