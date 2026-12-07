using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using AgentBridge.Host;
using AgentBridge.Host.Migration;
using Xunit;

public sealed class LaneDeliveryConfigTests : IDisposable
{
    readonly string folder = Directory.CreateTempSubdirectory("ab-lane-config-").FullName;
    string PathName => Path.Combine(folder, HostSettings.FileName);
    public void Dispose() => Directory.Delete(folder, true);
    LaneDeliveryConfig.Snapshot Change(bool? value, bool removeParent = false, bool removeFile = false)
    {
        using var held = HostConfigFile.Lock(folder);
        var plan = LaneDeliveryConfig.Prepare(folder, LaneDeliveryConfig.Read(folder).Revision, value, removeParent, removeFile);
        LaneDeliveryConfig.Commit(folder, plan);
        return LaneDeliveryConfig.Read(folder);
    }

    [Theory]
    [InlineData(null), InlineData("{}"), InlineData("""{"agentMessaging":{}}""")]
    [InlineData("""{"agentMessaging":{"laneDelivery":false}}""")]
    public void A_change_and_before_state_restore_preserve_boolean_and_file_parent_leaf_absence(string? original)
    {
        if (original is not null) { File.WriteAllText(PathName, original); }
        var before = LaneDeliveryConfig.Read(folder);
        Assert.True(Change(true).Value);
        var restored = Change(before.Value, !before.ParentPresent, !before.FilePresent);
        Assert.Equal(before.FilePresent, restored.FilePresent);
        Assert.Equal(before.ParentPresent, restored.ParentPresent);
        Assert.Equal(before.Value, restored.Value);
    }

    [Fact]
    public void Removing_an_originally_absent_file_or_parent_never_discards_unrelated_later_choices()
    {
        Change(true);
        var root = JsonNode.Parse(File.ReadAllText(PathName))!;
        root["name"] = "later"; root["agentMessaging"]!["scope"] = "same-person";
        File.WriteAllText(PathName, root.ToJsonString());
        var restored = Change(null, removeParent: true, removeFile: true);
        Assert.True(restored.FilePresent && restored.ParentPresent);
        Assert.Null(restored.Value);
        root = JsonNode.Parse(File.ReadAllText(PathName))!;
        Assert.Equal("later", root["name"]!.GetValue<string>());
        Assert.Equal("same-person", root["agentMessaging"]!["scope"]!.GetValue<string>());
    }

    [Theory]
    [InlineData(false), InlineData(true)]
    public void A_save_landing_after_planning_is_refused_and_kept_instead_of_overwritten(bool existingFile)
    {
        if (existingFile) { File.WriteAllText(PathName, "{}"); }
        using var held = HostConfigFile.Lock(folder);
        var plan = LaneDeliveryConfig.Prepare(folder, LaneDeliveryConfig.Read(folder).Revision, true);
        const string later = """{"name":"later"}""";
        DurableFile.BeforeCommit.Value = _ => File.WriteAllText(PathName, later);
        try { Assert.Throws<DurableFile.ChangedMeanwhileException>(() => LaneDeliveryConfig.Commit(folder, plan)); }
        finally { DurableFile.BeforeCommit.Value = null; }
        Assert.Equal(later, File.ReadAllText(PathName));
    }

    [Theory]
    [InlineData(false), InlineData(true)]
    public void A_link_swapped_in_after_validation_is_refused_without_writing_its_target(bool atCommit)
    {
        var profile = Directory.CreateDirectory(Path.Combine(folder, "profile")).FullName;
        var path = Path.Combine(profile, HostSettings.FileName);
        File.WriteAllText(path, "{}");
        var target = Path.Combine(folder, "outside.json");
        File.WriteAllText(target, "{}");
        if (!CanCreateSymbolicLink(target)) { return; }
        var plan = LaneDeliveryConfig.Prepare(profile, LaneDeliveryConfig.Read(profile).Revision, true);
        Action<string> swap = _ => { File.Delete(path); File.CreateSymbolicLink(path, target); };
        if (atCommit) { DurableFile.BeforeCommit.Value = swap; }
        else { DurableFile.AfterCheck.Value = swap; }
        try { Assert.Throws<DurableFile.ChangedMeanwhileException>(() => LaneDeliveryConfig.Commit(profile, plan)); }
        finally { DurableFile.BeforeCommit.Value = null; DurableFile.AfterCheck.Value = null; }
        Assert.Equal("{}", File.ReadAllText(target));
        Assert.Equal(target, new FileInfo(path).LinkTarget);
    }

    bool CanCreateSymbolicLink(string target)
    {
        var probe = Path.Combine(folder, "link-probe");
        try { File.CreateSymbolicLink(probe, target); }
        catch (Exception e) when (OperatingSystem.IsWindows() && e is UnauthorizedAccessException or IOException) { return false; }
        File.Delete(probe);
        return true;
    }

    [Theory]
    [InlineData(false), InlineData(true)]
    public void A_link_swapped_between_metadata_and_open_is_refused_by_read_and_prepare(bool prepare)
    {
        File.WriteAllText(PathName, "{}");
        var target = Path.Combine(folder, "outside.json");
        File.WriteAllText(target, "{}");
        if (!CanCreateSymbolicLink(target)) { return; }
        var revision = LaneDeliveryConfig.Read(folder).Revision;
        LaneDeliveryConfig.BeforeOpen.Value = p => { File.Delete(p); File.CreateSymbolicLink(p, target); };
        try
        {
            Assert.Throws<InvalidDataException>(() =>
            {
                if (prepare) { LaneDeliveryConfig.Prepare(folder, revision, true); }
                else { LaneDeliveryConfig.Read(folder); }
            });
        }
        finally { LaneDeliveryConfig.BeforeOpen.Value = null; }
        Assert.Equal("{}", File.ReadAllText(target));
        Assert.Equal(target, new FileInfo(PathName).LinkTarget);
    }

    static Exception ReadFailure(int kind) => kind switch
    {
        0 => new EndOfStreamException("truncated racing save"),
        1 => new IOException("unreadable racing save"),
        _ => new UnauthorizedAccessException("inaccessible racing save"),
    };

    [Theory]
    [InlineData(false, 0), InlineData(false, 1), InlineData(false, 2)]
    [InlineData(true, 0), InlineData(true, 1), InlineData(true, 2)]
    public void An_unreadable_displaced_save_is_restored_for_replace_and_remove(bool remove, int failure)
    {
        File.WriteAllText(PathName, "{}");
        var plan = LaneDeliveryConfig.Prepare(folder, LaneDeliveryConfig.Read(folder).Revision,
            remove ? null : true, removeEmptyFile: remove);
        var comparisons = 0;
        DurableFile.BeforeCommit.Value = p =>
        {
            File.WriteAllText(p, """{"name":"first"}""");
            LaneDeliveryConfig.BeforeOpen.Value = read =>
            {
                if (read.EndsWith(".old", StringComparison.Ordinal)) { comparisons++; throw ReadFailure(failure); }
            };
        };
        try { Assert.Throws<DurableFile.ChangedMeanwhileException>(() => LaneDeliveryConfig.Commit(folder, plan)); }
        finally { DurableFile.BeforeCommit.Value = null; LaneDeliveryConfig.BeforeOpen.Value = null; }
        Assert.Equal(1, comparisons);
        Assert.Equal("""{"name":"first"}""", File.ReadAllText(PathName));
        Assert.Equal(["config.json"], Directory.GetFiles(folder).Select(Path.GetFileName));
    }

    [Theory]
    [InlineData(0), InlineData(1), InlineData(2)]
    public void An_unreadable_second_save_is_retained_and_its_location_reported(int failure)
    {
        File.WriteAllText(PathName, "{}");
        var plan = LaneDeliveryConfig.Prepare(folder, LaneDeliveryConfig.Read(folder).Revision, true);
        DurableFile.BeforeCommit.Value = p => File.WriteAllText(p, """{"name":"first"}""");
        var comparisons = 0;
        DurableFile.AfterReplace.Value = p =>
        {
            File.WriteAllText(p, """{"name":"second"}""");
            LaneDeliveryConfig.BeforeOpen.Value = read =>
            {
                if (read.EndsWith(".newer", StringComparison.Ordinal)) { comparisons++; throw ReadFailure(failure); }
            };
        };
        IOException error;
        try { error = Assert.Throws<IOException>(() => LaneDeliveryConfig.Commit(folder, plan)); }
        finally
        {
            DurableFile.BeforeCommit.Value = null; DurableFile.AfterReplace.Value = null;
            LaneDeliveryConfig.BeforeOpen.Value = null;
        }
        Assert.Equal(1, comparisons);
        Assert.Equal("""{"name":"first"}""", File.ReadAllText(PathName));
        var kept = Assert.Single(Directory.GetFiles(folder, "*.newer"));
        Assert.Equal("""{"name":"second"}""", File.ReadAllText(kept));
        Assert.Contains(kept, error.Message);
        Assert.Equal(2, Directory.GetFiles(folder).Length);
    }

    [Theory]
    [InlineData(false, false), InlineData(true, false), InlineData(false, true)]
    public void A_delete_sharing_writer_cannot_lose_a_save_when_comparison_cannot_open_it(bool remove, bool secondSave)
    {
        if (!OperatingSystem.IsWindows()) { return; }
        File.WriteAllText(PathName, "{}");
        var plan = LaneDeliveryConfig.Prepare(folder, LaneDeliveryConfig.Read(folder).Revision,
            remove ? null : true, removeEmptyFile: remove);
        FileStream? writer = null;
        var comparisons = 0;
        DurableFile.BeforeCommit.Value = p => File.WriteAllText(p, """{"name":"first"}""");
        LaneDeliveryConfig.BeforeOpen.Value = p =>
        {
            if (!p.EndsWith(secondSave ? ".newer" : ".old", StringComparison.Ordinal)) { return; }
            writer = new FileStream(p, FileMode.Open, FileAccess.Write, FileShare.Delete);
            comparisons++;
        };
        DurableFile.AfterReplace.Value = p =>
        {
            // ReplaceFile also needs to reopen the first save when restoring it.
            writer?.Dispose(); writer = null;
            if (secondSave) { File.WriteAllText(p, """{"name":"second"}"""); }
        };
        Exception? error;
        try { error = Record.Exception(() => LaneDeliveryConfig.Commit(folder, plan)); }
        finally
        {
            writer?.Dispose(); DurableFile.BeforeCommit.Value = null; DurableFile.AfterReplace.Value = null;
            LaneDeliveryConfig.BeforeOpen.Value = null;
        }
        Assert.Equal(1, comparisons);
        Assert.Equal("""{"name":"first"}""", File.ReadAllText(PathName));
        if (secondSave)
        {
            var kept = Assert.Single(Directory.GetFiles(folder, "*.newer"));
            Assert.Equal("""{"name":"second"}""", File.ReadAllText(kept));
            Assert.Contains(kept, Assert.IsType<IOException>(error).Message);
            Assert.Equal(2, Directory.GetFiles(folder).Length);
        }
        else
        {
            Assert.IsType<DurableFile.ChangedMeanwhileException>(error);
            Assert.Equal(["config.json"], Directory.GetFiles(folder).Select(Path.GetFileName));
        }
    }

    [Theory]
    [InlineData(false, 0), InlineData(false, 1), InlineData(false, 2)]
    [InlineData(true, 0), InlineData(true, 1), InlineData(true, 2)]
    public void Direct_reads_and_planning_still_report_IO_and_access_failures(bool prepare, int failure)
    {
        File.WriteAllText(PathName, "{}");
        var revision = LaneDeliveryConfig.Read(folder).Revision;
        var error = ReadFailure(failure);
        LaneDeliveryConfig.BeforeOpen.Value = _ => throw error;
        try
        {
            Assert.Same(error, Record.Exception(() =>
            {
                if (prepare) { LaneDeliveryConfig.Prepare(folder, revision, true); }
                else { LaneDeliveryConfig.Read(folder); }
            }));
        }
        finally { LaneDeliveryConfig.BeforeOpen.Value = null; }
    }

    [Theory]
    [InlineData(false), InlineData(true)]
    public void An_oversized_racing_save_is_kept_without_allocating_its_contents(bool remove)
    {
        File.WriteAllText(PathName, "{}");
        var plan = LaneDeliveryConfig.Prepare(folder, LaneDeliveryConfig.Read(folder).Revision,
            remove ? null : true, removeEmptyFile: remove);
        DurableFile.BeforeCommit.Value = _ => { using var save = File.Create(PathName); save.SetLength(2 * LaneDeliveryConfig.MaxBytes); };
        var allocated = GC.GetAllocatedBytesForCurrentThread();
        try { Assert.Throws<DurableFile.ChangedMeanwhileException>(() => LaneDeliveryConfig.Commit(folder, plan)); }
        finally { DurableFile.BeforeCommit.Value = null; }
        allocated = GC.GetAllocatedBytesForCurrentThread() - allocated;
        Assert.Equal(2 * LaneDeliveryConfig.MaxBytes, new FileInfo(PathName).Length);
        Assert.True(allocated < LaneDeliveryConfig.MaxBytes, $"Commit allocated {allocated} bytes");
        Assert.Equal(["config.json"], Directory.GetFiles(folder).Select(Path.GetFileName));
    }

    [Fact]
    public void An_oversized_second_save_during_restoration_is_kept_without_reading_its_contents()
    {
        File.WriteAllText(PathName, "{}");
        var plan = LaneDeliveryConfig.Prepare(folder, LaneDeliveryConfig.Read(folder).Revision, true);
        DurableFile.BeforeCommit.Value = p => File.WriteAllText(p, """{"name":"first"}""");
        DurableFile.AfterReplace.Value = p => { using var save = File.Create(p); save.SetLength(2 * LaneDeliveryConfig.MaxBytes); };
        var allocated = GC.GetAllocatedBytesForCurrentThread();
        try { Assert.Throws<IOException>(() => LaneDeliveryConfig.Commit(folder, plan)); }
        finally { DurableFile.BeforeCommit.Value = null; DurableFile.AfterReplace.Value = null; }
        allocated = GC.GetAllocatedBytesForCurrentThread() - allocated;
        Assert.Equal("""{"name":"first"}""", File.ReadAllText(PathName));
        Assert.Equal(2 * LaneDeliveryConfig.MaxBytes, new FileInfo(Assert.Single(Directory.GetFiles(folder, "*.newer"))).Length);
        Assert.True(allocated < LaneDeliveryConfig.MaxBytes, $"Restoration allocated {allocated} bytes");
    }

    [Fact]
    public void A_stale_revision_cannot_plan_a_write_and_an_unchanged_leaf_does_not_reformat_the_file()
    {
        File.WriteAllText(PathName, """{ "agentMessaging": { "laneDelivery": true } }""");
        var revision = LaneDeliveryConfig.Read(folder).Revision;
        var before = File.ReadAllBytes(PathName);
        Change(true);
        Assert.Equal(before, File.ReadAllBytes(PathName));
        File.WriteAllText(PathName, """{"name":"later"}""");
        Assert.Throws<DurableFile.ChangedMeanwhileException>(() => LaneDeliveryConfig.Prepare(folder, revision, false));
        Assert.Equal("""{"name":"later"}""", File.ReadAllText(PathName));
    }

    [Theory]
    [InlineData("""{"version":999}"""), InlineData("""{"agentMessaging":null}""")]
    [InlineData("""{"agentMessaging":{"laneDelivery":null}}""")]
    [InlineData("""{"agentMessaging":{"laneDelivery":false,"laneDelivery":true}}""")]
    [InlineData("""{"private":[{"x":1,"x":2}]}"""), InlineData("not json")]
    public void Ambiguous_invalid_or_future_config_is_not_guessed_at_or_rewritten(string text)
    {
        File.WriteAllText(PathName, text);
        var error = Record.Exception(() => LaneDeliveryConfig.Read(folder));
        Assert.True(error is JsonException or InvalidDataException);
        Assert.Equal(text, File.ReadAllText(PathName));
    }

    [Fact]
    public void Read_and_plan_serialization_never_include_unrelated_config_contents()
    {
        File.WriteAllText(PathName, """{"privateFixture":"sentinel"}""");
        var state = LaneDeliveryConfig.Read(folder);
        var plan = LaneDeliveryConfig.Prepare(folder, state.Revision, true);
        var json = JsonSerializer.Serialize(state) + JsonSerializer.Serialize(plan);
        Assert.DoesNotContain("sentinel", json);
        Assert.DoesNotContain("privateFixture", json);
    }

    [Fact]
    public void An_unchanged_UTF8_BOM_file_is_read_and_preserved()
    {
        File.WriteAllBytes(PathName, [0xEF, 0xBB, 0xBF, .. Encoding.UTF8.GetBytes("""{"agentMessaging":{"laneDelivery":true}}""")]);
        var before = File.ReadAllBytes(PathName);
        Change(true);
        Assert.Equal(before, File.ReadAllBytes(PathName));
    }

    [Theory]
    [InlineData(false), InlineData(true)]
    public void A_directory_or_oversized_config_is_not_treated_as_an_absent_file(bool oversized)
    {
        if (oversized) { using var file = File.Create(PathName); file.SetLength(LaneDeliveryConfig.MaxBytes + 1); }
        else { Directory.CreateDirectory(PathName); }
        Assert.Throws<InvalidDataException>(() => LaneDeliveryConfig.Read(folder));
    }

    [Theory]
    [InlineData(3), InlineData(LaneDeliveryConfig.MaxBytes + 1)]
    public void Growth_after_the_length_check_is_refused_using_the_original_read_bound(int grownLength)
    {
        using var stream = new GrowingLengthStream(grownLength);
        Assert.Throws<InvalidDataException>(() => LaneDeliveryConfig.ReadBytes(stream));
        Assert.Equal(1, stream.LengthReads);
        Assert.Equal(3, stream.Position);
    }

    sealed class GrowingLengthStream(int grownLength) : MemoryStream(new byte[grownLength])
    {
        internal int LengthReads { get; private set; }
        public override long Length => ++LengthReads == 1 ? 2 : base.Length;
    }

    [Fact]
    public void A_candidate_that_would_exceed_the_read_bound_is_refused_before_any_commit()
    {
        var text = JsonSerializer.Serialize(new { padding = new string('x', LaneDeliveryConfig.MaxBytes - 40) });
        File.WriteAllText(PathName, text);
        Assert.Throws<InvalidDataException>(() => LaneDeliveryConfig.Prepare(folder, LaneDeliveryConfig.Read(folder).Revision, true));
        Assert.Equal(text, File.ReadAllText(PathName));
    }
}
