using AgentBridge.App.Core;
using AgentBridge.Protocol;
using Xunit;

// docs/design/sent-image-thumbnails.md, slice 3: what the app asks a host for, how often, and what it accepts.
public sealed class SentThumbnailFetcherTests
{
    const string Png = "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mP8/x8AAwMCAO+ip1sAAAAASUVORK5CYII=";
    static ThumbnailResult Image(string type = "image/png", string data = Png, int width = 4, int height = 3) =>
        new() { Type = type, Data = data, Width = width, Height = height };

    [Fact]
    public async Task One_request_per_reference_shared_in_flight_and_kept_after()
    {
        var fetcher = new SentThumbnailFetcher();
        var host = new object();
        var answer = new TaskCompletionSource<ThumbnailResult?>();
        var calls = 0;
        Task<ThumbnailResult?> Ask(CancellationToken _) { Interlocked.Increment(ref calls); return answer.Task; }

        var first = fetcher.FetchAsync(host, "@a", Ask);
        Assert.Same(first, fetcher.FetchAsync(host, "@a", Ask));
        answer.SetResult(Image());
        Assert.Equal(SentThumbnailState.Ready, (await first).State);
        Assert.Equal(SentThumbnailState.Ready, (await fetcher.FetchAsync(host, "@a", Ask)).State);
        Assert.Equal(1, calls);
        await fetcher.FetchAsync(new object(), "@a", Ask);
        Assert.Equal(2, calls);
    }

    [Fact]
    public async Task At_most_two_at_once_per_host()
    {
        var fetcher = new SentThumbnailFetcher();
        var host = new object();
        var gate = new TaskCompletionSource<ThumbnailResult?>(TaskCreationOptions.RunContinuationsAsynchronously);
        int running = 0, most = 0, started = 0, otherStarted = 0;
        async Task<ThumbnailResult?> Ask(CancellationToken _)
        {
            var now = Interlocked.Increment(ref running);
            Interlocked.Increment(ref started);
            lock (gate) { most = Math.Max(most, now); }
            try { return await gate.Task; } finally { Interlocked.Decrement(ref running); }
        }

        var all = Enumerable.Range(0, 5).Select(i => fetcher.FetchAsync(host, $"@{i}", Ask)).ToList();
        var other = fetcher.FetchAsync(new object(), "@0", _ => { Interlocked.Increment(ref otherStarted); return gate.Task; });
        for (var i = 0; i < 200 && (Volatile.Read(ref started) < 2 || Volatile.Read(ref otherStarted) < 1); i++) { await Task.Delay(10); }
        await Task.Delay(50);
        Assert.Equal(SentThumbnailFetcher.PerHost, Volatile.Read(ref started));
        Assert.Equal(1, Volatile.Read(ref otherStarted));
        gate.SetResult(Image());
        await Task.WhenAll([.. all, other]);
        Assert.Equal(5, started);
        Assert.Equal(SentThumbnailFetcher.PerHost, most);
    }

    [Theory]
    [InlineData(ThumbnailProtocol.NotFound, SentThumbnailState.NotFound, "No longer on the host")]
    [InlineData(ThumbnailProtocol.TooLarge, SentThumbnailState.TooLarge, "Preview too large")]
    [InlineData(ThumbnailProtocol.Busy, SentThumbnailState.Busy, "Not available on this device")]
    [InlineData("something-new", SentThumbnailState.Failed, "Not available on this device")]
    public void Outcomes_map_to_what_the_box_says(string outcome, SentThumbnailState state, string note)
    {
        var got = SentThumbnailFetcher.Check(new ThumbnailResult { Outcome = outcome });
        Assert.Equal(state, got.State);
        Assert.Equal(note, got.Note);
        Assert.Null(got.Bytes);
    }

    [Fact]
    public void Only_a_png_or_jpeg_within_the_limit_is_taken()
    {
        var ok = SentThumbnailFetcher.Check(Image());
        Assert.Equal(SentThumbnailState.Ready, ok.State);
        Assert.Equal(Convert.FromBase64String(Png), ok.Bytes);
        var oversize = Convert.ToBase64String([0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, .. new byte[ThumbnailProtocol.MaxBytes]]);
        foreach (var bad in new ThumbnailResult?[]
        {
            null, Image(type: "image/gif"), Image(type: "image/svg+xml"), Image(data: oversize), Image(data: "not base64!"),
            Image(type: "image/jpeg"), Image(width: 0), Image(height: -1), Image() with { Data = null },
        })
        {
            Assert.Equal(SentThumbnailState.Failed, SentThumbnailFetcher.Check(bad).State);
        }
    }

    [Fact]
    public async Task A_busy_host_is_asked_once_more_and_a_failure_is_kept()
    {
        var fetcher = new SentThumbnailFetcher();
        var host = new object();
        var calls = 0;
        Task<ThumbnailResult?> Busy(CancellationToken _) { calls++; return Task.FromResult<ThumbnailResult?>(new() { Outcome = ThumbnailProtocol.Busy }); }
        Task<ThumbnailResult?> Throws(CancellationToken _) { calls++; throw new IOException("gone"); }

        Assert.Equal(SentThumbnailState.Busy, (await fetcher.FetchAsync(host, "@a", Busy)).State);
        Assert.Equal(SentThumbnailState.Busy, (await fetcher.FetchAsync(host, "@a", Busy)).State);
        Assert.Equal(SentThumbnailState.Busy, (await fetcher.FetchAsync(host, "@a", Busy)).State);
        Assert.Equal(2, calls);

        Assert.Equal(SentThumbnailState.Failed, (await fetcher.FetchAsync(host, "@b", Throws)).State);
        Assert.Equal(SentThumbnailState.Failed, (await fetcher.FetchAsync(host, "@b", Throws)).State);
        Assert.Equal(3, calls);
    }

    [Fact]
    public async Task A_write_whose_move_fails_leaves_no_part()
    {
        var folder = Directory.CreateTempSubdirectory("sent-thumbs-").FullName;
        try
        {
            var path = Path.Combine(folder, "a.png");
            await Assert.ThrowsAsync<IOException>(() => SentThumbnailFetcher.WriteAtomicAsync(path, [1, 2], (_, _) => throw new IOException("locked")));
            Assert.Empty(Directory.GetFiles(folder));

            await SentThumbnailFetcher.WriteAtomicAsync(path, [3]);
            Assert.Equal([path], Directory.GetFiles(folder));
            Assert.Equal([3], await File.ReadAllBytesAsync(path));
        }
        finally { Directory.Delete(folder, recursive: true); }
    }

    [Fact]
    public async Task A_prune_during_another_save_leaves_its_part_to_be_moved_and_still_clears_an_abandoned_one()
    {
        // #8393: a prune from a concurrent save ran between this save's write and its move, deleted the part, and the
        // move failed, so a valid host reply showed as unavailable.
        var folder = Directory.CreateTempSubdirectory("sent-thumbs-").FullName;
        try
        {
            var path = Path.Combine(folder, "a.png");
            var abandoned = Path.Combine(folder, "b.png.0123456789abcdef0123456789abcdef.part");
            await File.WriteAllBytesAsync(abandoned, [9]);
            File.SetLastWriteTimeUtc(abandoned, DateTime.UtcNow.AddHours(-1));

            await SentThumbnailFetcher.WriteAtomicAsync(path, [1, 2], (from, to) =>
            {
                SentThumbnailFetcher.Prune(folder, DateTime.UtcNow, 200, TimeSpan.FromDays(30));
                File.Move(from, to, overwrite: true);
            });

            Assert.Equal([path], Directory.GetFiles(folder));
            Assert.Equal([1, 2], await File.ReadAllBytesAsync(path));
        }
        finally { Directory.Delete(folder, recursive: true); }
    }

    [Fact]
    public async Task A_part_in_flight_survives_a_prune_however_long_the_machine_slept_before_its_move()
    {
        // A sleep past PartGrace between write and move must not let a prune on resume delete this save's part.
        var folder = Directory.CreateTempSubdirectory("sent-thumbs-").FullName;
        try
        {
            var path = Path.Combine(folder, "a.png");
            var stale = Path.Combine(folder, "b.png.0123456789abcdef0123456789abcdef.part");
            await File.WriteAllBytesAsync(stale, [9]);

            await SentThumbnailFetcher.WriteAtomicAsync(path, [1, 2], (from, to) =>
            {
                var later = DateTime.UtcNow + SentThumbnailFetcher.PartGrace + TimeSpan.FromMinutes(1);
                Assert.Equal(1, SentThumbnailFetcher.Prune(folder, later, 200, TimeSpan.FromDays(30)));
                File.Move(from, to, overwrite: true);
            });

            Assert.Equal([path], Directory.GetFiles(folder));
            Assert.Equal([1, 2], await File.ReadAllBytesAsync(path));
        }
        finally { Directory.Delete(folder, recursive: true); }
    }
    [Fact]
    public async Task A_prune_keeps_the_newest_thumbnails_up_to_the_limit_without_counting_parts_in_flight()
    {
        var folder = Directory.CreateTempSubdirectory("sent-thumbs-").FullName;
        try
        {
            var now = DateTime.UtcNow;
            async Task<string> At(string name, TimeSpan age)
            {
                var path = Path.Combine(folder, name);
                await File.WriteAllBytesAsync(path, [1]);
                File.SetLastWriteTimeUtc(path, now - age);
                return path;
            }
            var part = await At("c.png.0123456789abcdef0123456789abcdef.part", TimeSpan.Zero);
            var newer = await At("a.png", TimeSpan.FromMinutes(1));
            await At("b.png", TimeSpan.FromMinutes(2));
            await At("old.png", TimeSpan.FromDays(31));

            Assert.Equal(2, SentThumbnailFetcher.Prune(folder, now, 1, TimeSpan.FromDays(30)));
            Assert.Equal(new[] { newer, part }.Order(), Directory.GetFiles(folder).Order());
        }
        finally { Directory.Delete(folder, recursive: true); }
    }

    [Fact]
    public void What_a_host_made_is_kept_apart_per_host_and_from_this_devices_own()
    {
        const string Ref = @"C:\work\attachments\0123456789abcdef0123456789abcdef-a.png";
        var mine = SentThumbnailFetcher.CacheName(Ref);
        Assert.Equal(mine, SentThumbnailFetcher.CacheName(Ref.Replace('\\', '/').ToUpperInvariant()));
        Assert.Equal(SentThumbnailFetcher.CacheName(Ref, "a"), SentThumbnailFetcher.CacheName(Ref, "a"));
        Assert.Equal(3, new[] { mine, SentThumbnailFetcher.CacheName(Ref, "a"), SentThumbnailFetcher.CacheName(Ref, "b") }.Distinct().Count());
        Assert.NotEqual(SentThumbnailFetcher.CacheName(Ref, ""), mine);
    }
}
