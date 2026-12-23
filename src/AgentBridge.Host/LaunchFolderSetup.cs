using System.Security.Cryptography;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Text.Json.Nodes;
using AgentBridge.Host.Delivery.Launch;
using AgentBridge.Protocol;

namespace AgentBridge.Host;

internal static class LaunchFolderSetup
{
    internal sealed record Preview(string Path, string Baseline);

    internal static Preview Describe(string folder, LaunchConfig running, Func<string, bool> system)
    {
        var (settings, problem) = HostSettings.Load(folder);
        if (problem is not null || settings.LaunchProblems.Count > 0
            || JsonSerializer.Serialize(settings.Launch, ProtocolJson.Options) != JsonSerializer.Serialize(running, ProtocolJson.Options))
        { throw new InvalidOperationException("Launch settings changed or are unreadable. Restart the host before setup."); }
        if (running.WorktreeRoot != running.WorktreeRoot.Trim()
            || running.WorktreeRoot.Split(['\\', '/']).Any(p => p is "." or ".." || p.EndsWith(' ') || p.EndsWith('.')))
        { throw new InvalidOperationException("The worktree parent cannot use path aliases."); }
        var path = Folders.Expand(running.WorktreeRoot) ?? throw new InvalidOperationException("The worktree parent is not an absolute folder.");
        Check(path, system);
        var file = System.IO.Path.Combine(folder, HostSettings.FileName);
        return new(path, Convert.ToHexString(SHA256.HashData(File.Exists(file) ? File.ReadAllBytes(file) : [])));
    }

    internal static void Check(string path, Func<string, bool> system)
    {
        if (!System.IO.Path.IsPathFullyQualified(path) || path.StartsWith(@"\\", StringComparison.Ordinal)
            || path.Contains('~') || path.Skip(2).Contains(':') || path.Any(c => char.IsControl(c) || char.GetUnicodeCategory(c) == System.Globalization.UnicodeCategory.Format) || !WorkspaceApproval.IsLocalFixed(path)
            || Folders.Same(path, System.IO.Path.GetPathRoot(path)!)
            || Folders.Same(path, Environment.GetFolderPath(Environment.SpecialFolder.UserProfile)) || system(path))
        { throw new InvalidOperationException("The launch folder must be a non-system folder below your profile or another local folder, never a profile or drive root."); }
        if (OperatingSystem.IsWindows())
        {
            var target = new char[1024];
            if (QueryDosDeviceW(System.IO.Path.GetPathRoot(path)!.TrimEnd('\\'), target, target.Length) == 0
                || !new string(target).StartsWith(@"\Device\", StringComparison.Ordinal))
            { throw new InvalidOperationException("The launch folder cannot use a drive alias."); }
        }
        for (var dir = new DirectoryInfo(path); dir is not null; dir = dir.Parent)
        {
            if (dir.LinkTarget is not null || dir.Exists && (dir.Attributes & FileAttributes.ReparsePoint) != 0)
            { throw new InvalidOperationException("The launch folder cannot contain links or reparse points."); }
        }

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        static extern uint QueryDosDeviceW(string device, [Out] char[] target, int length);
    }

    internal static WorkspaceConfig Approve(string folder, Preview confirmed, LaunchConfig running, Func<string, bool> system)
    {
        using var held = HostConfigFile.Lock(folder);
        if (Describe(folder, running, system) != confirmed) { throw new InvalidOperationException("Launch settings changed. Confirm the folder again."); }
        var file = System.IO.Path.Combine(folder, HostSettings.FileName);
        var root = ConfigCommands.Read(file);
        var launch = ConfigCommands.Object(root, "launch");
        var entries = launch["workspaces"] as JsonArray ?? [];
        var existing = running.Workspaces.FirstOrDefault(w => Folders.Same(w.Path, confirmed.Path));
        if (existing?.Isolate == true) { throw new InvalidOperationException("The launch folder itself cannot be an isolated workspace."); }
        var workspace = existing ?? new WorkspaceConfig("Slipgates", confirmed.Path, false);
        if (existing is null)
        {
            if (entries.Count >= LaunchProtocol.MaxWorkspaces || running.Workspaces.Any(w => w.Label == workspace.Label))
            { throw new InvalidOperationException("The Slipgates workspace name or workspace limit prevents setup."); }
            entries.Add(new JsonObject { ["path"] = workspace.Path, ["label"] = workspace.Label });
        }
        launch["workspaces"] = entries;
        launch["defaultWorkspace"] = workspace.Label;
        var created = !Directory.Exists(confirmed.Path);
        Directory.CreateDirectory(confirmed.Path);
        var saved = false;
        try { Check(confirmed.Path, system); saved = ConfigCommands.Save(file, root, new StringWriter()); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        { throw new InvalidOperationException("The host could not save its launch settings.", error); }
        // A folder this approval created is removed again when the settings naming it were not saved (#5156).
        finally { if (!saved && created) { try { if (!Directory.EnumerateFileSystemEntries(confirmed.Path).Any()) { Directory.Delete(confirmed.Path); } } catch (IOException) { } catch (UnauthorizedAccessException) { } } }
        if (!saved) { throw new InvalidOperationException("The host could not save its launch settings."); }
        return workspace;
    }
}
