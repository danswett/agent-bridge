using System.Text.Json;
using AgentBridge.App.Core;
using AgentBridge.Local;
using AgentBridge.Protocol;
using Xunit;

public sealed class FleetNameViewModelTests
{
    [Theory]
    [InlineData("present", FleetNameDuplicateStatus.Present, "Another live session uses this label")]
    [InlineData("absent", FleetNameDuplicateStatus.Absent, "No duplicate was found")]
    [InlineData("unknown", FleetNameDuplicateStatus.Unknown, "Duplicate status is unknown")]
    [InlineData(null, FleetNameDuplicateStatus.Unknown, "Duplicate status is unknown")]
    [InlineData("future-value", FleetNameDuplicateStatus.Unknown, "Duplicate status is unknown")]
    [InlineData(42, FleetNameDuplicateStatus.Unknown, "Duplicate status is unknown")]
    [Trait("Category", "Network")]
    public async Task A_person_save_carries_the_pipe_result_and_visibly_warns_only_after_success(
        object? status, FleetNameDuplicateStatus expected, string notice)
    {
        await using var host = new FakeHost();
        var response = new TaskCompletionSource<object?>(TaskCreationOptions.RunContinuationsAsynchronously);
        host.OnAsync("session.rename", _ => response.Task);
        host.Start();
        await using var connection = host.Connect(new LockedDispatcher());
        await connection.WhenConnectedAsync();
        using var model = new FleetNameViewModel(name => connection.RenameSessionAsync("s1", name), () => true);
        model.Name = "Public role";
        var saving = model.SaveAsync();
        await Wait.UntilAsync(() => host.Sent("session.rename").Count == 1, "the enrollment request");
        var request = host.Sent("session.rename").Single();
        Assert.Equal("s1", request.GetProperty("id").GetString());
        Assert.Equal("Public role", request.GetProperty("name").GetString());
        Assert.Null(model.SavedDuplicateStatus);
        Assert.DoesNotContain("Saved", model.StatusText);
        Assert.DoesNotContain("Another live", model.StatusText);
        Assert.False(model.CanSave);
        await model.SaveAsync();
        Assert.Single(host.Sent("session.rename"));
        response.SetResult(status is null ? new { id = "s1", name = "Public role" }
            : new { id = "s1", name = "Public role", duplicateStatus = status });
        await saving;
        Assert.Equal(expected, model.SavedDuplicateStatus);
        Assert.Contains("Saved", model.StatusText);
        Assert.Contains(notice, model.StatusText);
        Assert.True(model.CanSave);
    }

    [Theory]
    [InlineData("failure")]
    [InlineData("wrong-id")]
    [InlineData("wrong-name")]
    [InlineData("malformed")]
    [Trait("Category", "Network")]
    public async Task Failed_or_mismatched_saves_never_claim_a_saved_result(string outcome)
    {
        await using var host = new FakeHost();
        host.On("session.rename", _ => outcome switch
        {
            "failure" => throw new IOException("save failed"),
            "wrong-id" => new { id = "other", name = "Public role", duplicateStatus = "present" },
            "wrong-name" => new { id = "s1", name = "other", duplicateStatus = "present" },
            _ => new { duplicateStatus = "present" },
        });
        host.Start();
        await using var connection = host.Connect(new LockedDispatcher());
        await connection.WhenConnectedAsync();
        using var model = new FleetNameViewModel(name => connection.RenameSessionAsync("s1", name), () => true);
        model.Name = "Public role";
        await model.SaveAsync();
        Assert.Null(model.SavedDuplicateStatus);
        Assert.StartsWith("Label not saved:", model.StatusText);
        Assert.DoesNotContain("Another live", model.StatusText);
    }

    [Fact]
    public async Task A_failed_new_attempt_clears_the_previous_saved_warning_and_blank_explicitly_clears_the_label()
    {
        var fail = false;
        var names = new List<string>();
        using var model = new FleetNameViewModel(name =>
        {
            names.Add(name);
            return fail ? Task.FromException<FleetNameDuplicateStatus>(new IOException("save failed"))
                : Task.FromResult(FleetNameDuplicateStatus.Present);
        }, () => true);
        model.Name = "Public role";
        await model.SaveAsync();
        fail = true;
        await model.SaveAsync();
        Assert.Null(model.SavedDuplicateStatus);
        Assert.StartsWith("Label not saved:", model.StatusText);
        model.Name = " ";
        Assert.Empty(model.StatusText);
        fail = false;
        await model.SaveAsync();
        Assert.Equal("", names[^1]);
        Assert.Contains("Label cleared.", model.StatusText);
    }

    [Theory]
    [InlineData("local", AgentKind.Copilot, false, true)]
    [InlineData("local", AgentKind.Claude, false, true)]
    [InlineData("local", AgentKind.Codex, false, true)]
    [InlineData("local", AgentKind.Copilot, true, false)]
    [InlineData("remote", AgentKind.Copilot, false, false)]
    [InlineData(null, AgentKind.Copilot, false, false)]
    [InlineData("local", AgentKind.Unknown, false, false)]
    [Trait("Category", "Network")]
    public async Task Only_a_current_local_person_card_enrolls_and_seeded_content_never_becomes_its_draft(
        string? machineKey, AgentKind agent, bool readOnly, bool allowed)
    {
        await using var host = new FakeHost();
        host.Sessions.Add(Make.Session("s1") with
        {
            Agent = agent,
            Title = "Seeded HA workspace label",
            Cwd = "Private folder",
            Repository = "Private repository",
        });
        host.On("session.rename", data => new { id = "s1", name = data.GetProperty("name").GetString(), duplicateStatus = "absent" });
        host.Start();
        var ui = new LockedDispatcher();
        await using var connection = host.Connect(ui, start: false);
        var ctx = new CardContext
        {
            Host = connection,
            Deliveries = new Deliveries(connection, ui),
            Folds = new FoldStore(null),
            Capabilities = () => connection.Capabilities,
            ReadOnlyWhy = () => readOnly ? "View only" : null,
        };
        var main = new MainViewModel(machineKey is null ? new Machine("unknown", connection, ctx)
            : new Machine(machineKey, connection, ctx), new UsageViewModel());
        if (machineKey is null) { ctx.EnrollmentOrigin = EnrollmentOrigin.Unknown; }
        connection.Start();
        await Wait.UntilAsync(() => main.Sessions.Count == 1 && connection.Sessions.Complete, "the local card snapshot");
        var card = main.Sessions.Single();
        try
        {
            Assert.Equal(allowed, card.FleetName?.CanSave == true);
            Assert.Empty(host.Sent("session.rename"));
            if (card.FleetName is not { } model) { return; }
            Assert.Empty(model.Name);
            Assert.Contains("The relay sees this label.", model.Disclosure);
            Assert.Empty(model.StatusText);
            Assert.Null(model.SavedDuplicateStatus);
            if (!allowed)
            {
                await model.SaveAsync();
                Assert.Empty(host.Sent("session.rename"));
                return;
            }
            model.Name = "Public role";
            // #7004: the card keeps an update from quitting the app while the label is unsaved.
            Assert.True(card.HasDraft);
            await model.SaveAsync();
            Assert.Single(host.Sent("session.rename"));
            Assert.False(card.HasDraft);
            ctx.Current = () => false;
            model.Refresh();
            Assert.False(model.CanSave);
            await model.SaveAsync();
            Assert.Single(host.Sent("session.rename"));
            ctx.Current = () => true;
            ctx.SnapshotCurrent = () => false;
            model.Refresh();
            Assert.False(model.CanSave);
            await model.SaveAsync();
            Assert.Null(model.SavedDuplicateStatus);
            Assert.Single(host.Sent("session.rename"));
            ctx.SnapshotCurrent = () => true;
            card.Detach();
            Assert.False(model.CanSave);
            await model.SaveAsync();
            Assert.Single(host.Sent("session.rename"));
        }
        finally { card.Detach(); }
    }

    [Fact]
    public async Task A_label_typed_and_not_saved_keeps_an_update_from_quitting_the_app()
    {
        using var model = new FleetNameViewModel(_ => Task.FromResult(FleetNameDuplicateStatus.Absent), () => true);
        Assert.False(model.HasDraft);

        model.Name = "reviewer";
        Assert.True(model.HasDraft);
        await model.SaveAsync();
        Assert.False(model.HasDraft);
        model.Name = "reviewer two";
        Assert.True(model.HasDraft);
    }
}