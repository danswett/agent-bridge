using AgentBridge.Host;
using Xunit;

// #7809: config.json's replacement must be on disk before the rename that publishes it.
public sealed class DurableTextTests : IDisposable
{
    readonly string folder = Directory.CreateTempSubdirectory("ab-durable-text-").FullName;
    public void Dispose() => Directory.Delete(folder, true);

    sealed class Recording(string path, List<string> events, string published) : FileStream(path, FileMode.Create, FileAccess.Write, FileShare.None)
    {
        public override void Flush(bool flushToDisk)
        {
            events.Add($"flush:{flushToDisk} published:{File.ReadAllText(published)}");
            base.Flush(flushToDisk);
        }
    }

    [Fact]
    public void The_new_text_is_flushed_to_disk_while_the_old_file_still_stands_and_only_then_takes_its_place()
    {
        var (path, temp) = (Path.Combine(folder, "config.json"), Path.Combine(folder, "config.json.tmp"));
        File.WriteAllText(path, "old");
        var events = new List<string>();

        DurableText.Replace(temp, path, "{\"version\":1}", file => new Recording(file, events, path));

        Assert.Contains("flush:True published:old", events);
        Assert.Equal("{\"version\":1}", File.ReadAllText(path));
        Assert.False(File.Exists(temp));
    }

    [Fact]
    public void The_text_is_written_as_before_utf8_with_no_mark_and_a_stale_temporary_file_is_overwritten()
    {
        var (path, temp) = (Path.Combine(folder, "config.json"), Path.Combine(folder, "config.json.tmp"));
        File.WriteAllText(temp, "left by a crash, longer than what replaces it");

        DurableText.Replace(temp, path, "{\"name\":\"é\"}");

        Assert.Equal("{\"name\":\"é\"}"u8.ToArray(), File.ReadAllBytes(path));
    }

    // The tests above pass just as well if a failed write or flush is caught and the rename goes ahead anyway, which
    // is the very loss #7809 is about: a config.json published without its data. These pin the failure path.
    sealed class Failing(string path, bool write, List<string> events) : FileStream(path, FileMode.Create, FileAccess.Write, FileShare.None)
    {
        public override void Write(ReadOnlySpan<byte> buffer)
        {
            if (write) throw new IOException("the disk is full");
            base.Write(buffer);
        }

        public override void Flush(bool flushToDisk)
        {
            if (!write && flushToDisk) throw new IOException("the device is gone");
            base.Flush(flushToDisk);
        }

        protected override void Dispose(bool disposing)
        {
            events.Add("closed");
            base.Dispose(disposing);
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void A_write_or_a_flush_that_fails_is_reported_and_the_published_file_is_left_as_it_was(bool write)
    {
        var (path, temp) = (Path.Combine(folder, "config.json"), Path.Combine(folder, "config.json.tmp"));
        File.WriteAllText(path, "old");
        var events = new List<string>();

        Assert.Throws<IOException>(() => DurableText.Replace(temp, path, "{\"version\":1}", file => new Failing(file, write, events)));

        Assert.Equal("old", File.ReadAllText(path));
        Assert.Contains("closed", events); // or the temporary file stays locked and its writer cannot remove it
    }

    [Fact]
    public void A_rename_that_fails_is_reported_and_the_flushed_text_is_still_in_the_temporary_file()
    {
        // A folder holding a file cannot be replaced by a file on Windows or off it, so the rename fails on both.
        var (path, temp) = (Path.Combine(folder, "config.json"), Path.Combine(folder, "config.json.tmp"));
        Directory.CreateDirectory(path);
        File.WriteAllText(Path.Combine(path, "kept"), "old");

        var failure = Record.Exception(() => DurableText.Replace(temp, path, "{\"version\":1}"));

        Assert.True(failure is IOException or UnauthorizedAccessException, $"{failure}"); // the two its callers handle
        Assert.Equal("old", File.ReadAllText(Path.Combine(path, "kept")));
        Assert.Equal("{\"version\":1}", File.ReadAllText(temp));
    }
}
