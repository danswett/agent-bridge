using System.Text.Json.Nodes;
using AgentBridge.Local.Updates;
using Xunit;

namespace AgentBridge.Local.Tests;

public sealed class InstallStateTests : IDisposable
{
    readonly string root = Directory.CreateTempSubdirectory("install-state-").FullName;
    static readonly DateTimeOffset Now = new(2026, 12, 18, 12, 0, 0, TimeSpan.Zero);
    static readonly VersionRef V1 = Ref("0.1.1", 'a'), V2 = Ref("0.1.2", 'b'), V3 = Ref("0.1.3", 'c');

    public void Dispose() => Directory.Delete(root, recursive: true);

    static VersionRef Ref(string version, char fill) => new(version, $"slots/{version}-{new string(fill, 64)}", new string(fill, 64));
    string File(string name) => Path.Combine(root, name);
    void Record(string text) => System.IO.File.WriteAllText(File(InstallStateFile.FileName), text);

    InstallState Written(InstallState? expected, InstallState next, Action<string>? at = null)
    {
        var (written, why) = InstallStateFile.Write(root, expected, next, at);
        Assert.True(written is not null, why);
        return written!;
    }

    [Fact]
    public void A_record_written_is_read_back_the_same()
    {
        var written = Written(null, new InstallState(V2, V1, V3).WithFailedProof("0.1.3", Now));
        var read = InstallStateFile.Read(root);
        Assert.Equal(StateRead.Ok, read.Read);
        Assert.Equal(written, read.State);
        Assert.Equal((V2, V1, V3, 1L), (read.State!.Current, read.State.Previous, read.State.Pending, read.State.Generation));
        Assert.Equal(new FailedProof("0.1.3", 1, Now), Assert.Single(read.State.FailedProofs));
        Assert.Empty(Directory.GetFiles(root, "*.tmp"));
    }

    [Fact]
    public void Members_this_release_does_not_know_are_ignored_on_read_and_kept_on_write()
    {
        Written(null, new(V1));
        var json = JsonNode.Parse(System.IO.File.ReadAllText(File("state.json")))!.AsObject();
        json["FromALaterRelease"] = new JsonObject { ["Kept"] = true };
        json["Current"]!["AlsoNew"] = 5;
        Record(json.ToJsonString());

        var read = InstallStateFile.Read(root);
        Assert.Equal(StateRead.Ok, read.Read);
        Assert.Equal(V1, read.State!.Current);

        Written(read.State, read.State with { Pending = V2 });
        var after = JsonNode.Parse(System.IO.File.ReadAllText(File("state.json")))!;
        Assert.True((bool)after["FromALaterRelease"]!["Kept"]!);
        Assert.Equal(V2, InstallStateFile.Read(root).State!.Pending);
    }

    [Theory]
    [InlineData("")]
    [InlineData("not json")]
    [InlineData("[]")]
    [InlineData("{}")]
    [InlineData("{\"Current\":null,\"Generation\":1}")]
    [InlineData("{\"Current\":{\"Version\":\"0.1.1\",\"Folder\":\"slots/../../elsewhere\",\"PackageSha256\":\"SHA\"},\"Generation\":1}")]
    [InlineData("{\"Current\":{\"Version\":\"0.1.1\",\"Folder\":\"slots/..\",\"PackageSha256\":\"SHA\"},\"Generation\":1}")]
    [InlineData("{\"Current\":{\"Version\":\"0.1.1\",\"Folder\":\"current\",\"PackageSha256\":\"SHA\"},\"Generation\":1}")]
    [InlineData("{\"Current\":{\"Version\":\"0.1.1\",\"Folder\":\"C:/slots/x\",\"PackageSha256\":\"SHA\"},\"Generation\":1}")]
    [InlineData("{\"Current\":{\"Version\":\"one\",\"Folder\":\"slots/one-SHA\",\"PackageSha256\":\"SHA\"},\"Generation\":1}")]
    [InlineData("{\"Current\":{\"Version\":\"0.1.1\",\"Folder\":\"slots/0.1.1-SHA\",\"PackageSha256\":\"SHA\"},\"Generation\":0}")]
    [InlineData("{\"Current\":{\"Version\":\"0.1.1\",\"Folder\":\"slots/0.1.1-SHA\",\"PackageSha256\":\"SHA\"},\"Generation\":1,\"Pending\":7}")]
    [InlineData("{\"Current\":{\"Version\":\"0.1.1\",\"Folder\":\"slots/0.1.1-SHA\",\"PackageSha256\":\"SHA\"},\"Generation\":1,\"Previous\":{}}")]
    [InlineData("{\"Current\":{\"Version\":\"0.1.1\",\"Folder\":\"slots/0.1.1-SHA\",\"PackageSha256\":\"SHA\"}")]
    public void A_damaged_record_reads_as_damaged_with_a_reason_and_is_never_an_exception(string text)
    {
        Record(text.Replace("SHA", new string('a', 64)));
        var read = InstallStateFile.Read(root);
        Assert.Equal(StateRead.Damaged, read.Read);
        Assert.Null(read.State);
        Assert.False(string.IsNullOrWhiteSpace(read.Why));
        // Damaged is where a rebuild starts: the next record goes over it.
        Assert.Equal(V1, Written(null, new(V1)).Current);
        Assert.Equal(StateRead.Ok, InstallStateFile.Read(root).Read);
    }

    [Fact]
    public void A_record_over_the_size_limit_is_damaged_however_well_formed()
    {
        Written(null, new(V1));
        var json = JsonNode.Parse(System.IO.File.ReadAllText(File("state.json")))!.AsObject();
        json["Padding"] = new string('x', InstallStateFile.Limit);
        Record(json.ToJsonString());
        var read = InstallStateFile.Read(root);
        Assert.Equal(StateRead.Damaged, read.Read);
        Assert.Contains("size", read.Why);
    }

    [Fact]
    public void A_missing_root_or_record_is_missing_and_nothing_throws()
    {
        Assert.Equal(new StateResult(StateRead.Missing, null, null), InstallStateFile.Read(root));
        var nowhere = Path.Combine(root, "gone", "deeper");
        Assert.Equal(StateRead.Missing, InstallStateFile.Read(nowhere).Read);
        Assert.Null(InstallStateFile.Write(nowhere, null, new(V1)).Written);
    }

    [Fact]
    public void A_write_interrupted_before_the_replace_leaves_the_old_record_whole()
    {
        var old = Written(null, new(V1));
        var before = System.IO.File.ReadAllBytes(File("state.json"));
        // The new bytes are already durable in their temporary file when the writer dies.
        Assert.Throws<OperationCanceledException>(() => InstallStateFile.Write(root, old, old with { Pending = V2 },
            at => { if (at == "staged") { Assert.Single(Directory.GetFiles(root, "*.tmp")); throw new OperationCanceledException("power cut"); } }));
        Assert.Equal(before, System.IO.File.ReadAllBytes(File("state.json")));
        Assert.Equal(old, InstallStateFile.Read(root).State);
        // And the writer that comes back is not held by anything the dead one left.
        Assert.Equal(V2, Written(old, old with { Pending = V2 }).Pending);
    }

    // The lock is opened to be created and written, so a link standing there would have a file made, or held, wherever
    // it points. It is refused as a link at the record's own path is.
    [Fact]
    public void A_link_where_the_lock_should_be_is_not_followed_and_nothing_is_written()
    {
        var elsewhere = Directory.CreateDirectory(Path.Combine(root, "elsewhere")).FullName;
        LinkAt(File(".state.lock"), Path.Combine(elsewhere, "taken"));

        var (written, why) = InstallStateFile.Write(root, null, new(V1));
        Assert.Null(written);
        Assert.Equal("a link is in the lock's path", why);
        Assert.Empty(Directory.GetFiles(elsewhere));
        Assert.Equal(StateRead.Missing, InstallStateFile.Read(root).Read);
    }

    // A link put there after the writer's own look (the lock taken straight away here) is opened as the link itself:
    // the lock is not taken, and nothing is made where the link points.
    [Fact]
    public void A_link_put_at_the_lock_after_the_look_is_not_opened_through()
    {
        var elsewhere = Directory.CreateDirectory(Path.Combine(root, "elsewhere")).FullName;
        var target = Path.Combine(elsewhere, "taken");
        var junction = LinkAt(File(".state.lock"), target);

        using (var held = InstallStateFile.Lock(root)) { Assert.Null(held); }
        Assert.Equal(junction, System.IO.File.Exists(target) || Directory.Exists(target));
        Assert.Empty(Directory.GetFiles(elsewhere));
    }

    // A lock another writer holds is waited for, not given up on at once.
    [Fact]
    public void A_held_lock_is_taken_once_the_other_writer_lets_go()
    {
        var first = InstallStateFile.Lock(root);
        Assert.NotNull(first);
        using var letGo = new Timer(_ => first.Dispose(), null, 200, Timeout.Infinite);
        using var second = InstallStateFile.Lock(root);
        Assert.NotNull(second);
    }

    // A look at the opened handle that throws (a device such as NUL answers GetAttributes so) lets the handle go at
    // once: left to the GC, it would hold the lock against every writer after it.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void A_handle_whose_look_throws_is_let_go_at_once(bool io)
    {
        if (!OperatingSystem.IsWindows()) { return; }
        Assert.Null(InstallStateFile.Lock(root, _ => throw (io ? new IOException("probe") : new UnauthorizedAccessException("probe"))));
        using var after = new FileStream(File(".state.lock"), FileMode.Open, FileAccess.ReadWrite, FileShare.None);
    }
    // A file link to `target` (which is not made), or a junction to it where a link cannot be made without rights
    // (Windows without developer mode; the folder is then made, and true is returned).
    static bool LinkAt(string link, string target)
    {
        try { System.IO.File.CreateSymbolicLink(link, target); }
        catch (Exception e) when (OperatingSystem.IsWindows() && e is IOException or UnauthorizedAccessException)
        {
            Directory.CreateDirectory(target);
            using var made = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("cmd.exe", $"/c mklink /J \"{link}\" \"{target}\"")
                { CreateNoWindow = true, UseShellExecute = false, RedirectStandardOutput = true })!;
            made.WaitForExit();
            Assert.True(InstallStateFile.Linked(link), "the test could not make a link");
            return true;
        }
        Assert.True(InstallStateFile.Linked(link), "the test could not make a link");
        return false;
    }

    [Fact]
    public void A_write_from_a_stale_copy_changes_nothing_and_says_so()
    {
        var first = Written(null, new(V1));
        var second = Written(first, first with { Pending = V2 });
        var (written, why) = InstallStateFile.Write(root, first, first with { Pending = V3 });
        Assert.Null(written);
        Assert.Contains("changed", why);
        Assert.Equal(second, InstallStateFile.Read(root).State);
        // "No record" is a copy too: it does not go over a record that is there.
        Assert.Null(InstallStateFile.Write(root, null, new(V3)).Written);
        Assert.Equal(second, InstallStateFile.Read(root).State);
    }

    [Fact]
    public void Generations_only_rise_whatever_the_writer_passes()
    {
        var one = Written(null, new(V1));
        var two = Written(one, one with { Pending = V2, Generation = -50 });
        var three = Written(two, two with { Pending = null, Generation = 2 });
        Assert.Equal((1L, 2L, 3L), (one.Generation, two.Generation, three.Generation));
    }

    [Fact]
    public void A_record_that_names_an_unusable_version_is_not_written()
    {
        var (written, why) = InstallStateFile.Write(root, null, new(V1, new VersionRef("0.1.0", "current", V1.PackageSha256)));
        Assert.Null(written);
        Assert.Contains("cannot be used", why);
        Assert.False(System.IO.File.Exists(File("state.json")));
    }

    [Fact]
    public void Lost_or_damaged_failed_proof_history_counts_zero_and_the_record_still_reads()
    {
        var state = Written(null, new InstallState(V1).WithFailedProof("0.1.2", Now).WithFailedProof("0.1.2", Now).WithFailedProof("0.1.2", Now));
        Assert.Equal(3, InstallStateFile.Read(root).State!.FailedProofsOf("0.1.2", Now));
        foreach (var damage in new JsonNode?[] { null, "three", new JsonArray(1, new JsonObject { ["Version"] = "0.1.2", ["Count"] = "many" }) })
        {
            var json = JsonNode.Parse(System.IO.File.ReadAllText(File("state.json")))!.AsObject();
            json["FailedProofs"] = damage;
            Record(json.ToJsonString());
            var read = InstallStateFile.Read(root);
            Assert.Equal(StateRead.Ok, read.Read);
            Assert.Equal(0, read.State!.FailedProofsOf("0.1.2", Now));
            Assert.Null(read.State.HeldUntil("0.1.2", Now));
        }
        Assert.Equal(state.Current, InstallStateFile.Read(root).State!.Current);
    }

    [Fact]
    public void The_third_failed_proof_holds_a_release_and_the_hold_expires_by_itself()
    {
        var state = new InstallState(V1).WithFailedProof("0.1.2", Now).WithFailedProof("0.1.2", Now.AddMinutes(1));
        Assert.Null(state.HeldUntil("0.1.2", Now.AddMinutes(2)));
        state = state.WithFailedProof("0.1.2", Now.AddMinutes(2)).WithFailedProof("0.1.3", Now.AddMinutes(2));
        var expiry = Now.AddMinutes(2) + InstallState.FailedProofExpiry;
        Assert.Equal(expiry, state.HeldUntil("0.1.2", Now.AddMinutes(3)));
        Assert.Equal(expiry, state.HeldUntil("0.1.2", expiry.AddTicks(-1)));
        Assert.Null(state.HeldUntil("0.1.3", Now.AddMinutes(3)));
        // Expired: the count starts again from nothing, and the stale entries leave the record.
        Assert.Null(state.HeldUntil("0.1.2", expiry));
        Assert.Equal(0, state.FailedProofsOf("0.1.2", expiry));
        Assert.Equal(new FailedProof("0.1.2", 1, expiry), Assert.Single(state.WithFailedProof("0.1.2", expiry).FailedProofs));
        // A clock set back leaves times in the future, which hold nothing.
        Assert.Null(state.HeldUntil("0.1.2", Now.AddDays(-30)));
    }

    [Fact]
    public void A_newer_release_going_on_trial_ends_the_hold_on_older_ones_and_no_other()
    {
        var state = new InstallState(V1);
        foreach (var version in new[] { "0.1.2", "0.1.2", "0.1.2", "0.1.3", "0.1.9" }) { state = state.WithFailedProof(version, Now); }
        Assert.NotNull(state.OnTrial(V2).HeldUntil("0.1.2", Now));
        var trial = state.OnTrial(V3);
        Assert.Equal(V3, trial.Pending);
        Assert.Equal((0, 1, 1), (trial.FailedProofsOf("0.1.2", Now), trial.FailedProofsOf("0.1.3", Now), trial.FailedProofsOf("0.1.9", Now)));
    }

    [Theory]
    [InlineData("0.1.10", "0.1.9", 1)]
    [InlineData("0.1.15455", "0.1.15455", 0)]
    [InlineData("0.2.0", "0.10.0", -1)]
    [InlineData("0.1.5", "0.1.5-beta.1", 1)]
    [InlineData("0.1.5-alpha", "0.1.5-beta", -1)]
    // SemVer 2.0.0, section 11: numbers by value, a number below a word, the longer list above its own beginning.
    [InlineData("0.1.5-beta.10", "0.1.5-beta.9", 1)]
    [InlineData("0.1.5-beta.2", "0.1.5-beta.11", -1)]
    [InlineData("0.1.5-9", "0.1.5-alpha", -1)]
    [InlineData("0.1.5-alpha.1", "0.1.5-alpha", 1)]
    [InlineData("0.1.5-alpha.beta", "0.1.5-alpha.1", 1)]
    [InlineData("0.1.5-rc.1", "0.1.5-beta.11", 1)]
    [InlineData("0.1.5-x-y", "0.1.5-x", 1)]
    // The product's own strings: a build number, and the commit after '+' in ProductVersion, which orders nothing.
    [InlineData("0.1.15455+0123abc", "0.1.15455", 0)]
    [InlineData("0.1.15456+0123abc", "0.1.15455+ffff", 1)]
    // No number is too large to have a place.
    [InlineData("0.1.99999999999999999999999999", "0.1.15455", 1)]
    [InlineData("0.99999999999999999999999999.0", "0.99999999999999999999999998.7", 1)]
    [InlineData("1.0.0", "0.99999999999999999999999999.0", 1)]
    public void Releases_are_ordered_by_number_and_a_release_is_above_its_pre_releases(string a, string b, int order)
    {
        Assert.Equal((int?)order, VersionRef.Order(a, b));
        Assert.Equal((int?)-order, VersionRef.Order(b, a));
    }

    [Theory]
    [InlineData("")]
    [InlineData("1.2")]
    [InlineData("1.2.3.4")]
    [InlineData("v1.2.3")]
    [InlineData("01.2.3")]
    [InlineData("1.2.3-")]
    [InlineData("1.2.3-beta..1")]
    [InlineData("1.2.3-01")]
    [InlineData("1.2.x")]
    [InlineData("1.2.3 ")]
    [InlineData("1.2.3+")]
    public void What_is_not_a_version_has_no_place_in_the_order_and_is_never_named(string version)
    {
        Assert.Null(VersionRef.Order(version, "0.0.1"));
        Assert.Null(VersionRef.Order("0.0.1", version));
        Assert.Null(VersionRef.Order(null, "0.0.1"));
        var sha = new string('a', 64);
        var reference = new VersionRef(version, $"slots/{version}-{sha}", sha);
        Assert.False(reference.Valid);
        Assert.Contains("version", reference.Invalid);
        Assert.Null(VersionRef.FromFolderName($"{version}-{sha}"));
        var (written, why) = InstallStateFile.Write(root, null, new(reference));
        Assert.Null(written);
        Assert.Contains(reference.Invalid!, why);
        // Build metadata orders, and names nothing: a folder is named by the release alone.
        Assert.False(new VersionRef("0.1.1+abc", $"slots/0.1.1+abc-{sha}", sha).Valid);
    }

    // #8403 C7: the disk as a power cut at each point of a write leaves it (the lock as it was before the generation
    // was kept in it, a staged record whole or torn), and then the next look. It loads, the generation never goes back,
    // and the next write clears what the cut left.
    [Theory]
    [InlineData("staging", 1, 2)]
    [InlineData("staged", 1, 2)]
    [InlineData("torn", 1, 2)]
    [InlineData("marked", 1, 3)]
    [InlineData("replaced", 2, 3)]
    public void A_power_cut_anywhere_in_a_write_leaves_a_record_that_loads_and_the_next_write_clears_up(string cut, long loads, long next)
    {
        var first = Written(null, new(V1));
        var lockBefore = System.IO.File.ReadAllBytes(File(".state.lock"));
        Dictionary<string, byte[]>? disk = null;
        Written(first, first with { Pending = V2 }, at => disk ??= at == (cut == "torn" ? "staged" : cut)
            ? Directory.GetFiles(root).Where(f => Path.GetFileName(f) != ".state.lock").ToDictionary(f => f, System.IO.File.ReadAllBytes) : null);

        foreach (var f in Directory.GetFiles(root).Where(f => Path.GetFileName(f) != ".state.lock")) { System.IO.File.Delete(f); }
        foreach (var (f, bytes) in disk!) { System.IO.File.WriteAllBytes(f, f.EndsWith(".tmp") && cut == "torn" ? bytes[..(bytes.Length / 2)] : bytes); }
        if (cut is "staging" or "staged" or "torn") { System.IO.File.WriteAllBytes(File(".state.lock"), lockBefore); }
        Assert.Equal(cut is "staging" ? 0 : cut is "replaced" ? 0 : 1, Directory.GetFiles(root, "*.tmp").Length);

        var read = InstallStateFile.Read(root);
        Assert.Equal(StateRead.Ok, read.Read);
        Assert.Equal(loads, read.State!.Generation);
        Assert.Equal(next, Written(read.State, read.State with { Previous = V3 }).Generation);
        Assert.Empty(Directory.GetFiles(root, "*.tmp"));
    }

    // #8403 C6: a record rebuilt after damage carries on above every generation written here, so a copy a slow writer
    // read before the damage does not match the rebuilt record and cannot go over it.
    [Fact]
    public void A_copy_read_before_damage_does_not_match_the_record_rebuilt_after_it()
    {
        var stale = Written(null, new(V1));
        Written(stale, stale with { Pending = V2 });
        Record("not json");

        Assert.Equal(3, Written(null, new(V1)).Generation);
        var (written, why) = InstallStateFile.Write(root, stale, stale with { Pending = V3 });
        Assert.Null(written);
        Assert.Contains("changed", why);
    }

    // #8828: a power cut while the generation is kept in the lock tears that write, as it may, anywhere. Whatever the
    // lock is left holding, a record rebuilt after damage still carries on above the generation kept before the cut:
    // with one slot filled the write goes into the empty one, and with both filled it goes over the older, never the
    // slot holding the generation kept last.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void A_torn_write_of_the_kept_generation_never_lets_it_go_back(bool bothSlotsFilled)
    {
        var kept = Written(null, new InstallState(V1) with { Generation = bothSlotsFilled ? 18 : 19 });
        if (bothSlotsFilled) { kept = Written(kept, kept with { Previous = V3 }); }
        Assert.Equal(19, kept.Generation);
        var before = System.IO.File.ReadAllBytes(File(".state.lock"));
        Written(kept, kept with { Pending = V2 });
        var after = System.IO.File.ReadAllBytes(File(".state.lock"));

        for (var k = 0; k <= Math.Max(before.Length, after.Length); k++)
        {
            foreach (var torn in new byte[][] { [.. after.Take(k), .. before.Skip(k)], [.. before.Take(k), .. after.Skip(k)] })
            {
                System.IO.File.WriteAllBytes(File(".state.lock"), torn);
                Record("not json");
                var rebuilt = Written(null, new(V1));
                Assert.True(rebuilt.Generation > 19, $"torn at {k}: rebuilt at {rebuilt.Generation}");
            }
        }
    }

    // #8828: at the top of the range the write is refused, not wrapped round to a generation below every one before.
    [Fact]
    public void A_generation_at_the_top_of_its_range_is_refused_not_wrapped()
    {
        var top = Written(null, new InstallState(V1) with { Generation = long.MaxValue });
        var (written, why) = InstallStateFile.Write(root, top, top with { Pending = V2 });
        Assert.Null(written);
        Assert.Contains("no higher", why);
        Assert.Equal(top, InstallStateFile.Read(root).State);
    }

    // #8828: however many staged records cuts have left, the next write clears them all.
    [Fact]
    public void Every_staged_record_a_cut_left_is_cleared_by_the_next_write()
    {
        for (var i = 0; i < 100; i++) { System.IO.File.WriteAllText(File($".state-{i:D32}.tmp"), "left"); }
        Written(null, new(V1));
        Assert.Empty(Directory.GetFiles(root, "*.tmp"));
    }
}
