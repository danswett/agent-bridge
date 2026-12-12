using System.Text.Json;
using AgentBridge.Host;
using AgentBridge.Host.Lite;
using Xunit;

// #6873 slice 1a: the fleet flags record, its fail-closed reads, the combined gate and the CLI (docs/design/fleet-flags.md).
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

    [Fact]
    public async Task The_cli_shows_the_record_and_sets_only_through_the_host_op()
    {
        using var output = new StringWriter();
        Func<string, object?, Task<JsonElement>> local = (_, _) => throw new InvalidOperationException("show is local");
        Assert.Equal(0, await FleetFlagsCommands.ExecuteAsync(["fleet", "flags", "--json"], folder, output, TextWriter.Null, local));
        Assert.Equal("""{"v":1,"version":0,"messaging":"on","relay":"on","setAt":null,"origin":null}""", output.ToString().Trim());
        var flags = new FleetFlags(folder, Origin);
        object? sent = null;
        Assert.Equal(0, await FleetFlagsCommands.ExecuteAsync(["fleet", "flags", "set", "--messaging", "off", "--relay", "on"], folder, output, TextWriter.Null,
            (op, data) => { sent = data; return Task.FromResult(op == FleetFlags.SetOp ? JsonSerializer.SerializeToElement(flags.Handle(JsonSerializer.SerializeToElement(data))) : default); }));
        Assert.Equal("""{"messaging":"off","relay":"on"}""", JsonSerializer.Serialize(sent));
        Assert.Equal(5, await FleetFlagsCommands.ExecuteAsync(["fleet", "flags", "set", "--messaging", "on", "--relay", "on"], folder, output, TextWriter.Null,
            (op, _) => op == FleetFlags.SetOp ? throw new AgentBridge.Local.HostErrorException("refused: person-only") : Task.FromResult(default(JsonElement))));
        Assert.False(flags.MessagingOn);
        File.WriteAllText(Record, "{");
        Assert.Equal(0, await FleetFlagsCommands.ExecuteAsync(["fleet", "flags"], folder, output, TextWriter.Null, local));
        Assert.EndsWith("messaging off, relay off (the fleet flags record is unreadable)", output.ToString().Trim());
        Assert.Equal(2, await FleetFlagsCommands.ExecuteAsync(["fleet", "flags", "set", "--messaging", "maybe", "--relay", "on"], folder, output, TextWriter.Null, local));
    }

    // Slice 1b: host-to-host propagation (agent.fleet.flags).
    static readonly byte[] Key = [.. Enumerable.Range(1, 32).Select(i => (byte)i)];
    static readonly LiteChannel Peer = new(AgentBridge.Transport.Wire.DeviceId(Key), "host", Key, "self", "account", true);
    static JsonElement Data(string messaging, long version, string origin = Origin) =>
        JsonDocument.Parse(Text(messaging, "on", version).Replace(Origin, origin)).RootElement;
    static bool Applied(object answer) => JsonSerializer.SerializeToElement(answer).GetProperty("applied").GetBoolean();

    [Fact]
    public async Task The_current_record_is_pushed_once_to_each_present_peer_and_again_after_a_peer_rejoins_or_it_changes()
    {
        var flags = new FleetFlags(folder, Origin);
        var sent = new List<(string, long)>();
        Func<string, FleetFlags.Record, CancellationToken, Task<bool>> tell = (peer, r, _) => { sent.Add((peer, r.Version)); return Task.FromResult(peer != "b" || sent.Count > 3); };
        await flags.PushAsync(["a"], tell);
        flags.Set(false, true, DateTimeOffset.UtcNow, Origin);
        await flags.PushAsync(["a", "b"], tell);
        await flags.PushAsync(["a", "b"], tell);
        await flags.PushAsync(["b"], tell);
        await flags.PushAsync(["a", "b"], tell);
        flags.Set(true, true, DateTimeOffset.UtcNow, Origin);
        await flags.PushAsync(["a", "b"], tell);
        Assert.Equal([("a", 1L), ("b", 1L), ("b", 1L), ("b", 1L), ("a", 1L), ("a", 2L), ("b", 2L)], sent);
    }

    [Fact]
    public void A_peer_record_is_taken_only_from_a_trusted_present_host_and_only_when_well_formed()
    {
        var flags = new FleetFlags(folder, Origin);
        Assert.False(Applied(flags.HandlePeer(Peer with { InPresence = false }, Data("off", 5))));
        Assert.False(Applied(flags.HandlePeer(Peer with { PeerKind = "person" }, Data("off", 5))));
        Assert.False(Applied(flags.HandlePeer(Peer with { Account = "" }, Data("off", 5))));
        Assert.False(Applied(flags.HandlePeer(Peer with { PeerStatic = new byte[32] }, Data("off", 5))));
        foreach (var bad in new[] { "{}", Text("off", "on", 0), Text("off", "on", 5).Replace(Origin, "not-a-device"), Text("off", "maybe", 5), Text("off", "on", 5).Replace("\"v\":1", "\"v\":2") })
        { Assert.Throws<ArgumentException>(() => flags.HandlePeer(Peer, JsonDocument.Parse(bad).RootElement)); }
        Assert.False(File.Exists(Record));
        Assert.True(flags.MessagingOn);
    }

    [Fact]
    public void A_higher_version_then_origin_applies_and_concurrent_sets_converge()
    {
        var other = Directory.CreateDirectory(folder + "-b").FullName;
        try
        {
            const string High = "fedcba9876543210fedcba9876543210";
            var (a, b) = (new FleetFlags(folder, Origin), new FleetFlags(other, High));
            a.Set(false, true, DateTimeOffset.UtcNow, Origin);
            b.Set(true, false, DateTimeOffset.UtcNow, High);
            Assert.False(Applied(b.HandlePeer(Peer, JsonSerializer.SerializeToElement(a.Snapshot()!.View()))));
            Assert.True(Applied(a.HandlePeer(Peer, JsonSerializer.SerializeToElement(b.Snapshot()!.View()))));
            Assert.Equal(b.Snapshot(), a.Snapshot());
            Assert.False(Applied(a.HandlePeer(Peer, Data("off", 1))));
            Assert.True(Applied(a.HandlePeer(Peer, Data("off", 2))));
            Assert.Equal((2L, false), (a.Snapshot()!.Version, a.MessagingOn));
            Assert.Equal(3, a.Set(true, true, DateTimeOffset.UtcNow, Origin).Version);
        }
        finally { Directory.Delete(other, true); }
    }

    [Fact]
    public void A_received_on_never_lifts_a_kill_and_a_received_off_stops_sends_at_once()
    {
        var (flags, kill) = (new FleetFlags(folder, Origin), new Kill { On = false });
        var mode = new FleetMode(kill, flags);
        flags.HandlePeer(Peer, Data("on", 1));
        Assert.False(mode.On || mode.RelayOn);
        kill.On = true;
        Assert.True(mode.On);
        flags.HandlePeer(Peer, Data("off", 2));
        Assert.False(mode.On || mode.RelayOn);
        flags.HandlePeer(Peer, Data("on", 3));
        Assert.True(mode.On && mode.RelayOn);
    }

    [Fact]
    public void An_unreadable_record_refuses_an_equal_version_rollback_from_a_peer()
    {
        File.WriteAllText(Record, Text("off", "off", 10).Replace(Origin, "ffffffffffffffffffffffffffffffff"));
        var flags = new FleetFlags(folder, Origin);
        File.WriteAllText(Record, "{");
        Assert.False(flags.Apply(FleetFlags.Record.Default with { Version = 10, Origin = "00000000000000000000000000000000", SetAt = DateTimeOffset.UtcNow }));
        Assert.False(flags.MessagingOn);
        Assert.True(flags.Apply(FleetFlags.Record.Default with { Version = 11, Origin = Origin, SetAt = DateTimeOffset.UtcNow }));
    }

    [Fact]
    public void A_set_past_the_last_version_fails_and_writes_nothing()
    {
        var last = Text("off", "off", FleetFlags.MaxVersion);
        File.WriteAllText(Record, last);
        var flags = new FleetFlags(folder, Origin);
        Assert.Equal(FleetFlags.MaxVersion, flags.Snapshot()!.Version);
        Assert.Throws<InvalidOperationException>(() => flags.Set(true, true, DateTimeOffset.UtcNow, Origin));
        Assert.Equal(last, File.ReadAllText(Record));
        Assert.Throws<ArgumentException>(() => flags.HandlePeer(Peer, Data("on", FleetFlags.MaxVersion + 1)));
    }

    [Fact]
    public async Task A_stalled_flag_push_does_not_delay_the_kill_push()
    {
        using var stop = new CancellationTokenSource();
        var (kills, count) = (new TaskCompletionSource(), 0);
        var flagLoop = PushLoop.RunAsync(TimeSpan.FromMilliseconds(10), t => Task.Delay(Timeout.Infinite, t), () => false, _ => { }, stop.Token);
        var killLoop = PushLoop.RunAsync(TimeSpan.FromMilliseconds(10),
            _ => ++count == 1 ? throw new IOException() : count == 3 && kills.TrySetResult() ? Task.CompletedTask : Task.CompletedTask, () => false, _ => { }, stop.Token);
        await kills.Task.WaitAsync(TimeSpan.FromSeconds(10));
        stop.Cancel();
        await Task.WhenAll(flagLoop, killLoop).WaitAsync(TimeSpan.FromSeconds(10));
    }
}
