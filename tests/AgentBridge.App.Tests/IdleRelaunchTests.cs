using System.Text.Json;
using AgentBridge.App.Core;
using Xunit;

// #8272 app half: when the app restarts onto a newer slot, and what the restart keeps.
public sealed class IdleRelaunchTests : IDisposable
{
    static readonly DateTimeOffset Now = new(2026, 12, 18, 12, 0, 0, TimeSpan.Zero);
    readonly string folder = Directory.CreateTempSubdirectory("idle-relaunch-").FullName;
    string File_ => Path.Combine(folder, IdleRelaunch.FileName);

    public void Dispose() => Directory.Delete(folder, recursive: true);

    static IdleRelaunch.Carried Carried(params (string Id, string Text)[] drafts) =>
        new(drafts.ToDictionary(d => d.Id, d => new IdleRelaunch.Draft($"Title {d.Id}", d.Text)), []);

    [Fact]
    public void The_restart_is_due_at_once_out_of_front_after_quiet_in_front_and_never_later_than_ten_minutes()
    {
        Assert.Equal((Now, IdleRelaunch.Why.NotInFront), IdleRelaunch.Due(Now, windowInFront: false, Now, Now));
        Assert.Equal((Now.AddSeconds(25), IdleRelaunch.Why.NoInput), IdleRelaunch.Due(Now, true, Now.AddSeconds(-5), Now));
        Assert.Equal((Now.AddSeconds(15), IdleRelaunch.Why.Latest), IdleRelaunch.Due(Now, true, Now.AddSeconds(-5), Now.AddSeconds(-585)));
        // A time already passed is now, and says so.
        Assert.Equal((Now, IdleRelaunch.Why.Now), IdleRelaunch.Due(Now, true, Now.AddMinutes(-1), Now));
        Assert.Equal((Now, IdleRelaunch.Why.Now), IdleRelaunch.Due(Now, true, Now, Now.AddHours(-1)));
    }

    [Fact]
    public void A_stamp_after_now_counts_as_now_so_the_bound_never_passes_ten_minutes_and_the_end_of_time_does_not_throw()
    {
        Assert.Equal((Now.AddSeconds(30), IdleRelaunch.Why.NoInput), IdleRelaunch.Due(Now, true, Now.AddHours(1), Now));
        // The clock went back: `since` is in the future; the bound is still now + 10 minutes.
        Assert.Equal((Now.AddSeconds(30), IdleRelaunch.Why.NoInput), IdleRelaunch.Due(Now, true, Now, Now.AddDays(1)));
        Assert.Equal((Now.AddSeconds(15), IdleRelaunch.Why.Latest), IdleRelaunch.Due(Now, true, Now.AddMinutes(20), Now.AddSeconds(-585)));
        var end = DateTimeOffset.MaxValue;
        Assert.Equal((end, IdleRelaunch.Why.Now), IdleRelaunch.Due(end, true, end, end));
    }

    [Fact]
    public void What_could_not_be_kept_is_said_within_a_balloon_and_the_rest_is_counted()
    {
        Assert.Equal("The app restarted for an update and could not keep: a file attached to your reply in \u201CX\u201D.",
            IdleRelaunch.Sentence(["a file attached to your reply in \u201CX\u201D"]));
        var many = Enumerable.Range(0, 20).Select(i => $"an answer you were writing in \u201CSession number {i}\u201D").ToList();
        var said = IdleRelaunch.Sentence(many);
        Assert.True(said.Length <= 255, said);
        Assert.StartsWith("The app restarted for an update and could not keep: an answer", said);
        Assert.EndsWith("more (open the window to see them).", said);
        Assert.Equal("The app restarted for an update and could not keep 20 things (open the window to see them).", IdleRelaunch.Sentence(many, most: 100));
    }

    [Fact]
    public void Only_the_start_that_follows_the_save_puts_words_back_and_the_list_stays_until_dismissed()
    {
        var store = new IdleRelaunch.Store(folder);
        Assert.Equal(IdleRelaunch.Reading.None, store.Outcome);
        Assert.Null(store.Notice);
        Assert.False(File.Exists(File_));

        Assert.True(store.Save(new(Carried(("s1", "half a reply")).Drafts, ["a file attached to your reply in \u201CA\u201D"]), "t1"));
        // The start that follows has the words; the lost list is shown until dismissed, not once.
        var next = new IdleRelaunch.Store(folder, "t1");
        Assert.Equal(IdleRelaunch.Reading.Kept, next.Outcome);
        Assert.Equal("half a reply", next.Pending["s1"].Text);
        Assert.Contains("a file attached to your reply", next.Notice);
        Assert.Contains("a file attached to your reply", new IdleRelaunch.Store(folder, "t1").Notice);
        // Dismissing keeps words still waiting for their card; the end of the restore window lists them and removes them.
        next.Dismiss();
        Assert.Null(next.Notice);
        Assert.Equal("half a reply", new IdleRelaunch.Store(folder, "t1").Pending["s1"].Text);
        Assert.True(next.EndRestore());
        Assert.Contains("\u201CTitle s1\u201D", next.Notice);
        Assert.DoesNotContain("half a reply", File.ReadAllText(File_));
        next.Dismiss();
        Assert.Null(next.Notice);
        Assert.False(File.Exists(File_));
    }

    [Fact]
    public void Words_saved_for_another_start_are_never_put_back_they_are_listed_by_session_and_removed()
    {
        Assert.True(new IdleRelaunch.Store(folder).Save(Carried(("s1", "secret words")), "t1"));
        foreach (var token in new[] { null, "t2" })
        {
            var store = new IdleRelaunch.Store(folder, token);
            Assert.Empty(store.Pending);
            Assert.Equal(["words you were writing in \u201CTitle s1\u201D"], store.Lost);
            Assert.DoesNotContain("secret words", File.ReadAllText(File_));
        }
    }

    [Fact]
    public void A_later_save_keeps_words_still_waiting_from_an_earlier_one_and_writes_text_as_typed()
    {
        Assert.True(new IdleRelaunch.Store(folder).Save(Carried(("s1", "first")), "t1"));
        Assert.True(new IdleRelaunch.Store(folder, "t1").Save(Carried(("s2", "caf\u00E9 \u201Cquoted\u201D <b>")), "t2"));
        var store = new IdleRelaunch.Store(folder, "t2");
        Assert.Equal(["s1", "s2"], store.Pending.Keys.Order());
        Assert.Contains("caf\u00E9 \u201Cquoted\u201D <b>", File.ReadAllText(File_));
        Assert.Empty(Directory.EnumerateFiles(folder, "*.tmp"));
    }

    [Fact]
    public void A_save_stays_within_what_the_reader_takes_by_listing_the_largest_draft()
    {
        var big = new string('x', 5 * 1024 * 1024);
        Assert.True(new IdleRelaunch.Store(folder).Save(Carried(("s1", "small"), ("s2", big)), "t1"));
        Assert.True(new FileInfo(File_).Length <= 4 * 1024 * 1024);
        var store = new IdleRelaunch.Store(folder, "t1");
        Assert.Equal(["s1"], store.Pending.Keys);
        Assert.Equal(["words you were writing in \u201CTitle s2\u201D (too long to keep)"], store.Lost);
    }

    [Fact]
    public void A_save_that_cannot_write_says_so()
    {
        Directory.CreateDirectory(File_);
        Assert.False(new IdleRelaunch.Store(folder).Save(Carried(("s1", "words")), "t1"));
    }

    [Theory]
    [InlineData("{ not json")]
    [InlineData("""{"drafts":{"s1":null}}""")]
    [InlineData("""{"drafts":{"s1":"old shape"}}""")]
    [InlineData("null")]
    public void Damaged_content_is_removed_and_said_only_on_the_start_that_follows_a_save(string damage)
    {
        File.WriteAllText(File_, damage);
        var store = new IdleRelaunch.Store(folder, "t1");
        Assert.Equal(IdleRelaunch.Reading.Damaged, store.Outcome);
        Assert.Empty(store.Pending);
        Assert.Equal(IdleRelaunch.DamagedSentence, store.Notice);
        Assert.False(File.Exists(File_));
        store.Dismiss();
        Assert.Null(store.Notice);

        File.WriteAllText(File_, damage);
        var plain = new IdleRelaunch.Store(folder);
        Assert.Equal(IdleRelaunch.Reading.Damaged, plain.Outcome);
        Assert.Null(plain.Notice);
    }

    [Fact]
    public void A_file_that_cannot_be_opened_this_time_is_not_damage_and_is_kept()
    {
        Assert.True(new IdleRelaunch.Store(folder).Save(Carried(("s1", "good words")), "t1"));
        using (new FileStream(File_, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            var store = new IdleRelaunch.Store(folder, "t1");
            Assert.Equal(IdleRelaunch.Reading.Unread, store.Outcome);
            Assert.Null(store.Notice);
        }
        Assert.Equal("good words", new IdleRelaunch.Store(folder, "t1").Pending["s1"].Text);
    }

    [Fact]
    public void A_profile_folder_behind_a_link_is_refused_quietly_and_never_written()
    {
        var real = Directory.CreateDirectory(Path.Combine(folder, "real")).FullName;
        var link = Path.Combine(folder, "link");
        if (OperatingSystem.IsWindows())
        {
            using var mklink = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("cmd.exe", ["/c", "mklink", "/J", link, real]) { UseShellExecute = false, RedirectStandardOutput = true })!;
            mklink.WaitForExit();
        }
        else { Directory.CreateSymbolicLink(link, real); }
        Assert.True(Directory.Exists(link));
        File.WriteAllText(Path.Combine(real, IdleRelaunch.FileName), "{ not json");
        var store = new IdleRelaunch.Store(link, "t1");
        Assert.Equal(IdleRelaunch.Reading.Refused, store.Outcome);
        Assert.Null(store.Notice);
        Assert.True(File.Exists(Path.Combine(real, IdleRelaunch.FileName)));
        Assert.False(store.Save(Carried(("s1", "words")), "t2"));
        Directory.Delete(link);
    }

    [Fact]
    public void A_generation_is_attempted_once()
    {
        Assert.True(IdleRelaunch.Attempt(folder, 7));
        Assert.False(IdleRelaunch.Attempt(folder, 7));
        Assert.False(IdleRelaunch.Attempt(folder, 6));
        Assert.True(IdleRelaunch.Attempt(folder, 8));
        Directory.CreateDirectory(Path.Combine(folder, "blocked", IdleRelaunch.AttemptFileName));
        Assert.False(IdleRelaunch.Attempt(Path.Combine(folder, "blocked"), 1));
    }
}

public sealed partial class SlotPreparationTests
{
    [Fact]
    public void A_restart_lands_only_on_the_pointers_verified_current_and_repairs_nothing()
    {
        var app = Path.Combine(Root, "the-app");
        Assert.Equal(IdleRelaunch.Landing.NoPointer, IdleRelaunch.Lands(Root, app).Kind);

        new SlotPointer(Root).Publish(PointerTarget("next"));
        string slot;
        long? generation;
        using (var snapshot = new SlotPointer(Root).Read()!) { slot = snapshot.Directory; generation = snapshot.Generation; }
        Assert.Equal(new IdleRelaunch.Look(IdleRelaunch.Landing.Elsewhere, generation), IdleRelaunch.Lands(Root, app));
        Assert.Equal(IdleRelaunch.Landing.Same, IdleRelaunch.Lands(Root, slot).Kind);
        Assert.Equal(IdleRelaunch.Landing.Same, IdleRelaunch.Lands(Root, slot + Path.DirectorySeparatorChar).Kind);
        Assert.Equal(IdleRelaunch.Landing.Same, IdleRelaunch.Lands(Root, slot.ToUpperInvariant()).Kind);

        // A slot that would need repair is not landed on, says why, and the read repairs nothing.
        var payload = Directory.EnumerateFiles(slot, "*", SearchOption.AllDirectories).First();
        File.WriteAllText(payload, "tampered");
        var tampered = IdleRelaunch.Lands(Root, app);
        Assert.Equal(IdleRelaunch.Landing.Unusable, tampered.Kind);
        Assert.False(string.IsNullOrEmpty(tampered.Reason));
        Assert.Equal("tampered", File.ReadAllText(payload));

        var pointer = File.ReadAllText(PointerFile);
        foreach (var damage in new[] { "{}", "{ not json" })
        {
            File.WriteAllText(PointerFile, damage);
            Assert.Equal(IdleRelaunch.Landing.Unusable, IdleRelaunch.Lands(Root, app).Kind);
            Assert.Equal(damage, File.ReadAllText(PointerFile));
        }
        File.WriteAllText(PointerFile, pointer);
    }
}
