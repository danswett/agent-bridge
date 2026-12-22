using System.Text.Json.Nodes;
using AgentBridge.Local.Updates;
using Xunit;

namespace AgentBridge.Local.Tests;

// #8413: the starting states the bridge release meets, one fixture tree each (audit rows H11-H32 of
// docs/design/update-holds.md).
public sealed class InstallCensusTests : IDisposable
{
    readonly string root = Directory.CreateTempSubdirectory("install-census-").FullName;
    static readonly VersionRef V1 = Ref("0.1.1", 'a'), V2 = Ref("0.1.2", 'b');

    public void Dispose() => Directory.Delete(root, recursive: true);

    static VersionRef Ref(string version, char fill) => new(version, $"slots/{version}-{new string(fill, 64)}", new string(fill, 64));
    string At(string name) => Path.Combine(root, name);
    void Write(string name, string text = "x") { Directory.CreateDirectory(Path.GetDirectoryName(At(name))!); File.WriteAllText(At(name), text); }
    static string Package(VersionRef v) => $"packages/slot-SHA256-{v.PackageSha256}.nupkg";

    void InPlace() { Write("current/AgentBridge.exe"); Write("Update.exe"); }

    void Folder(VersionRef v) { Directory.CreateDirectory(At(v.Folder)); Write(v.Folder + ".verified.json", "{\"Target\":{}}"); Write(Package(v)); }

    static JsonNode Target(VersionRef v) => new JsonObject
    {
        ["Slot"] = new JsonObject { ["RelativePath"] = v.Folder.Replace('/', '\\'), ["Version"] = v.Version },
        ["Package"] = Package(v),
    };

    // A healthy slotted machine as today's slot install leaves it: slots on, pointer, ledger, both root aliases.
    void Slotted(VersionRef current, VersionRef? previous = null)
    {
        InPlace();
        Folder(current);
        if (previous is not null) { Folder(previous); }
        Write("active-slot.json", new JsonObject { ["Current"] = Target(current), ["Previous"] = previous is null ? null : Target(previous), ["Generation"] = 3 }.ToJsonString());
        Write("stable-entry.json", Target(previous ?? current).ToJsonString());
        Write("slot-activation.json", "{\"On\":true,\"ChangedAt\":\"2026-01-01T00:00:00+00:00\"}");
        Write("AgentBridge.exe");
        Write("agent-bridge-hostw.exe");
    }

    InstallCensus Take(params string[] profiles) => InstallCensus.Take(root, profiles);

    static string[] Rows(InstallCensus census) => [.. census.Flags.Select(f => f.Row)];

    [Fact]
    public void An_in_place_machine_is_in_place_with_nothing_to_flag()
    {
        InPlace();
        var census = Take();
        Assert.Equal(InstallLayout.InPlace, census.Layout);
        Assert.Empty(census.Flags);
    }

    [Fact]
    public void A_root_with_no_install_is_empty()
    {
        Assert.Equal(InstallLayout.Empty, Take().Layout);
    }

    [Fact]
    public void A_healthy_slotted_machine_has_only_its_frozen_aliases_flagged()
    {
        Slotted(V2, V1);
        var census = Take();
        Assert.Equal(InstallLayout.Slotted, census.Layout);
        Assert.Equal(["H17"], Rows(census));
        Assert.Equal("stable-entry.json", census.Flags[0].File);
    }

    [Fact]
    public void A_converted_machine_is_converted_and_still_shows_what_it_left_behind()
    {
        Slotted(V2, V1);
        Write("update-owner.json", "{\"Owner\":\"supervisor\"}");
        Write("update-txn.json", "{}");
        var census = Take();
        Assert.Equal(InstallLayout.Converted, census.Layout);
        Assert.Contains("H15", Rows(census));
    }

    [Fact]
    public void An_update_record_left_behind_is_H15_and_one_that_cannot_be_read_is_H16()
    {
        InPlace();
        Write("update-txn.json", "{\"Phase\":1}");
        Assert.Equal(["H15"], Rows(Take()));
        Write("update-txn.json", "{ damaged");
        Assert.Equal(["H16"], Rows(Take()));
        Assert.Equal("update-txn.json", Take().Flags[0].File);
    }

    [Fact]
    public void Swept_packages_are_H13_for_the_pointer_and_H14_for_the_ledger()
    {
        Slotted(V2, V1);
        File.Delete(At(Package(V2)));
        Assert.Equal(["H13", "H17"], Rows(Take()));
        File.Delete(At(Package(V1)));
        var census = Take();
        Assert.Equal(["H13", "H14", "H17"], Rows(census));
        Assert.Equal(Package(V1), census.Flags[1].File);
    }

    [Fact]
    public void A_ledger_with_no_pointer_is_H19_and_names_its_swept_package()
    {
        Slotted(V2, V1);
        File.Delete(At("active-slot.json"));
        File.Delete(At(Package(V1)));
        var census = Take();
        Assert.Equal(InstallLayout.Slotted, census.Layout);
        Assert.Equal(["H14", "H19", "H29"], Rows(census));   // with no pointer, the current package is named by nothing
    }

    [Fact]
    public void A_damaged_pointer_is_H24_and_one_naming_its_current_as_previous_is_H32()
    {
        Slotted(V2, V1);
        Write("active-slot.json", new JsonObject { ["Current"] = Target(V2), ["Previous"] = Target(V2) }.ToJsonString());
        Assert.Contains("H32", Rows(Take()));
        Write("active-slot.json", "{ damaged");
        var census = Take();
        Assert.Contains("H24", Rows(census));
        Assert.DoesNotContain("H13", Rows(census));
    }

    [Fact]
    public void Slots_off_under_a_pointer_is_H22_and_a_missing_current_folder_H23()
    {
        Slotted(V2, V1);
        Write("slot-activation.json", "{\"On\":false,\"ChangedAt\":\"2026-01-01T00:00:00+00:00\"}");
        Directory.Delete(At("current"), recursive: true);
        Assert.Equal(["H17", "H22", "H23"], Rows(Take()));
    }

    [Fact]
    public void A_missing_root_alias_is_H26_and_an_interrupted_rebootstrap_H20()
    {
        Slotted(V2, V1);
        File.Delete(At("AgentBridge.exe"));
        Write("agent-bridge-hostw.exe.rebootstrap-old");
        Write(".bootstrap-0123.tmp");
        var census = Take();
        Assert.Equal(["H17", "H20", "H20", "H26"], Rows(census));
        Assert.Equal("AgentBridge.exe", census.Flags[3].File);
    }

    [Fact]
    public void Leftovers_nothing_names_are_H29_and_a_profile_coordinator_folder_H12()
    {
        Slotted(V2, V1);
        Write("packages/slot-SHA256-" + new string('9', 64) + ".nupkg");
        Write(".baseline-handoff-01.tmp");
        Directory.CreateDirectory(At("current-inplace"));
        var profile = Directory.CreateDirectory(At("profile")).FullName;
        Write("profile/app-update-coordinator/stage/coordinator.json");
        var census = Take(profile);
        Assert.Equal(["H12", "H17", "H29", "H29", "H29"], Rows(census));
        Assert.Equal(Path.Combine(profile, "app-update-coordinator"), census.Flags[0].File);
    }

    [Fact]
    public void Linked_slots_are_flagged_and_nothing_under_them_is_read()
    {
        InPlace();
        var elsewhere = Directory.CreateTempSubdirectory("install-census-target-").FullName;
        try
        {
            try { Directory.CreateSymbolicLink(At("slots"), elsewhere); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return; }   // no right to make links here
            var census = Take();
            Assert.Equal(["H27"], Rows(census));
            Assert.Equal("slots", census.Flags[0].File);
        }
        finally { Directory.Delete(elsewhere); }
    }

    [Fact]
    public void The_planner_is_handed_the_census()
    {
        InPlace();
        var seen = new Observed(StateRead.Missing, null, null, [], [], [], null, DateTimeOffset.UnixEpoch) { Census = Take() };
        Assert.Equal(InstallLayout.InPlace, seen.Census!.Layout);
    }
}
