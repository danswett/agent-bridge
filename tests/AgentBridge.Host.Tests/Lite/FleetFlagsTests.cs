using System.Text.Json;
using AgentBridge.Host.Lite;
using Xunit;

// #6873 slice 1a: the fleet flags record, its fail-closed reads and the combined gate (docs/design/fleet-flags.md).
public sealed class FleetFlagsTests : IDisposable
{
    const string Origin = "0123456789abcdef0123456789abcdef";
    readonly string folder = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), "fleet-flags-" + Guid.NewGuid().ToString("N"))).FullName;
    string Record => Path.Combine(folder, FleetFlags.FileName);
    public void Dispose() { try { Directory.Delete(folder, true); } catch (IOException) { } }

    sealed class Kill : ILiteMode { public bool On { get; set; } = true; public long KillEpoch => 0; public void TurnOff(string why) { } public void RaiseEpoch(long epoch) { } }

    [Fact]
    public void No_record_is_on_each_set_raises_the_version_and_a_record_lost_after_being_seen_is_off()
    {
        var flags = new FleetFlags(folder, Origin);
        Assert.True(flags.MessagingOn && flags.RelayOn);
        var at = DateTimeOffset.Parse("2026-12-11T10:00:00Z");
        Assert.Equal(1, flags.Set(true, false, at, Origin).Version);
        Assert.True(flags.MessagingOn && !flags.RelayOn);
        Assert.Equal(2, new FleetFlags(folder, Origin).Set(false, true, at, Origin).Version);
        var json = JsonDocument.Parse(File.ReadAllText(Record)).RootElement;
        Assert.Equal((1, 2L, "off", "on", at, Origin), (json.GetProperty("v").GetInt32(), json.GetProperty("version").GetInt64(), json.GetProperty("messaging").GetString(),
            json.GetProperty("relay").GetString(), json.GetProperty("setAt").GetDateTimeOffset(), json.GetProperty("origin").GetString()));
        Assert.False(flags.MessagingOn);
        File.Delete(Record);
        Assert.False(flags.MessagingOn || flags.RelayOn);
        Directory.CreateDirectory(Record);
        Assert.Null(FleetFlags.Load(folder));
    }

    [Theory]
    [InlineData("{")]
    [InlineData("""{"v":2,"version":1,"messaging":"on","relay":"on","setAt":"2026-12-11T10:00:00Z","origin":"0123456789abcdef0123456789abcdef"}""")]
    [InlineData("""{"v":1,"version":1,"messaging":"yes","relay":"on","setAt":"2026-12-11T10:00:00Z","origin":"0123456789abcdef0123456789abcdef"}""")]
    [InlineData("""{"v":1,"version":1,"messaging":"on","relay":"on","origin":"0123456789abcdef0123456789abcdef"}""")]
    public void A_malformed_or_unknown_record_is_off_until_a_valid_one_is_written(string text)
    {
        File.WriteAllText(Record, text);
        var flags = new FleetFlags(folder, Origin);
        Assert.False(flags.MessagingOn || flags.RelayOn);
        flags.Set(true, true, DateTimeOffset.UtcNow, Origin);
        Assert.True(flags.MessagingOn && flags.RelayOn);
    }

    [Fact]
    public void The_flag_turns_messaging_off_but_never_lifts_a_kill()
    {
        var (flags, kill) = (new FleetFlags(folder, Origin), new Kill());
        var mode = new FleetMode(kill, flags);
        flags.Set(false, true, DateTimeOffset.UtcNow, Origin);
        Assert.False(mode.On || mode.RelayOn);
        flags.Set(true, false, DateTimeOffset.UtcNow, Origin);
        Assert.True(mode.On && !mode.RelayOn);
        kill.On = false;
        flags.Set(true, true, DateTimeOffset.UtcNow, Origin);
        Assert.False(mode.On || mode.RelayOn);
    }

    static string Text(string messaging, string relay, long version) =>
        $$"""{"v":1,"version":{{version}},"messaging":"{{messaging}}","relay":"{{relay}}","setAt":"2026-12-11T10:00:00Z","origin":"{{Origin}}"}""";

    [Fact]
    public void Relay_is_judged_from_one_record_even_when_it_is_replaced_between_reads()
    {
        File.WriteAllText(Record, Text("on", "off", 1));
        var reads = 0;
        var mode = new FleetMode(new Kill(), new FleetFlags(folder, Origin, read: _ => reads++ % 2 == 0 ? Text("on", "off", 1) : Text("off", "on", 2)));
        Assert.False(mode.RelayOn);
        Assert.False(mode.RelayOn);
    }

    [Fact]
    public void A_record_written_here_then_lost_is_off()
    {
        var flags = new FleetFlags(folder, Origin);
        flags.Set(false, false, DateTimeOffset.UtcNow, Origin);
        File.Delete(Record);
        Assert.Null(flags.Snapshot());
    }

    [Fact]
    public void A_version_read_at_startup_is_never_reused()
    {
        File.WriteAllText(Record, Text("on", "on", 100));
        var flags = new FleetFlags(folder, Origin);
        File.WriteAllText(Record, "{");
        Assert.True(flags.Set(true, true, DateTimeOffset.UtcNow, Origin).Version >= 101);
    }

    // Another reader or Set waits for a read's whole effect (seen, watermark), not just its file access.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_read_and_what_it_records_are_one_step_for_other_readers_and_sets(bool set)
    {
        string? file = null;
        Task<long?>? other = null;
        FleetFlags flags = null!;
        flags = new FleetFlags(folder, Origin, read: _ => file ?? throw new FileNotFoundException())
        {
            Loaded = () =>
            {
                if (other is not null) { return; }
                file = set ? "{" : null;
                other = Task.Run(() => set ? flags.Set(true, true, DateTimeOffset.UtcNow, Origin).Version : flags.Snapshot()?.Version);
                other.Wait(300);
            },
        };
        file = Text("off", "off", 100);
        Assert.Equal(100, flags.Snapshot()!.Version);
        Assert.Equal(set ? 101L : (long?)null, await other!);
    }

    [Fact]
    public void An_inaccessible_record_is_off_even_before_any_was_seen()
    {
        Assert.False(new FleetFlags(folder, Origin, read: _ => throw new UnauthorizedAccessException()).MessagingOn);
        using (new FileStream(Record, FileMode.Create, FileAccess.ReadWrite, FileShare.None)) { Assert.False(new FleetFlags(folder, Origin).MessagingOn); }
    }

    [Fact]
    public async Task A_set_after_concurrent_reads_and_sets_is_above_every_version_seen()
    {
        var flags = new FleetFlags(folder, Origin);
        long seen = 0;
        using var stop = new CancellationTokenSource();
        var readers = Enumerable.Range(0, 2).Select(_ => Task.Run(() =>
        {
            while (!stop.IsCancellationRequested)
            { for (long v = flags.Snapshot()?.Version ?? 0, cur; (cur = Interlocked.Read(ref seen)) < v && Interlocked.CompareExchange(ref seen, v, cur) != cur;) { } Thread.Yield(); }
        })).ToArray();
        var versions = Enumerable.Range(0, 20).Select(_ => flags.Set(true, true, DateTimeOffset.UtcNow, Origin).Version).ToList();
        stop.Cancel();
        await Task.WhenAll(readers);
        Assert.Equal(Enumerable.Range(1, 20).Select(i => (long)i), versions);
        File.WriteAllText(Record, "{");
        Assert.True(flags.Set(true, true, DateTimeOffset.UtcNow, Origin).Version > Math.Max(Interlocked.Read(ref seen), versions.Max()));
    }
}
