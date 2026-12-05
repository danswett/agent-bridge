using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;

namespace AgentBridge.Quality;

internal static class Arm64Foreground
{
    [QualityCommand("arm64-foreground", """
          arm64-foreground
              Dismiss the hosted Windows Arm64 account popup and check foreground acquisition.

        """)]
    internal static int Command(IReadOnlyList<string> args, TextWriter output)
    {
        if (args.Count != 0 || !OperatingSystem.IsWindows())
            throw new ArgumentException("arm64-foreground takes no options and requires Windows.");
        return Run(new Desktop(), output);
    }

    internal sealed record Window(nint Handle, string Class, string Title, string Process)
    {
        public bool IsAccountPopup => Process.Equals("WWAHost", StringComparison.OrdinalIgnoreCase)
            && Class.Equals("Windows.UI.Core.CoreWindow", StringComparison.OrdinalIgnoreCase)
            && Title.Equals("Microsoft account", StringComparison.OrdinalIgnoreCase);
        public override string ToString() => $"@{{Handle={Handle}; Class={Class}; Title={Title}; Process={Process}}}";
    }

    internal interface IDesktop
    {
        Window Foreground();
        void ClosePopup(nint handle, TextWriter output);
        bool Probe(TextWriter output);
    }

    internal static int Run(IDesktop desktop, TextWriter output)
    {
        var before = desktop.Foreground();
        output.WriteLine($"foreground before: {before}");
        var popup = before.IsAccountPopup;
        if (popup) desktop.ClosePopup(before.Handle, output);
        else output.WriteLine("No Microsoft account popup; no dismissal input sent.");
        var after = desktop.Foreground();
        output.WriteLine($"foreground after: {after}");
        if (popup && after.Handle == before.Handle && after.IsAccountPopup)
            throw new InvalidOperationException($"Microsoft account popup still owns foreground after dismissal. foreground before: {before}; foreground after: {after}");
        var ok = desktop.Probe(output);
        if (popup && !ok)
            throw new InvalidOperationException($"Arm64 foreground probe failed after popup dismissal. foreground before: {before}; foreground after: {after}");
        if (!ok)
            output.WriteLine("WARNING: Foreground probe failed without the popup; continuing under the #2027 ruling, with native checks unchanged.");
        return 0;
    }

    internal sealed class Desktop : IDesktop
    {
        public Window Foreground()
        {
            var handle = GetForegroundWindow();
            var windowClass = new StringBuilder(256);
            var title = new StringBuilder(512);
            GetClassName(handle, windowClass, windowClass.Capacity);
            GetWindowText(handle, title, title.Capacity);
            GetWindowThreadProcessId(handle, out var pid);
            using var process = pid == 0 ? null : Process.GetProcessById(checked((int)pid));
            return new(handle, windowClass.ToString(), title.ToString(), process?.ProcessName ?? "none");
        }

        public void ClosePopup(nint handle, TextWriter output)
        {
            output.WriteLine($"WM_CLOSE posted={PostMessage(handle, 0x0010, 0, 0)}");
            Thread.Sleep(2000);
            keybd_event(0x5B, 0, 0, 0);
            keybd_event(0x44, 0, 0, 0);
            keybd_event(0x44, 0, 2, 0);
            keybd_event(0x5B, 0, 2, 0);
            Thread.Sleep(2000);
            keybd_event(0x1B, 0, 0, 0);
            keybd_event(0x1B, 0, 2, 0);
            Thread.Sleep(1000);
        }

        public bool Probe(TextWriter output)
        {
            // A native top-level probe keeps the quality CLI cross-platform without WinForms.
            var handle = CreateWindowEx(0, "STATIC", "Arm64 foreground probe", 0x00CF0000,
                unchecked((int)0x80000000), unchecked((int)0x80000000), 300, 300, 0, 0, 0, 0);
            if (handle == 0)
                throw new InvalidOperationException($"Cannot create Arm64 foreground probe (Win32 {Marshal.GetLastWin32Error()}).");
            try
            {
                ShowWindow(handle, 5);
                UpdateWindow(handle);
                Thread.Sleep(800);
                var ok = SetForegroundWindow(handle);
                Thread.Sleep(300);
                var actual = Foreground();
                output.WriteLine($"SetForegroundWindow={ok} foreground now: {actual} (probe HWND {handle})");
                return ok && actual.Handle == handle;
            }
            finally { DestroyWindow(handle); }
        }

        [DllImport("user32.dll")] static extern nint GetForegroundWindow();
        [DllImport("user32.dll")] static extern bool SetForegroundWindow(nint handle);
        [DllImport("user32.dll")] static extern uint GetWindowThreadProcessId(nint handle, out uint pid);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern int GetClassName(nint handle, StringBuilder text, int length);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern int GetWindowText(nint handle, StringBuilder text, int length);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern bool PostMessage(nint handle, uint message, nint w, nint l);
        [DllImport("user32.dll")] static extern void keybd_event(byte key, byte scan, uint flags, nuint extra);
        [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        static extern nint CreateWindowEx(uint exStyle, string windowClass, string title, uint style, int x, int y, int width, int height, nint parent, nint menu, nint instance, nint parameter);
        [DllImport("user32.dll")] static extern bool ShowWindow(nint handle, int command);
        [DllImport("user32.dll")] static extern bool UpdateWindow(nint handle);
        [DllImport("user32.dll")] static extern bool DestroyWindow(nint handle);
    }
}
