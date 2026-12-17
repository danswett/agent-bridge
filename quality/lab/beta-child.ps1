#Requires -Version 7
$ErrorActionPreference = 'Stop'
# The non-inherited job handle lives until this wrapper exits, ending even orphaned descendants.
Add-Type @'
using System.Runtime.InteropServices;
public static class BetaProcessJob
{
    [StructLayout(LayoutKind.Explicit, Size = 144)] struct Limits { [FieldOffset(16)] public uint Flags; }
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)] static extern nint CreateJobObjectW(nint attributes, string name);
    [DllImport("kernel32.dll", SetLastError = true)] static extern bool SetInformationJobObject(nint job, int kind, ref Limits limits, uint size);
    [DllImport("kernel32.dll", SetLastError = true)] static extern bool AssignProcessToJobObject(nint job, nint process);
    public static void Enter()
    {
        var job = CreateJobObjectW(0, null);
        var limits = new Limits { Flags = 0x2000 };
        if (job == 0 || !SetInformationJobObject(job, 9, ref limits, 144) || !AssignProcessToJobObject(job, -1))
        { throw new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error()); }
    }
}
'@
[BetaProcessJob]::Enter()
$command = $env:BETA_CHILD_COMMAND | ConvertFrom-Json; $arguments = @($command.Arguments); $env:BETA_CHILD_COMMAND = $null
& $command.File @arguments
exit $LASTEXITCODE
