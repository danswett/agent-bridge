namespace AgentBridge.Quality.Tests;

public class TrivyDbTests
{
    const string Mirror = "mirror.gcr.io/aquasec/trivy-db:2";
    const string Ghcr = "ghcr.io/aquasecurity/trivy-db:2";

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void The_first_repository_serving_a_database_wins(bool mirrorFails)
    {
        WithFolders((cache, fallback) =>
        {
            var calls = new List<string>();
            var fresh = TrivyDb.Download(cache, fallback, args =>
            {
                Assert.Equal(["image", "--download-db-only", "--no-progress", "--cache-dir", cache, "--db-repository"], args.Take(6));
                calls.Add(args[6]);
                if (mirrorFails && args[6] == Mirror) return 1;
                SaveDatabase(cache);
                return 0;
            }, TextWriter.Null);
            Assert.True(fresh);
            Assert.Equal(mirrorFails ? [Mirror, Ghcr] : [Mirror], calls);
            Assert.True(File.Exists(Path.Combine(cache, "db", "trivy.db")));
        });
    }

    [Theory]
    [InlineData(0, false)]
    [InlineData(1, true)]
    [InlineData(1, false)]
    public void A_successful_exit_and_a_database_file_are_both_required(int exit, bool writesFile)
    {
        WithFolders((cache, fallback) =>
        {
            var calls = 0;
            var error = Assert.Throws<InvalidOperationException>(() => TrivyDb.Download(cache, fallback, _ =>
            {
                calls++;
                if (writesFile) SaveDatabase(cache);
                return exit;
            }, TextWriter.Null));
            Assert.Contains("No vulnerability database from any of", error.Message);
            Assert.Equal(2, calls);
        });
    }

    [Fact]
    public void Both_registry_failures_use_the_recent_saved_database_without_claiming_freshness()
    {
        WithFolders((cache, fallback) =>
        {
            SaveDatabase(fallback);
            Directory.CreateDirectory(Path.Combine(fallback, "db", "nested"));
            File.WriteAllText(Path.Combine(fallback, "db", "nested", "extra"), "saved");
            Assert.False(TrivyDb.Download(cache, fallback, _ => 1, TextWriter.Null));
            Assert.Equal("db", File.ReadAllText(Path.Combine(cache, "db", "trivy.db")));
            Assert.Equal("saved", File.ReadAllText(Path.Combine(cache, "db", "nested", "extra")));
        });
    }

    [Theory]
    [InlineData("old")]
    [InlineData("no metadata")]
    [InlineData("no database")]
    public void An_expired_or_incomplete_saved_database_does_not_allow_a_scan(string failure)
    {
        WithFolders((cache, fallback) =>
        {
            SaveDatabase(fallback);
            var metadata = Path.Combine(fallback, "db", "metadata.json");
            if (failure == "old") File.SetLastWriteTimeUtc(metadata, DateTime.UtcNow.AddHours(-48));
            if (failure == "no metadata") File.Delete(metadata);
            if (failure == "no database") File.Delete(Path.Combine(fallback, "db", "trivy.db"));
            Assert.Throws<InvalidOperationException>(() => TrivyDb.Download(cache, fallback, _ => 1, TextWriter.Null));
            Assert.False(File.Exists(Path.Combine(cache, "db", "trivy.db")));
        });
    }

    [Fact]
    public void Missing_cache_directory_fails_before_invoking_trivy()
    {
        Assert.Throws<ArgumentException>(() => TrivyDb.Download("", null,
            _ => throw new Xunit.Sdk.XunitException("Trivy must not run"), TextWriter.Null));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Only_a_fresh_download_sets_the_action_output(bool fresh)
    {
        WithFolders((cache, fallback) =>
        {
            SaveDatabase(fallback);
            var output = Path.Combine(fallback, "output");
            Assert.Equal(0, TrivyDb.Run(new() { ["cache-dir"] = cache, ["fallback-dir"] = fallback, ["output"] = output },
                TextWriter.Null, _ =>
                {
                    if (fresh) SaveDatabase(cache);
                    return fresh ? 0 : 1;
                }));
            Assert.Equal(fresh ? "db-fresh=true\n" : "", File.Exists(output) ? File.ReadAllText(output) : "");
        });
    }

    [Fact]
    public void An_unavailable_executable_can_still_use_the_saved_database()
    {
        WithFolders((cache, fallback) =>
        {
            SaveDatabase(fallback);
            Assert.False(TrivyDb.Download(cache, fallback, _ => throw new System.ComponentModel.Win32Exception(2), TextWriter.Null));
        });
    }

    [Fact]
    public void The_command_rejects_an_empty_cache_before_loading_the_catalog_or_running_trivy()
    {
        Assert.Throws<ArgumentException>(() => Program.Run(["trivy-db", "--cache-dir", ""], TextWriter.Null));
    }

    static void SaveDatabase(string root)
    {
        Directory.CreateDirectory(Path.Combine(root, "db"));
        File.WriteAllText(Path.Combine(root, "db", "trivy.db"), "db");
        File.WriteAllText(Path.Combine(root, "db", "metadata.json"), "{}");
    }

    static void WithFolders(Action<string, string> test)
    {
        var folder = Fixture.ScratchFolder();
        try { test(Path.Combine(folder, "cache with spaces"), Path.Combine(folder, "fallback")); }
        finally { Fixture.Delete(folder); }
    }
}
