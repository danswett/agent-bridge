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
}
