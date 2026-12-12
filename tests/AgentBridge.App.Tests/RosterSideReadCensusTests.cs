using AgentBridge.Host.Core;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Operations;
using Xunit;

namespace AgentBridge.App.Tests;

public sealed class RosterSideReadCensusTests
{
    const string Begin = "<!-- roster-side-read-census -->";
    const string End = "<!-- /roster-side-read-census -->";
    static readonly HashSet<string> SourceReads = typeof(ISessionSource).GetMembers().Select(member => member.Name)
        .Where(name => name is not ("StartAsync" or "SetEndingAsync" or "SetSignInRecoveryAsync" or "DisposeAsync")).ToHashSet();
    static readonly HashSet<string> ProcessReads = typeof(AgentBridge.Host.Core.Processes.IProcessInspector).GetMethods().Select(method => method.Name).ToHashSet();
    [Fact]
    public void Every_non_roster_read_site_in_src_has_an_exact_reviewed_census_entry()
    {
        var root = new DirectoryInfo(AppContext.BaseDirectory);
        while (root is not null && !File.Exists(Path.Combine(root.FullName, "AgentBridge.slnx"))) { root = root.Parent; }
        Assert.NotNull(root);
        var files = Directory.EnumerateFiles(Path.Combine(root.FullName, "src"), "*.cs", SearchOption.AllDirectories)
            .Where(path => !Path.GetRelativePath(root.FullName, path).Split(Path.DirectorySeparatorChar)
                .Any(part => part is "bin" or "obj"))
            .Select(path => (Path: Path.GetRelativePath(root.FullName, path).Replace('\\', '/'), Text: File.ReadAllText(path)))
            .ToArray();
        var actual = Census(files);
        var document = File.ReadAllText(Path.Combine(root.FullName, "docs", "design", "roster-consumer-boundary.md"));
        Assert.Equal(1, document.Split(Begin).Length - 1);
        Assert.Equal(1, document.Split(End).Length - 1);
        var section = document.Split(Begin)[1].Split(End)[0];
        var listed = section.Split('\n').Select(line => line.Trim())
            .Where(line => line.StartsWith("| `src/", StringComparison.Ordinal))
            .SelectMany(line => line.Split('`')[3].Split("; ").Select(site => line.Split('`')[1] + "/" + site)).ToArray();
        Assert.Equal(listed.Length, listed.Distinct(StringComparer.Ordinal).Count());
        Assert.True(actual.SequenceEqual(listed.Order(StringComparer.Ordinal)),
            "Unlisted reads:\n" + string.Join("\n", actual.Except(listed)) +
            "\nRemoved reads (delete their entries):\n" + string.Join("\n", listed.Except(actual)));
        var watch = files.Single(file => file.Path == "src/AgentBridge.Host.Core/Watch/SessionWatchLoop.cs");
        Assert.Contains(watch.Path + "::SessionWatchLoop.Pass::delegate:session x2",
            Census([(watch.Path, watch.Text.Replace("watch.Evaluate(snapshot(),", "watch.Evaluate((snapshot(), snapshot()).Item2,", StringComparison.Ordinal))]));
    }
    [Fact]
    public void Aliases_conditional_access_and_method_groups_cannot_hide_a_second_local_session_read()
    {
        var rows = Census([("src/Probe.cs", """
            using AgentBridge.Host.Core;
            class Probe { void Decide(ISessionSource source) {
                    var alias = source;
                    alias.Get("one"); alias?.Get("two");
                    System.Func<string, AgentBridge.Protocol.Session?> read = alias.Get; alias.Get(123); // An unresolved overload must retain its candidate read.
                    dynamic dynamicSource = source; dynamicSource.Get("dynamic");
            } }
            """)]);
        Assert.Equal(["src/Probe.cs::Probe.Decide::ISessionSource.Get x4", "src/Probe.cs::Probe.Decide::unresolved:Get x1"], rows);
    }
    [Fact]
    public void A_new_read_in_an_existing_member_changes_its_count_and_comments_do_not_count()
    {
        string[] Read(string body) => Census([("src/Probe.cs",
            "using AgentBridge.Host.Core; class Probe { void Decide(ISessionSource source, System.IO.DirectoryInfo dir) { " + body + " } }")]);
        Assert.NotEqual(Read("source.Snapshot();"), Read("source.Snapshot(); source.Snapshot();"));
        Assert.Equal(Read("source.Snapshot();"), Read("source.Snapshot(); /* source.Get(\"ignored\"); */"));
        Assert.NotEqual(Read("_ = dir.GetDirectories()[0];"), Read("_ = dir.GetDirectories()[0].GetDirectories();"));
        Assert.Empty(Read("dir.MoveTo(\"elsewhere\");"));
        Assert.Empty(Census([("src/Probe.cs", "unsafe class Probe { void Decide(string[] array, int* pointer) { _ = array[0]; _ = array?[0]; _ = pointer[0]; } }")]));
    }
    [Theory]
    [InlineData("RandomAccess.Read(handle, buffer, 0);", "RandomAccess.Read"), InlineData("RandomAccess.ReadAsync(handle, buffer, 0);", "RandomAccess.ReadAsync"), InlineData("RandomAccess.GetLength(handle);", "RandomAccess.GetLength")]
    [InlineData("File.ResolveLinkTarget(\"session\", true);", "File.ResolveLinkTarget"), InlineData("Directory.ResolveLinkTarget(\"session\", true);", "Directory.ResolveLinkTarget"), InlineData("info.ResolveLinkTarget(true);", "FileSystemInfo.ResolveLinkTarget")]
    [InlineData("request(\"session.get\", null);", "wire:session.get"), InlineData("request.Invoke(\"session.get\", null);", "wire:session.get"), InlineData("request?.Invoke(\"session.get\", null);", "wire:session.get")]
    [InlineData("endpointRequest(1, \"session.get\", null);", "wire:session.get"), InlineData("channel.CallAsync(\"session.get\", null);", "wire:session.get")]
    [InlineData("Func<string, object, Task<System.Text.Json.JsonElement>> read = channel.RequestAsync;", "wire:<indirect>")]
    [InlineData("ReadSession();", "unresolved:ReadSession"), InlineData("Action read = ReadSession;", "unresolved:ReadSession"), InlineData("Task.Run(ReadSession);", "unresolved:ReadSession"), InlineData("object o = ReadSession;", "unresolved:ReadSession"), InlineData("var session = CurrentSession;", "unresolved:CurrentSession"), InlineData("var session = this.CurrentSession;", "unresolved:CurrentSession"), InlineData("var session = (CurrentSession!);", "unresolved:CurrentSession")]
    [InlineData("System.Text.Json.JsonDocument.ParseAsync(stream);", "JsonDocument.ParseAsync"), InlineData("System.Text.Json.JsonSerializer.Deserialize<object>(stream);", "JsonSerializer.Deserialize"), InlineData("System.Xml.Linq.XDocument.Load(\"session.xml\");", "XDocument.Load"), InlineData("System.Xml.XmlReader.Create(stream);", "XmlReader.Create"), InlineData("System.Xml.Linq.XDocument.Load(default(System.Xml.XmlReader)!);", "XDocument.Load")]
    [InlineData("watcher.Changed += (_, _) => { };", "FileSystemWatcher.Changed"), InlineData("_ = change.FullPath;", "FileSystemEventArgs.FullPath"), InlineData("watcher.WaitForChanged(WatcherChangeTypes.All);", "FileSystemWatcher.WaitForChanged")]
    [InlineData("reader.Peek();", "StreamReader.Peek"), InlineData("stream.BeginRead(buffer, 0, 1, null, null);", "Stream.BeginRead"), InlineData("stream.EndRead(null!);", "Stream.EndRead"), InlineData("new BinaryReader(stream).PeekChar();", "BinaryReader.PeekChar")]
    [InlineData("if (CurrentSession is { }) { }", "unresolved:CurrentSession"), InlineData("if (IsLoaded) { }", "unresolved:IsLoaded"), InlineData("if (!IsLoaded) { }", "unresolved:IsLoaded")]
    [InlineData("if (CurrentSession == null) { }", "unresolved:CurrentSession"), InlineData("if (IsLoaded && true) { }", "unresolved:IsLoaded"), InlineData("_ = IsLoaded ? 1 : 0;", "unresolved:IsLoaded")]
    [InlineData("foreach (var s in CurrentSessions) { }", "unresolved:CurrentSessions"), InlineData("foreach (var (id, value) in CurrentSessions) { }", "unresolved:CurrentSessions"), InlineData("_ = CurrentSessions[0];", "unresolved:CurrentSessions; unresolved:this[]")]
    [InlineData("content.ReadFromJsonAsync<object>();", "HttpContentJsonExtensions.ReadFromJsonAsync"), InlineData("HttpContentJsonExtensions.ReadFromJsonAsync<object>(content);", "HttpContentJsonExtensions.ReadFromJsonAsync")]
    [InlineData("derived.Read();", "SuppliedReader.Read"), InlineData("derivedFile.Read(buffer, 0, 1);", "SuppliedFile.Read")]
    [InlineData("xml.Read();", "XmlReader.Read"), InlineData("xml.ReadAsync();", "XmlReader.ReadAsync"), InlineData("_ = xml.Value;", "XmlReader.Value"), InlineData("new System.Xml.XPath.XPathDocument(\"session.xml\");", "file-open")]
    [InlineData("ledger.Read(\"request\");", "LaunchLedger.Read"), InlineData("status.Read();", "LaunchStatusLedger.Read")]
    [InlineData("ha.ReadAsync();", "IDaemonHomeAssistant.ReadAsync"), InlineData("cachedHa.ReadAsync();", "CachedDaemonHomeAssistant.ReadAsync"), InlineData("daemonHa.ReadAsync();", "DaemonHaReader.ReadAsync")]
    [InlineData("store.Get(\"request\");", "LaunchRequestStore.Get"), InlineData("store.All();", "LaunchRequestStore.All"), InlineData("store.WatchAsync(\"request\", default);", "LaunchRequestStore.WatchAsync"), InlineData("owners.OwnerOf(\"session\");", "LaunchOwnerLog.OwnerOf"), InlineData("store.Expired(\"request\");", "LaunchRequestStore.Expired"), InlineData("store.Intent(\"request\");", "LaunchRequestStore.Intent")]
    [InlineData("_ = monitor.Current;", "UsageMonitor.Current"), InlineData("monitor.Changed += (_, _) => { };", "UsageMonitor.Changed")]
    [InlineData("inspector.GetAgentProcesses(default);", "IProcessInspector.GetAgentProcesses"), InlineData("inspector.Observe(default);", "IProcessInspector.Observe"), InlineData("inspector.FileHolders(\"path\");", "IProcessInspector.FileHolders"), InlineData("inspector.CodexHelperAncestors(1);", "IProcessInspector.CodexHelperAncestors"), InlineData("inspector.IsOwnChild(null!);", "IProcessInspector.IsOwnChild")]
    [InlineData("processInspector.GetAgentProcesses(default);", "SystemProcessInspector.GetAgentProcesses"), InlineData("processInspector.Observe(default);", "SystemProcessInspector.Observe"), InlineData("processInspector.IsOwnChild(null!);", "SystemProcessInspector.IsOwnChild")]
    [InlineData("_ = sdk[\"id\"];", "unresolved:this[]"), InlineData("_ = sdk?[\"id\"];", "unresolved:this[]")]
    [InlineData("socket.ReceiveAsync(new ArraySegment<byte>(buffer), default);", "WebSocket.ReceiveAsync"), InlineData("clientSocket.ReceiveAsync(new ArraySegment<byte>(buffer), default);", "ClientWebSocket.ReceiveAsync")]
    [InlineData("_ = xml[\"state\"];", "XmlReader.this[]"), InlineData("_ = xml?[\"state\"];", "XmlReader.this[]")]
    [InlineData("xml.MoveToContent();", "XmlReader.MoveToContent"), InlineData("xml.MoveToContentAsync();", "XmlReader.MoveToContentAsync"), InlineData("xml.Skip();", "XmlReader.Skip"), InlineData("xml.SkipAsync();", "XmlReader.SkipAsync")]
    [InlineData("xml.MoveToAttribute(\"state\");", "XmlReader.MoveToAttribute"), InlineData("xml.MoveToElement();", "XmlReader.MoveToElement"), InlineData("xml.MoveToFirstAttribute();", "XmlReader.MoveToFirstAttribute"), InlineData("xml.MoveToNextAttribute();", "XmlReader.MoveToNextAttribute")]
    [InlineData("xml.IsStartElement();", "XmlReader.IsStartElement"), InlineData("xml.ResolveEntity();", "XmlReader.ResolveEntity")]
    [InlineData("_ = sessions.All;", "SessionStore.All"), InlineData("_ = sessions.Get(\"one\");", "SessionStore.Get"), InlineData("_ = sessions.Complete;", "SessionStore.Complete"), InlineData("_ = sessions.Unsure;", "SessionStore.Unsure")]
    [InlineData("_ = sessions.Held;", "SessionStore.Held"), InlineData("sessions.Upserted += _ => { };", "SessionStore.Upserted"), InlineData("_ = sessions.ResumeFrom(null);", "SessionStore.ResumeFrom")]
    [InlineData("info.GetAccessControl();", "FileSystemAclExtensions.GetAccessControl"), InlineData("FileSystemAclExtensions.GetAccessControl(info);", "FileSystemAclExtensions.GetAccessControl")]
    [InlineData("new AgentBridge.Transport.EarlyRequest(\"session.get\");", "wire:session.get"), InlineData("new AgentBridge.Transport.EarlyRequest(Op: \"session.get\");", "wire:session.get"), InlineData("new AgentBridge.Transport.EarlyRequest(indirectOp);", "wire:<indirect>")]
    [InlineData("console.ReadScreenAsync(1);", "IConsoleInjector.ReadScreenAsync"), InlineData("worker.ReadScreenAsync(1);", "Worker.ReadScreenAsync"), InlineData("Func<int, Task<string>> read = worker.ReadScreenAsync;", "Worker.ReadScreenAsync")]
    [InlineData("daemon.Read();", "DaemonReader.Read"), InlineData("AgentBridge.Host.Shadow.DaemonReader.ReadShared(\"state\", 1);", "DaemonReader.ReadShared"), InlineData("Func<string> read = daemon.Read;", "DaemonReader.Read")]
    [InlineData("paths.ClaudeRegistration(\"id\");", "AgentHaBridgePaths.ClaudeRegistration"), InlineData("paths.CodexRollout(\"id\");", "AgentHaBridgePaths.CodexRollout"), InlineData("paths.Marker(\"id\");", "AgentHaBridgePaths.Marker")]
    [InlineData("busy.Get(\"id\");", "BusyQueueStore.Get"), InlineData("busy.Tracking(\"id\");", "BusyQueueStore.Tracking"), InlineData("busy.Holder(\"id\");", "BusyQueueStore.Holder"), InlineData("busy.SlotHeld(\"id\");", "BusyQueueStore.SlotHeld"), InlineData("busy.Records();", "BusyQueueStore.Records")]
    [InlineData("snapshot();", "delegate:session"), InlineData("snapshot.Invoke();", "delegate:session"), InlineData("snapshot?.Invoke();", "delegate:session")]
    [InlineData("asyncSnapshot();", "delegate:session"), InlineData("valueSnapshot();", "delegate:session"), InlineData("oneSession();", "delegate:session"), InlineData("nullableSession();", "delegate:session"), InlineData("await CurrentSession;", "unresolved:CurrentSession")]
    [InlineData("_ = host.Hello;", "HostConnection.Hello"), InlineData("_ = host.Status;", "HostConnection.Status"), InlineData("_ = host.Usage;", "HostConnection.Usage"), InlineData("_ = host.Update;", "HostConnection.Update"), InlineData("_ = host.Capabilities;", "HostConnection.Capabilities"), InlineData("host.Changed += () => { };", "HostConnection.Changed")]
    [InlineData("_ = load.Current;", "ProcessLoadSampler.Current"), InlineData("load.Sampled += _ => { };", "ProcessLoadSampler.Sampled")]
    [InlineData("provenance.RoleOf(\"id\");", "LaunchProvenance.RoleOf"), InlineData("provenance.ScopeOf(\"id\");", "LaunchProvenance.ScopeOf"), InlineData("provenance.SessionRoleOf(\"id\", null);", "LaunchProvenance.SessionRoleOf"), InlineData("Func<string, string> read = provenance.RoleOf;", "LaunchProvenance.RoleOf")]
    [InlineData("launcher.LaunchRole(\"id\");", "ISessionLauncher.LaunchRole"), InlineData("launcher.IsFleetWorker(\"id\", null);", "ISessionLauncher.IsFleetWorker"), InlineData("launchService.SessionRoleOf(\"id\", null);", "LaunchService.SessionRoleOf"), InlineData("launchService.LaunchAgentScope(\"id\");", "LaunchService.LaunchAgentScope"), InlineData("Func<string, string> read = launchService.LaunchRole;", "LaunchService.LaunchRole")]
    [InlineData("AgentBridge.Host.Delivery.Claude.ClaudeTranscript.Find(\"path\", \"id\");", "ClaudeTranscript.Find"), InlineData("AgentBridge.Host.Delivery.Claude.ClaudeTranscript.Since(\"path\", \"id\", 0);", "ClaudeTranscript.Since")]
    [InlineData("AgentBridge.Host.Delivery.Copilot.CopilotTranscript.Find(\"path\", \"id\");", "CopilotTranscript.Find"), InlineData("AgentBridge.Host.Delivery.Copilot.CopilotTranscript.Since(\"path\", \"id\", 0);", "CopilotTranscript.Since"), InlineData("callWatch.Read();", "CopilotCallWatch.Read")]
    public void Supplied_handles_link_metadata_and_request_delegates_cannot_hide_an_added_read(string body, string api)
    {
        string[] Read(string calls) => Census([("src/Probe.cs",
            "using System; using System.IO; using System.Net.Http.Json; using System.Threading.Tasks; using AgentBridge.Protocol; using AgentBridge.Host.Delivery; class Probe : Sdk.Client { async Task Decide(Microsoft.Win32.SafeHandles.SafeFileHandle handle, byte[] buffer, FileInfo info, Func<string, object, Task<System.Text.Json.JsonElement>> request, Func<int, string, object, Task<System.Text.Json.JsonElement>> endpointRequest, Channel channel, Stream stream, StreamReader reader, FileSystemWatcher watcher, FileSystemEventArgs change, SuppliedReader derived, SuppliedFile derivedFile, System.Xml.XmlReader xml, AgentBridge.Host.Mcp.McpTools.LaunchLedger ledger, AgentBridge.Host.Delivery.Launch.LaunchStatusLedger status, System.Net.WebSockets.WebSocket socket, System.Net.WebSockets.ClientWebSocket clientSocket, AgentBridge.Host.Shadow.IDaemonHomeAssistant ha, AgentBridge.Host.Shadow.CachedDaemonHomeAssistant cachedHa, AgentBridge.Host.Shadow.DaemonHaReader daemonHa, AgentBridge.Host.Core.Launch.LaunchRequestStore store, AgentBridge.Host.LaunchOwnerLog owners, System.Net.Http.HttpContent content, IConsoleInjector console, Worker worker, AgentBridge.Host.Shadow.DaemonReader daemon, AgentBridge.Host.Shadow.AgentHaBridgePaths paths, AgentBridge.Host.Lite.BusyQueueStore busy, Func<System.Collections.Generic.IReadOnlyList<Session>> snapshot, Func<Task<Session[]>> asyncSnapshot, Func<ValueTask<Session>> valueSnapshot, Func<Session> oneSession, Func<Session?> nullableSession) { " + calls +
            " } AgentBridge.App.Core.SessionStore sessions = null!; AgentBridge.Host.Core.Usage.UsageMonitor monitor = null!; AgentBridge.Host.Core.Processes.IProcessInspector inspector = null!; AgentBridge.Host.Core.Processes.SystemProcessInspector processInspector = null!; Sdk.SessionReader sdk = null!; string indirectOp = null!; AgentBridge.App.Core.HostConnection host = null!; AgentBridge.Host.Core.Load.ProcessLoadSampler load = null!; AgentBridge.Host.Delivery.Launch.LaunchProvenance provenance = null!; AgentBridge.Host.Delivery.Launch.ISessionLauncher launcher = null!; AgentBridge.Host.Delivery.Launch.LaunchService launchService = null!; AgentBridge.Host.Delivery.Copilot.CopilotCallWatch callWatch = null!; } abstract class ReaderBase : StreamReader { } abstract class SuppliedReader : ReaderBase { public override int Read() => 0; } abstract class SuppliedFile : FileStream { public override int Read(byte[] b, int o, int n) => 0; } class Channel { public Task<System.Text.Json.JsonElement> RequestAsync(string op, object data) => null!; } static class Extensions { public static Task<System.Text.Json.JsonElement> CallAsync(this Channel channel, string op, object data) => null!; } namespace AgentBridge.Host.Mcp { static class McpTools { public class LaunchLedger { public object Read(string request) => null!; } } } namespace AgentBridge.Host.Delivery.Launch { class LaunchStatusLedger { public object Read() => null!; } class LaunchProvenance { public string RoleOf(string id) => null!; public string ScopeOf(string id) => null!; public string SessionRoleOf(string id, object process) => null!; } interface ISessionLauncher { string LaunchRole(string id); bool IsFleetWorker(string id, object process); } class LaunchService : ISessionLauncher { public string LaunchRole(string id) => null!; public bool IsFleetWorker(string id, object process) => false; public string SessionRoleOf(string id, object process) => null!; public string LaunchAgentScope(string id) => null!; } } namespace AgentBridge.Host.Shadow { interface IDaemonHomeAssistant { Task<object> ReadAsync(); } class CachedDaemonHomeAssistant : IDaemonHomeAssistant { public Task<object> ReadAsync() => null!; } class DaemonHaReader { public Task<object> ReadAsync() => null!; } class DaemonReader { public string Read() => \"\"; public static string ReadShared(string path, long max) => \"\"; } class AgentHaBridgePaths { public object ClaudeRegistration(string id) => null!; public string CodexRollout(string id) => \"\"; public string Marker(string id) => \"\"; } } namespace AgentBridge.Host { class LaunchOwnerLog { public string OwnerOf(string session) => null!; } } namespace AgentBridge.App.Core { class SessionStore { public object All => null!; public object Get(string id) => null!; public object Held => null!; public bool Complete => true; public bool Unsure => false; public event Action<object> Upserted; public object ResumeFrom(string instance) => null!; } } namespace AgentBridge.Transport { public sealed record EarlyRequest(string Op, object Data = null); }" +
            " namespace AgentBridge.Host.Delivery { interface IConsoleInjector { Task<string> ReadScreenAsync(int id); } class Worker : IConsoleInjector { public Task<string> ReadScreenAsync(int id) => null!; } } namespace AgentBridge.Host.Lite { class BusyQueueStore { public object Get(string id) => null!; public object Tracking(string id) => null!; public object Holder(string id) => null!; public bool SlotHeld(string id) => false; public object Records() => null!; } } namespace AgentBridge.Host.Delivery.Claude { static class ClaudeTranscript { public static object Find(string path, string id) => null!; public static object Since(string path, string id, long from) => null!; } } namespace AgentBridge.Host.Delivery.Copilot { static class CopilotTranscript { public static object Find(string path, string id) => null!; public static object Since(string path, string id, long from) => null!; } class CopilotCallWatch { public object Read() => null!; } }")]);
        Assert.Equal(api.Split("; ").Select(value => "src/Probe.cs::Probe.Decide::" + value + " x1"), Read(body));
        Assert.Equal(api.Split("; ").Select(value => "src/Probe.cs::Probe.Decide::" + value + " x2"), Read("{ " + body + " } { " + body + " }"));
    }
    [Theory]
    [InlineData("_ = source[\"id\"];", "unresolved:this[]"), InlineData("_ = source?[\"id\"];", "unresolved:this[]")]
    [InlineData("request(\"session.get\", null);", "wire:session.get"), InlineData("((request))(\"session.get\", null);", "wire:session.get")]
    [InlineData("request(op: \"session.get\", data: null);", "wire:session.get"), InlineData("request(indirectOp, null);", "wire:<indirect>")]
    [InlineData("ZipFile.OpenRead(\"session.zip\");", "ZipFile.OpenRead"), InlineData("ZipFile.Open(\"session.zip\", ZipArchiveMode.Read);", "ZipFile.Open")]
    [InlineData("ZipFile.OpenAsync(\"session.zip\", ZipArchiveMode.Read);", "ZipFile.OpenAsync"), InlineData("entry.OpenAsync();", "ZipArchiveEntry.OpenAsync")]
    [InlineData("ZipArchive.CreateAsync(stream, ZipArchiveMode.Read, false, null);", "ZipArchive.CreateAsync")]
    [InlineData("new ZipArchive(stream);", "file-open"), InlineData("_ = archive.Entries;", "ZipArchive.Entries"), InlineData("archive.GetEntry(\"session\");", "ZipArchive.GetEntry")]
    [InlineData("entry.Open();", "ZipArchiveEntry.Open"), InlineData("_ = entry.FullName;", "ZipArchiveEntry.FullName"), InlineData("_ = entry.Length;", "ZipArchiveEntry.Length")]
    [InlineData("ZipFile.ExtractToDirectory(\"session.zip\", \"out\");", "ZipFile.ExtractToDirectory"), InlineData("entry.ExtractToFile(\"session\");", "ZipFileExtensions.ExtractToFile")]
    [InlineData("launches.Capture(\"id\");", "LiteLaunchLog.Capture"), InlineData("launches.PermissionsOf(\"id\");", "LiteLaunchLog.PermissionsOf")]
    [InlineData("known.PermissionsOf(\"id\");", "ILiteLaunches.PermissionsOf"), InlineData("known.HasForcedAskProof(\"id\");", "ILiteLaunches.HasForcedAskProof"), InlineData("known.LaunchSessionOf(\"id\");", "ILiteLaunches.LaunchSessionOf")]
    [InlineData("other.PermissionsOf(\"id\");", "OtherLaunches.PermissionsOf"), InlineData("other.HasForcedAskProof(\"id\");", "OtherLaunches.HasForcedAskProof"), InlineData("other.LaunchSessionOf(\"id\");", "OtherLaunches.LaunchSessionOf"), InlineData("launches.LaunchSessionOf(\"id\");", "LiteLaunchLog.LaunchSessionOf")]
    public void Dynamic_archive_and_cached_launch_reads_cannot_hide_an_added_occurrence(string body, string api)
    {
        string[] Read(string calls) => Census([("src/Probe.cs", """
            using System.IO; using System.IO.Compression; using AgentBridge.Host.Lite;
            class Probe { void Decide(dynamic source, dynamic request, string indirectOp, Stream stream, ZipArchive archive, ZipArchiveEntry entry, LiteLaunchLog launches, ILiteLaunches known, OtherLaunches other) {
            """ + calls + """
            } }
            namespace AgentBridge.Host.Lite {
                interface ILiteLaunches { string PermissionsOf(string id); bool HasForcedAskProof(string id); string LaunchSessionOf(string id); }
                class LiteLaunchLog : ILiteLaunches { public object Capture(string id) => null; public string PermissionsOf(string id) => null; public bool HasForcedAskProof(string id) => false; public string LaunchSessionOf(string id) => null; }
                class OtherLaunches : ILiteLaunches { public string PermissionsOf(string id) => null; public bool HasForcedAskProof(string id) => false; public string LaunchSessionOf(string id) => null; }
            }
            """)]);
        Assert.Equal(["src/Probe.cs::Probe.Decide::" + api + " x1"], Read(body));
        Assert.Equal(["src/Probe.cs::Probe.Decide::" + api + " x2"], Read("{ " + body + " } { " + body + " }"));
    }
    [Theory]
    [InlineData("source[\"id\"]", "source[\"id\"][\"next\"]"), InlineData("this[\"state\"]", "this[\"state\"][\"next\"]")]
    [InlineData("source?[\"id\"]", "source?[\"id\"][\"next\"]"), InlineData("this?[\"state\"]", "this?[\"state\"][\"next\"]")]
    public void Chained_dynamic_and_inherited_indexers_have_distinct_census_positions(string once, string twice)
    {
        string[] Read(string expression) => Census([("src/Probe.cs", "class Probe : Sdk.Client { void Decide(dynamic source) { _ = " + expression + "; } }")]);
        Assert.Equal(["src/Probe.cs::Probe.Decide::unresolved:this[] x1"], Read(once));
        Assert.Equal(["src/Probe.cs::Probe.Decide::unresolved:this[] x2"], Read(twice));
    }
    [Theory]
    [InlineData("SessionWatchLoop", "held();", "held"), InlineData("SessionWatchLoop", "held.Invoke();", "held"), InlineData("SessionWatchLoop", "held?.Invoke();", "held"), InlineData("SessionWatchLoop", "this.held();", "held")]
    [InlineData("SessionWatch", "ownerOf(\"id\");", "ownerOf"), InlineData("SessionWatch", "ended(\"id\");", "ended"), InlineData("SessionWatch", "this.ownerOf(\"id\");", "ownerOf"), InlineData("SessionWatch", "this.ended(\"id\");", "ended")]
    [InlineData("SessionWatchLoop", "var readHeld = held; readHeld();", "held"), InlineData("SessionWatchLoop", "var read = held; var alias = read; alias?.Invoke();", "held")]
    [InlineData("SessionWatch", "var readOwner = ownerOf; readOwner(\"id\");", "ownerOf"), InlineData("SessionWatch", "var readEnded = ended; readEnded(\"id\");", "ended")]
    [InlineData("SessionWatch", "var read = ownerOf; read.Invoke(\"id\");", "ownerOf"), InlineData("SessionWatch", "var read = ended; ((read))(\"id\");", "ended")]
    public void Scalar_watch_callbacks_count_each_read(string owner, string body, string api)
    {
        string[] Read(string calls) => Census([("src/Probe.cs", "using System; namespace AgentBridge.Host.Core.Watch; class " + owner + " { Func<bool> held = null!; Func<string, string?> ownerOf = null!; Func<string, bool> ended = null!; void Decide() { " + calls + " } }")]);
        Assert.Equal(["src/Probe.cs::" + owner + ".Decide::delegate:" + api + " x1"], Read(body));
        Assert.Equal(["src/Probe.cs::" + owner + ".Decide::delegate:" + api + " x2"], Read("{ " + body + " } { " + body + " }"));
    }
    [Theory]
    [InlineData("evidence(default);", "delegate:session"), InlineData("evidence.Invoke(default);", "delegate:session"), InlineData("evidence?.Invoke(default);", "delegate:session"), InlineData("Git.Run(\"repo\", []);", "Git.Run"), InlineData("Func<string, string[], object> read = Git.Run;", "Git.Run")]
    [InlineData("usage.Read();", "IWorktreeUsage.Read"), InlineData("held.Read();", "HeldWorktreeUsage.Read"), InlineData("restoring.Read();", "RestoreWorktreeUsage.Read"), InlineData("agents.Read();", "AgentWorktreeUsage.Read"), InlineData("launcher.LaunchStatuses();", "ISessionLauncher.LaunchStatuses"), InlineData("service.LaunchStatuses();", "LaunchService.LaunchStatuses")]
    [InlineData("channel.Events.ReadAllAsync(default);", "ChannelReader.ReadAllAsync; IClientChannel.Events"), InlineData("local.Events.ReadAllAsync(default);", "ChannelReader.ReadAllAsync; LocalChannel.Events"), InlineData("_ = secure.Events;", "SecureChannel.Events"), InlineData("events.ReadAsync(default);", "ChannelReader.ReadAsync"), InlineData("events.TryRead(out _);", "ChannelReader.TryRead"), InlineData("events.WaitToReadAsync(default);", "ChannelReader.WaitToReadAsync"), InlineData("derived.ReadAsync(default);", "DerivedReader.ReadAsync")]
    [InlineData("_ = Capabilities.Contains(\"capability\");", "HostConnection.Capabilities"), InlineData("_ = this.Capabilities.Contains(\"capability\");", "HostConnection.Capabilities")]
    [InlineData("AgentBridge.Host.Core.Load.IProcessTable table = null!; table.Read();", "IProcessTable.Read"), InlineData("AgentBridge.Host.Core.Load.SystemProcessTable table = null!; table.Read();", "SystemProcessTable.Read")]
    [InlineData("process(\"id\");", "delegate:session"), InlineData("process?.Invoke(\"id\");", "delegate:session"), InlineData("processes();", "delegate:session"), InlineData("asyncProcess();", "delegate:session")]
    [InlineData("screen(\"id\");", "delegate:session"), InlineData("screen?.Invoke(\"id\");", "delegate:session"), InlineData("asyncScreen();", "delegate:session"), InlineData("screens.Get(\"id\");", "LaneScreens.Get"), InlineData("Func<string, (bool?, bool?)> read = screens.Get;", "LaneScreens.Get")]
    [InlineData("SystemProcessInspector.ReadCommandLine(1);", "SystemProcessInspector.ReadCommandLine"), InlineData("AgentBridge.Host.Core.Processes.SystemProcessInspector.ReadCommandLine(1);", "SystemProcessInspector.ReadCommandLine"), InlineData("Func<int, string?> read = SystemProcessInspector.ReadCommandLine;", "SystemProcessInspector.ReadCommandLine")]
    public void Evidence_git_worktree_status_and_event_consumers_count_each_read(string body, string api)
    {
        string[] Read(string calls) => Census([("src/Probe.cs",
            "using System; using System.Threading; using System.Threading.Tasks; using System.Threading.Channels; using AgentBridge.Host.Core; using AgentBridge.Host.Core.Processes; using AgentBridge.Host.Lite; using AgentBridge.Host.Reaping; using AgentBridge.Host.Delivery.Launch; using AgentBridge.Transport; class Probe : AgentBridge.App.Core.HostConnection { void Decide(Func<CancellationToken, Task<SessionReaperEvidence>> evidence, IWorktreeUsage usage, HeldWorktreeUsage held, RestoreWorktreeUsage restoring, AgentWorktreeUsage agents, ISessionLauncher launcher, LaunchService service, IClientChannel channel, AgentBridge.Local.LocalChannel local, SecureChannel secure, ChannelReader<ChannelEvent> events, DerivedReader derived, Func<string, SessionProcess?> process, Func<Task<SessionProcess[]>> processes, Func<ValueTask<SessionProcess?>> asyncProcess, Func<string, (bool? Idle, bool? Empty)> screen, Func<Task<(bool?, bool?)>> asyncScreen, LaneScreens screens) { " + calls + " } } abstract class DerivedReader : ChannelReader<ChannelEvent> { public override ValueTask<ChannelEvent> ReadAsync(CancellationToken ct = default) => default; }" +
            " namespace AgentBridge.Host.Reaping { class SessionReaperEvidence { } } namespace AgentBridge.Host.Delivery.Launch { static class Git { public static object Run(string directory, string[] arguments) => null; } interface IWorktreeUsage { object Read(); } class HeldWorktreeUsage : IWorktreeUsage { public object Read() => null; } class RestoreWorktreeUsage : IWorktreeUsage { public object Read() => null; } class AgentWorktreeUsage : IWorktreeUsage { public object Read() => null; } interface ISessionLauncher { object LaunchStatuses(); } class LaunchService : ISessionLauncher { public object LaunchStatuses() => null; } }" +
            " namespace AgentBridge.Transport { class ChannelEvent { } interface IClientChannel { ChannelReader<ChannelEvent> Events { get; } } class SecureChannel { public ChannelReader<ChannelEvent> Events => null; } } namespace AgentBridge.Local { class LocalChannel : IClientChannel { public ChannelReader<ChannelEvent> Events => null; } } namespace AgentBridge.App.Core { class HostConnection { public System.Collections.Generic.HashSet<string> Capabilities => null; } } namespace AgentBridge.Host.Lite { class LaneScreens { public (bool?, bool?) Get(string id) => default; } }")]);
        Assert.Equal(api.Split("; ").Select(value => "src/Probe.cs::Probe.Decide::" + value + " x1"), Read(body));
        Assert.Equal(api.Split("; ").Select(value => "src/Probe.cs::Probe.Decide::" + value + " x2"), Read("{ " + body + " } { " + body + " }"));
    }
    [Fact]
    public void Protocol_aliases_and_raw_file_reads_are_recorded_without_executing_them()
    {
        var rows = Census([("src/Probe.cs", """
            using IO = System.IO.File;
            class Probe { void Decide() {
                    const string op = "sessions.subscribe"; CallAsync(op);
                    Ask("session.get"); AskPeer("peer", "account", "usage.get"); DefaultAsk(ignored: 1);
                    CallAsync("new.session.probe"); CallAsync(System.Console.ReadLine()!);
                    IO.ReadAllText("events.jsonl"); System.IO.StreamReader reader = new("session.json");
                    _ = new System.IO.FileInfo("events.jsonl").LastWriteTimeUtc; System.Diagnostics.Process.GetProcesses(); _ = new System.Diagnostics.ProcessStartInfo("git");
                    _ = new System.Net.Http.HttpClient().GetStringAsync("https://example.invalid");
                    _ = System.Net.Http.Json.HttpClientJsonExtensions.GetFromJsonAsync<object>(new System.Net.Http.HttpClient(), "https://example.invalid");
                    System.Console.WriteLine("load");
                    MissingType local; void Local(MissingType parameter) { } _ = local as MissingType; _ = local is MissingType;
                    System.Text.Json.JsonDocument.Parse("{}"); System.Text.Json.JsonSerializer.Serialize(new System.IO.MemoryStream(), 1); System.Xml.Linq.XDocument.Parse("<a/>"); // Non-stream parses and writes are not reads.
                    Observe(null!);
            #if AGENT_BRIDGE_HOSTW
                    IO.ReadAllText("hostw.json");
            #else
                    IO.ReadAllText("host.json");
            #endif
                }
                void CallAsync(string op) {}
                void Ask(string op) {}
                void AskPeer(string peer, string account, string op) {}
                void DefaultAsk(string op = "session.get", int ignored = 0) {}
                void Observe(AgentBridge.HomeAssistant.IHomeAssistant ha) { ha.WatchAsync(); ha.PublishAsync(); }
            }
            namespace AgentBridge.HomeAssistant { interface IHomeAssistant { void WatchAsync(); void PublishAsync(); } }
            class Reader : System.IO.StreamReader { public Reader(string path) : base(path) { } }
            class Primary(string path) : System.IO.StreamReader(path);
            """)]);
        Assert.Equal([
            "src/Probe.cs::Primary..ctor::file-open x1", "src/Probe.cs::Probe.Decide::File.ReadAllText x3", "src/Probe.cs::Probe.Decide::FileSystemInfo.LastWriteTimeUtc x1",
            "src/Probe.cs::Probe.Decide::HttpClient.GetStringAsync x1", "src/Probe.cs::Probe.Decide::HttpClientJsonExtensions.GetFromJsonAsync x1", "src/Probe.cs::Probe.Decide::Process.GetProcesses x1",
            "src/Probe.cs::Probe.Decide::file-open x1", "src/Probe.cs::Probe.Decide::open:ProcessStartInfo x1", "src/Probe.cs::Probe.Decide::wire:<indirect> x1",
            "src/Probe.cs::Probe.Decide::wire:new.session.probe x1", "src/Probe.cs::Probe.Decide::wire:session.get x2", "src/Probe.cs::Probe.Decide::wire:sessions.subscribe x1",
            "src/Probe.cs::Probe.Decide::wire:usage.get x1", "src/Probe.cs::Probe.Observe::IHomeAssistant.WatchAsync x1", "src/Probe.cs::Reader..ctor::file-open x1"], rows);
    }
    static string[] Census((string Path, string Text)[] files)
    {
        // Retain both product/platform arms without executing production source.
        var sites = new Dictionary<(string Path, int Position, string Api), string>();
        foreach (var symbols in new[] { Array.Empty<string>(), new[] { "WINDOWS", "AGENT_BRIDGE_HOSTW", "INJECTOR" } })
        {
            var trees = files.Select(file => CSharpSyntaxTree.ParseText(file.Text,
                new CSharpParseOptions(preprocessorSymbols: symbols), file.Path)).ToArray();
            foreach (var source in trees)
            {
                var directives = source.GetRoot().DescendantTrivia(descendIntoTrivia: true).Select(trivia => trivia.GetStructure())
                    .Where(node => node is IfDirectiveTriviaSyntax or ElifDirectiveTriviaSyntax).ToArray();
                Assert.True(directives.Length <= 1, "Review multiple/nested conditional configurations before extending the census.");
                foreach (var directive in directives)
                {
                    var condition = directive!.ChildNodes().OfType<ExpressionSyntax>().Single();
                    Assert.True(condition is IdentifierNameSyntax or PrefixUnaryExpressionSyntax { Operand: IdentifierNameSyntax }, "Review new conditional configurations before extending the census.");
                    Assert.All(condition.DescendantNodesAndSelf().OfType<IdentifierNameSyntax>(),
                        name => Assert.Contains(name.Identifier.ValueText, new[] { "WINDOWS", "AGENT_BRIDGE_HOSTW", "INJECTOR" }));
                }
            }
            var references = ((string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")!).Split(Path.PathSeparator)
                .Append(typeof(ISessionSource).Assembly.Location).Distinct(StringComparer.Ordinal)
                .Select(path => MetadataReference.CreateFromFile(path));
            var compilation = CSharpCompilation.Create("SideReadCensus", trees.Append(CSharpSyntaxTree.ParseText(
                "global using System; global using System.IO; global using System.Linq; global using System.Collections.Generic; global using System.Net.Http; global using System.Threading; global using System.Threading.Tasks;")),
                references, new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));
            foreach (var tree in trees)
            {
                var model = compilation.GetSemanticModel(tree);
                foreach (var node in tree.GetRoot().DescendantNodes())
                {
                    if (node is MemberAccessExpressionSyntax or MemberBindingExpressionSyntax or ElementAccessExpressionSyntax or ElementBindingExpressionSyntax or IdentifierNameSyntax or GenericNameSyntax)
                    {
                        if (node is SimpleNameSyntax id && (id.Parent is MemberAccessExpressionSyntax accessName && accessName.Name == id || id.Parent is MemberBindingExpressionSyntax))
                            continue;
                        var binding = model.GetSymbolInfo(node);
                        if (binding.Symbol is null && binding.CandidateSymbols.IsEmpty)
                        {
                            var receiver = node switch { MemberAccessExpressionSyntax access => access.Expression, ElementAccessExpressionSyntax access => access.Expression, MemberBindingExpressionSyntax or ElementBindingExpressionSyntax => node.Ancestors().OfType<ConditionalAccessExpressionSyntax>().First().Expression, _ => null };
                            var kind = receiver is null ? TypeKind.Unknown : model.GetTypeInfo(receiver).Type?.TypeKind;
                            // Unbound bare names used as calls, arguments, values or method groups can be hidden reads too.
                            var parent = node.Ancestors().First(value => value is not (ParenthesizedExpressionSyntax or PostfixUnaryExpressionSyntax));
                            var readName = node switch
                            {
                                MemberAccessExpressionSyntax access => access.Name.Identifier.ValueText,
                                MemberBindingExpressionSyntax access => access.Name.Identifier.ValueText,
                                ElementAccessExpressionSyntax or ElementBindingExpressionSyntax when kind is not (TypeKind.Array or TypeKind.Pointer or TypeKind.FunctionPointer or TypeKind.Unknown or null) => "this[]",
                                SimpleNameSyntax simple when simple.Parent is InvocationExpressionSyntax && simple.Identifier.ValueText != "nameof" ||
                                    simple.Parent is ArgumentSyntax { Parent.Parent: not InvocationExpressionSyntax { Expression: IdentifierNameSyntax { Identifier.ValueText: "nameof" } } } ||
                                    parent is EqualsValueClauseSyntax or ReturnStatementSyntax or ArrowExpressionClauseSyntax or AwaitExpressionSyntax or IfStatementSyntax or WhileStatementSyntax or DoStatementSyntax or ForStatementSyntax or ConditionalExpressionSyntax or IsPatternExpressionSyntax or PrefixUnaryExpressionSyntax or SwitchStatementSyntax or SwitchExpressionSyntax ||
                                    parent is CommonForEachStatementSyntax each && each.Expression.Span.Contains(simple.Span) || parent is ElementAccessExpressionSyntax element && element.Expression.Span.Contains(simple.Span) ||
                                    parent is BinaryExpressionSyntax binary && (binary.Left.Span.Contains(simple.Span) || !binary.IsKind(SyntaxKind.IsExpression) && !binary.IsKind(SyntaxKind.AsExpression)) ||
                                    parent is AssignmentExpressionSyntax assignment && !assignment.Left.Span.Contains(simple.Span) ||
                                    model.GetTypeInfo(simple).ConvertedType is { TypeKind: TypeKind.Delegate } or { SpecialType: SpecialType.System_Object or SpecialType.System_Delegate or SpecialType.System_MulticastDelegate } => simple.Identifier.ValueText,
                                _ => ""
                            };
                            if (kind == TypeKind.Dynamic || readName.Length > 0 && readName is not ("GetType" or "GetHashCode" or "Equals" or "ToString"))
                                Add(node, "unresolved:" + readName);
                        }
                        foreach (var member in binding.Symbol is { } bound ? [bound] : binding.CandidateSymbols)
                        {
                            if (ReadApi(member) is { } api) { Add(node, api); }
                        }
                    }
                    // Derived readers open through base(...) chaining, not `new`.
                    if (node switch { BaseObjectCreationExpressionSyntax => model.GetTypeInfo(node).Type, PrimaryConstructorBaseTypeSyntax primary => model.GetTypeInfo(primary.Type).Type, ConstructorInitializerSyntax => model.GetSymbolInfo(node).Symbol?.ContainingType, _ => null } is { } createdType)
                    {
                        if (createdType.ToDisplayString() is "System.IO.FileStream" or "System.IO.StreamReader" or "System.Xml.XPath.XPathDocument" or "System.IO.Compression.ZipArchive") { Add(node, "file-open"); }
                        else if (createdType.ToDisplayString() == "System.Diagnostics.ProcessStartInfo") { Add(node, "open:ProcessStartInfo"); }
                        else if (createdType.TypeKind == TypeKind.Error) { Add(node, "open:unresolved:" + createdType.Name); }
                    }
                    if (node is InvocationExpressionSyntax || node is BaseObjectCreationExpressionSyntax && model.GetTypeInfo(node).Type?.ToDisplayString() == "AgentBridge.Transport.EarlyRequest" ||
                        node is (MemberAccessExpressionSyntax or MemberBindingExpressionSyntax or SimpleNameSyntax) && model.GetOperation(node) is IMethodReferenceOperation)
                    {
                        var call = node as InvocationExpressionSyntax;
                        var name = (call?.Expression ?? node) switch { MemberAccessExpressionSyntax access => access.Name, MemberBindingExpressionSyntax access => access.Name, SimpleNameSyntax simple => simple, _ => null };
                        var binding = model.GetSymbolInfo(node);
                        var method = binding.Symbol as IMethodSymbol ?? binding.CandidateSymbols.OfType<IMethodSymbol>().FirstOrDefault();
                        if (method is { MethodKind: MethodKind.DelegateInvoke } && ReturnsSession(method.ReturnType)) { Add(node, "delegate:session"); }
                        // Conservatively retain matching watch delegates, including local aliases and reassignment.
                        if (method is { MethodKind: MethodKind.DelegateInvoke } &&
                            (model.GetEnclosingSymbol(node.SpanStart)?.ContainingType?.ToDisplayString(), method.Parameters.Length, method.ReturnType.SpecialType) is ("AgentBridge.Host.Core.Watch.SessionWatchLoop", 0, SpecialType.System_Boolean) or ("AgentBridge.Host.Core.Watch.SessionWatch", 1, SpecialType.System_String or SpecialType.System_Boolean))
                        { Add(node, "delegate:" + (method.Parameters.Length == 0 ? "held" : method.ReturnType.SpecialType == SpecialType.System_String ? "ownerOf" : "ended")); }
                        var operation = method?.Parameters.FirstOrDefault(parameter => parameter.Name == "op" ||
                            method.ContainingType.ToDisplayString() == "AgentBridge.Transport.EarlyRequest" && parameter.Name == "Op") ??
                            (method is { MethodKind: MethodKind.DelegateInvoke } && method.Parameters.Any(p => p.Type.SpecialType == SpecialType.System_Object)
                                ? method.Parameters.FirstOrDefault(p => p.Type.SpecialType == SpecialType.System_String) : null);
                        var wireCall = operation is not null || name?.Identifier.ValueText is "CallAsync" or "CallOrderedAsync" or "RequestAsync" or "RequestOrderedAsync" or "ExtraAsync" ||
                            name is GenericNameSyntax { Identifier.ValueText: "ReadAsync" } ||
                            call is not null && call.Expression is not (MemberAccessExpressionSyntax or MemberBindingExpressionSyntax) && model.GetTypeInfo(call.Expression).Type?.TypeKind == TypeKind.Dynamic;
                        if (!wireCall && name?.Identifier.ValueText == "HelloAsync") { Add(node, "wire:hello"); }
                        if (wireCall)
                        {
                            var arguments = node is BaseObjectCreationExpressionSyntax creation ? creation.ArgumentList?.Arguments : call?.ArgumentList.Arguments;
                            var mapped = (model.GetOperation(node) switch { IInvocationOperation invocation => invocation.Arguments, IObjectCreationOperation construction => construction.Arguments, _ => [] })
                                .FirstOrDefault(arg => operation is not null && arg.Parameter?.Name == operation.Name);
                            SyntaxNode argument = mapped?.Syntax ?? arguments?.FirstOrDefault(arg => arg.NameColon?.Name.Identifier.ValueText == (operation?.Name ?? "op")) ??
                                (operation is not null ? arguments?.ElementAtOrDefault(operation.Ordinal) : arguments?.FirstOrDefault()) ?? node;
                            var constant = argument is ArgumentSyntax explicitArgument ? model.GetConstantValue(explicitArgument.Expression) : mapped?.Value.ConstantValue ?? default;
                            var op = constant is { HasValue: true, Value: string value } ? value : "<indirect>";
                            if (op is not ("fleet.list" or "fleet.find")) { Add(argument, "wire:" + op); }
                        }
                    }
                }
                void Add(SyntaxNode node, string api)
                {
                    var owner = node.Ancestors().OfType<BaseTypeDeclarationSyntax>().FirstOrDefault()?.Identifier.ValueText ?? "Program";
                    var member = node.Ancestors().FirstOrDefault(n => n is BaseListSyntax or MemberDeclarationSyntax and not BaseTypeDeclarationSyntax);
                    var name = member switch
                    {
                        MethodDeclarationSyntax method => method.Identifier.ValueText,
                        ConstructorDeclarationSyntax or BaseListSyntax => ".ctor",
                        PropertyDeclarationSyntax property => property.Identifier.ValueText,
                        FieldDeclarationSyntax field => field.Declaration.Variables.First().Identifier.ValueText,
                        _ => "<top-level>"
                    };
                    var position = node switch { MemberAccessExpressionSyntax access => access.Name.SpanStart, ElementAccessExpressionSyntax access => access.ArgumentList.SpanStart, ElementBindingExpressionSyntax access => access.ArgumentList.SpanStart, _ => node.SpanStart };
                    sites[(tree.FilePath, position, api)] = tree.FilePath + "::" + owner + "." + name + "::" + api;
                }
            }
        }
        return sites.Values.GroupBy(site => site, StringComparer.Ordinal)
            .Select(group => group.Key + " x" + group.Count()).Order(StringComparer.Ordinal).ToArray();
    }
    static IEnumerable<INamedTypeSymbol> Hierarchy(INamedTypeSymbol? type)
    {
        for (; type is not null; type = type.BaseType) { yield return type; }
    }
    static bool Implements(INamedTypeSymbol? type, string name) => type?.ToDisplayString() == name || type?.AllInterfaces.Any(i => i.ToDisplayString() == name) == true;
    static bool ReturnsSession(ITypeSymbol type) => (type.Name, type.ContainingNamespace?.ToDisplayString()) is ("Session", "AgentBridge.Protocol") or ("SessionReaperEvidence", "AgentBridge.Host.Reaping") or ("SessionProcess", "AgentBridge.Host.Core") ||
        type is INamedTypeSymbol { IsTupleType: true, TupleElements.Length: 2 } tuple && tuple.TupleElements.All(element => element.Type is INamedTypeSymbol { OriginalDefinition.SpecialType: SpecialType.System_Nullable_T, TypeArguments: [{ SpecialType: SpecialType.System_Boolean }] }) ||
        type is IArrayTypeSymbol array && ReturnsSession(array.ElementType) || type is INamedTypeSymbol named && named.TypeArguments.Any(ReturnsSession);
    static string? ReadApi(ISymbol member)
    {
        var type = member.ContainingType;
        var name = member.Name;
        if (Implements(type, "AgentBridge.Host.Core.ISessionSource") && SourceReads.Contains(name)) { return "ISessionSource." + name; }
        if (Implements(type, "AgentBridge.HomeAssistant.IHomeAssistant") && member is IMethodSymbol or IPropertySymbol &&
            name is not ("PublishAsync" or "RenameEntityAsync" or "CallServiceAsync" or "DeleteImageAsync" or "CreateInputBooleanAsync" or "DeleteInputBooleanAsync" or "SetEntityNameAsync" or "Dispose" or "DisposeAsync")) { return "IHomeAssistant." + name; }
        var read = type?.ToDisplayString() switch
        {
            "AgentBridge.App.Core.SessionStore" => member is IPropertySymbol or IEventSymbol || name is "Get" or "ResumeFrom",
            "AgentBridge.App.Core.HostConnection" => name is "Hello" or "Status" or "Usage" or "Update" or "Capabilities" or "Changed",
            "AgentBridge.Host.Core.Usage.UsageMonitor" or "AgentBridge.Host.Core.Load.ProcessLoadSampler" => member is IPropertySymbol or IEventSymbol,
            "AgentBridge.Host.Delivery.Launch.LaunchProvenance" => name is "Matches" or "Contains" or "IsFleetWorker" or "IsAgentLaunched" or "AgentOriginKept" or "WasFleetLaunched" or "HasFleetLaunchProvenance" or "RoleOf" or "ScopeOf" or "RoleKept" or "SessionRoleOf" or "DisplayRoleOf" or "SessionRoleKept" or "DisplayRoleKept" or "DepthKept",
            "AgentBridge.Host.Delivery.Claude.ClaudeTranscript" or "AgentBridge.Host.Delivery.Copilot.CopilotTranscript" => name is "Find" or "Since",
            "AgentBridge.Host.Delivery.Copilot.CopilotCallWatch" => name == "Read",
            "AgentBridge.Host.Shadow.DaemonReader" => name is "Read" or "ReadShared",
            "AgentBridge.Host.Shadow.AgentHaBridgePaths" => name is "ClaudeRegistration" or "CodexRollout" or "Marker",
            "AgentBridge.Host.Shadow.DaemonHaReader" => name == "ReadAsync",
            "AgentBridge.Host.Lite.BusyQueueStore" => name is "Get" or "Tracking" or "Holder" or "SlotHeld" or "Records",
            "AgentBridge.Host.Lite.LaneScreens" => name == "Get",
            "AgentBridge.Host.Core.Processes.SystemProcessInspector" => ProcessReads.Contains(name) || name == "ReadCommandLine",
            "AgentBridge.Host.Mcp.McpTools.LaunchLedger" or "AgentBridge.Host.Delivery.Launch.LaunchStatusLedger" => name == "Read",
            "AgentBridge.Host.Core.Launch.LaunchRequestStore" => name is "Get" or "All" or "WatchAsync" or "Expired" or "Intent",
            "AgentBridge.Host.LaunchOwnerLog" => name == "OwnerOf",
            "AgentBridge.Host.Delivery.Launch.Git" => name == "Run",
            "AgentBridge.Transport.SecureChannel" => name == "Events",
            "System.IO.Path" => name == "Exists",
            "System.Diagnostics.Process" or "System.Diagnostics.ProcessStartInfo" or "System.Net.Http.HttpClient" or "System.Net.Http.HttpMessageInvoker" or "System.Net.Http.HttpContent" => member is IMethodSymbol or IPropertySymbol,
            _ => Implements(type, "AgentBridge.Host.Core.Processes.IProcessInspector") && ProcessReads.Contains(name) ||
                Implements(type, "AgentBridge.Host.Core.Load.IProcessTable") && name == "Read" ||
                Implements(type, "AgentBridge.Host.Delivery.IConsoleInjector") && name == "ReadScreenAsync" ||
                Implements(type, "AgentBridge.Host.Shadow.IDaemonHomeAssistant") && name == "ReadAsync" ||
                Implements(type, "AgentBridge.Host.Delivery.Launch.IWorktreeUsage") && name == "Read" || Implements(type, "AgentBridge.Transport.IClientChannel") && name == "Events" ||
                Implements(type, "AgentBridge.Host.Delivery.Launch.ISessionLauncher") && name is "IsFleetWorker" or "IsAgentLaunched" or "WasFleetLaunched" or "HasFleetLaunchProvenance" or "LaunchRole" or "LaunchAgentScope" or "SessionRoleOf" or "DisplayRoleOf" or "LaunchedProcesses" or "LaunchedSession" or "RegisteredLaunch" or "LaunchStatuses" ||
                (type?.ToDisplayString() == "AgentBridge.Host.Lite.LiteLaunchLog" || Implements(type, "AgentBridge.Host.Lite.ILiteLaunches")) && name is "Capture" or "PermissionsOf" or "HasForcedAskProof" or "LaunchSessionOf" ||
                Hierarchy(type).Any(t => t.OriginalDefinition.ToDisplayString() is "System.IO.File" or "System.IO.Directory" or "System.IO.FileSystemInfo" or "System.IO.RandomAccess" or "System.IO.Stream" or "System.IO.TextReader" or "System.IO.BinaryReader" or "System.Xml.XmlReader" or "System.Net.WebSockets.WebSocket" or "System.IO.FileSystemWatcher" or "System.IO.FileSystemEventArgs" or "System.IO.Compression.ZipFile" or "System.IO.Compression.ZipArchive" or "System.IO.Compression.ZipArchiveEntry" or "System.IO.Compression.ZipFileExtensions" or "System.Threading.Channels.ChannelReader<T>") &&
                    (name.Contains("Read", StringComparison.Ordinal) || name.StartsWith("Enumerate", StringComparison.Ordinal) || name.StartsWith("Get", StringComparison.Ordinal) || member is IPropertySymbol or IEventSymbol ||
                    name == "Create" && type?.ToDisplayString() == "System.Xml.XmlReader" || name == "CreateAsync" && type?.ToDisplayString() == "System.IO.Compression.ZipArchive" ||
                    Hierarchy(type).Any(t => t.ToDisplayString() == "System.Xml.XmlReader") && (name.StartsWith("MoveTo", StringComparison.Ordinal) || name is "IsStartElement" or "ResolveEntity") ||
                    name.StartsWith("Peek", StringComparison.Ordinal) || name.StartsWith("Extract", StringComparison.Ordinal) || name is "Skip" or "SkipAsync" or "ReceiveAsync" or "WaitForChanged" or "CopyTo" or "CopyToAsync" or "OpenRead" or "Open" or "OpenAsync" or "OpenText" or "OpenHandle" or "Exists" or "Refresh" or "ResolveLinkTarget") ||
                member is IMethodSymbol parse && !name.StartsWith("Serialize", StringComparison.Ordinal) && parse.ContainingNamespace.ToDisplayString() is var space &&
                    (space.StartsWith("System.Text.Json", StringComparison.Ordinal) && parse.Parameters.Any(p => p.Type.ToDisplayString() == "System.IO.Stream") || space.StartsWith("System.Xml", StringComparison.Ordinal) && name is "Load" or "LoadAsync" or "Create" or "Deserialize" && parse.Parameters.Any(p => p.Type.ToDisplayString() is "System.IO.Stream" or "System.IO.TextReader" or "System.Xml.XmlReader" || p.Name is "uri" or "inputUri" or "filename")) ||
                member is IMethodSymbol { IsExtensionMethod: true } extension && (extension.ReducedFrom ?? extension).Parameters.FirstOrDefault()?.Type is INamedTypeSymbol receiver &&
                    (receiver.ToDisplayString() is "System.Net.Http.HttpClient" or "System.Net.Http.HttpContent" || name.StartsWith("Get", StringComparison.Ordinal) && Hierarchy(receiver).Any(t => t.ToDisplayString() is "System.IO.FileSystemInfo" or "System.IO.Stream"))
        };
        if (read) { return type!.Name + "." + name; }
        return member is IMethodSymbol native && native.GetAttributes().Any(a => a.AttributeClass?.ToDisplayString() is "System.Runtime.InteropServices.DllImportAttribute" or "System.Runtime.InteropServices.LibraryImportAttribute") ? "native:" + type!.Name + "." + name : null;
    }
}
