using AgentBridge.Local.Updates;
using Xunit;

namespace AgentBridge.Local.Tests;

// #8403: the host's report of its start, as the supervisor reads it from the file beside the record.
public sealed class HostProofTests : IDisposable
{
    readonly string root = Directory.CreateTempSubdirectory("host-proof-").FullName;

    public void Dispose() => Directory.Delete(root, recursive: true);

    static HostProof Said(bool pipe = true, bool stores = true, bool reattached = true, RelayState relay = RelayState.Connected,
        IReadOnlyList<string>? unresolved = null, IReadOnlyList<CutSend>? cut = null, string profile = "default", bool final = true) =>
        new("0.1.2", "slots/0.1.2-abc", profile, 4120, 638700000000000000, new(2026, 12, 18, 20, 0, 0, TimeSpan.Zero), final, pipe, stores, reattached, relay, 3, 1,
            unresolved ?? [], cut ?? []);

    const long Start = 638700000000000000;

    // The host Said() names, as the supervisor sees it running.
    static HostSeen Seen(string profile = "default", int pid = 4120, long started = Start) => new(profile, pid, started, "0.1.2", "slots/0.1.2-abc");

    [Theory]
    [InlineData(false, true, true)]
    [InlineData(true, false, true)]
    [InlineData(true, true, false)]
    public void The_pipe_the_stores_and_the_sessions_are_each_required(bool pipe, bool stores, bool reattached)
    {
        Assert.True(Said().ToProof().Serving);
        Assert.False(Said(pipe, stores, reattached).ToProof().Serving);
    }

    // An offline machine must still update: #7279 needed the relay, and would have sent it back to the old version for ever.
    [Theory]
    [InlineData(RelayState.Off)]
    [InlineData(RelayState.SignedOut)]
    [InlineData(RelayState.Connecting)]
    [InlineData(RelayState.Refused)]
    [InlineData(RelayState.Connected)]
    public void The_relay_is_reported_and_never_required_and_neither_is_anything_named_as_unresolved(RelayState relay)
    {
        var proof = Said(relay: relay, unresolved: ["session a: its keeper has not registered"], cut: [new(7, ["a"], DateTimeOffset.UnixEpoch)], final: false).ToProof();

        Assert.True(proof.Serving);
        Assert.Equal(relay == RelayState.Connected, proof.RelayConnected);
        Assert.Single(proof.Unresolved);
    }

    [Fact]
    public void A_report_written_is_read_back_the_same_and_the_next_one_replaces_it()
    {
        var first = Said(unresolved: ["discovery held: copilot"], cut: [new(7, ["a", "b"], new(2026, 12, 18, 19, 59, 58, TimeSpan.Zero))], final: false);

        Assert.True(InstallStateFile.WriteProof(root, first));
        var read = InstallStateFile.ReadProof(root, Seen())!;
        Assert.Equal(first with { Unresolved = [], CutSends = [] }, read with { Unresolved = [], CutSends = [] });
        Assert.Equal(first.Unresolved, read.Unresolved);
        Assert.Equal((7, 2, first.CutSends[0].At), (read.CutSends[0].Pid, read.CutSends[0].Sessions.Count, read.CutSends[0].At));

        Assert.True(InstallStateFile.WriteProof(root, Said() with { Pid = 5000 }));
        Assert.Equal(5000, InstallStateFile.ReadProof(root, Seen(pid: 5000))!.Pid);
        // One file for the profile, however many times it is written; another profile's host has its own.
        Assert.True(InstallStateFile.WriteProof(root, Said(profile: "second")));
        Assert.Equal(["host-proof.default.json", "host-proof.second.json"], Directory.GetFiles(root).Select(Path.GetFileName).Order(StringComparer.Ordinal));
    }

    [Theory]
    // A later release may say more, and an earlier one less: what is missing is "not yet", never serving.
    [InlineData("{\"version\":\"0.1.9\",\"pid\":7,\"started\":638700000000000000,\"pipeAnswered\":true,\"storesOpen\":true,\"reattached\":true,\"relay\":\"some-later-state\",\"later\":{\"a\":[1]}}", true)]
    [InlineData("{\"version\":\"0.1.9\",\"pid\":7,\"started\":638700000000000000,\"pipeAnswered\":true,\"storesOpen\":true}", false)]
    [InlineData("{\"pid\":7,\"started\":638700000000000000}", false)]
    public void A_report_with_members_this_release_does_not_know_or_without_ones_it_does_is_still_read(string text, bool serving)
    {
        File.WriteAllText(InstallStateFile.ProofPath(root, "default")!, text);

        var read = InstallStateFile.ReadProof(root, Seen(pid: 7))!;

        Assert.Equal(serving, read.ToProof().Serving);
        Assert.Empty(read.Unresolved);
        Assert.Empty(read.CutSends);
        Assert.False(read.ToProof().RelayConnected);
    }

    [Fact]
    public void A_report_that_is_missing_damaged_or_too_large_is_no_proof_and_never_an_exception()
    {
        Assert.Null(InstallStateFile.ReadProof(root, Seen(pid: 7)));
        Assert.Null(InstallStateFile.ReadProof(Path.Combine(root, "gone"), Seen(pid: 7)));
        File.WriteAllText(InstallStateFile.ProofPath(root, "default")!, "{\"pid\":");
        Assert.Null(InstallStateFile.ReadProof(root, Seen(pid: 7)));
        File.WriteAllText(InstallStateFile.ProofPath(root, "default")!, "null");
        Assert.Null(InstallStateFile.ReadProof(root, Seen(pid: 7)));
        File.WriteAllText(InstallStateFile.ProofPath(root, "default")!, "{\"pid\":7,\"started\":638700000000000000,\"pad\":\"" + new string('x', InstallStateFile.Limit) + "\"}");
        Assert.Null(InstallStateFile.ReadProof(root, Seen(pid: 7)));
        Assert.False(InstallStateFile.WriteProof(Path.Combine(root, "gone"), Said()));
    }

    // A timestamp the converter cannot read is a damaged report too.
    [Theory]
    [InlineData("\"at\":\"not-a-date\"")]
    [InlineData("\"at\":null")]
    [InlineData("\"at\":5")]
    [InlineData("\"cutSends\":[{\"pid\":7,\"at\":\"not-a-date\"}]")]
    public void A_report_with_a_timestamp_that_cannot_be_read_is_no_proof(string member)
    {
        File.WriteAllText(InstallStateFile.ProofPath(root, "default")!, "{\"pid\":7,\"started\":638700000000000000," + member + "}");
        Assert.Null(InstallStateFile.ReadProof(root, Seen(pid: 7)));
    }

    [Fact]
    public void The_report_cannot_grow_past_its_bound_or_be_written_outside_the_installation()
    {
        Assert.True(InstallStateFile.WriteProof(root, Said(unresolved: [.. Enumerable.Range(0, 500).Select(i => $"session {i}")])));
        Assert.Equal(HostProof.MostUnresolved, InstallStateFile.ReadProof(root, Seen())!.Unresolved.Count);
        // Entries past the caps are dropped before writing, so diagnostics a reader would discard never suppress the proof.
        Assert.True(InstallStateFile.WriteProof(root, Said(
            unresolved: [.. Enumerable.Range(0, 500).Select(i => $"session {i}: " + new string('d', 150))],
            cut: [.. Enumerable.Range(0, 500).Select(i => new CutSend(i, [new string('s', 100)], DateTimeOffset.UnixEpoch))])));
        var capped = InstallStateFile.ReadProof(root, Seen())!;
        Assert.Equal((HostProof.MostUnresolved, HostProof.MostUnresolved), (capped.Unresolved.Count, capped.CutSends.Count));
        Assert.StartsWith("session 0:", capped.Unresolved[0]);
        // Larger than a report may be: not written, and the last one stands.
        Assert.False(InstallStateFile.WriteProof(root, Said(unresolved: [new string('x', InstallStateFile.Limit)]) with { Pid = 1 }));
        Assert.Equal(4120, InstallStateFile.ReadProof(root, Seen())!.Pid);

        foreach (var profile in new[] { "", "..", "a/b", "a\\b", "..\\up", ".", new string('p', 65) })
        {
            Assert.Null(InstallStateFile.ProofPath(root, profile));
            Assert.False(InstallStateFile.WriteProof(root, Said(profile: profile)));
            Assert.Null(InstallStateFile.ReadProof(root, Seen(profile)));
        }
        // The profile grammar is the one every profile folder has, on every platform.
        Assert.All(new[] { ".work", "trailing." }, p => Assert.True(InstallStateFile.WriteProof(root, Said(profile: p))));
    }

    // A file an earlier host of the profile left (it may well have been serving) is not the running host's proof: the read
    // is bound to the pid and the start the supervisor sees, and one that names no process is no one's.
    [Fact]
    public void A_report_is_read_only_for_the_process_that_wrote_it()
    {
        Assert.True(InstallStateFile.WriteProof(root, Said()));

        Assert.NotNull(InstallStateFile.ReadProof(root, Seen()));
        // The same start read again, rounded differently: within the slack.
        Assert.NotNull(InstallStateFile.ReadProof(root, Seen(started: Start + HostStart.Slack.Ticks)));
        Assert.NotNull(InstallStateFile.ReadProof(root, Seen(started: Start - HostStart.Slack.Ticks)));
        // Another process, or the pid reused by a later one.
        Assert.Null(InstallStateFile.ReadProof(root, Seen(pid: 4121)));
        Assert.Null(InstallStateFile.ReadProof(root, Seen(started: Start + HostStart.Slack.Ticks + 1)));
        Assert.Null(InstallStateFile.ReadProof(root, Seen(started: 0)));

        Assert.True(InstallStateFile.WriteProof(root, Said() with { Started = 0 }));
        Assert.Null(InstallStateFile.ReadProof(root, Seen(started: 0)));
        Assert.True(InstallStateFile.WriteProof(root, Said() with { Pid = 0 }));
        Assert.Null(InstallStateFile.ReadProof(root, Seen(pid: 0)));
    }

    // A link left where a staging file once went is never written through to wherever it points.
    [Fact]
    public void A_link_where_the_staging_file_goes_is_not_written_through()
    {
        var elsewhere = Directory.CreateTempSubdirectory("host-proof-elsewhere-").FullName;
        try
        {
            var staging = InstallStateFile.ProofPath(root, "default")! + ".tmp";
            try { Directory.CreateSymbolicLink(staging, elsewhere); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return; }

            Assert.True(InstallStateFile.WriteProof(root, Said()));
            Assert.NotNull(InstallStateFile.ReadProof(root, Seen()));
            Assert.Empty(Directory.EnumerateFileSystemEntries(elsewhere));
        }
        finally { Directory.Delete(elsewhere, recursive: true); }
    }

    // Each write stages under a name of its own, so nothing left at a predictable name can stop or redirect it.
    [Fact]
    public void Something_left_where_a_staging_file_once_went_does_not_stop_the_write()
    {
        Directory.CreateDirectory(Path.Combine(InstallStateFile.ProofPath(root, "default")! + ".tmp", "x"));
        Assert.True(InstallStateFile.WriteProof(root, Said()));
        Assert.Single(Directory.GetFiles(root));
    }

    [Theory]
    [InlineData("current", "current")]
    [InlineData("slots/0.1.2-abc/", "slots/0.1.2-abc")]
    public void The_folder_a_host_runs_from_is_named_as_a_record_names_it(string payload, string folder) =>
        Assert.Equal(folder, InstallStateFile.FolderOf(Path.Combine(root, payload)));
}
