using System.Diagnostics.CodeAnalysis;
using System.Reflection;

namespace AgentBridge.Quality;

[AttributeUsage(AttributeTargets.Method)]
sealed class QualityCommandAttribute(string name, string usage, int order = 100) : Attribute
{
    public string Name { get; } = name;
    public string Usage { get; } = usage;
    public int Order { get; } = order;
}

sealed class CommandRegistry
{
    readonly Dictionary<string, Func<IReadOnlyList<string>, TextWriter, int>> handlers;
    public string Usage { get; }

    public CommandRegistry(IEnumerable<Type> types)
    {
        var commands = types.SelectMany(type => type.GetMethods(BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly))
            .Select(method => (Method: method, Command: method.GetCustomAttribute<QualityCommandAttribute>()))
            .Where(item => item.Command is not null)
            .OrderBy(item => item.Command!.Order).ThenBy(item => item.Command!.Name, StringComparer.Ordinal).ToArray();
        // Duplicate verbs or incompatible signatures fail at startup, never silently shadow a command.
        handlers = commands.ToDictionary(item => item.Command!.Name,
            item => item.Method.CreateDelegate<Func<IReadOnlyList<string>, TextWriter, int>>(), StringComparer.Ordinal);
        // Legacy grouped help retains its source line endings; standalone blocks were joined with LF.
        Usage = string.Concat(commands.Select((item, index) => item.Command!.Usage +
            (index == commands.Length - 1 || item.Command.Usage.EndsWith('\n') ? "" : "\n")));
    }

    public bool TryGet(string name, [NotNullWhen(true)] out Func<IReadOnlyList<string>, TextWriter, int>? handler) =>
        handlers.TryGetValue(name, out handler);
}
