using System.Diagnostics;
using AgentBridge.Host.Reaping;
using Microsoft.Extensions.Time.Testing;
using Xunit;

public sealed class SessionReaperReceiptPathTests
{
    [Theory]
    [Trait("Category", "Process")]
    [InlineData("profile", true, false)]
    [InlineData("profile", true, true)]
    [InlineData("reaper", true, false)]
    [InlineData("reaper", false, false)]
    [InlineData("receipts", true, false)]
    public async Task Linked_receipt_paths_refuse_before_creating_or_retaining_files(
        string component, bool existingReceipts, bool trailingSeparator)
    {
        var root = Path.Combine(Path.GetTempPath(), "ab-reaper-links-" + Guid.NewGuid().ToString("N"));
        var profile = Path.Combine(root, "profile");
        var outside = Directory.CreateDirectory(Path.Combine(root, "outside")).FullName;
        var link = component switch
        {
            "profile" => profile,
            "reaper" => Path.Combine(profile, "reaper"),
            _ => Path.Combine(profile, "reaper", "receipts"),
        };
        var receipts = component switch
        {
            "profile" => Path.Combine(outside, "reaper", "receipts"),
            "reaper" => Path.Combine(outside, "receipts"),
            _ => outside,
        };
        var now = DateTimeOffset.Parse("2026-11-18T05:00:00Z");
        var log = new List<string>();
        Directory.CreateDirectory(Path.GetDirectoryName(link)!);
        try
        {
            if (existingReceipts)
            {
                Directory.CreateDirectory(receipts);
                var old = Path.Combine(receipts, Guid.NewGuid().ToString("N") + ".json");
                File.WriteAllText(old, "preserve old receipt");
                File.SetLastWriteTimeUtc(old, now.AddDays(-8).UtcDateTime);
            }
            File.WriteAllText(Path.Combine(outside, "notes.txt"), "preserve unrelated file");
            string[] Snapshot() => Directory.GetFileSystemEntries(outside, "*", SearchOption.AllDirectories)
                .Order(StringComparer.Ordinal).Select(path => Directory.Exists(path) ? path + ":directory"
                    : path + ":" + File.GetLastWriteTimeUtc(path).Ticks + ":" + File.ReadAllText(path)).ToArray();
            var before = Snapshot();
            LinkDirectory(link, outside);
            try
            {
                await using var service = new SessionReaperService(
                    trailingSeparator ? profile + Path.DirectorySeparatorChar : profile, "fixture-vm",
                    _ => Task.FromResult(new SessionReaperEvidence(
                        SessionReaperPolicyTests.Snapshot(SessionReaperPolicyTests.Builder()), [])),
                    () => new() { MachineId = "fixture-vm", IsVm = true, OwnerLaptop = false, Live = true },
                    log.Add, new FakeTimeProvider(now));
                var completed = false;
                service.Completed += _ => completed = true;
                await Assert.ThrowsAsync<IOException>(() => service.CycleAsync());
                Assert.False(completed);
                Assert.Equal(before, Snapshot());
                Assert.Empty(Directory.GetFiles(outside, "*.tmp", SearchOption.AllDirectories));
                Assert.Equal("session reaper receipt unavailable (IOException); no ending permitted", Assert.Single(log));
            }
            finally { Directory.Delete(link); }
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    static void LinkDirectory(string link, string target)
    {
        if (!OperatingSystem.IsWindows()) { Directory.CreateSymbolicLink(link, target); return; }
        using var process = Process.Start(new ProcessStartInfo("cmd.exe", ["/c", "mklink", "/J", link, target])
        {
            UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardOutput = true, RedirectStandardError = true,
        })!;
        process.WaitForExit();
        Assert.Equal(0, process.ExitCode);
        Assert.Equal(target, new DirectoryInfo(link).LinkTarget);
    }
}
