using System.Security.Cryptography;
using System.Text.Json;
using AgentBridge.Host;
using AgentBridge.Transport;
using Xunit;

public sealed class HostConfigAuditWitnessTests : IDisposable
{
    readonly string folder = Directory.CreateTempSubdirectory("ab-config-witness-").FullName;
    readonly P256KeyPair key = P256KeyPair.Generate();
    readonly List<string> logs = [];
    static readonly string Digest = new('a', 64), After = new('b', 64);
    string Snapshot => Path.Combine(folder, HostConfigJournal.FolderName, HostConfigJournal.FileName);
    string Head => Path.Combine(folder, HostConfigJournal.FolderName, HostConfigJournal.HeadName);
    string Audit => Path.Combine(folder, HostConfigAuditWitness.FolderName, HostConfigAuditWitness.FileName);
    HostConfigJournal Open() => new(folder, key, logs.Add);
    HostConfigAuditWitness Witness(Action<string, byte[]>? write = null) => new(folder, key, logs.Add, write);
    static HostConfigIntent Intent() => new(Guid.NewGuid(), new('1', 32), Digest, Digest, true, true, false, true,
        new(2026, 11, 30, 21, 0, 0, TimeSpan.FromHours(-8)));
    public void Dispose() { key.Dispose(); Directory.Delete(folder, true); }

    [Fact]
    public void Production_constructor_requires_audited_snapshots_and_exact_replay_does_not_add_audit()
    {
        var intent = Intent();
        Assert.Null(Open().Prepare(intent).Problem);
        Assert.Null(Open().Complete(intent.Request, "applied", After).Problem);
        var bytes = File.ReadAllBytes(Audit);
        Assert.Equal("applied", Open().Prepare(intent).Event!.Phase);
        Assert.Equal(bytes, File.ReadAllBytes(Audit));
        Assert.Equal(2, Open().History().Events!.Length);
    }

    [Theory]
    [InlineData("delete"), InlineData("rollback")]
    public void Losing_or_restoring_the_entire_snapshot_pair_does_not_erase_audited_changes(string fault)
    {
        var intent = Intent();
        Assert.Null(Open().Prepare(intent).Problem);
        var oldSnapshot = File.ReadAllBytes(Snapshot); var oldHead = File.ReadAllBytes(Head);
        Assert.Null(Open().Complete(intent.Request, "applied", After).Problem);
        if (fault == "delete") { File.Delete(Snapshot); File.Delete(Head); }
        else { File.WriteAllBytes(Snapshot, oldSnapshot); File.WriteAllBytes(Head, oldHead); }
        Assert.Equal("journal-unavailable", Open().History().Problem);
        Assert.Equal("journal-unavailable", Open().Prepare(Intent()).Problem);
    }

    [Theory]
    [InlineData("delete"), InlineData("rollback"), InlineData("corrupt"), InlineData("public"), InlineData("foreign")]
    public void Unverifiable_witness_cannot_be_ignored_or_replaced_by_a_valid_snapshot_pair(string fault)
    {
        var intent = Intent();
        Assert.Null(Open().Prepare(intent).Problem);
        var oldAudit = File.ReadAllBytes(Audit);
        Assert.Null(Open().Complete(intent.Request, "applied", After).Problem);
        if (fault == "delete") { File.Delete(Audit); }
        if (fault == "rollback") { File.WriteAllBytes(Audit, oldAudit); }
        if (fault == "corrupt") { var bytes = File.ReadAllBytes(Audit); bytes[0] ^= 1; File.WriteAllBytes(Audit, bytes); }
        if (fault == "public" && OperatingSystem.IsWindows())
        {
            var file = new FileInfo(Audit); var acl = file.GetAccessControl();
            acl.SetAccessRuleProtection(false, true); file.SetAccessControl(acl);
        }
        else if (fault == "public") { File.SetUnixFileMode(Audit, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.OtherRead); }
        using var foreign = P256KeyPair.Generate();
        var journal = fault == "foreign" ? new HostConfigJournal(folder, key, logs.Add, null,
            witness: new HostConfigAuditWitness(folder, foreign, logs.Add)) : Open();
        Assert.Equal("journal-unavailable", journal.History().Problem);
        Assert.Equal("journal-unavailable", journal.Prepare(Intent()).Problem);
    }

    [Fact]
    public void Audit_reservation_failure_prevents_any_snapshot_commit()
    {
        var journal = new HostConfigJournal(folder, key, logs.Add, null,
            witness: Witness((_, _) => throw new IOException("fixture")));
        Assert.Equal("journal-unavailable", journal.Prepare(Intent()).Problem);
        Assert.False(File.Exists(Snapshot));
        Assert.False(File.Exists(Head));
    }

    [Fact]
    public void Snapshot_failure_leaves_an_unresolved_audit_and_cannot_restart_as_fresh()
    {
        var journal = new HostConfigJournal(folder, key, logs.Add, (_, _) => throw new IOException("fixture"),
            witness: Witness());
        Assert.Equal("journal-unavailable", journal.Prepare(Intent()).Problem);
        Assert.True(File.Exists(Audit));
        Assert.Equal("journal-unavailable", Open().History().Problem);
    }

    [Fact]
    public void Audit_completion_failure_is_not_reported_as_a_successful_preparation()
    {
        var writes = 0;
        var journal = new HostConfigJournal(folder, key, logs.Add, null, witness: Witness((path, bytes) =>
        {
            if (++writes == 2) { throw new IOException("fixture"); }
            DeviceMacFile.Write(path, bytes, logs.Add);
        }));
        Assert.Equal("journal-unavailable", journal.Prepare(Intent()).Problem);
        Assert.True(File.Exists(Snapshot) && File.Exists(Head));
        Assert.Equal("journal-unavailable", Open().History().Problem);
    }

    [Fact]
    public void Only_the_exact_reserved_operation_and_sequence_can_commit_a_witness()
    {
        var witness = Witness();
        var entry = new HostConfigEvent(Intent(), "prepared");
        Assert.Null(witness.Reserve(entry, Digest, 2));
        var operation = witness.Reserve(entry, Digest, 1);
        Assert.NotNull(operation);
        Assert.False(witness.Complete(Guid.NewGuid()));
        Assert.False(witness.Check(Digest, 1));
        Assert.True(witness.Complete(operation.Value));
        Assert.True(witness.Check(Digest, 1));
        Assert.False(witness.Check(After, 1));
        Assert.False(witness.Check(Digest, 2));
        Assert.Null(witness.Reserve(entry, Digest, 1));
    }

    [Fact]
    public void Previously_unwitnessed_storage_is_never_automatically_adopted()
    {
        Assert.Null(new HostConfigJournal(folder, key, logs.Add, null).Prepare(Intent()).Problem);
        Assert.Equal("journal-unavailable", Open().History().Problem);
        Assert.False(File.Exists(Audit));
    }

    [Theory]
    [InlineData("sequence"), InlineData("status"), InlineData("version"), InlineData("terminal-first")]
    public void Authenticated_but_invalid_audit_metadata_refuses(string fault)
    {
        var entry = new HostConfigEvent(Intent(), fault == "terminal-first" ? "applied" : "prepared", fault == "terminal-first" ? After : null);
        var rows = new[] { new { operation = Guid.NewGuid(), sequence = fault == "sequence" ? 0 : 1,
            digest = Digest, @event = entry, status = fault == "status" ? "future" : "recorded" } };
        var body = JsonSerializer.SerializeToUtf8Bytes(new { v = fault == "version" ? 2 : 1, rows }, new JsonSerializerOptions(JsonSerializerDefaults.Web));
        DeviceMacFile.Write(Audit, [.. DeviceMacFile.Mac(body, key, "agent-bridge host config audit witness v1"u8), .. body], logs.Add);
        Assert.False(Witness().Check(Digest, 1));
        Assert.NotEmpty(logs);
    }
}
