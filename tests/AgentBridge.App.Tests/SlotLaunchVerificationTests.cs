using AgentBridge.App.Core;
using Xunit;

// #7823: a launch checks the payload against the kept result of the last full verification.
public sealed partial class SlotPreparationTests
{
    string VerifiedFile(SlotPointer.Target target) => Path.Combine(Root, target.Slot.RelativePath) + ".verified.json";

    [Fact]
    public void A_launch_hashes_the_payload_against_the_kept_verification_not_the_package()
    {
        var target = PointerTarget("new");
        new SlotPointer(Root).Publish(target);
        Assert.True(File.Exists(VerifiedFile(target)));
        // Same length, different bytes: only a full verification would see it.
        var package = Path.Combine(Root, target.Package);
        var bytes = File.ReadAllBytes(package);
        bytes[bytes.Length / 2] ^= 0xFF;
        File.WriteAllBytes(package, bytes);
        var logs = new List<string>();
        using (var launch = SlotEntry.Resolve(Root, "agent-bridge-hostw.exe", logs.Add)) { Assert.Equal(target, launch.Target); }
        Assert.Empty(logs);
        Assert.ThrowsAny<IOException>(() => new SlotPointer(Root).Read());
    }

    [Theory]
    [InlineData("missing")]
    [InlineData("garbage")]
    [InlineData("wrong-hash")]
    [InlineData("other-length")]
    public void A_missing_or_different_kept_verification_takes_the_full_one_and_is_replaced(string damage)
    {
        var target = PointerTarget("new");
        new SlotPointer(Root).Publish(target);
        var kept = VerifiedFile(target);
        var good = File.ReadAllText(kept);
        var hash = System.Text.RegularExpressions.Regex.Match(good, "\"Sha256\":\"([0-9A-F]{64})\"").Groups[1].Value;
        var length = System.Text.RegularExpressions.Regex.Match(good, "\"PackageLength\":([0-9]+)").Groups[1].Value;
        switch (damage)
        {
            case "missing": File.Delete(kept); break;
            case "garbage": File.WriteAllText(kept, "{"); break;
            case "wrong-hash": File.WriteAllText(kept, good.Replace(hash, new string('0', 64))); break;
            default: File.WriteAllText(kept, good.Replace("\"PackageLength\":" + length, "\"PackageLength\":1")); break;
        }
        var logs = new List<string>();
        using (var launch = SlotEntry.Resolve(Root, "agent-bridge-hostw.exe", logs.Add)) { Assert.Equal(target, launch.Target); }
        Assert.Empty(logs);
        Assert.Equal(good, File.ReadAllText(kept));
    }

    [Fact]
    public void Case_aliases_cannot_hide_a_missing_file_from_a_kept_verification()
    {
        MakePackage(extra: "lib/app/\u10D0");
        var package = Path.Combine(Directory.CreateDirectory(Path.Combine(Root, "packages")).FullName, "alias.nupkg");
        File.Copy(Package, package);
        var target = new SlotPointer.Target(SlotPreparation.Prepare(Root, Version, package, Digest, static v => v), "packages/alias.nupkg");
        new SlotPointer(Root).Publish(target);
        var slot = Path.Combine(Root, target.Slot.RelativePath);
        File.Copy(Path.Combine(slot, "\u10D0"), Path.Combine(slot, "\u1C90"));
        File.Delete(Path.Combine(slot, "dependency.dll"));
        File.Delete(package);
        Assert.ThrowsAny<IOException>(() => SlotEntry.Resolve(Root, "agent-bridge-hostw.exe"));
    }

    [Fact]
    public void Unsafe_write_custody_is_not_accepted_from_a_kept_verification()
    {
        if (!OperatingSystem.IsWindows()) { return; }
        var target = PointerTarget("new");
        new SlotPointer(Root).Publish(target);
        var file = new FileInfo(Path.Combine(Root, target.Slot.RelativePath, "AgentBridge.exe"));
        var acl = file.GetAccessControl();
        acl.AddAccessRule(new System.Security.AccessControl.FileSystemAccessRule(
            new System.Security.Principal.SecurityIdentifier(System.Security.Principal.WellKnownSidType.WorldSid, null),
            System.Security.AccessControl.FileSystemRights.Write, System.Security.AccessControl.AccessControlType.Allow));
        file.SetAccessControl(acl);
        var logs = new List<string>();
        using (var launch = SlotEntry.Resolve(Root, "agent-bridge-hostw.exe", logs.Add)) { Assert.Equal(target, launch.Target); }
        // Refused, then extracted again with safe custody.
        Assert.StartsWith("stable-entry repair: ", Assert.Single(logs));
    }

    [Fact]
    public void A_payload_change_is_still_refused_with_a_kept_verification()
    {
        var target = PointerTarget("new");
        new SlotPointer(Root).Publish(target);
        File.Delete(Path.Combine(Root, target.Package));
        File.WriteAllText(Path.Combine(Root, target.Slot.RelativePath, "agent-bridge-hostw.exe"), "tampered");
        Assert.ThrowsAny<IOException>(() => SlotEntry.Resolve(Root, "agent-bridge-hostw.exe"));
    }
}
