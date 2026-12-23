using AgentBridge.Host;
using AgentBridge.Host.Delivery;
using Xunit;

// #8623: a stopped handoff's occupied mark is read back after a restart, removed when dropped, and never restored once stale or unreadable.
public sealed class FragmentMarkStoreTests : IDisposable
{
    readonly string root = Path.Combine(Path.GetTempPath(), "handoff-marks-" + Guid.NewGuid().ToString("N")[..8]);
    readonly List<string> logs = [];

    public void Dispose() { try { Directory.Delete(root, true); } catch (IOException) { } }

    FragmentMarkStore Open() => new(root, logs.Add);
    static FragmentMark Mark(string session = "c0de0000-0000-4000-8000-000000000012") =>
        new(session, 400, new DateTimeOffset(2026, 12, 21, 7, 0, 0, TimeSpan.Zero));

    [Fact]
    public void A_mark_is_read_back_after_a_restart_and_removed_when_dropped_for_its_own_session_only()
    {
        var mark = Mark();
        Open().Save(mark);
        Assert.Equal(mark, Assert.Single(Open().All()));
        Open().Drop("another-session", mark.ProcessId);
        Assert.Single(Open().All());
        // Copilot review (#9132): another process's mark for the same session sits beside it and is dropped on its own.
        Open().Save(mark with { ProcessId = 401 });
        Assert.Equal(2, Open().All().Count);
        Open().Drop(mark.Session, 401);
        Assert.Equal(mark, Assert.Single(Open().All()));
        Open().Drop(mark.Session, mark.ProcessId);
        Assert.Empty(Open().All());
        // #9132 review: a mark saved before the unused time was dropped still reads back.
        Open().Save(mark);
        var file = Assert.Single(Directory.GetFiles(Path.Combine(root, "handoff-marks"), "*.json"));
        File.WriteAllText(file, $$"""{"Session":"{{mark.Session}}","ProcessId":400,"ProcessStarted":{{mark.ProcessStarted.UtcTicks}},"At":{{mark.ProcessStarted.UtcTicks}}}""");
        Assert.Equal(mark, Assert.Single(Open().All()));
    }

    // Copilot review (#9536): a mark #9132 saved under its session's name alone survives the upgrade, moved to its session-and-process name.
    [Fact]
    public void A_mark_saved_under_the_session_only_name_is_kept_and_moved_to_its_process_name()
    {
        var mark = Mark();
        Open().Save(mark);
        var folder = Path.Combine(root, "handoff-marks");
        var file = Assert.Single(Directory.GetFiles(folder, "*.json"));
        var legacy = Path.Combine(folder, Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(mark.Session)))[..32] + ".json");
        File.Move(file, legacy);

        Assert.Equal(mark, Assert.Single(Open().All()));
        Assert.Equal([file], Directory.GetFiles(folder, "*.json"));
        Assert.Equal(mark, Assert.Single(Open().All()));

        // #9536 review: a malformed file already under the process name is rewritten from the legacy mark, never lost with it.
        File.Move(file, legacy);
        File.WriteAllText(file, "{");
        Assert.Equal(mark, Assert.Single(Open().All()));
        Assert.Equal(mark, Assert.Single(Open().All()));
        Assert.Equal([file], Directory.GetFiles(folder, "*.json"));
    }

    // Copilot review (#9132): age alone never removes a mark (only its process going does, judged by the reply service); one that
    // cannot be read is removed and never restored.
    [Fact]
    public void A_mark_of_any_age_is_kept_and_an_unreadable_one_is_removed_and_never_restored()
    {
        var store = Open();
        var old = Mark("old-session");
        store.Save(old);
        var fresh = Mark();
        store.Save(fresh);
        File.WriteAllText(Path.Combine(root, "handoff-marks", new string('a', 32) + ".json"), "{");
        Assert.Equal([fresh, old], store.All().OrderBy(m => m.Session == old.Session));
        Assert.Equal(2, Directory.GetFiles(Path.Combine(root, "handoff-marks"), "*.json").Length);
        Assert.Equal(1, logs.Count(l => l.StartsWith("stopped-handoff marks: removed a mark", StringComparison.Ordinal)));
    }

    // #9132 review: a mark whose ticks are out of range, or a file past the limit, is pruned; one that cannot be opened is
    // skipped; neither stops the other marks loading. A folder that cannot be made leaves the store unopened, not the host down.
    [Fact]
    public void A_bad_or_locked_mark_costs_only_itself_and_an_unusable_folder_only_the_store()
    {
        var store = Open();
        var folder = Path.Combine(root, "handoff-marks");
        store.Save(Mark("s"));
        File.WriteAllText(Assert.Single(Directory.GetFiles(folder)), $$"""{"Session":"s","ProcessId":1,"ProcessStarted":{{long.MaxValue}}}""");
        var fresh = Mark();
        store.Save(fresh);
        File.WriteAllBytes(Path.Combine(folder, new string('c', 32) + ".json"), new byte[4 * 1024 + 1]);
        Assert.Equal(fresh, Assert.Single(store.All()));
        // #9132 review: the read is capped one byte past the limit, however large the file says it is, without allocating it.
        var huge = new CountingStream(long.MaxValue);
        Assert.Equal(4 * 1024 + 1, FragmentMarkStore.ReadCapped(huge).Length);
        Assert.Equal(4 * 1024 + 1, huge.Served);
        Assert.Single(Directory.GetFiles(folder, "*.json"));
        if (OperatingSystem.IsWindows())
        {
            var locked = Path.Combine(folder, new string('d', 32) + ".json");
            using var held = new FileStream(locked, FileMode.Create, FileAccess.Write, FileShare.None);
            Assert.Equal(fresh, Assert.Single(store.All()));
            Assert.Contains(logs, l => l.StartsWith("stopped-handoff marks: skipped a mark", StringComparison.Ordinal));
        }
        var file = Path.Combine(root, "file-host");
        Directory.CreateDirectory(file);
        File.WriteAllText(Path.Combine(file, "handoff-marks"), "");
        Assert.Null(FragmentMarkStore.Open(file, logs.Add));
        Assert.Contains(logs, l => l.StartsWith("stopped-handoff marks are kept in memory only", StringComparison.Ordinal));
    }

    sealed class CountingStream(long length) : Stream
    {
        public long Served { get; private set; }
        public override int Read(byte[] buffer, int offset, int count)
        {
            var n = (int)Math.Min(count, length - Served);
            Array.Clear(buffer, offset, n);
            Served += n;
            return n;
        }
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => length;
        public override long Position { get => Served; set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}
