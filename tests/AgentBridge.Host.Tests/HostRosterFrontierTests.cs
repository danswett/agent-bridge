using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using AgentBridge.Host;
using AgentBridge.Host.Delivery.Staging;
using AgentBridge.Roster;
using AgentBridge.Transport;
using Xunit;

public sealed class HostRosterFrontierTests : IDisposable
{
    readonly string folder = Path.Combine(Path.GetTempPath(), "roster-frontier-" + Guid.NewGuid().ToString("N"));
    readonly World w = new();
    string PinPath => Path.Combine(folder, "roster-pin.json");
    string FrontierPath => Path.Combine(folder, "roster-frontier.json");
    HostRosterReader Reader() => new(PinPath, () => w.Now);
    RelayRoster Relay(params string[] labels) => new("observe", w.GenerationId, [.. labels.Select(l => w.Entry(l).Canonical())]);
    string Update(HostRosterReader reader, params string[] labels) => reader.Update(Relay(labels), RosterFixture.Account).Outcome;
    void Write(string path, string text)
    {
        using var stream = PrivateFolder.CreateNew(path);
        stream.Write(Encoding.UTF8.GetBytes(text));
    }

    public HostRosterFrontierTests()
    {
        PrivateFolder.Ensure(folder);
        w.Genesis();
        w.Add("B", "G", "B", "G");
        Write(PinPath, JsonSerializer.Serialize(new
        {
            account = RosterFixture.Account, generation = w.GenerationId,
            genesis = Codec.Base64Url(w.Entry("G").Hash), heads = new[] { Codec.Base64Url(w.Entry("B").Hash) },
        }));
    }

    [Fact]
    public void Restart_refuses_a_rollback_that_would_restore_a_removed_device_without_repinning()
    {
        var pin = File.ReadAllBytes(PinPath);
        w.Remove("R", "G", "B", "B");
        var reader = Reader();
        Assert.Equal("verified", Update(reader, "G", "B", "R"));
        Assert.False(reader.Verified!.Serving.ContainsKey(w.Id("B")));
        var restarted = Reader();
        Assert.Equal("head-regress", Update(restarted, "G", "B"));
        Assert.Null(restarted.Verified);
        Assert.Throws<InvalidOperationException>(() => restarted.Pinned(RosterFixture.Account));
        Assert.Equal("verified", Update(restarted, "G", "B", "R"));
        Assert.False(restarted.Verified!.Serving.ContainsKey(w.Id("B")));
        Assert.Equal(pin, File.ReadAllBytes(PinPath));
        Assert.False(File.Exists(Path.Combine(folder, "roster-transition.json")));
        Assert.Null(HostRosterReader.ReadPrivate(FrontierPath, HostRosterReader.MaxFrontierBytes, bytes => bytes).Problem);
    }

    [Fact]
    public void Retained_admissions_stay_within_committed_order_and_preserve_refusal_reporting()
    {
        var reader = Reader();
        Assert.Equal("verified", Update(reader, "G", "B"));
        w.Now = RosterVerifier.Probation + TimeSpan.FromSeconds(1);
        w.Add("C", "B", "C", "B");
        w.Add("D", "B", "D", "C");
        var relay = Relay("G", "B", "D", "C", "C", "B");
        var check = reader.Update(relay with { Entries = [.. relay.Entries, "unreadable"] }, RosterFixture.Account);
        Assert.Equal("verified", check.Outcome);
        Assert.Equal((1, 4, 1, 1), (check.Accepted, check.Duplicate, check.Refused, check.Unreadable));
        Assert.Contains(Invalid.Parent, check.Reasons);
        Assert.True(reader.Verified!.Serving.ContainsKey(w.Id("C")));
        using var snapshot = JsonDocument.Parse(File.ReadAllBytes(FrontierPath));
        Assert.Equal(snapshot.RootElement.GetProperty("order").EnumerateArray().Select(h => h.GetString()),
            reader.Verified.Graph.Nodes.Select(n => Codec.Base64Url(n.Hash)));
    }

    [Fact]
    public void An_older_reader_cannot_overwrite_another_readers_accepted_frontier()
    {
        var older = Reader();
        Assert.Equal("verified", Update(older, "G", "B"));
        w.Add("C", "G", "C", "B");
        Assert.Equal("verified", Update(Reader(), "G", "B", "C"));
        var frontier = File.ReadAllBytes(FrontierPath);
        Assert.Equal("head-regress", Update(older, "G", "B"));
        Assert.Equal(frontier, File.ReadAllBytes(FrontierPath));
        Assert.Equal("verified", Update(older, "G", "B", "C"));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Reordered_equal_or_covering_heads_preserve_applied_revocations(bool covering)
    {
        var last = "G";
        for (var i = 0; i <= RosterVerifier.Window; i++) { w.Add($"D{i}", "G", $"D{i}", last); last = $"D{i}"; }
        w.Remove("R", "G", "B", "B");
        var reader = Reader();
        Assert.Equal("verified", Update(reader, [.. w.Labels]));
        Assert.True(reader.Verified!.State.IsRevoked(reader.Verified.Graph.Find(w.Entry("B").Hash)!.Value));
        if (covering) { w.Merge("M", "G", [last, "R"]); }
        var reordered = new[] { "G" }.Concat(w.Labels.Where(l => l.StartsWith('D'))).Concat(["B", "R"])
            .Concat(covering ? ["M"] : Array.Empty<string>()).ToArray();
        reader = Reader();
        Assert.Equal("verified", Update(reader, reordered));
        var verified = reader.Verified!;
        Assert.True(verified.State.IsRevoked(verified.Graph.Find(w.Entry("B").Hash)!.Value));
        Assert.False(verified.Serving.ContainsKey(w.Id("B")));
    }

    [Theory]
    [InlineData("account", "pin-mismatch")]
    [InlineData("generation", "pin-mismatch")]
    [InlineData("genesis", "pin-mismatch")]
    [InlineData("v", "pin-unreadable")]
    [InlineData("heads", "pin-unreadable")]
    [InlineData("too-many-heads", "pin-unreadable")]
    [InlineData("null-head", "pin-unreadable")]
    [InlineData("duplicate-head", "pin-unreadable")]
    [InlineData("missing-order", "pin-unreadable")]
    [InlineData("duplicate-order", "pin-unreadable")]
    [InlineData("extra", "pin-unreadable")]
    [InlineData("duplicate", "pin-unreadable")]
    [InlineData("oversize", "pin-unreadable")]
    public void Damaged_or_mismatched_frontiers_are_never_repaired(string defect, string expected)
    {
        Assert.Equal("verified", Update(Reader(), "G", "B"));
        var snapshot = JsonNode.Parse(File.ReadAllBytes(FrontierPath))!.AsObject();
        if (defect == "account") { snapshot["account"] = "another-account"; }
        if (defect == "generation") { snapshot["generation"] = new string('f', 32); }
        if (defect == "genesis") { snapshot["genesis"] = Codec.Base64Url(new byte[32]); }
        if (defect == "v") { snapshot["v"] = 2; }
        if (defect == "heads") { snapshot["heads"] = new JsonArray(); }
        if (defect == "too-many-heads")
        {
            snapshot["heads"] = new JsonArray(Enumerable.Range(0, HostRosterReader.MaxFrontierHeads + 1).Select(i =>
            {
                var hash = new byte[32];
                System.Buffers.Binary.BinaryPrimitives.WriteInt32BigEndian(hash.AsSpan(28), i);
                return JsonValue.Create(Codec.Base64Url(hash));
            }).ToArray());
        }
        if (defect == "null-head") { snapshot["heads"] = new JsonArray((JsonNode?)null); }
        if (defect == "duplicate-head") { snapshot["heads"]!.AsArray().Add(snapshot["heads"]![0]!.DeepClone()); }
        if (defect == "missing-order") { snapshot.Remove("order"); }
        if (defect == "duplicate-order") { snapshot["order"]!.AsArray().Add(snapshot["order"]![0]!.DeepClone()); }
        if (defect == "extra") { snapshot["secret-marker"] = true; }
        var text = snapshot.ToJsonString();
        if (defect == "duplicate") { text = text.Replace("\"v\":1", "\"v\":1,\"v\":1"); }
        if (defect == "oversize") { text += new string(' ', HostRosterReader.MaxFrontierBytes + 1); }
        File.Delete(FrontierPath);
        Write(FrontierPath, text);
        var reader = Reader();
        Assert.Equal(expected, Update(reader, "G", "B"));
        Assert.Null(reader.Verified);
        Assert.Equal(text, File.ReadAllText(FrontierPath));
    }

    [Fact]
    public void Every_stored_branch_must_be_covered_not_only_one_of_the_heads()
    {
        w.Add("C", "G", "C", "B");
        w.Add("D", "G", "D", "B");
        Assert.Equal("verified", Update(Reader(), "G", "B", "C", "D"));
        Assert.Equal("head-regress", Update(Reader(), "G", "B", "C"));
        w.Merge("M", "G", ["C", "D"]);
        Assert.Equal("verified", Update(Reader(), "G", "B", "C", "D", "M"));
    }

    [Theory]
    [InlineData(5, false)]
    [InlineData(96, true)]
    public void Concurrent_removals_persist_every_head_and_cannot_be_omitted_after_restart(int count, bool initiallyRefused)
    {
        var reader = Reader();
        if (!initiallyRefused) { Assert.Equal("verified", Update(reader, "G", "B")); }
        for (var i = 0; i <= RosterVerifier.RenamesPerAdd; i++) { w.Rename($"N{i}", "B", "B", w.Labels[^1], $"B {i}"); }
        Assert.Equal("verified", Update(reader, [.. w.Labels]));
        Assert.True(reader.Verified!.State.Active.ContainsKey(w.Id("B")));
        var withoutRefused = w.Labels.Where(l => l != $"N{RosterVerifier.RenamesPerAdd}").ToArray();
        Assert.Equal("verified", Update(reader, withoutRefused));
        var restarted = Reader();
        Assert.Equal("verified", Update(restarted, withoutRefused));
        Assert.All(reader.Verified.Graph.Nodes, n => Assert.True(reader.Verified.Holds(n.Hash)));
        w.Remove("R0", "G", "B", $"N{RosterVerifier.RenamesPerAdd - 1}");
        Assert.Equal("verified", Update(reader, [.. withoutRefused, "R0"]));
        Assert.Equal("verified", Update(restarted, [.. withoutRefused, "R0"]));
        Assert.False(restarted.Verified!.State.Active.ContainsKey(w.Id("B")));
        for (var i = 1; i < count; i++) { w.Remove($"R{i}", i % 2 == 0 ? "G" : "B", "B", i == 2 ? $"N{RosterVerifier.RenamesPerAdd}" : "B"); }
        Assert.Equal("verified", Update(reader, [.. w.Labels]));
        Assert.False(reader.Verified.State.Active.ContainsKey(w.Id("B")));
        var check = reader.Update(Relay([.. w.Labels]), RosterFixture.Account);
        Assert.Equal(1, check.Refused);
        Assert.Equal(("verified", check.Entries), (check.Outcome, check.Accepted + check.Quarantined + check.Duplicate + check.Refused + check.Unreadable));
        using var snapshot = JsonDocument.Parse(File.ReadAllBytes(FrontierPath));
        Assert.Equal(w.Verifier().Heads.Select(h => Codec.Base64Url(h)),
            snapshot.RootElement.GetProperty("heads").EnumerateArray().Select(h => h.GetString()));
        Assert.Equal(count, snapshot.RootElement.GetProperty("heads").GetArrayLength());
        Assert.Equal("verified", Update(Reader(), [.. w.Labels]));
        Assert.Equal("head-regress", Update(Reader(), [.. w.Labels.Where(l => l != $"R{count - 1}")]));
    }

    [Fact]
    public void An_unpinned_or_unverified_reader_never_creates_a_frontier()
    {
        Assert.Equal("pin-mismatch", Reader().Update(new RelayRoster("observe", w.GenerationId, ["not an entry"]), RosterFixture.Account).Outcome);
        Assert.False(File.Exists(FrontierPath));
        File.Delete(PinPath);
        Assert.Contains("unpinned", Reader().Update(Relay("G", "B"), RosterFixture.Account).Reasons);
        Assert.False(File.Exists(FrontierPath));
        Write(PinPath, "{broken");
        Assert.Equal("pin-unreadable", Update(Reader(), "G", "B"));
        Assert.False(File.Exists(FrontierPath));
    }

    [Fact]
    public void A_locked_writer_cannot_publish_or_advance_an_uncommitted_reader()
    {
        var reader = Reader();
        Assert.Equal("verified", Update(reader, "G", "B"));
        var verified = reader.Verified;
        var before = File.ReadAllBytes(FrontierPath);
        w.Add("C", "G", "C", "B");
        using (var lease = new FileStream(FrontierPath + ".lock", FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None))
        {
            Assert.Equal("frontier-store", Update(reader, "G", "B", "C"));
            Assert.Same(verified, reader.Verified);
            Assert.False(reader.Verified!.Serving.ContainsKey(w.Id("C")));
            Assert.Equal(before, File.ReadAllBytes(FrontierPath));
            Assert.Equal("frontier-store", Update(Reader(), "G", "B", "C"));
        }
        Assert.Equal("verified", Update(reader, "G", "B", "C"));
    }

    [Fact]
    public void Deleting_a_frontier_during_a_process_does_not_reset_its_accepted_heads()
    {
        var reader = Reader();
        Assert.Equal("verified", Update(reader, "G", "B"));
        File.Delete(FrontierPath);
        Assert.Equal("pin-unreadable", Update(reader, "G", "B"));
        Assert.False(File.Exists(FrontierPath));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Failed_replacement_preserves_frontier_and_membership_even_when_cleanup_fails(bool cleanupFails)
    {
        var reader = Reader();
        Assert.Equal("verified", Update(reader, "G", "B"));
        var before = File.ReadAllBytes(FrontierPath);
        var verified = reader.Verified;
        w.Add("C", "G", "C", "B");
        string? temporary = null;
        reader.BeforeFrontierCommit = () =>
        {
            if (cleanupFails)
            {
                temporary = Assert.Single(Directory.GetFiles(folder, "*.tmp"));
                File.Delete(temporary);
                Directory.CreateDirectory(temporary);
            }
            throw new IOException("secret-marker");
        };
        try
        {
            Assert.Equal("frontier-store", Update(reader, "G", "B", "C"));
            Assert.Same(verified, reader.Verified);
            Assert.Equal(before, File.ReadAllBytes(FrontierPath));
            Assert.False(reader.Verified!.Serving.ContainsKey(w.Id("C")));
            if (!cleanupFails) { Assert.Empty(Directory.GetFiles(folder, "*.tmp")); }
        }
        finally { if (temporary is not null) { Directory.Delete(temporary); } }
        reader.BeforeFrontierCommit = null;
        Assert.Equal("verified", Update(reader, "G", "B", "C"));
        Assert.True(reader.Verified!.Serving.ContainsKey(w.Id("C")));
    }

    public void Dispose()
    {
        foreach (var path in Directory.GetFiles(folder)) { File.Delete(path); }
        Directory.Delete(folder);
    }
}
