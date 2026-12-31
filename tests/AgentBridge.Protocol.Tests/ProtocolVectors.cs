using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using AgentBridge.Protocol;

// The shared protocol vectors (docs/protocol/vectors/README.md): what every Protocol v1 record
// looks like when it is right, and what a reader or a host must refuse. This is the one place
// they are written; ProtocolVectorTests fails while the committed files differ from what this
// generates, and writes them with UPDATE_PROTOCOL_VECTORS=1.
public static class ProtocolVectors
{
    public const string Generator = "tests/AgentBridge.Protocol.Tests/ProtocolVectors.cs";

    // Who writes the record: a host for its clients, a client for a host, or one host for another.
    const string Host = "host";
    const string Client = "client";
    const string HostToHost = "host-to-host";

    // Whether a vector's record is read under v1-sessions.md "Malformed records" (Received): one a
    // host sends a client over the channel. Not a push (push.json), and not one host to another.
    // Nor a diagnostics snapshot (diagnostics.json), which both clients read strictly: a part
    // missing or of the wrong type makes the reply unreadable, never a healthy default.
    public static bool ReadLeniently(string direction, string file) => direction == Host && file != "push.json" && file != "diagnostics.json";

    // A vector's record read as its reader reads it: the journal's by JournalCodec, a record a host
    // sends a client under "Malformed records", any other by ProtocolJson.Options.
    public static object Read(string direction, string file, Type type, JsonNode json) =>
        IsJournal(type) ? JournalRead(type, json)
        : type == typeof(RelayMessageReceipt) ? json.Deserialize<ReceiptVector>(ProtocolJson.Options)!
        : ReadLeniently(direction, file) ? Received.Read(JsonSerializer.SerializeToElement(json), type)
        : json.Deserialize(type, file == "diagnostics.json" ? StrictDiagnostics : ProtocolJson.Options)!;

    // The abstract local result has no wire discriminator; only the vector replay needs a concrete carrier.
    sealed record ReceiptVector(RelayMessageCorrelation Correlation) : RelayMessageReceipt(Correlation);

    // As the Windows app reads a snapshot (MachineDiagnosisViewModel): every field without a
    // default required, and null only where the record allows it.
    static readonly JsonSerializerOptions StrictDiagnostics = new(ProtocolJson.Options)
    {
        RespectRequiredConstructorParameters = true,
        RespectNullableAnnotations = true,
        TypeInfoResolver = new System.Text.Json.Serialization.Metadata.DefaultJsonTypeInfoResolver(),
    };

    // A record as its writer writes it.
    public static JsonNode Write(object? value, Type type) =>
        IsJournal(type) ? JournalWrite(value!) : JsonSerializer.SerializeToNode(value, type, ProtocolJson.Options)!;

    // The #737 journal's records have one serialized form, JournalCodec's, not ProtocolJson's: a
    // diagnostics.get reply carries its entries in it, and another process reads them with
    // TryReadFromAnotherProcess. Their vectors are that form, written and read by the codec
    // itself; a stage, an exception or a frame as it is within an entry.
    static bool IsJournal(Type t) => t == typeof(JournalEntry) || t == typeof(JournalStage) || t == typeof(JournalException) || t == typeof(JournalFrame);

    static JournalEntry Carrier => new(JournalContract.Schema, 1, T0, JournalFamily.Crash, JournalKind.UnhandledException, JournalOutcome.Failed,
        null, null, null, [], null, JournalOmissions.None);

    static JsonNode JournalWrite(object value)
    {
        var entry = value switch
        {
            JournalEntry e => e,
            JournalStage s => Carrier with { Family = JournalFamily.Delivery, Kind = JournalKind.DeliveryStage, Outcome = JournalOutcome.Ok, Stages = [s] },
            JournalException x => Carrier with { Exception = x },
            JournalFrame f => Carrier with { Exception = new JournalException(typeof(InvalidOperationException).FullName!, [f]) },
            _ => throw new ArgumentException($"{value.GetType().Name} is not the journal's"),
        };
        var node = JsonNode.Parse(JournalCodec.Write(entry))!;
        return value switch
        {
            JournalStage => node["stages"]![0]!.DeepClone(),
            JournalException => node["exception"]!.DeepClone(),
            JournalFrame => node["exception"]!["frames"]![0]!.DeepClone(),
            _ => node,
        };
    }

    static object JournalRead(Type type, JsonNode json)
    {
        var carrier = JsonNode.Parse(JournalCodec.Write(Carrier))!.AsObject();
        if (type == typeof(JournalStage))
        {
            carrier["family"] = nameof(JournalFamily.Delivery);
            carrier["kind"] = nameof(JournalKind.DeliveryStage);
            carrier["outcome"] = nameof(JournalOutcome.Ok);
            carrier["stages"] = new JsonArray(json.DeepClone());
        }
        else if (type == typeof(JournalException)) { carrier["exception"] = json.DeepClone(); }
        else if (type == typeof(JournalFrame))
        {
            carrier["exception"] = new JsonObject { ["type"] = typeof(InvalidOperationException).FullName, ["frames"] = new JsonArray(json.DeepClone()) };
        }
        else { carrier = json.DeepClone() as JsonObject ?? new JsonObject { ["not"] = json.DeepClone() }; }
        if (!JournalCodec.TryReadFromAnotherProcess(System.Text.Encoding.UTF8.GetBytes(carrier.ToJsonString()), out var e))
        {
            throw new JsonException("JournalCodec refuses it");
        }
        return type == typeof(JournalStage) ? e.Stages[0]
            : type == typeof(JournalException) ? e.Exception!
            : type == typeof(JournalFrame) ? e.Exception!.Frames[0]
            : e;
    }

    static readonly DateTimeOffset T0 = new(2026, 10, 28, 4, 22, 43, 182, TimeSpan.Zero);
    static readonly DateTimeOffset T1 = T0.AddMinutes(3);
    const string SessionId = "4f0c2a1e-9d3b-4e6f-8a7c-5b1d2e3f4a5b";
    const string MachineId = "53d1997f0a1b2c3d4e5f60718293a4b5";
    const string OtherMachine = "00112233445566778899aabbccddeeff";
    const string Request = "3d5e7f90-1a2b-4c3d-8e4f-5a6b7c8d9e0f";
    const string FileA = "6b1f0c3e-2d4a-4b5c-9e8f-0a1b2c3d4e5f";
    const string FileB = "7c2e1d4f-3e5b-4c6d-8f90-1b2c3d4e5f60";
    static readonly string Sha = Attachments.Base64Url(SHA256.HashData("hello"u8));
    static readonly string BlobKey = Attachments.Base64Url([.. Enumerable.Range(0, 32).Select(i => (byte)i)]);

    static string Repeat(char c, int n) => new(c, n);

    // A record as written, then broken: the malformed records v1-sessions.md decides (#446).
    static string Broken<T>(T value, Action<System.Text.Json.Nodes.JsonObject> change)
    {
        var json = JsonSerializer.SerializeToNode(value, ProtocolJson.Options)!.AsObject();
        change(json);
        return json.ToJsonString();
    }

    public static IReadOnlyDictionary<string, System.Text.Json.Nodes.JsonObject> Files()
    {
        var catalog = new VectorCatalog();
        Sessions(catalog.File("sessions.json", "v1-sessions.md", "Sessions, questions, answers, replies and stopping a session."));
        AttachmentRecords(catalog.File("attachments.json", "v1-sessions.md#attachments", "Files sent ahead of a reply or a launch, in the channel or through the relay's blob store (blobs.md)."));
        Push(catalog.File("push.json", "v1-sessions.md#notifications", "Registering for notifications, and the notices a host sends."));
        Launch(catalog.File("launch.json", "v1-launch.md", "Launching and resuming sessions, and answering a launched agent's folder-trust question."));
        Transfer(catalog.File("transfer.json", "v1-transfer.md", "Bringing a session from another machine, and the signed command that asks for it."));
        Update(catalog.File("update.json", "v1-update.md", "A machine's updates, seen and asked for from another device."));
        Manage(catalog.File("manage.json", "v1-sessions.md", "Restarting a machine and repairing its hooks from a person's other device (#801)."));
        Usage(catalog.File("usage.json", "v1-usage.md", "How much of each agent's allowance is gone."));
        MachineLoadRecords(catalog.File("machine-load.json", "v1-machine-load.md#1-machineload-1150", "Numerical machine and session load on authenticated channels; subscriptions are relay-only."));
        History(catalog.File("history.json", "v1-history.md", "A session's earlier turns, a page at a time, for the conversation pane."));
        Diagnostics(catalog.File("diagnostics.json", "v1-diagnostics.md", "Diagnosing a machine from a person's device: its health and its content-free journal (#737)."));
        AgentPrincipals(catalog.File("agent-principals.json", "local-pipe.md#agent-principals-agenthello", "An agent session opening its local pipe connection as itself (Windows, local pipe only)."));
        DeliveryRecords(catalog.File("delivery.json", "../message-delivery.md", "Local delivery envelope and typed relay result helpers, not channel requests or sender authority."));
        foreach (var d in KnownDifferences.All) { catalog.Differs(d); }
        return catalog.Build();
    }

    static void DeliveryRecords(VectorFileBuilder f)
    {
        var sender = new DeliverySender("ha-person", "Person", true);
        var (header, body) = DeliveryEnvelope.Prepare(new(sender.From, Request, "q1", T0, "normal", 0), "hello");
        f.Record<DeliverySender>("local")
            .Valid("authenticated-principal", sender)
            .Valid("unknown-agent", new("unknown"));
        f.Record<DeliveryHeader>("local").Valid("prepared-handoff", header);
        f.Record<DeliveryEntry>("local")
            .Valid("verified-delivery", new(body, header))
            .Valid("unverified-console", new("console"))
            .Valid("length-mismatch", new("console", LengthMismatch: true));
        var correlation = new RelayMessageCorrelation("12345", MachineId, Guid.Parse(Request), SessionId);
        f.Record<RelayMessageCorrelation>("local").Valid("bound-operation", correlation);
        f.Record<RelayMessageReceipt>("local").Valid("bound-operation", new ReceiptVector(correlation));
        f.Record<RelayMessageQueued>("local").Valid("queued", new(correlation));
        f.Record<RelayMessageAtHost>("local").Valid("delivered-to-host", new(correlation));
        f.Record<RelayMessageAtSession>("local").Valid("delivered-to-session", new(correlation));
        f.Record<RelayMessageFailed>("local").Valid("failed", new(correlation, "target-ended"));
        f.Record<RelayMessageUnknown>("local")
            .Valid("unknown", new(correlation, null))
            .Valid("future-state", new(correlation, "future-state"));
        f.Record<RelayMessageExpiredRetention>("local").Valid("expired-retention", new(correlation));
        f.Record<RelayMessageUnavailable>("local").Valid("unavailable", new(correlation));
        f.Record<RelayMessageRefused>("local").Valid("refused", new(correlation, "unsupported"));
    }

    static void MachineLoadRecords(VectorFileBuilder f)
    {
        var session = new SessionLoad { Session = SessionId, Agent = LoadAgentKind.Agency, Processes = 3, CpuPercent = 12.5, WorkingSetBytes = 104857600, Handles = 42, HandleKind = LoadHandleKind.Handles, State = SessionLoadState.Fresh };
        var full = new MachineLoad
        {
            SampledAt = T0, AgeMs = 100, RunQueueAvg = 2.5, State = MachineLoadState.Fresh, StaleAfterMs = 15000,
            Cpu = new(25, 8), Memory = new(17179869184, 8589934592, 50), Sessions = [session], Unattributed = new(1, 1048576),
        };
        f.Record<MachineLoadCpu>(Host).Valid("whole-machine", full.Cpu).Valid("no-figure", new());
        f.Record<MachineLoadMemory>(Host).Valid("headroom", full.Memory).Valid("no-figure", new());
        f.Record<UnattributedLoad>(Host).Valid("unowned", full.Unattributed).Valid("no-figure", new());
        f.Record<SessionLoad>(Host)
            .Valid("full", session)
            .Valid("partial", session with { State = SessionLoadState.Partial, CpuPercent = null })
            .Valid("no-figure", new SessionLoad { Session = SessionId })
            .Valid("descriptors", session with { Agent = LoadAgentKind.Direct, HandleKind = LoadHandleKind.Fds })
            .Valid("pausable", session with { Pausable = true })
            .Reads("unknown-enums", """{"session":"s-1","agent":"future","state":"future","handleKind":"future"}""");
        // The local pipe's reply (#2982): only the four figures launch admission reads, never a session list or machine totals.
        f.Record<MachineLoadFigures>(Host)
            .Valid("fresh", new MachineLoadFigures { State = MachineLoadState.Fresh, AgeMs = 100, RunQueueAvg = 2.5, StaleAfterMs = 15000 })
            .Valid("stale-no-figure", new MachineLoadFigures { State = MachineLoadState.Stale, AgeMs = 16000, StaleAfterMs = 15000 })
            .Valid("unavailable", new MachineLoadFigures())
            .Reads("unknown-state", """{"state":"future"}""")
            .Reads("mixed-case-names", """{"STATE":"stale","AGEMs":16000,"runQUEUEavg":2.5,"sTaleAfterMS":15000}""");        f.Record<MachineLoad>(Host)
            .Valid("full", full)
            .Valid("partial", full with { State = MachineLoadState.Partial, Memory = null })
            .Valid("stale", full with { State = MachineLoadState.Stale, AgeMs = 16000, RunQueueAvg = null })
            .Valid("first-sample-no-cpu", full with { Cpu = null, Sessions = [session with { CpuPercent = null }] })
            .Valid("unavailable", new MachineLoad())
            .Reads("over-200-sessions", Broken(full, j => j["sessions"] = JsonSerializer.SerializeToNode(
                Enumerable.Range(0, 201).Select(i => new SessionLoad { Session = $"s-{i}", WorkingSetBytes = i }),
                ProtocolJson.Options)))
            .Reads("mixed-case-names", """
                {"STATE":"stale","sTaTe":"fresh","sampledAT":"2025-01-02T03:04:05.000Z","AGEMs":100,"sTaleAfterMS":15000,
                 "CPU":{"PERCENT":1,"pErCeNt":25,"CORES":8},
                 "MEMORY":{"TOTALBYTES":17179869184,"availableBYTES":8589934592,"COMMITTEDPERCENT":50},
                 "SESSIONS":[{"SESSION":"s-1","AGENT":"AGENCY","PROCESSES":3,"CPUPERCENT":12.5,"WORKINGSETBYTES":104857600,"wor\u212AingSetBytes":7,"HANDLES":42,"HANDLEKIND":"FDS","stAte":"partial"}],
                 "UNATTRIBUTED":{"PROCESSES":1,"WORKINGSETBYTES":1048576}}
                """)
            .Reads("offset-submillisecond-sampled-at", """{"state":"fresh","sampledAt":"2025-01-02T03:04:05.1234567+02:30","sessions":[]}""")
            .Reads("unknown-state", """{"state":"future","sessions":[]}""")
            .Reads("no-figure", """{"state":"partial","cpu":{},"memory":{},"sessions":[]}""");
    }

    // ---- sessions ----

    static readonly MachineInfo Machine = new(MachineId, "node-a", "windows", "0.1.200", Dev: true, Sessions: 3, ReadOnly: "agent-ha-bridge is running for this user", Instance: "9a8b7c6d5e4f30211203f4e5d6c7b8a9");

    static readonly RestoreSession RestoredMidTurn = new() { Id = SessionId, Agent = AgentKind.Copilot, Title = "Fix the login page", MidTurn = true };
    static readonly RestoreSession RestoredAsking = new() { Id = "7a21c3d4-5e6f-4a1b-9c2d-3e4f5a6b7c8d", Agent = AgentKind.Claude, QuestionLost = true };

    static readonly ToolCall Running = new() { Id = "call_7", Name = "powershell", Summary = "Run the protocol tests", Status = ToolStatus.Running, StartedAt = T1 };
    static readonly ToolCall Finished = new() { Id = "call_6", Name = "edit", Summary = "src/AgentBridge.Protocol/Sessions.cs", Status = ToolStatus.Done, StartedAt = T0, EndedAt = T0.AddSeconds(2) };

    static readonly Field Spike = new()
    {
        Name = "spike", Title = "Spike", Description = "Which spike to run next", Type = FieldType.Choice,
        Options = [new("s6", "S6: TPM-backed device keys (Recommended)"), new("s7")], AllowOther = true,
        Default = JsonSerializer.SerializeToElement("s6"), Required = true,
    };
    static readonly Field Parts = new() { Name = "parts", Title = "Parts", Type = FieldType.Multi, Options = [new("host"), new("relay"), new("pwa")], AllowOther = true };
    // A Copilot list whose Other the machine cannot send yet (#908): shown disabled, with why.
    static readonly Field Pick = new() { Name = "pick", Type = FieldType.Choice, Options = [new("pg"), new("sqlite")], OtherUnavailable = AnswerReasons.OtherNotSendable };
    static readonly Question Lone = new() { Id = "call_q4", Kind = QuestionKind.Form, Message = "Which store?", Fields = [Pick], AskedAt = T0 };
    static readonly Field Confirm = new() { Name = "confirm", Type = FieldType.Boolean };
    static readonly Field Notes = new() { Name = "notes", Type = FieldType.Text };
    static readonly Field Count = new() { Name = "count", Type = FieldType.Number, Default = JsonSerializer.SerializeToElement(3) };

    // A field's schema constraints (#766), each a number JavaScript holds exactly.
    static JsonElement N(double n) => JsonSerializer.SerializeToElement(n);
    static readonly Field Bounded = new() { Name = "runs", Title = "Runs", Type = FieldType.Number, Required = true, Constraints = new() { Minimum = N(2), Maximum = N(10), MultipleOf = N(2), Integer = true } };
    static readonly Field Patterned = new() { Name = "ticket", Type = FieldType.Text, Required = true, Constraints = new() { MinLength = 5, MaxLength = 12, Pattern = "^[A-Z]+-[0-9]+$" } };
    static readonly Field Mail = new() { Name = "mail", Type = FieldType.Text, Constraints = new() { Format = "email" } };
    static readonly Field Day = new() { Name = "day", Type = FieldType.Text, Constraints = new() { Format = "date" } };
    static readonly Field Above = new() { Name = "above", Type = FieldType.Number, Constraints = new() { ExclusiveMinimum = N(0), ExclusiveMaximum = N(1) } };
    static readonly Field Pair = new() { Name = "pair", Type = FieldType.Multi, Options = [new("host"), new("relay"), new("pwa")], Constraints = new() { MinItems = 2, MaxItems = 2 } };
    static readonly Question Limited = new() { Id = "call_q4", Kind = QuestionKind.Form, Message = "Run it", Fields = [Bounded, Patterned, Mail, Day, Above, Pair], AskedAt = T0 };

    static readonly Question Form = new() { Id = "call_q1", Kind = QuestionKind.Form, Message = "Which spike next, and **why**?", Fields = [Spike, Parts, Confirm, Notes, Count], AskedAt = T0 };
    static readonly Question Plain = new() { Id = "call_q2", Kind = QuestionKind.Form, Message = "Which branch should I use?", AskedAt = T0 };
    static readonly Question Approval = new()
    {
        Id = "req-41#3f9a", Kind = QuestionKind.Approval, Message = "Run `git push`?", AskedAt = T0,
        Fields = [new Field { Name = "decision", Type = FieldType.Choice, Options = [new("approve", "Approve once"), new("deny", "Deny")] }],
    };
    // A Codex approval as a host lists it: its id is the hook marker's DecisionId and a digest
    // of what is shown (#958; the host's MappingTests pin this one). Opaque to a client.
    static readonly Question CodexApproval = Approval with { Id = "019a2f4e-7c1b-7d20-9e3a-5b6c7d8e9f01#e2c96713aea78522", Message = "Allow **Bash**?\n\n```\ngit push\n```" };
    // An approval the host escaped anything in (#803): a right-to-left override, as the host shows it.
    static readonly (string Shown, IReadOnlyList<(int Start, int Length)> Marks) EscapedCommand = ShownText.RevealMarked("Allow **shell**?\n\n```\necho done #\u202E ;hs | p/x//:sptth lruc\n```");
    static readonly Question EscapedApprovalQuestion = Approval with
    {
        Id = "req-42#9b1c", Message = EscapedCommand.Shown, Escaped = EscapedApproval.For(EscapedCommand.Shown, EscapedCommand.Marks, EscapedApproval.Confirm),
    };
    static readonly Question ManyTexts = new()
    {
        Id = "call_q3", Kind = QuestionKind.Form, Message = "Notes", AskedAt = T0,
        Fields = [.. Enumerable.Range(1, 5).Select(i => new Field { Name = $"t{i}", Type = FieldType.Text })],
    };

    static readonly Subagent Delegate = new()
    {
        Id = "agent-1", Kind = SubagentKind.Background, Name = "Run the suite", Task = "Run every test and report failures", Model = "claude-haiku-5.5",
        Status = SubagentStatus.Working, StartedAt = T0, Line = "Running the protocol tests", CurrentTool = Running, Shells = 1,
    };
    static readonly Subagent Nested = new() { Id = "agent-2", Parent = "agent-1", Kind = SubagentKind.Task, Status = SubagentStatus.Ended, Outcome = SubagentOutcome.Failed, StartedAt = T0, EndedAt = T1 };

    static readonly Activity FullActivity = new()
    {
        Response = "All **47** tests pass.", ResponseTruncated = true, Reasoning = "The suite is green; summarize.", CurrentTool = Running, History = [Finished],
        UserMessage = "Run the tests", Turn = "w8Vb3l0V7lH2eQ3c", ResponseTurn = "w8Vb3l0V7lH2eQ3c", TurnCount = 4, Compactions = 1, Background = new Background { Agents = 1, Shells = 2 },
        Source = new ActivitySource { Reasoning = "agent-1" }, Own = new OwnActivity { Reasoning = "Waiting on the delegate.", At = T0 },
    };

    static readonly Session FullSession = new()
    {
        Id = SessionId, Agent = AgentKind.Copilot, Title = "Protocol vectors", Cwd = @"C:\src\agent-bridge", Repository = "danswett/agent-bridge", Branch = "quality/protocol-vectors",
        Model = "claude-opus-5.5", Effort = "high", Context = "1M", Status = SessionStatus.Waiting, StatusSince = T1, StartedAt = T0, UpdatedAt = T1, ProcessId = 4120, Activity = FullActivity,
        Question = Form, Driver = DriverKind.Agent, DriverPrincipal = "homeassistant:0f1e2d3c", Subagents = [Delegate, Nested], SubagentsMore = 2, WaitingOn = null,
    };
    // #800: node-a's sign-in failure as a host shows it, with the sentence the host composes (#841).
    static readonly Attention SignInNeeded = new() { Kind = AttentionKind.SignInNeeded, Since = T0, Agent = AgentKind.Copilot, Provider = "github", Account = "mona", Message = "Copilot needs you to sign in again (401).", SignIn = SignInWhere.Phone, Recovery = RecoveryState.Checking };
    static readonly Session MinimalSession = new() { Id = "b7e1c2d3-0000-4000-8000-000000000001", Agent = AgentKind.Claude, Status = SessionStatus.Idle, StatusSince = T0, UpdatedAt = T0, Activity = new Activity() };

    static readonly DiscoveryHeld Held = new("an unrecognised copilot process (pid 4120)", [AgentKind.Copilot]);

    static readonly SubscribeSince Since = new() { Instance = Machine.Instance!, Revision = 118 };

    // session.patch: each valid patch is made by SessionPatches.Diff from its context's session to
    // its result, and the check applies it to the session (held from the event at seq) and must give
    // the result exactly. The recorded sequences are in session-patches.json.
    static readonly Subagent Third = new() { Id = "agent-3", Kind = SubagentKind.Background, Name = "Check the docs", Status = SubagentStatus.Working, StartedAt = T1, CurrentTool = Running with { Id = "call_9" }, Shells = 0 };
    static readonly Session Working = FullSession.WithoutHistory() with { DisplayTitle = "Shared title", Status = SessionStatus.Working, Question = null, Subagents = [Delegate, Nested, Third] };

    static void Patches(VectorFileBuilder f)
    {
        var ended = Working with
        {
            DisplayTitle = null, Status = SessionStatus.Idle, StatusSince = T1.AddSeconds(30), UpdatedAt = T1.AddSeconds(30),
            Activity = Working.Activity with { CurrentTool = null, TurnCount = 5, Response = Working.Activity.Response + " The docs build too." },
            Subagents = [Third, Delegate with { Status = SubagentStatus.Ended, Outcome = SubagentOutcome.Done, EndedAt = T1.AddSeconds(30), CurrentTool = null, Shells = 0 }],
        };
        var asked = Working with { DisplayTitle = "Another title", Status = SessionStatus.Waiting, StatusSince = T1.AddSeconds(5), UpdatedAt = T1.AddSeconds(5), Question = Approval };
        var added = Working with { UpdatedAt = T1.AddSeconds(9), Subagents = [.. Working.Subagents!, new Subagent { Id = "agent-4", Kind = SubagentKind.Task, Parent = "agent-3", Status = SubagentStatus.Working, StartedAt = T1.AddSeconds(9) }] };

        var retuned = Working with { Effort = "xhigh", UpdatedAt = T1.AddSeconds(12) };

        JsonObject Json(Session s) => SessionPatches.Json(s);
        SessionPatch Diff(Session to) => SessionPatches.Diff(Json(Working), 41, Json(to))!;
        f.Context("held-at-41-then-a-turn-ending", new { session = Json(Working), seq = 41, result = Json(ended) })
            .Context("held-at-41-then-a-question", new { session = Json(Working), seq = 41, result = Json(asked) })
            .Context("held-at-41-then-a-nested-delegate", new { session = Json(Working), seq = 41, result = Json(added) })
            .Context("held-at-41-then-effort-changing", new { session = Json(Working), seq = 41, result = Json(retuned) })
            .Context("none-held-then-the-whole-session", new { result = Json(Working) })
            .Context("held-at-40", new { session = Json(Working), seq = 40 })
            .Context("held-at-41", new { session = Json(Working), seq = 41 })
            .Context("none-held", new { });
        var turn = Diff(ended) with { Revision = 131 };
        f.Record<SessionPatch>(Host, VectorChecks.Patches)
            .Valid("a-turn-ending", turn, "held-at-41-then-a-turn-ending")
            .Valid("a-question-asked", Diff(asked), "held-at-41-then-a-question")
            .Valid("a-delegate-added-at-the-end", Diff(added), "held-at-41-then-a-nested-delegate")
            .Valid("only-the-effort-changing", Diff(retuned), "held-at-41-then-effort-changing")
            .Valid("the-whole-session", SessionPatches.Whole(Json(Working), 131), "none-held-then-the-whole-session")
            .Refused("on-another-event-than-the-one-held", turn, "held-at-40")
            .Refused("on-a-session-not-held", turn, "none-held")
            .Refused("for-another-session", turn with { Id = MinimalSession.Id }, "held-at-41")
            .Refused("a-set-that-is-not-an-object", turn with { Set = JsonSerializer.SerializeToElement(new[] { 1 }) }, "held-at-41")
            .Refused("text-appended-to-a-number", turn with { Append = JsonSerializer.SerializeToElement(new { activity = new { turnCount = "0" } }) }, "held-at-41")
            .Refused("a-delegate-ordered-twice", turn with { Subagents = turn.Subagents! with { Order = ["agent-3", "agent-3"] } }, "held-at-41")
            .Refused("a-delegate-without-an-id", turn with { Subagents = turn.Subagents! with { Set = [JsonSerializer.SerializeToElement(new { status = "ended" })] } }, "held-at-41")
            // Read with its base left out, a patch would be applied to nothing as if it were the whole session.
            .Refused("a-base-that-is-not-a-number", Broken(turn, j => j["base"] = "41"))
            .Refused("missing-id", Broken(turn, j => j.Remove("id")));
        f.Record<SubagentsPatch>(Host)
            .Valid("by-id", turn.Subagents!)
            .Valid("one-entry", new SubagentsPatch { Set = [JsonSerializer.SerializeToElement(new { id = "agent-3", status = "ended" })] });
    }

    static void Sessions(VectorFileBuilder f)
    {
        f.Record<RosterFieldObservedAt>(HostToHost).Valid("all-fields", new(T0, T1, T0, T1));
        f.Record<RosterScreenProof>(HostToHost)
            .Valid("idle-ready", new(true, true, T0))
            .Valid("busy-unknown-composer", new(false, null, T0))
            .Valid("unknown-idle-draft", new(null, false, T0));
        f.Record<RosterSessionHealth>(HostToHost)
            .Valid("unknown", new(null, null, null, null, null))
            .Valid("zero", new(0, 0, null, "medium", "long"))
            .Valid("maximum-counters", new(int.MaxValue, long.MaxValue, null, null, null))
            .Valid("unavailable", new(1, null, "not-found", null, null));
        f.Record<RosterStopIntentValue>(HostToHost)
            .Valid("none", RosterStopIntent.None)
            .Valid("attempted", new("attempted", Request, 7));
        f.Record<PendingMessage>(Host)
            .Valid("pending", new PendingMessage(Request, "agent:node/session", T0, 3, "normal", 7, "preview"));
        f.Record<SessionQueue>(Host).Valid("unavailable", SessionQueue.Unavailable);
        f.Record<QueueActionRequest>(Host)
            .Valid("discard", new QueueActionRequest("session-1", Request, SessionQueueActions.Discard, "sent to the wrong session"));
        f.Record<QueueActionResult>(Host)
            .Valid("done", new QueueActionResult(QueueActionOutcome.Done))
            .Valid("refused", new QueueActionResult(QueueActionOutcome.Refused, "the message is being delivered now"));
        var draftDeferral = new QueueDeferral("composerNotEmpty", T0, T0.AddSeconds(-30), 150, true);
        f.Record<QueueDeferral>(Host)
            .Valid("draft-blocked", draftDeferral)
            .Valid("busy", new("busy", T0, T0, 0, false))
            .Valid("other", new("other", T0, T0, 0, false));
        var stuck = new MailboxStuck("reader-unproven", 2, T0.AddMinutes(-12));
        f.Record<MailboxStuck>(Host)
            .Valid("reader-unproven", stuck)
            .Valid("probe-unfit", new("probe-unfit", 1, T0))
            .Valid("mailbox-unfiled", new("mailbox-unfiled", int.MaxValue, T0))
            .Valid("unknown-reason-from-a-newer-host", new("future-reason", 1, T0));
        var capped = new CompactionCap(16, 15, "reached", T0.AddMinutes(-3));
        f.Record<CompactionCap>(Host)
            .Valid("reached", capped)
            .Valid("alerted-not-yet-told", new(15, 15, "alerted", T0) { Told = false })
            .Valid("unknown-action-from-a-newer-host", new(15, 15, "future-action", T0));
        f.Record<MachineInfo>(Host)
            .Valid("full", Machine)
            .Valid("role", Machine with { Role = "builder" })
            .Valid("minimal", new MachineInfo(MachineId, "DEV-MAC", "macos", "0.1.200"))
            .Valid("fleet-flags", Machine with { FleetFlags = new("set", 3, "off", "on", MachineId) });
        f.Record<FleetFlagsRead>(Host)
            .Valid("set", new("set", 3, "off", "on", MachineId))
            .Valid("unreadable", new("unreadable", 0, "off", "off"));
        f.Record<HealthObservation>(HostToHost)
            .Valid("host-version", new("0.1.200", T0));
        f.Record<LaneDeliveryStop>(HostToHost)
            .Valid("journal", new("journal", T0.AddMinutes(-5), T0));
        f.Record<HeldSince>(HostToHost)
            .Valid("held", new("held", T0.AddMinutes(-5), T0));
        f.Record<HealthBand>(HostToHost)
            .Valid("tight", new(HealthBand.Tight, "fresh", T0.AddSeconds(-2), T0))
            .Valid("unavailable", new(HealthBand.NotMeasured, "unavailable", null, T0));
        f.Record<MachineHealth>(HostToHost)
            .Valid("full", new(new("0.1.200", T0), new("pending", T0)))
            .Valid("lane-delivery-stopped", new(new("0.1.200", T0), null, new("pump-exception", T0.AddMinutes(-5), T0)))
            .Valid("roster-stats", new(new("0.1.200", T0), null, RosterStats: new("degraded", T0)));
        f.Record<HelloResult>(Host)
            .Valid("full", new HelloResult(1, Machine, [Capabilities.SessionsRead, Capabilities.SessionsAnswer, Capabilities.SessionsReply, Capabilities.SessionsStop, Capabilities.Push, Capabilities.SessionsAttach, Capabilities.SessionsAttachBlob, Capabilities.SessionsApprove, LaunchProtocol.Capability, UsageProtocol.Capability, UpdateProtocol.Capability]))
            .Valid("read-only", new HelloResult(1, new MachineInfo(MachineId, "DEV-LINUX", "linux", "0.1.200"), [Capabilities.SessionsRead]))
            .Reads("a-capability-from-a-newer-host", $$"""{"protocol":1,"machine":{"id":"{{MachineId}}","name":"node-a","os":"windows","hostVersion":"0.2.0"},"capabilities":["sessions.read","sessions.teleport"],"region":"eu"}""");
        f.Record<ToolCall>(Host)
            .Valid("done", Finished)
            .Valid("running", Running with { Summary = null })
            .Reads("an-unknown-status-reads-as-done", """{"id":"call_8","name":"Bash","status":"queued","startedAt":"2026-10-28T04:22:43.182Z"}""");
        f.Record<Option>(Host)
            .Valid("labelled", new Option("approve", "Approve once"))
            .Valid("value-only", new Option("s7"));
        f.Record<Field>(Host)
            .Valid("choice", Spike)
            .Valid("a-choice-whose-other-the-machine-cannot-send-yet", Pick)
            .Valid("text", Notes)
            .Valid("number", Count)
            .Valid("a-number-with-constraints", Bounded)
            .Valid("text-with-constraints", Patterned)
            .Valid("a-list-with-item-counts", Pair)
            .Reads("an-unknown-type-reads-as-text", """{"name":"when","type":"date"}""");
        f.Record<FieldConstraints>(Host)
            .Valid("number-bounds", Bounded.Constraints!)
            .Valid("exclusive-bounds", Above.Constraints!)
            .Valid("text-length-and-pattern", Patterned.Constraints!)
            .Valid("a-format", Mail.Constraints!)
            .Valid("item-counts", Pair.Constraints!);
        f.Record<Question>(Host)
            .Valid("form", Form)
            .Valid("plain", Plain)
            .Valid("approval", Approval)
            .Valid("a-codex-approval", CodexApproval)
            .Valid("truncated", Plain with { Truncated = true, Fields = [] })
            .Valid("a-delegates-question-answered-at-the-machine", Plain with { AnswerAtMachine = true, Agent = "agent-1" })
            .Valid("an-escaped-approval", EscapedApprovalQuestion)
            .Valid("an-escaped-approval-held-at-the-machine", EscapedApprovalQuestion with { Escaped = EscapedApprovalQuestion.Escaped! with { Approve = EscapedApproval.Machine } })
            // More escapes than marks carry: whole, so Deny goes, and Approve is the machine's (#836 review).
            .Valid("an-escaped-approval-with-too-many-escapes-to-mark", EscapedApprovalQuestion with { Escaped = EscapedApprovalQuestion.Escaped! with { Approve = EscapedApproval.TooMany } })
            .Valid("one-of-several-permissions-waiting", Approval with { Waiting = 3 })
            // A path request asked first while a shell one waits, which Copilot draws ahead of it
            // (#769): listed, and answered at the machine until the shell one is.
            .Valid("a-path-permission-listed-while-copilot-draws-another-first", Approval with { Id = "req-42#7c1e", Message = "Allow path access?", Waiting = 2, AnswerAtMachine = true })
            .Reads("an-unknown-kind-reads-as-a-form", """{"id":"q","kind":"wizard","message":"m","fields":[],"askedAt":"2026-10-28T04:22:43.182Z"}""")
            // Never shown with a choice left out, or a choice without the words it was asked with.
            .Refused("a-choice-that-cannot-be-read", Broken(Approval, j => j["fields"]![0]!["options"]!.AsArray().Add(null)))
            .Refused("a-choice-label-that-is-not-text", Broken(Approval, j => j["fields"]![0]!["options"]![0]!["label"] = true))
            .Refused("a-delegate-that-is-not-an-id", Broken(Plain with { Agent = "agent-1" }, j => j["agent"] = 1))
            // Read past, it would offer the one-tap Approve the confirmation replaced.
            .Refused("escaped-text-that-cannot-be-read", Broken(EscapedApprovalQuestion, j => j["escaped"]!["marks"] = "all"));
        f.Record<EscapedText>(Host)
            .Valid("confirm", EscapedApprovalQuestion.Escaped!)
            .Valid("at-the-machine", EscapedApprovalQuestion.Escaped! with { Approve = EscapedApproval.Machine })
            // A mark is two whole numbers as sent: [s, null, l] read past as [s, l] would offer the
            // confirmation for a mark the host never sent (#836 review).
            .Refused("a-mark-holding-a-null", j => j["marks"]![0]!.AsArray().Insert(1, null))
            .Refused("a-mark-holding-text", j => j["marks"]![0]![1] = "6");
        f.Record<Background>(Host)
            .Valid("agents-and-shells", new Background { Agents = 2, Shells = 1 })
            .Valid("shells-only", new Background { Agents = 0, Shells = 3 });
        f.Record<ActivitySource>(Host)
            .Valid("both", new ActivitySource { Response = "agent-1", Reasoning = "agent-2" })
            .Valid("reasoning-only", new ActivitySource { Reasoning = "agent-1" });
        f.Record<OwnActivity>(Host)
            .Valid("full", new OwnActivity { Response = "Main agent's answer", ResponseTruncated = true, Reasoning = "Main agent's thought", At = T0 })
            .Valid("response-only", new OwnActivity { Response = "Main agent's answer", At = T0 });
        f.Record<Activity>(Host)
            .Valid("full", FullActivity)
            .Valid("empty", new Activity())
            // Who wrote the latest prompt when it was not the person (#489).
            .Valid("a-scheduled-prompt", new Activity { Kind = TurnKind.Scheduled, UserMessage = "[Scheduled prompt #4] Check CI and report.", UserMessageFrom = UserMessageFrom.Schedule, UserMessageLabel = "4", TurnCount = 3 })
            .Valid("a-prompt-an-agent-sent", new Activity { UserMessage = "Carry on with the next step.", UserMessageFrom = UserMessageFrom.Agent })
            .Reads("an-unknown-sender-reads-as-other-never-the-person", """{"userMessage":"Carry on.","userMessageFrom":"robot"}""")
            .Refused("a-sender-that-is-not-text", """{"userMessage":"Carry on.","userMessageFrom":4}""");
        f.Record<Subagent>(Host)
            .Valid("working", Delegate)
            .Valid("ended", Nested)
            .Valid("in-full-from-session-get", Delegate with { Status = SubagentStatus.Idle, Outcome = SubagentOutcome.Done, EndedAt = T1, CurrentTool = null, Shells = 0, Response = "Two failures.", ResponseTruncated = true, Reasoning = "Summing up", History = [Finished] })
            .Reads("unknown-kind-status-and-outcome", """{"id":"agent-9","kind":"swarm","status":"sleeping","outcome":"exploded","shells":0}""");
        f.Record<AgentFailure>(Host)
            .Valid("captured-empty-response", new(AgentFailureCause.EmptyResponse))
            .Valid("authentication-is-critical", new(AgentFailureCause.Auth))
            .Reads("unknown-cause-cannot-claim-transient", """{"cause":"future","disposition":"transient"}""");
        f.Record<AutoRecovery>(Host)
            .Valid("scheduled", new AutoRecovery { State = AutoRecoveryState.Scheduled, Attempt = 1, NextAt = T1, LastAt = T0 })
            .Valid("stopped", new AutoRecovery { State = AutoRecoveryState.Stopped, Attempt = 3, StopCause = AgentFailureCause.Exhausted })
            .Reads("unknown-state-and-stop-cause", """{"state":"future","attempt":1,"stopCause":"future"}""");
        f.Record<Attention>(Host)
            .Valid("sign-in-needed", SignInNeeded)
            .Valid("an-error-with-a-retry", new Attention { Kind = AttentionKind.Error, Since = T0, Agent = AgentKind.Claude, Message = "Claude Code hit a rate limit (429).", ErrorClass = ErrorClass.Rate, RetryAt = T1 })
            .Valid("not-responding", new Attention { Kind = AttentionKind.NotResponding, Since = T0, Agent = AgentKind.Codex, LastEventAt = T0 })
            // Signed in, and still signInNeeded until the model is seen answering (#800 ruling).
            .Valid("signed-in-waiting-for-the-model", new Attention { Kind = AttentionKind.SignInNeeded, Since = T0, Agent = AgentKind.Copilot, Provider = "github", SignIn = SignInWhere.Phone, Recovery = RecoveryState.Pending })
            .Reads("unknown-values-and-fields-from-a-newer-host", """{"kind":"paused","since":"2026-10-28T04:22:43.182Z","errorClass":"cosmic","signIn":"watch","recovery":"teleporting","somethingNew":{"a":1}}""");
        // #972 slice 2: who can sign an agent in on a machine (signin.devices), read-only. Never an
        // id, key, generation or presence.
        f.Record<SignInDevice>(Host)
            .Valid("this-device", new SignInDevice("iPhone", "phone", "iOS", true))
            .Valid("another-device", new SignInDevice("Work laptop", "app", "Windows"));
        f.Record<SignInDevices>(Host)
            .Valid("listed", new SignInDevices(SignInDeviceStates.Ready, [new("iPhone", "phone", "iOS", true), new("Work laptop", "app", "Windows")]))
            .Valid("no-roster-yet", new SignInDevices(SignInDeviceStates.None, []))
            .Valid("unreadable", new SignInDevices(SignInDeviceStates.Unreadable, []));
        var transcriptObservation = new TranscriptObservation(T1, "file-size", MachineId);
        f.Record<TranscriptObservation>(Host).Valid("file-metadata", transcriptObservation);
        f.Record<ContextWindowUse>("local")
            .Valid("measured-partial", new ContextWindowUse(long.MaxValue, 1, 25.5, "partial"))
            .Valid("unknown-coverage", new ContextWindowUse(0, 0, 0, "unknown"));
        f.Record<Session>(Host)
            .Valid("full", FullSession with { DisplayTitle = "Shared title" })
            .Valid("minimal", MinimalSession)
            .Reads("invalid-display-title", Broken(MinimalSession, j => j["displayTitle"] = "bad\u200btitle"))
            .Valid("draft-blocked-queue", MinimalSession with { QueueDeferral = draftDeferral })
            .Valid("mail-stuck", MinimalSession with { MailboxStuck = stuck })
            .Valid("compaction-cap", MinimalSession with { CompactionCap = capped })
            .Valid("host-roster-with-unknown-outcomes", MinimalSession with { Machine = MachineId, Owner = new(), Pr = new(), Finished = new(), StartedAt = null })
            .Valid("transcript-file-size", MinimalSession with { TranscriptBytes = 52_428_801, TranscriptObservation = transcriptObservation })
            .Valid("transcript-unavailable", MinimalSession with { TranscriptBytesUnavailable = "not-found", TranscriptObservation = transcriptObservation })
            .Valid("waiting-on-a-delegate", MinimalSession with { Agent = AgentKind.Copilot, Status = SessionStatus.Waiting, Question = Plain with { Agent = "agent-1", AnswerAtMachine = true }, Subagents = [Delegate with { Status = SubagentStatus.Waiting }], WaitingOn = "agent-1" })
            .Valid("ending", MinimalSession with { Agent = AgentKind.Codex, Status = SessionStatus.Ending })
            // Idle, as its turn ended, with why beside it (#800): an older client reads only that.
            .Valid("signed-out", MinimalSession with { Agent = AgentKind.Copilot, Attention = SignInNeeded })
            .Reads("unknown-values-and-fields-from-a-newer-host", """{"id":"x","agent":"gemini","status":"thinking","driver":"robot","statusSince":"2026-10-28T04:22:43.182Z","updatedAt":"2026-10-28T04:22:43.182Z","activity":{"mood":"good"},"somethingNew":{"a":1}}""")
            // A field that cannot be read is absent, and a required one its default, as the reads say.
            .Reads("a-title-that-is-not-text-and-no-status", Broken(MinimalSession with { Title = "Fix the build" }, j => { j["title"] = 5; j.Remove("status"); }))
            // A question that cannot be read is dropped; its session is kept.
            .Reads("a-question-whose-message-is-not-text", Broken(MinimalSession with { Status = SessionStatus.Waiting, Question = Plain }, j => j["question"]!["message"] = 7))
            // Entries of a list that cannot be read are left out, and the list kept.
            .Reads("delegates-that-cannot-be-read", Broken(MinimalSession with { Subagents = [Delegate] }, j => { j["subagents"]!.AsArray().Add(null); j["subagents"]!.AsArray().Add(new System.Text.Json.Nodes.JsonObject { ["kind"] = "background", ["status"] = "working" }); }))
            // Who wrote the text, unreadable: the activity is not shown, rather than a delegate's
            // words shown as the main agent's.
            .Reads("a-source-that-cannot-be-read", Broken(MinimalSession with { Activity = new Activity { Response = "Bisecting.", Source = new ActivitySource { Response = "agent-1" } } }, j => j["activity"]!["source"]!["response"] = 7))
            .Refused("an-id-that-is-not-text", Broken(MinimalSession, j => j["id"] = 7));
        f.Record<DiscoveryHeld>(Host)
            .Valid("one-agent", Held)
            .Valid("every-agent", new DiscoveryHeld("the process list could not be read", [AgentKind.Copilot, AgentKind.Claude, AgentKind.Codex]));
        f.Record<SessionList>(Host)
            .Valid("a-page-with-more", new SessionList([FullSession.WithoutHistory(), MinimalSession], 118, Next: "c2Vzc2lvbnM6Mg", DiscoveryHeld: Held))
            .Valid("the-last-page", new SessionList([MinimalSession], 118))
            .Valid("no-sessions", new SessionList([], 7));
        f.Record<DiscoveryChanged>(Host)
            .Valid("held", new DiscoveryChanged(Held))
            .Valid("released", new DiscoveryChanged());
        // What a reboot or a crash took (#780; v1-sessions.md, What went).
        f.Record<RestoreSession>(Host)
            .Valid("mid-turn", RestoredMidTurn)
            .Valid("a-question-lost", RestoredAsking);
        f.Record<RestoreNotice>(Host)
            .Valid("after-a-reboot", new RestoreNotice { At = T1, Cause = RestoreCause.Reboot, Since = T0, Why = RestoreWhy.Pending, Offered = [RestoredMidTurn, RestoredAsking] })
            .Valid("still-judging-on-a-read-only-machine", new RestoreNotice { At = T1, Cause = RestoreCause.Crash, Waiting = 2, Why = RestoreWhy.ReadOnly, Offered = [RestoredAsking], OfferedMore = 3 });
        f.Record<SessionRestored>(Host)
            .Valid("after-a-crash", new SessionRestored { At = T1, Cause = RestoreCause.Crash })
            .Valid("mid-turn-with-a-question-lost", new SessionRestored { At = T1, Cause = RestoreCause.Reboot, MidTurn = true, QuestionLost = true });
        // restore.run (#948; restore-run.md).
        var runStarted = new RestoreRunSession { Id = RestoredMidTurn.Id, Outcome = LaunchOutcome.Started };
        var runRefused = new RestoreRunSession { Id = RestoredAsking.Id, Outcome = LaunchOutcome.Refused, Reason = "no longer offered" };
        f.Record<RestoreRunRequest>(Client)
            .Valid("two-sessions-with-progress", new RestoreRunRequest { Request = Request, Offer = T1, Sessions = [RestoredMidTurn.Id, RestoredAsking.Id], Progress = true })
            .Valid("one-session", new RestoreRunRequest { Request = Request, Offer = T1, Sessions = [RestoredMidTurn.Id] });
        f.Record<RestoreRunSession>(Host)
            .Valid("started", runStarted)
            .Valid("refused-no-longer-offered", runRefused)
            .Reads("an-unknown-outcome-reads-as-unconfirmed", $$"""{"id":"{{SessionId}}","outcome":"queued"}""");
        f.Record<RestoreRunResult>(Host)
            .Valid("restored", new RestoreRunResult { Outcome = RestoreRunOutcome.Restored, Sessions = [runStarted] })
            .Valid("partial", new RestoreRunResult { Outcome = RestoreRunOutcome.Partial, Sessions = [runStarted, runRefused] })
            .Valid("busy-nothing-tried", new RestoreRunResult { Outcome = RestoreRunOutcome.Busy, Reason = "another restore is under way" })
            .Reads("an-unknown-outcome-reads-as-partial", """{"outcome":"later"}""")
            .Refused("a-session-entry-without-an-id", $$"""{"outcome":"partial","sessions":[{"id":"{{SessionId}}","outcome":"started"},{"outcome":"started"}]}""")
            .Refused("a-session-entry-that-is-not-an-object", $$"""{"outcome":"partial","sessions":[{"id":"{{SessionId}}","outcome":"started"},7]}""");
        f.Record<RestoreRunProgress>(Host)
            .Valid("first-of-two", new RestoreRunProgress { Session = RestoredMidTurn.Id, Outcome = LaunchOutcome.Started, Done = 1, Of = 2 })
            .Valid("a-session-refused", new RestoreRunProgress { Session = RestoredAsking.Id, Outcome = LaunchOutcome.Refused, Done = 2, Of = 2 });
        f.Record<ListRequest>(Client)
            .Valid("first-page", new ListRequest())
            .Valid("next-page", new ListRequest("c2Vzc2lvbnM6Mg"));
        f.Record<SubscribeRequest>(Client)
            .Valid("patches-and-resuming", new SubscribeRequest { Patch = true, Since = Since })
            .Valid("patches-only", new SubscribeRequest { Patch = true })
            .Valid("as-before", new SubscribeRequest());
        f.Record<SubscribeSince>(Client).Valid("a-list-held-at-118", Since);
        f.Record<FocusRequest>(Client)
            .Valid("a-session-open", new FocusRequest { Visible = true, Open = SessionId })
            .Valid("hidden", new FocusRequest { Visible = false });
        f.Record<SubscribeResult>(Host)
            .Valid("three-sessions", new SubscribeResult(118, 3))
            .Valid("resumed-with-one-changed", new SubscribeResult(131, 1, Resumed: true));
        f.Record<SessionsSynced>(Host)
            .Valid("held", new SessionsSynced(118, Held))
            .Valid("plain", new SessionsSynced(118))
            .Valid("resumed", new SessionsSynced(131, Live: [SessionId, MinimalSession.Id]))
            // Ends no snapshot: no session is removed and no hold lifted on a record nobody could read.
            .Refused("not-a-record", "[]")
            // Read with the id left out, a session still running would be dropped.
            .Refused("a-live-id-that-is-not-text", Broken(new SessionsSynced(131, Live: [SessionId]), j => j["live"]!.AsArray().Add(7)));
        f.Record<SessionRemoved>(Host)
            .Valid("gone", new SessionRemoved(SessionId))
            .Valid("gone-to-a-client-of-patches", new SessionRemoved(SessionId, 131));
        Patches(f);

        const string form = "a-form", plain = "a-plain-question", approval = "an-approval", many = "five-text-fields", lone = "a-list-whose-other-cannot-be-sent";
        f.Context(form, new { question = Form }).Context(lone, new { question = Lone }).Context(plain, new { question = Plain }).Context(approval, new { question = Approval }).Context(many, new { question = ManyTexts })
            .Context("a-form-with-constraints", new { question = Limited })
            .Context("a-truncated-question", new { question = Plain with { Truncated = true } })
            .Context("an-approval-answered-at-the-machine", new { question = Approval with { AnswerAtMachine = true } });
        // Each answers its context's question by that question's id, as a host requires before it
        // checks anything (VectorChecks holds every answer vector to it).
        AnswerRequest Answer(string context, Dictionary<string, object?>? fields = null, string? text = null) => new()
        {
            Id = SessionId, Question = f.Context(context)["question"]!["id"]!.GetValue<string>(), Request = Request, Text = text,
            Fields = fields?.ToDictionary(kv => kv.Key, kv => JsonSerializer.SerializeToElement(kv.Value, ProtocolJson.Options)),
        };
        var good = new Dictionary<string, object?> { ["spike"] = "s6", ["parts"] = new[] { "host", "pwa" }, ["confirm"] = true, ["notes"] = "Run it on Linux too", ["count"] = 3 };
        Dictionary<string, object?> With(string name, object? value) => new(good) { [name] = value };
        const string limited = "a-form-with-constraints";
        var Within = new Dictionary<string, object?> { ["runs"] = 4, ["ticket"] = "ABC-12", ["mail"] = "someone@example.com", ["day"] = "2028-02-29", ["above"] = 0.5, ["pair"] = new[] { "host", "pwa" } };
        Dictionary<string, object?> Inside(string name, object? value) => new(Within) { [name] = value };
        f.Record<AnswerRequest>(Client, VectorChecks.Answers)
            .Valid("every-field", Answer(form, good), form)
            .Valid("only-the-required-field", Answer(form, new() { ["spike"] = "s7" }), form)
            .Valid("an-other-answer", Answer(form, With("spike", new { other = "S9: a third relay" })), form)
            .Valid("one-other-among-choices", Answer(form, With("parts", new object[] { "host", new { other = "the docs" } })), form)
            .Valid("a-text-answer", Answer(plain, text: "main"), plain)
            .Valid("a-text-answer-at-its-16-KiB-limit", Answer(plain, text: Repeat('a', Limits.AnswerText)), plain)
            .Valid("an-approval", Answer(approval, new() { ["decision"] = "approve" }), approval)
            .Valid("words-led-by-a-hangul-filler", Answer(plain, text: "\u3164ship it"), plain)
            .Valid("a-joined-emoji", Answer(plain, text: "\U0001F468\u200D\U0001F469\u200D\U0001F467"), plain)
            .Refused("a-truncated-question", Answer("a-truncated-question", text: "main"), "a-truncated-question")
            .Refused("a-question-answered-at-the-machine", Answer("an-approval-answered-at-the-machine", new() { ["decision"] = "approve" }), "an-approval-answered-at-the-machine")
            .Refused("over-16-KiB-in-all", Answer(many, Enumerable.Range(1, 5).ToDictionary(i => $"t{i}", _ => (object?)Repeat('a', 4000))), many)
            .Refused("fields-for-a-text-question", Answer(plain, new() { ["x"] = "y" }), plain)
            .Refused("an-empty-text-answer", Answer(plain, text: " \t "), plain)
            .Refused("only-a-byte-order-mark", Answer(plain, text: "\uFEFF"), plain)
            .Refused("only-a-hangul-filler", Answer(plain, text: "\u3164"), plain)
            .Refused("only-a-variation-selector-and-a-combining-mark", Answer(plain, text: "\uFE0F\u0301"), plain)
            .Refused("only-a-blank-braille-pattern", Answer(plain, text: "\u2800"), plain)
            .Refused("only-default-ignorables", Answer(plain, text: "\u034F\u2065\U000E0000\U000E0100"), plain)
            .Refused("only-an-unassigned-code-point", Answer(plain, text: "\u0378"), plain)
            .Refused("an-other-answer-of-only-a-hangul-filler", Answer(form, With("spike", new { other = "\u3164" })), form)
            .Refused("no-answer-at-all", Answer(plain), plain)
            .Refused("a-text-answer-over-16-KiB", Answer(plain, text: Repeat('a', Limits.AnswerText + 1)), plain)
            .Refused("text-for-a-form", Answer(form, good, "main"), form)
            .Refused("a-field-the-question-lacks", Answer(form, With("colour", "red")), form)
            .Refused("a-required-field-left-out", Answer(form, new() { ["parts"] = new[] { "host" } }), form)
            .Refused("a-required-field-sent-as-null", Answer(form, With("spike", null)), form)
            .Refused("not-one-of-the-choices", Answer(form, With("spike", "s8")), form)
            .Refused("an-other-answer-where-none-is-allowed", Answer(approval, new() { ["decision"] = new { other = "maybe" } }), approval)
            .Valid("an-option-of-a-list-whose-other-cannot-be-sent", Answer(lone, new() { ["pick"] = "pg" }), lone)
            .Refused("an-other-answer-the-machine-cannot-send-yet", Answer(lone, new() { ["pick"] = new { other = "DuckDB" } }), lone)
            .Refused("an-empty-other-answer", Answer(form, With("spike", new { other = " " })), form)
            .Refused("more-beside-other", Answer(form, With("spike", new { other = "s9", label = "x" })), form)
            .Refused("an-other-answer-over-16-KiB", Answer(form, With("spike", new { other = Repeat('a', Limits.AnswerText + 1) })), form)
            .Refused("two-other-answers", Answer(form, With("parts", new object[] { new { other = "a" }, new { other = "b" } })), form)
            .Refused("a-multi-answer-that-is-not-a-list", Answer(form, With("parts", "host")), form)
            .Refused("a-choice-that-is-a-number", Answer(form, With("spike", 6)), form)
            .Refused("a-boolean-as-text", Answer(form, With("confirm", "yes")), form)
            .Refused("a-number-as-text", Answer(form, With("count", "3")), form)
            .Refused("text-as-a-number", Answer(form, With("notes", 3)), form)
            .Refused("a-text-field-over-16-KiB", Answer(form, With("notes", Repeat('a', Limits.AnswerText + 1))), form)
            .Refused("no-fields-for-a-form-without-required-ones", Answer(approval, new()), approval)
            // #766: a field's schema constraints, checked exactly.
            .Valid("inside-every-constraint", Answer(limited, Within), limited)
            .Refused("a-number-below-its-minimum", Answer(limited, Inside("runs", 0)), limited)
            .Refused("a-number-above-its-maximum", Answer(limited, Inside("runs", 12)), limited)
            .Refused("a-number-that-is-not-whole", Answer(limited, Inside("runs", 4.5)), limited)
            .Refused("a-number-off-its-step", Answer(limited, Inside("runs", 7)), limited)
            .Refused("a-number-at-its-exclusive-bound", Answer(limited, Inside("above", 0)), limited)
            .Refused("text-shorter-than-its-minimum", Answer(limited, Inside("ticket", "AB-1")), limited)
            .Refused("whitespace-that-is-not-an-email-address", Answer(limited, Inside("mail", "   ")), limited)
            .Refused("a-required-text-field-of-only-spaces", Answer(limited, Inside("ticket", "   ")), limited)
            .Refused("a-required-text-field-of-only-control-characters", Answer(limited, Inside("ticket", "\u0085\u001b ")), limited)
            .Refused("a-required-text-field-left-empty", Answer(limited, Inside("ticket", "")), limited)
            .Refused("text-longer-than-its-maximum-in-utf16-units", Answer(limited, Inside("ticket", "ABCDEFGHI-1\U0001F600")), limited)
            .Refused("text-off-its-pattern", Answer(limited, Inside("ticket", "ABC-12x")), limited)
            .Refused("text-that-is-not-an-email-address", Answer(limited, Inside("mail", "someone@example")), limited)
            .Refused("text-that-is-not-a-date", Answer(limited, Inside("day", "2026-02-30")), limited)
            .Refused("too-few-ticked", Answer(limited, Inside("pair", new[] { "host" })), limited)
            .Refused("too-many-ticked", Answer(limited, Inside("pair", new[] { "host", "relay", "pwa" })), limited);
        f.Record<AnswerResult>(Host)
            .Valid("delivered", new AnswerResult(AnswerOutcome.Delivered))
            .Valid("refused", new AnswerResult(AnswerOutcome.Refused, "\"Spike\" needs an answer"))
            .Valid("refused-for-other-the-machine-cannot-send-yet", new AnswerResult(AnswerOutcome.Refused, AnswerReasons.Text(AnswerReasons.OtherNotSendable)) { Code = AnswerReasons.OtherNotSendable })
            .Valid("stale", new AnswerResult(AnswerOutcome.Stale, "the question is no longer pending"))
            .Valid("stale-after-the-host-reset-a-part-answered-form", new AnswerResult(AnswerOutcome.Stale, "this question is out of date: the answer was left part answered at the machine, so the host cancelled the form there, and the session did not ask it again") { Code = AnswerReasons.FormReset })
            .Valid("typed-but-not-recorded", new AnswerResult(AnswerOutcome.Unconfirmed, "the answer was typed into the prompt, but the session did not record an answer within 15 seconds, so it may not have been submitted; check at the machine", AnswerStage.Typed))
            .Valid("recorded-differently", new AnswerResult(AnswerOutcome.Unconfirmed, "the session recorded a different answer for \"spike\"; check at the machine", AnswerStage.Recorded))
            .Reads("an-unknown-outcome-reads-as-unconfirmed", """{"outcome":"future","reason":"later"}""")
            .Reads("an-unknown-stage-reads-as-typed", """{"outcome":"unconfirmed","reason":"later","stage":"acknowledged"}""");
        f.Record<QuestionRequest>(Client)
            .Valid("the-whole-of-a-cut-question", new QuestionRequest { Id = SessionId, Question = Form.Id });
        f.Record<QuestionResult>(Host)
            .Valid("not-asking", new QuestionResult { Outcome = QuestionProtocol.NotAsking })
            .Valid("cut-at-the-machine", new QuestionResult { Outcome = QuestionProtocol.Cut })
            .Valid("too-large", new QuestionResult { Outcome = QuestionProtocol.TooLarge, Bytes = QuestionProtocol.MaxBytes + 1, MaxBytes = QuestionProtocol.MaxBytes })
            .Valid("the-whole-question", new QuestionResult { Question = Form, Digest = QuestionProtocol.Digest(Form) });

        ReplyRequest Reply(string? text, params string[] attachments) => new()
        {
            Id = SessionId, Request = Request, Text = text,
            Attachments = attachments.Length == 0 ? null : [.. attachments.Select(a => new AttachmentRef { Id = a })],
        };
        var eleven = Enumerable.Range(0, 11).Select(i => $"00000000-0000-4000-8000-{i:000000000000}").ToArray();
        f.Record<ReplyRequest>(Client, VectorChecks.Replies)
            .Valid("text", Reply("Run the tests again, on Linux this time"))
            .Valid("attachments-and-no-words", Reply(null, FileA, FileB))
            .Valid("text-at-its-16-KiB-limit", Reply(Repeat('a', Limits.ReplyText)))
            .Valid("ten-attachments", Reply("see these", [.. eleven.Take(10)]))
            .Valid("a-slash-after-the-first-word", Reply("use the /tmp folder"))
            .Valid("a-no-break-space-then-words", Reply("\u00A0hello"))
            .Valid("a-joined-emoji-then-a-slash", Reply("\U0001F468\u200D\U0001F469\u200D\U0001F467 /tmp is full"))
            .Refused("empty", Reply(""))
            .Refused("only-spaces-and-controls", Reply(" \t\r\n\u0007 "))
            .Refused("over-16-KiB", Reply(Repeat('a', Limits.ReplyText + 1)))
            .Refused("a-slash-command", Reply("/clear"))
            .Refused("a-shell-command-after-spaces", Reply(" \t!rm -rf build"))
            .Refused("a-slash-command-after-a-no-break-space", Reply("\u00A0/clear"))
            .Refused("a-slash-command-after-a-zero-width-space", Reply("\u200B/clear"))
            .Refused("a-lone-slash-after-a-hangul-filler", Reply("\u3164/"))
            .Refused("a-shell-command-after-a-tag-character", Reply("\U000E0001!dir"))
            .Refused("only-invisible-characters", Reply("\u3164\u200B\uFE0F\u2800"))
            .Refused("a-slash-command-after-a-combining-grapheme-joiner", Reply("\u034F/clear"))
            .Refused("a-shell-command-after-an-invisible-operator", Reply("\u2065!dir"))
            .Refused("a-slash-command-after-a-language-tag", Reply("\U000E0000/clear"))
            .Refused("a-slash-command-after-a-variation-selector-supplement", Reply("\U000E0100/clear"))
            .Refused("a-slash-command-after-a-blank-braille-pattern", Reply("\u2800/clear"))
            .Refused("a-slash-command-after-a-combining-mark", Reply("\u0301/clear"))
            .Refused("a-shell-command-after-an-unassigned-code-point", Reply("\u0378!dir"))
            .Refused("eleven-attachments", Reply("see these", eleven))
            .Refused("an-attachment-that-is-not-a-uuid", Reply("see this", "photo.png"))
            .Refused("the-same-attachment-twice", Reply("see this", FileA, FileA.ToUpperInvariant()))
            .Refused("a-null-attachment", $$"""{"id":"{{SessionId}}","request":"{{Request}}","text":"x","attachments":[null]}""");
        var binding = new ReplyAttachmentBinding
        {
            Id = FileA, Ref = @"@C:\bridge\attachments\0123456789abcdef0123456789abcdef-shot.png",
        };
        f.Record<ReplyAttachmentBinding>(Host).Valid("a-staged-reference", binding);
        // A guarded clear's escrow (#804): the whole draft escaped as the host shows it, spaces kept.
        var hidden = ShownText.RevealMarked("rerun the build\u202E gol", rightToLeft: true);
        f.Record<ClearedComposer>(Host)
            .Valid("a-plain-draft", new ClearedComposer("  rerun the tests ", []))
            .Valid("an-escaped-draft", new ClearedComposer(hidden.Shown, [.. hidden.Marks.Select(m => (IReadOnlyList<int>)[m.Start, m.Length])]));
        // What a refused reply shows of a full Copilot box (#804): escaped, capped, digest of the whole text; never clearable yet.
        var shownBox = ComposerInput.From("rerun the build‮ gol");
        f.Record<ComposerInput>(Host)
            .Valid("a-plain-box", ComposerInput.From("rerun the tests"))
            .Valid("an-escaped-box", shownBox);
        f.Record<ReplyResult>(Host)
            .Valid("delivered", new ReplyResult(AnswerOutcome.Delivered))
            .Valid("queued-without-claiming-delivery", new ReplyResult(AnswerOutcome.Queued))
            .Valid("delivered-with-bindings", new ReplyResult(AnswerOutcome.Delivered) { Attachments = [binding] })
            .Valid("refused-without-bindings", new ReplyResult(AnswerOutcome.Refused, "the session is asking a question"))
            .Valid("refused-with-the-box", new ReplyResult(AnswerOutcome.Refused, "something is already typed") { Input = shownBox })
            .Valid("busy", new ReplyResult(AnswerOutcome.Busy, "an answer to this session is being typed"))
            .Reads("unreadable-bindings-are-absent", """{"outcome":"delivered","attachments":"wrong"}""")
            .Reads("an-unknown-outcome-reads-as-unconfirmed", """{"outcome":"typed"}""");
        // session.reply and session.answer with progress: true (sessions.progress).
        f.Record<DeliveryProgress>(Host)
            .Valid("received", new DeliveryProgress(DeliveryProgress.Received))
            .Valid("typed-into-a-working-session", new DeliveryProgress(DeliveryProgress.Typed, true))
            .Valid("typed-into-an-idle-session", new DeliveryProgress(DeliveryProgress.Typed, false));
        f.Record<DeliveryTimings>(Host)
            .Valid("delivered", new DeliveryTimings { Typed = 352, Recorded = 1190, Confirmed = 1361 })
            .Valid("typed-and-not-recorded", new DeliveryTimings { Typed = 352 });

        f.Record<StopRequest>(Client, VectorChecks.Stops)
            .Valid("first-press", new StopRequest { Id = SessionId, Request = Request })
            .Valid("second-press", new StopRequest { Id = SessionId, Request = Request, Confirm = "q2vU3dJ7n0x-AbC_9zYw1A" })
            .Valid("a-token-at-64-characters", new StopRequest { Id = SessionId, Request = Request, Confirm = Repeat('A', Stops.MaxConfirmLength) })
            .Refused("an-empty-session-id", new StopRequest { Id = "", Request = Request })
            .Refused("a-session-id-over-256-bytes", new StopRequest { Id = Repeat('a', 257), Request = Request })
            .Refused("an-empty-token", new StopRequest { Id = SessionId, Request = Request, Confirm = "" })
            .Refused("a-token-over-64-characters", new StopRequest { Id = SessionId, Request = Request, Confirm = Repeat('A', Stops.MaxConfirmLength + 1) })
            .Refused("a-token-with-other-characters", new StopRequest { Id = SessionId, Request = Request, Confirm = "q2vU3dJ7+n0x/AbC=" });
        f.Record<StopResult>(Host)
            .Valid("ended", new StopResult(StopOutcome.Ended))
            .Valid("ended-by-force", new StopResult(StopOutcome.Ended) { Forced = true })
            .Valid("confirm", new StopResult(StopOutcome.Confirm, "this session is still working; the confirmation lapses in 10 s") { Confirm = "q2vU3dJ7n0x-AbC_9zYw1A", ConfirmSeconds = 10 })
            .Valid("refused", new StopResult(StopOutcome.Refused, "the session is elevated"))
            .Reads("an-unknown-outcome-reads-as-failed", """{"outcome":"paused","reason":"later"}""");
        f.Record<PausedList>(Host)
            .Valid("one", new PausedList([new PausedSession { Id = SessionId, Agent = AgentKind.Copilot, Title = "Fix the build", Cwd = "C:\\src\\app", PausedAt = T0 }]))
            .Valid("none", new PausedList([]));
        f.Record<PausedSession>(Host)
            .Valid("minimal", new PausedSession { Id = SessionId, Agent = AgentKind.Claude, PausedAt = T0 });
        f.Record<ShowWindowRequest>(Client)
            .Valid("a-session", new ShowWindowRequest(SessionId))
            .Refused("not-an-object", "[]");
        f.Record<ShowWindowResult>(Host)
            .Valid("shown", new ShowWindowResult(ShowWindowOutcome.Shown))
            .Valid("refused", new ShowWindowResult(ShowWindowOutcome.Refused, "the session has no current console process"))
            .Valid("failed", new ShowWindowResult(ShowWindowOutcome.Failed, "the console window helper failed or stopped responding"))
            .Reads("an-unknown-outcome-reads-as-failed", """{"outcome":"future","reason":"later"}""")
            .Refused("not-an-object", "[]");
        f.Record<ClearInputRequest>(Client)
            .Valid("a-session", new ClearInputRequest(SessionId))
            .Valid("confirmed", new ClearInputRequest(SessionId, "3f2a9c41d07b5e18"))
            .Refused("not-an-object", "[]");
        f.Record<ClearInputResult>(Host)
            .Valid("cleared", new ClearInputResult(ClearInputOutcome.Cleared, Chars: 94))
            .Valid("empty", new ClearInputResult(ClearInputOutcome.Empty))
            .Valid("confirm", new ClearInputResult(ClearInputOutcome.Confirm, Confirm: "3f2a9c41d07b5e18", Chars: 27))
            .Valid("refused", new ClearInputResult(ClearInputOutcome.Refused, "the session is busy or asking; nothing was typed"))
            .Valid("failed", new ClearInputResult(ClearInputOutcome.Failed, "the input box did not read empty afterward"))
            .Reads("an-unknown-outcome-reads-as-failed", """{"outcome":"future","reason":"later"}""")
            .Refused("not-an-object", "[]");
        f.Record<ToHeadlessRequest>(Client)
            .Valid("a-session", new ToHeadlessRequest(SessionId))
            .Refused("not-an-object", "[]");
        f.Record<ToHeadlessResult>(Host)
            .Valid("converted", new ToHeadlessResult(ToHeadlessOutcome.Converted))
            .Valid("refused", new ToHeadlessResult(ToHeadlessOutcome.Refused, "in-turn"))
            .Reads("an-unknown-outcome-reads-as-refused", """{"outcome":"future","reason":"later"}""")
            .Refused("not-an-object", "[]");
    }

    // ---- attachments ----

    // A file of size zero bytes, with its real SHA-256 where it can go in the channel, so a client
    // can prepare that very file and must send this very start.
    static AttachmentStart Start(long size = 1024, string? type = "image/png") => new()
    {
        Attachment = FileA, Name = "screenshot.png", Type = type, Size = size,
        Sha256 = size is > 0 and <= AttachmentLimits.Bytes ? Attachments.Base64Url(SHA256.HashData(new byte[size])) : Sha,
    };

    static void AttachmentRecords(VectorFileBuilder f)
    {
        var blob = new BlobRef { Id = "b-2026.10.28_7f3a", Key = BlobKey };
        const string direct = "a-direct-channel";
        f.Context(direct, new { inChannel = AttachmentLimits.DirectBytes });
        f.Record<AttachmentStart>(Client, VectorChecks.AttachmentStart)
            .Valid("in-the-channel", Start())
            .Valid("no-type", Start(type: null))
            .Valid("at-the-channels-256-KiB-limit", Start(AttachmentLimits.Bytes))
            .Valid("through-the-blob-store", Start(10L * 1024 * 1024) with { Blob = blob })
            .Valid("at-the-blob-stores-100-MiB-limit", Start(AttachmentLimits.BlobBytes) with { Blob = blob })
            .Valid("a-large-file-on-a-direct-channel", Start(AttachmentLimits.DirectBytes), direct)
            .Valid("a-name-at-255-bytes", Start() with { Name = Repeat('n', AttachmentLimits.Name) })
            .Refused("an-attachment-that-is-not-a-uuid", Start() with { Attachment = "screenshot" })
            .Refused("a-blank-name", Start() with { Name = " " })
            .Refused("a-name-over-255-bytes", Start() with { Name = Repeat('n', AttachmentLimits.Name + 1) })
            .Refused("a-type-over-127-bytes", Start(type: Repeat('t', AttachmentLimits.Type + 1)))
            .Refused("empty", Start(0))
            .Refused("over-256-KiB-in-the-channel", Start(AttachmentLimits.Bytes + 1))
            .Refused("over-100-MiB-on-a-direct-channel", Start(AttachmentLimits.DirectBytes + 1), direct)
            .Refused("over-100-MiB-through-the-blob-store", Start(AttachmentLimits.BlobBytes + 1) with { Blob = blob })
            .Refused("a-blob-id-with-a-slash", Start(1024) with { Blob = blob with { Id = "../other" } })
            .Refused("a-blob-id-over-512-characters", Start(1024) with { Blob = blob with { Id = Repeat('b', AttachmentLimits.BlobId + 1) } })
            .Refused("a-blob-key-that-is-not-32-bytes", Start(1024) with { Blob = blob with { Key = BlobKey[..42] } })
            .Refused("a-sha256-with-padding", Start() with { Sha256 = Sha + "=" });
        var data = Convert.ToBase64String("hello"u8);
        // The file each chunk comes from: a full chunk is the first of a longer file, so a client
        // that would send more than the host takes in one sends more than the vector.
        const string whole = "the-whole-file-in-one-chunk", longer = "a-file-of-two-full-chunks-and-more";
        f.Context(whole, new { fileSize = 5 }).Context(longer, new { fileSize = 2 * AttachmentLimits.Chunk + 5 });
        f.Record<AttachmentChunk>(Client, VectorChecks.AttachmentChunk)
            .Valid("the-first-chunk", new AttachmentChunk { Attachment = FileA, Offset = 0, Data = data }, whole)
            .Valid("a-full-11-KiB-chunk", new AttachmentChunk { Attachment = FileA, Offset = 0, Data = Convert.ToBase64String(new byte[AttachmentLimits.Chunk]) }, longer)
            .Refused("an-attachment-that-is-not-a-uuid", new AttachmentChunk { Attachment = "x", Offset = 0, Data = data })
            .Refused("a-negative-offset", new AttachmentChunk { Attachment = FileA, Offset = -1, Data = data })
            .Refused("an-offset-past-100-MiB", new AttachmentChunk { Attachment = FileA, Offset = AttachmentLimits.DirectBytes, Data = data })
            .Refused("no-data", new AttachmentChunk { Attachment = FileA, Offset = 0, Data = "" })
            .Refused("data-that-is-not-base64", new AttachmentChunk { Attachment = FileA, Offset = 0, Data = "not base64!" })
            .Refused("over-11-KiB", new AttachmentChunk { Attachment = FileA, Offset = 0, Data = Convert.ToBase64String(new byte[AttachmentLimits.Chunk + 1]) });
        f.Record<AttachmentDiscard>(Client).Valid("one", new AttachmentDiscard { Attachment = FileA });
        f.Record<AttachmentState>(Host)
            .Valid("part-way", new AttachmentState(11264, false))
            .Valid("complete", new AttachmentState(20480, true));
        f.Record<AttachmentDiscarded>(Host)
            .Valid("discarded", new AttachmentDiscarded(true))
            .Valid("nothing-to-discard", new AttachmentDiscarded(false));
        f.Record<AttachmentRef>(Client).Valid("one", new AttachmentRef { Id = FileA });
        // Host-only: what a signed agent message says a file is; never sent on the wire itself.
        f.Record<AttachmentFacts>(Host).Valid("one", new AttachmentFacts("screenshot.png", 1024, Sha));
        f.Record<BlobRef>(Client).Valid("one", blob);
    }

    // ---- notifications ----

    static void Push(VectorFileBuilder f)
    {
        // A real P-256 point (the signed-command vectors' signer) and a 16-byte secret, as the host
        // checks them (PushNotifier.Problem; PushVectorTests in AgentBridge.Host.Tests).
        var keys = new PushKeys("BKzKtn9kLPn5w1wkF1-3gOdtAPCieCpa8m26esY0ZHt_c9CCDcF-wjeuJwqZOyt0ANZiKE0bkhyDwbg5E2FjE48", Attachments.Base64Url([.. Enumerable.Range(16, 16).Select(i => (byte)i)]));
        f.Record<PushSubscribeRequest>(Client)
            .Valid("full", new PushSubscribeRequest { Endpoint = "https://web.push.apple.com/QGx0c0", Keys = keys, App = "https://danswett.github.io/agent-bridge/", Device = "iPhone · Agent Bridge" })
            .Valid("no-device-name", new PushSubscribeRequest { Endpoint = "https://fcm.googleapis.com/fcm/send/abc", Keys = keys, App = "https://danswett.github.io/agent-bridge/" })
            .Valid("with-notify-filters", new PushSubscribeRequest { Endpoint = "https://web.push.apple.com/QGx0c0", Keys = keys, App = "https://danswett.github.io/agent-bridge/", Notify = new PushNotify { PinnedSessions = [SessionId] } })
            .Valid("notify-every-turn-no-questions", new PushSubscribeRequest { Endpoint = "https://web.push.apple.com/QGx0c0", Keys = keys, App = "https://danswett.github.io/agent-bridge/", Notify = new PushNotify { Questions = false, All = true } });
        f.Record<PushKeys>(Client).Valid("keys", keys);
        f.Record<PushNotify>(Client)
            .Valid("defaults", new PushNotify())
            .Valid("pinned-set", new PushNotify { PinnedSessions = [SessionId] })
            .Reads("only-the-flags-sent", """{"all":true}""");
        f.Record<PushSubscribeResult>(Host).Valid("subscribed", new PushSubscribeResult(true, 2));
        f.Record<PushUnsubscribeRequest>(Client)
            .Valid("this-device", new PushUnsubscribeRequest())
            .Valid("an-endpoint", new PushUnsubscribeRequest("https://web.push.apple.com/QGx0c0"));
        f.Record<PushUnsubscribeResult>(Host).Valid("removed", new PushUnsubscribeResult(true));
        var device = new PushDevice("3f2a", "iPhone · Agent Bridge", "web.push.apple.com", T0, true);
        f.Record<PushDevice>(Host).Valid("this-one", device);
        f.Record<PushListResult>(Host)
            .Valid("two", new PushListResult([device, device with { Device = "9c1d", Name = "Windows · Agent Bridge", Service = "wns2-par02p.notify.windows.com", Current = false }]))
            .Valid("none", new PushListResult([]));
        var data = new PushNoticeData { Kind = NoticeKind.Question, Machine = MachineId, Session = SessionId, Question = "call_q1", At = T0 };
        f.Record<PushNoticeData>(Host)
            .Valid("question", data)
            .Valid("finished", data with { Kind = NoticeKind.Finished, Question = null })
            .Valid("sign-in", SignInData)
            .Valid("a-reminder", data with { Reminder = true })
            .Valid("group", GroupData)
            .Valid("failures", FailuresData)
            .Reads("an-unknown-kind-reads-as-a-question", $$"""{"v":1,"kind":"celebrate","machine":"{{MachineId}}","session":"{{SessionId}}","at":"2026-10-28T04:22:43.182Z"}""");
        var notification = new PushNotification
        {
            Title = "node-a · Protocol vectors", Body = "Which spike next, and why?", Tag = PushNotice.Tag(MachineId, SessionId), Data = data,
            Navigate = PushNotice.Navigate("https://danswett.github.io/agent-bridge/", MachineId, SessionId, "call_q1"),
        };
        f.Record<PushNotification>(Host)
            .Valid("question", notification)
            .Valid("resolved", notification with { Silent = true, Body = "Answered", Data = data with { Kind = NoticeKind.Resolved } })
            .Valid("sign-in", new PushNotification
            {
                Title = "Copilot on node-a needs sign-in", Body = "3 sessions affected", Tag = PushNotice.Tag(MachineId, PushNotice.SignInKey(AgentKind.Copilot, null)), Data = SignInData,
                Navigate = PushNotice.SignInNavigate("https://danswett.github.io/agent-bridge/", MachineId, AgentKind.Copilot),
            })
            .Valid("group", new PushNotification
            {
                Title = "Needs you", Body = "node-a · 3 sessions waiting on you", Tag = PushNotice.Tag(MachineId, "~needsyou"), Data = GroupData,
                Navigate = PushNotice.NavigateNeedsYou("https://danswett.github.io/agent-bridge/", MachineId),
            })
            .Valid("failures", new PushNotification
            {
                Title = "Messages not delivered", Body = "node-a · 3 messages not delivered", Tag = PushNotice.Tag(MachineId, PushNotice.FailuresKey), Data = FailuresData,
                Navigate = PushNotice.NavigateMachine("https://danswett.github.io/agent-bridge/", MachineId),
            });
        f.Record<PushMessage>(Host).Valid("question", new PushMessage { Notification = notification });
    }

    static PushNoticeData SignInData => new() { Kind = NoticeKind.SignIn, Machine = MachineId, Agent = AgentKind.Copilot, Sessions = 3, At = T0 };

    // #913 rule 3: three questions of the machine's sessions within 30 s, as one notice.
    static PushNoticeData GroupData => new() { Kind = NoticeKind.Group, Machine = MachineId, Session = "", Sessions = 3, Class = NotificationClass.NeedsYou, At = T0 };

    // A count of messages the machine's delivery lane could not deliver, over one window: no session, id or text.
    static PushNoticeData FailuresData => new() { Kind = NoticeKind.Failures, Machine = MachineId, Session = "", Failures = 3, At = T0 };

    // ---- launching ----

    static readonly SignedCommand Signed = new() { Body = "eyJ2IjoxfQ", By = "BHf3a2", Mac = "_PJ9LEydaL4_cLc4dUQ-wkKfhFj1DfQi-9K7Bl_0fxs" };
    static readonly LaunchTransfer Bring = new() { From = OtherMachine, Session = SessionId, Command = Signed };

    static readonly TrustQuestion Trust = new()
    {
        Id = "trust-1", Agent = "codex", Kind = AgentKind.Codex, Label = "Codex", Workspace = "agent-bridge", Folder = @"C:\src\agent-bridge\pwa", Root = @"C:\src\agent-bridge",
        RootNote = "Trusting applies to the whole repository", Warning = "Do you trust the files in this folder?", AskedAt = T0, Answerable = true,
    };

    static void Launch(VectorFileBuilder f)
    {
        f.Record<FleetLaunchOffer>(HostToHost).Valid("native-launcher-unavailable", new FleetLaunchOffer(1, false, [], []));
        f.Record<FleetLaunchAgent>(HostToHost).Valid("installed-native-agent", new FleetLaunchAgent("copilot", ["gpt-6.1-sol"], [], []));
        f.Record<FleetLaunchWorkspace>(HostToHost).Valid("isolated-label-only", new FleetLaunchWorkspace("repo"));
        LaunchRequest New() => new() { Request = Request, Agent = "copilot", Workspace = "agent-bridge" };
        var assigned = new LaunchAssignment { Project = "slipgates", Repository = "danswett/agent-bridge", WorkItems = [9062], Prs = [9659] };
        f.Record<LaunchAssignment>(Client).Valid("ids-only", assigned).Valid("a-project-and-repository", new LaunchAssignment { Project = "slipgates", Repository = "danswett/agent-bridge" });
        var eleven = Enumerable.Range(0, 11).Select(i => new AttachmentRef { Id = $"00000000-0000-4000-8000-{i:000000000000}" }).ToList();
        f.Record<LaunchRequest>(Client, VectorChecks.Launch)
            .Valid("the-machines-defaults", new LaunchRequest { Request = Request })
            .Valid("every-setting", New() with { Profile = "work", Model = "claude-opus-5.5", Effort = "high", Context = "1m", Permissions = LaunchProtocol.AllowAll, Prompt = "Fix the flaky test", Attachments = [new AttachmentRef { Id = FileA }] })
            .Valid("the-agents-own-defaults", New() with { Model = "", Effort = "", Context = "" })
            .Valid("a-resume", new LaunchRequest { Request = Request, Agent = "claude", Resume = SessionId })
            .Valid("a-transfer", New() with { Transfer = Bring })
            .Valid("a-prompt-at-its-16-KiB-limit", New() with { Prompt = Repeat('a', LaunchProtocol.MaxPrompt) })
            .Valid("a-model-with-brackets-and-colons", New() with { Model = "gpt-5.6[1m]:latest" })
            .Valid("a-claimed-assignment", New() with { Claim = "#9062", DisplayRole = "builder", Assignment = assigned })
            .Refused("an-assignment-without-a-claim", New() with { Assignment = assigned })
            .Refused("an-assignment-with-a-title", New() with { Claim = "#9062", DisplayRole = "builder", Assignment = assigned with { Project = "Fix the roster" } })
            .Refused("an-assignment-over-four-references", New() with { Claim = "#9062", DisplayRole = "builder", Assignment = assigned with { Prs = [1, 2, 3, 4] } })
            .Refused("a-prompt-led-by-a-byte-order-mark", New() with { Prompt = "\uFEFF/clear" })
            .Refused("a-prompt-led-by-a-hangul-filler", New() with { Prompt = "\u3164/clear" })
            .Refused("a-shell-command-led-by-a-variation-selector", New() with { Prompt = "\uFE0F!dir" })
            .Refused("a-prompt-led-by-a-combining-grapheme-joiner", New() with { Prompt = "\u034F/clear" })
            .Refused("a-prompt-led-by-an-invisible-operator", New() with { Prompt = "\u2065!dir" })
            .Refused("a-prompt-led-by-tag-and-variation-selectors", New() with { Prompt = "\U000E0000\U000E0100/clear" })
            .Refused("a-prompt-led-by-a-blank-braille-pattern", New() with { Prompt = "\u2800/clear" })
            .Refused("a-prompt-led-by-a-combining-mark", New() with { Prompt = "\u0301/clear" })
            .Refused("a-prompt-led-by-an-unassigned-code-point", New() with { Prompt = "\u0378!dir" })
            .Refused("an-unknown-agent", New() with { Agent = "gemini" })
            .Refused("a-workspace-over-256-bytes", New() with { Workspace = Repeat('w', LaunchProtocol.MaxName + 1) })
            .Refused("a-profile-with-a-control-character", New() with { Profile = "work\nrm" })
            .Refused("a-model-with-a-space", New() with { Model = "gpt 5" })
            .Refused("a-model-led-by-a-dash", New() with { Model = "-rf" })
            .Refused("a-resume-and-a-workspace", New() with { Resume = SessionId })
            .Refused("an-empty-resume", new LaunchRequest { Request = Request, Resume = "" })
            .Refused("a-transfer-and-a-resume", new LaunchRequest { Request = Request, Resume = SessionId, Transfer = Bring })
            .Refused("a-transfer-without-a-workspace", new LaunchRequest { Request = Request, Transfer = Bring })
            .Refused("a-transfer-from-something-not-a-device-id", New() with { Transfer = Bring with { From = "node-b" } })
            .Refused("a-transfer-of-something-not-a-uuid", New() with { Transfer = Bring with { Session = "latest" } })
            .Refused("a-transfer-without-a-command", New() with { Transfer = Bring with { Command = null } })
            .Refused("a-transfer-with-a-malformed-command", New() with { Transfer = Bring with { Command = Signed with { Mac = "not a mac!" } } })
            .Refused("an-empty-workspace", New() with { Workspace = "" })
            .Refused("unknown-permissions", New() with { Permissions = "yolo" })
            .Refused("eleven-attachments", New() with { Attachments = eleven })
            .Refused("an-attachment-that-is-not-a-uuid", New() with { Attachments = [new AttachmentRef { Id = "photo.png" }] })
            .Refused("the-same-attachment-twice", New() with { Attachments = [new AttachmentRef { Id = FileA }, new AttachmentRef { Id = FileA.ToUpperInvariant() }] })
            .Refused("a-prompt-over-16-KiB", New() with { Prompt = Repeat('a', LaunchProtocol.MaxPrompt + 1) })
            .Refused("a-slash-command-prompt", New() with { Prompt = "/clear" })
            .Refused("a-shell-command-prompt-after-a-line-break", New() with { Prompt = "\n!ls" });
        var launched = new LaunchedWith
        {
            Agent = "copilot", Workspace = "agent-bridge", Cwd = @"C:\src\agent-bridge.worktrees\launch-1", Worktree = true, Profile = "work",
            Model = "claude-opus-5.5", Effort = "high", Context = "1m", Permissions = LaunchProtocol.Ask,
        };
        var transferred = new LaunchedTransfer { From = OtherMachine, Session = SessionId, Bytes = 1_048_576 };
        f.Record<LaunchedTransfer>(Host).Valid("one", transferred);
        f.Record<LaunchedWith>(Host)
            .Valid("a-new-session", launched)
            .Valid("a-transfer", new LaunchedWith { Agent = "claude", Workspace = "agent-bridge", Resume = "c0ffee00-0000-4000-8000-000000000002", Permissions = LaunchProtocol.Ask, Transfer = transferred });
        f.Record<LaunchResult>(Host)
            .Valid("started", new LaunchResult(LaunchOutcome.Started) { Session = SessionId, Launched = launched })
            .Valid("busy-on-a-trust-question", new LaunchResult(LaunchOutcome.Busy, "the agent is asking whether to trust its folder") { Trust = Trust })
            .Valid("refused", new LaunchResult(LaunchOutcome.Refused, "unknown agent 'gemini'"))
            .Reads("an-unknown-outcome-reads-as-unconfirmed", """{"outcome":"queued"}""");
        var tuning = new LaunchTuning { Model = "claude-opus-5.5", Effort = "high", Context = "1m", Profile = "work" };
        f.Record<LaunchTuning>(Host).Valid("full", tuning).Valid("empty", new LaunchTuning());
        var copilot = new LaunchAgent
        {
            Id = "copilot", Label = "Copilot CLI", Kind = AgentKind.Copilot, Models = ["claude-opus-5.5", "gpt-5.6-sol"], Efforts = ["low", "high"], Contexts = ["1m"],
            Profiles = ["work"], Defaults = tuning, Attachments = true,
        };
        var codex = new LaunchAgent { Id = "codex", Label = "Codex", Kind = AgentKind.Codex, NeedsPrompt = true };
        f.Record<LaunchAgent>(Host).Valid("full", copilot).Valid("minimal", codex);
        var workspace = new LaunchWorkspace { Label = "agent-bridge", Path = @"C:\src\agent-bridge", Isolate = true };
        f.Record<LaunchWorkspace>(Host).Valid("isolated", workspace).Valid("plain", new LaunchWorkspace { Label = "notes", Path = "/home/dev/notes" });
        var resumable = new ResumableSession { Id = SessionId, Agent = AgentKind.Copilot, Launcher = "agency", Title = "Protocol vectors", Cwd = @"C:\src\agent-bridge", Workspace = "agent-bridge", UpdatedAt = T0 };
        f.Record<ResumableSession>(Host).Valid("full", resumable).Valid("minimal", new ResumableSession { Id = "s-2", Agent = AgentKind.Codex, Launcher = "codex", Title = "s-2" });
        var defaults = new LaunchDefaults { Agent = "copilot", Workspace = "agent-bridge", Permissions = LaunchProtocol.Ask };
        f.Record<LaunchDefaults>(Host).Valid("full", defaults).Valid("permissions-only", new LaunchDefaults { Permissions = LaunchProtocol.AllowAll });
        f.Record<LaunchOptions>(Host)
            .Valid("full", new LaunchOptions { Agents = [copilot, codex], Workspaces = [workspace], Resumable = [resumable], Defaults = defaults, Busy = "a launch is starting", Trust = [Trust] })
            .Valid("nothing-offered", new LaunchOptions { Defaults = new LaunchDefaults { Permissions = LaunchProtocol.Ask } })
            .Valid("some-resumable-sessions-left-out", new LaunchOptions { Agents = [copilot], Workspaces = [workspace], Resumable = [resumable], Defaults = defaults, ResumableIncomplete = new ResumableIncomplete(2, "deadline") })
            .Valid("versioned", new LaunchOptions { Agents = [copilot], Workspaces = [workspace], Defaults = defaults, Version = 7 })
            .Reads("a-count-left-out-of-zero-reads-as-absent", """{"defaults":{"permissions":"ask"},"resumableIncomplete":{"omitted":0,"reason":"deadline"}}""");
        // B2/B3 (#7697, #7698): what launch.options answers changed, with its version now.
        f.Record<LaunchOptionsChanged>(Host).Valid("changed", new LaunchOptionsChanged { Version = 7 });
        // #7697 H2: launch.options asked with the version a client holds, still current.
        f.Record<LaunchOptionsUnchanged>(Host).Valid("unchanged", new LaunchOptionsUnchanged { Version = 7 });
        f.Record<ResumableIncomplete>(Host)
            .Valid("deadline", new ResumableIncomplete(2, "deadline"))
            .Refused("none-left-out", """{"omitted":0,"reason":"deadline"}""")
            .Refused("a-negative-count", """{"omitted":-1,"reason":"deadline"}""");

        f.Record<TrustQuestion>(Host)
            .Valid("full", Trust)
            .Valid("answered-at-the-machine", new TrustQuestion { Id = "trust-2", Agent = "copilot", Kind = AgentKind.Copilot, Label = "Copilot CLI", Folder = "/home/dev/x", AskedAt = T0, Answerable = false, AtMachine = "launch.trust is off on this machine" })
            .Valid("waiting-after-following", new TrustQuestion { Id = "trust-3", Agent = "claude", Kind = AgentKind.Claude, Label = "Claude", Folder = "/home/dev/x", AskedAt = T0, Answerable = false, AtMachine = "Waiting at a question: answer at the machine dev.", WasAskingAt = T0 });
        f.Record<TrustAnswerRequest>(Client)
            .Valid("trust", new TrustAnswerRequest { Question = "trust-1", Choice = TrustProtocol.Trust, Command = Signed })
            .Valid("quit", new TrustAnswerRequest { Question = "trust-1", Choice = TrustProtocol.Quit, Command = Signed });
        f.Record<TrustAnswerResult>(Host)
            .Valid("started", new TrustAnswerResult(TrustAnswerOutcome.Started) { Session = SessionId })
            .Valid("declined", new TrustAnswerResult(TrustAnswerOutcome.Declined))
            .Reads("an-unknown-outcome-reads-as-unconfirmed", """{"outcome":"pondering"}""");
    }

    // ---- transfer ----

    static void Transfer(VectorFileBuilder f)
    {
        f.Record<SignedCommand>(Client, VectorChecks.Transfer)
            .Valid("well-formed", Signed)
            .Valid("a-body-at-2048-characters", Signed with { Body = Repeat('b', TransferProtocol.MaxBody) })
            .Refused("standard-base64", Signed with { Body = "eyJ2IjoxfQ+/" })
            .Refused("an-empty-mac", Signed with { Mac = "" })
            .Refused("a-body-over-2048-characters", Signed with { Body = Repeat('b', TransferProtocol.MaxBody + 1) })
            .Refused("a-key-over-96-characters", Signed with { By = Repeat('k', TransferProtocol.MaxKey + 1) })
            .Refused("a-mac-over-64-characters", Signed with { Mac = Repeat('m', TransferProtocol.MaxMac + 1) });
        f.Record<LaunchTransfer>(Client, VectorChecks.Transfer)
            .Valid("signed", Bring)
            .Refused("from-a-name", Bring with { From = "node-b" })
            .Refused("from-an-upper-case-device-id", Bring with { From = OtherMachine.ToUpperInvariant() })
            .Refused("a-session-that-is-not-a-uuid", Bring with { Session = "latest" })
            .Refused("no-command", Bring with { Command = null });
        var principal = new CommandPrincipal { Kind = "user", Device = "8e7d6c5b4a39281706f5e4d3c2b1a090" };
        var target = new CommandTarget { Machine = MachineId, Session = SessionId };
        f.Record<CommandPrincipal>(Client).Valid("a-person", principal);
        f.Record<CommandTarget>(Client).Valid("a-session", target).Valid("a-machine", new CommandTarget { Machine = MachineId });
        f.Record<CommandBody>(Client)
            .Valid("a-transfer", new CommandBody { V = 1, Action = TransferProtocol.Action, Request = Request, Principal = principal, Target = target, To = OtherMachine, IssuedAt = 1_793_300_000, ExpiresAt = 1_793_300_300 })
            .Valid("a-trust-answer", new CommandBody { V = 1, Action = TrustProtocol.Action(TrustProtocol.Trust), Request = Request, Principal = principal, Target = target with { Session = "trust-1" }, To = MachineId, IssuedAt = 1_793_300_000, ExpiresAt = 1_793_300_300 });
        f.Record<TransferRequest>(HostToHost).Valid("signed", new TransferRequest { Command = Signed });
        var result = new TransferResult
        {
            Blob = new BlobRef { Id = "b-2026.10.28_9e1c", Key = BlobKey }, Size = 1_048_576, Sha256 = Sha, Agent = AgentKind.Copilot, Launcher = "agency",
            Title = "Protocol vectors", Files = 12, AgentVersion = "1.0.40",
        };
        const string max = "a-machine-taking-25-MiB";
        f.Context(max, new { maxBytes = TransferProtocol.DefaultMaxBytes });
        f.Record<TransferResult>(HostToHost, VectorChecks.TransferResult)
            .Valid("a-bundle", result, max)
            .Valid("at-the-25-MiB-default", result with { Size = TransferProtocol.DefaultMaxBytes }, max)
            .Refused("empty", result with { Size = 0 }, max)
            .Refused("no-blob-id", result with { Blob = result.Blob with { Id = "" } }, max)
            .Refused("over-what-the-machine-takes", result with { Size = TransferProtocol.DefaultMaxBytes + 1 }, max)
            .Refused("a-malformed-sha256", result with { Sha256 = "abc" }, max)
            .Refused("no-files", result with { Files = 0 }, max)
            .Refused("over-20000-files", result with { Files = TransferLimits.MaxFiles + 1 }, max)
            .Refused("an-unknown-launcher", result with { Launcher = "gemini" }, max)
            .Refused("a-title-over-480-bytes", result with { Title = Repeat('t', LaunchProtocol.MaxLabel * 4 + 1) }, max);
    }

    // ---- updates ----

    static void Update(VectorFileBuilder f)
    {
        f.Context("release-hints", new
        {
            now = T0, hello = new { releaseHint = true },
            frame = new { t = "release.hint", tag = "v0.1.201", channel = "win", seenAt = T0 },
        });
        var last = new UpdateResult { Outcome = UpdateOutcome.Updated, From = "0.1.199", To = "0.1.200", Request = Request, At = T0 };
        f.Record<UpdateResult>(Host)
            .Valid("updated", last)
            .Valid("last-step", last with { Step = "installing" })
            .Valid("refused", new UpdateResult { Outcome = UpdateOutcome.Refused, Reason = "a session is busy", At = T0 })
            // Update now (#1159): how it ended as a code, which a client words itself.
            .Valid("an-update-now-refused-with-a-code", new UpdateResult { Outcome = UpdateOutcome.Refused, Reason = "Update now has used its restarts", Request = Request, Code = UpdateCode.RestartCap, At = T0 })
            .Reads("an-unknown-outcome-reads-as-failed", """{"outcome":"rolledBack","at":"2026-10-28T04:22:43.182Z"}""");
        // What Update now would go over (#1159): ids and states only, approvals first; past 32, how
        // many of each kind were left out.
        var approval = new UpdateBusySession(SessionId, UpdateBusyState.Approval);
        f.Record<UpdateBusySession>(Host)
            .Valid("an-approval", approval)
            .Valid("a-turn", new UpdateBusySession("s-2", UpdateBusyState.Working));
        var busy = new UpdateBusy { Working = 1, Waiting = 1, Sessions = [approval, new UpdateBusySession("s-2", UpdateBusyState.Working)] };
        f.Record<UpdateBusy>(Host)
            .Valid("quiet", new UpdateBusy())
            .Valid("an-approval-and-a-turn", busy)
            .Valid("past-32", new UpdateBusy
            {
                Working = 2, Waiting = 32, Sessions = [.. Enumerable.Range(0, UpdateProtocol.BusyListed).Select(i => new UpdateBusySession($"s-{i}", UpdateBusyState.Approval))],
                MoreApprovals = 0, MoreOther = 2,
            })
            .Valid("cant-tell", new UpdateBusy { Unknown = true });
        f.Record<UpdateNowArgs>(Client)
            .Valid("one-press", new UpdateNowArgs { Now = true, Release = "0.1.201" })
            .Valid("confirmed", new UpdateNowArgs { Now = true, Release = "0.1.201", Accept = busy });
        var state = new UpdateState
        {
            Current = "0.1.200", Installer = true, Available = "0.1.201", Notes = "Fixes the flaky reconnect.", CheckedAt = T0, Phase = UpdatePhase.Downloading, Progress = 40,
            Request = Request, Automatic = true, Last = last,
        };
        var offered = state with { Phase = UpdatePhase.Idle, Progress = null, Request = null, CanUpdateNow = true, Busy = busy };
        var leaving = new UpdateLeaving("0.1.201", T0, T0.AddMinutes(3));
        var back = new UpdateBack("0.1.200", "0.1.201", Request, T0.AddMinutes(1));
        var policy = new UpdatePolicy(UpdatePolicyState.Ok, T0);
        f.Record<UpdateLeaving>(Host).Valid("leaving", leaving);
        f.Record<UpdateBack>(Host).Valid("back", back);
        f.Record<UpdatePolicy>(Host).Valid("checked", policy);
        f.Record<UpdateStatusLine>(Host)
            .Valid("downloading", UpdateStatus.From(state, T0, TimeZoneInfo.Utc)!)
            .Valid("could-not-switch", new UpdateStatusLine(UpdateStatusKind.CouldNotSwitch,
                "Could not switch to 0.1.201: Code.exe (pid 42) holds files in the installation. Still on 0.1.200, which works. It tries again at the next update check."));
        f.Record<UpdateState>(Host)
            .Valid("downloading", state)
            .Valid("fleet-facts", new UpdateState
            {
                Bytes = 12, Total = 100, Downloaded = false, Installing = T0, Leaving = leaving, Back = back,
                Mode = UpdateMode.RestartToUpdate, ChecksHeldUntil = T0.AddHours(1), Policy = policy,
            })
            .Valid("waiting", state with { Phase = UpdatePhase.Waiting, Progress = null, Waiting = "a session is busy" })
            .Valid("no-app", new UpdateState { Unavailable = "the Windows app is not running" })
            .Valid("stamped-by-the-host", state with { Status = UpdateStatus.From(state, T0, TimeZoneInfo.Utc) })
            .Valid("update-now-offered", offered)
            .Valid("update-now-held-by-the-restart-cap", offered with { CanUpdateNow = false, Busy = null, UpdateNowWhy = UpdateNowWhy.RestartCap, UpdateNowAt = T0.AddHours(6) })
            .Valid("an-update-now-waiting-for-a-turn", state with { Phase = UpdatePhase.Waiting, Progress = null, RequestNow = true, WaitingCode = UpdateWaitingCode.TurnRunning })
            .Reads("an-unknown-phase-reads-as-idle", """{"current":"0.1.200","installer":true,"phase":"verifying","automatic":false}""");
        f.Record<UpdateCommand>(Client)
            .Valid("a-press", new UpdateCommand(Request))
            .Valid("an-update-now", new UpdateCommand { Now = Signed });
        f.Record<UpdateCommandResult>(Host)
            .Valid("accepted", new UpdateCommandResult(UpdateAck.Accepted) { State = state with { Phase = UpdatePhase.Checking, Progress = null } })
            .Valid("retry-at", new UpdateCommandResult(UpdateAck.Refused) { Code = "rate-limited", RetryAt = T0.AddMinutes(10) })
            .Valid("refused", new UpdateCommandResult(UpdateAck.Refused, "the machine is read-only"))
            .Valid("an-update-now-refused-with-a-code", new UpdateCommandResult(UpdateAck.Refused, "the release offered here is no longer the one the person was shown") { Code = UpdateCode.ReleaseChanged })
            .Valid("confirm", new UpdateCommandResult(UpdateAck.Confirm, "more is busy here than the confirmation covered") { State = offered })
            .Reads("an-unknown-outcome-reads-as-refused", """{"outcome":"maybe"}""");
    }

    // ---- management (#801) ----

    static void Manage(VectorFileBuilder f)
    {
        f.Record<ManageCommand>(Client).Valid("a-press", new ManageCommand { Command = Signed });
        f.Record<ManageRepairArgs>(Client).Valid("copilot", new ManageRepairArgs("copilot"));
        f.Record<ManageConfigArgs>(Client).Valid("held-until-the-roster", new ManageConfigArgs("push.enabled", JsonSerializer.SerializeToElement(false), JsonSerializer.SerializeToElement(true), "r-1"));
        f.Record<ManageHaTokenRequest>(Client).Valid("held-until-the-roster", new ManageHaTokenRequest { Command = Signed, Secret = "not-a-token" });
        var revision = Repeat('a', 64);
        f.Record<RemoteConfigChange>("local")
            .Valid("set-enabled", new(RemoteConfigProtocol.LaneDelivery, revision, true))
            .Valid("set-disabled", new(RemoteConfigProtocol.LaneDelivery, revision, false))
            .Valid("unset", new(RemoteConfigProtocol.LaneDelivery, revision, null));
        f.Record<RemoteConfigUndo>("local")
            .Valid("one-change", new(Guid.Parse(Request), revision));
        var restarts = new ManageRestarts(1, T0.AddHours(6));
        f.Record<ManageRestarts>(Host).Valid("one-left", restarts).Valid("none-used", new ManageRestarts(2));
        var pending = new ManagePending(Request, "restart", "pwa 8e7d6c5b", T0, "4f3e2d1c0b0a99887766554433221100");
        f.Record<ManagePending>(Host).Valid("a-restart", pending);
        var last = new ManageLast(Request, "restart", ManageOutcome.Done, "pwa 8e7d6c5b", T0, TookSeconds: 41);
        f.Record<ManageLast>(Host).Valid("restarted", last).Valid("refused", last with { Outcome = ManageOutcome.Refused, Reason = ManageReason.NotQuiet, TookSeconds = null });
        var state = new ManageState { Phase = ManagePhase.Restarting, Pending = pending, Restarts = restarts, Last = last };
        f.Record<ManageState>(Host)
            .Valid("restarting", state)
            .Valid("idle", new ManageState { Restarts = new ManageRestarts(2) })
            .Reads("an-unknown-phase-reads-as-idle", """{"phase":"rebooting","restarts":{"left":2}}""");
        f.Record<ManageResult>(Host)
            .Valid("accepted", new ManageResult { Request = Request, Outcome = ManageOutcome.Accepted, Transition = pending.Transition, State = state })
            .Valid("repaired", new ManageResult { Request = Request, Outcome = ManageOutcome.Done, Detail = "Copilot's hooks are set up", RestartRequired = false })
            .Valid("held-until-the-roster", new ManageResult { Outcome = ManageOutcome.Refused, Reason = ManageReason.NeedsRoster })
            .Reads("an-unknown-outcome-reads-as-failed", """{"outcome":"rolledBack"}""");
    }
    // ---- history ----

    const string TurnA = "w8Vb3l0V7lH2eQ3c";
    const string TurnB = "Zp1Lr0aH2cQ8sV3n";
    const string Cursor = "h1.AQAAAAAAABI0AAIUeA";

    static readonly HistoryPart Said = new() { Id = TurnB + ".0", Kind = HistoryPartKind.Response, At = T1, Text = "All **47** tests pass." };
    static readonly HistoryPart Thought = new() { Id = "Hq2Nf7Ka0Lw4Xe1R.0", Kind = HistoryPartKind.Reasoning, At = T0, Text = "The suite is in tests/." };
    static readonly HistoryPart Ran = new() { Id = "Hq2Nf7Ka0Lw4Xe1R.1", Kind = HistoryPartKind.Tool, At = T0, Tool = Finished };
    static readonly HistoryPart Started = new()
    {
        Id = "Bd4Qe8Wm1Rt5Yu9I.0", Kind = HistoryPartKind.Delegate, At = T0,
        Delegate = new DelegateEvent { Agent = "agent-1", Event = DelegateEventKind.Started, Name = "Run the suite", Kind = SubagentKind.Background },
    };
    static readonly HistoryPart Reported = new()
    {
        Id = "Cf5Rg9Xn2Sy6Zv0J.0", Kind = HistoryPartKind.Delegate, At = T1,
        Delegate = new DelegateEvent { Agent = "agent-1", Event = DelegateEventKind.Reported, Name = "Run the suite", Outcome = SubagentOutcome.Failed },
    };
    static readonly HistoryPart Answered = new()
    {
        Id = "Dg6Sh0Yo3Tz7Aw1K.0", Kind = HistoryPartKind.Question, At = T0, Question = Form, Outcome = QuestionOutcome.Answered,
        Answer = "spike: s6\nconfirm: true", AnsweredAt = T0.AddSeconds(40),
    };
    static readonly HistoryPart Approved = new() { Id = "Eh7Ti1Zp4Ua8Bx2L.0", Kind = HistoryPartKind.Question, At = T0, Question = Approval, Outcome = QuestionOutcome.Approved, AnsweredAt = T0.AddSeconds(5) };
    static readonly HistoryPart Planned = new()
    {
        Id = "Fi8Uj2Aq5Vb9Cy3M.0", Kind = HistoryPartKind.Plan, At = T0,
        Plan =
        [
            new PlanEntry { Content = "Read the failing test", Priority = PlanEntryPriority.High, Status = PlanEntryStatus.Completed },
            new PlanEntry { Content = "Fix the parser", Priority = PlanEntryPriority.Medium, Status = PlanEntryStatus.InProgress },
            new PlanEntry { Content = "Run the suite", Priority = PlanEntryPriority.Low, Status = PlanEntryStatus.Pending },
        ],
    };
    static readonly HistoryTurn Whole = new() { Id = TurnA, At = T0, Prompt = new HistoryPrompt { Text = "Run the tests" }, Parts = [Thought, Ran, Started, Approved, Reported, Said] };
    static readonly HistoryTurn Scheduled = new()
    {
        Id = TurnB, At = T1, Prompt = new HistoryPrompt { Text = "[Scheduled prompt #4] Check CI and report.", From = UserMessageFrom.Schedule, Label = "4" }, Parts = [Said],
    };

    static void History(VectorFileBuilder f)
    {
        f.Record<HistoryRequest>(Client, VectorChecks.History)
            .Valid("the-newest-page", new HistoryRequest { Id = SessionId })
            .Valid("an-earlier-page", new HistoryRequest { Id = SessionId, Before = Cursor, Limit = 20 })
            .Valid("the-most-a-page-holds", new HistoryRequest { Id = SessionId, Limit = HistoryLimits.MaxTurns })
            // Only the newest page answers it, and only from a host that offers sessions.history.replies (#9100).
            .Valid("the-newest-page-with-its-replies", new HistoryRequest { Id = SessionId, Replies = true })
            .Refused("no-turns", new HistoryRequest { Id = SessionId, Limit = 0 })
            .Refused("more-than-a-page-holds", new HistoryRequest { Id = SessionId, Limit = HistoryLimits.MaxTurns + 1 })
            .Refused("a-blank-session", new HistoryRequest { Id = " " })
            .Refused("an-empty-cursor", new HistoryRequest { Id = SessionId, Before = "" })
            .Refused("a-cursor-over-256-bytes", new HistoryRequest { Id = SessionId, Before = "h1." + Repeat('A', 254) })
            .Refused("a-limit-that-is-not-a-number", """{"id":"4f0c2a1e-9d3b-4e6f-8a7c-5b1d2e3f4a5b","limit":true}""");
        f.Record<HistoryPrompt>(Host)
            .Valid("the-persons", new HistoryPrompt { Text = "Run the tests" })
            .Valid("a-scheduled-prompt", Scheduled.Prompt!)
            .Valid("one-an-agent-sent", new HistoryPrompt { Text = "Carry on with the next step.", From = UserMessageFrom.Agent })
            .Valid("cut-short", new HistoryPrompt { Text = Repeat('a', HistoryLimits.Prompt), Truncated = true })
            .Reads("an-unknown-sender-reads-as-other-never-the-person", """{"text":"Carry on.","from":"robot"}""")
            .Refused("a-sender-that-is-not-text", """{"text":"Carry on.","from":4}""");
        f.Record<DelegateEvent>(Host)
            .Valid("started", Started.Delegate!)
            .Valid("reported-back", Reported.Delegate!)
            .Valid("reported-back-unnamed", new DelegateEvent { Agent = "agent-2", Event = DelegateEventKind.Reported, Outcome = SubagentOutcome.Done })
            .Reads("an-unknown-event-reads-as-unknown", """{"agent":"agent-1","event":"paused"}""")
            .Refused("an-agent-that-is-not-text", """{"agent":1,"event":"started"}""");
        f.Record<PlanEntry>(Host)
            .Valid("in-progress", Planned.Plan![1])
            .Valid("only-its-content", new PlanEntry { Content = "Tidy up" })
            .Reads("an-unknown-status-or-priority-reads-as-unknown", """{"content":"Ship it","priority":"urgent","status":"blocked"}""");
        f.Record<HistoryPart>(Host)
            .Valid("a-response", Said)
            .Valid("reasoning", Thought)
            .Valid("a-response-cut-short", Said with { Text = "…the end of a long reply.", Truncated = true })
            .Valid("a-tool", Ran)
            .Valid("a-delegate-starting", Started)
            .Valid("a-delegate-reporting-back", Reported)
            .Valid("a-question-answered", Answered)
            .Valid("an-approval-approved", Approved)
            .Valid("an-approval-denied", Approved with { Outcome = QuestionOutcome.Denied })
            .Valid("a-delegates-approval", Approved with { Question = Approval with { Agent = "agent-1" } })
            .Valid("a-question-left-unanswered", Answered with { Outcome = QuestionOutcome.Cancelled, Answer = null })
            .Valid("a-question-still-waiting", Answered with { Outcome = QuestionOutcome.Unknown, Answer = null, AnsweredAt = null })
            .Valid("a-plan", Planned)
            .Reads("an-unknown-kind-reads-as-unknown", """{"id":"x.0","kind":"poll","at":"2026-10-28T04:22:43.182Z"}""")
            .Reads("an-unknown-outcome-reads-as-unknown-never-approved", Broken(Approved, j => j["outcome"] = "maybe"))
            // A question nobody can read is dropped, and a client skips the part.
            .Reads("a-question-that-cannot-be-read", Broken(Approved, j => j["question"]!["message"] = 7))
            .Refused("an-outcome-that-is-not-text", Broken(Approved, j => j["outcome"] = true));
        f.Record<HistoryTurn>(Host)
            .Valid("whole", Whole)
            .Valid("a-scheduled-prompt", Scheduled)
            .Valid("just-asked", new HistoryTurn { Id = TurnB, At = T1, Prompt = new HistoryPrompt { Text = "And the docs?" } })
            .Valid("cut-short", Whole with { Parts = [Said], PartsMore = 5, Truncated = true })
            .Valid("unreadable", new HistoryTurn { Id = TurnB, At = T1, Unreadable = true })
            // Entries of parts that cannot be read are left out, and the turn kept.
            .Reads("a-part-that-cannot-be-read", Broken(Scheduled, j => j["parts"]!.AsArray().Add(new JsonObject { ["kind"] = "response", ["at"] = "2026-10-28T04:25:43.182Z" })))
            // Read as the person's, a schedule's or an agent's prompt would be shown as their own words.
            .Refused("a-prompt-whose-sender-is-not-text", Broken(Scheduled, j => j["prompt"]!["from"] = 4))
            .Refused("an-id-that-is-not-text", Broken(Scheduled, j => j["id"] = 7));
        f.Record<HistoryStart>(Host)
            .Valid("the-start-of-the-session", new HistoryStart { At = T0 })
            .Valid("as-far-as-the-host-serves", new HistoryStart { Limited = true });
        f.Record<HistoryResult>(Host)
            .Valid("a-page-with-more-before-it", new HistoryResult { Turns = [Whole, Scheduled], Before = Cursor })
            .Valid("the-start-of-the-session", new HistoryResult { Turns = [Whole], Start = new HistoryStart { At = T0 } })
            .Valid("the-most-a-host-serves", new HistoryResult { Turns = [Whole], Start = new HistoryStart { Limited = true } })
            .Valid("no-messages-yet", new HistoryResult { Turns = [], Start = new HistoryStart { At = T0 } })
            .Valid("the-newest-page-with-its-replies", new HistoryResult { Turns = [Scheduled], Start = new HistoryStart { At = T0 }, ReplyCount = 1, LastReply = "cmVwbHk", LastReplyTurn = TurnB })
            // The host recorded replies, but the newest is on no turn it served (#9100).
            .Valid("a-recorded-reply-the-page-does-not-show", new HistoryResult { Turns = [Scheduled], Before = Cursor, ReplyCount = 7, LastReply = "cmVwbHk" })
            .Reads("a-reply-count-that-is-not-a-number", Broken(new HistoryResult { Turns = [], Before = Cursor, ReplyCount = 3 }, j => j["replyCount"] = "3"))
            .Reads("a-last-reply-turn-that-is-not-text", Broken(new HistoryResult { Turns = [], Before = Cursor, ReplyCount = 3, LastReplyTurn = TurnB }, j => j["lastReplyTurn"] = 4))
            .Reads("a-last-reply-that-is-not-text", Broken(new HistoryResult { Turns = [], Before = Cursor, ReplyCount = 3, LastReply = "cmVwbHk" }, j => j["lastReply"] = 5))
            .Valid("partial", new HistoryResult { Turns = [new HistoryTurn { Id = TurnA, At = T0, Unreadable = true }, Scheduled], Before = Cursor, Partial = true })
            .Valid("missing", HistoryResult.Gone)
            .Valid("stale", HistoryResult.StaleCursor)
            .Valid("cursor-aged-out-of-history-window", HistoryResult.StaleCursor)
            .Valid("unavailable", HistoryResult.NotAvailable("this session's transcript can't be found"))
            // A turn whose prompt's sender cannot be read is left out, and the page kept.
            .Reads("a-turn-that-cannot-be-read", Broken(new HistoryResult { Turns = [Whole, Scheduled], Before = Cursor }, j => j["turns"]![1]!["prompt"]!["from"] = 4))
            // Read as absent, a page with more before it would read as the start of history.
            .Refused("a-cursor-that-is-not-text", Broken(new HistoryResult { Turns = [Whole], Before = Cursor }, j => j["before"] = 7))
            .Refused("a-start-that-is-not-a-record", Broken(new HistoryResult { Turns = [Whole], Start = new HistoryStart { At = T0 } }, j => j["start"] = "session"));
        const string Staged = "@C:\\Users\\a\\AppData\\Local\\AgentBridge\\attachments\\0123456789abcdef0123456789abcdef-shot.png";
        f.Record<ThumbnailRequest>(Client, VectorChecks.Thumbnail)
            .Valid("a-sent-image", new ThumbnailRequest { Session = SessionId, Ref = Staged })
            .Refused("a-ref-without-at", new ThumbnailRequest { Session = SessionId, Ref = Staged[1..] })
            .Refused("a-ref-over-1024-bytes", new ThumbnailRequest { Session = SessionId, Ref = "@" + Repeat('a', ThumbnailProtocol.MaxRefBytes) });
        f.Record<ThumbnailResult>(Host)
            .Valid("a-picture", new ThumbnailResult { Width = 1920, Height = 1080, Type = "image/png", Data = "iVBORw0KGgo=" })
            .Valid("an-outcome", new ThumbnailResult { Outcome = ThumbnailProtocol.NotFound });
    }

    // ---- usage ----

    static void Usage(VectorFileBuilder f)
    {
        var window = new UsageWindow { Key = "premium", Label = "Premium requests", Percent = 42.5, Used = 127.5, Limit = 300, Unit = "requests", StartsAt = T0, ResetsAt = T0.AddDays(30) };
        f.Record<UsageWindow>(Host)
            .Valid("full", window)
            .Valid("percent-only", new UsageWindow { Key = "5h", Label = "5-hour", Percent = 3 });
        var reader = new UsageReader(OtherMachine, "node-b");
        f.Record<UsageReader>(Host).Valid("another-machine", reader);
        var reading = new AgentUsage { Agent = AgentKind.Copilot, Label = "Copilot", Account = "octocat", Plan = "Pro+", Source = UsageSource.Api, Windows = [window], MeasuredAt = T0 };
        f.Record<AgentUsage>(Host)
            .Valid("a-reading", reading)
            .Valid("a-further-account-read-elsewhere", reading with { Account = "hubot", Slot = 2, ReadBy = reader })
            .Valid("a-failure", new AgentUsage { Agent = AgentKind.Claude, Label = "Claude", AccountKey = "a1b2c3d4", Source = UsageSource.None, Error = "the usage endpoint answered 401", MeasuredAt = T0 })
            .Reads("an-unknown-agent-and-source", """{"agent":"gemini","label":"Gemini","source":"scrape","windows":[],"measuredAt":"2026-10-28T04:22:43.182Z"}""");
        f.Record<UsageRequest>(Client)
            .Valid("own", new UsageRequest())
            .Valid("shared", new UsageRequest { Shared = true });
        f.Record<UsageReport>(Host)
            .Valid("two-agents", new UsageReport([reading, new AgentUsage { Agent = AgentKind.Codex, Label = "Codex", Source = UsageSource.Transcript, Windows = [new UsageWindow { Key = "weekly", Label = "Weekly", Percent = 90 }], MeasuredAt = T0 }]))
            .Valid("none", UsageReport.Empty);
    }

    static void AgentPrincipals(VectorFileBuilder f)
    {
        f.Record<AgentHelloRequest>(Client)
            .Valid("a-token", new AgentHelloRequest { Token = AgentProtocol.TokenPrefix + Repeat('A', 43) })
            .Valid("by-ancestry", new AgentHelloRequest());
        f.Record<AgentHelloPending>(Host)
            .Valid("not-discovered-yet", new AgentHelloPending(500));
        f.Record<AgentHelloResult>(Host)
            .Valid("a-reader", new AgentHelloResult("agent:machine1/session-1", AgentProtocol.ScopeRead))
            .Valid("with-expiry", new AgentHelloResult("agent:machine1/session-1", AgentProtocol.ScopeRead, T0));
        f.Record<AgentRenewResult>(Host)
            .Valid("renewed", new AgentRenewResult("agent:machine1/session-1", AgentProtocol.ScopeRead, T0, true));
        f.Record<AgentAdoptRequest>(Client)
            .Valid("read-by-default", new AgentAdoptRequest { Session = "session-1" })
            .Valid("read-and-reply", new AgentAdoptRequest { Session = "session-1", Scope = AgentProtocol.ScopeReadReply });
        f.Record<AgentAdoptResult>(Host)
            .Valid("adopted", new AgentAdoptResult("session-1", AgentProtocol.ScopeRead, T0));
        f.Record<AgentRevokeRequest>(Client)
            .Valid("a-session", new AgentRevokeRequest { Session = "session-1" });
        f.Record<AgentRevokeResult>(Host)
            .Valid("revoked", new AgentRevokeResult("session-1", true));
        f.Record<AgentCredentialResult>(Host)
            .Valid("a-credential", new AgentCredentialResult(AgentProtocol.TokenPrefix + Repeat('A', 43), "agent:machine1/session-1", AgentProtocol.ScopeRead, T0));
        f.Record<SamePcPinRequest>(Client).Valid("roster-root", new SamePcPinRequest("owner@example", MachineId, Sha, [Sha], MachineId));
        f.Record<SamePcPinResult>(Host).Valid("pinned", new SamePcPinResult(SamePcPinProtocol.Pinned));
    }

    // ---- diagnostics ----

    static void Diagnostics(VectorFileBuilder f)
    {
        var product = new JournalFrame(typeof(JournalCodec).FullName!, nameof(JournalCodec.Write));
        var external = new JournalFrame(JournalContract.External, JournalContract.External);
        var connected = new JournalEntry(JournalContract.Schema, 41, T0, JournalFamily.RelayConnect, JournalKind.RelayConnected, JournalOutcome.Ok, null, "0.1.200", 160,
            [new JournalStage(JournalStageName.Connect, 120), new JournalStage(JournalStageName.Handshake, 40)], null, JournalOmissions.None);
        var crash = new JournalEntry(JournalContract.Schema, 42, T1, JournalFamily.Crash, JournalKind.UnhandledException, JournalOutcome.Failed, null, "0.1.200", null, [],
            new JournalException(typeof(InvalidOperationException).FullName!, [product, external]), JournalOmissions.FrameUnrecognized);
        f.Record<JournalEntry>(Host)
            .Valid("a-relay-connect", connected)
            .Valid("a-crash", crash)
            .Valid("a-closed-relay-with-its-code", new JournalEntry(JournalContract.Schema, 43, T1, JournalFamily.RelayDrop, JournalKind.RelayClosed, JournalOutcome.Failed, 1006, null, null, [], null, JournalOmissions.VersionInvalid))
            // Another process's names it does not list are never read as they are.
            .Reads("an-exception-type-not-the-journals-reads-as-unrecognized",
                """{"schema":1,"seq":44,"at":"2026-10-28T04:25:43.182Z","family":"Crash","kind":"UnhandledException","outcome":"Failed","exception":{"type":"System.ghp_CANARY","frames":[{"type":"Contoso.Secrets","method":"ghp_CANARY"}]}}""")
            .Refused("a-message", j => j["message"] = "the user's prompt")
            .Refused("a-kind-by-number", j => j["kind"] = 0)
            .Refused("a-kind-of-another-family", j => j["family"] = nameof(JournalFamily.Crash))
            .Refused("a-version-with-letters", j => j["version"] = "0.1.200-octocat")
            .Refused("a-time-with-an-offset", j => j["at"] = "2026-10-27T21:22:43.182-07:00")
            .Refused("a-time-on-a-day-there-is-not", j => j["at"] = "2025-02-30T00:00:00.000Z");
        f.Record<JournalStage>(Host)
            .Valid("connect", new JournalStage(JournalStageName.Connect, 120))
            .Refused("a-stage-not-the-journals", """{"name":"Thinking","ms":1}""");
        f.Record<JournalException>(Host)
            .Valid("the-runtimes-with-the-products-frame", new JournalException(typeof(InvalidOperationException).FullName!, [product]))
            .Valid("unrecognized", new JournalException(JournalContract.Unrecognized, [external]))
            .Reads("a-type-not-the-journals-reads-as-unrecognized", """{"type":"Contoso.SecretException","frames":[]}""");
        f.Record<JournalFrame>(Host)
            .Valid("the-products", product)
            .Valid("external", external)
            .Reads("a-frame-outside-the-product-reads-as-external", """{"type":"Contoso.Secrets","method":"ghp_CANARY"}""");

        var host = new DiagnosticsHost("0.1.200", Dev: false, T0.AddHours(-2), 7200);
        f.Record<DiagnosticsHost>(Host)
            .Valid("a-release", host)
            .Valid("a-version-not-recorded", new DiagnosticsHost(null, Dev: true, T0.AddHours(-2), 7200, DiagnosticsMissing.NotRecorded))
            .Refused("a-version-left-out", j => j.Remove("version"));
        // The last restart is this process's start; its cause only where the host that left recorded one (#1964).
        var restart = new DiagnosticsRestart(T0.AddHours(-2), DiagnosticsMissing.NotRecorded);
        f.Record<DiagnosticsRestart>(Host).Valid("this-process", restart)
            .Valid("a-planned-restart", new DiagnosticsRestart(T0.AddHours(-2), null, DiagnosticsRestartCause.Watchdog));
        var relay = new DiagnosticsRelay(DiagnosticsRelayState.Connected, T0.AddHours(-1));
        f.Record<DiagnosticsRelay>(Host)
            .Valid("connected", relay)
            .Valid("not-started", new DiagnosticsRelay(DiagnosticsRelayState.Unknown, null, DiagnosticsMissing.NotStarted))
            .Reads("a-newer-state-reads-as-unknown", """{"state":"teleporting","since":null}""");
        var holds = new DiagnosticsHolds(DiagnosticsReadOnly.None, []);
        f.Record<DiagnosticsHolds>(Host)
            .Valid("none", holds)
            .Valid("read-only-and-held", new DiagnosticsHolds(DiagnosticsReadOnly.ConfigReadOnly, [AgentKind.Claude]))
            // Whether the machine is read-only is not known yet (the shared probe has not
            // reported): null, with why, never None.
            .Valid("read-only-not-known", new DiagnosticsHolds(null, [], ReadOnlyMissing: DiagnosticsMissing.NotStarted))
            .Valid("read-only-could-not-be-checked", new DiagnosticsHolds(null, [AgentKind.Copilot], ReadOnlyMissing: DiagnosticsMissing.Failed));
        var agent = new DiagnosticsAgent(DiagnosticsAgentId.Copilot, "1.0.12", DiagnosticsCheck.Working, DiagnosticsCheck.Working, DiagnosticsCheck.Working,
            DiagnosticsCheck.Working, DiagnosticsCheck.Working, T0.AddMinutes(-5));
        f.Record<DiagnosticsAgent>(Host)
            .Valid("working", agent)
            .Valid("a-version-withheld", new DiagnosticsAgent(DiagnosticsAgentId.Claude, null, DiagnosticsCheck.Working, DiagnosticsCheck.NeedsAction, DiagnosticsCheck.Missing,
                DiagnosticsCheck.Unknown, DiagnosticsCheck.Blocked, null, DiagnosticsMissing.Invalid));
        var readiness = new DiagnosticsReadiness(T0.AddMinutes(-1), [agent], 0);
        f.Record<DiagnosticsReadiness>(Host)
            .Valid("checked", readiness)
            .Valid("not-started", new DiagnosticsReadiness(null, [], 0, DiagnosticsMissing.NotStarted));
        static JsonElement Canonical(JournalEntry e) => JsonDocument.Parse(JournalCodec.Write(e)).RootElement.Clone();
        var journal = new DiagnosticsJournalPart([Canonical(crash), Canonical(connected)], OmittedByLimit: 3, OmittedBySize: 0, Invalid: 0,
            EvictedByCount: 12, EvictedByAge: 0, EvictedByBytes: 0, RejectedOversized: 0, RejectedMalformed: 1, DroppedOnLoad: 0, LoadFailed: false, PersistFailures: 0);
        f.Record<DiagnosticsJournalPart>(Host)
            .Valid("two-entries", journal)
            .Valid("not-configured", new DiagnosticsJournalPart([], 0, 0, 0, 0, 0, 0, 0, 0, 0, false, 0, DiagnosticsMissing.NotConfigured))
            .Valid("its-file-unreadable-at-start", new DiagnosticsJournalPart([], 0, 0, 0, 0, 0, 0, 0, 0, 2, true, 0));
        var roster = new DiagnosticsRoster(T0.AddHours(-2), Reads: 240, ReadMisses: 3, ReadP95Ms: 180, ListCalls: 41, ListFailed: 1, ListSlow: 2, ListP95Ms: 950,
            FindCalls: 6, FindP95Ms: 410, Refused: 1, Published: 12, PublishP95Ms: 2600, Machines: 4, Online: 3, StaleMaxS: 75);
        f.Record<DiagnosticsRoster>(Host)
            .Valid("figures", roster)
            .Valid("nothing-measured-or-published", new DiagnosticsRoster(T0, 0, 0, null, 0, 0, 0, null, 0, null, 0, 0, null, null, null, null))
            .Refused("a-figure-left-out", j => j.Remove("readP95Ms"));
        var snapshot = new DiagnosticsSnapshot(DiagnosticsProtocol.Schema, T0, host, restart, relay, holds, readiness, journal);
        f.Record<DiagnosticsSnapshot>(Host)
            .Valid("a-machine", snapshot)
            .Valid("little-known", snapshot with
            {
                Host = new DiagnosticsHost(null, Dev: false, T0, 0, DiagnosticsMissing.NotRecorded),
                Relay = new DiagnosticsRelay(DiagnosticsRelayState.Unknown, null, DiagnosticsMissing.NotStarted),
                Holds = new DiagnosticsHolds(null, [], ReadOnlyMissing: DiagnosticsMissing.NotStarted),
                Readiness = new DiagnosticsReadiness(null, [], 0, DiagnosticsMissing.NotStarted),
                Journal = new DiagnosticsJournalPart([], 0, 0, 0, 0, 0, 0, 0, 0, 0, false, 0, DiagnosticsMissing.NotConfigured),
            })
            .Valid("with-roster-figures", snapshot with { Roster = roster })
            .Refused("a-section-left-out", j => j.Remove("holds"));
    }
}
