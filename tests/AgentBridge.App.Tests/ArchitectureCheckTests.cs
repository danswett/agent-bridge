using System.Runtime.InteropServices;
using AgentBridge.App.Core;
using Xunit;

namespace AgentBridge.App.Tests;

// #2756: the other architecture's build stops with a plain message and this version's installer for this PC.
public sealed class ArchitectureCheckTests
{
    [Fact]
    public void An_x64_build_on_an_Arm_PC_names_the_Arm_installer_of_the_same_version()
    {
        var wrong = ArchitectureCheck.Check(Architecture.X64, Architecture.Arm64, "0.1.13747")!;

        Assert.Equal("This is the Intel/AMD (x64) build of Slipgates, but this PC is Arm. Install the Arm build instead: it runs natively, not emulated.", wrong.Message);
        Assert.Equal("https://github.com/danswett/agent-bridge/releases/download/v0.1.13747/Slipgates-win-arm64-Setup.exe", wrong.Installer.ToString());
        Assert.Equal("Get the Arm installer", wrong.Button);
    }

    [Fact]
    public void An_Arm_build_on_an_x64_PC_names_the_x64_installer()
    {
        var wrong = ArchitectureCheck.Check(Architecture.Arm64, Architecture.X64, "0.1.13747")!;

        Assert.Equal("This is the Arm build of Slipgates, but this PC is Intel/AMD (x64). Install the Intel/AMD build instead.", wrong.Message);
        Assert.Equal("https://github.com/danswett/agent-bridge/releases/download/v0.1.13747/Slipgates-win-Setup.exe", wrong.Installer.ToString());
        Assert.Equal("Get the Intel/AMD installer", wrong.Button);
    }

    [Theory]
    [InlineData((ushort)0x8664, Architecture.X64)]
    [InlineData((ushort)0xAA64, Architecture.Arm64)]
    public void The_machine_is_read_from_the_native_machine_code(ushort native, Architecture expected) =>
        Assert.Equal(expected, ArchitectureCheck.Machine(native));

    // Windows could not say, or a machine we do not build for: no notice, never a false one.
    [Theory]
    [InlineData((ushort)0)]
    [InlineData((ushort)0x014C)]
    [InlineData((ushort)0x01C4)]
    public void An_unknown_machine_is_none(ushort native) => Assert.Null(ArchitectureCheck.Machine(native));

    [Fact]
    public void A_notice_waits_for_a_free_screen_and_comes_back_when_it_could_not_be_shown()
    {
        var notices = new StartupNotice<string>();
        Assert.Null(notices.Take(true));
        notices.Offer("wrong build");
        Assert.Null(notices.Take(false));
        Assert.Equal("wrong build", notices.Take(true));
        // Offered again while it shows: never a second dialog over it.
        notices.Offer("wrong build");
        Assert.Null(notices.Take(true));
        Assert.Null(notices.Closed("wrong build", answered: false));
        Assert.Equal("wrong build", notices.Take(true));
        notices.Closed("wrong build", answered: true);
        Assert.Null(notices.Take(true));
    }

    // Send feedback asked for while the notice shows is not lost: it goes once the notice closes.
    [Fact]
    public void A_request_for_the_screen_while_the_notice_shows_goes_once_it_closes()
    {
        var notices = new StartupNotice<string>();
        Assert.False(notices.Defer(() => { }));
        notices.Offer("wrong build");
        notices.Take(true);
        var sent = 0;
        Assert.True(notices.Defer(() => sent++));
        Assert.True(notices.Showing);
        notices.Closed("wrong build", answered: true)?.Invoke();
        Assert.Equal((1, false), (sent, notices.Showing));
        Assert.Null(notices.Closed("wrong build", answered: true));
    }

    // Either answer is kept for this version: the notice is not said again until another version is installed.
    [Fact]
    public void The_choice_is_remembered_for_this_version_only()
    {
        var dir = Path.Combine(Path.GetTempPath(), "ab-arch-" + Guid.NewGuid().ToString("N"));
        var file = Path.Combine(dir, "architecture-notice.txt");
        try
        {
            Assert.False(ArchitectureCheck.Remembered(file, "0.1.1"));
            ArchitectureCheck.Remember(file, "0.1.1");
            Assert.True(ArchitectureCheck.Remembered(file, "0.1.1"));
            Assert.False(ArchitectureCheck.Remembered(file, "0.1.2"));
            ArchitectureCheck.Remember(file, "0.1.12");
            Assert.False(ArchitectureCheck.Remembered(file, "0.1.1"));
            Directory.Delete(dir, recursive: true);
            Directory.CreateDirectory(file);
            // A store that cannot be written or read: said again next time, never an error.
            ArchitectureCheck.Remember(file, "0.1.1");
            Assert.False(ArchitectureCheck.Remembered(file, "0.1.1"));
        }
        finally { if (Directory.Exists(dir)) { Directory.Delete(dir, recursive: true); } }
    }

    [Theory]
    [InlineData(Architecture.X64, Architecture.X64)]
    [InlineData(Architecture.Arm64, Architecture.Arm64)]
    // Neither ours to name: nothing is said.
    [InlineData(Architecture.X86, Architecture.Arm64)]
    [InlineData(Architecture.X64, Architecture.X86)]
    public void A_matching_or_unknown_pair_goes_ahead(Architecture build, Architecture machine)
    {
        Assert.Null(ArchitectureCheck.Check(build, machine, "0.1.13747"));
    }

    // A version that is not a release (a development build) links the releases page, never a made-up download.
    [Theory]
    [InlineData("0.0.0-dev")]
    [InlineData("")]
    [InlineData("../../x")]
    public void A_version_that_is_not_a_release_links_the_releases_page(string version)
    {
        Assert.Equal("https://github.com/danswett/agent-bridge/releases", ArchitectureCheck.Check(Architecture.X64, Architecture.Arm64, version)!.Installer.ToString());
    }
}