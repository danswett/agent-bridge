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

    InstallState Written(InstallState? expected, InstallState next)
    {
        var (written, why) = InstallStateFile.Write(root, expected, next);
        Assert.True(written is not null, why);
        return written!;
    }

    [Fact]
    public void A_record_written_is_read_back_the_same()
    {
        var written = Written(null, new InstallState(V2, V1, V3).WithFailedProof("0.1.3", Now) with { Unproven = ["work", "home"] });
        var read = InstallStateFile.Read(root);
        Assert.Equal(StateRead.Ok, read.Read);
        Assert.Equal(written, read.State);
        Assert.Equal((V2, V1, V3, 1L), (read.State!.Current, read.State.Previous, read.State.Pending, read.State.Generation));
        Assert.Equal((new FailedProof("0.1.3", 1, Now), "work,home"), (Assert.Single(read.State.FailedProofs), string.Join(",", read.State.Unproven!)));
        Assert.Empty(Directory.GetFiles(root, "*.tmp"));
    }

    [Fact]
    public void One_owed_proof_is_written_and_read_in_the_single_name_form_of_9510()
    {
        Written(null, new InstallState(V1) with { Unproven = ["work"] });
        Assert.Equal("work", (string?)JsonNode.Parse(System.IO.File.ReadAllText(File("state.json")))!["Unproven"]);
        Assert.Equal(["work"], InstallStateFile.Read(root).State!.Unproven!);
    }
    [Fact]
    public void An_owed_proof_past_what_a_record_reads_back_is_refused_not_written_and_lost()
    {
        var full = Written(null, new InstallState(V1) with { Unproven = [.. Enumerable.Range(1, 32).Select(i => $"p{i}")] });
        Assert.Equal(full, InstallStateFile.Read(root).State);
        var (written, why) = InstallStateFile.Write(root, full, full with { Unproven = [.. full.Unproven!, "p33"] });
        Assert.Equal((null, "the next record owes more proofs than a record holds (32)"), (written, why));
        Assert.Equal(full, InstallStateFile.Read(root).State);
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
    [InlineData("{\"Current\":{\"Version\":\"one\",\"Folder\":\"slots/x\",\"PackageSha256\":\"SHA\"},\"Generation\":1}")]
    [InlineData("{\"Current\":{\"Version\":\"0.1.1\",\"Folder\":\"config/0.1.1-SHA\",\"PackageSha256\":\"SHA\"},\"Generation\":1}")]
    [InlineData("{\"Current\":{\"Version\":\"0.1.1\",\"Folder\":\"slots/0.1.2-SHA\",\"PackageSha256\":\"SHA\"},\"Generation\":1}")]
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
            () => { Assert.Single(Directory.GetFiles(root, "*.tmp")); throw new OperationCanceledException("power cut"); }));
        Assert.Equal(before, System.IO.File.ReadAllBytes(File("state.json")));
        Assert.Equal(old, InstallStateFile.Read(root).State);
        // And the writer that comes back is not held by anything the dead one left.
        Assert.Equal(V2, Written(old, old with { Pending = V2 }).Pending);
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
        Assert.Equal(4L, Written(three, three with { Generation = long.MinValue }).Generation);
        // A generation carried in from elsewhere does not make the one on disk jump: only adoption, with no record, starts from it.
        Assert.Equal(5L, Written(InstallStateFile.Read(root).State, three with { Generation = 50 }).Generation);
    }

    [Fact]
    public void A_generation_that_cannot_rise_is_not_written_and_the_record_stays()
    {
        Written(null, new(V1));
        Record(System.Text.RegularExpressions.Regex.Replace(System.IO.File.ReadAllText(File("state.json")), "\"Generation\":\\s*1", $"\"Generation\": {long.MaxValue}"));
        var top = InstallStateFile.Read(root).State!;
        Assert.Equal((null, "the generation cannot rise further"), InstallStateFile.Write(root, top, top with { Pending = V2 }));
        Assert.Equal(top, InstallStateFile.Read(root).State);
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
    public void A_long_history_keeps_its_newest_failures_and_what_is_written_is_what_is_read()
    {
        var state = new InstallState(V1);
        for (var i = 0; i < 40; i++) { state = state.WithFailedProof($"0.2.{i}", Now); }
        var (written, why) = InstallStateFile.Write(root, null, state);
        Assert.Null(why);
        Assert.Equal(written, InstallStateFile.Read(root).State);
        Assert.Equal(1, written!.FailedProofsOf("0.2.39", Now));
        Assert.Null(InstallStateFile.Write(root, written, written with { Pending = V2 }).Why);
    }

    [Fact]
    public void A_failed_proof_list_built_by_hand_is_written_as_it_will_be_read()
    {
        FailedProof[] proofs = [new("0.3.0", 0, Now), new("", 1, Now), new("0.3.1", 1, Now), new("0.3.1", 2, Now),
            .. Enumerable.Range(0, 40).Select(i => new FailedProof($"0.4.{i}", 1, Now))];
        var (written, why) = InstallStateFile.Write(root, null, new InstallState(V1, null, null, 0, proofs));
        Assert.Null(why);
        Assert.Equal(written, InstallStateFile.Read(root).State);
        Assert.Null(InstallStateFile.Write(root, written, written! with { Pending = V2 }).Why);
    }

    [Fact]
    public void A_root_that_is_no_path_is_refused_and_nothing_throws()
    {
        var (written, why) = InstallStateFile.Write(null!, null, new(V1));
        Assert.Null(written);
        Assert.False(string.IsNullOrWhiteSpace(why));
    }

    [Theory]
    [InlineData(null), InlineData(""), InlineData("\0")]
    public void A_root_that_is_no_path_names_no_folder_and_nothing_throws(string? bad) =>
        Assert.Empty(InstallStateFile.NamedFolders(bad!));

    [Fact]
    public void A_link_swapped_in_between_the_look_and_the_open_is_refused()
    {
        // Only Windows opens the link itself (FILE_FLAG_OPEN_REPARSE_POINT); elsewhere the open follows it (#9396).
        if (!OperatingSystem.IsWindows()) { return; }
        Written(null, new InstallState(V1));
        var outside = Directory.CreateDirectory(Path.Combine(root, "outside")).FullName;
        Assert.Null(InstallStateFile.Write(outside, null, new InstallState(V2)).Why);
        var target = Path.Combine(outside, InstallStateFile.FileName);
        try { System.IO.File.CreateSymbolicLink(Path.Combine(root, "probe"), target); }
        catch (Exception e) when (OperatingSystem.IsWindows() && e is UnauthorizedAccessException or IOException) { return; }
        InstallStateFile.BeforeOpen.Value = p => { System.IO.File.Delete(p); System.IO.File.CreateSymbolicLink(p, target); };
        try
        {
            var read = InstallStateFile.Read(root);
            Assert.Equal(StateRead.Damaged, read.Read);
            Assert.Contains("link", read.Why);
        }
        finally { InstallStateFile.BeforeOpen.Value = null; }
        Assert.Equal(V2, InstallStateFile.Read(outside).State!.Current);
    }

    [Fact]
    public void A_count_or_a_time_at_the_limit_the_record_accepts_neither_wraps_nor_throws()
    {
        var full = new InstallState(V1) with { FailedProofs = [new("0.1.2", int.MaxValue, Now)] };
        Assert.Equal(int.MaxValue, full.WithFailedProof("0.1.2", Now).FailedProofsOf("0.1.2", Now));
        var late = DateTimeOffset.MaxValue - TimeSpan.FromHours(1);
        var held = new InstallState(V1) with { FailedProofs = [new("0.1.2", 3, late)] };
        Assert.Equal(DateTimeOffset.MaxValue, held.HeldUntil("0.1.2", DateTimeOffset.MaxValue));
    }

    [Fact]
    public void A_repeated_or_too_deep_unknown_member_still_leaves_a_record_that_reads()
    {
        var deep = string.Concat(Enumerable.Repeat("[", 20)) + string.Concat(Enumerable.Repeat("]", 20));
        Record($"{{\"X\":1,\"X\":2,\"Deep\":{deep}}}");
        var (written, why) = InstallStateFile.Write(root, null, new InstallState(V1));
        Assert.Null(why);
        Assert.Equal(written, InstallStateFile.Read(root).State);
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
    [InlineData("0.1.5-beta.10", "0.1.5-beta.2", 1)]
    [InlineData("0.1.5-beta.2", "0.1.5-beta.2.1", -1)]
    [InlineData("9999999999.0.0", "0.1.0", 1)]
    [InlineData("4294967296.0.0", "4294967295.0.0", 1)]
    public void Releases_are_ordered_by_number_and_a_release_is_above_its_pre_releases(string a, string b, int order)
    {
        Assert.Equal(order, VersionRef.Order(a, b));
        Assert.Equal(-order, VersionRef.Order(b, a));
    }
}
