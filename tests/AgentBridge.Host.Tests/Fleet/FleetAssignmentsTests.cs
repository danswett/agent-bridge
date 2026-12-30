using AgentBridge.Host.Fleet;
using Microsoft.Extensions.Time.Testing;
using Xunit;

// #9062 Roster B2: the host-local committed-assignment store.
public sealed class FleetAssignmentsTests : IDisposable
{
    readonly string root = Path.Combine(Path.GetTempPath(), "abasg-" + Guid.NewGuid().ToString("N")[..8]);
    readonly FakeTimeProvider time = new(new DateTimeOffset(2026, 12, 1, 9, 0, 0, TimeSpan.Zero));
    readonly List<string> logs = [];
    const string A = "0123456789abcdef0123456789abcdef";
    const string B = "fedcba9876543210fedcba9876543210";
    const string C = "00000000000000000000000000000001";
    static readonly FleetAssignment Work = new("slipgates", "danswett/agent-bridge", [9062], [9657]);
    static readonly FleetAssignment Other = new("slipgates", "danswett/agent-bridge", [8504], []);

    FleetAssignments Open(int bound = FleetAssignments.MaxEntries) => new(root, time, logs.Add, bound);
    string File => Path.Combine(root, FleetAssignments.FileName);

    public void Dispose() { try { Directory.Delete(root, true); } catch (DirectoryNotFoundException) { } }

    static void Same(FleetAssignment expected, FleetAssignment? actual)
    {
        Assert.NotNull(actual);
        Assert.Equal((expected.Project, expected.Repository), (actual.Project, actual.Repository));
        Assert.Equal(expected.WorkItems, actual.WorkItems);
        Assert.Equal(expected.Prs, actual.Prs);
    }

    [Fact]
    public void A_bound_assignment_survives_a_restart_and_no_record_is_unknown()
    {
        Assert.Equal(AssignmentWrite.Written, Open().Bind(A, Work));
        var read = Open().Read(A);
        Same(Work, read!.Assignment);
        Assert.Equal(FleetAssignments.Launch, read.By);
        Assert.True(read.Revision > 0);
        Assert.Null(Open().Read(B));
        Assert.Empty(logs);
    }

    // #10104 review: a launch bind keeps the activation in `by`, as the store before the marker wrote it, so a host rolled back
    // to that reader still loads the file; the marker is an optional member that reader ignores.
    [Fact]
    public void A_launch_bind_stays_readable_by_the_store_before_the_marker()
    {
        Assert.Equal(AssignmentWrite.Written, Open().Bind(A, Work));
        using var saved = System.Text.Json.JsonDocument.Parse(System.IO.File.ReadAllBytes(File));
        var entry = saved.RootElement.GetProperty("entries").GetProperty(A);
        Assert.Equal(A, entry.GetProperty("by").GetString());
        Assert.True(entry.GetProperty("launched").GetBoolean());
    }

    // #4972 R4b: a store written before the launch marker kept the activation as By; it loads unchanged, as the session's own.
    [Fact]
    public void A_store_from_before_the_launch_marker_loads_unchanged()
    {
        Directory.CreateDirectory(root);
        System.IO.File.WriteAllText(File, """
            {"schema":"agent-bridge.fleet-assignments/v1","dropped":0,"entries":{"@A":{"assignment":{"project":"slipgates","repository":"danswett/agent-bridge","workItems":[9062],"prs":[9657]},"by":"@A","revision":1,"writtenAt":"2026-12-01T08:59:00.0000000+00:00"}}}
            """.Replace("@A", A));
        var store = Open();
        Assert.True(store.Usable);
        Assert.Equal(A, store.Read(A)!.By);
        Assert.Throws<ArgumentException>(() => store.Claim(A, Other, FleetAssignments.Launch));
        Assert.Throws<ArgumentException>(() => store.Release(A, FleetAssignments.Launch));
        Assert.Empty(logs);
    }

    [Fact]
    public void Bind_is_write_once()
    {
        var store = Open();
        store.Bind(A, Work);
        Assert.Equal(AssignmentWrite.AlreadyBound, store.Bind(A, Other));
        Same(Work, Open().Read(A)!.Assignment);
    }

    [Fact]
    public void Only_the_same_session_or_a_person_claims_or_releases()
    {
        var store = Open();
        store.Bind(A, Work);
        Assert.Equal(AssignmentWrite.NotAllowed, store.Claim(A, Other, B));
        Assert.Equal(AssignmentWrite.NotAllowed, store.Release(A, B));
        Same(Work, store.Read(A)!.Assignment);

        var before = store.Read(A)!.Revision;
        Assert.Equal(AssignmentWrite.Written, store.Claim(A, Other, A));
        Same(Other, Open().Read(A)!.Assignment);
        Assert.True(Open().Read(A)!.Revision > before);

        Assert.Equal(AssignmentWrite.Written, store.Release(A, FleetAssignments.Person));
        var released = Open().Read(A)!;
        Assert.Null(released.Assignment);
        Assert.Equal(FleetAssignments.Person, released.By);
        Assert.Equal(AssignmentWrite.AlreadyBound, Open().Bind(A, Work));
    }

    public static TheoryData<FleetAssignment> NotIds => new()
    {
        new("slip gates", "danswett/agent-bridge", [1], []),
        new("slipgates", "agent-bridge", [1], []),
        new("slipgates", "danswett/agent bridge", [1], []),
        new("slipgates", "danswett/agent-bridge", [0], []),
        new("slipgates", "danswett/agent-bridge", [1, 1], []),
        new("slipgates", "danswett/agent-bridge", [1, 2, 3], [4, 5]),
        new("", "danswett/agent-bridge", [], [-1]),
    };

    [Theory, MemberData(nameof(NotIds))]
    public void Only_ids_are_stored(FleetAssignment bad)
    {
        Assert.Throws<ArgumentException>(() => Open().Bind(A, bad));
        Assert.Throws<ArgumentException>(() => Open().Bind("not-an-activation", Work));
        Assert.Throws<ArgumentException>(() => Open().Claim(A, Work, "someone"));
        Assert.False(System.IO.File.Exists(File));
    }

    [Theory]
    [InlineData("{}")]
    [InlineData("not json")]
    [InlineData("""{"schema":"agent-bridge.fleet-assignments/v1","dropped":0,"entries":{"0123456789abcdef0123456789abcdef":{"assignment":{"project":"a b","repository":"o/r","workItems":[],"prs":[]},"by":"person","revision":1,"writtenAt":"2026-12-01T09:00:00.0000000+00:00"}}}""")]
    [InlineData("""{"schema":"agent-bridge.fleet-assignments/v1","dropped":0,"entries":{"0123456789abcdef0123456789abcdef":{"assignment":null,"by":"person","revision":1,"writtenAt":"2027-12-01T09:00:00.0000000+00:00"}}}""")]
    // #10104 review: the write paths never produce a launch-marked release or a session claim written by another activation.
    [InlineData("""{"schema":"agent-bridge.fleet-assignments/v1","dropped":0,"entries":{"0123456789abcdef0123456789abcdef":{"assignment":null,"by":"0123456789abcdef0123456789abcdef","launched":true,"revision":1,"writtenAt":"2026-12-01T09:00:00.0000000+00:00"}}}""")]
    [InlineData("""{"schema":"agent-bridge.fleet-assignments/v1","dropped":0,"entries":{"0123456789abcdef0123456789abcdef":{"assignment":null,"by":"fedcba9876543210fedcba9876543210","revision":1,"writtenAt":"2026-12-01T09:00:00.0000000+00:00"}}}""")]
    [InlineData("""{"schema":"agent-bridge.fleet-assignments/v1","dropped":0,"entries":{"0123456789abcdef0123456789abcdef":{"assignment":null,"by":"person","launched":true,"revision":1,"writtenAt":"2026-12-01T09:00:00.0000000+00:00"}}}""")]
    public void An_unusable_file_is_unknown_and_never_overwritten(string content)
    {
        Directory.CreateDirectory(root);
        System.IO.File.WriteAllText(File, content);
        var store = Open();
        Assert.False(store.Usable);
        Assert.Null(store.Read(A));
        Assert.Equal(AssignmentWrite.Unusable, store.Bind(B, Work));
        Assert.Equal(AssignmentWrite.Unusable, store.Release(A, FleetAssignments.Person));
        Assert.Equal(content, System.IO.File.ReadAllText(File));
        Assert.Contains(logs, l => l.Contains(FleetAssignments.FileName));
    }

    [Fact]
    public void The_cap_drops_the_oldest_and_counts_it()
    {
        var store = Open(bound: 2);
        store.Bind(A, Work);
        time.Advance(TimeSpan.FromSeconds(1));
        store.Bind(B, Work);
        time.Advance(TimeSpan.FromSeconds(1));
        store.Bind(C, Other);
        var reopened = Open(bound: 2);
        Assert.Null(reopened.Read(A));
        Assert.NotNull(reopened.Read(B));
        Assert.NotNull(reopened.Read(C));
        Assert.Equal(1, reopened.Dropped);
    }
}
