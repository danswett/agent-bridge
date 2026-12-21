using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;
using System.Text.Json;
using AgentBridge.Host.Delivery.Staging;
using AgentBridge.Host.Migration;
using AgentBridge.Local;
using AgentBridge.Protocol;

namespace AgentBridge.Host;

internal sealed record CopilotMcpRegistration(string Path, byte[]? Before, byte[]? After,
    string OwnerPath, byte[]? OwnerBefore, byte[]? OwnerAfter, byte[]? OwnerFinal = null, bool Migrating = false)
{
    const string Name = "slipgates";
    const string LegacyName = "agent-bridge";
    static readonly JsonDocumentOptions Options = new() { AllowTrailingCommas = true, CommentHandling = JsonCommentHandling.Skip };
    sealed record Owner(string Profile, JsonElement Entry, bool CreatedFile, bool CreatedMap, JsonElement? Previous = null);
    sealed record Property(string Name, int Start, int PrefixStart, int ValueStart, int End);
    static byte[]? Read(string path)
    {
        try { return File.ReadAllBytes(path); }
        catch (FileNotFoundException) { return null; }
        catch (DirectoryNotFoundException) { return null; }
    }
    static byte[] Edit(byte[] bytes, int start, int end, byte[] replacement)
        => [.. bytes.AsSpan(0, start), .. replacement, .. bytes.AsSpan(end)];

    // True only when this profile's own ownership record is there and the config, read as Plan reads it, has neither
    // entry: the person took it out by hand. Anything unreadable, foreign or invalid is false; Plan reports those.
    internal static bool OwnedEntryRemoved(string home, string profile)
    {
        try
        {
            var ownerBytes = Read(System.IO.Path.Combine(home, "agent-bridge-mcp.json"));
            if (ownerBytes == null) return false;
            var owner = JsonSerializer.Deserialize<Owner>(ownerBytes);
            if (owner == null || string.IsNullOrWhiteSpace(owner.Profile) || !StandaloneHooks.Same(owner.Profile, profile)) return false;
            var bytes = Read(System.IO.Path.Combine(home, "mcp-config.json"));
            if (bytes == null) return true;
            using var document = Parse(bytes);
            if (!document.RootElement.TryGetProperty("mcpServers", out var servers)) return true;
            return servers.ValueKind == JsonValueKind.Object && !servers.TryGetProperty(Name, out _) && !servers.TryGetProperty(LegacyName, out _);
        }
        catch (Exception e) when (e is JsonException or InvalidOperationException or ArgumentException or NotSupportedException
            or IOException or UnauthorizedAccessException) { return false; }
    }

    // Ownership by what the entry is (#8397), not by a remembered copy of it: it runs a file under this profile's
    // runtime\mcp and its args carry --pointer to that folder's host.json. Before, an entry had to equal the ownership
    // record whole, so one that differed in any key (an env or tools key someone added, a path repaired by hand after an
    // update removed its folder) was "foreign or edited" at every start and every Settings save, with no way out but
    // editing files by hand.
    internal static bool OursByShape(JsonElement entry, string profile)
    {
        try
        {
            var folder = System.IO.Path.Combine(profile, "runtime", "mcp");
            if (entry.ValueKind != JsonValueKind.Object || !entry.TryGetProperty("command", out var command) || command.ValueKind != JsonValueKind.String
                || !entry.TryGetProperty("args", out var args) || args.ValueKind != JsonValueKind.Array
                || args.EnumerateArray().Any(a => a.ValueKind != JsonValueKind.String)) return false;
            var under = System.IO.Path.GetDirectoryName(System.IO.Path.GetDirectoryName(System.IO.Path.GetFullPath(command.GetString()!)));
            var words = args.EnumerateArray().Select(a => a.GetString()!).ToArray();
            var pointer = Array.IndexOf(words, "--pointer");
            return under is not null && StandaloneHooks.Same(under, folder) && pointer >= 0 && pointer + 1 < words.Length
                && StandaloneHooks.Same(words[pointer + 1], System.IO.Path.Combine(folder, McpShimStage.PointerFile));
        }
        catch (Exception e) when (e is ArgumentException or NotSupportedException or IOException) { return false; }
    }

    // True only when the config is there, parses, and has neither entry: an agent whose CLI is set up but has no mailbox.
    // Anything unreadable is false; the repair reports those.
    internal static bool LacksEntry(string path)
    {
        try
        {
            var bytes = Read(path);
            if (bytes == null) return false;
            using var document = Parse(bytes);
            return !document.RootElement.TryGetProperty("mcpServers", out var servers)
                || servers.ValueKind == JsonValueKind.Object && !servers.TryGetProperty(Name, out _) && !servers.TryGetProperty(LegacyName, out _);
        }
        catch (Exception e) when (e is JsonException or InvalidOperationException or IOException or UnauthorizedAccessException) { return false; }
    }

    // Whether the config's slipgates entry runs exactly this command line. A repair's read-back uses it: a plan with no
    // notice means the entry is current OR gone, and a writer that dropped the entry must not read as a repair.
    internal static bool Runs(string path, string command, string[] args)
    {
        try
        {
            var bytes = Read(path);
            if (bytes == null) return false;
            using var document = Parse(bytes);
            return document.RootElement.TryGetProperty("mcpServers", out var servers) && servers.ValueKind == JsonValueKind.Object
                && servers.TryGetProperty(Name, out var entry) && entry.ValueKind == JsonValueKind.Object
                && entry.TryGetProperty("command", out var c) && c.ValueKind == JsonValueKind.String && c.GetString() == command
                && entry.TryGetProperty("args", out var a) && JsonElement.DeepEquals(a, JsonSerializer.SerializeToElement(args));
        }
        catch (Exception e) when (e is JsonException or InvalidOperationException or IOException or UnauthorizedAccessException) { return false; }
    }

    // repairOnly (serve start, any agent): only an entry that is already there is brought up to date; nothing is
    // registered or removed, and a missing entry is nobody's problem.
    public static CopilotMcpRegistration Plan(string home, string profile, string executable, bool install, bool refreshOnly = false, string? configPath = null, string[]? args = null, string? direct = null, bool repairOnly = false)
    {
        var path = configPath ?? System.IO.Path.Combine(home, "mcp-config.json");
        var ownerPath = System.IO.Path.Combine(home, "agent-bridge-mcp.json");
        var ownerBefore = Read(ownerPath);
        if (!install && ownerBefore == null) return new(path, null, null, ownerPath, null, null);
        var before = Read(path);
        if (repairOnly && before == null) return new(path, null, null, ownerPath, ownerBefore, ownerBefore);
        if (before == null && new FileInfo(path).LinkTarget is not null)
            throw new InvalidOperationException("Copilot MCP config has an unresolved file link; no changes made.");
        var bytes = before ?? "{}"u8.ToArray();
        using var document = Parse(bytes);
        var root = Properties(bytes, Bom(bytes), out _);
        var mapProperty = root.Find(p => p.Name == "mcpServers");
        if (mapProperty != null && document.RootElement.GetProperty("mcpServers").ValueKind != JsonValueKind.Object)
            throw new InvalidOperationException("Copilot mcpServers must be an object; no changes made.");
        var properties = mapProperty == null ? [] : Properties(bytes, mapProperty.ValueStart, out _);
        var property = properties.Find(p => p.Name == Name);
        var legacy = properties.Find(p => p.Name == LegacyName);
        if (property != null && legacy != null)
            throw new InvalidOperationException("Both slipgates and agent-bridge MCP entries exist; inspect them before setup. No changes made.");
        property ??= legacy;
        (JsonElement Entry, JsonElement Manual) Entries(string command, string[] commandArgs)
        {
            var native = new Dictionary<string, object> { ["type"] = configPath == null ? "local" : "stdio",
                ["command"] = command, ["args"] = commandArgs };
            if (configPath == null) native["tools"] = new[] { "*" };
            var manual = JsonSerializer.SerializeToElement(native);
            native["env"] = new Dictionary<string, string>
            {
                ["AGENT_BRIDGE_ROOT"] = System.IO.Path.GetDirectoryName(profile)!,
                ["AGENT_BRIDGE_PROFILE"] = System.IO.Path.GetFileName(profile)
            };
            return (JsonSerializer.SerializeToElement(native), manual);
        }
        var (entry, manual) = Entries(executable, args ?? ["mcp"]);
        // Unowned entries setup may adopt: what it writes, and, when that is the MCP shim, the host itself as registered before it.
        var adoptable = new List<JsonElement> { entry, manual };
        if (direct is not null)
        {
            var (directEntry, directManual) = Entries(direct, ["mcp"]);
            adoptable.AddRange([directEntry, directManual]);
        }
        Owner? owner = null;
        if (ownerBefore != null)
        {
            try
            {
                owner = JsonSerializer.Deserialize<Owner>(ownerBefore);
                if (owner == null || string.IsNullOrWhiteSpace(owner.Profile) || !StandaloneHooks.Same(owner.Profile, profile) || owner.Entry.ValueKind != JsonValueKind.Object)
                    throw new InvalidOperationException("Foreign or invalid Bridge MCP ownership record; no changes made.");
            }
            catch (Exception e) when (e is JsonException or ArgumentException)
            { throw new InvalidOperationException("Invalid Bridge MCP ownership record; no changes made.", e); }
        }
        var existing = property == null ? (JsonElement?)null : document.RootElement.GetProperty("mcpServers").GetProperty(property.Name);
        if (repairOnly && existing is null) return new(path, before, before, ownerPath, ownerBefore, ownerBefore);
        var shape = existing is { } found && OursByShape(found, profile);
        if (install && refreshOnly && (owner is null && !shape || existing is null))
            throw new InvalidOperationException("The owned Copilot MCP entry is missing; confirm setup to register it again.");
        if (existing is { } current && !shape && (owner == null
                ? !(install && adoptable.Any(a => JsonElement.DeepEquals(current, a)))
                : !JsonElement.DeepEquals(current, owner.Entry)
                && !(owner.Previous is { } previous && JsonElement.DeepEquals(current, previous))))
            // Names the agent, the file and why, never what the entry runs: its command line can carry a secret, and this
            // message reaches the host log.
            throw new InvalidOperationException($"{(configPath == null ? "Copilot" : "Claude")} {Product.Name} MCP entry in {path} is foreign"
                + " or edited, so it is not this profile's MCP server; no changes made.");
        if (!install && existing == null && owner != null) owner = owner with { CreatedFile = false, CreatedMap = false };
        byte[]? after;
        byte[]? ownerAfter = null;
        byte[]? ownerFinal = null;
        if (install)
        {
            // An entry that is ours by shape is repaired in place: only a command or args that is not the current one is
            // written, so every other key a person or the agent's CLI added (env, tools, type, anything unknown) stays,
            // and a current entry keeps its bytes.
            // An entry owned by its record is repaired the same way: once a repair falls back from the shim to the host
            // itself, the entry is no longer ours by shape, and a full rewrite on the next pass dropped its added keys.
            byte[]? repaired = null;
            if (shape || owner != null && existing is { ValueKind: JsonValueKind.Object } kept
                && kept.TryGetProperty("command", out _) && kept.TryGetProperty("args", out _))
            {
                repaired = bytes;
                foreach (var part in Properties(bytes, property!.ValueStart, out _).Where(p => p.Name is "command" or "args").OrderByDescending(p => p.Start))
                {
                    var wanted = entry.GetProperty(part.Name);
                    if (!JsonElement.DeepEquals(existing!.Value.GetProperty(part.Name), wanted))
                        repaired = Edit(repaired, part.ValueStart, part.End, JsonSerializer.SerializeToUtf8Bytes(wanted));
                }
                using var merged = Parse(repaired);
                entry = merged.RootElement.GetProperty("mcpServers").GetProperty(property.Name).Clone();
            }
            // A staged ownership record is not a committed creation claim when its entry is absent.
            owner = new(profile, entry, existing != null && owner != null ? owner.CreatedFile : before == null,
                existing != null && owner != null ? owner.CreatedMap : mapProperty == null);
            ownerFinal = JsonSerializer.SerializeToUtf8Bytes(owner);
            if (existing is { } old && !JsonElement.DeepEquals(old, entry)) owner = owner with { Previous = old.Clone() };
            ownerAfter = JsonSerializer.SerializeToUtf8Bytes(owner);
            var value = JsonSerializer.SerializeToUtf8Bytes(entry);
            // A correct entry keeps its bytes: rewriting it would drop comments or formatting a person added.
            after = repaired ?? (existing is { } same && JsonElement.DeepEquals(same, entry) ? bytes
                : property != null ? Edit(bytes, property.ValueStart, property.End,
                    [.. Comments(bytes, property.ValueStart, property.End), .. value])
                : mapProperty != null ? Insert(bytes, mapProperty.ValueStart, Name, value)
                : Insert(bytes, Bom(bytes), "mcpServers", Encoding.UTF8.GetBytes("{\"" + Name + "\":" + Encoding.UTF8.GetString(value) + "}")));
            if (legacy != null)
            {
                var nameReader = new Utf8JsonReader(bytes.AsSpan(legacy.Start));
                nameReader.Read();
                after = Edit(after, legacy.Start, legacy.Start + (int)nameReader.BytesConsumed, JsonSerializer.SerializeToUtf8Bytes(Name));
            }
        }
        else
        {
            after = property == null ? bytes : Delete(bytes, properties, property);
            using var remaining = Parse(after);
            if (owner!.CreatedMap && remaining.RootElement.TryGetProperty("mcpServers", out var map) && map.GetRawText() == "{}")
            {
                var remainingRoot = Properties(after, Bom(after), out _);
                var remainingMap = remainingRoot.Single(p => p.Name == "mcpServers");
                if (!after.AsSpan(remainingMap.Start, remainingMap.ValueStart - remainingMap.Start).Contains((byte)'/'))
                    after = Delete(after, remainingRoot, remainingMap);
            }
            using var final = Parse(after);
            if (before == null || owner.CreatedFile && after.AsSpan().SequenceEqual("{}"u8) && new FileInfo(path).LinkTarget is null) after = null;
        }
        var plan = new CopilotMcpRegistration(path, before, after, ownerPath, ownerBefore, ownerAfter, ownerFinal, install && legacy != null);
        if (install && plan.Changed && before != null && File.Exists(plan.BackupPath)) Save(plan.BackupPath!, before, before, privateFile: true);
        return plan;
    }

    bool Changed => Before == null ? After != null : After == null || !Before.AsSpan().SequenceEqual(After);
    // The entry is current and ours, but nothing records it: applying writes only the record, so messaging off can remove it.
    internal bool RecordOnly => !Changed && OwnerBefore == null && OwnerAfter != null;
    string BackupPath => Path + ".slipgates-" + MigrationRecord.Hash(Before!) + ".bak";
    public AgentMcpRegistrationNotice? Notice => OwnerAfter != null && Changed
        ? new(Path, Before == null ? null : BackupPath, Migrating) : null;
    public void Describe(TextWriter output, bool dryRun = false)
    {
        if (OwnerAfter != null && Changed)
            output.WriteLine($"{(dryRun ? "Would " : "")}{(Migrating ? (dryRun ? "migrate" : "Migrated") + " agent-bridge to slipgates"
                : dryRun ? "register slipgates" : "Registered slipgates")} MCP server in {Path}."
                + (Before == null ? " New config." : $" Prior config backup: {BackupPath}."));
    }
    public void Apply() => Apply(TextWriter.Null);
    public void Apply(TextWriter output)
    {
        if (OwnerAfter != null && Changed && Before != null)
        {
            Backup(Path, Before);
        }
        if (OwnerAfter != null) Save(OwnerPath, OwnerBefore, OwnerAfter);
        if (OwnerBefore != null || OwnerAfter != null) Save(Path, Before, After);
        if (OwnerFinal != null) Save(OwnerPath, OwnerAfter, OwnerFinal);
        if (OwnerAfter == null) Save(OwnerPath, OwnerBefore, null);
        Describe(output);
    }
    internal static string Backup(string path, byte[] before)
    {
        var backup = path + ".slipgates-" + MigrationRecord.Hash(before) + ".bak";
        if (new FileInfo(backup).LinkTarget is not null)
            throw new InvalidOperationException("MCP backup is a file link; no changes made.");
        Save(backup, Read(backup) == null ? null : before, before, privateFile: true);
        return backup;
    }
    static FileStream CreatePrivate(string path)
    {
        if (!OperatingSystem.IsWindows()) return PrivateFolder.CreateNew(path);
        // Establish protection at creation, before writing any unrelated MCP credentials.
        var me = WindowsIdentity.GetCurrent().User!;
        var security = new FileSecurity();
        security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
        security.SetOwner(me);
        security.AddAccessRule(new FileSystemAccessRule(me, FileSystemRights.FullControl, AccessControlType.Allow));
        return new FileInfo(path).Create(FileMode.CreateNew, FileSystemRights.FullControl, FileShare.None, 4096, FileOptions.None, security);
    }
    static void Save(string path, byte[]? before, byte[]? after, bool privateFile = false)
    {
        if (privateFile && File.Exists(path) && !DeviceMacFile.IsPrivate(path))
            throw new InvalidOperationException($"Copilot MCP backup {path} is not private to this user; MCP registration was left unchanged.");
        if (before == null && after == null || before != null && after != null && before.AsSpan().SequenceEqual(after))
        {
            if (MigrationRecord.Hash(path) != (before == null ? null : MigrationRecord.Hash(before)))
                throw new DurableFile.ChangedMeanwhileException(path);
            return;
        }
        if (after == null) DurableFile.Remove(path, MigrationRecord.Hash(before!));
        else DurableFile.Replace(path, after, before == null ? null : MigrationRecord.Hash(before), create: CreatePrivate);
    }
    static int Bom(byte[] bytes) => bytes.AsSpan().StartsWith(new byte[] { 0xef, 0xbb, 0xbf }) ? 3 : 0;
    static JsonDocument Parse(byte[] bytes)
    {
        JsonDocument document;
        try { document = JsonDocument.Parse(bytes.AsMemory(Bom(bytes)), Options); }
        catch (JsonException) { throw new InvalidOperationException("Malformed UTF-8 Copilot MCP config; no changes made."); }
        try
        {
            if (document.RootElement.ValueKind != JsonValueKind.Object) throw new InvalidOperationException("Copilot MCP config must be an object.");
            Validate(document.RootElement);
            return document;
        }
        catch (InvalidOperationException) { document.Dispose(); throw; }
    }
    static void Validate(JsonElement element)
    {
        if (element.ValueKind == JsonValueKind.Object)
        {
            var names = new HashSet<string>(StringComparer.Ordinal);
            foreach (var property in element.EnumerateObject())
            {
                if (!names.Add(property.Name)) throw new InvalidOperationException("Duplicate key in Copilot MCP config; no changes made.");
                Validate(property.Value);
            }
        }
        else if (element.ValueKind == JsonValueKind.Array) foreach (var item in element.EnumerateArray()) Validate(item);
    }
    static List<Property> Properties(byte[] bytes, int start, out int objectStart)
    {
        var reader = new Utf8JsonReader(bytes.AsSpan(start), new JsonReaderOptions { AllowTrailingCommas = true, CommentHandling = JsonCommentHandling.Skip });
        reader.Read();
        objectStart = start + (int)reader.TokenStartIndex;
        var result = new List<Property>();
        while (reader.Read() && reader.TokenType != JsonTokenType.EndObject)
        {
            var name = reader.GetString()!;
            var propertyStart = start + (int)reader.TokenStartIndex;
            var prefixStart = start + (int)reader.BytesConsumed;
            reader.Read();
            var valueStart = start + (int)reader.TokenStartIndex;
            reader.Skip();
            result.Add(new(name, propertyStart, prefixStart, valueStart, start + (int)reader.BytesConsumed));
        }
        return result;
    }
    static byte[] Insert(byte[] bytes, int start, string name, byte[] value)
    {
        var properties = Properties(bytes, start, out var objectStart);
        var position = properties.Count == 0 ? objectStart + 1 : properties[^1].End;
        var addition = Encoding.UTF8.GetBytes((properties.Count == 0 ? "" : ",") + JsonSerializer.Serialize(name) + ":" + Encoding.UTF8.GetString(value));
        return Edit(bytes, position, position, addition);
    }
    static byte[] Delete(byte[] bytes, List<Property> properties, Property property)
    {
        var index = properties.IndexOf(property);
        var comma = index > 0 ? Comma(bytes, properties[index - 1].End, property.Start)
            : Comma(bytes, property.End, index + 1 < properties.Count ? properties[index + 1].Start : bytes.Length);
        // Remove punctuation separately so comments and whitespace remain byte-identical,
        // including comments a person added inside the removed value.
        byte[] prefix = [.. bytes.AsSpan(property.PrefixStart, property.ValueStart - property.PrefixStart),
            .. Comments(bytes, property.ValueStart, property.End)];
        var result = Edit(bytes, property.Start, property.End, prefix);
        var removed = property.End - property.Start - prefix.Length;
        if (comma >= 0) result = Edit(result, comma < property.Start ? comma : comma - removed,
            (comma < property.Start ? comma : comma - removed) + 1, []);
        return result;
    }
    static List<byte> Comments(byte[] bytes, int start, int end)
    {
        var reader = new Utf8JsonReader(bytes.AsSpan(start, end - start), new JsonReaderOptions { AllowTrailingCommas = true, CommentHandling = JsonCommentHandling.Allow });
        var result = new List<byte>();
        while (reader.Read())
        {
            if (reader.TokenType != JsonTokenType.Comment) continue;
            int from = start + (int)reader.TokenStartIndex, to = start + (int)reader.BytesConsumed;
            // A line comment keeps its line break, or it would swallow the punctuation after it.
            if (bytes[from + 1] == '/') while (to < end && bytes[to - 1] != '\n' && bytes[to] is (byte)'\r' or (byte)'\n') to++;
            result.AddRange(bytes.AsSpan(from, to - from));
        }
        return result;
    }
    static int Comma(byte[] bytes, int start, int end)
    {
        for (var i = start; i < end; i++)
        {
            if (bytes[i] == '/' && i + 1 < end && bytes[i + 1] == '/')
            { while (i < end && bytes[i] != '\n' && bytes[i] != '\r') i++; }
            else if (bytes[i] == '/' && i + 1 < end && bytes[i + 1] == '*')
            { i += 2; while (i + 1 < end && !(bytes[i] == '*' && bytes[i + 1] == '/')) i++; i++; }
            else if (bytes[i] == ',') return i;
            else if (bytes[i] == '}') return -1;
        }
        return -1;
    }
}
