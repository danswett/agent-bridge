using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

namespace AgentBridge.Host.Core.Updates;

// Slot pruning (update-coordinator.md) keeps every slot an agent's MCP registration still runs. Claude's and Codex's are
// written only at setup, so they can name a slot long gone from the pointer; each host pins what its profile's configs
// name at serve start, and nothing is pruned until a host has pinned once.
public static class SlotPins
{
    const string Folder = ".pins";
    static readonly Regex Named = new(@"slots[\\/]+([0-9]+\.[0-9]+\.[0-9]+(?:-[0-9a-z.-]+)?-[0-9a-f]{64})(?=[\\/""'])",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, TimeSpan.FromSeconds(2));

    // The install root of a slot payload (root\slots\<name>), or null when the host does not run from a slot.
    public static string? RootFor(string payload)
    {
        var parent = Path.GetDirectoryName(Path.TrimEndingDirectorySeparator(Path.GetFullPath(payload)));
        return parent is not null && string.Equals(Path.GetFileName(parent), "slots", StringComparison.OrdinalIgnoreCase)
            ? Path.GetDirectoryName(parent) : null;
    }

    // The slots this profile's agent MCP configs name, replacing what it pinned before. Best effort; a config it cannot
    // read keeps the profile's earlier pins.
    public static void Pin(string root, string profile, IEnumerable<string> configs, Action<string> log)
    {
        try
        {
            var slots = Path.Combine(Path.GetFullPath(root), "slots");
            if (!Directory.Exists(slots)) { return; }
            var named = new SortedSet<string>(StringComparer.Ordinal);
            foreach (var config in configs.Where(File.Exists))
            {
                foreach (Match m in Named.Matches(File.ReadAllText(config))) { named.Add(m.Groups[1].Value.ToLowerInvariant()); }
            }
            var pins = Path.Combine(slots, Folder);
            NoLinks(pins);
            Directory.CreateDirectory(pins);
            var file = Path.Combine(pins, Convert.ToHexStringLower(SHA256.HashData(
                Encoding.UTF8.GetBytes(Path.GetFullPath(profile).ToLowerInvariant())))[..16] + ".txt");
            NoLinks(file);
            var temporary = file + "." + Guid.NewGuid().ToString("N") + ".tmp";
            File.WriteAllLines(temporary, named);
            File.Move(temporary, file, overwrite: true);
        }
        catch (Exception e) when (e is not (OutOfMemoryException or StackOverflowException))
        { log($"slot pins not written: {e.GetType().Name}: {e.Message}"); }
    }

    // The slots any profile pinned; null before any host has. Throws on a link so pruning fails closed.
    public static HashSet<string>? Pinned(string slots)
    {
        var pins = Path.Combine(slots, Folder);
        NoLinks(pins);
        if (!Directory.Exists(pins)) { return null; }
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var file in Directory.EnumerateFiles(pins, "*.txt"))
        {
            NoLinks(file);
            names.UnionWith(File.ReadAllLines(file).Where(line => line.Length > 0));
        }
        return names;
    }

    static void NoLinks(string path)
    {
        for (string? current = path; current is not null; current = Path.GetDirectoryName(current))
        {
            if (File.Exists(current) || Directory.Exists(current))
            {
                if ((File.GetAttributes(current) & FileAttributes.ReparsePoint) != 0)
                { throw new InvalidDataException($"Slot pins refuse reparse points: {current}"); }
            }
        }
    }
}
