using System.Text.Json;

namespace AgentBridge.Host.Core.Usage;

// A host publishes this only when refresh-capable probes run outside the installation,
// with their input and account lease in a copied runtime's custody, not the host's.
public static class InstallationProbeOwnership
{
    sealed record Owner(int Version, string Installation, string Profile, long StartedTicks);

    static string FileName(string root, int pid) => Path.Combine(root, "usage-probes", "owners", $"{pid}.json");
    static string Canonical(string path) => Path.TrimEndingDirectorySeparator(UsageProbes.Physical(path));
    static StringComparison Comparison => OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;

    public static bool MatchesProfile(string recorded, string candidate) => string.Equals(Canonical(recorded), Canonical(candidate), Comparison);

    public static void Register(string root, string installation, string profile, int pid, DateTimeOffset started)
    {
        var path = FileName(root, pid);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            File.WriteAllText(temporary, JsonSerializer.Serialize(new Owner(1, Canonical(installation), Canonical(profile), started.UtcTicks)));
            File.Move(temporary, path, overwrite: true);
        }
        finally { File.Delete(temporary); }
    }

    public static string? Profile(string root, string installation, int pid, DateTimeOffset? started, Action<string> log)
    {
        if (started is null) { return null; }
        try
        {
            using var input = File.OpenRead(FileName(root, pid));
            if (input.Length > 4096) { log($"update: probe ownership for pid {pid} is oversized"); return null; }
            var owner = JsonSerializer.Deserialize<Owner>(input);
            return owner is { Version: 1 } && owner.StartedTicks == started.Value.UtcTicks
                && !string.IsNullOrWhiteSpace(owner.Installation) && !string.IsNullOrWhiteSpace(owner.Profile)
                && string.Equals(Canonical(owner.Installation), Canonical(installation), Comparison)
                && string.Equals(Path.GetDirectoryName(Canonical(owner.Profile)), Canonical(root), Comparison)
                ? Canonical(owner.Profile) : null;
        }
        catch (FileNotFoundException) { return null; }
        catch (DirectoryNotFoundException) { return null; }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException or ArgumentException or NotSupportedException)
        {
            log($"update: probe ownership for pid {pid} unreadable ({e.GetType().Name})");
            return null;
        }
    }
}
