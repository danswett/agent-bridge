using System.Text.Json.Nodes;
using AgentBridge.Host;
using AgentBridge.Host.Migration;
using AgentBridge.Transport;
using Xunit;

public sealed class HostConfigChangesTests : IDisposable
{
    readonly string folder = Directory.CreateTempSubdirectory("ab-config-change-").FullName;
    readonly P256KeyPair key = P256KeyPair.Generate();
    readonly List<string> logs = [];
    static readonly string Device = new('1', 32), Payload = new('a', 64);
    string PathName => Path.Combine(folder, HostSettings.FileName);
    string Revision => LaneDeliveryConfig.Read(folder).Revision;
    HostConfigChanges Open(HostConfigJournal? journal = null) => new(folder, key, logs.Add, journal);
    HostConfigJournal Journal() => new(folder, key, logs.Add);
    HostConfigChanges.Result Apply(Guid request, bool? value, Func<string?>? authorize = null) =>
        Open().Apply(request, Device, Payload, Revision, value, authorize ?? (() => null));
    public void Dispose() { key.Dispose(); Directory.Delete(folder, true); }

    [Fact]
    public void A_confirmed_change_captures_host_before_state_and_both_durable_facts_survive_restart()
    {
        var request = Guid.NewGuid();
        Assert.Equal("applied", Apply(request, true).Outcome);
        Assert.True(LaneDeliveryConfig.Read(folder).Value);
        var events = Journal().History().Events!;
        Assert.Equal(["prepared", "applied"], events.Select(e => e.Phase));
        Assert.False(events[0].Intent.FilePresent || events[0].Intent.ParentPresent);
        Assert.Null(events[0].Intent.Before);
        Assert.Equal(request, events[1].Intent.Request);
        Assert.Equal(Revision, events[1].AfterRevision);
    }

    [Fact]
    public void One_step_undo_preserves_unrelated_later_choices_and_cannot_be_used_twice_or_undo_an_undo()
    {
        var change = Guid.NewGuid(); var undo = Guid.NewGuid();
        Assert.Equal("applied", Apply(change, true).Outcome);
        HostConfigFile.Patch(folder, null, "later");
        Assert.Equal("applied", Open().Undo(undo, Device, Payload, Revision, change, () => null).Outcome);
        Assert.Null(LaneDeliveryConfig.Read(folder).Value);
        Assert.Equal("later", JsonNode.Parse(File.ReadAllText(PathName))!["name"]!.GetValue<string>());
        Assert.Equal(change, Journal().History().Events![^1].Intent.UndoOf);
        Assert.Equal("undo-conflict", Open().Undo(Guid.NewGuid(), Device, Payload, Revision, change, () => null).Problem);
        Assert.Equal("undo-conflict", Open().Undo(Guid.NewGuid(), Device, Payload, Revision, undo, () => null).Problem);
        Assert.Equal(4, Journal().History().Events!.Length);
    }

    [Theory]
    [InlineData(false), InlineData(true)]
    public void Undo_refuses_an_overwritten_leaf_or_a_different_latest_audited_change(bool audited)
    {
        var change = Guid.NewGuid();
        Assert.Equal("applied", Apply(change, true).Outcome);
        if (audited) { Assert.Equal("applied", Apply(Guid.NewGuid(), true).Outcome); }
        else { Assert.Equal(0, ConfigCommands.Run(["config", "set", "agentMessaging.laneDelivery", "false"], folder, TextWriter.Null, TextWriter.Null)); }
        var before = File.ReadAllBytes(PathName);
        Assert.Equal("undo-conflict", Open().Undo(Guid.NewGuid(), Device, Payload, Revision, change, () => null).Problem);
        Assert.Equal(before, File.ReadAllBytes(PathName));
    }

    [Theory]
    [InlineData(false), InlineData(true)]
    public void Current_authorization_is_required_at_admission_and_again_after_durable_prepare(bool closeAfterPrepare)
    {
        var calls = 0;
        var result = Apply(Guid.NewGuid(), true, () => ++calls == 1 && closeAfterPrepare ? null : "read-only");
        Assert.Equal("refused", result.Outcome);
        Assert.Equal("read-only", result.Problem);
        Assert.False(File.Exists(PathName));
        if (closeAfterPrepare) { Assert.Equal("failed", Journal().History().Events![^1].Phase); }
        else { Assert.False(Directory.Exists(Path.Combine(folder, HostConfigJournal.FolderName))); }
    }

    [Fact]
    public void An_exact_replay_reports_the_recorded_outcome_without_overwriting_a_later_person_choice()
    {
        var request = Guid.NewGuid(); var revision = Revision;
        Assert.Equal("applied", Open().Apply(request, Device, Payload, revision, true, () => null).Outcome);
        Assert.Equal(0, ConfigCommands.Run(["config", "set", "agentMessaging.laneDelivery", "false"], folder, TextWriter.Null, TextWriter.Null));
        Assert.Equal("applied", Open().Apply(request, Device, Payload, revision, true, () => null).Outcome);
        Assert.False(LaneDeliveryConfig.Read(folder).Value);
        Assert.Equal(2, Journal().History().Events!.Length);
    }

    [Theory]
    [InlineData("policy", false), InlineData("policy", true)]
    [InlineData("conflict", false), InlineData("conflict", true)]
    [InlineData("exception", false), InlineData("exception", true)]
    public void Every_failed_terminal_replays_its_original_outcome_without_writing_config_or_audit(string failure, bool undo)
    {
        var change = Guid.NewGuid();
        if (undo) { Assert.Equal("applied", Apply(change, true).Outcome); }
        var request = Guid.NewGuid(); var revision = Revision; var calls = 0;
        string? Authorize()
        {
            if (++calls == 1) { return null; }
            if (failure == "exception") { throw new IOException("fixture"); }
            if (failure == "conflict") { File.WriteAllText(PathName, """{"name":"later"}"""); return null; }
            return "read-only";
        }
        HostConfigChanges.Result Execute(Func<string?> authorize) => undo
            ? Open().Undo(request, Device, Payload, revision, change, authorize)
            : Open().Apply(request, Device, Payload, revision, true, authorize);
        var original = Execute(Authorize);
        Assert.Equal("refused", original.Outcome);
        Assert.Equal(failure switch { "policy" => "read-only", "conflict" => "config-conflict", _ => "config-unavailable" }, original.Problem);
        var events = Journal().History().Events!;
        Assert.Equal("failed", events[^1].Phase);
        var before = File.Exists(PathName) ? File.ReadAllBytes(PathName) : null;
        var replay = Execute(() => null);
        Assert.Equal(original.Outcome, replay.Outcome);
        Assert.Equal(original.Event, replay.Event);
        Assert.Equal(events, Journal().History().Events!);
        Assert.Equal(before, File.Exists(PathName) ? File.ReadAllBytes(PathName) : null);
    }

    [Theory]
    [InlineData(false), InlineData(true)]
    public void Apply_and_undo_refuse_a_commit_time_link_swap_without_touching_its_target(bool undo)
    {
        var change = Guid.NewGuid();
        if (undo) { Assert.Equal("applied", Apply(change, true).Outcome); }
        else { File.WriteAllText(PathName, "{}"); }
        var target = Path.Combine(folder, "outside.json");
        File.WriteAllText(target, "{}");
        DurableFile.BeforeCommit.Value = _ => { File.Delete(PathName); File.CreateSymbolicLink(PathName, target); };
        HostConfigChanges.Result result;
        try
        {
            result = undo ? Open().Undo(Guid.NewGuid(), Device, Payload, Revision, change, () => null)
                : Apply(Guid.NewGuid(), true);
        }
        finally { DurableFile.BeforeCommit.Value = null; }
        Assert.Equal("refused", result.Outcome);
        Assert.Equal("config-conflict", result.Problem);
        Assert.Equal("failed", Journal().History().Events![^1].Phase);
        Assert.Equal("{}", File.ReadAllText(target));
        Assert.Equal(target, new FileInfo(PathName).LinkTarget);
    }

    [Theory]
    [InlineData("prepared"), InlineData("unconfirmed")]
    public void A_previously_prepared_or_uncertain_request_is_never_replayed_automatically(string phase)
    {
        var request = Guid.NewGuid(); var revision = Revision;
        Assert.Null(Journal().Prepare(new(request, Device, Payload, revision, false, false, null, true, DateTimeOffset.UtcNow)).Problem);
        if (phase != "prepared") { Assert.Null(Journal().Complete(request, phase).Problem); }
        Assert.Equal("unconfirmed", Open().Apply(request, Device, Payload, revision, true, () => null).Outcome);
        Assert.False(File.Exists(PathName));
        Assert.Equal(phase, Journal().History().Events![^1].Phase);
    }

    [Theory]
    [InlineData(false), InlineData(true)]
    public void Missing_durable_prepare_prevents_a_write_and_missing_terminal_confirmation_never_claims_success(bool terminal)
    {
        var writes = 0;
        var journal = new HostConfigJournal(folder, key, logs.Add, (path, bytes) =>
        {
            if (++writes == (terminal ? 3 : 1)) { throw new IOException("fixture"); }
            DeviceMacFile.Write(path, bytes, logs.Add);
        }, witness: new HostConfigAuditWitness(folder, key, logs.Add));
        var result = Open(journal).Apply(Guid.NewGuid(), Device, Payload, Revision, true, () => null);
        Assert.Equal(terminal ? "unconfirmed" : "refused", result.Outcome);
        Assert.Equal(terminal, File.Exists(PathName));
        Assert.Equal("journal-unavailable", Journal().History().Problem);
    }

    [Fact]
    public void A_commit_IO_failure_is_uncertain_and_blocks_new_changes_instead_of_retrying()
    {
        DurableFile.BeforeCommit.Value = _ => throw new IOException("fixture");
        HostConfigChanges.Result result;
        try { result = Apply(Guid.NewGuid(), true); }
        finally { DurableFile.BeforeCommit.Value = null; }
        Assert.Equal("unconfirmed", result.Outcome);
        Assert.Equal("unconfirmed", Journal().History().Events![^1].Phase);
        Assert.Equal("journal-unresolved", Apply(Guid.NewGuid(), false).Problem);
        Assert.False(File.Exists(PathName));
    }

    [Theory]
    [InlineData("device"), InlineData("payload"), InlineData("revision"), InlineData("value"), InlineData("undo")]
    public void A_request_UUID_cannot_be_rebound_to_another_person_payload_revision_value_or_action(string field)
    {
        var request = Guid.NewGuid(); var revision = Revision;
        Assert.Equal("applied", Open().Apply(request, Device, Payload, revision, true, () => null).Outcome);
        var result = field == "undo" ? Open().Undo(request, Device, Payload, revision, Guid.NewGuid(), () => null)
            : Open().Apply(request, field == "device" ? new('2', 32) : Device, field == "payload" ? new('b', 64) : Payload,
                field == "revision" ? Revision : revision, field != "value", () => null);
        Assert.Equal("request-conflict", result.Problem);
        Assert.True(LaneDeliveryConfig.Read(folder).Value);
        Assert.Equal(2, Journal().History().Events!.Length);
    }
}
