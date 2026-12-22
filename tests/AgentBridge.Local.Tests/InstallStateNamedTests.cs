using System.Text.Json.Nodes;
using AgentBridge.Local.Updates;
using Xunit;

namespace AgentBridge.Local.Tests;

// What must hold before the host's caller check (#8405) trusts the named folders: a folder is only ever
// slots/<version>-<sha256>, a linked slots\ names nothing, and an image counts by where it finally is.
public sealed class InstallStateNamedTests : IDisposable
{
    readonly string root = Directory.CreateTempSubdirectory("install-named-").FullName;
    static readonly string Sha = new('a', 64);
    static readonly VersionRef V1 = Ref("0.1.1", 'a'), V2 = Ref("0.1.2", 'b');

    public void Dispose() => Directory.Delete(root, recursive: true);

    static VersionRef Ref(string version, char fill) => new(version, $"slots/{version}-{new string(fill, 64)}", new string(fill, 64));
    string Full(VersionRef version) => Path.Combine(root, "slots", version.Folder["slots/".Length..]);

    // A program in a folder, and the folder's kept verification beside it as SlotPointer.Remember writes one.
    string Program(string folder, string name = "AgentBridge.exe", string? keptHash = null)
    {
        Directory.CreateDirectory(folder);
        var program = Path.Combine(folder, name);
        File.WriteAllText(program, "program");
        var files = new JsonArray([.. Directory.EnumerateFiles(folder, "*", SearchOption.AllDirectories).Select(f => (JsonNode)new JsonObject
        {
            ["Name"] = Path.GetRelativePath(folder, f).Replace('\\', '/'), ["Length"] = new FileInfo(f).Length,
            ["Sha256"] = keptHash ?? Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(File.ReadAllBytes(f))),
        })]);
        File.WriteAllText(folder + ".verified.json", new JsonObject
        {
            ["Target"] = new JsonObject { ["Slot"] = new JsonObject { ["RelativePath"] = "slots\\" + Path.GetFileName(folder) }, ["Package"] = "packages/p.nupkg" },
            ["PackageLength"] = 9, ["Files"] = files, ["Required"] = new JsonArray(),
        }.ToJsonString());
        return program;
    }

    void Record(params VersionRef[] named) =>
        Assert.NotNull(InstallStateFile.Write(root, null, new(named[0], named.ElementAtOrDefault(1), named.ElementAtOrDefault(2))).Written);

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

    [Theory]
    [InlineData("0.1.1", "current/x")]
    [InlineData("0.1.1", "current")]
    [InlineData("0.1.1", "slots/..")]
    [InlineData("0.1.1", "slots/x")]
    [InlineData("0.1.1", "elsewhere/0.1.1-SHA")]
    [InlineData("0.1.1", "Slots/0.1.1-SHA")]
    [InlineData("0.1.1", "slots/0.1.1-SHA/deeper")]
    [InlineData("0.1.1", "slots/0.1.1-SHA/")]
    [InlineData("0.1.1", "slots/0.1.1-SHA-evil")]
    [InlineData("0.1.1", "slots/0.1.2-SHA")]
    [InlineData("0.1.1", "slots/0.1.1-" + "bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb")]
    [InlineData("0.1.1", "slots\\0.1.1-SHA")]
    [InlineData("0.1.1", "../slots/0.1.1-SHA")]
    [InlineData("0.1.1", " slots/0.1.1-SHA")]
    [InlineData("0.1.1/..", "slots/0.1.1/..-SHA")]
    [InlineData("..", "slots/..-SHA")]
    public void Only_slots_version_sha256_is_a_version_folder(string version, string folder)
    {
        var reference = new VersionRef(version, folder.Replace("SHA", Sha), Sha);
        Assert.False(reference.Valid);
        Assert.Null(InstallStateFile.Write(root, null, new(reference)).Written);
        File.WriteAllText(Path.Combine(root, "state.json"), new JsonObject
        {
            ["Current"] = new JsonObject { ["Version"] = version, ["Folder"] = reference.Folder, ["PackageSha256"] = Sha }, ["Generation"] = 1,
        }.ToJsonString());
        Assert.Equal(StateRead.Damaged, InstallStateFile.Read(root).Read);
        Assert.Equal([Path.Combine(root, "current")], InstallStateFile.NamedFolders(root));
    }

    [Fact]
    public void The_folder_preparation_makes_is_a_version_folder_whatever_its_case()
    {
        Assert.True(V1.Valid);
        Assert.True(new VersionRef("0.1.1-RC.1", $"slots/0.1.1-rc.1-{Sha}", Sha.ToUpperInvariant()).Valid);
        Assert.Equal(V1, VersionRef.FromFolderName(V1.Folder["slots/".Length..]));
    }

    [Fact]
    public void With_slots_a_link_the_record_the_pointer_and_the_folders_name_nothing_and_say_why()
    {
        var elsewhere = Directory.CreateDirectory(Path.Combine(root, "elsewhere")).FullName;
        var program = Program(Path.Combine(elsewhere, V1.Folder["slots/".Length..]));
        var install = Directory.CreateDirectory(Path.Combine(root, "install")).FullName;
        Assert.NotNull(InstallStateFile.Write(install, null, new(V1)).Written);
        File.WriteAllText(Path.Combine(install, "active-slot.json"), new JsonObject
        {
            ["Current"] = new JsonObject { ["Slot"] = new JsonObject { ["RelativePath"] = V1.Folder, ["Version"] = V1.Version } }, ["Generation"] = 3,
        }.ToJsonString());
        Assert.Equal(new InstallState(V1, null, null, 3, []), InstallStateFile.Adopt(install));
        Link(Path.Combine(install, "slots"), elsewhere);
        try
        {
            var read = InstallStateFile.Read(install);
            Assert.Equal((StateRead.Damaged, InstallStateFile.SlotsAreLinked), (read.Read, read.Why));
            Assert.Null(InstallStateFile.Adopt(install));
            Assert.Empty(InstallStateFile.NamedFolders(install, out var why));
            Assert.Equal(InstallStateFile.SlotsAreLinked, why);
            Assert.False(InstallStateFile.InNamedFolder(install, Path.Combine(install, "slots", Path.GetFileName(Path.GetDirectoryName(program)!), "AgentBridge.exe"), out why));
            Assert.Equal(InstallStateFile.SlotsAreLinked, why);
        }
        finally { Directory.Delete(Path.Combine(install, "slots")); }
    }

    [Fact]
    public void An_image_counts_only_when_it_is_really_below_a_named_folder()
    {
        var ours = Program(Full(V1));
        Directory.CreateDirectory(Path.Combine(Full(V1), "runtime"));
        File.WriteAllText(Path.Combine(Full(V1), "runtime", "tool.exe"), "tool");
        Program(Full(V1), "other.exe");
        var deeper = Path.Combine(Full(V1), "runtime", "tool.exe");
        var sibling = Program(Full(V1) + "-evil");
        // The same bytes as a verified file, in a folder whose name only begins with the named one's.
        var beginsAlike = Path.Combine(Directory.CreateDirectory(Full(V1) + "Xruntime").FullName, "tool.exe");
        File.WriteAllText(beginsAlike, "tool");
        var unnamed = Program(Full(V2));
        var old = Program(Path.Combine(root, "current"));
        var beside = Path.Combine(root, "AgentBridge.exe");
        File.WriteAllText(beside, "program");
        Record(V1);

        Assert.True(InstallStateFile.InNamedFolder(root, ours, out var why), why);
        Assert.Null(why);
        Assert.True(InstallStateFile.InNamedFolder(root, deeper, out why), why);
        // No prefix trick, no folder the record does not name, and never current\ once anything else is named.
        foreach (var image in new[] { sibling, beginsAlike, unnamed, old, beside, Full(V1), Path.Combine(Full(V1), "runtime"), Path.Combine(Full(V1), "missing.exe"),
            Path.Combine(Full(V1), "..", Path.GetFileName(Full(V1)) + "-evil", "AgentBridge.exe"), "AgentBridge.exe", "" })
        {
            Assert.False(InstallStateFile.InNamedFolder(root, image, out why), image);
            Assert.False(string.IsNullOrWhiteSpace(why));
        }
        // The file system's own rule for case decides, not the text.
        Assert.Equal(!OperatingSystem.IsLinux(), InstallStateFile.InNamedFolder(root, ours.ToUpperInvariant(), out _));
    }

    [Fact]
    public void Current_is_named_only_while_there_is_nothing_else_to_name_and_is_never_accepted_unverified()
    {
        var old = Program(Path.Combine(root, "current"));
        Assert.Equal([Path.Combine(root, "current")], InstallStateFile.NamedFolders(root));
        // Named is not verified: current\ has no kept verification (the file beside it is not one this reads).
        Assert.False(InstallStateFile.InNamedFolder(root, old, out var why));
        Assert.Contains("no kept verification", why);
        Program(Full(V1));
        Assert.Equal([Full(V1)], InstallStateFile.NamedFolders(root));
        Assert.False(InstallStateFile.InNamedFolder(root, old, out _));
    }

    [Theory]
    [InlineData("missing")]
    [InlineData("damaged")]
    [InlineData("another folder's")]
    [InlineData("image changed, same length")]
    [InlineData("image not listed")]
    [InlineData("another file gone")]
    [InlineData("another file's length changed")]
    [InlineData("another file's digest not hex")]
    public void A_named_folder_whose_kept_verification_is_missing_or_fails_is_not_accepted(string fault)
    {
        Program(Full(V1), "other.dll");
        var ours = Program(Full(V1));
        Record(V1);
        Assert.True(InstallStateFile.InNamedFolder(root, ours, out var why), why);
        var kept = Full(V1) + ".verified.json";
        switch (fault)
        {
            case "missing": File.Delete(kept); break;
            case "damaged": File.WriteAllText(kept, "{\"Target\":{}}"); break;
            case "another folder's": File.WriteAllText(kept, File.ReadAllText(kept).Replace(Path.GetFileName(Full(V1)), Path.GetFileName(Full(V2)))); break;
            case "image changed, same length": File.WriteAllText(ours, "PROGRAM"); break;
            case "image not listed": File.WriteAllText(ours = Path.Combine(Full(V1), "planted.exe"), "program"); break;
            case "another file gone": File.Delete(Path.Combine(Full(V1), "other.dll")); break;
            case "another file's length changed": File.WriteAllText(Path.Combine(Full(V1), "other.dll"), "longer than it was"); break;
            case "another file's digest not hex":
                var json = JsonNode.Parse(File.ReadAllText(kept))!;
                json["Files"]!.AsArray().Single(f => (string?)f!["Name"] == "other.dll")!["Sha256"] = new string('z', 64);
                File.WriteAllText(kept, json.ToJsonString());
                break;
        }
        Assert.False(InstallStateFile.InNamedFolder(root, ours, out why));
        Assert.False(string.IsNullOrWhiteSpace(why));
        // Which folders are named is another question, with the same answer as before.
        Assert.Equal([Full(V1)], InstallStateFile.NamedFolders(root));
    }

    // Process: on Windows the folder is made case-sensitive with fsutil.exe (quality/catalog.yml, test categories).
    [Fact, Trait("Category", "Process")]
    public void A_file_that_differs_from_a_verified_one_only_by_case_is_judged_by_its_own_bytes()
    {
        // A folder that tells case apart: always so on Linux, and on Windows by NTFS's per-folder case sensitivity.
        // A setup that cannot make one fails here, never passes without the security assertions below.
        var folder = Directory.CreateDirectory(Full(V1)).FullName;
        if (OperatingSystem.IsWindows())
        {
            using var made = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("fsutil.exe", $"file setCaseSensitiveInfo \"{folder}\" enable")
                { CreateNoWindow = true, UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true })!;
            var said = made.StandardOutput.ReadToEnd() + made.StandardError.ReadToEnd();
            made.WaitForExit();
            Assert.True(made.ExitCode == 0, $"fsutil could not make {folder} case-sensitive (exit {made.ExitCode}): {said.Trim()}");
        }
        var ours = Program(folder);
        var planted = Path.Combine(folder, "agentbridge.exe");
        File.WriteAllText(planted, "PROGRAM");
        Assert.True(File.ReadAllText(ours) == "program", $"{folder} does not tell case apart, so the planted file replaced the genuine one");
        Record(V1);

        Assert.True(InstallStateFile.InNamedFolder(root, ours, out var why), why);
        // Same length, a name the kept verification lists in another case: the planted file's own bytes are hashed, not the genuine file's.
        Assert.False(InstallStateFile.InNamedFolder(root, planted, out why));
        // Where names are told apart by case (Linux), the planted name is simply not listed; elsewhere it is, and its bytes differ.
        Assert.Contains(OperatingSystem.IsLinux() ? "agentbridge.exe is not a file of the verified folder" : "not the file that was verified", why);
    }

    // #8563 review: where an open image is must be asked of the open file, so a name swapped after the open cannot
    // point the place at one file while the bytes hashed are another's.
    [Fact]
    public void The_place_of_an_open_image_is_where_that_file_is_even_after_its_name_is_reused()
    {
        var folder = Directory.CreateDirectory(Path.Combine(root, "moved")).FullName;
        var first = Path.Combine(folder, "first.exe");
        var moved = Path.Combine(folder, "moved.exe");
        File.WriteAllText(first, "program");
        using var open = new FileStream(first, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
        File.Move(first, moved);
        File.WriteAllText(first, "decoy");

        var place = InstallStateFile.Final(open);

        Assert.NotNull(place);
        Assert.EndsWith(Path.DirectorySeparatorChar + "moved.exe", place);
    }

    [Fact]
    public async Task A_fifo_is_refused_without_waiting_for_a_writer()
    {
        // Windows has no FIFO in its file system; elsewhere, opening one for reading used to wait for a writer forever.
        if (OperatingSystem.IsWindows()) { return; }
        Program(Full(V1));
        Record(V1);
        var outside = Path.Combine(Directory.CreateDirectory(Path.Combine(root, "outside")).FullName, "fifo");
        var inside = Path.Combine(Full(V1), "fifo");
        foreach (var fifo in new[] { outside, inside })
        {
            Assert.Equal(0, mkfifo(fifo, 0x180));
            string? why = null;
            var judged = Task.Run(() => InstallStateFile.InNamedFolder(root, fifo, out why));
            Assert.True(await Task.WhenAny(judged, Task.Delay(TimeSpan.FromSeconds(10))) == judged, $"{fifo} hung waiting for a writer");
            Assert.False(await judged, why);
        }
    }

    [System.Runtime.InteropServices.DllImport("libc", SetLastError = true)]
    static extern int mkfifo(string path, uint mode);

    [Fact]
    public void Links_are_followed_to_where_the_image_finally_is()
    {
        var ours = Program(Full(V1));
        var outside = Directory.CreateDirectory(Path.Combine(root, "outside")).FullName;
        var planted = Program(Path.Combine(outside, "planted"));
        Record(V1, V2);
        // A named folder that is a link to somewhere else is not named, and a program reached through it does not count.
        Link(Full(V2), Path.GetDirectoryName(planted)!);
        // A way round to the real folder counts: it is the same file.
        Link(Path.Combine(outside, "round"), Full(V1));
        // The whole installation reached through a link (a redirected profile folder) is still this installation.
        var through = Path.Combine(outside, "redirected");
        Link(through, root);
        try
        {
            Assert.Equal([Full(V1)], InstallStateFile.NamedFolders(root, out var why));
            Assert.Contains("link", why);
            Assert.False(InstallStateFile.InNamedFolder(root, Path.Combine(Full(V2), "AgentBridge.exe"), out _));
            Assert.False(InstallStateFile.InNamedFolder(root, planted, out _));
            Assert.True(InstallStateFile.InNamedFolder(root, Path.Combine(outside, "round", "AgentBridge.exe"), out why), why);
            Assert.True(InstallStateFile.InNamedFolder(through, Path.Combine(through, V1.Folder.Replace('/', Path.DirectorySeparatorChar), "AgentBridge.exe"), out why), why);
            Assert.True(InstallStateFile.InNamedFolder(through, ours, out why), why);
        }
        finally
        {
            foreach (var link in new[] { Full(V2), Path.Combine(outside, "round"), through }) { Directory.Delete(link); }
        }
    }

    // Where ".." is taken away before links are followed (Unix), round/../AgentBridge.exe is the named folder's only by its
    // text: really it is the file beside wherever round leads. No path with a "." or ".." in it is taken at its word.
    [Fact]
    public void An_image_path_that_goes_back_up_through_a_link_does_not_count()
    {
        var ours = Program(Full(V1));
        Record(V1);
        var outside = Directory.CreateDirectory(Path.Combine(root, "outside", "runtime")).FullName;
        File.WriteAllText(Path.Combine(root, "outside", "AgentBridge.exe"), "program");
        var round = Path.Combine(Full(V1), "round");
        Link(round, outside);
        try
        {
            Assert.True(InstallStateFile.InNamedFolder(root, ours, out var why), why);
            foreach (var image in new[] { Path.Combine(round, "..", "AgentBridge.exe"), Path.Combine(Full(V1), ".", "AgentBridge.exe") })
            {
                Assert.False(InstallStateFile.InNamedFolder(root, image, out why), image);
                Assert.Contains("\".", why);
            }
        }
        finally { Directory.Delete(round); }
    }

    [Fact]
    public void A_listed_file_reached_through_a_link_below_the_folder_does_not_count()
    {
        var runtime = Directory.CreateDirectory(Path.Combine(Full(V1), "runtime")).FullName;
        File.WriteAllText(Path.Combine(runtime, "AgentBridge.dll"), "runtime");
        var ours = Program(Full(V1));
        Record(V1);
        Assert.True(InstallStateFile.InNamedFolder(root, ours, out var why), why);
        var elsewhere = Directory.CreateDirectory(Path.Combine(root, "outside", "runtime")).FullName;
        File.WriteAllText(Path.Combine(elsewhere, "AgentBridge.dll"), "RUNTIME");
        Directory.Delete(runtime, recursive: true);
        Link(runtime, elsewhere);
        try
        {
            Assert.False(InstallStateFile.InNamedFolder(root, ours, out why));
            Assert.Equal("runtime/AgentBridge.dll is below a link", why);
        }
        finally { Directory.Delete(runtime); }
    }

    [Fact]
    public void A_name_that_differs_only_in_case_is_the_listed_file_only_where_the_file_system_says_so()
    {
        var ours = Program(Full(V1));
        Record(V1);
        var other = Path.Combine(Full(V1), "agentbridge.exe");
        bool Kept(string path, string name, out string? why)
        {
            using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
            return KeptVerification.Matches(root, V1, name, file, out why);
        }
        if (File.Exists(other))
        {
            // Case-insensitive: one file, by either name.
            Assert.True(Kept(other, "agentbridge.exe", out var why), why);
            return;
        }
        // Case-sensitive: a second file of the same length beside the verified one is not it.
        File.WriteAllText(other, "PROGRAM");
        Assert.True(InstallStateFile.InNamedFolder(root, ours, out var said), said);
        Assert.False(InstallStateFile.InNamedFolder(root, other, out said));
        Assert.False(Kept(other, "agentbridge.exe", out _));
        Assert.False(Kept(Path.Combine(Full(V1), "AgentBridge.exe"), "x\\AgentBridge.exe", out _));
    }
}
