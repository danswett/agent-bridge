using AgentBridge.App.Core;
using Xunit;

// #8272 app half: when the app restarts onto a newer slot, and what the restart keeps.
public sealed class IdleRelaunchTests : IDisposable
{
    static readonly DateTimeOffset Now = new(2026, 12, 18, 12, 0, 0, TimeSpan.Zero);
    readonly string folder = Directory.CreateTempSubdirectory("idle-relaunch-").FullName;

    public void Dispose() => Directory.Delete(folder, recursive: true);

    [Fact]
    public void The_restart_is_due_at_once_out_of_front_after_quiet_in_front_and_never_later_than_ten_minutes()
    {
        Assert.Equal((Now, IdleRelaunch.Why.NotInFront), IdleRelaunch.Due(Now, windowInFront: false, Now, Now));
        Assert.Equal((Now.AddSeconds(25), IdleRelaunch.Why.NoInput), IdleRelaunch.Due(Now, true, Now.AddSeconds(-5), Now));
        Assert.Equal((Now.AddSeconds(15), IdleRelaunch.Why.Latest), IdleRelaunch.Due(Now, true, Now.AddSeconds(-5), Now.AddSeconds(-585)));
        // A time already passed is now; an input stamped in the future counts as now.
        Assert.Equal((Now, IdleRelaunch.Why.NoInput), IdleRelaunch.Due(Now, true, Now.AddMinutes(-1), Now));
        Assert.Equal((Now, IdleRelaunch.Why.Latest), IdleRelaunch.Due(Now, true, Now, Now.AddHours(-1)));
        Assert.Equal((Now.AddSeconds(30), IdleRelaunch.Why.NoInput), IdleRelaunch.Due(Now, true, Now.AddHours(1), Now));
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
        Assert.EndsWith("more (see the app's log).", said);
        Assert.Equal("The app restarted for an update and could not keep 20 things (see the app's log).", IdleRelaunch.Sentence(many, most: 90));
    }

    [Fact]
    public void Saved_words_and_losses_survive_the_restart_and_the_losses_are_said_once()
    {
        var store = new IdleRelaunch.Store(folder);
        Assert.Null(store.TakeLost());
        Assert.False(File.Exists(Path.Combine(folder, IdleRelaunch.FileName)));

        store.Save(new(new Dictionary<string, string> { ["s1"] = "half a reply" }, ["a file attached to your reply in \u201CA\u201D"]));
        new IdleRelaunch.Store(folder).Save(new(new Dictionary<string, string> { ["s2"] = "another" }, []));

        var next = new IdleRelaunch.Store(folder);
        Assert.False(next.Damaged);
        Assert.Equal(["s1", "s2"], next.Pending.Keys.Order());
        Assert.Contains("a file attached to your reply", next.TakeLost());
        Assert.Null(next.TakeLost());
        Assert.Null(new IdleRelaunch.Store(folder).TakeLost());
        Assert.Equal("half a reply", new IdleRelaunch.Store(folder).Pending["s1"]);
    }

    [Theory]
    [InlineData("{ not json")]
    [InlineData("""{"drafts":{"s1":null}}""")]
    [InlineData("null")]
    public void A_damaged_file_never_blocks_the_start_is_said_and_is_replaced(string damage)
    {
        var file = Path.Combine(folder, IdleRelaunch.FileName);
        File.WriteAllText(file, damage);
        var store = new IdleRelaunch.Store(folder);
        Assert.True(store.Damaged);
        Assert.Empty(store.Pending);
        Assert.Contains("could not be read", store.TakeLost());
        Assert.False(File.Exists(file));
        Assert.False(new IdleRelaunch.Store(folder).Damaged);
    }
}

public sealed partial class SlotPreparationTests
{
    [Fact]
    public void A_restart_lands_only_on_the_pointers_verified_current_and_repairs_nothing()
    {
        var app = Path.Combine(Root, "the-app");
        Assert.False(IdleRelaunch.Lands(Root, app));

        new SlotPointer(Root).Publish(PointerTarget("next"));
        string slot;
        using (var snapshot = new SlotPointer(Root).Read()!) { slot = snapshot.Directory; }
        Assert.True(IdleRelaunch.Lands(Root, app));
        Assert.False(IdleRelaunch.Lands(Root, slot));
        Assert.False(IdleRelaunch.Lands(Root, slot + Path.DirectorySeparatorChar));
        Assert.False(IdleRelaunch.Lands(Root, slot.ToUpperInvariant()));

        // A slot that would need repair is not landed on, and the read repairs nothing.
        var payload = Directory.EnumerateFiles(slot, "*", SearchOption.AllDirectories).First();
        File.WriteAllText(payload, "tampered");
        Assert.False(IdleRelaunch.Lands(Root, app));
        Assert.Equal("tampered", File.ReadAllText(payload));

        var pointer = File.ReadAllText(PointerFile);
        File.WriteAllText(PointerFile, "{}");
        Assert.False(IdleRelaunch.Lands(Root, app));
        Assert.Equal("{}", File.ReadAllText(PointerFile));
        File.WriteAllText(PointerFile, pointer);
    }
}
