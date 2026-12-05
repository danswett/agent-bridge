using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using System.Text.Json.Nodes;
using AgentBridge.HomeAssistant;
using AgentBridge.Host;
using AgentBridge.Host.Core.Launch;
using AgentBridge.Host.Core.Watch;
using AgentBridge.Host.Delivery.Launch;
using AgentBridge.Host.Lite;
using AgentBridge.Host.Mcp;
using AgentBridge.Host.Reaping;
using AgentBridge.Host.Supervision;
using Xunit;

public sealed class HostDecisionBoundaryTests
{
    const BindingFlags Declared = BindingFlags.Public | BindingFlags.NonPublic |
        BindingFlags.Static | BindingFlags.Instance | BindingFlags.DeclaredOnly;

    // Consumer entry points, not command-side authorization or background fact producers.
    static readonly Type[] Consumers =
    [
        typeof(FleetEndCommands), typeof(StopCommands), typeof(SendCommands),
        typeof(SessionReaperHost), typeof(SessionReaperService), typeof(SessionReaperPolicy),
        typeof(SessionWatchLoop), typeof(SessionWatch), typeof(StaleSessionPolicy),
        typeof(BusyQueueWatcher),
    ];

    static readonly HashSet<Type> Forbidden =
    [
        typeof(IHomeAssistant), typeof(HomeAssistantClient),
        typeof(AgentBridge.Host.Shadow.IDaemonHomeAssistant),
        typeof(AgentBridge.Host.Shadow.DaemonHaReader),
        typeof(AgentBridge.Host.Shadow.CachedDaemonHomeAssistant),
        typeof(AgentBridge.Host.Shadow.HomeAssistantAccess),
        typeof(ILiteLaunches), typeof(LiteLaunchLog), typeof(LaunchOwnerLog),
        typeof(McpTools.LaunchLedger), typeof(LaunchStatusLedger), typeof(LaunchRequestStore),
    ];

    static readonly Dictionary<short, OpCode> Opcodes = typeof(OpCodes).GetFields()
        .Where(field => field.FieldType == typeof(OpCode))
        .Select(field => (OpCode)field.GetValue(null)!)
        .ToDictionary(op => op.Value);

    [Fact]
    public void End_reaper_send_and_watch_adapters_cannot_reach_HA_or_a_local_launch_ledger()
    {
        var roots = Consumers.SelectMany(Methods);
        var findings = ForbiddenReads(roots);
        if (findings.Count != 0) { Assert.Fail("Forbidden decision dependencies:\n" + string.Join("\n", findings)); }
    }

    [Theory]
    [InlineData(nameof(HaRead), nameof(IHomeAssistant))]
    [InlineData(nameof(LedgerReadAfterAwait), nameof(McpTools.LaunchLedger))]
    [InlineData(nameof(StatusLedgerRead), nameof(LaunchStatusLedger))]
    [InlineData(nameof(RequestLedgerRead), nameof(LaunchRequestStore))]
    [InlineData(nameof(GenericHaDependency), nameof(IHomeAssistant))]
    [InlineData(nameof(StaticLedgerRead), nameof(McpTools.LaunchLedger))]
    [InlineData(nameof(RawLedgerRead), "lite-launches.bin")]
    public void Restoring_a_forbidden_read_through_a_helper_or_async_body_is_detected(string method, string evidence)
    {
        var root = typeof(HostDecisionBoundaryTests).GetMethod(method, Declared)!;
        Assert.Contains(ForbiddenReads([root], fixtures: true), finding => finding.Contains(evidence, StringComparison.Ordinal));
    }

    // These are inspected, never executed: no HA connection or host/user file is opened.
    static Task<HaState?> HaRead(IHomeAssistant ha) => ha.GetStateAsync("sensor.fixture");
    static async Task<JsonObject> LedgerReadAfterAwait(McpTools.LaunchLedger ledger)
    {
        await Task.Yield();
        return LedgerHelper(ledger);
    }
    static JsonObject LedgerHelper(McpTools.LaunchLedger ledger) => ledger.Read("fixture");
    static IReadOnlyList<LaunchStatus> StatusLedgerRead(LaunchStatusLedger ledger) => ledger.Read();
    static object? RequestLedgerRead() => LaunchRequestStore.Open("fixture", TimeProvider.System).Store;
    static IHomeAssistant GenericHaDependency() => Fact<IHomeAssistant>();
    static T Fact<T>() => default!;
    static JsonObject StaticLedgerRead() => StaticLedger.Read();
    static class StaticLedger
    {
        static readonly JsonObject Result = new McpTools.LaunchLedger().Read("fixture");
        public static JsonObject Read() => Result;
    }
    static string RawLedgerRead() => File.ReadAllText(Path.Combine("fixture", "lite-launches.bin"));

    static IEnumerable<MethodBase> Methods(Type type) =>
        type.GetMethods(Declared).Cast<MethodBase>().Concat(type.GetConstructors(Declared));

    static IReadOnlyList<string> ForbiddenReads(IEnumerable<MethodBase> roots, bool fixtures = false)
    {
        var pending = new Queue<(MethodBase Method, string Chain)>(
            roots.Select(method => (method, $"{method.DeclaringType?.FullName}.{method.Name}")));
        var visited = new HashSet<MethodBase>();
        var findings = new List<string>();
        var assemblies = Consumers.Select(type => type.Assembly).ToHashSet();
        assemblies.Add(typeof(AgentBridge.Host.Delivery.StopService).Assembly);
        assemblies.Add(typeof(IHomeAssistant).Assembly);
        if (fixtures) { assemblies.Add(typeof(HostDecisionBoundaryTests).Assembly); }
        while (pending.TryDequeue(out var next))
        {
            var (method, chain) = next;
            if (!visited.Add(method)) { continue; }
            if (method.DeclaringType?.TypeInitializer is { } initializer) { Enqueue(initializer); }
            // Async/iterator entry methods only construct the compiler-generated body.
            if (method.GetCustomAttribute<StateMachineAttribute>() is { } state)
            {
                foreach (var body in Methods(state.StateMachineType)) { Enqueue(body); }
            }
            var bytes = method.GetMethodBody()?.GetILAsByteArray();
            if (bytes is null) { continue; }
            for (var at = 0; at < bytes.Length;)
            {
                var offset = at;
                short code = bytes[at++];
                if (code == 0xfe) { code = (short)(0xfe00 | bytes[at++]); }
                var op = Opcodes[code];
                var size = OperandSize(op.OperandType, bytes, at);
                if (op.OperandType is OperandType.InlineMethod or OperandType.InlineField or
                    OperandType.InlineType or OperandType.InlineTok)
                {
                    var member = method.Module.ResolveMember(BitConverter.ToInt32(bytes, at),
                        method.DeclaringType?.GetGenericArguments(),
                        method.IsGenericMethod ? method.GetGenericArguments() : null)!;
                    var owner = member is Type type ? type : member.DeclaringType;
                    var types = owner is null ? Enumerable.Empty<Type>() : new[] { owner };
                    if (member is MethodInfo { IsGenericMethod: true } generic)
                    { types = types.Concat(generic.GetGenericArguments()); }
                    if (types.Any(ForbiddenType))
                    {
                        findings.Add($"{chain} IL_{offset:x4} -> {owner?.FullName}.{member}");
                    }
                    else if (member is MethodBase called && assemblies.Contains(called.Module.Assembly))
                    {
                        Enqueue(called);
                    }
                }
                else if (op.OperandType == OperandType.InlineString)
                {
                    var value = method.Module.ResolveString(BitConverter.ToInt32(bytes, at));
                    if (value.Contains("/api/states", StringComparison.OrdinalIgnoreCase) ||
                        value.Contains("lite-launches.bin", StringComparison.OrdinalIgnoreCase) ||
                        value.Contains("launch-owners.bin", StringComparison.OrdinalIgnoreCase) ||
                        value.Contains("launch-requests.json", StringComparison.OrdinalIgnoreCase) ||
                        value.Contains("launched-sessions.txt", StringComparison.OrdinalIgnoreCase))
                    {
                        findings.Add($"{chain} IL_{offset:x4} -> {value}");
                    }
                }
                at += size;
            }
            void Enqueue(MethodBase called) => pending.Enqueue((called,
                $"{chain} -> {called.DeclaringType?.FullName}.{called.Name}"));
        }
        return findings;
    }

    static bool ForbiddenType(Type type) => Forbidden.Contains(type) ||
        type.HasElementType && ForbiddenType(type.GetElementType()!) ||
        type.IsGenericType && type.GetGenericArguments().Any(ForbiddenType);

    static int OperandSize(OperandType type, byte[] bytes, int at) => type switch
    {
        OperandType.InlineNone => 0,
        OperandType.ShortInlineBrTarget or OperandType.ShortInlineI or OperandType.ShortInlineVar => 1,
        OperandType.InlineVar => 2,
        OperandType.InlineBrTarget or OperandType.InlineField or OperandType.InlineI or OperandType.InlineMethod or
            OperandType.InlineSig or OperandType.InlineString or OperandType.InlineTok or OperandType.InlineType or
            OperandType.ShortInlineR => 4,
        OperandType.InlineI8 or OperandType.InlineR => 8,
        OperandType.InlineSwitch => checked(4 + 4 * BitConverter.ToInt32(bytes, at)),
        _ => throw new InvalidDataException($"Unsupported IL operand: {type}"),
    };
}
