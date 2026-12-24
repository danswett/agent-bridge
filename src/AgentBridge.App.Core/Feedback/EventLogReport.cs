using System.Globalization;
using System.Xml;
using System.Xml.Linq;

namespace AgentBridge.App.Core.Feedback;

// A Windows Application event-log entry about one of Slipgates' own programs, for "Include additional diagnostic data"
// (Eng ruling m21: event-log entries from our source). The app registers no event source of its own, so its entries are
// the ones Windows and .NET write when it fails: Application Error 1000, Application Hang 1002 and .NET Runtime 1026.
// Only closed fields leave the machine: when, the provider and event, the program, and the fields named below when each is
// a plain token. Process ids, paths, report ids, package names and the .NET message and stack are never read past here.
public static class EventLogReport
{
    // The XPath query the reader runs on the Application log.
    public const string Query = "*[System[(Provider[@Name='Application Error'] and EventID=1000)"
        + " or (Provider[@Name='Application Hang'] and EventID=1002) or (Provider[@Name='.NET Runtime'] and EventID=1026)]]";

    // Event XML larger than this is not parsed.
    public const int MaxEventChars = 64 * 1024;

    // Application Error 1000 data after the program, by position; later items (process id, start time, paths, report id,
    // package) are not read.
    static readonly string[] ErrorFields =
        ["Application Version", "Application Timestamp", "Fault Module Name", "Fault Module Version", "Fault Module Timestamp", "Exception Code", "Fault Offset"];

    // Application Hang 1002 data after the program; later items (process id, times, path, report id, package) are not read.
    static readonly string[] HangFields = ["Application Version"];

    // The .NET Runtime 1026 text's lines kept by name; the exception message and stack are not read.
    static readonly string[] RuntimeFields = ["CoreCLR Version", ".NET Version"];

    sealed record Entry(DateTime? At, string Provider, int Id, IReadOnlyList<string> Data);

    static Entry? Read(string xml)
    {
        if (xml.Length > MaxEventChars) { return null; }
        try
        {
            using var reader = XmlReader.Create(new StringReader(xml), new XmlReaderSettings { DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null });
            var root = XDocument.Load(reader).Root;
            var system = root?.Elements().FirstOrDefault(e => e.Name.LocalName == "System");
            if (root is null || system is null) { return null; }
            XElement? Child(XElement parent, string name) => parent.Elements().FirstOrDefault(e => e.Name.LocalName == name);
            var provider = (string?)Child(system, "Provider")?.Attribute("Name") ?? "";
            var id = int.TryParse(Child(system, "EventID")?.Value, NumberStyles.None, CultureInfo.InvariantCulture, out var n) ? n : 0;
            DateTime? at = DateTime.TryParse((string?)Child(system, "TimeCreated")?.Attribute("SystemTime"), CultureInfo.InvariantCulture,
                DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out var t) ? t : null;
            var data = Child(root, "EventData")?.Elements().Where(e => e.Name.LocalName == "Data").Select(e => e.Value).ToList() ?? [];
            return new(at, provider, id, data);
        }
        catch (XmlException) { return null; }
    }

    // The program the entry is about, as Windows names it.
    static string? Program(Entry entry) => (entry.Provider, entry.Id) switch
    {
        ("Application Error", 1000) or ("Application Hang", 1002) => entry.Data.Count > 0 ? entry.Data[0] : null,
        (".NET Runtime", 1026) => RuntimeLines(entry).FirstOrDefault(l => l.Name == "Application").Value,
        _ => null,
    };

    static IEnumerable<(string Name, string Value)> RuntimeLines(Entry entry) =>
        (entry.Data.Count > 0 ? entry.Data[0] : "").Split('\n').Select(l => l.TrimEnd('\r')).Select(l => l.IndexOf(": ", StringComparison.Ordinal) is var c and > 0
            ? (l[..c], l[(c + 2)..]) : (l, ""));

    public static bool IsOwn(string xml) => Read(xml) is { } entry && Program(entry) is { } program && WerReport.OwnPrograms.Contains(program);

    // The closed fields, one per line: "<UTC time> <provider> <event id> <program>", then "  <field>: <value>".
    public static string Fields(string xml)
    {
        if (Read(xml) is not { } entry) { return "<entry masked>"; }
        var time = entry.At is { } at ? at.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture) : "time unknown";
        var known = Program(entry) is { } p && WerReport.OwnPrograms.Contains(p);
        var lines = new List<string> { $"{time} {(known ? $"{entry.Provider} {entry.Id} {Program(entry)}" : "<event masked>")}" };
        if (!known) { return lines[0]; }
        string Value(string value, bool named) => WerReport.Plain(value) && (!named || WerReport.KnownName(value)) ? value : "<value masked>";
        var positional = entry.Id == 1000 ? ErrorFields : entry.Id == 1002 ? HangFields : [];
        for (var i = 0; i < positional.Length && i + 1 < entry.Data.Count; i++)
        {
            lines.Add($"  {positional[i]}: {Value(entry.Data[i + 1], positional[i] == "Fault Module Name")}");
        }
        if (entry.Id == 1026)
        {
            foreach (var (name, value) in RuntimeLines(entry))
            {
                if (RuntimeFields.Contains(name)) { lines.Add($"  {name}: {Value(value, false)}"); }
                else if (name == "Exception Info")
                {
                    var colon = value.IndexOf(':');
                    lines.Add($"  Exception Type: {Value(colon < 0 ? value : value[..colon], true)}");
                    break;
                }
            }
        }
        return string.Join('\n', lines);
    }
}
