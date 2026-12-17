using System.Reflection;
using AgentBridge.Protocol;

namespace AgentBridge.Host.Fleet;

internal sealed record FleetHostBuild(string? HostVersion, string MinimumHostVersion, string Status)
{
    internal static string LocalVersion => typeof(SessionService).Assembly
        .GetCustomAttribute<AssemblyInformationalVersionAttribute>()!.InformationalVersion.Split('+')[0];

    internal static bool LocalDev => !typeof(SessionService).Assembly.GetCustomAttributes<AssemblyMetadataAttribute>()
        .Any(a => a.Key == "AgentBridgeRelease" && a.Value == "true");
    internal static string LocalMinimum => Minimum(LocalVersion);
    // This host's process architecture in the roster's words (MachineHealth.HostArch); null for any other.
    internal static string? LocalArch => System.Runtime.InteropServices.RuntimeInformation.ProcessArchitecture switch
    {
        System.Runtime.InteropServices.Architecture.X64 => "x64",
        System.Runtime.InteropServices.Architecture.Arm64 => "arm64",
        System.Runtime.InteropServices.Architecture.X86 => "x86",
        _ => null,
    };
    internal static string Minimum(string hostVersion, bool? localDev = null) =>
        (localDev ?? LocalDev) ? "unknown" : Minimum(hostVersion, LocalVersion);

    internal static string Minimum(string hostVersion, string localVersion)
    {
        if (Numeric(hostVersion) is not { } remote || Numeric(localVersion) is not { } local)
        { throw new InvalidDataException("invalid minimum host build"); }
        // A numeric tie must not let a prerelease become the minimum: Read ranks it below the stable release.
        return local > remote || local == remote && Prerelease(hostVersion) && !Prerelease(localVersion) ? localVersion : hostVersion;
    }

    internal static FleetHostBuild Read(MachineHealth? health, string minimum, DateTimeOffset now)
    {
        var observed = health?.Fresh(now)?.HostVersion?.Value;
        if (minimum == "unknown") { return new(observed, minimum, "unknown"); }
        if (Numeric(minimum) is not { } required) { throw new InvalidDataException("invalid minimum host build"); }
        if (observed is null || Numeric(observed) is not { } version) { return new(null, minimum, "unknown"); }
        var old = version < required || version == required && Prerelease(observed) && !Prerelease(minimum);
        return new(observed, minimum, old ? "outdated" : "compatible");
    }

    internal static FleetHostBuild Read(FleetMachine machine, string minimum, DateTimeOffset now) =>
        Read(machine.Online && machine.HasRegistryRecord && machine.Order is { } order
            && (order.At - now).Duration() <= MachineHealth.LiveWindow ? machine.Health : null, minimum, now);

    internal string Warning(string host) => $"{host} build {HostVersion ?? "unknown"}; minimum={MinimumHostVersion}; {Status}";

    static bool Prerelease(string value) => value.Split('+')[0].Contains('-');

    internal static Version? Numeric(string value)
    {
        if (!MachineHealth.IsVersion(value) || !Version.TryParse(value.Split('-', '+')[0], out var version)) { return null; }
        return new(version.Major, version.Minor, version.Build, Math.Max(0, version.Revision));
    }
}
