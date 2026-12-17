using System.Buffers.Binary;
using System.IO.Compression;
using System.Reflection.PortableExecutable;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Xml;
using System.Xml.Linq;
using AgentBridge.Host.Delivery.Staging;
using PeMachine = System.Reflection.PortableExecutable.Machine;

namespace AgentBridge.App.Core;

public static class SlotPreparation
{
    const int MoveAttempts = 20;
    static readonly TimeSpan MoveRetry = TimeSpan.FromMilliseconds(100);
    public sealed record Prepared(string RelativePath, string Version, PackageDigest Digest, string ManifestIdentity);
    static readonly string[] Required = ["AgentBridge.exe", "AgentBridge.pri", "agent-bridge-host.exe",
        "agent-bridge-hostw.exe", "agent-bridge-injector.exe", "agent-bridge-host-hook.exe",
        "AgentBridge.dll", "AgentBridge.deps.json", "AgentBridge.runtimeconfig.json",
        "agent-bridge-host.dll", "agent-bridge-host.deps.json", "agent-bridge-host.runtimeconfig.json",
        "Assets/AgentBridge.ico", "Assets/AgentBridge.png", "Assets/Fonts/SlipgatesSans.ttc",
        "Assets/Fonts/SlipgatesSans-OFL.txt", "Assets/Fonts/SlipgatesMono.ttc", "Assets/Fonts/SlipgatesMono-OFL.txt",
        "coreclr.dll", "hostfxr.dll", "hostpolicy.dll", "System.Private.CoreLib.dll"];

    // Preparation has no activation side effects. Existing slots are only read here; launch repair (SlotPointer.Restore)
    // moves a damaged slot aside before preparing it again, and needs only the slot's own room, never the reserve (#6842).
    public static Prepared Prepare(string root, string version, string package, PackageDigest digest, Func<string, string?> releaseIdentity, bool reserve = true) =>
        Prepare(root, version, package, digest, releaseIdentity, static path =>
        { if (!PrivateFolder.IsPrivate(path)) throw new IOException("Slot staging is not private; no slot is prepared."); }, reserve);

    internal static Prepared Prepare(string root, string version, string package, PackageDigest digest, Func<string, string?> releaseIdentity, Action<string> secureStaging, bool reserve = true)
    {
        if (!Regex.IsMatch(version, @"\A[0-9]+\.[0-9]+\.[0-9]+(?:-[0-9A-Za-z-]+(?:\.[0-9A-Za-z-]+)*)?\z", RegexOptions.NonBacktracking)
            || version.Split('-')[0].Split('+')[0] == "0.0.0"
            || !Regex.IsMatch(digest.Hex, digest.Algorithm switch { PackageDigest.Sha256 => @"\A[0-9a-fA-F]{64}\z", PackageDigest.Sha1 => @"\A[0-9a-fA-F]{40}\z", _ => @"\b\B" }))
        { throw new InvalidDataException("A slot requires a known relative release identity and release package digest."); }
        NoLinks(Path.GetFullPath(package));
        using var held = DownloadMark.Hold(package, digest)
            ?? throw new PackageMismatchException("Slot preparation refused: package bytes do not match the release digest.");
        var sha256 = digest.Algorithm == PackageDigest.Sha256 ? digest.Hex : Convert.ToHexString(SHA256.HashData(held));
        var relative = Path.Combine("slots", $"{version.ToLowerInvariant()}-{sha256.ToLowerInvariant()}");
        var destination = Path.Combine(Path.GetFullPath(root), relative);
        NoLinks(destination, custody: true);
        BoundArchive(held);
        using var zip = new ZipArchive(held, ZipArchiveMode.Read);
        var (files, manifestIdentity, runtime, bundledHostw, requiredPaths) = Payload(zip, version, releaseIdentity);
        Prepared Winner()
        {
            Validate(destination, files, runtime, bundledHostw, requiredPaths);
            return Stamped(new(relative, version, digest, manifestIdentity));
        }
        // U8b: the slot's floor beside it. Without a stamp admission reads the slot's library itself (and holds when it
        // cannot), so a stamp that cannot be written never fails preparation.
        Prepared Stamped(Prepared prepared)
        {
            try { SlotFloor.Stamp(root, relative); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidDataException) { System.Diagnostics.Trace.TraceWarning("Slot floor not stamped: {0}", e.Message); }
            return prepared;
        }
        if (Directory.Exists(destination)) { return Winner(); }
        if (File.Exists(destination)) { throw new InvalidDataException("A file already occupies the slot path."); }
        var slots = Path.GetDirectoryName(destination)!;
        var install = Path.GetDirectoryName(slots)!;
        if (!Directory.Exists(install)) throw new InvalidDataException("Slot preparation requires an existing install root.");
        NoLinks(install, custody: true);
        NoLinks(slots);
        Directory.CreateDirectory(slots);
        NoLinks(slots, custody: true);
        var staging = Path.Combine(slots, ".preparing-" + Guid.NewGuid().ToString("N"));
        SlotDiskBudget.Check(install, files.Values.Sum(entry => entry.Length), reserve);
        ClaimStaging(staging);
        try
        {
            secureStaging(staging);
            foreach (var (name, entry) in files)
            {
                var target = Path.Combine(staging, name);
                NoLinks(target);
                Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                using var input = new PayloadStream(entry);
                using var output = new FileStream(target, FileMode.CreateNew, FileAccess.Write, FileShare.None);
                input.CopyTo(output);
                output.Flush(flushToDisk: true);
            }
            Validate(staging, files, runtime, bundledHostw, requiredPaths);
            NoLinks(destination, custody: true);
            // A scanner briefly holding a just-written image refuses the rename (access denied); it lets go
            // in moments, so the rename is tried again for a bounded time before preparation fails.
            for (var attempt = 1; ; attempt++)
            {
                try { Directory.Move(staging, destination); break; }
                catch (IOException) when (Directory.Exists(destination)) { return Winner(); }
                catch (IOException) when (attempt < MoveAttempts) { Thread.Sleep(MoveRetry); }
            }
            return Stamped(new(relative, version, digest, manifestIdentity));
        }
        finally
        {
            try { if (Directory.Exists(staging)) Directory.Delete(staging, recursive: true); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { System.Diagnostics.Trace.TraceWarning("Slot staging cleanup failed: {0}", e.Message); }
        }
    }

    internal static void ClaimStaging(string path)
    {
        if (OperatingSystem.IsWindows() && !path.StartsWith(@"\\?\", StringComparison.Ordinal) && !path.StartsWith(@"\\.\", StringComparison.Ordinal))
            path = path.StartsWith(@"\\", StringComparison.Ordinal) ? @"\\?\UNC\" + path[2..] : @"\\?\" + path;
        if (OperatingSystem.IsWindows())
        {
            using var identity = WindowsIdentity.GetCurrent();
            var user = identity.User ?? throw new IOException("Slot staging requires a current Windows user.");
            var security = new DirectorySecurity();
            security.SetOwner(user);
            security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
            security.AddAccessRule(new FileSystemAccessRule(user, FileSystemRights.FullControl,
                InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit, PropagationFlags.None, AccessControlType.Allow));
            var pinned = GCHandle.Alloc(security.GetSecurityDescriptorBinaryForm(), GCHandleType.Pinned);
            try
            {
                var attributes = new SecurityAttributes { Length = Marshal.SizeOf<SecurityAttributes>(), Descriptor = pinned.AddrOfPinnedObject(), InheritHandle = 0 };
                if (CreateDirectory(path, ref attributes) == 0)
                    throw new IOException("Cannot exclusively claim slot staging.", new System.ComponentModel.Win32Exception(Marshal.GetLastPInvokeError()));
            }
            finally { pinned.Free(); }
        }
        else if (Mkdir(path, 0x1C0) != 0)
            throw new IOException("Cannot exclusively claim slot staging.", new System.ComponentModel.Win32Exception(Marshal.GetLastPInvokeError()));
    }

    [StructLayout(LayoutKind.Sequential)]
    struct SecurityAttributes { public int Length; public nint Descriptor; public int InheritHandle; }
    [DllImport("kernel32.dll", EntryPoint = "CreateDirectoryW", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    static extern int CreateDirectory(string path, ref SecurityAttributes security);
    [DllImport("libc", EntryPoint = "mkdir", SetLastError = true)]
    static extern int Mkdir([MarshalAs(UnmanagedType.LPUTF8Str)] string path, uint mode);

    internal static void BoundArchive(Stream archive)
    {
        var tail = new byte[(int)Math.Min(archive.Length, 65557)];
        archive.Position = archive.Length - tail.Length;
        archive.ReadExactly(tail);
        var end = tail.AsSpan(0, Math.Max(0, tail.Length - 18)).LastIndexOf("PK\u0005\u0006"u8);
        if (end < 0 || tail.Length - end < 22) { throw new InvalidDataException("Missing slot archive directory."); }
        long directory = BinaryPrimitives.ReadUInt32LittleEndian(tail.AsSpan(end + 16));
        long entries = BinaryPrimitives.ReadUInt16LittleEndian(tail.AsSpan(end + 10));
        using var reader = new BinaryReader(archive, System.Text.Encoding.UTF8, leaveOpen: true);
        if (directory == uint.MaxValue || entries == ushort.MaxValue
            || BinaryPrimitives.ReadUInt16LittleEndian(tail.AsSpan(end + 4)) == ushort.MaxValue)
        {
            var locator = archive.Length - tail.Length + end - 20;
            if (locator < 0) { throw new InvalidDataException("Missing ZIP64 directory locator."); }
            archive.Position = locator;
            if (reader.ReadUInt32() != 0x07064b50) { throw new InvalidDataException("Invalid ZIP64 directory locator."); }
            archive.Position += 4;
            var zip64 = reader.ReadInt64();
            if (zip64 < 0 || zip64 > archive.Length - 56) { throw new InvalidDataException("Invalid ZIP64 directory offset."); }
            archive.Position = zip64;
            if (reader.ReadUInt32() != 0x06064b50) { throw new InvalidDataException("Invalid ZIP64 directory."); }
            archive.Position = zip64 + 32;
            entries = reader.ReadInt64();
            archive.Position += 8;
            directory = reader.ReadInt64();
        }
        if (entries < 0 || entries > 10000) { throw new InvalidDataException("Slot archive exceeds the entry limit."); }
        if (directory < 0 || directory > archive.Length - 4) { throw new InvalidDataException("Invalid slot archive directory offset."); }
        archive.Position = directory;
        // Bound actual headers and variable metadata before ZipArchive materializes them; footer totals are untrusted.
        for (var count = 0; archive.Position <= archive.Length - 46 && reader.ReadUInt32() == 0x02014b50; count++)
        {
            if (count >= 10000) { throw new InvalidDataException("Slot archive exceeds the entry limit."); }
            archive.Position += 24;
            var skip = reader.ReadUInt16() + reader.ReadUInt16() + reader.ReadUInt16() + 12;
            if (archive.Position > archive.Length - skip) { throw new InvalidDataException("Truncated slot archive directory."); }
            archive.Position += skip;
            if (archive.Position - directory > 4 * 1024 * 1024) { throw new InvalidDataException("Slot archive exceeds the directory byte limit."); }
        }
        archive.Position = 0;
    }

    static PayloadStream Metadata(ZipArchiveEntry entry) => entry.Length <= 4 * 1024 * 1024 ? new(entry)
        : throw new InvalidDataException("Slot metadata exceeds the size limit.");

    internal static (Dictionary<string, ZipArchiveEntry> Files, string Identity, string Runtime, bool BundledHostw, HashSet<string> RequiredPaths) Payload(
        ZipArchive zip, string version, Func<string, string?> releaseIdentity)
    {
        const string prefix = "lib/app/";
        var sidecars = new[] { "agent-bridge-hostw.dll", "agent-bridge-hostw.deps.json", "agent-bridge-hostw.runtimeconfig.json" };
        if (zip.Entries.Count > 10000) throw new InvalidDataException("Slot archive exceeds the entry limit.");
        long expanded = 0;
        var files = new Dictionary<string, ZipArchiveEntry>(StringComparer.OrdinalIgnoreCase);
        var requiredPaths = new HashSet<string>(StringComparer.Ordinal);
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var entry in zip.Entries)
        {
            if (entry.Length < 0 || entry.Length > 512L * 1024 * 1024 || expanded > 1024L * 1024 * 1024 - entry.Length)
                throw new InvalidDataException("Slot archive exceeds the expanded size limits.");
            expanded += entry.Length;
            var path = entry.FullName.TrimEnd('/');
            if (!SlotPayloadRules.SafeRelative(path) || path.Count(c => c == '/') > 32 || !names.Add(path)
                || path.EndsWith(".__symlink", StringComparison.OrdinalIgnoreCase)
                || (entry.ExternalAttributes & (int)FileAttributes.ReparsePoint) != 0
                || ((entry.ExternalAttributes >> 16) & 0xF000) == 0xA000)
                throw new InvalidDataException($"Slot preparation refused unsafe archive entry: {entry.FullName}");
            if (!entry.FullName.StartsWith(prefix, StringComparison.Ordinal) || entry.FullName.EndsWith('/')) continue;
            var name = entry.FullName[prefix.Length..];
            if (new[] { "AgentBridge", "agent-bridge-host", "agent-bridge-hostw" }.Any(exe =>
                string.Equals(name, exe + ".runtimeconfig.dev.json", StringComparison.OrdinalIgnoreCase)))
                throw new InvalidDataException("Slot preparation refuses development runtime configurations.");
            files.Add((Required.Concat(sidecars).FirstOrDefault(n => string.Equals(n, name, StringComparison.OrdinalIgnoreCase)) ?? name).Replace('/', Path.DirectorySeparatorChar), entry);
        }
        foreach (var path in files.Keys)
            for (var parent = Path.GetDirectoryName(path); !string.IsNullOrEmpty(parent); parent = Path.GetDirectoryName(parent))
                if (files.ContainsKey(parent))
                    throw new InvalidDataException($"Slot payload file is also an ancestor directory: {parent}.");
        foreach (var required in Required) Require(files, required, requiredPaths);
        var separateHelper = sidecars.Any(files.ContainsKey);
        if (separateHelper) foreach (var name in sidecars) Require(files, name, requiredPaths);
        var manifests = zip.Entries.Where(e => !e.FullName.Contains('/') && e.FullName.EndsWith(".nuspec", StringComparison.OrdinalIgnoreCase)).ToArray();
        if (manifests.Length != 1 || manifests[0].Length > 4 * 1024 * 1024)
            throw new InvalidDataException("Slot package requires one bounded release manifest.");
        using var manifest = new PayloadStream(manifests[0]);
        using var xml = XmlReader.Create(manifest, new() { DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null });
        var metadata = XDocument.Load(xml).Root?.Elements().SingleOrDefault(e => e.Name.LocalName == "metadata");
        if (metadata?.Elements().SingleOrDefault(e => e.Name.LocalName == "id")?.Value != "AgentBridgeApp"
            || metadata?.Elements().SingleOrDefault(e => e.Name.LocalName == "version")?.Value is not { } actualVersion
            || !string.Equals(releaseIdentity(actualVersion), version, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("Slot package identity/version does not match the requested release.");
        string? runtimeTarget = null;
        foreach (var executable in separateHelper ? new[] { "AgentBridge", "agent-bridge-host", "agent-bridge-hostw" }
            : new[] { "AgentBridge", "agent-bridge-host" })
        {
            using var image = new PayloadStream(files[executable + ".exe"]);
            if (HostwBundle.HasEmbeddedBundle(image)) { throw new InvalidDataException("Slot executable mixes embedded and sidecar layouts."); }
            using var configStream = Metadata(files[executable + ".runtimeconfig.json"]);
            using var config = JsonDocument.Parse(configStream, new() { AllowDuplicateProperties = false });
            HostwBundle.RequireSelfContained(config.RootElement);
            var entry = files[executable + ".deps.json"];
            if (entry.Length > 4 * 1024 * 1024) throw new InvalidDataException("Slot dependency manifest exceeds its limit.");
            using var stream = new PayloadStream(entry);
            using var deps = JsonDocument.Parse(stream, new() { AllowDuplicateProperties = false });
            var target = deps.RootElement.GetProperty("runtimeTarget").GetProperty("name").GetString();
            if (target is null || (!target.EndsWith("/win-x64", StringComparison.Ordinal) && !target.EndsWith("/win-arm64", StringComparison.Ordinal))
                || (runtimeTarget is not null && runtimeTarget != target))
                throw new InvalidDataException("Slot runtime closures must target the same Windows architecture.");
            runtimeTarget = target;
            foreach (var (name, type) in SlotPayloadRules.RuntimeAssets(deps.RootElement, target))
                if (!SlotPayloadRules.Optional(name, type) || files.ContainsKey(name)) Require(files, name, requiredPaths);
        }
        return (files, "AgentBridgeApp/" + actualVersion, runtimeTarget!, !separateHelper, requiredPaths);
    }

    static void Require(Dictionary<string, ZipArchiveEntry> files, string name, HashSet<string> requiredPaths)
    {
        name = name.Replace('/', Path.DirectorySeparatorChar);
        requiredPaths.Add(name);
        if (!files.TryGetValue(name, out var entry) || entry.Length == 0)
            throw new InvalidDataException($"Slot payload is incomplete: missing or empty {name}.");
    }

    static void Validate(string directory, Dictionary<string, ZipArchiveEntry> expected, string runtime, bool bundledHostw, HashSet<string> requiredPaths)
    {
        var pending = new Stack<string>([directory]);
        var matched = new HashSet<string>(expected.Comparer);
        var paths = expected.Keys.Order(StringComparer.OrdinalIgnoreCase).ToArray();
        while (pending.TryPop(out var folder))
        {
            NoLinks(folder, custody: true);
            foreach (var path in Directory.EnumerateFileSystemEntries(folder))
            {
                NoLinks(path, custody: true); // Check before descending: recursive enumeration would follow a junction.
                var name = Path.GetRelativePath(directory, path);
                if (Directory.Exists(path))
                {
                    var prefix = name + Path.DirectorySeparatorChar;
                    var at = Array.BinarySearch(paths, prefix, StringComparer.OrdinalIgnoreCase);
                    if (at < 0) at = ~at;
                    if (at == paths.Length || !paths[at].StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                    { throw new InvalidDataException($"Existing slot has an unexpected directory: {name}"); }
                    pending.Push(path); continue;
                }
                if (!matched.Add(name) || !expected.TryGetValue(name, out var entry))
                { throw new InvalidDataException($"Existing slot has an unexpected file: {name}"); }
                using var actual = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
                using var source = new PayloadStream(entry);
                var digest = new PackageDigest(PackageDigest.Sha256, Convert.ToHexString(SHA256.HashData(source)));
                var helper = bundledHostw && string.Equals(name, "agent-bridge-hostw.exe", StringComparison.OrdinalIgnoreCase);
                if (actual.Length != entry.Length || !helper && !digest.Matches(actual))
                { throw new InvalidDataException($"Slot payload differs from the verified package: {name}"); }
                if (helper) { HostwBundle.Verify(actual, digest, runtime); }
                else if (Required.Contains(name, StringComparer.OrdinalIgnoreCase) && name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
                {
                    actual.Position = 0;
                    try
                    {
                        using var pe = new PEReader(actual, PEStreamOptions.LeaveOpen);
                        var machine = runtime.EndsWith("/win-x64", StringComparison.Ordinal) ? PeMachine.Amd64 : PeMachine.Arm64;
                        if (pe.PEHeaders.PEHeader is null || pe.PEHeaders.CorHeader is not null || pe.PEHeaders.CoffHeader.Machine != machine)
                            throw new InvalidDataException("Slot executable is not a matching native Windows image: " + name);
                    }
                    catch (BadImageFormatException e) { throw new InvalidDataException("Slot executable has malformed PE headers: " + name, e); }
                }
            }
        }
        if (matched.Count != expected.Count) { throw new InvalidDataException("Slot payload is incomplete."); }
        foreach (var name in paths.Concat(requiredPaths))
            if (!File.Exists(Path.Combine(directory, name))) { throw new InvalidDataException($"Slot canonical path is missing: {name}"); }
    }

    sealed class PayloadStream(ZipArchiveEntry entry) : Stream
    {
        readonly Stream source = entry.Open();
        long remaining = entry.Length;
        public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));
        public override int Read(Span<byte> buffer)
        {
            if (buffer.IsEmpty) return 0;
            var read = source.Read(buffer[..(int)Math.Min(buffer.Length, remaining + 1)]);
            if (read > remaining || read == 0 && remaining != 0)
                throw new InvalidDataException("Slot archive content differs from its declared size.");
            remaining -= read;
            return read;
        }
        protected override void Dispose(bool disposing) { if (disposing) source.Dispose(); base.Dispose(disposing); }
        public override bool CanRead => source.CanRead;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length { get; } = entry.Length;
        public override long Position { get => Length - remaining; set => throw new NotSupportedException(); }
        public override void Flush() => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    internal static void NoLinks(string path, bool custody = false)
    {
        for (string? current = path; current is not null; current = Path.GetDirectoryName(current))
        {
            FileAttributes attributes;
            try { attributes = File.GetAttributes(current); }
            catch (FileNotFoundException) { continue; }
            catch (DirectoryNotFoundException) { continue; }
            if ((attributes & FileAttributes.ReparsePoint) != 0)
            { throw new InvalidDataException($"Slot preparation refuses reparse points: {current}"); }
            if (!custody || !OperatingSystem.IsWindows()) continue;
            using var identity = WindowsIdentity.GetCurrent();
            bool Trusted(SecurityIdentifier? sid) => sid is not null && (identity.User is { } me && sid.Equals(me)
                || sid.IsWellKnown(WellKnownSidType.LocalSystemSid) || sid.IsWellKnown(WellKnownSidType.BuiltinAdministratorsSid)
                || sid.Value == "S-1-5-80-956008885-3418522649-1831038044-1853292631-2271478464"); // Windows servicing owner.
            FileSystemSecurity security = (attributes & FileAttributes.Directory) != 0
                ? new DirectoryInfo(current).GetAccessControl(AccessControlSections.Access | AccessControlSections.Owner)
                : new FileInfo(current).GetAccessControl(AccessControlSections.Access | AccessControlSections.Owner);
            var descriptor = new RawSecurityDescriptor(security.GetSecurityDescriptorBinaryForm(), 0);
            if (!Trusted(descriptor.Owner) || descriptor.DiscretionaryAcl is not { } acl)
                throw new InvalidDataException($"Slot has unsafe write custody: {current}");
            // Ancestors may allow adding siblings, but never replacing this subtree.
            var writes = (int)(FileSystemRights.Delete | FileSystemRights.DeleteSubdirectoriesAndFiles
                | FileSystemRights.ChangePermissions | FileSystemRights.TakeOwnership) | 0x10000000;
            if (current == path) writes |= (int)FileSystemRights.Write | 0x40000000;
            foreach (GenericAce entry in acl)
            {
                if ((entry.AceFlags & AceFlags.InheritOnly) != 0) continue;
                if (entry is not CommonAce ace || ace.AceQualifier == AceQualifier.AccessAllowed
                    && (ace.AccessMask & writes) != 0 && !Trusted(ace.SecurityIdentifier))
                    throw new InvalidDataException($"Slot has unsafe write custody: {current}");
            }
        }
    }
}
