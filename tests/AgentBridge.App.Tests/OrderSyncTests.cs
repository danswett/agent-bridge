using System.Text;
using System.Text.Json.Nodes;
using AgentBridge.App.Core;
using Xunit;

public sealed class OrderSyncTests
{
    internal const string Group = "00000000-0000-4000-8000-000000000001";
    internal static string Tag(int n) => string.Concat(Enumerable.Repeat(n.ToString(), 32));

    static JsonObject Obj(int n, int counter = 1) => JsonNode.Parse($$"""
        {"v":1,"d":["{{Tag(n)}}"],"h":["host"],"r":{"0\nrow{{n}}":[{{counter}},0,"a",1]},
         "m":{"0\nrow{{n}}":[{{counter}},0,"{{Group}}"]},"g":{"{{Group}}":[{{counter}},0,"Group {{n}}"]},
         "x":{"r":{},"m":{},"g":{} } }
        """)!.AsObject();
    static string Record(int n, int counter = 1) => OrderRecord.Canonical(Obj(n, counter));

    internal sealed class Sealer : IOrderSealer
    {
        public Func<string, Task<byte[]>>? SealHook;
        public Task<byte[]> Seal(string text) => SealHook?.Invoke(text) ?? Plain(text);
        public static Task<byte[]> Plain(string text) => Task.FromResult(new byte[106].Concat(Encoding.UTF8.GetBytes(text)).ToArray());
        public Task<string> Open(byte[] body) => Task.FromResult(Encoding.UTF8.GetString(body, 106, body.Length - 106));
    }

    internal sealed class Clock : TimeProvider
    {
        public long Now;
        public override long TimestampFrequency => 1000;
        public override long GetTimestamp() => Now;
    }

    internal sealed class Relay : IOrderTransport
    {
        public long Version;
        public byte[]? Body;
        public List<long> Calls = [];
        public int Gets;
        public string Mode = "online";
        public Func<OrderGetResult?>? GetHook;
        public Func<long, byte[], Task<OrderPutResult>>? PutHook;
        public Task<OrderGetResult> Get()
        {
            Gets++;
            if (GetHook?.Invoke() is { } hooked) { return Task.FromResult(hooked); }
            if (Mode == "offline") { throw new IOException("offline"); }
            return Task.FromResult(new OrderGetResult(OrderTransportStatus.Ok, Version, Body?.ToArray()));
        }
        public Task<OrderPutResult> Put(long version, byte[] body) => PutHook?.Invoke(version, body) ?? Commit(version, body);
        public Task<OrderPutResult> Commit(long version, byte[] body)
        {
            Calls.Add(version);
            if (Mode == "offline") { throw new IOException("offline"); }
            if (version != Version) { return Task.FromResult(new OrderPutResult(OrderTransportStatus.Conflict)); }
            Body = body.ToArray(); Version++;
            if (Mode == "lost-ack") { throw new IOException("ack lost after commit"); }
            return Task.FromResult(new OrderPutResult(OrderTransportStatus.Ok, Version));
        }
        public async Task<JsonObject> Remote() => OrderRecord.ParseOrder(await new Sealer().Open(Body!));
    }

    sealed class Device : IOrderStore
    {
        public string Local, Drawn;
        public List<string> Batches = [];
        public Func<string>? ReadHook;
        public readonly OrderSync Sync;
        public Device(Relay server, string initial, TimeProvider? clock = null, Sealer? sealer = null)
        {
            Local = Drawn = initial;
            Sync = new(server, sealer ?? new Sealer(), this, clock ?? new Clock());
        }
        public string Read() => ReadHook?.Invoke() ?? Local;
        public void Write(string text) => Local = text;
        public void ApplyBatch(string text) { Drawn = text; Batches.Add(text); }
    }

    [Theory]
    [InlineData(1, 2)]
    [InlineData(2, 1)]
    public async Task Two_devices_and_an_offline_editor_converge_in_either_arrival_order(int first, int second)
    {
        var server = new Relay();
        var devices = new[] { 1, 2, 3 }.Select(n => new Device(server, Record(n))).ToArray();
        var offline = devices[2];
        server.Mode = "offline";
        Assert.Equal(OrderSyncState.NotFullySynced, (await offline.Sync.Push()).State);
        Assert.Equal(Record(3), offline.Local);
        server.Mode = "online";
        foreach (var n in new[] { first, second }) { await devices[n - 1].Sync.Push(); }
        await offline.Sync.Pull();
        foreach (var d in devices)
        {
            await d.Sync.Pull();
            var rec = OrderRecord.ParseOrder(d.Local);
            Assert.Equal(["0\nrow1", "0\nrow2", "0\nrow3"], rec["r"]!.AsObject().Select(p => p.Key).Order());
            Assert.Equal(3, rec["m"]!.AsObject().Count);
            Assert.Equal("Group 3", rec["g"]![Group]![2]!.GetValue<string>());
            d.Sync.ReleaseBatch();
        }
        Assert.Equal(devices[0].Local, offline.Local);
        Assert.Equal(devices[1].Drawn, offline.Drawn);
    }

    [Fact]
    public async Task A_lost_compare_and_swap_rereads_and_merges_both_edits()
    {
        var server = new Relay();
        var race = true;
        server.PutHook = async (v, body) =>
        {
            if (race) { race = false; server.Body = await Sealer.Plain(Record(2)); server.Version = 1; }
            return await server.Commit(v, body);
        };
        var a = new Device(server, Record(1));
        Assert.Equal(OrderSyncState.Synced, (await a.Sync.Push()).State);
        Assert.Equal([0L, 1L], server.Calls);
        Assert.Equal(2, (await server.Remote())["r"]!.AsObject().Count);
        Assert.Equal(Record(1), a.Drawn);
    }

    [Fact]
    public async Task Remote_changes_persist_but_draw_one_latest_batch_only_at_release()
    {
        var server = new Relay();
        Device a = new(server, Record(1)), b = new(server, Record(2));
        await b.Sync.Push(); await a.Sync.OnChanged(server.Version);
        b.Local = Record(2, 2); await b.Sync.Push(); await a.Sync.OnChanged(server.Version);
        Assert.Equal(Record(1), a.Drawn); Assert.Empty(a.Batches);
        Assert.True(a.Sync.ReleaseBatch());
        Assert.Equal(a.Local, a.Drawn); Assert.Single(a.Batches);
        Assert.False(a.Sync.ReleaseBatch());
    }

    [Fact]
    public async Task Invalid_future_and_oversized_records_are_ignored_whole()
    {
        var invalid = Obj(2); invalid["sort"] = "private";
        var future = Obj(2); future["v"] = 2;
        foreach (var body in new[] { await Sealer.Plain(OrderRecord.Canonical(invalid)), await Sealer.Plain(OrderRecord.Canonical(future)), new byte[65537] })
        {
            var server = new Relay { Body = body, Version = 1 };
            var a = new Device(server, Record(1));
            Assert.Equal(OrderSyncState.NotFullySynced, (await a.Sync.Push()).State);
            Assert.Equal(Record(1), a.Local); Assert.False(a.Sync.ReleaseBatch()); Assert.Empty(server.Calls);
            server.Body = null; server.Version = 0;
            Assert.Equal(OrderSyncState.Synced, (await a.Sync.Pull()).State);
            Assert.Single(server.Calls);
        }
    }

    [Fact]
    public async Task The_rolling_budget_queues_the_31st_write_until_the_window_passes()
    {
        var clock = new Clock();
        var server = new Relay();
        var a = new Device(server, Record(1), clock);
        for (var n = 1; n <= 31; n++) { a.Local = Record(1, n); await a.Sync.Push(); }
        Assert.Equal(30, server.Calls.Count);
        Assert.Equal(new OrderSyncResult(OrderSyncState.NotFullySynced, "write-budget"), await a.Sync.Push());
        clock.Now = 60000;
        Assert.Equal(OrderSyncState.Synced, (await a.Sync.Pull()).State);
        Assert.Equal(31, server.Calls.Count);
        Assert.Equal(31, (await server.Remote())["r"]!["0\nrow1"]![0]!.GetValue<double>());
    }

    [Fact]
    public async Task Budget_is_reserved_at_send_time_after_a_slow_seal()
    {
        var clock = new Clock();
        var server = new Relay();
        var sealer = new Sealer { SealHook = text => { if (server.Calls.Count == 0) { clock.Now = 60000; } return Sealer.Plain(text); } };
        var a = new Device(server, Record(1), clock, sealer);
        for (var n = 1; n <= 31; n++) { a.Local = Record(1, n); await a.Sync.Push(); }
        Assert.Equal(30, server.Calls.Count);
    }

    [Fact]
    public async Task Account_local_fields_and_noncanonical_input_never_reach_the_transport()
    {
        foreach (var key in new[] { "sort", "activeOrder", "deviceOrder", "collapsedGroups", "activeItem", "title", "markers" })
        {
            var server = new Relay();
            var value = Obj(1); value[key] = "PRIVATE";
            var a = new Device(server, OrderRecord.Canonical(value));
            Assert.Equal(OrderSyncState.NotFullySynced, (await a.Sync.Push()).State);
            Assert.Empty(server.Calls);
        }
        var s = new Relay();
        Assert.Equal(OrderSyncState.NotFullySynced, (await new Device(s, " " + Record(1)).Sync.Push()).State);
        Assert.Empty(s.Calls);
    }

    [Fact]
    public async Task A_lost_acknowledgement_is_reconciled_by_reading_not_replaying()
    {
        var server = new Relay { Mode = "lost-ack" };
        var a = new Device(server, Record(1));
        Assert.Equal(OrderSyncState.NotFullySynced, (await a.Sync.Push()).State);
        server.Mode = "online";
        Assert.Equal(OrderSyncState.Synced, (await a.Sync.Pull()).State);
        Assert.Single(server.Calls); Assert.True(server.Gets >= 2);
    }

    [Fact]
    public async Task Retry_exhaustion_keeps_edits_and_fails_closed()
    {
        var server = new Relay();
        server.PutHook = (v, _) => { server.Calls.Add(v); return Task.FromResult(new OrderPutResult(OrderTransportStatus.Conflict)); };
        var a = new Device(server, Record(1));
        Assert.Equal(new OrderSyncResult(OrderSyncState.NotFullySynced, "retry-limit"), await a.Sync.Push());
        Assert.Equal(3, server.Calls.Count); Assert.Equal(Record(1), a.Local);
    }

    [Fact]
    public async Task Simultaneous_pushes_coalesce_and_edits_made_while_writing_are_kept()
    {
        var server = new Relay();
        var a = new Device(server, Record(1));
        var results = await Task.WhenAll(a.Sync.Push(), a.Sync.Push(), a.Sync.Push());
        Assert.All(results, r => Assert.Equal(OrderSyncState.Synced, r.State));
        Assert.Single(server.Calls);
        var b = new Device(server, Record(2));
        server.PutHook = (v, body) =>
        {
            var next = OrderRecord.ParseOrder(b.Local); next["r"]!["0\nrow2"]![0] = 4;
            b.Local = OrderRecord.Canonical(next);
            return server.Commit(v, body);
        };
        Assert.Equal(OrderSyncState.Synced, (await b.Sync.Push()).State);
        Assert.NotNull(OrderRecord.ParseOrder(b.Local)["r"]!["0\nrow1"]);
        Assert.Equal(4, (await server.Remote())["r"]!["0\nrow2"]![0]!.GetValue<double>());
    }

    [Fact]
    public async Task Tombstone_days_survive_merging_and_omitted_rows_are_not_deleted()
    {
        var server = new Relay();
        var dead = Obj(2); dead["r"]!.AsObject().Remove("0\nrow2"); dead["x"]!["r"]!["0\nrow2"] = new JsonArray(2, 0, 100);
        Device a = new(server, Record(1)), b = new(server, OrderRecord.Canonical(dead));
        await b.Sync.Push(); await a.Sync.Pull(); await a.Sync.Push();
        var rec = await server.Remote();
        Assert.Equal(100, rec["x"]!["r"]!["0\nrow2"]![2]!.GetValue<double>());
        Assert.NotNull(rec["r"]!["0\nrow1"]);
    }

    [Fact]
    public async Task Conflicting_days_on_one_tombstone_are_refused()
    {
        var dead = Obj(1); dead["r"]!.AsObject().Remove("0\nrow1"); dead["x"]!["r"]!["0\nrow1"] = new JsonArray(2, 0, 100);
        var local = OrderRecord.Canonical(dead);
        dead["x"]!["r"]!["0\nrow1"]![2] = 101;
        var server = new Relay { Body = await Sealer.Plain(OrderRecord.Canonical(dead)), Version = 1 };
        var a = new Device(server, local);
        Assert.Equal(OrderSyncState.NotFullySynced, (await a.Sync.Pull()).State);
        Assert.Equal(local, a.Local); Assert.Empty(server.Calls);
    }

    [Fact]
    public async Task Over_limit_unions_preserve_the_entire_local_record()
    {
        var many = Obj(2);
        many["r"] = new JsonObject(Enumerable.Range(0, 501).Select(n => KeyValuePair.Create($"0\nitem{n}", (JsonNode?)new JsonArray(1, 0, "a", 0))));
        var server = new Relay { Body = await Sealer.Plain(OrderRecord.Canonical(many)), Version = 1 };
        var a = new Device(server, Record(1));
        Assert.Equal(OrderSyncState.NotFullySynced, (await a.Sync.Pull()).State);
        many["r"]!.AsObject().Remove("0\nitem500");
        server.Body = await Sealer.Plain(OrderRecord.Canonical(many));
        Assert.Equal(OrderSyncState.NotFullySynced, (await a.Sync.Pull()).State);
        Assert.Equal(Record(1), a.Local); Assert.Empty(server.Calls); Assert.False(a.Sync.ReleaseBatch());
    }

    [Fact]
    public async Task Waiting_and_sealer_failures_are_explicit_and_keep_edits()
    {
        var server = new Relay();
        var a = new Device(server, Record(1));
        Assert.Equal(OrderSyncState.Waiting, a.Sync.Result.State);
        server.GetHook = () => new OrderGetResult(OrderTransportStatus.Waiting);
        Assert.Equal(new OrderSyncResult(OrderSyncState.Waiting, "transport-waiting"), await a.Sync.Push());
        server.GetHook = null;
        var refusing = new Device(server, Record(1), sealer: new Sealer { SealHook = _ => throw new InvalidOperationException("test-only refusal") });
        Assert.Equal("sealer-seal", (await refusing.Sync.Push()).Reason);
        Assert.Empty(server.Calls);
        Assert.Equal(OrderSyncState.Synced, (await a.Sync.Pull()).State);
    }

    [Fact]
    public async Task A_push_queued_by_a_completing_cycle_is_not_stranded()
    {
        var server = new Relay();
        var a = new Device(server, Record(1));
        Task<OrderSyncResult>? late = null;
        a.ReadHook = () =>
        {
            if (server.Version == 1 && late is null) { a.Local = Record(1, 2); late = a.Sync.Push(); }
            return a.Local;
        };
        await a.Sync.Push(); await late!;
        Assert.Equal(2, (await server.Remote())["r"]!["0\nrow1"]![0]!.GetValue<double>());
        Assert.Equal(OrderSyncState.Synced, a.Sync.Result.State);
    }

    [Fact]
    public async Task A_reentrant_push_shares_the_flight()
    {
        var server = new Relay();
        var a = new Device(server, Record(1));
        Task<OrderSyncResult>? extra = null;
        server.GetHook = () => { extra ??= a.Sync.Push(); return null; };
        await a.Sync.Push(); await extra!;
        Assert.Single(server.Calls);
        Assert.Equal(OrderSyncState.Synced, a.Sync.Result.State);
        var gets = server.Gets;
        Assert.Equal(OrderSyncState.Synced, (await a.Sync.OnChanged(1)).State);
        Assert.Equal(gets, server.Gets);
        Assert.Equal("changed-version", (await a.Sync.OnChanged(-1)).Reason);
    }
}
