using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using AgentBridge.Host;
using AgentBridge.Host.Delivery;
using AgentBridge.Host.Delivery.Launch;
using AgentBridge.Host.Delivery.Windows;
using Xunit;

public sealed class InjectorArchitectureTests
{
    const BindingFlags Declared = BindingFlags.Public | BindingFlags.NonPublic |
        BindingFlags.Static | BindingFlags.Instance | BindingFlags.DeclaredOnly;

    static readonly MethodInfo PlanInjection = typeof(IConsoleInjector).GetMethod(nameof(IConsoleInjector.InjectAsync),
        [typeof(int), typeof(KeyPlan), typeof(CancellationToken)])!;

    static readonly MethodInfo[] ReadOnly =
    [
        typeof(IConsoleInjector).GetMethod(nameof(IConsoleInjector.ReadScreenAsync), [typeof(int), typeof(CancellationToken)])!,
        typeof(IConsoleInjector).GetMethod(nameof(IConsoleInjector.WidenAsync),
            [typeof(int), typeof(DateTimeOffset), typeof(int), typeof(CancellationToken)])!,
        typeof(IConsoleInjector).GetMethod(nameof(IConsoleInjector.SizeForLaunchAsync),
            [typeof(int), typeof(DateTimeOffset), typeof(int), typeof(CancellationToken)])!,
        // --identity reads the console title and sends no keys.
        typeof(WorkerInjector).GetMethod(nameof(WorkerInjector.CaptureIdentityAsync), Declared,
            [typeof(int), typeof(DateTimeOffset), typeof(CancellationToken)])!,
    ];

    // Production injector constructors only wire dependencies; none takes or types a plan.
    static readonly ConstructorInfo[] InjectorConstructors =
    [
        Constructor(typeof(WorkerInjector), typeof(string), typeof(Action<string>)),
        Constructor(typeof(GateTrackedInjector), typeof(IConsoleInjector), typeof(DeliveryGate)),
        Constructor(typeof(HostSettings).Assembly.GetType("NoScreens", throwOnError: true)!),
    ];

    static ConstructorInfo Constructor(Type type, params Type[] parameters) =>
        type.GetConstructor(Declared & ~BindingFlags.Static, parameters)
        ?? throw new InvalidOperationException($"{type} has no constructor ({string.Join(", ", parameters.Select(p => p.Name))})");

    // Ratchet counts down as calls disappear; never grow these budgets to admit a new path.
    static readonly (string Caller, int Sites, string Removal)[] KnownOffenders =
    [
        (typeof(ReplyService).FullName!, 10, "https://github.com/danswett/agent-bridge/issues/6337"),
        // This base's lane delegates to ReplyService; LiteReplyGate has no direct injector call.
        ("AgentBridge.Host.Lite.LiteReplyGate", 0, "https://github.com/danswett/agent-bridge/issues/6307"),
        (typeof(AnswerService).FullName!, 1, "https://github.com/danswett/agent-bridge/issues/6338"),
        (typeof(LaunchService).FullName!, 2, "https://github.com/danswett/agent-bridge/issues/6338"),
    ];

    static readonly Dictionary<short, OpCode> Opcodes = typeof(OpCodes).GetFields()
        .Where(field => field.FieldType == typeof(OpCode))
        .Select(field => (OpCode)field.GetValue(null)!)
        .ToDictionary(op => op.Value);

    sealed record Call(MethodBase Caller, MethodBase Target, int Offset)
    {
        public Type Owner
        {
            get
            {
                var type = Caller.DeclaringType!;
                while (type.Name.StartsWith('<') && type.DeclaringType is { } parent)
                { type = parent; }
                return type;
            }
        }

        public string Method => Owner.GetMethods(Declared).FirstOrDefault(method =>
            method.GetCustomAttribute<AsyncStateMachineAttribute>()?.StateMachineType == Caller.DeclaringType)?.Name
            ?? Caller.Name;

        public override string ToString() =>
            $"{Owner.FullName}.{Method} IL_{Offset:x4} -> {Target.DeclaringType?.FullName}.{Target.Name}";
    }

    [Fact]
    public void Only_the_composer_guard_and_tracked_legacy_paths_may_call_the_injector()
    {
        var calls = ProductionAssemblies().SelectMany(assembly => assembly.GetTypes())
            .SelectMany(InjectionCalls).ToArray();
        var unexpected = Unexpected(calls).ToArray();
        Assert.True(unexpected.Length == 0, string.Join("\n", unexpected));
        foreach (var (caller, sites, removal) in KnownOffenders)
        {
            var actual = calls.Count(call => LegacyOwner(call, caller));
            Assert.True(actual == sites,
                $"{caller}: {actual} injector sites, budget {sites}. Shrink/remove the entry via {removal}; new sites are forbidden.");
        }
    }

    // Reflection (Activator) can reach an injector constructor without a newobj, so new implementations are pinned too.
    [Fact]
    public void Only_the_known_injectors_implement_the_injector_interface()
    {
        var injectors = ProductionAssemblies().SelectMany(assembly => assembly.GetTypes())
            .Where(type => type != typeof(IConsoleInjector) && typeof(IConsoleInjector).IsAssignableFrom(type))
            .Select(type => type.FullName).Order();
        Assert.Equal(InjectorConstructors.Select(constructor => constructor.DeclaringType!.FullName).Order(), injectors);
    }

    [Theory]
    [InlineData(typeof(FakeOffender))]
    [InlineData(typeof(FakeAsyncOffender))]
    [InlineData(typeof(FakeLambdaOffender))]
    [InlineData(typeof(FakeDelegateOffender))]
    [InlineData(typeof(FakeWorkerOffender))]
    [InlineData(typeof(FakeTrackedOffender))]
    [InlineData(typeof(FakeNewApiOffender))]
    [InlineData(typeof(FakeInternalApiOffender))]
    [InlineData(typeof(Lookalikes.ReplyService))]
    [InlineData(typeof(FakeConstructorOffender))]
    [InlineData(typeof(FakeSecondInterfaceOffender))]
    public void A_new_body_injector_outside_the_allow_list_is_rejected(Type offender)
    {
        var findings = Unexpected(TypesWithin(offender).SelectMany(InjectionCalls)).ToArray();
        Assert.Single(findings);
        Assert.Contains(offender.FullName!, findings[0], StringComparison.Ordinal);
    }

    [Fact]
    public void Reading_a_screen_does_not_count_as_typing()
        => Assert.Empty(TypesWithin(typeof(FakeScreenReader)).SelectMany(InjectionCalls));

    [Theory]
    [InlineData(typeof(GateTrackedInjector), nameof(IConsoleInjector.InjectAsync))]
    [InlineData(typeof(StopService), "EndProcessAsync")]
    public void Exempt_callers_cannot_switch_to_a_string_typing_api(Type owner, string method)
    {
        var call = Assert.Single(InjectionCalls(typeof(FakeStringApiOffender)));
        Assert.Empty(PlanSources(TypesWithin(typeof(FakeStringApiOffender))));
        // Retain the fixture's real IL target but place it at each exempt production caller.
        call = call with { Caller = owner.GetMethod(method, Declared)! };
        Assert.Single(Unexpected([call]));
    }

    [Theory]
    [InlineData(nameof(IConsoleInjector.ReadScreenAsync))]
    [InlineData(nameof(IConsoleInjector.WidenAsync))]
    [InlineData(nameof(IConsoleInjector.SizeForLaunchAsync))]
    public void A_typing_overload_cannot_inherit_a_read_only_exemption(string method) =>
        Assert.Single(InjectionCalls(typeof(FakeReadOnlyOverloads)), call => call.Method == method);

    [Fact]
    public void The_legacy_body_callers_are_rejected_without_their_temporary_allowances()
    {
        var calls = ProductionAssemblies().SelectMany(assembly => assembly.GetTypes()).SelectMany(InjectionCalls);
        var findings = Unexpected(calls, allowKnown: false).ToArray();
        foreach (var (caller, sites, _) in KnownOffenders.Where(entry => entry.Sites > 0))
        { Assert.Equal(sites, findings.Count(finding => finding.StartsWith(caller + ".", StringComparison.Ordinal))); }
    }

    [Fact]
    public void The_tracking_wrapper_only_forwards_the_supplied_plan()
    {
        var types = TypesWithin(typeof(GateTrackedInjector)).ToArray();
        var call = Assert.Single(types.SelectMany(InjectionCalls));
        Assert.Equal(nameof(IConsoleInjector.InjectAsync), call.Method);
        Assert.Equal(PlanInjection, call.Target);
        Assert.Empty(PlanSources(types, trackingWrapper: true));
    }

    [Fact]
    public void Stop_cannot_replace_its_fixed_exit_keys_with_message_text()
    {
        // Stop currently submits a fixed /exit command, not a message body or caller-supplied plan.
        var exit = (KeyPlan)typeof(StopService).GetField("ExitKeys", Declared)!.GetValue(null)!;
        var send = Assert.Single(exit.Sends);
        Assert.Equal("/exit", send.Text);
        Assert.Equal(SubmitKey.Enter, send.Submit);
        var calls = TypesWithin(typeof(StopService)).SelectMany(InjectionCalls).ToArray();
        Assert.Single(calls);
        Assert.Equal("EndProcessAsync", calls[0].Method);
        Assert.Equal(PlanInjection, calls[0].Target);
        Assert.Empty(PlanSources(TypesWithin(typeof(StopService))));
    }

    [Theory]
    [InlineData(typeof(FakeStopParameter))]
    [InlineData(typeof(FakeStopArray))]
    [InlineData(typeof(FakeStopCast))]
    public void Stop_cannot_receive_body_plans_through_another_source(Type offender) =>
        Assert.NotEmpty(PlanSources(TypesWithin(offender)));

    [Theory]
    [InlineData(typeof(FakeOutHelperOffender), nameof(FakePlanHelper.BuildPlan))]
    [InlineData(typeof(FakeRefHelperOffender), nameof(FakePlanHelper.ReplacePlan))]
    [InlineData(typeof(FakeValueHelperOffender), nameof(FakePlanHelper.RewritePlan))]
    public void Neither_stop_nor_the_tracking_wrapper_can_hand_a_plan_to_an_unapproved_helper(Type offender, string helper)
    {
        foreach (var trackingWrapper in new[] { false, true })
        {
            Assert.Contains(PlanSources(TypesWithin(offender), trackingWrapper),
                finding => finding.Contains($" {helper}(", StringComparison.Ordinal));
        }
    }

    static bool ContainsPlan(Type type) => type == typeof(KeyPlan) || type == typeof(KeySend) ||
        type.HasElementType && ContainsPlan(type.GetElementType()!) ||
        type.IsGenericType && type.GetGenericArguments().Any(ContainsPlan);

    static IEnumerable<string> PlanSources(IEnumerable<Type> types, bool trackingWrapper = false)
    {
        foreach (var type in types)
            foreach (var method in Methods(type).Where(method => method != typeof(StopService).TypeInitializer))
            {
                foreach (var parameter in method.GetParameters().Where(parameter => ContainsPlan(parameter.ParameterType)))
                {
                    if (!(trackingWrapper && method.DeclaringType == typeof(GateTrackedInjector) &&
                        method.Name == nameof(IConsoleInjector.InjectAsync) && parameter.ParameterType == typeof(KeyPlan)))
                    { yield return $"{method}: incoming plan {parameter.Name}"; }
                }
                foreach (var (_, member) in Members(method))
                {
                    var allowed = member switch
                    {
                        Type referenced => !ContainsPlan(referenced),
                        FieldInfo field when ContainsPlan(field.FieldType) =>
                            !trackingWrapper && field.DeclaringType == typeof(StopService) && field.Name == "ExitKeys" ||
                            field.FieldType == typeof(KeyPlan) && field.DeclaringType!.Name.StartsWith('<'),
                        MethodBase planMember when planMember.DeclaringType == typeof(KeyPlan) =>
                            !trackingWrapper && planMember.Name is "<Clone>$" or "set_Proceed",
                        MethodBase keyMember when keyMember.DeclaringType == typeof(KeySend) => false,
                        MethodInfo factory when ContainsPlan(factory.ReturnType) => false,
                        // A ref, out or in helper can swap the plan, and a by-value helper can edit the list behind Sends.
                        MethodBase consumer when consumer.GetParameters().Any(parameter =>
                            ContainsPlan(parameter.ParameterType)) => consumer == PlanInjection,
                        MethodInfo generic when generic.IsGenericMethod => !generic.GetGenericArguments().Any(ContainsPlan),
                        _ => true,
                    };
                    if (!allowed) { yield return $"{method} -> {member}"; }
                }
            }
    }

    static bool LegacyOwner(Call call, string caller) =>
        call.Owner.Assembly == typeof(IConsoleInjector).Assembly && call.Owner.FullName == caller;

    static IEnumerable<string> Unexpected(IEnumerable<Call> calls, bool allowKnown = true)
    {
        foreach (var call in calls)
        {
            if (allowKnown && KnownOffenders.Any(entry => entry.Sites > 0 && LegacyOwner(call, entry.Caller))) { continue; }
            if (call.Owner.Assembly == typeof(HostSettings).Assembly &&
                call.Owner.FullName == "AgentBridge.Host.CopilotDoorbellComposer") { continue; }
            if (call.Target == PlanInjection &&
                (call.Owner == typeof(GateTrackedInjector) && call.Method == nameof(IConsoleInjector.InjectAsync) ||
                 call.Owner == typeof(StopService) && call.Method == "EndProcessAsync")) { continue; }
            yield return call.ToString();
        }
    }

    static IEnumerable<Assembly> ProductionAssemblies()
    {
        var pending = new Queue<Assembly>([typeof(HostSettings).Assembly]);
        var seen = new HashSet<Assembly>();
        while (pending.TryDequeue(out var assembly))
        {
            if (!seen.Add(assembly)) { continue; }
            yield return assembly;
            foreach (var dependency in assembly.GetReferencedAssemblies()
                .Where(name => name.Name!.StartsWith("AgentBridge.", StringComparison.Ordinal)))
            { pending.Enqueue(Assembly.Load(dependency)); }
        }
    }

    static IEnumerable<Type> TypesWithin(Type type) =>
        new[] { type }.Concat(type.GetNestedTypes(Declared).SelectMany(TypesWithin));

    static IEnumerable<MethodBase> Methods(Type type) =>
        type.GetMethods(Declared).Cast<MethodBase>().Concat(type.GetConstructors(Declared));

    static IEnumerable<Call> InjectionCalls(Type type)
    {
        foreach (var method in Methods(type))
            foreach (var (offset, member) in Members(method))
            {
                // Constructors count too: one that runs private plumbing on its arguments types at newobj.
                if (member is not MethodBase target || target.DeclaringType is not { } owner ||
                    !typeof(IConsoleInjector).IsAssignableFrom(owner) && !TypesThroughAnotherInterface(target, owner) ||
                    target is MethodInfo read && IsReadOnly(read, owner) ||
                    target is ConstructorInfo constructor && InjectorConstructors.Contains(constructor)) { continue; }
                var call = new Call(method, target, offset);
                // An injector's own non-public plumbing is its implementation; anyone else reaching it types a second way.
                if (target.IsPublic || !owner.IsAssignableFrom(call.Owner)) { yield return call; }
            }
    }

    // Production injectors plus this class's IL-only fixtures (other test fakes are not reachable from production):
    // a call through another interface an injector implements still reaches its typing.
    static readonly Type[] Injectors = ProductionAssemblies().SelectMany(assembly => assembly.GetTypes())
        .Concat(TypesWithin(typeof(InjectorArchitectureTests)))
        .Where(type => !type.IsInterface && typeof(IConsoleInjector).IsAssignableFrom(type)).ToArray();

    static bool TypesThroughAnotherInterface(MethodBase target, Type owner)
    {
        if (!owner.IsInterface || target is not MethodInfo method) { return false; }
        foreach (var injector in Injectors)
            foreach (var contract in injector.GetInterfaces())
            {
                if (contract == owner)
                {
                    var map = injector.GetInterfaceMap(contract);
                    var index = Array.IndexOf(map.InterfaceMethods, method);
                    if (index < 0 || !IsReadOnly(map.TargetMethods[index], injector)) { return true; }
                }
                // Generic instantiations may not map one-to-one through reflection, so any member counts as typing.
                else if (owner.IsGenericType && contract.IsGenericType &&
                    contract.GetGenericTypeDefinition() == owner.GetGenericTypeDefinition()) { return true; }
            }
        return false;
    }

    static bool IsReadOnly(MethodInfo target, Type owner)
    {
        if (ReadOnly.Contains(target)) { return true; }
        if (owner.IsInterface) { return false; }
        var map = owner.GetInterfaceMap(typeof(IConsoleInjector));
        for (var index = 0; index < map.InterfaceMethods.Length; index++)
        {
            if (map.TargetMethods[index] == target && ReadOnly.Contains(map.InterfaceMethods[index])) { return true; }
        }
        return false;
    }

    static IEnumerable<(int Offset, MemberInfo Member)> Members(MethodBase method)
    {
        var bytes = method.GetMethodBody()?.GetILAsByteArray();
        if (bytes is null) { yield break; }
        for (var at = 0; at < bytes.Length;)
        {
            var offset = at;
            short code = bytes[at++];
            if (code == 0xfe) { code = (short)(0xfe00 | bytes[at++]); }
            var op = Opcodes[code];
            if (op.OperandType is OperandType.InlineMethod or OperandType.InlineField or OperandType.InlineTok or OperandType.InlineType)
            {
                yield return (offset, method.Module.ResolveMember(BitConverter.ToInt32(bytes, at),
                    method.DeclaringType?.GetGenericArguments(),
                    method.IsGenericMethod ? method.GetGenericArguments() : null)!);
            }
            at += op.OperandType switch
            {
                OperandType.InlineNone => 0,
                OperandType.ShortInlineBrTarget or OperandType.ShortInlineI or OperandType.ShortInlineVar => 1,
                OperandType.InlineVar => 2,
                OperandType.InlineBrTarget or OperandType.InlineField or OperandType.InlineI or OperandType.InlineMethod or
                    OperandType.InlineSig or OperandType.InlineString or OperandType.InlineTok or OperandType.InlineType or
                    OperandType.ShortInlineR => 4,
                OperandType.InlineI8 or OperandType.InlineR => 8,
                OperandType.InlineSwitch => checked(4 + 4 * BitConverter.ToInt32(bytes, at)),
                _ => throw new InvalidDataException($"Unsupported IL operand: {op.OperandType}"),
            };
        }
    }

    // Inspected IL only: these bodies never execute or start an injector/host.
    sealed class FakeOffender
    {
        public static Task<InjectionResult> Type(IConsoleInjector injector, string body) =>
            injector.InjectAsync(1, new KeyPlan([new KeySend(body, true, 0, 0)]));
    }

    sealed class FakeAsyncOffender
    {
        public static async Task Type(IConsoleInjector injector, string body)
        {
            await Task.Yield();
            await injector.InjectAsync(1, new KeyPlan([new KeySend(body, true, 0, 0)]));
        }
    }

    sealed class FakeDelegateOffender
    {
        public static Task<InjectionResult> Type(IConsoleInjector injector, string body)
        {
            Func<int, KeyPlan, CancellationToken, Task<InjectionResult>> send = injector.InjectAsync;
            return send(1, new KeyPlan([new KeySend(body, true, 0, 0)]), default);
        }
    }

    sealed class FakeLambdaOffender
    {
        public static Func<Task<InjectionResult>> Capture(IConsoleInjector injector, string body) =>
            () => injector.InjectAsync(1, new KeyPlan([new KeySend(body, true, 0, 0)]));
    }

    sealed class FakeWorkerOffender
    {
        public static Task<InjectionResult> Type(WorkerInjector injector, string body) =>
            injector.InjectAsync(1, new KeyPlan([new KeySend(body, true, 0, 0)]));
    }

    sealed class FakeTrackedOffender
    {
        public static Task<InjectionResult> Type(GateTrackedInjector injector, string body) =>
            injector.InjectAsync(1, new KeyPlan([new KeySend(body, true, 0, 0)]));
    }

    sealed class FakeNewApiOffender
    {
        public static Task<InjectionResult> Type(FakeNewInjector injector, KeyPlan plan) => injector.PasteBody(plan);
    }

    sealed class FakeNewInjector : IConsoleInjector
    {
        public Task<InjectionResult> InjectAsync(int processId, KeyPlan plan, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException("IL-only fixture");
        public Task<InjectionResult> PasteBody(KeyPlan plan) => throw new NotSupportedException("IL-only fixture");
        public Task<InjectionResult> PasteBody(string body) => throw new NotSupportedException("IL-only fixture");
        internal Task<InjectionResult> PasteInternal(KeyPlan plan) => throw new NotSupportedException("IL-only fixture");
        public Task<ConsoleScreen> ReadScreenAsync(int processId, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException("IL-only fixture");
        public Task<ConsoleWidth> WidenAsync(int processId, DateTimeOffset createdAt, int columns, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException("IL-only fixture");
        public Task<ConsoleWidth> SizeForLaunchAsync(int processId, DateTimeOffset createdAt, int columns, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException("IL-only fixture");
        public Task<InjectionResult> ReadScreenAsync(KeyPlan plan) => throw new NotSupportedException("IL-only fixture");
        public Task<InjectionResult> WidenAsync(KeyPlan plan) => throw new NotSupportedException("IL-only fixture");
        public Task<InjectionResult> SizeForLaunchAsync(KeyPlan plan) => throw new NotSupportedException("IL-only fixture");
    }

    // Services share the Delivery assembly with WorkerInjector, so internal members are reachable too.
    sealed class FakeInternalApiOffender
    {
        public static Task<InjectionResult> Type(FakeNewInjector injector, KeyPlan plan) => injector.PasteInternal(plan);
    }

    sealed class FakeStringApiOffender
    {
        public static Task<InjectionResult> Type(FakeNewInjector injector, string body) => injector.PasteBody(body);
    }

    sealed class FakeReadOnlyOverloads
    {
        public static Task<InjectionResult> ReadScreenAsync(FakeNewInjector injector, KeyPlan plan) => injector.ReadScreenAsync(plan);
        public static Task<InjectionResult> WidenAsync(FakeNewInjector injector, KeyPlan plan) => injector.WidenAsync(plan);
        public static Task<InjectionResult> SizeForLaunchAsync(FakeNewInjector injector, KeyPlan plan) => injector.SizeForLaunchAsync(plan);
    }

    static class Lookalikes
    {
        public sealed class ReplyService
        {
            public static Task<InjectionResult> Type(IConsoleInjector injector, string body) =>
                injector.InjectAsync(1, new KeyPlan([new KeySend(body, true, 0, 0)]));
        }
    }

    sealed class FakeScreenReader
    {
        public static void Read(IConsoleInjector injector, FakeNewInjector concrete, WorkerInjector worker, IFakePaster paster)
        {
            _ = paster.ReadScreenAsync(1);
            _ = worker.CaptureIdentityAsync(1, default);
            _ = injector.ReadScreenAsync(1);
            _ = injector.WidenAsync(1, default, 120);
            _ = injector.SizeForLaunchAsync(1, default, 120);
            _ = concrete.ReadScreenAsync(1);
            _ = concrete.WidenAsync(1, default, 120);
            _ = concrete.SizeForLaunchAsync(1, default, 120);
        }
    }

    sealed class FakeStopParameter
    {
        public static Task<InjectionResult> Type(IConsoleInjector injector, KeyPlan body) => injector.InjectAsync(1, body);
    }

    sealed class FakeStopArray
    {
        public static Task<InjectionResult> Type(IConsoleInjector injector) => injector.InjectAsync(1, Plans()[0]);
        static KeyPlan[] Plans() => throw new NotSupportedException("IL-only fixture");
    }

    sealed class FakeStopCast
    {
        public static Task<InjectionResult> Type(IConsoleInjector injector, object body) => injector.InjectAsync(1, (KeyPlan)body);
    }

    // The plan arrives only through a local's address, so no field, return or parameter shows it.
    sealed class FakeOutHelperOffender
    {
        public static Task<InjectionResult> Type(IConsoleInjector injector, string body)
        {
            FakePlanHelper.BuildPlan(body, out var plan);
            return injector.InjectAsync(1, plan);
        }
    }

    sealed class FakeRefHelperOffender
    {
        public static Task<InjectionResult> Type(IConsoleInjector injector, string body)
        {
            KeyPlan plan = null!;
            FakePlanHelper.ReplacePlan(ref plan, body);
            return injector.InjectAsync(1, plan);
        }
    }

    // A by-value helper can still edit the list behind Sends before the plan is typed.
    sealed class FakeValueHelperOffender
    {
        public static Task<InjectionResult> Type(IConsoleInjector injector, KeyPlan plan, string body)
        {
            FakePlanHelper.RewritePlan(plan, body);
            return injector.InjectAsync(1, plan);
        }
    }

    // Outside the inspected offenders, like a helper in another production type.
    static class FakePlanHelper
    {
        public static void BuildPlan(string body, out KeyPlan plan) => throw new NotSupportedException("IL-only fixture");
        public static void ReplacePlan(ref KeyPlan plan, string body) => throw new NotSupportedException("IL-only fixture");
        public static void RewritePlan(KeyPlan plan, string body) => throw new NotSupportedException("IL-only fixture");
    }

    // Constructing it types: the public constructor runs the injector's own private plumbing on the caller's plan.
    sealed class FakeConstructorOffender
    {
        public static IConsoleInjector Type(string body) =>
            new FakeConstructorInjector(new KeyPlan([new KeySend(body, true, 0, 0)]));
    }

    // The injector's typing method is also reachable through an unrelated interface that never names IConsoleInjector.
    interface IFakePaster
    {
        Task<InjectionResult> InjectAsync(int processId, KeyPlan plan, CancellationToken cancellationToken = default);
        Task<ConsoleScreen> ReadScreenAsync(int processId, CancellationToken cancellationToken = default);
    }

    sealed class FakeSecondInterfaceOffender
    {
        public static Task<InjectionResult> Type(IFakePaster paster, string body) =>
            paster.InjectAsync(1, new KeyPlan([new KeySend(body, true, 0, 0)]));
    }

    sealed class FakeSecondInterfaceInjector : IConsoleInjector, IFakePaster
    {
        public Task<InjectionResult> InjectAsync(int processId, KeyPlan plan, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException("IL-only fixture");
        public Task<ConsoleScreen> ReadScreenAsync(int processId, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException("IL-only fixture");
        public Task<ConsoleWidth> WidenAsync(int processId, DateTimeOffset createdAt, int columns, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException("IL-only fixture");
        public Task<ConsoleWidth> SizeForLaunchAsync(int processId, DateTimeOffset createdAt, int columns, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException("IL-only fixture");
    }

    sealed class FakeConstructorInjector : IConsoleInjector
    {
        public FakeConstructorInjector(KeyPlan plan) => _ = Paste(plan);
        Task<InjectionResult> Paste(KeyPlan plan) => throw new NotSupportedException("IL-only fixture");
        public Task<InjectionResult> InjectAsync(int processId, KeyPlan plan, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException("IL-only fixture");
        public Task<ConsoleScreen> ReadScreenAsync(int processId, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException("IL-only fixture");
        public Task<ConsoleWidth> WidenAsync(int processId, DateTimeOffset createdAt, int columns, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException("IL-only fixture");
        public Task<ConsoleWidth> SizeForLaunchAsync(int processId, DateTimeOffset createdAt, int columns, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException("IL-only fixture");
    }
}
