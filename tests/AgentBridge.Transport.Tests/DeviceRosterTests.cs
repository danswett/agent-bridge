using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using AgentBridge.Relay;
using AgentBridge.Roster;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Time.Testing;
using Xunit;

namespace AgentBridge.Transport.Tests;

// The relay's copy of an account's signed device roster (docs/protocol/devices.md): it keeps only
// entries that are valid against its own copy, and never decides who may connect.
public class DeviceRosterTests
{
    static DeviceRoster Make(World w, IRosterStore? store = null, TimeProvider? time = null)
    {
        store ??= new MemoryRosterStore();
        time ??= new FakeTimeProvider(DateTimeOffset.UnixEpoch + w.Now);
        var options = new RelayOptions { TokenKey = Convert.ToBase64String(new byte[32]), Roster = { Time = time } };
        using var meters = new ServiceCollection().AddMetrics().BuildServiceProvider();
        var metrics = new RelayMetrics(meters.GetRequiredService<System.Diagnostics.Metrics.IMeterFactory>(), () => 0);
        return new DeviceRoster(options, metrics, NullLogger<DeviceRoster>.Instance, store);
    }

    sealed class RosterClock : TimeProvider
    {
        public TimeSpan Running;
        public DateTimeOffset Utc = DateTimeOffset.UnixEpoch;
        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
        public override long GetTimestamp() => Running.Ticks;
        public override DateTimeOffset GetUtcNow() => Utc;
    }

    [Fact]
    public async Task Record_admission_remembers_verified_probation_on_running_time_and_rechecks_removal()
    {
        var w = new World();
        w.Genesis();
        w.Add("+A", "G", "A", "G");
        w.Add("+C", "A", "C", "+A");
        var time = new RosterClock();
        var store = new MemoryRosterStore();
        var roster = Make(w, store, time);
        await roster.AppendAsync(w.AccountId, w.Labels.Select(l => Wire(w, l)).ToList());
        Assert.True(await roster.EnforceAsync(w.AccountId, w.Id("G")));
        var admission = (IRecordAdmission)roster;
        Assert.False(await admission.AdmitAsync(w.AccountId, w.Id("C"), default));
        time.Utc = time.Utc.AddYears(1);
        Assert.False(await admission.AdmitAsync(w.AccountId, w.Id("C"), default));
        time.Running = TimeSpan.FromHours(71);
        Assert.False(await admission.AdmitAsync(w.AccountId, w.Id("C"), default));
        time.Running = TimeSpan.FromHours(72);
        Assert.True(await admission.AdmitAsync(w.AccountId, w.Id("C"), default));
        Assert.False(await ((IRecordAdmission)Make(w, store, time)).AdmitAsync(w.AccountId, w.Id("C"), default));
        w.Remove("remove", "G", "+A", "+C");
        await roster.AppendAsync(w.AccountId, [Wire(w, "remove")]);
        Assert.False(await admission.AdmitAsync(w.AccountId, w.Id("C"), default));
    }

    static string Wire(World w, string label) => w.Entry(label).Canonical();

    sealed record LegacyStored(int V, string Generation, List<string> Entries, string? Mode);
    static byte[] LegacyRewrite(StoredRoster stored, string account)
    {
        var json = new JsonSerializerOptions(JsonSerializerDefaults.Web);
        var legacy = JsonSerializer.Deserialize<LegacyStored>(stored.Body, json)!;
        var entries = legacy.Entries.Select(w => Entry.Parse(Encoding.UTF8.GetBytes(w))).ToList();
        var verifier = new RosterVerifier(account, legacy.Generation, () => TimeSpan.Zero);
        verifier.Offer(entries);
        if (entries.Any(e => !verifier.Holds(e.Hash))) { throw new InvalidOperationException("stored device roster does not reconstruct"); }
        return JsonSerializer.SerializeToUtf8Bytes(legacy, json);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Record_admission_rejects_sibling_capSign_key_collisions_in_either_order(bool reverse)
    {
        var w = new World();
        w.Genesis();
        w.Add("+A", "G", "A", "G");
        w.AddV3("+P", "G", "P", "+A", World.Keys("Q").Dh);
        w.Add("+Q", "G", "Q", "+A");
        string[] adds = reverse ? ["+Q", "+P"] : ["+P", "+Q"];
        var roster = Make(w);
        var results = await roster.AppendAsync(w.AccountId, new[] { "G", "+A" }.Concat(adds).Select(l => Wire(w, l)).ToList());
        Assert.All(results!, r => Assert.Equal("accepted", r.Verdict));
        Assert.True(await roster.EnforceAsync(w.AccountId, w.Id("G")));
        var admission = (IRecordAdmission)roster;
        Assert.True(await admission.AdmitAsync(w.AccountId, w.Id("G"), default));
        Assert.False(await admission.AdmitAsync(w.AccountId, w.Id("Q"), default));
        Assert.False(await admission.AdmitAsync(w.AccountId, w.Id("P"), default));
    }

    static World Scenario()
    {
        var w = new World();
        w.Genesis();
        w.Add("addB", "G", "B", "G");
        return w;
    }

    [Fact]
    public async Task A_genesis_then_an_add_signed_by_a_rostered_device_are_kept_and_served()
    {
        var w = Scenario();
        var roster = Make(w);
        var r = await roster.AppendAsync(RosterFixture.Account, [Wire(w, "G"), Wire(w, "addB")]);
        Assert.Equal(["accepted", "accepted"], r!.Select(x => x.Verdict));
        var s = await roster.GetAsync(RosterFixture.Account);
        Assert.Equal(DeviceRoster.Observe, s!.Mode);
        Assert.Equal(2, s.Entries.Count);
        Assert.Equal(RosterFixture.Generation, s.Generation);
    }

    [Fact]
    public async Task An_entry_that_is_not_a_genesis_cannot_start_a_log()
    {
        var w = Scenario();
        var roster = Make(w);
        var r = await roster.AppendAsync(RosterFixture.Account, [Wire(w, "addB")]);
        Assert.Equal("refused", r![0].Verdict);
        Assert.Empty((await roster.GetAsync(RosterFixture.Account))!.Entries);
    }

    [Fact]
    public async Task A_genesis_for_another_account_cannot_start_this_ones_log()
    {
        var w = Scenario();
        var roster = Make(w);
        var r = await roster.AppendAsync("someone-else", [Wire(w, "G")]);
        Assert.Equal("refused", r![0].Verdict);
        Assert.Null((await roster.GetAsync("someone-else"))!.Generation);
    }

    [Fact]
    public async Task A_tampered_entry_is_refused_and_not_kept()
    {
        var w = Scenario();
        var roster = Make(w);
        await roster.AppendAsync(RosterFixture.Account, [Wire(w, "G")]);
        var good = Wire(w, "addB");
        var at = good.IndexOf("\"sig\":\"", StringComparison.Ordinal) + 7;
        var bad = good[..at] + (good[at] == 'A' ? 'B' : 'A') + good[(at + 1)..];
        Assert.NotEqual(good, bad);
        var r = await roster.AppendAsync(RosterFixture.Account, [bad]);
        Assert.Equal("refused", r![0].Verdict);
        Assert.Single((await roster.GetAsync(RosterFixture.Account))!.Entries);
    }

    [Fact]
    public async Task Garbage_is_refused_without_touching_the_log_and_a_repeat_is_a_duplicate()
    {
        var w = Scenario();
        var roster = Make(w);
        var r = await roster.AppendAsync(RosterFixture.Account, ["not an entry"]);
        Assert.Equal("refused", r![0].Verdict);
        await roster.AppendAsync(RosterFixture.Account, [Wire(w, "G")]);
        r = await roster.AppendAsync(RosterFixture.Account, [Wire(w, "G")]);
        Assert.Equal("duplicate", r![0].Verdict);
        Assert.Single((await roster.GetAsync(RosterFixture.Account))!.Entries);
    }

    [Fact]
    public async Task A_device_not_on_the_roster_cannot_add_one()
    {
        var w = Scenario();
        w.Add("evil", "Z", "Y", "G");
        var roster = Make(w);
        await roster.AppendAsync(RosterFixture.Account, [Wire(w, "G")]);
        var r = await roster.AppendAsync(RosterFixture.Account, [Wire(w, "evil")]);
        Assert.Equal("refused", r![0].Verdict);
        Assert.Single((await roster.GetAsync(RosterFixture.Account))!.Entries);
    }

    [Fact]
    public async Task A_removal_is_kept_with_the_over_budget_entries_it_brought_as_evidence()
    {
        var w = new World();
        w.Genesis();
        w.Add("+H", "G", "H", "G");
        for (var i = 0; i < RosterVerifier.SignerBudget + 1; i++) { w.Add($"+N{i}", "H", $"N{i}", "+H"); }
        w.Remove("R", "G", "+H", $"+N{RosterVerifier.SignerBudget}");
        var store = new MemoryRosterStore();
        var roster = Make(w, store);
        var wire = w.Labels.Select(l => Wire(w, l)).ToList();
        for (var i = 0; i < wire.Count; i += DeviceRoster.MaxPerAppend)
        {
            await roster.AppendAsync(RosterFixture.Account, [.. wire.Skip(i).Take(DeviceRoster.MaxPerAppend)]);
        }
        var again = Make(w, store);
        var s = await again.GetAsync(RosterFixture.Account);
        Assert.Equal(wire.Count, s!.Entries.Count);
        // Rebuilt from the store, the removal and its evidence are all still there.
        var r = await again.AppendAsync(RosterFixture.Account, [wire[^1], wire[^2]]);
        Assert.Equal(["duplicate", "duplicate"], r!.Select(x => x.Verdict));
    }

    static Entry Sized(Signed template, Entry parent, int size)
    {
        var json = System.Text.Json.Nodes.JsonNode.Parse(template.Body)!;
        json["prev"] = RosterFixture.Hashes([parent.Hash]);
        json["seq"] = parent.Body.Seq + 1;
        var body = RosterFixture.Bytes(json);
        for (var salt = 0; salt < 16; salt++)
        for (var signatureSize = 68; signatureSize <= 72; signatureSize++)
        {
            var padded = body.Concat(Enumerable.Repeat((byte)' ', size - body.Length - signatureSize)).ToArray();
            padded[body.Length + salt] = (byte)'\t';
            var sig = template.Signer.Sign(Entry.SignedBy(padded));
            if (padded.Length + sig.Length == size)
            {
                return Entry.Parse(System.Text.Encoding.UTF8.GetBytes(Entry.Canonical(padded, sig)));
            }
        }
        throw new InvalidOperationException("Could not construct an exact-size signed entry");
    }

    static async Task<(World World, MemoryRosterStore Store, DeviceRoster Roster, Entry Parent, IReadOnlyList<string> Before)> FullOrdinaryLog(string account = RosterFixture.Account, bool child = false)
    {
        var w = new World { AccountId = account };
        w.Genesis();
        w.Add("+H", "G", "H", "G");
        if (child) { w.Add("+F", "H", "F", "+H"); }
        var store = new MemoryRosterStore();
        var roster = Make(w, store);
        await roster.AppendAsync(w.AccountId, w.Labels.Select(l => Wire(w, l)).ToList());
        var parent = w.Entry(child ? "+F" : "+H");
        for (var i = 0; i < 24; i++)
        {
            var template = w.Add($"fill{i}", "G", $"F{i}", "G", kind: "host");
            var entry = Sized(template, parent, Entry.MaxBytes);
            var result = Assert.Single((await roster.AppendAsync(w.AccountId, [entry.Canonical()]))!);
            if (result.Verdict == "refused")
            {
                Assert.Equal("cap", result.Reason);
                var stored = (await store.ReadAsync(store.Names.Single(), default))!;
                Assert.InRange(stored.Body.Length, 105 * 1024, 116 * 1024);
                return (w, store, roster, parent, (await roster.GetAsync(w.AccountId))!.Entries);
            }
            Assert.Equal("accepted", result.Verdict);
            parent = entry;
        }
        throw new InvalidOperationException("Ordinary entries never reached their storage cap");
    }

    static (List<string> Entries, Entry Last) UnstoredAncestors(World w, Entry parent, int count)
    {
        var entries = new List<string>();
        for (var i = 0; i < count; i++)
        {
            parent = Sized(w.Rename($"e{i}", "H", "+H", "+H", $"e{i}"), parent, Entry.MaxBytes);
            entries.Add(parent.Canonical());
        }
        return (entries, parent);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Reserved_ancestry_survives_legacy_reads_and_writes_with_the_hosts_protocol_state(bool enforce)
    {
        var (w, store, roster, parent, _) = await FullOrdinaryLog(child: true);
        var ancestor = Sized(w.Add("ancestor", "H", "N", "+F"), parent, Entry.MaxBytes);
        var template = w.Remove("remove", "G", "+H", "+F", keep: ["+F"]);
        var body = System.Text.Json.Nodes.JsonNode.Parse(template.Body)!;
        body["keep"] = RosterFixture.Hashes([w.Entry("+F").Hash, ancestor.Hash]);
        var removal = Sized(new Signed("remove", RosterFixture.Bytes(body), World.Keys("G").Sign, null, null, null), ancestor, Entry.MaxRemoveBytes);
        Assert.All((await roster.AppendAsync(w.AccountId, [ancestor.Canonical(), removal.Canonical()]))!,
            r => Assert.Contains(r.Verdict, new[] { "accepted", "quarantined" }));
        if (enforce) { Assert.True(await roster.EnforceAsync(w.AccountId, w.Id("G"))); }
        var snapshot = (await Make(w, store).GetAsync(w.AccountId))!;
        var stored = (await store.ReadAsync(store.Names.Single(), default))!;
        var legacy = JsonSerializer.Deserialize<LegacyStored>(stored.Body, new JsonSerializerOptions(JsonSerializerDefaults.Web))!;
        Assert.Equal(snapshot.Entries, legacy.Entries);
        foreach (var entries in new[] { snapshot.Entries, legacy.Entries })
        {
            var (check, verifier) = Host.HostRoster.Read(new Transport.RelayRoster(snapshot.Mode, snapshot.Generation, entries), w.AccountId, () => TimeSpan.Zero);
            Assert.Equal(0, check.Refused);
            Assert.False(verifier!.State.Active.ContainsKey(w.Id("H")));
            Assert.True(verifier.State.Active.ContainsKey(w.Id("N")));
        }
        await store.WriteAsync(store.Names.Single(), LegacyRewrite(stored, w.AccountId), stored.ETag, default);
        var again = Make(w, store);
        Assert.Equal(snapshot.Entries, (await again.GetAsync(w.AccountId))!.Entries);
        Assert.True(await again.EnforceAsync(w.AccountId, w.Id("G")));
        Assert.Equal(DeviceRoster.Admission.Removed, await again.AdmissionAsync(w.AccountId, w.Id("H")));
        Assert.Equal(DeviceRoster.Admission.Approved, await again.AdmissionAsync(w.AccountId, w.Id("N")));
    }

    [Theory]
    [InlineData("outside")]
    [InlineData("kept")]
    [InlineData("self")]
    [InlineData("valid")]
    public async Task Storage_cap_ancestors_obey_evidence_rules_and_remain_evidence_after_replay(string kind)
    {
        var (w, store, roster, parent, before) = await FullOrdinaryLog(child: true);
        var template = kind switch
        {
            "outside" => w.Add("ancestor", "G", "Outside", "+F"),
            "kept" => w.Rename("ancestor", "F", "+F", "+F", "changed"),
            "self" => w.Rename("ancestor", "H", "+H", "+F", "changed"),
            _ => w.Add("ancestor", "H", "N", "+F"),
        };
        var ancestor = Sized(template, parent, Entry.MaxBytes);
        var removalTemplate = w.Remove("remove", kind == "self" ? "H" : "G", "+H", "+F",
            keep: kind is "kept" or "valid" ? ["+F"] : []);
        if (kind == "valid")
        {
            var body = System.Text.Json.Nodes.JsonNode.Parse(removalTemplate.Body)!;
            body["keep"] = RosterFixture.Hashes([w.Entry("+F").Hash, ancestor.Hash]);
            removalTemplate = new Signed("remove", RosterFixture.Bytes(body), World.Keys("G").Sign, null, null, null);
        }
        var removal = Sized(removalTemplate, ancestor, Entry.MaxRemoveBytes);
        var results = (await roster.AppendAsync(w.AccountId, [ancestor.Canonical(), removal.Canonical()]))!;
        var again = Make(w, store);
        if (kind != "valid")
        {
            Assert.All(results, r => Assert.Equal("refused", r.Verdict));
            Assert.Equal("evidence", results[1].Reason);
            Assert.Equal(before, (await again.GetAsync(w.AccountId))!.Entries);
        }
        else
        {
            Assert.Equal("accepted", results[0].Verdict);
            Assert.Equal("quarantined", results[1].Verdict);
            Assert.Equal("evidence", results[0].Reason);
            var next = Wire(w, "remove");
            Assert.Equal("accepted", Assert.Single((await again.AppendAsync(w.AccountId, [next]))!).Verdict);
        }
        Assert.True(await again.EnforceAsync(w.AccountId, w.Id("G")));
        Assert.Equal(DeviceRoster.Admission.Approved, await Make(w, store).AdmissionAsync(w.AccountId, w.Id("F")));
        if (kind == "valid")
        {
            var persisted = (await store.ReadAsync(store.Names.Single(), default))!;
            Assert.Throws<InvalidOperationException>(() => LegacyRewrite(persisted, w.AccountId));
            Assert.Equal(DeviceRoster.Admission.Pending, await Make(w, store).AdmissionAsync(w.AccountId, w.Id("N")));
        }
    }

    [Theory]
    [Trait("Category", "Network")]
    [InlineData(1)]
    [InlineData(4)]
    public async Task Maximum_removals_with_unstored_ancestors_reach_the_reserve_over_the_socket(int ancestors)
    {
        var (w, store, _, parent, before) = await FullOrdinaryLog("1");
        await using var relay = await TestRelay.StartAsync(o =>
        {
            o.TokenKey = Convert.ToBase64String(new byte[32]);
            o.Roster.DevicesStore = store;
            o.Roster.Time = new FakeTimeProvider(DateTimeOffset.UnixEpoch + w.Now);
        });
        var roster = relay.App.Services.GetRequiredService<DeviceRoster>();
        var (entries, last) = UnstoredAncestors(w, parent, ancestors);
        entries.Add(Sized(w.Remove("remove", "G", "+H", "+H"), last, Entry.MaxRemoveBytes).Canonical());
        var device = await relay.ConnectAsync(relay.TokenFor(1, "octo"), "client");
        var reply = new TaskCompletionSource<JsonElement>(TaskCreationOptions.RunContinuationsAsynchronously);
        device.Relay.Unhandled += m => { if (m.GetProperty("t").GetString() == "roster-append-result") { reply.TrySetResult(m); } };
        var data = JsonSerializer.SerializeToUtf8Bytes(new { t = "roster-append", id = 1, entries, padding = "" });
        if (ancestors == 4)
        {
            data = JsonSerializer.SerializeToUtf8Bytes(new { t = "roster-append", id = 1, entries, padding = new string(' ', 108 * 1024 - data.Length) });
        }
        Assert.InRange(data.Length, Transport.Wire.MaxFrame + 1, 108 * 1024);
        await device.Relay.SendRawAsync(data, WebSocketMessageType.Text);
        Assert.Same(reply.Task, await Task.WhenAny(reply.Task, device.Relay.Completion).WaitAsync(TimeSpan.FromSeconds(10)));
        var results = (await reply.Task).GetProperty("results").EnumerateArray().ToArray();
        Assert.All(results.Take(ancestors), r => Assert.Equal("accepted", r.GetProperty("verdict").GetString()));
        Assert.Equal("quarantined", results[^1].GetProperty("verdict").GetString());
        Assert.All(results.Take(ancestors), r => Assert.Equal("evidence", r.GetProperty("reason").GetString()));
        Assert.Equal(before.Concat(entries), (await roster.GetAsync(w.AccountId))!.Entries);
        Assert.True(await roster.EnforceAsync(w.AccountId, w.Id("G")));
        Assert.Equal(DeviceRoster.Admission.Removed, await roster.AdmissionAsync(w.AccountId, w.Id("H")));
    }

    [Theory]
    [Trait("Category", "Network")]
    [InlineData("roster-append", 108 * 1024 + 1)]
    [InlineData("roster-append\",\"t\":\"roster-get", Transport.Wire.MaxFrame + 1)]
    [InlineData("records.put\",\"t\":\"roster-append", 108 * 1024 + 1)]
    public async Task Roster_append_frames_obey_their_own_bound_and_the_final_message_type(string type, int size)
    {
        await using var relay = await TestRelay.StartAsync();
        var device = await relay.ConnectAsync(relay.TokenFor(1, "octo"), "client");
        var prefix = "{\"t\":\"" + type + "\",\"padding\":\"";
        var data = Encoding.UTF8.GetBytes(prefix + new string('x', size - prefix.Length - 2) + "\"}");
        await device.Relay.SendRawAsync(data, WebSocketMessageType.Text);
        await device.Relay.Completion.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(CloseCodes.TooLarge, (int?)device.Relay.CloseStatus);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(4)]
    public async Task Removal_is_accepted_when_ordinary_entries_are_refused_with_cap(int ancestors)
    {
        var (w, store, roster, parent, before) = await FullOrdinaryLog();
        var (entries, last) = UnstoredAncestors(w, parent, ancestors);
        entries.Insert(0, Sized(w.Add("unrelated", "G", "Unrelated", "G"), parent, Entry.MaxBytes).Canonical());
        var removal = Sized(w.Remove("remove", "G", "+H", "+H"), last, Entry.MaxRemoveBytes);
        entries.Add(removal.Canonical());
        // An ordinary entry after the removal must not roll the revocation back.
        entries.Add(Sized(w.Add("late", "G", "Late", "G"), removal, Entry.MaxBytes).Canonical());
        var results = (await roster.AppendAsync(w.AccountId, entries))!;
        Assert.Equal(("refused", "cap"), (results[0].Verdict, results[0].Reason));
        Assert.All(results.Skip(1).Take(ancestors), r => { Assert.Equal("accepted", r.Verdict); Assert.Equal("evidence", r.Reason); });
        Assert.Equal(ancestors == 0 ? "accepted" : "quarantined", results[ancestors + 1].Verdict);
        Assert.Equal(("refused", "cap"), (results[^1].Verdict, results[^1].Reason));
        var again = Make(w, store);
        var snapshot = (await again.GetAsync(w.AccountId))!;
        Assert.Equal(before.Concat(entries.Skip(1).Take(ancestors + 1)), snapshot.Entries);
        var stored = (await store.ReadAsync(store.Names.Single(), default))!;
        Assert.True(stored.Body.Length <= DeviceRoster.MaxStoredBytes);
        Assert.Equal("duplicate", Assert.Single((await again.AppendAsync(w.AccountId, [removal.Canonical()]))!).Verdict);
        Assert.True(await again.EnforceAsync(w.AccountId, w.Id("G")));
        Assert.Equal(DeviceRoster.Admission.Removed, await again.AdmissionAsync(w.AccountId, w.Id("H")));
    }

    [Fact]
    public async Task Five_unstored_ancestors_are_refused_explicitly_without_spending_the_reserve()
    {
        var (w, store, roster, parent, before) = await FullOrdinaryLog();
        var (entries, last) = UnstoredAncestors(w, parent, 5);
        entries.Add(Sized(w.Remove("remove", "G", "+H", "+H"), last, Entry.MaxRemoveBytes).Canonical());
        var results = (await roster.AppendAsync(w.AccountId, entries))!;
        Assert.All(results, r => Assert.Equal("refused", r.Verdict));
        Assert.Equal("removal-ancestry", results[^1].Reason);
        Assert.Equal(before, (await Make(w, store).GetAsync(w.AccountId))!.Entries);
        var valid = Wire(w, "remove");
        Assert.Equal("accepted", Assert.Single((await roster.AppendAsync(w.AccountId, [valid]))!).Verdict);
    }

    [Fact]
    public async Task A_retried_removal_updates_its_original_result_when_its_ancestors_are_persisted()
    {
        var (w, store, roster, parent, _) = await FullOrdinaryLog();
        var (entries, last) = UnstoredAncestors(w, parent, 5);
        var retry = Sized(w.Remove("retry", "G", "+H", "+H"), last, Entry.MaxBytes);
        var persist = Sized(w.Remove("persist", "G", "+H", "+H"),
            Entry.Parse(System.Text.Encoding.UTF8.GetBytes(entries[3])), Entry.MaxBytes);
        var results = (await roster.AppendAsync(w.AccountId,
            [.. entries, retry.Canonical(), retry.Canonical(), persist.Canonical(), retry.Canonical()]))!;
        Assert.Equal("quarantined", results[^1].Verdict);
        Assert.Equal(results[^1], results[5]);
        Assert.Equal(results[^1], results[6]);
        Assert.Equal(1, (await Make(w, store).GetAsync(w.AccountId))!.Entries.Count(e => e == retry.Canonical()));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Children_of_a_same_append_retried_removal_do_not_reuse_persisted_evidence(bool removalChild)
    {
        var w = Scenario();
        var parent = "addB";
        for (var i = 0; i < RosterVerifier.RenamesPerAdd; i++)
        {
            w.Rename($"fill{i}", "B", "addB", parent, $"fill{i}");
            parent = $"fill{i}";
        }
        var store = new MemoryRosterStore();
        var roster = Make(w, store);
        Assert.All((await roster.AppendAsync(w.AccountId, w.Labels.Select(l => Wire(w, l)).ToList()))!,
            r => Assert.Equal("accepted", r.Verdict));
        var before = (await roster.GetAsync(w.AccountId))!.Entries;
        var entries = new List<string>();
        for (var i = 0; i < 5; i++)
        {
            w.Rename($"e{i}", "B", "addB", parent, $"e{i}");
            parent = $"e{i}";
            entries.Add(Wire(w, parent));
        }
        w.Remove("retry", "G", "addB", parent);
        w.Remove("persist", "G", "addB", "e3");
        if (removalChild) { w.Remove("child", "G", "G", "retry"); }
        else { w.Rename("child", "G", "G", "retry", "new name"); }
        var results = (await roster.AppendAsync(w.AccountId,
            [.. entries, entries[4], Wire(w, "retry"), Wire(w, "persist"), Wire(w, "retry"), Wire(w, "child")]))!;
        Assert.Contains(results[^1].Verdict, new[] { "accepted", "quarantined" });
        Assert.Equal(before.Concat(entries.Take(4)).Append(Wire(w, "persist")).Append(entries[4])
            .Concat(new[] { "retry", "child" }.Select(l => Wire(w, l))),
            (await Make(w, store).GetAsync(w.AccountId))!.Entries);
        Assert.Equal(results[8], results[6]);
        Assert.All(results.Take(6), r => { Assert.Equal("accepted", r.Verdict); Assert.Equal("evidence", r.Reason); });
    }

    [Fact]
    public async Task A_removal_exceeding_the_hard_cap_does_not_roll_back_an_earlier_removal()
    {
        var (w, store, roster, parent, _) = await FullOrdinaryLog();
        var first = Sized(w.Remove("first", "G", "+H", "+H"), parent, Entry.MaxRemoveBytes);
        var second = Sized(w.Remove("second", "G", "+H", "+H"), parent, Entry.MaxRemoveBytes);
        var results = (await roster.AppendAsync(w.AccountId, [first.Canonical(), second.Canonical()]))!;
        Assert.Equal("accepted", results[0].Verdict);
        Assert.Equal(("refused", "cap"), (results[1].Verdict, results[1].Reason));
        var again = Make(w, store);
        Assert.Equal(first.Canonical(), (await again.GetAsync(w.AccountId))!.Entries[^1]);
        Assert.True(await again.EnforceAsync(w.AccountId, w.Id("G")));
        Assert.Equal(DeviceRoster.Admission.Removed, await again.AdmissionAsync(w.AccountId, w.Id("H")));
    }

    [Theory]
    [InlineData(Entry.MaxBytes)]
    [InlineData(Entry.MaxRemoveBytes)]
    public async Task Removal_ancestors_preserve_budget_evidence_within_the_eight_KiB_ancestry_budget(int ancestorSize)
    {
        var w = new World();
        w.Genesis();
        w.Add("+H", "G", "H", "G");
        w.Add("+F", "H", "F", "+H");
        var store = new MemoryRosterStore();
        var roster = Make(w, store);
        await roster.AppendAsync(w.AccountId, w.Labels.Select(l => Wire(w, l)).ToList());
        var removals = Enumerable.Range(0, RosterVerifier.SignerBudget)
            .Select(i => w.Remove($"r{i}", "H", "+F", "+F").Wire).ToList();
        foreach (var batch in removals.Chunk(DeviceRoster.MaxPerAppend))
        {
            Assert.All((await roster.AppendAsync(w.AccountId, batch))!, r => Assert.Equal("accepted", r.Verdict));
        }
        var before = (await roster.GetAsync(w.AccountId))!.Entries;
        var ancestor = Sized(w.Remove("overflow", "H", "+F", "+F"), w.Entry("+F"), ancestorSize);
        var removal = Sized(w.Remove("revokeH", "G", "+H", "overflow"), ancestor, Entry.MaxRemoveBytes);
        var results = (await roster.AppendAsync(w.AccountId, [ancestor.Canonical(), removal.Canonical()]))!;
        if (ancestorSize == Entry.MaxBytes)
        {
            Assert.Equal("accepted", results[0].Verdict);
            Assert.Contains(results[1].Verdict, new[] { "accepted", "quarantined" });
            Assert.Equal("evidence", results[0].Reason);
            Assert.Equal("duplicate", Assert.Single((await Make(w, store).AppendAsync(w.AccountId, [removal.Canonical()]))!).Verdict);
        }
        else
        {
            Assert.Equal("budget", results[0].Reason);
            Assert.Equal(("refused", "removal-ancestry"), (results[1].Verdict, results[1].Reason));
            Assert.Equal(before, (await Make(w, store).GetAsync(w.AccountId))!.Entries);
        }
    }

    [Fact]
    public void A_stored_roster_needs_a_token_key_so_names_survive_a_restart()
    {
        var store = new AzureRosterStoreStub();
        Assert.Throws<InvalidOperationException>(() =>
            new DeviceRoster(new RelayOptions(), null!, NullLogger<DeviceRoster>.Instance, store));
    }

    sealed class AzureRosterStoreStub : IRosterStore
    {
        public Task<StoredRoster?> ReadAsync(string name, CancellationToken ct) => Task.FromResult<StoredRoster?>(null);
        public Task<string?> WriteAsync(string name, byte[] body, string? etag, CancellationToken ct) => Task.FromResult<string?>(null);
        public Task<bool> DeleteAsync(string name, string etag, CancellationToken ct) => Task.FromResult(false);
    }

    [Fact]
    public async Task A_malformed_stored_log_reads_and_appends_as_unavailable_without_throwing()
    {
        var w = Scenario();
        foreach (var bad in new[] { "not json", "{\"v\":1,\"generation\":\"x\",\"entries\":null}", "null",
            "{\"v\":1,\"generation\":\"x\",\"entries\":[],\"evidence\":[{\"before\":0,\"entry\":\"x\"}]}" })
        {
            var store = new MemoryRosterStore();
            var roster = Make(w, store);
            await roster.AppendAsync(RosterFixture.Account, [Wire(w, "G")]);
            var name = store.Names.Single();
            var etag = (await store.ReadAsync(name, default))!.ETag;
            await store.WriteAsync(name, System.Text.Encoding.UTF8.GetBytes(bad), etag, default);
            Assert.Null(await roster.AppendAsync(RosterFixture.Account, [Wire(w, "G")]));
            Assert.Null(await roster.GetAsync(RosterFixture.Account));
        }
    }

    [Fact]
    public async Task Appends_waiting_on_one_account_are_capped()
    {
        var w = Scenario();
        var gate = new GatedStore();
        var roster = Make(w, gate);
        var first = roster.AppendAsync(RosterFixture.Account, [Wire(w, "G")]);
        await gate.Reading.Task;
        var queued = Enumerable.Range(0, DeviceRoster.MaxWaiters).Select(_ => roster.AppendAsync(RosterFixture.Account, [Wire(w, "G")])).ToList();
        Assert.Null(await roster.AppendAsync(RosterFixture.Account, [Wire(w, "G")]));
        gate.Release.SetResult();
        Assert.NotNull(await first);
        foreach (var q in queued) { Assert.NotNull(await q); }
    }

    [Fact]
    public void An_append_reply_uses_the_documented_lowercase_names()
    {
        var json = System.Text.Json.JsonSerializer.Serialize(DeviceRoster.AppendReply(7, [new DeviceRoster.Result("h", "accepted", null)]));
        Assert.Equal("{\"t\":\"roster-append-result\",\"id\":7,\"results\":[{\"hash\":\"h\",\"verdict\":\"accepted\",\"reason\":null}]}", json);
    }

    sealed class GatedStore : IRosterStore
    {
        readonly MemoryRosterStore inner = new();
        public readonly TaskCompletionSource Reading = new(), Release = new();
        public async Task<StoredRoster?> ReadAsync(string name, CancellationToken ct)
        {
            Reading.TrySetResult();
            await Release.Task;
            return await inner.ReadAsync(name, ct);
        }
        public Task<string?> WriteAsync(string name, byte[] body, string? etag, CancellationToken ct) => inner.WriteAsync(name, body, etag, ct);
        public Task<bool> DeleteAsync(string name, string etag, CancellationToken ct) => inner.DeleteAsync(name, etag, ct);
    }

    [Fact]
    public async Task The_log_is_kept_in_the_store_so_a_new_instance_serves_it()
    {
        var w = Scenario();
        var store = new MemoryRosterStore();
        var roster = Make(w, store);
        await roster.AppendAsync(RosterFixture.Account, [Wire(w, "G"), Wire(w, "addB")]);
        var name = store.Names.Single();
        var stored = (await store.ReadAsync(name, default))!;
        await store.WriteAsync(name, LegacyRewrite(stored, w.AccountId), stored.ETag, default);
        var again = Make(w, store);
        Assert.Equal(["duplicate", "duplicate", "refused"], (await again.AppendAsync(w.AccountId, [Wire(w, "G"), Wire(w, "addB"), "not an entry"]))!.Select(r => r.Verdict));
        Assert.Equal(2, (await again.GetAsync(RosterFixture.Account))!.Entries.Count);
    }
}
