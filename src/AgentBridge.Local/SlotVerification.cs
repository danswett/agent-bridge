using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text.RegularExpressions;

namespace AgentBridge.Local;

// A launch's check of a slot against its kept verification (SlotPointer.Recall and PinVerified), here once so the update
// supervisor's re-check of a failing Current (#10783, InstallStateFile.Reverify) refuses exactly what a launch refuses:
// a narrower copy let a Current the launcher refuses be started again on every look.
public static class SlotVerification
{
    public sealed record VerifiedFile(string Name, long Length, string Sha256);

    public enum PackageSeen { Matches, Lost, Differs }

    // Recall's rules for what a kept verification lists: files, each with a safe relative name (unique, ignoring case),
    // a length >= 0 and an uppercase SHA-256, and safe required paths, for a package of some length.
    public static bool Usable(long packageLength, IReadOnlyList<VerifiedFile>? files, IReadOnlyList<string>? required)
    {
        if (packageLength <= 0 || files is not { Count: > 0 } || required is null || required.Any(n => n is null || !SlotLayout.SafeRelative(n))) { return false; }
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        return files.All(f => f is { Name: not null, Sha256: not null } && f.Length >= 0 && SlotLayout.SafeRelative(f.Name)
            && Regex.IsMatch(f.Sha256, @"\A[0-9A-F]{64}\z") && names.Add(f.Name));
    }

    // The slot's package, opened and handed to `held`, which owns it: at the verified length, or gone (Velopack's
    // download deleted it, Dec 18, 2026), when the kept verification must be in the slot's own write custody.
    public static PackageSeen Package(string package, long length, string verifiedFile, Action<IDisposable> held)
    {
        try
        {
            var file = new FileStream(package, FileMode.Open, FileAccess.Read, FileShare.Read);
            held(file);
            return file.Length == length ? PackageSeen.Matches : PackageSeen.Differs;
        }
        catch (Exception e) when (e is FileNotFoundException or DirectoryNotFoundException)
        {
            NoLinks(verifiedFile, custody: true);
            return PackageSeen.Lost;
        }
    }

    // Preparation's checks on an existing slot (SlotPreparation.Validate), but against the kept hashes: write custody of
    // every entry, no directory that holds no expected file, one match per expected file, and every canonical and
    // required path resolving. Throws InvalidDataException when the slot differs; each file opened goes to `held`.
    public static void CheckFiles(string directory, IReadOnlyList<VerifiedFile> verified, IReadOnlyList<string> required, Action<IDisposable> held)
    {
        var matched = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var files = verified.ToDictionary(f => f.Name.Replace('/', Path.DirectorySeparatorChar), StringComparer.OrdinalIgnoreCase);
        var pending = new Stack<string>([directory]);
        var count = 0;
        while (pending.TryPop(out var folder))
        {
            NoLinks(folder, custody: true);
            foreach (var path in Directory.EnumerateFileSystemEntries(folder))
            {
                NoLinks(path, custody: true);
                var name = Path.GetRelativePath(directory, path);
                if (Directory.Exists(path))
                {
                    if (!files.Keys.Any(n => n.StartsWith(name + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)))
                    { throw new InvalidDataException($"Slot has an unexpected directory: {name}"); }
                    pending.Push(path); continue;
                }
                if (!files.TryGetValue(name, out var expected) || !matched.Add(name) || ++count > files.Count)
                { throw new InvalidDataException($"Slot has an unexpected file: {name}"); }
                var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
                held(file);
                if (file.Length != expected.Length || Convert.ToHexString(SHA256.HashData(file)) != expected.Sha256)
                { throw new InvalidDataException($"Slot payload differs from its verified copy: {name}"); }
            }
        }
        if (count != files.Count || matched.Count != files.Count) { throw new InvalidDataException("Slot payload is incomplete."); }
        foreach (var name in files.Keys.Concat(required.Select(n => n.Replace('/', Path.DirectorySeparatorChar))))
        { if (!File.Exists(Path.Combine(directory, name))) { throw new InvalidDataException($"Slot canonical path is missing: {name}"); } }
    }

    // SlotPreparation.NoLinks: no reparse point on the path or above it, and with custody, nothing on it that anyone but
    // this user, SYSTEM, Administrators or Windows servicing could replace.
    public static void NoLinks(string path, bool custody = false)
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
