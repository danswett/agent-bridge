using AgentBridge.App.Core;
using AgentBridge.HostLauncher;
using Xunit;

public sealed partial class SlotPreparationTests
{
    [Theory]
    [InlineData("AgentBridge.exe", "AgentBridge.exe")]
    [InlineData("agent-bridge-hostw.exe", "agent-bridge-hostw.exe")]
    public async Task Root_bootstrap_forwards_arguments_and_keeps_the_selected_generation(string image, string entry)
    {
        LegacyFile();
        File.WriteAllText(Path.Combine(Root, "Update.exe"), "fixture");
        var store = new SlotPointer(Root);
        var target = PointerTarget("old");
        store.Publish(target);
        var called = false;
        var code = await StableEntryMode.RunAsync(Path.Combine(Root, image), ["serve", "--profile", "fixture"], info =>
        {
            called = true;
            Assert.Equal(Path.Combine(Root, target.Slot.RelativePath, entry), info.FileName);
            Assert.Equal(Path.GetDirectoryName(info.FileName), info.WorkingDirectory);
            Assert.Equal(new[] { "serve", "--profile", "fixture" }, info.ArgumentList);
            Assert.False(info.UseShellExecute);
            store.Publish(PointerTarget("next"));
            if (OperatingSystem.IsWindows())
            {
                Assert.Throws<IOException>(() => File.WriteAllText(info.FileName, "changed"));
            }
            return Task.FromResult(17);
        });
        Assert.True(called);
        Assert.Equal(17, code);
    }

    // #9651 IFXbI: the root hostw holds its profile's root-alias record from before its slot launcher starts until it ends,
    // so recovery sees it in flight; the app's entry (AgentBridge.exe) is no root alias and holds none.
    [Theory]
    [InlineData("agent-bridge-hostw.exe", true)]
    [InlineData("AgentBridge.exe", false)]
    public async Task Only_the_root_hostw_holds_its_record_while_its_slot_launcher_runs(string image, bool holds)
    {
        LegacyFile();
        File.WriteAllText(Path.Combine(Root, "Update.exe"), "fixture");
        new SlotPointer(Root).Publish(PointerTarget("old"));
        List<string> seen = [];
        var code = await StableEntryMode.RunAsync(Path.Combine(Root, image), ["serve"], _ =>
        {
            seen.Add("run");
            return Task.FromResult(0);
        }, hold: () => { seen.Add("hold"); return new Released(() => seen.Add("release")); });
        Assert.Equal(0, code);
        Assert.Equal(holds ? ["hold", "run", "release"] : ["run"], seen);
    }

    // #9661: a root hostw whose record cannot be held (another alias holds it) starts no slot launcher: an unrecorded
    // alias in flight would outlive a recovery that ended the recorded one.
    [Fact]
    public async Task A_root_hostw_whose_record_cannot_be_held_starts_nothing()
    {
        LegacyFile();
        File.WriteAllText(Path.Combine(Root, "Update.exe"), "fixture");
        new SlotPointer(Root).Publish(PointerTarget("old"));
        var ran = false;
        var code = await StableEntryMode.RunGuardedAsync(Path.Combine(Root, "agent-bridge-hostw.exe"), ["serve"], _ => { },
            _ => { ran = true; return Task.FromResult(0); }, hold: () => null);
        Assert.False(ran);
        Assert.Equal(1, code);
    }

    sealed class Released(Action release) : IDisposable { public void Dispose() => release(); }

    [Fact]
    public async Task Root_bootstrap_without_a_pointer_starts_the_legacy_copy()
    {
        var legacy = LegacyFile();
        File.WriteAllText(Path.Combine(Root, "Update.exe"), "fixture");
        var code = await StableEntryMode.RunAsync(Path.Combine(Root, "AgentBridge.exe"), [], info =>
        {
            Assert.Equal(legacy, info.FileName);
            return Task.FromResult(5);
        });
        Assert.Equal(5, code);
    }

    [Fact]
    public async Task Ordinary_payload_helper_does_not_redirect_or_start_another_process()
    {
        LegacyFile();
        Assert.Null(await StableEntryMode.RunAsync(Path.Combine(Root, "agent-bridge-hostw.exe"), [],
            _ => throw new InvalidOperationException("must not start")));
        File.WriteAllText(Path.Combine(Root, "Update.exe"), "fixture");
        File.WriteAllText(Path.Combine(Root, "current", "Update.exe"), "not an install root");
        Assert.Null(await StableEntryMode.RunAsync(Path.Combine(Root, "current", "agent-bridge-hostw.exe"), [],
            _ => throw new InvalidOperationException("must not start")));
    }

    [Theory]
    [InlineData("missing-fields")]
    [InlineData("empty")]
    [InlineData("oversized")]
    [InlineData("syntax")]
    [InlineData("bad-reference")]
    [InlineData("corrupt-slot")]
    public async Task Invalid_pointer_with_no_usable_fallback_reaches_the_stable_entry_failure_filter(string damage)
    {
        Directory.CreateDirectory(Root);
        File.WriteAllText(Path.Combine(Root, "Update.exe"), "fixture");
        if (damage is "bad-reference" or "corrupt-slot")
        {
            var target = PointerTarget("retained");
            new SlotPointer(Root).Publish(target);
            if (damage == "bad-reference")
                File.WriteAllText(PointerFile, File.ReadAllText(PointerFile)
                    .Replace(target.Package, "../outside.nupkg", StringComparison.Ordinal));
            else
            {
                File.WriteAllText(Path.Combine(Root, target.Slot.RelativePath, "AgentBridge.exe"), "corrupt");
                File.Delete(Path.Combine(Root, target.Package));
            }
        }
        else
        {
            File.WriteAllText(PointerFile, damage switch
            { "empty" => "", "oversized" => new string(' ', 8193), "syntax" => "{", _ => "{}" });
        }
        var started = false;
        var logs = new List<string>();
        var told = new List<string>();
        var code = await StableEntryMode.RunGuardedAsync(Path.Combine(Root, "AgentBridge.exe"), [], logs.Add,
            _ => { started = true; return Task.FromResult(0); }, tell: told.Add);
        // A person opening the app is told why and what to do; the host's launcher, with nobody there, only logs (#8385).
        Assert.Contains("can't start.", Assert.Single(told), StringComparison.Ordinal);
        Assert.Contains("slots off", told[0], StringComparison.Ordinal);
        Assert.Equal(1, await StableEntryMode.RunGuardedAsync(Path.Combine(Root, "agent-bridge-hostw.exe"), [], logs.Add, _ => Task.FromResult(0), tell: told.Add));
        Assert.Single(told);
        Assert.False(started);
        Assert.Equal(1, code);
        Assert.StartsWith("stable-entry failed: ", logs[^1]);
        Assert.Contains(damage switch { "syntax" => "Json", "corrupt-slot" => nameof(PackageMismatchException), _ => nameof(InvalidDataException) }, logs[^1]);
    }

    [Fact]
    public async Task A_repaired_slot_starts_and_the_repair_is_logged()
    {
        Directory.CreateDirectory(Root);
        File.WriteAllText(Path.Combine(Root, "Update.exe"), "fixture");
        var target = PointerTarget("retained");
        new SlotPointer(Root).Publish(target);
        File.WriteAllText(Path.Combine(Root, target.Slot.RelativePath, "AgentBridge.exe"), "corrupt");
        string? started = null;
        var logs = new List<string>();
        var code = await StableEntryMode.RunGuardedAsync(Path.Combine(Root, "AgentBridge.exe"), [], logs.Add,
            info => { started = info.FileName; return Task.FromResult(0); });
        Assert.Equal(0, code);
        Assert.Equal(Path.Combine(Root, target.Slot.RelativePath, "AgentBridge.exe"), started);
        Assert.StartsWith("stable-entry repair: ", Assert.Single(logs));
    }

    [Fact]
    public async Task A_switch_code_starts_the_other_slots_launcher_exactly_once()
    {
        LegacyFile();
        File.WriteAllText(Path.Combine(Root, "Update.exe"), "fixture");
        var store = new SlotPointer(Root);
        var old = PointerTarget("old");
        var next = PointerTarget("next");
        store.Publish(old);
        var started = new List<(string File, string? Mode)>();

        var code = await StableEntryMode.RunAsync(Path.Combine(Root, "agent-bridge-hostw.exe"), ["serve", "--profile", "fixture"], info =>
        {
            started.Add((info.FileName, info.Environment[AgentBridge.Local.HostLauncherContract.StableEntryVariable]));
            if (started.Count > 1) { return Task.FromResult(0); }
            // The old slot's host restarted for the switch, after the pointer moved.
            store.Publish(next);
            return Task.FromResult(AgentBridge.Local.HostLauncherContract.Switch);
        });

        Assert.Equal(0, code);
        Assert.Equal(
            [(Path.Combine(Root, old.Slot.RelativePath, "agent-bridge-hostw.exe"), "1"),
             (Path.Combine(Root, next.Slot.RelativePath, "agent-bridge-hostw.exe"), "switch")],
            started);
    }

    [Fact]
    public async Task A_root_started_for_a_switch_starts_its_first_slot_launcher_as_a_switch_too()
    {
        LegacyFile();
        File.WriteAllText(Path.Combine(Root, "Update.exe"), "fixture");
        new SlotPointer(Root).Publish(PointerTarget("next"));
        string? mode = null;
        Assert.Equal(0, await StableEntryMode.RunAsync(Path.Combine(Root, "agent-bridge-hostw.exe"), ["serve"], info =>
        {
            mode = info.Environment[AgentBridge.Local.HostLauncherContract.StableEntryVariable];
            return Task.FromResult(0);
        }, resumed: true));
        Assert.Equal("switch", mode);
    }

    [Fact]
    public async Task The_apps_stable_entry_returns_a_switch_code_as_it_is()
    {
        LegacyFile();
        File.WriteAllText(Path.Combine(Root, "Update.exe"), "fixture");
        var runs = 0;
        var code = await StableEntryMode.RunAsync(Path.Combine(Root, "AgentBridge.exe"), [], info =>
        {
            runs++;
            Assert.False(info.Environment.ContainsKey(AgentBridge.Local.HostLauncherContract.StableEntryVariable));
            return Task.FromResult(AgentBridge.Local.HostLauncherContract.Switch);
        });
        Assert.Equal((AgentBridge.Local.HostLauncherContract.Switch, 1), (code, runs));
    }

    [Fact]
    public async Task A_selected_copy_windows_refuses_to_start_fails_closed()
    {
        LegacyFile();
        File.WriteAllText(Path.Combine(Root, "Update.exe"), "fixture");
        var logs = new List<string>();
        var code = await StableEntryMode.RunGuardedAsync(Path.Combine(Root, "AgentBridge.exe"), [], logs.Add,
            _ => throw new System.ComponentModel.Win32Exception(5));
        Assert.Equal(1, code);
        Assert.StartsWith("stable-entry failed: Win32Exception", Assert.Single(logs));
    }
}
