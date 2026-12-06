using System.Diagnostics;
using System.Security.Cryptography;
using AgentBridge.App.Core;
using AgentBridge.Local;
using Xunit;

// #3305 S2b-2: the press reads the shipped and the installed launcher without elevation. "Not there" and "there but unreadable" are never confused, because the first
// installs a launcher and the second must change nothing.
public sealed class DiskLauncherFilesTests : IDisposable
{
    readonly string folder = Directory.CreateTempSubdirectory("ab-launcher-").FullName;
    public void Dispose() => Directory.Delete(folder, recursive: true);

    string At(string name) => Path.Combine(folder, name);

    // Any built assembly carries a version resource, as the launcher will.
    string Versioned(string name)
    {
        File.Copy(typeof(DiskLauncherFiles).Assembly.Location, At(name));
        return At(name);
    }

    [Fact]
    public void A_file_or_folder_that_is_not_there_is_no_launcher()
    {
        var files = new DiskLauncherFiles(At("script-run.exe"), Path.Combine(folder, "none", "script-run.exe"));
        Assert.Null(files.Offered());
        Assert.Null(files.Installed());
    }

    [Fact]
    public void A_launcher_is_read_as_its_path_its_file_version_and_the_hash_of_its_bytes()
    {
        var offered = Versioned("offered.exe");
        var installed = Versioned("installed.exe");
        var files = new DiskLauncherFiles(offered, installed);
        var info = FileVersionInfo.GetVersionInfo(offered);
        var read = files.Offered()!;
        Assert.Equal(offered, read.Path);
        Assert.Equal(new Version(info.FileMajorPart, info.FileMinorPart, info.FileBuildPart, info.FilePrivatePart), read.Version);
        Assert.Equal(Convert.ToHexStringLower(SHA256.HashData(File.ReadAllBytes(offered))), read.Sha256);
        Assert.Equal(installed, files.Installed()!.Path);
        Assert.Equal(LauncherChange.Keep, ScriptLauncherRules.Decide(files.Installed(), read));
        Assert.Equal(read, files.Offered());
    }

    [Fact]
    public void A_changed_file_reads_differently_so_a_confirm_after_the_change_is_refused()
    {
        var path = Versioned("script-run.exe");
        var files = new DiskLauncherFiles(path, At("installed.exe"));
        var before = files.Offered();
        using (var append = new FileStream(path, FileMode.Append)) { append.WriteByte(0); }
        Assert.NotEqual(before, files.Offered());
    }

    [Fact]
    public void A_file_with_no_version_is_present_but_the_rules_refuse_it()
    {
        File.WriteAllText(At("script-run.exe"), "not a program");
        var read = new DiskLauncherFiles(At("script-run.exe"), At("installed.exe")).Offered()!;
        Assert.Null(read.Version);
        Assert.NotNull(read.Sha256);
        Assert.Equal(LauncherChange.Unreadable, ScriptLauncherRules.Decide(null, read));
    }

    [Fact]
    public void A_launcher_that_is_there_but_cannot_be_opened_is_never_taken_for_missing()
    {
        Directory.CreateDirectory(At("installed.exe"));
        var offered = Versioned("script-run.exe");
        var installed = new DiskLauncherFiles(offered, At("installed.exe")).Installed();
        Assert.Equal(new LauncherFile(At("installed.exe"), null, null), installed);
        if (!OperatingSystem.IsWindows()) { return; } // an exclusive open is enforced by Windows
        using var held = new FileStream(offered, FileMode.Open, FileAccess.Read, FileShare.None);
        Assert.Equal(new LauncherFile(offered, null, null), new DiskLauncherFiles(offered, At("installed.exe")).Offered());
    }

    [Fact]
    public void A_launcher_someone_is_writing_is_unreadable_not_half_read()
    {
        if (!OperatingSystem.IsWindows()) { return; } // share modes are Windows' rule
        var path = Versioned("script-run.exe");
        using var writer = new FileStream(path, FileMode.Open, FileAccess.Write, FileShare.ReadWrite);
        Assert.Equal(new LauncherFile(path, null, null), new DiskLauncherFiles(path, At("installed.exe")).Offered());
    }

    [Fact]
    public void A_relative_launcher_path_is_refused_so_the_current_folder_never_chooses_the_file()
    {
        Assert.Throws<ArgumentException>(() => new DiskLauncherFiles("script-run.exe", At("installed.exe")));
        Assert.Throws<ArgumentException>(() => new DiskLauncherFiles(At("offered.exe"), @"Slipgates\script-run.exe"));
    }
}
