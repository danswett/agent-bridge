using AgentBridge.App.Core;
using Xunit;

// #8391: the "+N" tile of a sent bubble's images, when the boxes before it show nothing.
public sealed class SentMoreTileTests
{
    [Fact]
    public async Task With_nothing_shown_the_tile_opens_and_waits_for_the_images_behind_it_once()
    {
        var fourth = new TaskCompletionSource();
        var fifth = new TaskCompletionSource();
        var starts = 0;
        var tile = new SentMoreTile([() => { starts++; return fourth.Task; }, () => { starts++; return fifth.Task; }]);

        Assert.True(tile.CanOpen(shown: 0));
        var opening = tile.OpenAsync(() => 0);
        Assert.Equal(2, starts);
        fourth.SetResult();
        Assert.False(opening.IsCompleted);
        Assert.False(tile.CanOpen(shown: 0));
        fifth.SetException(new IOException("lost"));
        await opening;

        await tile.OpenAsync(() => 0);
        Assert.Equal(2, starts);
        Assert.False(tile.CanOpen(shown: 0));
        Assert.True(tile.CanOpen(shown: 1));
    }

    // #8693: an open is single-flight: a second click before the images settle is ignored, so only the first enlarges,
    // and nothing (a late Fill either) may open the tile again until it settles.
    [Fact]
    public async Task A_second_open_while_one_is_pending_is_ignored_until_it_settles()
    {
        var fourth = new TaskCompletionSource();
        var starts = 0;
        var tile = new SentMoreTile([() => { starts++; return fourth.Task; }]);

        var first = tile.OpenAsync(() => 0);
        Assert.False(tile.CanOpen(shown: 1));
        var second = tile.OpenAsync(() => 0);
        Assert.True(second.IsCompleted);
        Assert.False(await second);
        Assert.False(first.IsCompleted);
        fourth.SetResult();
        Assert.True(await first);
        Assert.Equal(1, starts);
        Assert.True(tile.CanOpen(shown: 1));
        Assert.True(await tile.OpenAsync(() => 1));
    }

    // #8718: a click on another box while +N waits is refused before that box is touched, so it stays enabled;
    // the waiting +N stays disabled until its own open settles.
    [Fact]
    public async Task A_click_on_another_box_while_the_tile_waits_is_refused_without_disabling_it()
    {
        var fourth = new TaskCompletionSource();
        var tile = new SentMoreTile([() => fourth.Task]);
        var more = true;
        var box = true;

        var opening = tile.ClickAsync(() => 0, enabled => more = enabled);
        Assert.False(more);
        var refused = tile.ClickAsync(() => 1, enabled => box = enabled);
        Assert.True(refused.IsCompleted);
        Assert.False(await refused);
        Assert.True(box);
        Assert.False(more);
        fourth.SetResult();
        Assert.True(await opening);
    }

    // #8718: an admitted click disables its own box while it waits, and the open goes ahead.
    [Fact]
    public async Task An_admitted_click_disables_its_box_and_opens()
    {
        var changes = new List<bool>();
        var tile = new SentMoreTile([]);

        Assert.True(await tile.ClickAsync(() => 1, changes.Add));
        Assert.Equal([false], changes);
    }

    [Fact]
    public void With_an_image_shown_the_tile_starts_the_rest_without_waiting()
    {
        var never = new TaskCompletionSource();
        var starts = 0;
        var tile = new SentMoreTile([() => { starts++; return never.Task; }]);

        Assert.True(tile.OpenAsync(() => 2).IsCompleted);
        Assert.Equal(1, starts);
        Assert.False(new SentMoreTile([]).CanOpen(shown: 0));
    }

    // Copilot on #8690: an image that cannot be asked for yet (the host reconnecting) is asked for by the next opening.
    [Fact]
    public async Task An_image_not_yet_askable_stays_for_the_next_opening()
    {
        var askable = false;
        var starts = 0;
        var tile = new SentMoreTile([() => askable ? Task.FromResult(starts++) : null]);

        await tile.OpenAsync(() => 0);
        Assert.Equal(0, starts);
        Assert.True(tile.CanOpen(shown: 0));

        askable = true;
        await tile.OpenAsync(() => 0);
        Assert.Equal(1, starts);
        Assert.False(tile.CanOpen(shown: 0));
    }
}
