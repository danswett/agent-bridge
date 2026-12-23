using AgentBridge.App.Core;
using Xunit;
using V = AgentBridge.App.Core.SwitchHealth.Verdict;
using L = AgentBridge.Local.SwitchHealthFiles.Listed;
using AgentBridge.Local;

// U4b: the health gate passes only this switch's new host, with every check met and every still-live baseline session
// re-adopted under the same ids.
public sealed class SwitchHealthTests
{
    const string Txn = "0123456789abcdef0123456789abcdef";
    static readonly SlotPointer.Target Next = new(new SlotPreparation.Prepared($"slots/0.2.0-{new string('a', 64)}", "0.2.0",
        new(PackageDigest.Sha256, new string('a', 64)), "identity"), "packages/0.2.0.nupkg");
    static readonly UpdateTransaction.Record Record = new(Txn, 3, UpdateTransaction.Phase.PendingHealth, "0.2.0", Next, null,
        new(100, 200, 101, 201), DateTimeOffset.UtcNow.AddMinutes(1));
    static readonly SwitchHealthFiles.Baseline Baseline = new(Txn, 3, [new("s1", "i1", 500, 5000), new("s2", "i2", 501, 5001)]);
    static SwitchHealthFiles.Result Result(params SwitchHealthFiles.Listed[] sessions) =>
        new(Txn, 3, Next.Slot.RelativePath, 300, 3000, true, true, true, true, sessions.Length == 0 ? [new("s1", "i1"), new("s2", "i2")] : sessions, []);
    static (V, string?) Judge(SwitchHealthFiles.Result result, Func<int, long, bool>? alive = null, SwitchHealthFiles.Baseline? baseline = null) =>
        SwitchHealth.Judge(Record, 300, 3000, baseline ?? Baseline, result, alive ?? ((_, _) => true));

    [Fact]
    public void Every_check_met_and_every_session_re_adopted_passes()
    {
        Assert.Equal((V.Pass, null), Judge(Result()));
    }

    [Theory]
    [InlineData("transaction")]
    [InlineData("generation")]
    [InlineData("slot")]
    [InlineData("pid")]
    [InlineData("start")]
    public void A_result_for_another_switch_or_host_is_ignored(string differs)
    {
        var r = Result();
        r = differs switch
        {
            "transaction" => r with { Transaction = new string('f', 32) },
            "generation" => r with { Generation = 4 },
            "slot" => r with { Slot = "slots/other" },
            "pid" => r with { HostPid = 301 },
            _ => r with { HostStarted = 3001 },
        };
        Assert.Equal(V.NotThisSwitch, Judge(r).Item1);
    }

    [Theory]
    [InlineData("pipe")]
    [InlineData("relay")]
    [InlineData("restore")]
    [InlineData("replay")]
    public void Any_check_not_met_fails_by_name(string check)
    {
        var r = Result();
        r = check switch
        {
            "pipe" => r with { PipeAnswered = false },
            "relay" => r with { RelayAccepted = false },
            "restore" => r with { Restored = false },
            _ => r with { Replayed = false },
        };
        Assert.Equal((V.Failed, check), Judge(r));
    }

    [Fact]
    public void A_live_session_missing_or_under_another_identity_fails_and_only_a_verified_ended_one_may_be_missing()
    {
        Assert.Equal(V.Failed, Judge(Result(new L("s1", "i1"))).Item1);
        Assert.Equal(V.Pass, Judge(Result(new L("s1", "i1")), (pid, _) => pid != 501).Item1);
        Assert.Equal(V.Failed, Judge(Result(new L("s1", "other"), new L("s2", "i2"))).Item1);
        Assert.Equal(V.Failed, Judge(Result(new L("s1", "i1"), new L("s1", "i1"), new L("s2", "i2"))).Item1);
    }

    [Fact]
    public void A_baseline_for_another_switch_fails()
    {
        Assert.Equal(V.Failed, Judge(Result(), baseline: Baseline with { Generation = 2 }).Item1);
    }

    [Fact]
    public void An_unresolved_re_adoption_or_discovery_fails_even_with_every_session_listed()
    {
        Assert.Equal((V.Failed, "unresolved: discovery of s9"), Judge(Result() with { Unresolved = ["discovery of s9"] }));
    }

    [Fact]
    public void A_roster_with_an_unnamed_or_repeated_session_fails_even_outside_the_baseline()
    {
        Assert.Equal((V.Failed, "roster"), Judge(Result(new L("s1", "i1"), new L("s2", "i2"), new L("s3", ""))));
        Assert.Equal((V.Failed, "roster"), Judge(Result(new L("s1", "i1"), new L("s2", "i2"), new L("s3", "a"), new L("s3", "b"))));
        Assert.Equal(V.Pass, Judge(Result(new L("s1", "i1"), new L("s2", "i2"), new L("s3", "i3"))).Item1);
    }

    [Fact]
    public void The_same_slot_named_with_the_other_separator_is_this_switch_and_another_slot_is_not()
    {
        Assert.Equal(V.Pass, Judge(Result() with { Slot = Next.Slot.RelativePath.Replace('/', '\\') }).Item1);
        Assert.Equal(V.NotThisSwitch, Judge(Result() with { Slot = Next.Slot.RelativePath + "x" }).Item1);
    }

    [Fact]
    public void Malformed_data_or_a_probe_that_cannot_tell_fails_rather_than_throwing()
    {
        Assert.Equal((V.Failed, "malformed"), Judge(Result() with { Sessions = null! }));
        Assert.Equal((V.Failed, "malformed"), Judge(Result() with { Unresolved = [null!] }));
        Assert.Equal((V.Failed, "malformed"), Judge(Result(), baseline: Baseline with { Sessions = [new(null!, "i1", 500, 5000)] }));
        Assert.Equal(V.Failed, Judge(Result(new L("s1", "i1")), (_, _) => throw new System.ComponentModel.Win32Exception(5)).Item1);
        Assert.Equal(V.Pass, Judge(Result(new L("s1", "i1"), new L("s2", "i2")), baseline: Baseline with { Sessions = [] }).Item1);
    }

    [Fact]
    public void The_health_files_round_trip_absent_is_null_and_a_damaged_one_is_refused()
    {
        var root = Directory.CreateTempSubdirectory("ab-switch-health-").FullName;
        try
        {
            Assert.Null(SwitchHealthFiles.Read<SwitchHealthFiles.Result>(root, SwitchHealthFiles.ResultFile));
            var result = Result();
            SwitchHealthFiles.Write(root, SwitchHealthFiles.ResultFile, result);
            SwitchHealthFiles.Write(root, SwitchHealthFiles.BaselineFile, Baseline);
            var read = SwitchHealthFiles.Read<SwitchHealthFiles.Result>(root, SwitchHealthFiles.ResultFile)!;
            Assert.Equal(V.Pass, SwitchHealth.Judge(Record, 300, 3000, SwitchHealthFiles.Read<SwitchHealthFiles.Baseline>(root, SwitchHealthFiles.BaselineFile)!, read, (_, _) => true).Verdict);
            Assert.Equal(result.Sessions, read.Sessions);
            var path = Path.Combine(root, SwitchHealthFiles.ResultFile);
            foreach (var damaged in new[] { "{}", File.ReadAllText(path).Replace("\"Replayed\":true", "\"Replayed\":true,\"Extra\":1"), "not json" })
            {
                File.WriteAllText(path, damaged);
                Assert.Throws<InvalidDataException>(() => SwitchHealthFiles.Read<SwitchHealthFiles.Result>(root, SwitchHealthFiles.ResultFile));
            }
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    [Fact]
    public void A_null_entry_is_damage_and_a_linked_install_root_is_refused()
    {
        var home = Directory.CreateTempSubdirectory("ab-switch-health-").FullName;
        try
        {
            var path = Path.Combine(home, SwitchHealthFiles.ResultFile);
            SwitchHealthFiles.Write(home, SwitchHealthFiles.ResultFile, Result());
            File.WriteAllText(path, File.ReadAllText(path).Replace("\"Unresolved\":[]", "\"Unresolved\":[null]"));
            Assert.Throws<InvalidDataException>(() => SwitchHealthFiles.Read<SwitchHealthFiles.Result>(home, SwitchHealthFiles.ResultFile));
            if (!OperatingSystem.IsWindows()) { return; }
            var real = Directory.CreateDirectory(Path.Combine(home, "real")).FullName;
            var link = Path.Combine(home, "linked");
            using (var mklink = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("cmd.exe", $"/c mklink /J \"{link}\" \"{real}\"") { CreateNoWindow = true, UseShellExecute = false })!)
            { mklink.WaitForExit(); Assert.Equal(0, mklink.ExitCode); }
            Assert.Throws<InvalidDataException>(() => SwitchHealthFiles.Write(link, SwitchHealthFiles.ResultFile, Result()));
            Assert.Throws<InvalidDataException>(() => SwitchHealthFiles.Read<SwitchHealthFiles.Result>(link, SwitchHealthFiles.ResultFile));
            Assert.Empty(Directory.GetFiles(real));
            Directory.Delete(link);
        }
        finally { Directory.Delete(home, recursive: true); }
    }

    // A baseline session whose console is no real process (pid or start missing) is malformed: its absence could never be
    // verified, so it is never taken for a session that ended.
    [Theory]
    [InlineData(0, 5000L)]
    [InlineData(500, 0L)]
    // #7343 review (Hveye): no console starts past DateTime.MaxValue, so such a start is no real identity either.
    [InlineData(500, long.MaxValue)]
    public void A_baseline_console_with_no_real_identity_is_malformed(int pid, long started)
    {
        var baseline = new SwitchHealthFiles.Baseline(Txn, 3, [new("s1", "i1", pid, started)]);

        Assert.Equal((V.Failed, "malformed"), Judge(Result(), (_, _) => false, baseline));
    }
}
