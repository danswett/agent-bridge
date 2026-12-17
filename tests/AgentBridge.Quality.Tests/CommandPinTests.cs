using System.Reflection;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace AgentBridge.Quality.Tests;

public sealed class CommandPinTests
{
    internal sealed record Pin(int Order, string[] Args, int? Code, string Text, string[] Usage);

    internal static string PinsDirectory => Path.Combine(ChangedFiles.RepoRoot(AppContext.BaseDirectory),
        "tests", "AgentBridge.Quality.Tests", "CommandPins");

    internal static QualityCommandAttribute[] Commands => typeof(Program).Assembly.GetTypes()
        .SelectMany(type => type.GetMethods(BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly))
        .Select(method => method.GetCustomAttribute<QualityCommandAttribute>())
        .OfType<QualityCommandAttribute>()
        .OrderBy(command => command.Order).ThenBy(command => command.Name, StringComparer.Ordinal).ToArray();

    internal static Pin Load(QualityCommandAttribute command) => Parse(
        File.ReadAllText(Path.Combine(PinsDirectory, command.Name + ".json")), command.Order);

    internal static Pin Parse(string json, int expectedOrder)
    {
        var pin = JsonSerializer.Deserialize<Pin>(json,
            new JsonSerializerOptions { RespectRequiredConstructorParameters = true, UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow })
            ?? throw new InvalidDataException("Null command pin.");
        if (pin.Order != expectedOrder || string.IsNullOrWhiteSpace(pin.Text) ||
            pin.Args is null || pin.Args.Any(arg => arg is null) ||
            pin.Usage is null || pin.Usage.Length == 0 || pin.Usage.Any(line => line is null))
            throw new InvalidDataException("Command pin has invalid expectations or a changed historical order.");
        return pin;
    }

    [Theory]
    [InlineData("\"Text\":\"ok\"", "\"Text\":\"\"")]
    [InlineData("\"Text\":\"ok\"", "\"Text\":\" \"")]
    [InlineData("\"Usage\":[\"help\"]", "\"Usage\":[]")]
    [InlineData("\"Usage\":[\"help\"]", "\"Usage\":[null]")]
    [InlineData("\"Args\":[]", "\"Args\":[null]")]
    [InlineData("\"Order\":0", "\"Order\":1")]
    public void Empty_or_null_expectations_and_changed_historical_order_fail_closed(string before, string after)
    {
        const string valid = """{"Order":0,"Args":[],"Code":0,"Text":"ok","Usage":["help"]}""";
        Assert.Throws<InvalidDataException>(() => Parse(valid.Replace(before, after, StringComparison.Ordinal), 0));
    }

    // Raw C# help literals retain checkout line endings; pin content must not come from them.
    internal static string SourceNewLine(QualityCommandAttribute command) =>
        command.Usage.Contains("\r\n", StringComparison.Ordinal) ? "\r\n" : "\n";

    [Fact]
    public void Every_registered_verb_has_a_pin_and_no_pin_has_an_unregistered_verb()
    {
        Assert.Equal(Commands.Select(command => command.Name).Order(StringComparer.Ordinal),
            Directory.EnumerateFiles(PinsDirectory, "*.json").Select(Path.GetFileNameWithoutExtension).Order(StringComparer.Ordinal));
    }
}
