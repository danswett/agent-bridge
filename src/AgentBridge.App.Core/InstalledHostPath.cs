using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using Microsoft.Win32;

namespace AgentBridge.App.Core;

public enum UserPathKind { Plain, Expandable, Unsupported }

public interface IUserPath
{
    (string? Value, UserPathKind Kind) Read();
    void Write(string? value, UserPathKind kind);
    void Notify();
}

public sealed class InstalledHostPath(string directory, IUserPath storage, bool portable = false)
{
    public void Set(bool installed)
    {
        if (portable) { return; }
        var (entries, kind) = Entries();
        var matches = entries.Count(Owned);
        if (installed && matches == 1)
        {
            // Retry a previous notification failure without rewriting the value.
            storage.Notify();
            return;
        }
        if (!installed && matches == 0) { return; }
        var kept = entries.Where(entry => !Owned(entry));
        var after = string.Join(';', installed ? kept.Append(directory) : kept);
        storage.Write(after.Length == 0 ? null : after, kind);
        storage.Notify();
    }

    // #6842: this installation's entry moves from legacy current to this directory, in its place; every other entry and
    // their order are kept. Without a current entry it is Set, so a second run writes nothing.
    void Follow(InstalledHostPath legacy)
    {
        if (portable) { return; }
        var (entries, kind) = Entries();
        if (!entries.Any(legacy.Owned)) { Set(true); return; }
        var placed = entries.Any(Owned);
        var after = new List<string>();
        foreach (var entry in entries)
        {
            if (!legacy.Owned(entry)) { after.Add(entry); }
            else if (!placed) { after.Add(directory); placed = true; }
        }
        storage.Write(string.Join(';', after), kind);
        storage.Notify();
    }

    (string[] Entries, UserPathKind Kind) Entries()
    {
        var (before, kind) = storage.Read();
        if (kind is not (UserPathKind.Plain or UserPathKind.Expandable))
        {
            throw new InvalidOperationException("The user PATH is not a string value; it was left unchanged.");
        }
        return (string.IsNullOrEmpty(before) ? [] : before.Split(';'), kind);
    }

    bool Owned(string entry) =>
        string.Equals(Normalize(entry), Normalize(directory), StringComparison.OrdinalIgnoreCase);

    static string Normalize(string entry) =>
        Environment.ExpandEnvironmentVariables(entry.Trim().Trim('"')).Replace('/', '\\').TrimEnd('\\');

    // The commands the entry serves; it moves to the root only once the root holds every one of them.
    static readonly string[] Commands = ["agent-bridge-host.exe", "agent-bridge-hostw.exe"];

    // The installation's entry: legacy current until the root holds every command current served (slot migration's stable
    // aliases), then the root itself, moved there in place. Uninstalling removes either.
    public static void ForRoot(string root, IUserPath storage, bool installed, bool portable, Action<string>? log = null)
    {
        var current = new InstalledHostPath(Path.Combine(root, "current"), storage, portable);
        var stable = new InstalledHostPath(root, storage, portable);
        if (!installed) { current.Set(false); stable.Set(false); return; }
        var missing = Commands.Where(command => !File.Exists(Path.Combine(root, command))).ToArray();
        if (missing.Length == 0) { stable.Follow(current); return; }
        if (missing.Length < Commands.Length && !portable)
        {
            log?.Invoke($"PATH entry left on current: the install root has no {string.Join(", ", missing)}");
        }
        current.Set(true);
    }

    [SupportedOSPlatform("windows")]
    public static void SetForUser(string root, bool installed, bool portable, Action<string>? log = null) =>
        ForRoot(root, new WindowsUserPath(), installed, portable, log);

    [SupportedOSPlatform("windows")]
    sealed class WindowsUserPath : IUserPath
    {
        public (string? Value, UserPathKind Kind) Read()
        {
            using var environment = Registry.CurrentUser.OpenSubKey("Environment");
            var value = environment?.GetValue("Path", null, RegistryValueOptions.DoNotExpandEnvironmentNames);
            if (value is null) { return (null, UserPathKind.Expandable); }
            if (value is not string text)
            {
                throw new InvalidOperationException("The user PATH is not a string value; it was left unchanged.");
            }
            return (text, environment!.GetValueKind("Path") switch
            {
                RegistryValueKind.String => UserPathKind.Plain,
                RegistryValueKind.ExpandString => UserPathKind.Expandable,
                _ => UserPathKind.Unsupported
            });
        }

        public void Write(string? value, UserPathKind kind)
        {
            if (value is null)
            {
                using var environment = Registry.CurrentUser.OpenSubKey("Environment", writable: true);
                environment?.DeleteValue("Path", throwOnMissingValue: false);
            }
            else
            {
                using var environment = Registry.CurrentUser.CreateSubKey("Environment");
                environment.SetValue("Path", value,
                    kind == UserPathKind.Expandable ? RegistryValueKind.ExpandString : RegistryValueKind.String);
            }
        }

        public void Notify()
        {
            if (SendMessageTimeout(new IntPtr(0xffff), 0x001a, IntPtr.Zero, "Environment", 0x0002, 1000, out _) == IntPtr.Zero)
            {
                throw new Win32Exception(Marshal.GetLastWin32Error(), "The user PATH was saved, but Windows could not be notified.");
            }
        }
    }

    [DllImport("user32.dll", EntryPoint = "SendMessageTimeoutW", CharSet = CharSet.Unicode, SetLastError = true)]
    static extern IntPtr SendMessageTimeout(IntPtr window, uint message, IntPtr wParam, string lParam,
        uint flags, uint timeout, out IntPtr result);
}
