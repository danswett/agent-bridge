using System.Buffers.Binary;
using System.IO.Compression;
using System.Security.AccessControl;
using System.Security.Principal;
using AgentBridge.App.Core;
using Xunit;

public sealed partial class SlotPreparationTests
{
    SlotPreparation.Prepared Prepare(string? version = null, PackageDigest? digest = null)
    {
        Directory.CreateDirectory(Root);
        return SlotPreparation.Prepare(Root, version ?? Version, Package, digest ?? Digest, static v => v == " v0.2.0+build " ? Version : v);
    }

    [Theory, InlineData(false), InlineData(true)]
    public void Missing_install_roots_are_refused_without_creating_components(bool nested)
    {
        MakePackage();
        var root = nested ? Path.Combine(Root, "missing", "install") : Root;
        Assert.Throws<InvalidDataException>(() => SlotPreparation.Prepare(root, Version, Package, Digest, static v => v));
        Assert.False(Directory.Exists(Root));
    }

    public static TheoryData<string> InvalidVersions => new()
    {
        "../escape", @"..\escape", "two/parts", @"two\parts", "..", "0.2..0",
        "/absolute", @"C:\absolute", @"\\server\share", "0.2.0:stream", "0.0.0", "0.3.0"
    };
    [Theory, InlineData("0.2.0-rc--candidate"), InlineData("0.2.0-RC.1"), InlineData("0.2.0--")]
    public void Release_keys_allow_identifier_hyphens_and_share_case_aliases(string version)
    {
        MakePackage(manifestVersion: version);
        var first = Prepare(version);
        var second = Prepare(version.ToLowerInvariant());
        Assert.Equal(first.RelativePath, second.RelativePath);
        Assert.Equal(version, first.Version);
        Assert.Equal(version.ToLowerInvariant(), second.Version);
        Assert.Single(Directory.GetDirectories(Path.Combine(Root, "slots")));
    }

    [Theory, InlineData("slot"), InlineData("file"), InlineData("nested"), InlineData("parent"), InlineData("ancestor")]
    public void Unsafe_write_custody_is_rejected_without_repairing_permissions(string target)
    {
        if (!OperatingSystem.IsWindows()) return;
        MakePackage(); Prepare();
        var path = target switch { "file" => Path.Combine(Slot, "AgentBridge.exe"), "nested" => Path.Combine(Slot, "Assets"),
            "parent" => Path.GetDirectoryName(Slot)!, "ancestor" => Root, _ => Slot };
        var directory = Directory.Exists(path);
        FileSystemSecurity acl = directory ? new DirectoryInfo(path).GetAccessControl() : new FileInfo(path).GetAccessControl();
        var before = acl.GetSecurityDescriptorBinaryForm();
        acl.AddAccessRule(new FileSystemAccessRule(new SecurityIdentifier(WellKnownSidType.WorldSid, null),
            target is "parent" or "ancestor" ? FileSystemRights.DeleteSubdirectoriesAndFiles : FileSystemRights.Write, AccessControlType.Allow));
        void Set() { if (directory) new DirectoryInfo(path).SetAccessControl((DirectorySecurity)acl); else new FileInfo(path).SetAccessControl((FileSecurity)acl); }
        FileSystemSecurity Read() => directory ? new DirectoryInfo(path).GetAccessControl() : new FileInfo(path).GetAccessControl();
        try
        {
            Set(); var unsafeAcl = Read().GetSecurityDescriptorSddlForm(AccessControlSections.All);
            Assert.Throws<InvalidDataException>(() => Prepare());
            var after = Read();
            Assert.Equal(unsafeAcl, after.GetSecurityDescriptorSddlForm(AccessControlSections.All));
            if (target is "parent" or "ancestor") { Directory.Delete(Slot, true); Assert.Throws<InvalidDataException>(() => Prepare()); }
        }
        finally { acl.SetSecurityDescriptorBinaryForm(before, AccessControlSections.Access); Set(); }
    }

    [Theory, InlineData(30), InlineData(33)]
    public void Archive_nesting_is_bounded_before_any_extraction(int depth)
    {
        MakePackage(extra: "lib/app/" + string.Concat(Enumerable.Repeat("a/", depth)) + "file");
        if (depth == 30) { Prepare(); Assert.True(Directory.Exists(Slot)); }
        else { Assert.Throws<InvalidDataException>(() => Prepare()); Assert.Empty(Directory.GetFileSystemEntries(Root)); }
    }
    [Theory, MemberData(nameof(InvalidVersions))]
    public void Invalid_or_mismatched_release_identities_are_rejected_before_writing(string version)
    {
        MakePackage();
        Assert.Throws<InvalidDataException>(() => Prepare(version));
        Assert.Empty(Directory.GetFileSystemEntries(Root));
    }

    [Fact]
    public void A_package_with_the_wrong_digest_never_becomes_a_slot()
    {
        MakePackage();
        Assert.Throws<PackageMismatchException>(() => Prepare(digest: new(PackageDigest.Sha256, new string('0', 64))));
        Assert.Empty(Directory.GetFileSystemEntries(Root));
    }

    [Theory, InlineData(false), InlineData(true)]
    public void Staging_claims_and_failed_permissions_preserve_other_attempts(bool blockCleanup)
    {
        MakePackage();
        SlotPreparation.ClaimStaging(Path.Combine(Directory.CreateDirectory(Path.Combine(temp, new string('p', 230))).FullName, "staging"));
        var existing = Directory.CreateDirectory(Path.Combine(Root, "slots", ".preparing-existing")).FullName;
        File.WriteAllText(Path.Combine(existing, "keep"), "existing");
        Assert.Throws<IOException>(() => SlotPreparation.ClaimStaging(existing));
        FileStream? locked = null;
        var failure = new IOException("Permission setup failed.");
        try
        {
            Assert.Same(failure, Assert.Throws<IOException>(() => SlotPreparation.Prepare(Root, Version, Package, Digest, static v => v,
                path => { if (blockCleanup) locked = new FileStream(Path.Combine(path, "locked"), FileMode.Create, FileAccess.Write, FileShare.None); throw failure; })));
        }
        finally { locked?.Dispose(); }
        Assert.Equal(blockCleanup && OperatingSystem.IsWindows() ? 2 : 1, Directory.GetDirectories(Path.Combine(Root, "slots")).Length);
        Assert.Equal("existing", File.ReadAllText(Path.Combine(existing, "keep")));
    }

    [Fact]
    public void Staging_is_private_from_creation_despite_inherit_only_parent_grants()
    {
        var parent = Directory.CreateDirectory(Path.Combine(temp, "staging-parent"));
        if (OperatingSystem.IsWindows())
        {
            var acl = parent.GetAccessControl();
            acl.AddAccessRule(new FileSystemAccessRule(new SecurityIdentifier(WellKnownSidType.WorldSid, null),
                FileSystemRights.Write, InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit,
                PropagationFlags.InheritOnly, AccessControlType.Allow));
            parent.SetAccessControl(acl);
        }
        var staging = Path.Combine(parent.FullName, "claimed");
        SlotPreparation.ClaimStaging(staging);
        Assert.True(AgentBridge.Host.Delivery.Staging.PrivateFolder.IsPrivate(staging));
        Assert.Empty(Directory.GetFileSystemEntries(staging));
        if (OperatingSystem.IsWindows())
        {
            using var identity = WindowsIdentity.GetCurrent();
            var child = Directory.CreateDirectory(Path.Combine(staging, "child"));
            foreach (FileSystemAccessRule rule in child.GetAccessControl().GetAccessRules(true, true, typeof(SecurityIdentifier)))
                Assert.Equal(identity.User, rule.IdentityReference);
        }
    }

    [Fact]
    public void Preparation_copies_the_entire_payload_without_touching_activation_or_legacy_current()
    {
        MakePackage(manifestVersion: " v0.2.0+build ");
        var current = Directory.CreateDirectory(Path.Combine(Root, "current")).FullName;
        var legacy = Path.Combine(current, "running.exe");
        var pointer = Path.Combine(Root, "active-slot.json");
        File.WriteAllText(legacy, "running legacy");
        File.WriteAllText(pointer, "existing pointer");
        using var pinLegacy = new FileStream(legacy, FileMode.Open, FileAccess.Read, FileShare.Read);
        using var pinPointer = new FileStream(pointer, FileMode.Open, FileAccess.Read, FileShare.Read);
        var sha1 = new PackageDigest(PackageDigest.Sha1, Convert.ToHexString(System.Security.Cryptography.SHA1.HashData(File.ReadAllBytes(Package))));
        var prepared = Prepare(digest: sha1);
        Assert.Equal(Path.Combine("slots", Path.GetFileName(Slot)), prepared.RelativePath);
        Assert.Equal(Version, prepared.Version);
        Assert.Equal(sha1, prepared.Digest);
        Assert.Equal("AgentBridgeApp/ v0.2.0+build ", prepared.ManifestIdentity);
        Assert.Equal(Required.Length + 1, Directory.GetFiles(Slot, "*", SearchOption.AllDirectories).Length);
        Assert.Equal("verified Assets/nested/resource.dat", File.ReadAllText(Path.Combine(Slot, "Assets", "nested", "resource.dat")));
        Assert.Equal(prepared with { Digest = Digest }, Prepare());
        Assert.Single(Directory.GetDirectories(Path.Combine(Root, "slots")));
        Assert.Equal("existing pointer", File.ReadAllText(pointer));
        Assert.Equal("running legacy", File.ReadAllText(legacy));
    }

    [Theory, InlineData(false), InlineData(true)]
    public void Existing_slots_with_different_or_extra_bytes_are_never_repaired_in_place(bool extra)
    {
        MakePackage();
        Prepare();
        var changed = Path.Combine(Slot, extra ? "unexpected.dll" : "AgentBridge.exe");
        File.WriteAllText(changed, "do not replace");
        Assert.Throws<InvalidDataException>(() => Prepare());
        Assert.Equal("do not replace", File.ReadAllText(changed));
        Assert.False(File.Exists(Path.Combine(Root, "active-slot.json")));
        Assert.False(Directory.Exists(Path.Combine(Root, "current")));
    }

    [Fact]
    public void Case_aliases_cannot_hide_a_missing_file_in_an_existing_slot()
    {
        MakePackage(extra: "lib/app/\u10D0");
        Prepare();
        File.Copy(Path.Combine(Slot, "\u10D0"), Path.Combine(Slot, "\u1C90"));
        File.Delete(Path.Combine(Slot, "dependency.dll"));
        Assert.Throws<InvalidDataException>(() => Prepare());
    }

    [Theory, InlineData("release.nuspec"), InlineData("lib/app/AgentBridge.deps.json"), InlineData("lib/app/agent-bridge-hostw.runtimeconfig.json")]
    public void Oversized_metadata_is_rejected_before_parsing(string name)
    {
        MakePackage();
        string text;
        using (var zip = ZipFile.OpenRead(Package))
        {
            using var reader = new StreamReader(zip.GetEntry(name)!.Open());
            text = reader.ReadToEnd();
        }
        ReplaceEntry(name, System.Text.Encoding.UTF8.GetBytes(text.PadRight(4 * 1024 * 1024 + 1)), payload: false);
        Assert.Matches("metadata|manifest", Assert.Throws<InvalidDataException>(() => Prepare()).Message);
        Assert.Empty(Directory.GetFileSystemEntries(Root));
    }

    void ReplaceEntry(string name, byte[] contents, bool payload = true)
    {
        if (payload) name = "lib/app/" + name;
        using var zip = ZipFile.Open(Package, ZipArchiveMode.Update);
        zip.GetEntry(name)!.Delete();
        using var output = zip.CreateEntry(name).Open();
        output.Write(contents);
    }

    const string Framework = "\"includedFrameworks\":[{\"name\":\"Microsoft.NETCore.App\",\"version\":\"10.0.0\"}]";
    [Theory, InlineData("AgentBridge", "not JSON"), InlineData("agent-bridge-host", "not JSON"), InlineData("agent-bridge-hostw", "not JSON")]
    [InlineData("AgentBridge", Framework + ",\"framework\":{}"), InlineData("agent-bridge-host", Framework + ",\"framework\":{}"), InlineData("agent-bridge-hostw", Framework + ",\"framework\":{}")]
    [InlineData("AgentBridge", Framework + ",\"frameworks\":[]"), InlineData("AgentBridge", ""), InlineData("AgentBridge", "\"includedFrameworks\":null"), InlineData("AgentBridge", """{"runtimeOptions":null}""")]
    [InlineData("AgentBridge", """{"runtimeOptions":{},"runtimeOptions":{"includedFrameworks":[{"name":"Microsoft.NETCore.App"}]}}""")]
    [InlineData("AgentBridge", Framework + "," + Framework), InlineData("AgentBridge", """ "includedFrameworks":[{"name":"Microsoft.NETCore.App"}] """), InlineData("AgentBridge", """ "includedFrameworks":[{"name":"Microsoft.NETCore.App","version":false}] """)]
    [InlineData("AgentBridge", """ "includedFrameworks":[{"name":"Microsoft.NETCore.App","version":"not-a-version"}] """), InlineData("agent-bridge-host", """ "includedFrameworks":[{"name":"Microsoft.NETCore.App","version":"10.0.0"},{"version":"10.0.0"}] """)]
    [InlineData("agent-bridge-hostw", Framework + ",\"additionalProbingPaths\":false"), InlineData("AgentBridge", Framework + ",\"additionalProbingPaths\":[\"ok\",false]"), InlineData("AgentBridge", """ "includedFrameworks":[{"name":"Microsoft.NETCore.App","version":"10.0.0"},{"name":"Microsoft.NETCore.App","version":"10.0.1"}] """)]
    [InlineData("agent-bridge-host", Framework + ",\"rollForward\":\"unknown\""), InlineData("agent-bridge-hostw", Framework + ",\"rollForward\":false"), InlineData("AgentBridge", Framework + ",\"configProperties\":[]"), InlineData("agent-bridge-host", Framework + ",\"tfm\":10")]
    [InlineData("agent-bridge-hostw", Framework + ",\"rollForward\":\"Minor\",\"applyPatches\":false"), InlineData("AgentBridge", Framework + ",\"rollForward\":\"Minor\",\"rollForwardOnNoCandidateFx\":1"), InlineData("AgentBridge", Framework + ",\"applyPatches\":1"), InlineData("agent-bridge-hostw", Framework + ",\"rollForwardOnNoCandidateFx\":2147483648")]
    public void Unbundled_runtime_configuration_must_be_valid_and_self_contained(string executable, string options)
    {
        MakePackage();
        var config = options.StartsWith('{') ? options : "{\"runtimeOptions\":{" + options + "}}";
        ReplaceEntry(executable + ".runtimeconfig.json", System.Text.Encoding.UTF8.GetBytes(config));
        var error = Record.Exception(() => Prepare());
        Assert.True(error is InvalidDataException or System.Text.Json.JsonException, error?.ToString() ?? "Invalid runtime configuration was accepted.");
        Assert.Empty(Directory.GetFileSystemEntries(Root));
    }

    [Theory, InlineData(false, false, "agent-bridge-hostw"), InlineData(true, false, "agent-bridge-hostw"), InlineData(true, true, "agent-bridge-hostw")]
    [InlineData(true, false, "AgentBridge"), InlineData(true, false, "agent-bridge-host"), InlineData(false, false, "AgentBridge"), InlineData(false, false, "agent-bridge-host")]
    public void Sidecars_cannot_override_an_executables_embedded_layout(bool bundled, bool incomplete, string executable)
    {
        MakePackage();
        var image = HostwBundleTests.Bundle(omit: incomplete ? "dependency.dll" : null);
        if (!bundled) BinaryPrimitives.WriteInt64LittleEndian(image.AsSpan(0x210), 0);
        ReplaceEntry(executable + ".exe", image);
        if (bundled) { Assert.Throws<InvalidDataException>(() => Prepare()); Assert.Empty(Directory.GetFileSystemEntries(Root)); }
        else { Prepare(); Assert.True(Directory.Exists(Slot)); }
    }

    [Fact]
    public void Required_archive_names_are_published_at_their_canonical_paths()
    {
        MakePackage(omit: "agent-bridge-host.exe", extra: "lib/app/Agent-Bridge-Host.exe");
        ReplaceEntry("Agent-Bridge-Host.exe", SidecarImage());
        ReplaceEntry("AgentBridge.deps.json", System.Text.Encoding.UTF8.GetBytes("""{"runtimeTarget":{"name":"net10/win-x64"},"targets":{"net10/win-x64":{"app/1.0":{"runtime":{"Agent-Bridge-Host.exe":{}}}}}}"""));
        ReplaceEntry("agent-bridge-hostw.deps.json", System.Text.Encoding.UTF8.GetBytes("""{"runtimeTarget":{"name":"net10/win-x64"},"targets":{"net10/win-x64":{"app/1.0":{"runtime":{"Dependency.dll":{}}}}}}"""));
        using (var zip = ZipFile.OpenRead(Package))
        {
            var required = SlotPreparation.Payload(zip, Version, static v => v).RequiredPaths;
            Assert.Contains("dependency.dll", required); Assert.Contains("Dependency.dll", required);
        }
        File.WriteAllText(Path.Combine(temp, "case-probe"), "");
        if (!File.Exists(Path.Combine(temp, "CASE-PROBE"))) { Assert.Throws<InvalidDataException>(() => Prepare()); return; }
        Prepare();
        Assert.Contains("agent-bridge-host.exe", Directory.GetFiles(Slot).Select(Path.GetFileName));
        Assert.Contains("dependency.dll", Directory.GetFiles(Slot).Select(Path.GetFileName));
        Assert.Equal(Prepare(), Prepare());
    }

    [Theory, InlineData("AgentBridge", false), InlineData("agent-bridge-host", false), InlineData("agent-bridge-hostw", false)]
    [InlineData("agent-bridge-injector", false), InlineData("agent-bridge-host-hook", false)]
    [InlineData("AgentBridge", true), InlineData("agent-bridge-host", true), InlineData("agent-bridge-hostw", true)]
    [InlineData("agent-bridge-injector", true), InlineData("agent-bridge-host-hook", true)]
    public void Sidecar_executables_require_matching_native_PE_headers(string executable, bool wrongArchitecture)
    {
        MakePackage();
        var image = wrongArchitecture ? SidecarImage() : "not an executable"u8.ToArray();
        if (wrongArchitecture) BinaryPrimitives.WriteUInt16LittleEndian(image.AsSpan(0x84), 0xAA64);
        ReplaceEntry(executable + ".exe", image);
        Assert.Contains("executable", Assert.Throws<InvalidDataException>(() => Prepare()).Message);
        Assert.False(Directory.Exists(Slot));
    }

    [Theory, InlineData("agent-bridge-host.exe", "Agent-Bridge-Host.exe"), InlineData("Assets/nested/resource.dat", "Assets/nested/Resource.dat")]
    public void Reuse_requires_the_canonical_paths_to_resolve_without_repair(string name, string renamed)
    {
        MakePackage();
        Prepare();
        var canonical = Path.Combine(Slot, name);
        var alias = Path.Combine(Slot, renamed);
        File.Move(canonical, canonical + ".moving");
        File.Move(canonical + ".moving", alias);
        if (File.Exists(canonical)) Prepare();
        else Assert.Throws<InvalidDataException>(() => Prepare());
        Assert.True(File.Exists(alias));
    }
}
