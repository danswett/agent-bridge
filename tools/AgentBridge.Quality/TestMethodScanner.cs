using System.Reflection;
using System.Runtime.InteropServices;

namespace AgentBridge.Quality;

/// <summary>
/// The test methods of a built test assembly, named the way VSTest names them (<c>Ns.Outer+Inner.Method</c>: the type's FullName, nested types with '+', no generic arity
/// or arguments), read from METADATA only: <see cref="MetadataLoadContext"/> loads no type, runs no static initializer and no test code. A test method is one carrying an
/// attribute that derives from xunit's <c>FactAttribute</c> (Fact, Theory and any custom subclass: a scan by attribute name dropped 73 of Host.Tests' 4860 tests).
/// Abstract (not static) and open generic classes are not tests themselves; their methods count under each concrete class that inherits them, as xunit reports them.
/// </summary>
internal static class TestMethodScanner
{
    const string FactAttributeName = "Xunit.FactAttribute";
    const BindingFlags Declared = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static | BindingFlags.DeclaredOnly;

    public static IReadOnlyList<string> Scan(string dll)
    {
        var runtime = RuntimeEnvironment.GetRuntimeDirectory();   // One path per file name below, the assembly's own folder first: two builds of one assembly cannot both load.
        var resolver = new PathAssemblyResolver(Directory.EnumerateFiles(Path.GetDirectoryName(Path.GetFullPath(dll))!, "*.dll").Concat(Directory.EnumerateFiles(runtime, "*.dll")).Concat(AspNet(runtime)).DistinctBy(Path.GetFileName, StringComparer.OrdinalIgnoreCase));
        using var context = new MetadataLoadContext(resolver);
        var assembly = context.LoadFromAssemblyPath(Path.GetFullPath(dll));
        var found = new SortedSet<string>(StringComparer.Ordinal);
        // A static class is abstract and sealed in metadata, and xunit runs its tests.
        foreach (var type in assembly.GetTypes().Where(t => t.IsClass && (!t.IsAbstract || t.IsSealed) && !t.ContainsGenericParameters && t.FullName is not null))
        {
            // As xunit finds them: public or not, instance or static, own or inherited (not a base class's private one); an overridden or hidden name is one test.
            for (var declaring = type; declaring is not null; declaring = declaring.BaseType)
                foreach (var method in declaring.GetMethods(Declared).Where(m => (declaring == type || !m.IsPrivate) && IsTest(m))) { found.Add($"{type.FullName}.{method.Name}"); }
        }
        return [.. found];
    }

    // ASP.NET Core's shared framework sits beside this runtime's (shared/<framework>/<version>); test projects reference it. Absent, such an assembly cannot be read, which fails.
    static IEnumerable<string> AspNet(string runtime)
    {
        var versions = new DirectoryInfo(Path.Combine(runtime, "..", "..", "Microsoft.AspNetCore.App"));
        var newest = versions.Exists ? versions.GetDirectories($"{Environment.Version.Major}.*").MaxBy(d => Version.Parse(d.Name.Split('-')[0])) : null;
        return newest is null ? [] : Directory.EnumerateFiles(newest.FullName, "*.dll");
    }

    static bool IsTest(MethodInfo method)
    {
        foreach (var attribute in method.GetCustomAttributesData())
        {
            for (var type = attribute.AttributeType; type is not null; type = type.BaseType)
            {
                if (type.FullName == FactAttributeName) { return true; }
            }
        }
        return false;
    }
}
