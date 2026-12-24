using System.Text;
using AgentBridge.Host.Delivery.Staging;
using AgentBridge.Protocol;
using AgentBridge.Transport.Tests;
using Xunit;

namespace AgentBridge.Host.Tests;

// session.attachment.thumbnail (docs/design/sent-image-thumbnails.md): only a staged image a prompt
// of the session names, every failed check alike, and the largest reply within one message.
public sealed class AttachmentThumbnailsTests : IDisposable
{
    static readonly byte[] Png = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 0, 0, 0, 13];
    readonly string root = Path.Combine(Path.GetTempPath(), "abt-" + Guid.NewGuid().ToString("N")[..8]);
    readonly FakeThumbnailCodec codec = new();
    readonly AttachmentThumbnails thumbnails;

    public AttachmentThumbnailsTests() { Directory.CreateDirectory(root); thumbnails = new AttachmentThumbnails(root, codec); }

    public void Dispose()
    {
        foreach (var dir in new[] { root + "-junction", root, root + "-other" }) { try { Directory.Delete(dir, recursive: dir != root + "-junction"); } catch (IOException) { } }
    }

    string Stage(string name = "shot.png", byte[]? bytes = null, string? folder = null)
    {
        Directory.CreateDirectory(folder ?? root);
        var path = Path.Combine(folder ?? root, $"{Guid.NewGuid():N}-{name}");
        File.WriteAllBytes(path, bytes ?? Png);
        return "@" + path;
    }

    static Func<string?, Task<HistoryResult>> Prompts(params string[] texts) => _ => Task.FromResult(new HistoryResult
    {
        Turns = [.. texts.Select((text, i) => new HistoryTurn { Id = $"t{i}", At = DateTimeOffset.UnixEpoch, Prompt = new HistoryPrompt { Text = text } })],
        Start = new HistoryStart(),
    });

    Task<ThumbnailResult> Get(string reference, Func<string?, Task<HistoryResult>>? page = null) =>
        thumbnails.GetAsync(new ThumbnailRequest { Session = "s", Ref = reference }, page ?? Prompts($"look at {reference} please"));

    [Fact]
    public async Task A_staged_image_a_prompt_names_comes_back_re_encoded_with_its_original_size()
    {
        var result = await Get(Stage());
        Assert.Null(result.Outcome);
        Assert.Equal((4000, 3000, "image/png"), (result.Width, result.Height, result.Type));
        Assert.Equal(codec.Bytes, Convert.FromBase64String(result.Data!));
        Assert.Equal((ThumbnailProtocol.MaxSide, ThumbnailProtocol.MaxBytes), codec.Asked);
    }

    // A typed reply from a spaced folder stages under its short name (#1015), and a thumbnail of it
    // still comes back; short names are Windows-only, and where the volume gives none there is nothing to ask for.
    [WindowsFact("8.3 short names exist only on Windows volumes")]
    public async Task An_image_staged_under_a_spaced_folders_short_name_comes_back()
    {
        var spaced = Path.Combine(root, "Dan Swett", "attachments");
        Directory.CreateDirectory(spaced);
        if (AttachmentStore.MentionableFolder(spaced) is not { } alias || alias == spaced) { return; }
        var name = Path.GetFileName(Stage(folder: spaced)[1..]);
        var reference = "@" + Path.Join(alias, name);

        var result = await new AttachmentThumbnails(spaced, codec).GetAsync(new ThumbnailRequest { Session = "s", Ref = reference }, Prompts($"look at {reference} please"));

        Assert.Null(result.Outcome);
        Assert.Equal(codec.Bytes, Convert.FromBase64String(result.Data!));
        // #9094: under the short name too, a ref not in its normal form is refused.
        var doubled = "@" + alias + Path.DirectorySeparatorChar + Path.DirectorySeparatorChar + name;
        Assert.Equal(ThumbnailProtocol.NotFound, (await new AttachmentThumbnails(spaced, codec).GetAsync(new ThumbnailRequest { Session = "s", Ref = doubled }, Prompts($"look at {doubled} please"))).Outcome);
        Assert.Equal(1, codec.Calls);
    }

    [Fact]
    public async Task Every_failed_check_is_the_same_not_found_and_nothing_is_decoded()
    {
        var named = Stage();
        var missing = Stage();
        File.Delete(missing[1..]);
        var huge = Stage();
        using (var file = File.OpenWrite(huge[1..])) { file.SetLength(ThumbnailProtocol.MaxSourceBytes + 1); }
        var unissued = "@" + Path.Combine(root, "shot.png");
        File.WriteAllBytes(unissued[1..], Png);
        var cases = new (string Ref, Func<string?, Task<HistoryResult>>? Page)[]
        {
            (named, Prompts("no images here")),
            (named, Prompts($"{named}.png")),
            (named, Prompts($"x{named}")),
            ("@" + Path.Combine(root, "sub", "..", Path.GetFileName(named)), null),
            ("@" + root + Path.DirectorySeparatorChar + Path.DirectorySeparatorChar + Path.GetFileName(named), null),
            (Stage(folder: root + "-other"), null),
            (unissued, null),
            (Stage("notes.txt"), null),
            (Stage("shot.png", "not a picture"u8.ToArray()), null),
            (Stage("shot.png", [0xFF, 0xD8, 0xFF, 0xE0]), null),
            (Stage("shot.pdf", "%PDF-1.7"u8.ToArray()), null),
            (missing, null),
            (huge, null),
            ("@relative-" + Path.GetFileName(named), null),
        };
        foreach (var (reference, page) in cases)
        {
            var result = await Get(reference, page);
            Assert.True(result == new ThumbnailResult { Outcome = ThumbnailProtocol.NotFound }, reference);
        }
        Assert.Equal(0, codec.Calls);
    }

    [Fact]
    public async Task A_ref_named_only_on_an_older_page_is_found_and_the_pages_read_are_bounded()
    {
        var reference = Stage();
        var older = await Get(reference, before => Task.FromResult(before is null
            ? new HistoryResult { Turns = [], Before = "c1" }
            : new HistoryResult { Turns = [new HistoryTurn { Id = "t", At = DateTimeOffset.UnixEpoch, Prompt = new HistoryPrompt { Text = reference } }], Start = new HistoryStart() }));
        Assert.Null(older.Outcome);
        var pages = 0;
        var endless = await Get(Stage(), _ => { pages++; return Task.FromResult(new HistoryResult { Turns = [], Before = "c" }); });
        Assert.Equal(ThumbnailProtocol.NotFound, endless.Outcome);
        Assert.Equal(HistoryLimits.Kept / HistoryLimits.MaxTurns + 1, pages);
    }

    [Fact]
    public async Task A_link_or_junction_in_place_of_a_staged_image_is_not_found_and_the_handle_check_refuses_it_alone()
    {
        var outside = Stage(folder: root + "-other")[1..];
        var links = new List<string>();
        var symlink = Path.Combine(root, $"{Guid.NewGuid():N}-shot.png");
        if (Linked(() => File.CreateSymbolicLink(symlink, outside))) { links.Add(symlink); }
        // A hard link is no reparse point, so only the opened handle's link count shows it.
        var hard = Path.Combine(root, $"{Guid.NewGuid():N}-shot.png");
        if (OperatingSystem.IsWindows() && Linked(() => MkLink("/H", hard, outside))) { links.Add(hard); }
        foreach (var link in links)
        {
            Assert.Equal(ThumbnailProtocol.NotFound, (await Get("@" + link)).Outcome);
            Assert.Null(AttachmentThumbnails.OpenStaged(link, root));
        }
        // A junction needs no privilege, so on Windows it must be made: its coverage is never skipped.
        var junction = root + "-junction";
        var made = Linked(() => { if (OperatingSystem.IsWindows()) { MkLink("/J", junction, root + "-other"); } else { Directory.CreateSymbolicLink(junction, root + "-other"); } });
        Assert.True(made || !OperatingSystem.IsWindows(), "mklink /J failed");
        if (made)
        {
            var through = "@" + Path.Combine(junction, Path.GetFileName(outside));
            var result = await new AttachmentThumbnails(junction, codec).GetAsync(new ThumbnailRequest { Session = "s", Ref = through }, Prompts(through));
            Assert.Equal(ThumbnailProtocol.NotFound, result.Outcome);
        }
        if (made && OperatingSystem.IsWindows())
        {
            // The handle checks alone, as if the staging folder were swapped after the path checks:
            // a junction standing as the folder, and a file whose real folder is not the staging one
            // (a fresh file: the one above has a hard link, which the link count refuses by itself).
            var lone = Path.GetFileName(Stage(folder: root + "-other")[1..]);
            Assert.Null(AttachmentThumbnails.OpenStaged(Path.Combine(junction, lone), junction));
            Assert.Null(AttachmentThumbnails.OpenStaged(Path.Combine(junction, lone), root));
            Assert.Null(AttachmentThumbnails.OpenStaged(Path.Combine(root + "-other", lone), root));
            using var inOther = AttachmentThumbnails.OpenStaged(Path.Combine(root + "-other", lone), root + "-other");
            Assert.NotNull(inOther);
        }
        Assert.Equal(0, codec.Calls);
        using var plain = AttachmentThumbnails.OpenStaged(Stage()[1..], root);
        Assert.NotNull(plain);
    }

    // Whether the link was made: a symbolic link needs a privilege Windows may not grant here.
    static bool Linked(Action make)
    {
        try { make(); return true; }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return false; }
    }

    static void MkLink(string kind, string link, string target)
    {
        using var mklink = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("cmd.exe", ["/c", "mklink", kind, link, target]) { UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true })!;
        mklink.WaitForExit();
        if (mklink.ExitCode != 0 || !Path.Exists(link)) { throw new IOException($"mklink {kind} failed"); }
    }

    [Fact]
    public async Task Too_large_only_when_the_codec_cannot_fit_it_and_an_undecodable_image_is_not_found()
    {
        codec.Next = () => null;
        Assert.Equal(ThumbnailProtocol.TooLarge, (await Get(Stage())).Outcome);
        codec.Next = () => new ThumbnailImage(1, 1, "image/jpeg", new byte[ThumbnailProtocol.MaxBytes + 1]);
        Assert.Equal(ThumbnailProtocol.TooLarge, (await Get(Stage())).Outcome);
        codec.Next = () => throw new InvalidDataException("bad image");
        Assert.Equal(ThumbnailProtocol.NotFound, (await Get(Stage())).Outcome);
        codec.Next = () => new ThumbnailImage(1, 1, "image/gif", [1]);
        Assert.Equal(ThumbnailProtocol.NotFound, (await Get(Stage())).Outcome);
    }

    [Fact]
    public async Task Beyond_four_decodes_at_once_it_is_busy()
    {
        using var release = new ManualResetEventSlim();
        var running = 0;
        // #8323: each held decode lasts until released, never a wall-clock wait: a starved pool once let one end and free its slot.
        codec.Next = () => { Interlocked.Increment(ref running); release.Wait(TimeSpan.FromMinutes(2)); return null; };
        var held = Enumerable.Range(0, AttachmentThumbnails.Decodes).Select(_ => Get(Stage())).ToList();
        var deadline = DateTime.UtcNow.AddMinutes(1);
        try
        {
            while (Volatile.Read(ref running) < AttachmentThumbnails.Decodes && DateTime.UtcNow < deadline) { await Task.Delay(10); }
            Assert.Equal(AttachmentThumbnails.Decodes, Volatile.Read(ref running));
            Assert.Equal(ThumbnailProtocol.Busy, (await Get(Stage())).Outcome);
        }
        finally { release.Set(); }
        Assert.All(await Task.WhenAll(held), r => Assert.Equal(ThumbnailProtocol.TooLarge, r.Outcome));
    }

    [Fact]
    public async Task A_decode_past_the_timeout_is_too_large_once_and_holds_its_slot_until_it_ends()
    {
        using var release = new ManualResetEventSlim();
        var held = 0;
        // Like #8323: a held decode lasts until released, with no wall-clock wait of its own (a starved runner once freed a slot before the busy ask); the deadlock bound is on the request awaits.
        codec.Next = () => { Interlocked.Increment(ref held); release.Wait(); return null; };
        var quick = new AttachmentThumbnails(root, codec, timeout: TimeSpan.FromMilliseconds(50));
        Task<ThumbnailResult> Ask(string reference) => quick.GetAsync(new ThumbnailRequest { Session = "s", Ref = reference }, Prompts(reference)).WaitAsync(TimeSpan.FromMinutes(2));
        try
        {
            var slow = Stage();
            Assert.Equal(ThumbnailProtocol.TooLarge, (await Ask(slow)).Outcome);
            var started = DateTime.UtcNow.AddSeconds(10);
            while (codec.Calls == 0 && DateTime.UtcNow < started) { await Task.Delay(10); }
            Assert.Equal(ThumbnailProtocol.TooLarge, (await Ask(slow)).Outcome);
            Assert.Equal(1, codec.Calls);
            for (var i = 1; i < AttachmentThumbnails.Decodes; i++) { Assert.Equal(ThumbnailProtocol.TooLarge, (await Ask(Stage())).Outcome); }
            Assert.Equal(ThumbnailProtocol.Busy, (await Ask(Stage())).Outcome);
            // Every held request has timed out, but its worker may not have reached the codec yet: wait until all are in the old callback, so the slow replay below can only land on a fresh decode.
            var entered = DateTime.UtcNow.AddSeconds(10);
            while (Volatile.Read(ref held) < AttachmentThumbnails.Decodes && DateTime.UtcNow < entered) { await Task.Delay(10); }
            Assert.Equal(AttachmentThumbnails.Decodes, Volatile.Read(ref held));
            // On a slow runner, the first decode after the release can itself run past the 50 ms (#8696): replay that.
            var slowOnce = 1;
            codec.Next = () => { if (Interlocked.Exchange(ref slowOnce, 0) == 1) { Thread.Sleep(200); } return new ThumbnailImage(4000, 3000, "image/png", codec.Bytes); };
            release.Set();
            var deadline = DateTime.UtcNow.AddSeconds(10);
            var freed = await Ask(Stage());
            // The freed slot must serve a fresh file; a slow decode on that file is too-large too, so ask again with another file.
            while (freed.Outcome is ThumbnailProtocol.Busy or ThumbnailProtocol.TooLarge && DateTime.UtcNow < deadline) { await Task.Delay(10); freed = await Ask(Stage()); }
            Assert.Null(freed.Outcome);
        }
        finally { release.Set(); }
    }

    [Fact]
    public async Task A_thumbnail_is_made_once_until_its_file_changes()
    {
        var reference = Stage();
        await Get(reference);
        await Get(reference);
        Assert.Equal(1, codec.Calls);
        File.WriteAllBytes(reference[1..], [.. Png, 0]);
        await Get(reference);
        Assert.Equal(2, codec.Calls);
    }

    [Fact]
    public void The_largest_reply_fits_one_message()
    {
        var result = new ThumbnailResult { Width = int.MaxValue, Height = int.MaxValue, Type = "image/jpeg", Data = Convert.ToBase64String(new byte[ThumbnailProtocol.MaxBytes]) };
        Assert.True(ProtocolJson.ByteCount(new { re = long.MaxValue, ok = true, result }) < ProtocolJson.MaxMessageBytes);
        Assert.Null(ThumbnailProtocol.Check(new ThumbnailRequest { Session = "s", Ref = "@" + new string('a', ThumbnailProtocol.MaxRefBytes - 1) }));
        Assert.NotNull(ThumbnailProtocol.Check(new ThumbnailRequest { Session = "s", Ref = "@" + new string('a', ThumbnailProtocol.MaxRefBytes) }));
        Assert.NotNull(ThumbnailProtocol.Check(new ThumbnailRequest { Session = "s", Ref = "no-at" }));
    }
}

// Answers a fixed 4000 x 3000 PNG thumbnail unless Next says otherwise.
sealed class FakeThumbnailCodec : IThumbnailCodec
{
    int calls;
    public byte[] Bytes { get; } = Encoding.ASCII.GetBytes("thumbnail");
    public Func<ThumbnailImage?>? Next { get; set; }
    public (int, int) Asked { get; private set; }
    public int Calls => Volatile.Read(ref calls);

    public ThumbnailImage? Make(Stream image, int maxSide, int maxBytes)
    {
        Interlocked.Increment(ref calls);
        Asked = (maxSide, maxBytes);
        return Next is { } next ? next() : new ThumbnailImage(4000, 3000, "image/png", Bytes);
    }
}
