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
    public async Task Invalid_pointer_reaches_the_stable_entry_failure_filter(string damage)
    {
        LegacyFile();
        File.WriteAllText(Path.Combine(Root, "Update.exe"), "fixture");
        if (damage is "bad-reference" or "corrupt-slot")
        {
            var target = PointerTarget("retained");
            new SlotPointer(Root).Publish(target);
            if (damage == "bad-reference")
                File.WriteAllText(PointerFile, File.ReadAllText(PointerFile)
                    .Replace(target.Package, "../outside.nupkg", StringComparison.Ordinal));
            else { File.WriteAllText(Path.Combine(Root, target.Slot.RelativePath, "AgentBridge.exe"), "corrupt"); }
        }
        else
        {
            File.WriteAllText(PointerFile, damage switch
            { "empty" => "", "oversized" => new string(' ', 8193), "syntax" => "{", _ => "{}" });
        }
        var started = false;
        var logs = new List<string>();
        var code = await StableEntryMode.RunGuardedAsync(Path.Combine(Root, "AgentBridge.exe"), [], logs.Add,
            _ => { started = true; return Task.FromResult(0); });
        Assert.False(started);
        Assert.Equal(1, code);
        Assert.StartsWith("stable-entry failed: ", Assert.Single(logs));
        Assert.Contains(damage == "syntax" ? "Json" : nameof(InvalidDataException), logs[0]);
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
