using System.IO.Compression;
using System.Security.Cryptography;
using System.Text.RegularExpressions;
using AgentBridge.Host.Delivery.Staging;

namespace AgentBridge.App.Core;

public static partial class SlotPreparation
{
    public static Prepared Prepare(string root, string package, string version, PackageDigest digest,
        Func<string, string?> releaseIdentity) => Prepare(root, package, version, digest, releaseIdentity, null);

    internal static Prepared Prepare(string root, string package, string version, PackageDigest digest,
        Func<string, string?> releaseIdentity, Action? beforePublish)
    {
        if (version is null || version.Length > 128
            || !Regex.IsMatch(version, @"\A[0-9]+\.[0-9]+\.[0-9]+(?:-[0-9A-Za-z-]+(?:\.[0-9A-Za-z-]+)*)?\z")
            || digest.Algorithm is not (PackageDigest.Sha256 or PackageDigest.Sha1)
            || digest.Hex.Length != (digest.Algorithm == PackageDigest.Sha256 ? 64 : 40)
            || digest.Hex.Any(c => !Uri.IsHexDigit(c)))
            throw new InvalidDataException("Slot release identity or digest is invalid.");
        root = CoordinatorHandoff.Full(root);
        package = CoordinatorHandoff.Full(package);
        using var held = DownloadMark.Hold(package, digest)
            ?? throw new PackageMismatchException("Slot package no longer matches its verified checksum.");
        using var zip = new ZipArchive(held, ZipArchiveMode.Read, leaveOpen: true);
        var payload = Payload(zip, version, releaseIdentity);
        var relative = Path.Combine("slots", version + "-" + digest.Hex.ToLowerInvariant());
        var slot = CoordinatorHandoff.Full(Path.Combine(root, relative));
        var result = new Prepared(relative, version, digest, payload.Identity);
        if (Directory.Exists(slot) || File.Exists(slot))
        {
            Validate(slot, payload.Files);
            return result;
        }
        var slots = CoordinatorHandoff.Full(Path.Combine(root, "slots"));
        Directory.CreateDirectory(slots);
        var stage = Path.Combine(slots, ".preparing-" + Guid.NewGuid().ToString("N"));
        if (Directory.Exists(stage) || File.Exists(stage))
            throw new InvalidDataException("Slot preparation stage already exists.");
        try
        {
            PrivateFolder.Ensure(stage, "the private slot preparation stage");
            foreach (var (name, entry) in payload.Files)
            {
                var destination = CoordinatorHandoff.Full(Path.Combine(stage, name));
                if (!CoordinatorHandoff.Within(destination, stage))
                    throw new InvalidDataException("Slot extraction escaped its private stage.");
                Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
                using var source = new PayloadStream(entry);
                using var target = PrivateFolder.CreateNew(destination);
                source.CopyTo(target);
                target.Flush(flushToDisk: true);
            }
            Validate(stage, payload.Files);
            beforePublish?.Invoke();
            CoordinatorHandoff.Full(slots);
            CoordinatorHandoff.Full(slot);
            try { Directory.Move(stage, slot); }
            catch (IOException) when (Directory.Exists(slot) || File.Exists(slot))
            {
                Validate(slot, payload.Files);
            }
            return result;
        }
        finally
        {
            if (Directory.Exists(stage)) Directory.Delete(stage, recursive: true);
        }
    }

    internal static void Validate(string directory, Dictionary<string, ZipArchiveEntry> files,
        Func<string, IEnumerable<string>>? enumerate = null)
    {
        directory = CoordinatorHandoff.Full(directory);
        if (!File.GetAttributes(directory).HasFlag(FileAttributes.Directory))
            throw new InvalidDataException("The immutable slot is not a directory.");
        enumerate ??= Directory.EnumerateFileSystemEntries;
        var matched = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var pending = new Stack<string>();
        pending.Push(directory);
        while (pending.TryPop(out var parent))
        {
            foreach (var entryPath in enumerate(parent))
            {
                var path = CoordinatorHandoff.Full(entryPath);
                var name = Path.GetRelativePath(directory, path);
                if (!SlotPayloadRules.SafeRelative(name.Replace(Path.DirectorySeparatorChar, '/')))
                    throw new InvalidDataException("Immutable slot contains an unsafe path.");
                if (matched.Contains(name))
                    throw new InvalidDataException("Immutable slot contains a duplicate case-insensitive filename.");
                if (File.GetAttributes(path).HasFlag(FileAttributes.Directory))
                {
                    pending.Push(path);
                    continue;
                }
                matched.Add(name);
                if (!files.TryGetValue(name, out var expected))
                    throw new InvalidDataException("Immutable slot contains an unexpected file.");
                using var actual = File.Open(path, FileMode.Open, FileAccess.Read, FileShare.Read);
                using var packed = new PayloadStream(expected);
                if (actual.Length != expected.Length
                    || !CryptographicOperations.FixedTimeEquals(SHA256.HashData(actual), SHA256.HashData(packed)))
                    throw new InvalidDataException("Immutable slot content differs from its verified package.");
            }
        }
        if (matched.Count != files.Count)
            throw new InvalidDataException("Immutable slot is missing a package file.");
    }
}
