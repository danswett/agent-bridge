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
    [InlineData("io"), InlineData("output"), InlineData("error"), InlineData("publication"), InlineData("cancel")]
    public async Task Failed_preparation_or_publication_preserves_the_active_selection(string failure)
    {
        WriteManifest(First);
        Assert.Equal(0, await Pin());
        var before = File.ReadAllBytes(Path.Combine(Install, "current.json"));
        WriteManifest(Second);
        if (failure == "publication") { DurableFile.BeforeCommit.Value = _ => throw new IOException("fake preparation failure"); }
        var failed = failure == "publication" ? Task.CompletedTask : Task.FromException(failure == "io"
            ? new IOException("fake preparation failure") : new InvalidDataException("fake preparation failure"));
        var pending = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously).Task;
        using var stop = new CancellationTokenSource();
        Assert.Equal(1, await Pin(failure == "publication" ? null : async (_, _, _, ct) =>
        {
            if (failure == "cancel") { stop.Cancel(); ct.ThrowIfCancellationRequested(); }
            await ManagedBundleCommands.Drain(failure == "error" ? Task.CompletedTask : failed,
                failure == "error" ? failed : pending, pending).WaitAsync(TimeSpan.FromSeconds(10));
        }, ct: stop.Token));
        Assert.Equal(before, File.ReadAllBytes(Path.Combine(Install, "current.json")));
        Assert.Contains(failure == "cancel" ? "canceled" : "fake preparation failure", error.ToString());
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
    [InlineData(CallerKind.Agent, false)]
    [InlineData(CallerKind.Other, false)]
    [InlineData(CallerKind.App, false)]
    [InlineData(CallerKind.HostCli, true)]
    public async Task Only_a_person_can_pin_before_any_manifest_or_installation_is_opened(CallerKind kind, bool credential)
    {
        Assert.Equal(4, await Pin(caller: () => new(kind, "fake"), credential: credential));
        Assert.False(Directory.Exists(Install));
        Assert.Contains("refused", error.ToString());
    }

    [Theory]
    [InlineData("main")]
    [InlineData("aaa")]
    [InlineData("../bad")]
    [InlineData("aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa --upload-pack=bad")]
    public async Task Only_full_commit_pins_are_accepted(string commit)
    {
        WriteManifest(commit);
        Assert.Equal(2, await Pin());
        Assert.False(Directory.Exists(Install));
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
    [InlineData("repository", "http://example.test/repo")]
    [InlineData("repository", "https://example.test/repo?token=redacted")]
    [InlineData("commit", null)]
    [InlineData("installPath", null)]
    [InlineData("installPath", "relative")]
    public async Task Invalid_manifest_fields_are_rejected_without_writing(string field, string? value)
    {
        var fields = new Dictionary<string, string?> { ["repository"] = Repo, ["commit"] = First, ["installPath"] = Install };
        fields[field] = value;
        File.WriteAllText(Manifest, JsonSerializer.Serialize(fields));
        Assert.Equal(2, await Pin());
        Assert.False(Directory.Exists(Install));
    }

    [Fact]
    public async Task A_selection_changed_during_preparation_is_preserved_instead_of_overwritten()
    {
        WriteManifest(First);
        Assert.Equal(0, await Pin());
        var statePath = Path.Combine(Install, "current.json");
        var changed = File.ReadAllText(statePath) + " ";
        WriteManifest(Second);
        Assert.Equal(1, await Pin((_, _, path, _) =>
        {
            Directory.CreateDirectory(path);
            File.WriteAllText(statePath, changed);
            return Task.CompletedTask;
        }));
        Assert.Equal(changed, File.ReadAllText(statePath));
    }

    [Theory]
    [InlineData("120000")]
    [InlineData("160000")]
    [InlineData("wrong-commit")]
    public async Task Unverified_or_linked_content_never_reaches_checkout(string problem)
    {
        var calls = new List<string[]>();
        await Assert.ThrowsAsync<InvalidDataException>(() => ManagedBundleCommands.Prepare(Repo, First, Path.Combine(root, "prepared"),
            default, (_, _, args) =>
            {
                calls.Add(args);
                var reply = args[0] switch
                {
                    "rev-parse" => problem == "wrong-commit" ? Second : First,
                    "ls-tree" => problem == "wrong-commit" ? "100644" : problem,
                    _ => "",
                };
                return Task.FromResult(reply);
            }));
        Assert.DoesNotContain(calls, args => args[0] == "checkout");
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

    public void Dispose()
    {
        DurableFile.BeforeCommit.Value = null;
        Directory.Delete(root, true);
        output.Dispose();
        error.Dispose();
    }
}
