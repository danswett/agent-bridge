using System.Security.Cryptography;
using System.Text.Json;
using AgentBridge.Host;
using AgentBridge.Transport;
using Xunit;

public sealed class HostConfigJournalTests : IDisposable
{
    readonly string folder = Directory.CreateTempSubdirectory("ab-config-journal-").FullName;
    readonly P256KeyPair key = P256KeyPair.Generate();
    readonly List<string> logs = [];
    static readonly string Digest = new('a', 64), After = new('b', 64);
    string PathName => Path.Combine(folder, HostConfigJournal.FolderName, HostConfigJournal.FileName);
    string Head => Path.Combine(folder, HostConfigJournal.FolderName, HostConfigJournal.HeadName);
    HostConfigJournal Open(P256KeyPair? signingKey = null, Action<string, byte[]>? write = null, int maxBytes = HostConfigJournal.MaxBytes) =>
        new(folder, signingKey ?? key, logs.Add, write, maxBytes);
    static HostConfigIntent Intent() => new(Guid.NewGuid(), new('1', 32), Digest, Digest, true, true, false, true,
        new(2026, 11, 30, 21, 0, 0, TimeSpan.FromHours(-8)));
    public void Dispose() { key.Dispose(); Directory.Delete(folder, true); }

    [Fact]
    public void Protected_before_state_survives_restart_without_writing_config()
    {
        var intent = Intent() with { FilePresent = false, ParentPresent = false, Before = null, Value = false };
        Assert.Null(Open().Prepare(intent).Problem);
        var history = Open().History();
        Assert.Null(history.Problem);
        Assert.Equal(new(intent, "prepared"), Assert.Single(history.Events!));
        Assert.False(File.Exists(Path.Combine(folder, "config.json")));
    }

    [Fact]
    public void A_terminal_fact_requires_a_prepared_request_and_survives_restart()
    {
        var intent = Intent();
        Assert.Equal("request-not-found", Open().Complete(intent.Request, "applied", After).Problem);
        Assert.Null(Open().Prepare(intent).Problem);
        Assert.Null(Open().Complete(intent.Request, "applied", After).Problem);
        Assert.Equal(new(intent, "applied", After), Open().History().Events![^1]);
    }

    [Fact]
    public void Exact_replay_returns_the_latest_outcome_without_appending_or_rewriting_it()
    {
        var intent = Intent();
        var journal = Open();
        Assert.Null(journal.Prepare(intent).Problem);
        Assert.Null(journal.Complete(intent.Request, "applied", After).Problem);
        Assert.Equal("applied", Open().Prepare(intent).Event!.Phase);
        Assert.Null(Open().Complete(intent.Request, "applied", After).Problem);
        Assert.Equal("request-conflict", Open().Complete(intent.Request, "failed").Problem);
        Assert.Equal(2, Open().History().Events!.Length);
    }

    [Theory]
    [InlineData("device"), InlineData("payload"), InlineData("revision"), InlineData("before"), InlineData("value")]
    public void Reusing_a_UUID_cannot_change_its_person_payload_or_before_state(string field)
    {
        var intent = Intent();
        Assert.Null(Open().Prepare(intent).Problem);
        var changed = field switch
        {
            "device" => intent with { Device = new('2', 32) },
            "payload" => intent with { PayloadSha256 = After },
            "revision" => intent with { BeforeRevision = After },
            "before" => intent with { Before = true },
            _ => intent with { Value = false },
        };
        Assert.Equal("request-conflict", Open().Prepare(changed).Problem);
        Assert.Single(Open().History().Events!);
    }

    [Theory]
    [InlineData("prepared"), InlineData("unconfirmed")]
    public void Unresolved_evidence_blocks_a_different_change(string phase)
    {
        var intent = Intent();
        Assert.Null(Open().Prepare(intent).Problem);
        if (phase != "prepared") { Assert.Null(Open().Complete(intent.Request, phase).Problem); }
        Assert.Equal("journal-unresolved", Open().Prepare(Intent()).Problem);
    }

    [Fact]
    public void A_failed_change_can_close_but_cannot_be_rewritten_as_success()
    {
        var intent = Intent();
        Assert.Null(Open().Prepare(intent).Problem);
        Assert.Null(Open().Complete(intent.Request, "failed").Problem);
        Assert.Equal("request-conflict", Open().Complete(intent.Request, "applied", After).Problem);
        Assert.Null(Open().Prepare(Intent()).Problem);
    }

    [Theory]
    [InlineData("corrupt"), InlineData("foreign"), InlineData("truncate"), InlineData("oversize")]
    [InlineData("public")]
    [InlineData("missing-journal"), InlineData("missing-head"), InlineData("rollback-journal"), InlineData("rollback-head")]
    public void Missing_corrupt_foreign_or_rolled_back_evidence_never_resets_to_writable_history(string fault)
    {
        var intent = Intent();
        Assert.Null(Open().Prepare(intent).Problem);
        var oldJournal = File.ReadAllBytes(PathName); var oldHead = File.ReadAllBytes(Head);
        Assert.Null(Open().Complete(intent.Request, "applied", After).Problem);
        using var foreign = P256KeyPair.Generate();
        if (fault == "corrupt") { var bytes = File.ReadAllBytes(PathName); bytes[^1] ^= 1; File.WriteAllBytes(PathName, bytes); }
        if (fault is "truncate" or "oversize") { using var stream = File.OpenWrite(PathName); stream.SetLength(fault == "truncate" ? 8 : HostConfigJournal.MaxBytes + 1); }
        if (fault == "missing-journal") { File.Delete(PathName); }
        if (fault == "missing-head") { File.Delete(Head); }
        if (fault == "rollback-journal") { File.WriteAllBytes(PathName, oldJournal); }
        if (fault == "rollback-head") { File.WriteAllBytes(Head, oldHead); }
        if (fault == "public" && OperatingSystem.IsWindows())
        {
            var file = new FileInfo(PathName); var acl = file.GetAccessControl();
            acl.SetAccessRuleProtection(false, true); file.SetAccessControl(acl);
        }
        else if (fault == "public") { File.SetUnixFileMode(PathName, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.OtherRead); }
        var journal = Open(fault == "foreign" ? foreign : key);
        Assert.Equal("journal-unavailable", journal.History().Problem);
        Assert.Equal("journal-unavailable", journal.Prepare(Intent()).Problem);
        Assert.Single(logs);
    }

    [Fact]
    public void An_interrupted_head_write_is_not_a_durable_intent_or_a_writable_restart()
    {
        var journal = Open(write: (path, bytes) =>
        {
            if (path == Head) { throw new IOException("fixture write failure"); }
            DeviceMacFile.Write(path, bytes, logs.Add);
        });
        Assert.Equal("journal-unavailable", journal.Prepare(Intent()).Problem);
        Assert.Equal("journal-unavailable", journal.Prepare(Intent()).Problem);
        Assert.True(File.Exists(PathName));
        Assert.Equal("journal-unavailable", Open().History().Problem);
    }

    [Theory]
    [InlineData("terminal-first"), InlineData("duplicate-prepare"), InlineData("changed-terminal"), InlineData("unknown-phase")]
    [InlineData("future-version"), InlineData("future-head"), InlineData("head-sequence")]
    public void Even_authenticated_but_inconsistent_history_is_not_an_authority(string fault)
    {
        var intent = Intent();
        var prepared = new HostConfigEvent(intent, "prepared");
        HostConfigEvent[] events = fault switch
        {
            "terminal-first" => [prepared with { Phase = "applied", AfterRevision = After }],
            "duplicate-prepare" => [prepared, prepared],
            "changed-terminal" => [prepared, new(intent with { Value = false }, "applied", After)],
            "unknown-phase" => [prepared, prepared with { Phase = "future" }],
            _ => [prepared],
        };
        WriteFixture(events, fault == "future-version" ? 2 : 1, fault == "future-head" ? 2 : 1,
            fault == "head-sequence" ? 0 : null);
        Assert.Equal("journal-unavailable", Open().History().Problem);
    }

    [Fact]
    public void Invalid_intents_and_terminal_shapes_do_not_create_change_evidence()
    {
        var intent = Intent();
        foreach (var invalid in new[] { intent with { Request = Guid.Empty }, intent with { Device = "agent" },
            intent with { ParentPresent = false }, intent with { FilePresent = false }, intent with { UndoOf = intent.Request } })
        { Assert.Equal("invalid-intent", Open().Prepare(invalid).Problem); }
        Assert.Empty(Open().History().Events!);
        Assert.Null(Open().Prepare(intent).Problem);
        Assert.Equal("invalid-terminal", Open().Complete(intent.Request, "applied").Problem);
        Assert.Equal("invalid-terminal", Open().Complete(intent.Request, "failed", After).Problem);
        Assert.Equal("invalid-terminal", Open().Complete(intent.Request, "future").Problem);
        Assert.Equal("prepared", Assert.Single(Open().History().Events!).Phase);
    }

    [Fact]
    public void The_journal_cap_refuses_a_new_change_without_discarding_undo_evidence()
    {
        var events = Enumerable.Range(0, HostConfigJournal.MaxEvents / 2).SelectMany(_ =>
        {
            var intent = Intent();
            return new[] { new HostConfigEvent(intent, "prepared"), new HostConfigEvent(intent, "applied", After) };
        }).ToArray();
        WriteFixture(events);
        Assert.Equal("journal-full", Open().Prepare(Intent()).Problem);
        Assert.Equal(HostConfigJournal.MaxEvents, Open().History().Events!.Length);
    }

    [Fact]
    public void Preparing_reserves_space_for_a_terminal_fact_before_allowing_any_config_write()
    {
        var intent = Intent();
        var body = JsonSerializer.SerializeToUtf8Bytes(new { v = 1, events = new[] { new HostConfigEvent(intent, "prepared") } },
            new JsonSerializerOptions(JsonSerializerDefaults.Web));
        Assert.Equal("journal-full", Open(maxBytes: body.Length + 33).Prepare(intent).Problem);
        Assert.Empty(Open().History().Events!);
    }

    void WriteFixture(HostConfigEvent[] events, int version = 1, int headVersion = 1, int? sequence = null)
    {
        var body = JsonSerializer.SerializeToUtf8Bytes(new { v = version, events }, new JsonSerializerOptions(JsonSerializerDefaults.Web));
        var head = JsonSerializer.SerializeToUtf8Bytes(new { v = headVersion, sequence = sequence ?? events.Length, digest = Convert.ToHexStringLower(SHA256.HashData(body)) });
        DeviceMacFile.Write(PathName, [.. DeviceMacFile.Mac(body, key, "agent-bridge host config journal v1"u8), .. body], logs.Add);
        DeviceMacFile.Write(Head, [.. DeviceMacFile.Mac(head, key, "agent-bridge host config journal head v1"u8), .. head], logs.Add);
    }
}
