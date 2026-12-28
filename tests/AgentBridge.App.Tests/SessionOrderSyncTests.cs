using AgentBridge.App.Core;
using Xunit;

// Your order roams (#759, session-order-roaming.md §5 and §7; pwa/test/unit/order-roam.test.mjs): moves and pins are row
// registers, and a synced record draws only at ReleaseBatch.
public sealed class SessionOrderSyncTests : IDisposable
{
    readonly string folder = Path.Combine(Path.GetTempPath(), "abs-" + Guid.NewGuid().ToString("N")[..8]);

    public void Dispose()
    {
        try { Directory.Delete(folder, recursive: true); } catch (DirectoryNotFoundException) { }
    }

    static readonly OrderEntry[] List = [E("a", 3), E("b", 2), E("c", 1)];
    static OrderEntry E(string id, int minute) => new("h1", Make.Session(id, updated: Make.T0.AddMinutes(minute)));
    static string K(string id) => SessionOrder.KeyOf("h1", id);

    sealed class Device
    {
        public readonly SessionOrder Order;
        public readonly OrderSync Sync;
        public int Own, Applied;

        public Device(OrderSyncTests.Relay server, string? path = null)
        {
            Order = new(path);
            Order.Arrange(List);
            Order.OwnEdited += () => Own++;
            Order.BatchApplied += () => Applied++;
            Sync = new(server, new OrderSyncTests.Sealer(), Order.SyncStore(() => 20000), new OrderSyncTests.Clock());
        }

        public string View() => View(Order);
        public static string View(SessionOrder order)
        {
            var r = order.Arrange(List);
            return string.Join(",", r.Pinned.Select(e => e.Session.Id)) + "|" + string.Join(",", r.Sessions.Select(e => e.Session.Id));
        }
    }

    [Fact]
    public void KeyBetween_is_strictly_between_its_bounds_and_spread_is_ordered()
    {
        foreach (var (lo, hi) in new[] { ("", null), ("", "a"), ("a", "b"), ("a", "a1"), ("az", "b"), ("zz", null), ("a0", "a01"), ("", "001") })
        {
            var k = OrderRows.KeyBetween(lo, hi)!;
            Assert.True(string.CompareOrdinal(k, lo) > 0 && (hi is null || string.CompareOrdinal(k, hi) < 0) && k.Length <= 32, $"{lo}..{hi} gave {k}");
        }
        Assert.Null(OrderRows.KeyBetween("a", "a"));
        Assert.Null(OrderRows.KeyBetween("b", "a"));
        Assert.Null(OrderRows.KeyBetween("a", "a0"));
        Assert.Null(OrderRows.KeyBetween(new string('z', 32), null));
        var s = OrderRows.Spread(500);
        Assert.True(s.Zip(s.Skip(1)).All(p => string.CompareOrdinal(p.First, p.Second) < 0) && s.All(k => k.Length == 3));
    }

    [Fact]
    public async Task A_move_and_a_pin_draw_on_another_device_only_at_release()
    {
        var server = new OrderSyncTests.Relay();
        Device one = new(server), two = new(server);
        Assert.True(one.Order.Place(K("c"), K("a"), false));
        one.Order.SetPinned(K("b"), true);
        Assert.Equal(2, one.Own);
        Assert.Equal(OrderSyncState.Synced, (await one.Sync.Push()).State);
        Assert.Equal(OrderSyncState.Synced, (await two.Sync.Pull()).State);
        Assert.Equal("|a,b,c", two.View());
        Assert.Equal(0, two.Applied);
        Assert.True(two.Sync.ReleaseBatch());
        Assert.Equal("b|c,a", two.View());
        Assert.Equal(one.View(), two.View());
        Assert.True(two.Order.IsPinned(K("b")));
        Assert.Equal((0, 1), (two.Own, two.Applied));
    }

    [Fact]
    public async Task Groups_roam_and_a_move_made_while_a_record_is_staged_survives_the_batch()
    {
        var server = new OrderSyncTests.Relay();
        Device one = new(server), two = new(server);
        var id = one.Order.Groups.Create("Builds");
        one.Order.Groups.SetGroup(K("c"), id);
        await one.Sync.Push();
        await two.Sync.Pull();
        Assert.True(two.Order.Place(K("b"), K("a"), false));
        Assert.Empty(two.Order.Groups.Items);
        two.Sync.ReleaseBatch();
        Assert.Equal([new SessionGroup(id, "Builds")], two.Order.Groups.Items);
        Assert.Equal(id, two.Order.Groups.GroupOf(K("c")));
        Assert.Equal("|b,a,c", two.View());
        await two.Sync.Push();
        await one.Sync.Pull();
        one.Sync.ReleaseBatch();
        Assert.Equal(two.View(), one.View());
        one.Order.Groups.Delete(id);
        await one.Sync.Push();
        await two.Sync.Pull();
        two.Sync.ReleaseBatch();
        Assert.Empty(two.Order.Groups.Items);
        Assert.True((await server.Remote())["x"]!["g"]!.AsObject().ContainsKey(id));
    }

    [Fact]
    public async Task A_group_edit_made_while_a_record_is_staged_survives_the_batch_and_counts_as_own()
    {
        var server = new OrderSyncTests.Relay();
        Device one = new(server), two = new(server);
        var id = one.Order.Groups.Create("Builds");
        await one.Sync.Push();
        await two.Sync.Pull();
        two.Sync.ReleaseBatch();
        one.Order.Groups.Rename(id, "CI");
        one.Order.Groups.Rename(id, "Nightly");
        await one.Sync.Push();
        await two.Sync.Pull();
        var own = two.Own;
        two.Order.Groups.Rename(id, "Mine");
        Assert.Equal(own + 1, two.Own);
        two.Sync.ReleaseBatch();
        Assert.Equal([new SessionGroup(id, "Mine")], two.Order.Groups.Items);
        await two.Sync.Push();
        await one.Sync.Pull();
        one.Sync.ReleaseBatch();
        Assert.Equal([new SessionGroup(id, "Mine")], one.Order.Groups.Items);

        var before = (int)(DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() / 86400000);
        own = one.Own;
        one.Order.Groups.Delete(id);
        var after = (int)(DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() / 86400000);
        Assert.Equal(own + 1, one.Own);
        await one.Sync.Push();
        var day = (int)(await server.Remote())["x"]!["g"]![id]![2]!.GetValue<double>();
        Assert.InRange(day, before, after);  // the delete's own day, not the store's fallback (20000)
    }

    [Fact]
    public async Task The_stored_record_survives_a_reload_staged_part_included()
    {
        var path = Path.Combine(folder, "order.json");
        var server = new OrderSyncTests.Relay();
        var one = new Device(server);
        one.Order.Place(K("c"), K("a"), false);
        await one.Sync.Push();
        var two = new Device(server, path);
        await two.Sync.Pull();
        var again = new SessionOrder(path);
        Assert.Equal(two.Order.SyncStore().Read(), again.SyncStore().Read());
        again.SyncStore().ApplyBatch(again.SyncStore().Read());
        Assert.Equal("|c,a,b", Device.View(again));
    }

    [Fact]
    public async Task A_record_staged_before_a_restart_is_drawn_by_the_next_sync_at_release()
    {
        var path = Path.Combine(folder, "order.json");
        var server = new OrderSyncTests.Relay();
        var one = new Device(server);
        one.Order.Place(K("c"), K("a"), false);
        await one.Sync.Push();
        await new Device(server, path).Sync.Pull();
        var again = new SessionOrder(path);
        Assert.Equal("|a,b,c", Device.View(again));
        var sync = new OrderSync(server, new OrderSyncTests.Sealer(), again.SyncStore(() => 20000), new OrderSyncTests.Clock());
        Assert.Equal(OrderSyncState.Synced, (await sync.Pull()).State);
        Assert.True(sync.ReleaseBatch());
        Assert.Equal("|c,a,b", Device.View(again));
    }

    [Fact]
    public void Rows_a_group_delete_lifts_keep_their_place_when_its_own_record_is_applied()
    {
        var order = new SessionOrder(null);
        order.Arrange(List);
        var id = order.Groups.Create("Builds");
        order.Groups.SetGroup(K("c"), id);
        order.SetPinned(K("a"), true);
        order.SetPinned(K("a"), false);
        order.Groups.Delete(id);
        Assert.Equal("|c,a,b", Device.View(order));
        var store = order.SyncStore(() => 20000);
        store.ApplyBatch(store.Read());
        Assert.Equal("|c,a,b", Device.View(order));
    }

    [Fact]
    public void This_machines_own_rows_are_not_exported_under_the_local_sentinel()
    {
        var order = new SessionOrder(null);
        var local = new OrderEntry(Machine.LocalKey, Make.Session("d", updated: Make.T0));
        order.Arrange([.. List, local]);
        order.SetPinned(local.Key, true);
        order.Groups.SetGroup(local.Key, order.Groups.Create("Builds"));
        order.SetPinned(K("b"), true);
        var record = System.Text.Json.Nodes.JsonNode.Parse(order.SyncStore(() => 20000).Read())!;
        Assert.Equal(["h1"], record["h"]!.AsArray().Select(h => (string)h!));
    }

    [Fact]
    public async Task A_legacy_group_tombstone_gets_one_day_that_is_kept()
    {
        var path = Path.Combine(folder, "order.json");
        var first = new SessionOrder(path);
        first.Arrange(List);
        var id = first.Groups.Create("Builds");
        first.Groups.Delete(id);
        var file = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(path))!;
        Assert.True(file["groupRecords"]!["groups"]![id]!.AsObject().Remove("day"));
        File.WriteAllText(path, file.ToJsonString());

        var server = new OrderSyncTests.Relay();
        var order = new SessionOrder(path);
        var day = 20000;
        var sync = new OrderSync(server, new OrderSyncTests.Sealer(), order.SyncStore(() => day), new OrderSyncTests.Clock());
        Assert.Equal(OrderSyncState.Synced, (await sync.Push()).State);
        day = 20001;
        Assert.Equal(OrderSyncState.Synced, (await sync.Push()).State);
        var kept = System.Text.Json.Nodes.JsonNode.Parse(new SessionOrder(path).SyncStore(() => 20002).Read())!;
        Assert.Equal(20000, (int)kept["x"]!["g"]![id]![2]!.GetValue<double>());
    }

    [Fact]
    public void A_list_with_no_room_left_between_two_keys_is_rekeyed_in_its_drawn_order()
    {
        var order = new SessionOrder(null);
        order.Arrange(List);
        for (var i = 0; i < 70; i++) { Assert.True(order.Place(K(i % 2 == 1 ? "b" : "c"), K("a"), true)); }
        var rec = OrderRecord.ParseOrder(order.SyncStore().Read());
        Assert.All(rec["r"]!.AsObject(), p => Assert.True(p.Value![2]!.GetValue<string>().Length <= 32));
        var copy = new SessionOrder(null);
        copy.Arrange(List);
        copy.SyncStore().ApplyBatch(order.SyncStore().Read());
        Assert.Equal(Device.View(order), Device.View(copy));
    }

    [Fact]
    public void An_order_that_cannot_be_kept_refuses_synced_records()
    {
        var bad = Path.Combine(folder, "locked");
        Directory.CreateDirectory(Path.Combine(bad, "order.json"));
        var order = new SessionOrder(Path.Combine(bad, "order.json"));
        order.Arrange(List);
        var text = new SessionOrder(null).SyncStore().Read();
        Assert.False(order.Usable);
        Assert.Equal("unavailable", Assert.Throws<OrderRecordException>(() => order.SyncStore().ApplyBatch(text)).Message);
    }
}
