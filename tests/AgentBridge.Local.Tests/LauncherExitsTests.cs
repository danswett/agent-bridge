using AgentBridge.Local.Updates;
using Xunit;

namespace AgentBridge.Local.Tests;

// #8398: the launcher tells the host's own record each end of the host it sees, in a file of its own, in order.
public sealed class LauncherExitsTests : IDisposable
{
    readonly string root = Directory.CreateTempSubdirectory("launcher-exits-").FullName;

    public void Dispose() => Directory.Delete(root, recursive: true);

    string Payload => Path.Combine(root, "slots", "0.1.2-abc");

    [Fact]
    public void Nothing_is_told_unless_the_supervisor_owns_this_installation_and_the_launcher_serves_a_profile()
    {
        Assert.Null(LauncherExits.For(Payload, "default", serves: true, TimeProvider.System));   // no update-owner.json: dark
        File.WriteAllText(Path.Combine(root, UpdateOwner.FileName), "{\"Owner\":\"supervisor\"}");

        Assert.NotNull(LauncherExits.For(Payload, "default", serves: true, TimeProvider.System));
        Assert.Null(LauncherExits.For(Payload, "default", serves: false, TimeProvider.System));   // shadow run, say (#9221 item 2)
        Assert.Null(LauncherExits.For(Payload, null, serves: true, TimeProvider.System));
        Assert.Null(LauncherExits.For(Path.Combine(root, "build"), "default", serves: true, TimeProvider.System));
    }

    // #9221 item 3: exits written one at a time in the order seen, so the last one is what the file holds.
    [Fact]
    public async Task Each_end_is_written_in_the_order_seen_with_the_mark_taken_as_it_was_seen()
    {
        var clock = new FakeClock();
        var path = InstallStateFile.ProfilePath(root, "host-switch", "default", ".host")!;
        var exits = new LauncherExits(path, clock);
        var seen = clock.GetUtcNow();
        for (var i = 1; i <= 200; i++) { exits.Exited(i, crash: i % 2 == 0); }
        clock.Advance(TimeSpan.FromSeconds(2));   // the pool's delay is not the host's end

        await exits.Flushed.WaitAsync(TimeSpan.FromSeconds(20));

        var last = SwitchRecord.ReadExit(path)!;
        Assert.Equal((200, true, seen), (last.Code, last.Crash, last.At.At));
        Assert.Null(SwitchRecord.Read(path));   // never the host's record itself
    }

    // #10805 review: a second launcher whose host found the profile taken (3) ended no host that served, so it leaves
    // the file as the first launcher wrote it.
    [Fact]
    public async Task A_host_that_found_the_profile_taken_does_not_overwrite_the_end_already_told()
    {
        var path = InstallStateFile.ProfilePath(root, "host-switch", "default", ".host")!;
        var first = new LauncherExits(path, new FakeClock());
        first.Exited(unchecked((int)0xE0434352), crash: true);
        await first.Flushed.WaitAsync(TimeSpan.FromSeconds(20));
        var second = new LauncherExits(path, new FakeClock());

        second.Exited(LauncherExits.ProfileTaken, crash: false);
        await second.Flushed.WaitAsync(TimeSpan.FromSeconds(20));

        Assert.Equal((unchecked((int)0xE0434352), true), (SwitchRecord.ReadExit(path)!.Code, SwitchRecord.ReadExit(path)!.Crash));
    }

    // #10807: a dot is legal in a profile name. No profile's host record, its history or its launcher's exit file is the
    // name of another profile's file, as "a.host"'s record once was a's host record.
    [Theory]
    [InlineData("a", "a.host")]
    [InlineData("a", "a.history")]
    [InlineData("a", "a.host.exit")]
    [InlineData("a.host", "a.host.history")]
    public void No_dotted_profile_names_another_profiles_host_record_or_a_file_kept_beside_it(string profile, string dotted)
    {
        string[] Files(string p) => InstallStateFile.SwitchPath(root, p) is { } own && InstallStateFile.ProfilePath(root, "host-switch", p, ".host") is { } host
            ? [own, SwitchRecord.HistoryOf(own), host, SwitchRecord.HistoryOf(host), SwitchRecord.ExitOf(host)] : throw new ArgumentException(p);

        Assert.Empty(Files(profile).Intersect(Files(dotted), StringComparer.OrdinalIgnoreCase));
    }
}
