using System.Text.Json;
using AgentBridge.Host;
using AgentBridge.Host.Migration;
using Xunit;

public sealed class ManagedBundleTests : IDisposable
{
    readonly string root = Directory.CreateTempSubdirectory("ab-bundle-").FullName;
    readonly StringWriter output = new(), error = new();
    const string Repo = "https://example.test/owner/content.git";
    static readonly string First = new('a', 40), Second = new('b', 40);
    string Install => Path.Combine(root, "installed");
    string Manifest => Path.Combine(root, "manifest.json");
    static Caller Person() => new(CallerKind.HostCli, "person");

    void WriteManifest(string commit, string repository = Repo) => File.WriteAllText(Manifest,
        JsonSerializer.Serialize(new { repository, commit, installPath = Install }));

    Task<int> Pin(Func<string, string, string, CancellationToken, Task>? prepare = null,
        Func<Caller>? caller = null, bool credential = false, CancellationToken ct = default) =>
        ManagedBundleCommands.RunAsync(["bundles", "pin", Manifest], caller ?? Person, credential, output, error,
            prepare ?? ((_, commit, path, _) =>
            {
                Directory.CreateDirectory(path);
                File.WriteAllText(Path.Combine(path, "content.txt"), commit);
                return Task.CompletedTask;
            }), ct);

    async Task<JsonDocument> Show()
    {
        output.GetStringBuilder().Clear();
        Assert.Equal(0, await ManagedBundleCommands.RunAsync(["bundles", "show", Install], Person, false, output, error));
        return JsonDocument.Parse(output.ToString());
    }

    [Fact]
    public void Git_configuration_scrubs_inherited_overrides_and_disables_execution_redirects_and_prompts()
    {
        string[] keys = ["GIT_DIR", "GIT_WORK_TREE", "GIT_INDEX_FILE", "GIT_CONFIG_SYSTEM", "GIT_CONFIG_GLOBAL",
            "GIT_CONFIG_COUNT", "GIT_CONFIG_KEY_0", "GIT_CONFIG_VALUE_0", "GIT_CONFIG_PARAMETERS", "git_custom",
            "GIT_CONFIG_NOSYSTEM", "GIT_TERMINAL_PROMPT", "GIT_ASKPASS", "GIT_SSH_COMMAND", "GIT_EXEC_PATH"];
        var inherited = keys.ToDictionary(key => key, _ => "untrusted");
        inherited["PATH"] = "runtime-path";
        var before = keys.Select(Environment.GetEnvironmentVariable).ToArray();
        var info = ManagedBundleCommands.StartInfo(root, inherited, "fetch", Repo, First);
        var disabled = OperatingSystem.IsWindows() ? "NUL" : "/dev/null";
        Assert.Equal(["GIT_ASKPASS=" + disabled, "GIT_CONFIG_GLOBAL=" + disabled, "GIT_CONFIG_NOSYSTEM=1", "GIT_TERMINAL_PROMPT=0"],
            info.Environment.Where(p => p.Key.StartsWith("GIT_", StringComparison.OrdinalIgnoreCase)).Select(p => $"{p.Key}={p.Value}").Order());
        Assert.Equal(["-c", "core.hooksPath=" + disabled, "-c", "protocol.allow=never", "-c", "protocol.https.allow=always",
            "-c", "http.followRedirects=false", "fetch", Repo, First], info.ArgumentList);
        Assert.Equal("git", info.FileName); Assert.Equal(root, info.WorkingDirectory);
        Assert.False(info.UseShellExecute); Assert.True(info.CreateNoWindow);
        Assert.True(info.RedirectStandardOutput); Assert.True(info.RedirectStandardError);
        Assert.Equal("runtime-path", info.Environment["PATH"]);
        Assert.True(before.SequenceEqual(keys.Select(Environment.GetEnvironmentVariable)));
    }

    [Fact]
    public async Task Switching_keeps_the_previous_checkout_and_repeating_a_pin_does_not_replace_it()
    {
        WriteManifest(First);
        Assert.Equal(0, await Pin());
        using var initial = await Show();
        var oldPath = initial.RootElement.GetProperty("current").GetProperty("path").GetString()!;
        WriteManifest(Second);
        Assert.Equal(0, await Pin());
        Assert.Equal(0, await Pin((_, _, _, _) => throw new Exception("must not prepare an unchanged pin")));
        using var current = await Show();
        Assert.Equal(Second, current.RootElement.GetProperty("current").GetProperty("commit").GetString());
        Assert.Equal(oldPath, current.RootElement.GetProperty("previous").GetProperty("path").GetString());
        Assert.Equal(First, File.ReadAllText(Path.Combine(oldPath, "content.txt")));
    }

    [Theory]
    [InlineData("io"), InlineData("output"), InlineData("error"), InlineData("publication"), InlineData("cancel"), InlineData("stale-state")]
    public async Task Failed_preparation_or_publication_preserves_the_active_selection(string failure)
    {
        WriteManifest(First);
        Assert.Equal(0, await Pin());
        var statePath = Path.Combine(Install, "current.json");
        var before = File.ReadAllBytes(statePath);
        var expected = failure == "stale-state" ? before.Concat(" "u8.ToArray()).ToArray() : before;
        WriteManifest(Second);
        if (failure == "publication") { DurableFile.BeforeCommit.Value = _ => throw new IOException("fake preparation failure"); }
        var failed = failure is "publication" or "stale-state" ? Task.CompletedTask : Task.FromException(failure == "io"
            ? new IOException("fake preparation failure") : new InvalidDataException("fake preparation failure"));
        var pending = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously).Task;
        using var stop = new CancellationTokenSource();
        Assert.Equal(1, await Pin(failure == "publication" ? null : async (_, _, path, ct) =>
        {
            if (failure == "stale-state") { Directory.CreateDirectory(path); File.WriteAllBytes(statePath, expected); return; }
            if (failure == "cancel") { stop.Cancel(); ct.ThrowIfCancellationRequested(); }
            await ManagedBundleCommands.Drain(failure == "error" ? Task.CompletedTask : failed,
                failure == "error" ? failed : pending, pending).WaitAsync(TimeSpan.FromSeconds(10));
        }, ct: stop.Token));
        Assert.Equal(expected, File.ReadAllBytes(statePath));
        Assert.Contains(failure switch { "cancel" => "canceled", "stale-state" => "changed while", _ => "fake preparation failure" }, error.ToString());
        if (failure == "publication") { Assert.Equal(2, Directory.GetDirectories(Path.Combine(Install, "versions")).Length); }
    }

    [Fact]
    public void The_console_forwards_cancellation_and_refuses_inherited_sessions_before_pinning()
    {
        var root = new DirectoryInfo(AppContext.BaseDirectory);
        while (!File.Exists(Path.Combine(root.FullName, "AgentBridge.slnx"))) { root = root.Parent ?? throw new IOException("repository root not found"); }
        var program = File.ReadAllText(Path.Combine(root.FullName, "src", "AgentBridge.Host", "Program.cs"));
        var block = program[program.IndexOf("if (command == \"bundles\")", StringComparison.Ordinal)..program.IndexOf("if (command == \"inbox\"", StringComparison.Ordinal)];
        Assert.Contains("if (arguments.ElementAtOrDefault(1) == \"pin\" && Refused(\"pin a managed bundle\", stateOnly: true)) { return 4; }", block);
        Assert.Contains("ConsoleCancelEventHandler cancel = (_, e) => { e.Cancel = true; stop.Cancel(); };", block);
        Assert.Contains("Console.CancelKeyPress += cancel;", block);
        Assert.Contains("Console.Out, Console.Error, ct: stop.Token);", block);
        Assert.Contains("finally { Console.CancelKeyPress -= cancel; }", block);
    }

    [Fact]
    public async Task Oversized_selection_keeps_the_active_pin_readable_and_switchable()
    {
        var repository = "https://example.test/" + new string('r', 34000);
        WriteManifest(First, repository);
        Assert.Equal(0, await Pin());
        var before = File.ReadAllBytes(Path.Combine(Install, "current.json"));
        WriteManifest(Second, repository);
        Assert.Equal(1, await Pin());
        Assert.Contains("Bundle metadata is too large.", error.ToString());
        Assert.Equal(before, File.ReadAllBytes(Path.Combine(Install, "current.json")));
        using var current = await Show();
        Assert.Equal(First, current.RootElement.GetProperty("current").GetProperty("commit").GetString());
        WriteManifest(Second);
        Assert.Equal(0, await Pin());
    }

    [Theory]
    [InlineData(CallerKind.Agent, false), InlineData(CallerKind.Other, false), InlineData(CallerKind.App, false), InlineData(CallerKind.HostCli, true)]
    public async Task Only_a_person_can_pin_before_any_manifest_or_installation_is_opened(CallerKind kind, bool credential)
    {
        Assert.Equal(4, await Pin(caller: () => new(kind, "fake"), credential: credential));
        Assert.False(Directory.Exists(Install));
        Assert.Contains("refused", error.ToString());
    }

    [Fact]
    public async Task Existing_content_is_never_adopted_or_overwritten()
    {
        Directory.CreateDirectory(Install);
        File.WriteAllText(Path.Combine(Install, "user.txt"), "keep");
        WriteManifest(First);
        Assert.Equal(1, await Pin());
        Assert.Equal("keep", File.ReadAllText(Path.Combine(Install, "user.txt")));
        Assert.False(File.Exists(Path.Combine(Install, "current.json")));
        Assert.Equal(["user.txt"], Directory.GetFileSystemEntries(Install).Select(Path.GetFileName));
    }

    [Theory]
    [InlineData("repository", "http://example.test/repo"), InlineData("repository", "https://example.test/repo?token=redacted")]
    [InlineData("commit", "main"), InlineData("commit", "aaa"), InlineData("commit", "../bad")]
    [InlineData("commit", "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa --upload-pack=bad"), InlineData("commit", null)]
    [InlineData("installPath", null), InlineData("installPath", "relative")]
    public async Task Invalid_manifest_fields_are_rejected_without_writing(string field, string? value)
    {
        var fields = new Dictionary<string, string?> { ["repository"] = Repo, ["commit"] = First, ["installPath"] = Install };
        fields[field] = value;
        File.WriteAllText(Manifest, JsonSerializer.Serialize(fields));
        Assert.Equal(2, await Pin());
        Assert.False(Directory.Exists(Install));
    }

    [Theory]
    [InlineData("120000"), InlineData("160000"), InlineData("wrong-commit"), InlineData("100644\n100755\n")]
    public async Task Preparation_verifies_content_before_checkout_and_checks_out_only_regular_files(string content)
    {
        var calls = new List<string[]>();
        using var stop = new CancellationTokenSource();
        var preparation = ManagedBundleCommands.Prepare(Repo, First, Path.Combine(root, "prepared"), stop.Token, (path, ct, args) =>
        {
            Assert.Equal(Path.Combine(root, "prepared"), path); Assert.Equal(stop.Token, ct);
            calls.Add(args);
            return Task.FromResult(args[0] == "rev-parse" ? (content == "wrong-commit" ? Second : First) : content);
        });
        if (content == "100644\n100755\n") { await preparation; } else { await Assert.ThrowsAsync<InvalidDataException>(() => preparation); }
        string[][] expected = [["init", "--quiet", "--template="],
            ["fetch", "--quiet", "--depth=1", "--no-tags", "--no-recurse-submodules", Repo, First],
            ["rev-parse", "--verify", "FETCH_HEAD^{commit}"], ["ls-tree", "-r", "--format=%(objectmode)", First],
            ["checkout", "--quiet", "--detach", First]];
        Assert.Equal(expected.Take(content switch { "wrong-commit" => 3, "100644\n100755\n" => 5, _ => 4 }), calls);
    }

    [Fact]
    public async Task Readers_refuse_a_busy_writer_rather_than_observe_a_partial_selection()
    {
        WriteManifest(First);
        Assert.Equal(0, await Pin());
        using var held = new FileStream(Path.Combine(Install, ".bundle-lock"), FileMode.Open, FileAccess.ReadWrite, FileShare.None);
        Assert.Equal(1, await ManagedBundleCommands.RunAsync(["bundles", "show", Install], Person, false, output, error));
        Assert.DoesNotContain("No bundle is installed", error.ToString());
    }

    // #6112 Hp1J-: bundles pin needs a person present like every HostCli op; a scheduled task is nobody. Elsewhere there is no
    // session to read and nothing changes.
    [Fact]
    public void The_command_line_guard_refuses_a_scheduled_task_on_Windows()
    {
        const string host = "/opt/agent-bridge/agent-bridge-host";
        var guard = ManagedBundleCommands.Guard(() => [], () => host);
        var caller = guard.Classify([new AgentBridge.Local.PeerProcess(Environment.ProcessId, null, host), new AgentBridge.Local.PeerProcess(25, null, @"C:\Windows\System32\taskhostw.exe")]);
        Assert.Equal(OperatingSystem.IsWindows() ? CallerKind.Other : CallerKind.HostCli, caller.Kind);
    }

    public void Dispose()
    {
        DurableFile.BeforeCommit.Value = null;
        Directory.Delete(root, true);
        output.Dispose();
        error.Dispose();
    }
}
