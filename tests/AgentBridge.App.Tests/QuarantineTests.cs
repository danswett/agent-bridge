using System.Reflection;
using Xunit;

namespace AgentBridge.App.Tests;

// What runs alone in App.Tests: the suspected cause of the test-host hang (fixes-main, Part of #4104), and the timing tests.
// They stay in the suite and keep their coverage, but run ALONE: xunit runs a collection defined with DisableParallelization after the parallel ones have finished,
// so a real MiniDumpWriteDump of this process (which suspends its threads, and Microsoft warns can deadlock) never happens
// while other tests run. This removes a suspected cause; the root cause of the hang is not known to be it. RunCompletionTests ran
// alone too, until it stopped setting a process-wide environment variable and compiling on the shared thread pool (#4104).
// This list is the only place that says which, and it stays small: adding a class is a change to this file, reviewed as one.
public sealed class QuarantineTests
{
    // GrowthTests and SpeedQuadraticControlTests already ran alone (timing needs a quiet machine); WindowsMiniDumpTests is a suspected hang cause.
    // LifecycleGuardRefusalTests sets the process-wide AGENT_BRIDGE_SESSION variable (#4546), so it runs alone too. RunCompletionTests no longer does (#4447: its caller now reaches the real guard overload, no environment variable).
    // InstallProcessesWorkingFolderTests sets the process-wide working folder (U4: a bare image name never counts), so it runs alone too.
    static readonly string[] Expected = ["GrowthTests", "InstallProcessesWorkingFolderTests", "LifecycleGuardRefusalTests", "SpeedQuadraticControlTests", "WindowsMiniDumpTests"];
    const int Largest = 5;

    static List<string> RunningAlone()
    {
        var types = typeof(QuarantineTests).Assembly.GetTypes();
        var alone = types.Where(t => t.GetCustomAttribute<CollectionDefinitionAttribute>() is { DisableParallelization: true })
            .Select(t => NameOf<CollectionDefinitionAttribute>(t))
            .ToHashSet();
        return types.Where(t => NameOf<CollectionAttribute>(t) is { } name && alone.Contains(name))
            .Select(t => t.Name).Order(StringComparer.Ordinal).ToList();
    }

    // The collection a type is in, or one it defines, by name (the constructor's argument: xunit exposes no property).
    static string? NameOf<T>(Type t) where T : Attribute =>
        t.CustomAttributes.FirstOrDefault(a => a.AttributeType == typeof(T))?.ConstructorArguments.FirstOrDefault().Value as string;

    [Fact]
    public void The_suspected_hang_causes_run_alone_and_nothing_else_does()
    {
        var found = RunningAlone();
        Assert.Equal(Expected, found);
        Assert.InRange(found.Count, 1, Largest);
    }

    // Kept in the suite, not skipped: a skipped test is coverage lost.
    [Fact]
    public void Nothing_in_the_assembly_is_skipped_as_quarantined()
    {
        var skipped = typeof(QuarantineTests).Assembly.GetTypes()
            .SelectMany(t => t.GetMethods(BindingFlags.Public | BindingFlags.Instance | BindingFlags.Static | BindingFlags.DeclaredOnly))
            .SelectMany(m => m.GetCustomAttributes(true).Select(a => a switch { FactAttribute f => f.Skip, Xunit.Sdk.DataAttribute d => d.Skip, _ => null })
                .Where(skip => skip is not null && skip.StartsWith("quarantined", StringComparison.Ordinal))
                .Select(_ => $"{m.DeclaringType!.Name}.{m.Name}"))
            .Distinct().ToList();
        Assert.Empty(skipped);
    }
}
