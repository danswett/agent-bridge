using System.Text.Json;
using AgentBridge.Host.Core;
using AgentBridge.Host.Core.Launch;
using AgentBridge.Host.Fleet;
using AgentBridge.Protocol;
using Microsoft.Extensions.Time.Testing;
using Xunit;

// #9062 B2c: a fleet launch's assignment binds to the launched process's activation, once, when the publisher mints it.
public sealed class FleetLaunchBindingTests : IDisposable
{
    readonly FakeTimeProvider time = new(new DateTimeOffset(2026, 12, 23, 9, 0, 0, TimeSpan.Zero));
    readonly string folder = Directory.CreateTempSubdirectory("launch-binding-").FullName;
    const string Session = "c0ffee00-0000-4000-8000-000000000001";
    const string Activation = "0123456789abcdef0123456789abcdef";
    static readonly LaunchAssignment Assigned = new() { Project = "slipgates", Repository = "danswett/agent-bridge", WorkItems = [9062] };

    public void Dispose() => Directory.Delete(folder, recursive: true);

    LaunchRequestRecord Launched(string session = Session, LaunchAssignment? assignment = null, LaunchRequestState state = LaunchRequestState.Launched) =>
        new("req-1", state, new string('a', 64), time.GetUtcNow().AddMinutes(-2), time.GetUtcNow().AddMinutes(-1))
        { Session = state == LaunchRequestState.Launched ? session : null, Claim = "#9062", DisplayRole = "builder", Assignment = assignment ?? Assigned };

    SessionProcess StartedAt(double minutes) => new(10, time.GetUtcNow().AddMinutes(minutes));

    // The launch store's set-once owner of each launch, by pid and exact start.
    readonly Dictionary<string, (int, DateTimeOffset)> owners = [];
    bool Own(string id, int pid, DateTimeOffset started) => owners.TryAdd(id, (pid, started)) || owners[id] == (pid, started);

    [Fact]
    public void The_launched_process_gets_its_launchs_assignment_once()
    {
        var store = new FleetAssignments(folder, time);
        Assert.Equal(AssignmentWrite.Written, FleetLaunchBinding.Bind(store, [Launched()], Own, Session, StartedAt(-1.5), Activation));
        Assert.Equal(new FleetAssignment("slipgates", "danswett/agent-bridge", [9062], []), store.Read(Activation)!.Assignment,
            new AssignmentComparer());
        Assert.Equal(FleetAssignments.Launch, store.Read(Activation)!.By);
        Assert.Equal(AssignmentWrite.AlreadyBound, FleetLaunchBinding.Bind(store, [Launched()], Own, Session, StartedAt(-1.5), Activation));
    }

    [Fact]
    public void Nothing_binds_without_a_launched_record_of_this_session_and_its_own_process()
    {
        var store = new FleetAssignments(folder, time);
        // A later process of the same session (a resume) is a new activation that inherits nothing.
        Assert.Null(FleetLaunchBinding.Bind(store, [Launched()], Own, Session, StartedAt(30), Activation));
        Assert.Null(FleetLaunchBinding.Bind(store, [Launched()], Own, Session, StartedAt(-60), Activation));
        // A process that started before the request was queued is not the one it launched; same host clock, no slack.
        Assert.Null(FleetLaunchBinding.Bind(store, [Launched()], Own, Session, StartedAt(-2.5), Activation));
        Assert.Null(FleetLaunchBinding.Bind(store, [Launched()], Own, Session, new SessionProcess(10, null), Activation));
        Assert.Null(FleetLaunchBinding.Bind(store, [Launched(session: "c0ffee00-0000-4000-8000-000000000002")], Own, Session, StartedAt(-1.5), Activation));
        Assert.Null(FleetLaunchBinding.Bind(store, [Launched(state: LaunchRequestState.Failed)], Own, Session, StartedAt(-1.5), Activation));
        Assert.Null(FleetLaunchBinding.Bind(store, [Launched() with { Assignment = null }], Own, Session, StartedAt(-1.5), Activation));
        Assert.Null(store.Read(Activation));
    }

    [Fact]
    public async Task The_publisher_binds_the_row_activation_it_mints()
    {
        var source = new FleetPublisherTests.Source();
        var session = FleetPublisherTests.NewSession(1);
        source.Sessions = [session];
        source.Binding = _ => StartedAt(-1.5);
        source.TranscriptRead = _ => true;
        var store = new FleetAssignments(folder, time);
        var launches = new[] { Launched(session: session.Id) };
        var publisher = new FleetPublisher(source, "machine", time: time,
            activations: new FleetActivations(folder, time), errors: new DurableSessionErrors(folder, time),
            activated: (id, process, activation) => FleetLaunchBinding.Settle(store, launches, Own, id, process, activation));
        JsonElement? row = null;
        Assert.True(await publisher.PublishAsync((r, _) => { row = r.GetProperty("sessions")[0].Clone(); return Task.CompletedTask; },
            force: true, relaySupportsEvidence: true, relaySupportsLaneErrors: true, relaySupportsDurableErrors: true));
        var activation = row!.Value.GetProperty("activationId").GetString()!;
        Assert.Equal([9062], store.Read(activation)!.Assignment!.WorkItems);
    }

    // #9062 B2c review: a same-session resume one minute after the launch, inside the window, is a new process: it inherits nothing.
    [Fact]
    public void A_resume_inside_the_launch_window_inherits_nothing()
    {
        var store = new FleetAssignments(folder, time);
        Assert.Equal(AssignmentWrite.Written, FleetLaunchBinding.Bind(store, [Launched()], Own, Session, StartedAt(-1.5), Activation));
        const string resumed = "fedcba9876543210fedcba9876543210";
        Assert.Null(FleetLaunchBinding.Bind(store, [Launched()], Own, Session, new SessionProcess(11, time.GetUtcNow()), resumed));
        Assert.Null(store.Read(resumed));
    }

    // #9062 B2c review: a released assignment whose file is then lost stays unknown across a restart of the same process;
    // the reused activation never binds the launch again.
    [Fact]
    public async Task A_lost_assignment_file_does_not_replay_the_launch_to_a_reused_activation()
    {
        var source = new FleetPublisherTests.Source();
        var session = FleetPublisherTests.NewSession(1);
        source.Sessions = [session];
        source.Binding = _ => StartedAt(-1.5);
        source.TranscriptRead = _ => true;
        var launches = new[] { Launched(session: session.Id) };
        async Task<(string Activation, FleetAssignments Store)> Run()
        {
            var store = new FleetAssignments(folder, time);
            var publisher = new FleetPublisher(source, "machine", time: time,
                activations: new FleetActivations(folder, time), errors: new DurableSessionErrors(folder, time),
                activated: (id, process, activation) => FleetLaunchBinding.Settle(store, launches, Own, id, process, activation));
            JsonElement? row = null;
            Assert.True(await publisher.PublishAsync((r, _) => { row = r.GetProperty("sessions")[0].Clone(); return Task.CompletedTask; },
                force: true, relaySupportsEvidence: true, relaySupportsLaneErrors: true, relaySupportsDurableErrors: true));
            return (row!.Value.GetProperty("activationId").GetString()!, store);
        }
        var (first, store) = await Run();
        Assert.Equal(AssignmentWrite.Written, store.Release(first, FleetAssignments.Person));
        File.Delete(Path.Combine(folder, FleetAssignments.FileName));
        var (again, restarted) = await Run();
        Assert.Equal(first, again);
        Assert.Null(restarted.Read(again));
    }
    // #9663 review: publication can see the process while its launch is still launching; the bind waits for launched, then binds once.
    [Fact]
    public async Task A_process_published_while_its_launch_is_launching_binds_once_it_is_launched()
    {
        var source = new FleetPublisherTests.Source();
        var session = FleetPublisherTests.NewSession(1);
        source.Sessions = [session];
        source.Binding = _ => StartedAt(-1.5);
        source.TranscriptRead = _ => true;
        var store = new FleetAssignments(folder, time);
        var launches = new[] { Launched(state: LaunchRequestState.Launching) };
        var calls = 0;
        var publisher = new FleetPublisher(source, "machine", time: time,
            activations: new FleetActivations(folder, time), errors: new DurableSessionErrors(folder, time),
            activated: (id, process, activation) => { calls++; return FleetLaunchBinding.Settle(store, launches, Own, id, process, activation); });
        JsonElement? row = null;
        async Task Publish() => Assert.True(await publisher.PublishAsync((r, _) => { row = r.GetProperty("sessions")[0].Clone(); return Task.CompletedTask; },
            force: true, relaySupportsEvidence: true, relaySupportsLaneErrors: true, relaySupportsDurableErrors: true));
        await Publish();
        var activation = row!.Value.GetProperty("activationId").GetString()!;
        Assert.Null(store.Read(activation));
        launches[0] = Launched(session: session.Id);
        await Publish();
        Assert.Equal([9062], store.Read(activation)!.Assignment!.WorkItems);
        // Settled: later polls never ask again.
        await Publish();
        Assert.Equal(2, calls);
    }

    // #9663 review: a poll that cannot see the still-listed session's process keeps its pending bind; the same process binds after.
    [Fact]
    public async Task A_pending_bind_survives_a_poll_that_cannot_see_the_process()
    {
        var source = new FleetPublisherTests.Source();
        var session = FleetPublisherTests.NewSession(1);
        source.Sessions = [session];
        var process = StartedAt(-1.5);
        source.Binding = _ => process;
        source.TranscriptRead = _ => true;
        var store = new FleetAssignments(folder, time);
        var launches = new[] { Launched(state: LaunchRequestState.Launching) };
        var publisher = new FleetPublisher(source, "machine", time: time,
            activations: new FleetActivations(folder, time), errors: new DurableSessionErrors(folder, time),
            activated: (id, p, activation) => FleetLaunchBinding.Settle(store, launches, Own, id, p, activation));
        JsonElement? row = null;
        async Task Publish() => Assert.True(await publisher.PublishAsync((r, _) => { row = r.GetProperty("sessions")[0].Clone(); return Task.CompletedTask; },
            force: true, relaySupportsEvidence: true, relaySupportsLaneErrors: true, relaySupportsDurableErrors: true));
        await Publish();
        var activation = row!.Value.GetProperty("activationId").GetString()!;
        source.Binding = _ => null;
        await Publish();
        source.Binding = _ => process;
        launches[0] = Launched(session: session.Id);
        await Publish();
        Assert.Equal(activation, row!.Value.GetProperty("activationId").GetString());
        Assert.Equal([9062], store.Read(activation)!.Assignment!.WorkItems);
    }

    sealed class AssignmentComparer : IEqualityComparer<FleetAssignment?>
    {
        public bool Equals(FleetAssignment? a, FleetAssignment? b) => a is not null && b is not null && a.Project == b.Project
            && a.Repository == b.Repository && a.WorkItems.SequenceEqual(b.WorkItems) && a.Prs.SequenceEqual(b.Prs);
        public int GetHashCode(FleetAssignment? a) => 0;
    }
}
