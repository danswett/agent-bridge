using System.Text.Json;
using AgentBridge.App.Core;
using AgentBridge.Local;
using Xunit;

// #6862 N8b: Settings edits the role catalog (fleet.roles) as the person; the host validates and writes it, the page only drafts and shows.
[Trait("Category", "Network")]
public sealed class RoleCatalogModelTests : IAsyncLifetime
{
    readonly FakeHost host = new();
    HostConnection connection = null!;
    object reply = new { roles = JsonSerializer.Deserialize<JsonElement>("""{"builder":{"kind":"builder","models":[{"model":"m1"}]},"chief":{"kind":"lead","models":[{"model":"m2"}]}}""") };

    public async Task InitializeAsync()
    {
        host.On(HostOps.FleetRoles, d => d.TryGetProperty("roles", out var roles) ? new { roles } : reply);
        host.Start();
        connection = host.Connect();
        await Wait.UntilAsync(() => connection.State == LinkState.Connected, "connected");
    }

    public async Task DisposeAsync() { await connection.DisposeAsync(); await host.DisposeAsync(); }

    [Fact]
    public async Task Opening_lists_each_class_in_the_hosts_order_and_says_why_a_saved_catalog_does_not_load()
    {
        var model = new RoleCatalogModel(connection);
        await model.RefreshAsync();
        Assert.Equal(["builder", "chief"], model.Names);
        Assert.Equal("builder", model.Selected);
        Assert.Equal("lead", JsonDocument.Parse(model.TextOf("chief")).RootElement.GetProperty("kind").GetString());
        reply = new { roles = new { }, problem = "fleet.roles: builder.kind is not lead, builder, reviewer or helper" };
        await model.RefreshAsync();
        Assert.Empty(model.Names);
        Assert.Contains("builder.kind", model.Notice);
    }

    [Fact]
    public async Task Save_sends_the_whole_edited_catalog_to_the_host()
    {
        var model = new RoleCatalogModel(connection);
        await model.RefreshAsync();
        Assert.True(model.Add("reviewer"));
        model.Edit("reviewer", """{"kind":"reviewer","models":[{"model":"m3"}]}""");
        model.Remove("chief");
        await model.SaveAsync();
        var sent = Assert.Single(host.Sent(HostOps.FleetRoles), d => d.TryGetProperty("roles", out _)).GetProperty("roles");
        Assert.Equal(["builder", "reviewer"], sent.EnumerateObject().Select(p => p.Name));
        Assert.Equal("m3", sent.GetProperty("reviewer").GetProperty("models")[0].GetProperty("model").GetString());
        Assert.Equal(["builder", "reviewer"], model.Names);
        Assert.Equal(RoleCatalogModel.Saved, model.Notice);
    }

    // #7004: an edit not yet saved keeps an update from quitting the app; reading or saving the catalog clears it.
    [Fact]
    public async Task An_unsaved_edit_is_a_draft_until_the_catalog_is_saved_or_read_again()
    {
        var model = new RoleCatalogModel(connection);
        await model.RefreshAsync();
        Assert.False(model.HasDraft);
        model.Edit("chief", model.TextOf("chief"));
        Assert.False(model.HasDraft);
        model.Edit("chief", """{"kind":"lead","models":[{"model":"m9"}]}""");
        Assert.True(model.HasDraft);
        await model.SaveAsync();
        Assert.False(model.HasDraft);
        model.Remove("builder");
        Assert.True(model.HasDraft);
        await model.RefreshAsync();
        Assert.False(model.HasDraft);
    }
    [Fact]
    public async Task A_host_refusal_is_shown_and_the_draft_is_kept()
    {
        host.On(HostOps.FleetRoles, d => d.TryGetProperty("roles", out _) ? throw new InvalidOperationException("refused: fleet.roles: reviewer.models needs 1 to 4 entries") : reply);
        var model = new RoleCatalogModel(connection);
        await model.RefreshAsync();
        model.Add("reviewer");
        await model.SaveAsync();
        Assert.Contains("reviewer.models needs 1 to 4 entries", model.Notice);
        Assert.Equal(["builder", "chief", "reviewer"], model.Names);
    }

    [Fact]
    public async Task A_draft_that_is_not_json_or_a_bad_name_is_refused_before_anything_is_sent()
    {
        var model = new RoleCatalogModel(connection);
        await model.RefreshAsync();
        Assert.False(model.Add("builder"));
        Assert.False(model.Add("SG Builder"));
        Assert.False(model.Add(""));
        model.Edit("chief", "{ not json");
        await model.SaveAsync();
        Assert.Contains("chief", model.Notice);
        Assert.DoesNotContain(host.Sent(HostOps.FleetRoles), d => d.TryGetProperty("roles", out _));
    }

    [Fact]
    public async Task Save_before_the_catalog_was_read_sends_nothing_and_a_draft_too_large_for_the_pipe_is_kept()
    {
        host.On(HostOps.FleetRoles, _ => throw new InvalidOperationException("unavailable"));
        var model = new RoleCatalogModel(connection);
        await model.RefreshAsync();
        model.Add("reviewer");
        await model.SaveAsync();
        Assert.Equal(RoleCatalogModel.Unread, model.Notice);
        host.On(HostOps.FleetRoles, d => d.TryGetProperty("roles", out var roles) ? new { roles } : reply);
        await model.RefreshAsync();
        model.Edit("chief", JsonSerializer.Serialize(new { kind = "lead", models = new[] { new { model = "m2" } }, brief = new string('x', 70_000) }));
        await model.SaveAsync();
        Assert.Contains("too large", model.Notice);
        Assert.Contains(new string('x', 100), model.TextOf("chief"));
        Assert.DoesNotContain(host.Sent(HostOps.FleetRoles), d => d.TryGetProperty("roles", out _));
    }
}
