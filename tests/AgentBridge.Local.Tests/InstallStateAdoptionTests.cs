using System.Text.Json.Nodes;
using AgentBridge.Local.Updates;
using Xunit;

namespace AgentBridge.Local.Tests;

public sealed class InstallStateAdoptionTests : IDisposable
{
    readonly string root = Directory.CreateTempSubdirectory("install-adopt-").FullName;
    static readonly VersionRef V1 = Ref("0.1.1", 'a'), V2 = Ref("0.1.2", 'b'), V3 = Ref("0.1.3", 'c');

    public void Dispose() => Directory.Delete(root, recursive: true);

    static VersionRef Ref(string version, char fill) => new(version, $"slots/{version}-{new string(fill, 64)}", new string(fill, 64));
    string File(string name) => Path.Combine(root, name);
    void Record(string text) => System.IO.File.WriteAllText(File(InstallStateFile.FileName), text);
    string Full(VersionRef version) => Path.GetFullPath(Path.Combine(root, version.Folder));

    InstallState Written(InstallState? expected, InstallState next)
    {
        var (written, why) = InstallStateFile.Write(root, expected, next);
        Assert.True(written is not null, why);
        return written!;
    }

    // A version folder as preparation leaves it: the folder, and the verification SlotPointer keeps beside it.
    void Folder(VersionRef version, bool verified = true)
    {
        Directory.CreateDirectory(Full(version));
        if (verified) { System.IO.File.WriteAllText(Full(version) + ".verified.json", "{\"Target\":{}}"); }
    }

    // active-slot.json as SlotPointer writes it, with a member this reader has never heard of.
    void Pointer(VersionRef current, VersionRef? previous, long generation = 7)
    {
        static JsonNode Target(VersionRef v) => new JsonObject
        {
            ["Slot"] = new JsonObject
            {
                ["RelativePath"] = v.Folder.Replace('/', '\\'), ["Version"] = v.Version,
                ["Digest"] = new JsonObject { ["Algorithm"] = "SHA1", ["Hex"] = new string('0', 40) }, ["ManifestIdentity"] = v.Version,
            },
            ["Package"] = "packages/p.nupkg",
        };
        System.IO.File.WriteAllText(File(InstallStateFile.PointerFileName), new JsonObject
        { ["Current"] = Target(current), ["Previous"] = previous is null ? null : Target(previous), ["Generation"] = generation, ["Later"] = 1 }.ToJsonString());
    }

    [Fact]
    public void With_no_record_what_the_old_pointer_names_is_adopted_with_its_generation()
    {
        Folder(V3);   // a newer folder is not adopted over what the pointer says runs, nor forgotten: it is pending
        Pointer(V2, V1, generation: 7);
        var adopted = InstallStateFile.Adopt(root);
        Assert.Equal(new InstallState(V2, V1, V3, 7, []), adopted);
        Assert.Equal(7, Written(null, adopted!).Generation);
        Assert.True(System.IO.File.Exists(File("active-slot.json")));
    }

    [Fact]
    public void A_damaged_record_is_rebuilt_from_the_pointer_and_a_damaged_pointer_from_the_folders()
    {
        Record("{ damaged");
        Pointer(V2, null);
        Assert.Equal(V2, InstallStateFile.Adopt(root)!.Current);
        System.IO.File.WriteAllText(File("active-slot.json"), "{ damaged too");
        Folder(V1);
        Assert.Equal(new InstallState(V1), InstallStateFile.Adopt(root));
    }

    [Fact]
    public void With_no_record_and_no_pointer_the_verified_folders_are_adopted_newest_as_current()
    {
        Folder(V1); Folder(V2); Folder(V3, verified: false);   // an unverified folder is a prepare that did not finish
        Directory.CreateDirectory(Path.Combine(root, "slots", "not-a-version"));
        Assert.Equal(new InstallState(V2, V1), InstallStateFile.Adopt(root));
    }

    [Fact]
    public void A_folder_a_host_runs_from_is_current_and_a_newer_verified_one_is_pending()
    {
        Folder(V1); Folder(V2); Folder(V3);
        Assert.Equal(new InstallState(V2, V1, V3), InstallStateFile.Adopt(root, Full(V2)));
        Assert.Equal(new InstallState(V3, V2), InstallStateFile.Adopt(root, Path.Combine(root, "current")));
    }

    [Fact]
    public void With_a_record_exactly_current_previous_and_pending_are_named_and_never_current()
    {
        Directory.CreateDirectory(Path.Combine(root, "current"));
        Folder(Ref("0.1.9", 'd'));   // prepared, verified, and not named by the record
        Written(null, new(V2, V1, V3));
        Assert.Equal([Full(V2), Full(V1), Full(V3)], InstallStateFile.NamedFolders(root));
        var read = InstallStateFile.Read(root).State!;
        Written(read, read with { Previous = null, Pending = null });
        Assert.Equal([Full(V2)], InstallStateFile.NamedFolders(root));
    }

    [Fact]
    public void With_no_record_the_folders_named_are_the_old_pointers_and_never_current()
    {
        Directory.CreateDirectory(Path.Combine(root, "current"));
        Pointer(V2, V1);
        Assert.Equal([Full(V2), Full(V1)], InstallStateFile.NamedFolders(root));
    }

    [Fact]
    public void With_no_record_no_pointer_and_no_version_folder_the_only_folder_named_is_current()
    {
        Assert.Equal([Path.Combine(root, "current")], InstallStateFile.NamedFolders(root));
        Folder(V1);
        Assert.Equal([Full(V1)], InstallStateFile.NamedFolders(root));
    }

    [Fact]
    public void Adoption_never_goes_back_a_release_from_a_pointer_left_behind()
    {
        Folder(V1);
        Folder(V2);
        Folder(V3);
        Pointer(V2, V1, generation: 7);
        // A host proved to be serving from a newer verified folder: that is current, and the pointer's is previous.
        Assert.Equal(new InstallState(V3, V2, null, 7, []), InstallStateFile.Adopt(root, V3.Folder, runningServes: true, out _));
        // Running is not serving, and an older folder is not newer: the pointer's current stays current, and the newer
        // verified release is pending, never dropped, so a record rebuilt from this does not go back a release.
        var pointed = new InstallState(V2, V1, null, 7, []);
        Assert.Equal(pointed with { Pending = V3 }, InstallStateFile.Adopt(root, V3.Folder, runningServes: false, out _));
        Assert.Equal(pointed with { Pending = V3 }, InstallStateFile.Adopt(root, V3.Folder));
        Assert.Equal(pointed with { Pending = V3 }, InstallStateFile.Adopt(root, V1.Folder, runningServes: true, out _));
        Assert.Equal([Full(V2), Full(V1), Full(V3)], InstallStateFile.NamedFolders(root));
        // An unverified one is neither adopted nor pending: the pointer wins.
        System.IO.File.Delete(Full(V3) + ".verified.json");
        Assert.Equal(pointed, InstallStateFile.Adopt(root, V3.Folder, runningServes: true, out _));
        Assert.Equal(pointed, InstallStateFile.PointerNames(root));
        System.IO.File.WriteAllText(File("active-slot.json"), "[1, 2");
        Assert.Null(InstallStateFile.PointerNames(root));
    }

    [Fact]
    public void A_pointer_its_writer_would_refuse_is_salvaged_by_adoption_and_never_counts_as_aligned()
    {
        Folder(V1);
        // No generation, or a previous that names no slot: adoption keeps what it names, the planner sees no pointer.
        Pointer(V2, null, generation: 0);
        Assert.Equal(new InstallState(V2, null, null, 0, []), InstallStateFile.Adopt(root));
        Assert.Null(InstallStateFile.PointerNames(root));
        var text = System.IO.File.ReadAllText(File("active-slot.json"));
        System.IO.File.WriteAllText(File("active-slot.json"), text.Replace("\"Generation\":0", "\"Generation\":7").Replace("\"Previous\":null", "\"Previous\":{}"));
        Assert.Equal(new InstallState(V2, null, null, 7, []), InstallStateFile.Adopt(root));
        Assert.Null(InstallStateFile.PointerNames(root));
        // A member twice is damage, as SlotLayout.ActiveEntry and SlotPointer read it: the folders are looked at instead.
        System.IO.File.WriteAllText(File("active-slot.json"), text.Replace("\"Generation\":0", "\"Generation\":7,\"Generation\":8"));
        Assert.Equal(new InstallState(V1), InstallStateFile.Adopt(root));
        Assert.Null(InstallStateFile.PointerNames(root));
    }

    [Fact]
    public void A_folder_scan_that_fails_keeps_what_the_pointer_names_and_says_so()
    {
        Folder(V1);
        Pointer(V2, V1, generation: 7);
        Assert.Equal(new InstallState(V2, V1, null, 7, []), InstallStateFile.Adopt(root, "slots/bad\0name", out var why));
        Assert.Equal("the version folders cannot be read (ArgumentException); the pointer's answer is kept", why);
    }

    [Fact]
    public void More_folders_than_are_looked_at_never_costs_the_running_one_or_the_newest()
    {
        // 300 folders; the one a host runs from and the newest both come last by name.
        for (var i = 1; i <= 298; i++) { Folder(Ref($"0.0.{i}", 'a')); }
        var running = Ref("8.0.0", 'b');
        var newest = Ref("9.0.0", 'c');
        Folder(running);
        Folder(newest);
        var adopted = InstallStateFile.Adopt(root, running.Folder, out var why);
        Assert.Equal(new InstallState(running, Ref("0.0.298", 'a'), newest), adopted);
        Assert.Equal("more than 256 verified version folders; the oldest are ignored", why);
        // With no host seen the newest is current; and a host on a folder older than every one kept is still found.
        Assert.Equal(new InstallState(newest, running), InstallStateFile.Adopt(root));
        Assert.Equal(Ref("0.0.1", 'a'), InstallStateFile.Adopt(root, Ref("0.0.1", 'a').Folder)!.Current);
        Assert.Equal([Full(newest), Full(running)], InstallStateFile.NamedFolders(root));
    }

    [Fact]
    public void A_full_cap_of_newer_releases_never_costs_the_release_to_go_back_to()
    {
        // #8514 review: the host runs 1.0.0, 0.9.0 is the only older release, and 256 newer ones fill the cap.
        var running = Ref("1.0.0", 'b');
        var older = Ref("0.9.0", 'a');
        Folder(running);
        Folder(older);
        for (var i = 1; i <= 256; i++) { Folder(Ref($"2.0.{i}", 'c')); }
        var adopted = InstallStateFile.Adopt(root, running.Folder, out var why);
        Assert.Equal(running, adopted!.Current);
        Assert.Equal(older, adopted.Previous);
        Assert.Equal(Ref("2.0.256", 'c'), adopted.Pending);
        Assert.Equal("more than 256 verified version folders; the oldest are ignored", why);
    }

    [Fact]
    public void A_listing_cut_short_still_finds_the_running_folder_and_says_it_was_cut()
    {
        // #8514 review: names past the listing's bound are never read, so the running folder is looked at by name. With no
        // name listed at all (the order a listing comes in is the file system's), only that look can find it.
        for (var i = 1; i <= 12; i++) { Folder(Ref($"0.0.{i}", 'a'), verified: false); }
        var running = Ref("8.0.0", 'b');
        Folder(running);
        var adopted = InstallStateFile.Adopt(root, running.Folder, out var why, listed: 0);
        Assert.Equal(running, adopted?.Current);
        Assert.Equal("more than 0 names in slots; the rest were not looked at", why);
        // With no host seen, nothing verified was read: no answer, and the reason is given.
        Assert.Null(InstallStateFile.Adopt(root, null, out why, listed: 0));
        Assert.Equal("more than 0 names in slots; the rest were not looked at", why);
    }

    [Fact]
    public void Newer_folders_that_never_verified_do_not_push_the_verified_releases_out()
    {
        // A stuck download or a half-finished Prepare can leave any number of well-named folders above the real ones.
        Folder(V1); Folder(V2);
        for (var i = 1; i <= 300; i++) { Folder(Ref($"1.0.{i}", 'e'), verified: false); }
        Assert.Equal(new InstallState(V2, V1), InstallStateFile.Adopt(root, null, out var why));
        Assert.Null(why);
        Assert.Equal([Full(V2), Full(V1)], InstallStateFile.NamedFolders(root));
    }

    // A junction where a link cannot be made without rights (Windows without developer mode).
    static void Link(string link, string target)
    {
        try { Directory.CreateSymbolicLink(link, target); }
        catch (Exception e) when (OperatingSystem.IsWindows() && e is IOException or UnauthorizedAccessException)
        {
            using var made = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("cmd.exe", $"/c mklink /J \"{link}\" \"{target}\"")
                { CreateNoWindow = true, UseShellExecute = false, RedirectStandardOutput = true })!;
            made.WaitForExit();
        }
        Assert.True(Directory.Exists(link), "the test could not make a link");
    }

    [Fact]
    public void A_link_below_the_root_is_not_followed_and_one_above_it_changes_nothing()
    {
        var elsewhere = Directory.CreateDirectory(Path.Combine(root, "elsewhere")).FullName;
        Directory.CreateDirectory(Path.Combine(elsewhere, V3.Folder["slots/".Length..]));
        System.IO.File.WriteAllText(Path.Combine(elsewhere, V3.Folder["slots/".Length..] + ".verified.json"), "{}");
        var install = Directory.CreateDirectory(Path.Combine(root, "install")).FullName;
        Link(Path.Combine(install, "slots"), elsewhere);
        Assert.Null(InstallStateFile.Adopt(install));
        // Nothing is named, not even current\: where the version folders are is not known (#8405's condition).
        Assert.Empty(InstallStateFile.NamedFolders(install, out var why));
        Assert.Equal(InstallStateFile.SlotsAreLinked, why);

        // The whole installation reached through a link (a redirected profile folder) reads and writes as any other.
        Folder(V1);
        var through = Path.Combine(elsewhere, "redirected");
        Link(through, root);
        Assert.Equal(new InstallState(V1), InstallStateFile.Adopt(through));
        Assert.NotNull(InstallStateFile.Write(through, null, new(V1)).Written);
        Assert.Equal(StateRead.Ok, InstallStateFile.Read(through).Read);
        Directory.Delete(through);
        Directory.Delete(Path.Combine(install, "slots"));
    }

    [Fact]
    public void A_damaged_record_and_pointer_with_no_verified_folder_name_only_current_and_nothing_throws()
    {
        Record("{ damaged");
        System.IO.File.WriteAllText(File("active-slot.json"), "[1, 2");
        Folder(V1, verified: false);
        Assert.Null(InstallStateFile.Adopt(root));
        Assert.Equal([Path.Combine(root, "current")], InstallStateFile.NamedFolders(root));
        var nowhere = Path.Combine(root, "gone", "deeper");
        Assert.Null(InstallStateFile.Adopt(nowhere));
        Assert.Equal([Path.Combine(nowhere, "current")], InstallStateFile.NamedFolders(nowhere));
    }
}
