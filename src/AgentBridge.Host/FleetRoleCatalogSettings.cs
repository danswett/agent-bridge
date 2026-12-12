using System.Text.Json;
using System.Text.Json.Nodes;
using AgentBridge.Local;

namespace AgentBridge.Host;

// host.fleet.roles (#6862 N8b): the person reads the role catalog in Settings and saves it whole. A catalog is written only when
// FleetRoleCatalog, which loads it, would read it as sent; anything else is refused with its reason and nothing is written.
internal static class FleetRoleCatalogSettings
{
    public static object Handle(string folder, JsonElement data, Action<string> log, Action authorizeChange)
    {
        if (data.ValueKind != JsonValueKind.Object || data.EnumerateObject().Any(p => p.Name != "roles") || data.EnumerateObject().Count() > 1)
        { throw new InvalidOperationException("refused: fleet.roles: send an empty object to read, or { roles } to save the whole catalog"); }
        if (data.TryGetProperty("roles", out var roles))
        {
            if (FleetRoleCatalog.Problem(roles) is { } problem) { throw new InvalidOperationException("refused: " + problem); }
            try
            {
                HostConfigFile.Patch(folder, null, null, fleetRoles: JsonNode.Parse(roles.GetRawText()), check: (_, text) =>
                {
                    if (FleetRoleCatalog.Parse(text).Problem is { } saved) { throw new InvalidOperationException("refused: the catalog would not read back: " + saved); }
                    authorizeChange();
                });
            }
            catch (IOException) { throw new InvalidOperationException("refused: config.json is being changed elsewhere or could not be written; try again"); }
            catch (UnauthorizedAccessException) { throw new InvalidOperationException("refused: config.json could not be written"); }
            log($"local pipe: {HostOps.FleetRoles} changed by the local app ({roles.EnumerateObject().Count()} roles)");
        }
        return Read(folder);
    }

    // The catalog as config.json holds it, even when it would not load, so the person can see and mend it.
    static object Read(string folder)
    {
        var (_, problem) = FleetRoleCatalog.Current(folder);
        if (problem is not null && !problem.StartsWith("fleet.roles", StringComparison.Ordinal))
        { throw new InvalidOperationException("refused: fix the host configuration first: " + problem); }
        try
        {
            using var doc = JsonDocument.Parse(File.ReadAllText(Path.Combine(folder, HostSettings.FileName)), HostSettings.Options);
            if (doc.RootElement.TryGetProperty("fleet", out var fleet) && fleet.ValueKind == JsonValueKind.Object && fleet.TryGetProperty("roles", out var roles))
            { return new { roles = roles.Clone(), problem }; }
        }
        catch (Exception e) when (e is FileNotFoundException or DirectoryNotFoundException) { }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException)
        { throw new InvalidOperationException("refused: config.json could not be read"); }
        return new { roles = new JsonObject(), problem };
    }
}
