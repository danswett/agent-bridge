using AgentBridge.App.Core;
using AgentBridge.Host.Core.Diagnostics;
using AgentBridge.Protocol;
using Microsoft.Extensions.Time.Testing;
using Xunit;

namespace AgentBridge.App.Tests;

// #6731: two profiles' apps run at once, and a journal rewrites its file from its own records, so each profile has its own.
public sealed class AppJournalTests : IDisposable
{
    readonly string folder = Directory.CreateTempSubdirectory("app-journal-").FullName;
    readonly FakeTimeProvider time = new(new DateTimeOffset(2026, 12, 15, 9, 0, 0, TimeSpan.Zero));

    public void Dispose() => Directory.Delete(folder, recursive: true);

    [Fact]
    public void Each_profiles_app_keeps_its_own_records_and_the_default_keeps_its_file()
    {
        Assert.Equal("diagnostics-journal.jsonl", AppJournal.FileName("default"));
        DiagnosticsJournal Open(string profile) => new(time, Path.Combine(folder, AppJournal.FileName(profile)));
        var (main, dev) = (Open("default"), Open("dev"));
        main.Record(JournalEvents.Crash(new InvalidOperationException(), "1.2.3"));
        dev.Record(JournalEvents.Crash(new IOException(), "1.2.3"));
        dev.Record(JournalEvents.Crash(new IOException(), "1.2.3"));

        string[] Types(string profile) => [.. Open(profile).Read(JournalContract.MaxEntries, JournalContract.MaxTotalBytes).Entries.Select(e => e.Exception?.Type ?? "")];
        Assert.Equal(["System.InvalidOperationException"], Types("default"));
        Assert.Equal(["System.IO.IOException", "System.IO.IOException"], Types("dev"));
    }
}
