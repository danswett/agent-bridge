using System.Text.Json;
using System.Text.Json.Nodes;
using AgentBridge.Local;
using AgentBridge.Protocol;
using AgentBridge.Transport;

namespace AgentBridge.App.Core;

// Settings > Role catalog (#6862 N8b): the person drafts fleet.roles here, one JSON object per role class, and Save sends the whole
// catalog to the host (host.fleet.roles), which checks it by the rules it loads it with and writes it only for the person. The page
// decides nothing: a refusal is the host's words, and the draft is kept to be mended.
public sealed class RoleCatalogModel(HostConnection host)
{
    public const string Saved = "Saved to this host's role catalog.";
    public const string Unread = "The catalog has not been read from this host yet, so saving could replace it; reload it first.";
    const string Template = """{ "kind": "builder", "models": [ { "model": "" } ] }""";
    static readonly JsonSerializerOptions Indented = new() { WriteIndented = true };
    readonly List<(string Name, string Text)> drafts = [];
    // Changed since the host's catalog was last read or saved (#7004): a quit would lose it.
    public bool HasDraft { get; private set; }
    bool read; // Save replaces the whole catalog, so it is sent only over one this page has read (unread is not empty).

    public bool Available => host.Can(HostOps.Capability);
    public IReadOnlyList<string> Names => [.. drafts.Select(d => d.Name)];
    public string? Selected { get; private set; }
    public string? Notice { get; private set; }

    public string TextOf(string name) => drafts.FirstOrDefault(d => d.Name == name).Text ?? "";

    public void Select(string? name) => Selected = name is not null && drafts.Any(d => d.Name == name) ? name : drafts.FirstOrDefault().Name;

    public async Task RefreshAsync() => await CallAsync(new { });

    // A new class gets a skeleton to fill in; the host says what is still missing when it is saved.
    public bool Add(string name)
    {
        if (!LaunchProtocol.IsRole(name) || drafts.Any(d => d.Name == name))
        { Notice = "A role class name is letters, digits and hyphens, at most 64, and not one already listed."; return false; }
        drafts.Add((name, Template));
        HasDraft = true;
        Selected = name;
        Notice = null;
        return true;
    }

    public void Edit(string name, string text)
    {
        var at = drafts.FindIndex(d => d.Name == name);
        if (at >= 0 && drafts[at].Text != text) { drafts[at] = (name, text); HasDraft = true; }
    }

    public void Remove(string name)
    {
        if (drafts.RemoveAll(d => d.Name == name) > 0) { HasDraft = true; }
        Select(Selected);
    }

    public async Task SaveAsync()
    {
        if (!read) { Notice = Unread; return; }
        var roles = new JsonObject();
        foreach (var (name, text) in drafts)
        {
            try { roles[name] = JsonNode.Parse(text); }
            catch (JsonException e) { Notice = $"{name} is not valid JSON: {e.Message}"; return; }
        }
        if (await CallAsync(new { roles })) { Notice = Saved; }
    }

    async Task<bool> CallAsync(object data)
    {
        JsonElement reply;
        try { reply = await host.CallAsync(HostOps.FleetRoles, data); }
        catch (MessageTooLargeException) { Notice = "The catalog is too large to send to the host in one message; shorten a brief."; return false; }
        catch (Exception e) when (e is InvalidOperationException or IOException or TimeoutException or HostErrorException) { Notice = e.Message; return false; }
        try
        {
            var roles = reply.GetProperty("roles").EnumerateObject().Select(p => (p.Name, JsonSerializer.Serialize(p.Value, Indented))).ToList();
            drafts.Clear();
            drafts.AddRange(roles);
            HasDraft = false;
            read = true;
            Select(Selected);
            Notice = reply.TryGetProperty("problem", out var problem) && problem.ValueKind == JsonValueKind.String
                ? "The saved catalog does not load: " + problem.GetString() : null;
            return Notice is null;
        }
        catch (Exception e) when (e is KeyNotFoundException or InvalidOperationException)
        { Notice = ScriptCredentialsModel.UnreadableReply; return false; }
    }
}
