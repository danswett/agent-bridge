using System.Net;
using System.Text.Json;
using AgentBridge.Host;
using AgentBridge.Host.Core.Updates;
using AgentBridge.Host.Core.Processes;
using Microsoft.Extensions.Time.Testing;
using Velopack;
using Velopack.Locators;
using Velopack.Sources;
using Xunit;

// What else runs from this installation, and the release list the app's updater checks through, without an installed package.
public sealed class HostUpdatesTests : IDisposable
{
    readonly string root = Path.Combine(Path.GetTempPath(), "abhup-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        if (Directory.Exists(root)) { Directory.Delete(root, true); }
    }

    [Fact]
    public void The_host_update_gate_exempts_only_readable_cli_clients()
    {
        NativeHostProcesses.Observed mcp = new(8181, Path.Combine(root, "agent-bridge-host.exe"),
            "\"agent-bridge-host.exe\" mcp", DateTimeOffset.UnixEpoch);
        Assert.Null(HostUpdateGate.OtherHosts(root, 1, [mcp]));
        Assert.NotNull(HostUpdateGate.OtherHosts(root, 1, [mcp with { Image = null }]));
        Assert.NotNull(HostUpdateGate.OtherHosts(root, 1, [mcp with { StartedAt = null }]));
        Assert.Null(HostUpdateGate.OtherHosts(root, 1, [mcp with { CommandLine = "host.exe mcp --profile work" }]));
        Assert.Null(HostUpdateGate.OtherHosts(root, 1, [mcp with { CommandLine = "host.exe inbox read --session-id 0123456789abcdef" }]));
        Assert.Null(HostUpdateGate.OtherHosts(root, 1, [mcp with { CommandLine = "host.exe send --session-id 0123456789abcdef --text-file \"C:\\Agent Data\\m.txt\"" }]));
        Assert.Null(HostUpdateGate.OtherHosts(root, 1, [mcp with { CommandLine = "host.exe fleet launch --role coder" }]));
        Assert.NotNull(HostUpdateGate.OtherHosts(root, 1, [mcp with { CommandLine = "host.exe \"send\"" }]));
        Assert.NotNull(HostUpdateGate.OtherHosts(root, 1, [mcp with { CommandLine = "host.exe" }]));
        Assert.NotNull(HostUpdateGate.OtherHosts(root, 1, [mcp with { CommandLine = "host.exe migrate" }]));
        Assert.NotNull(HostUpdateGate.OtherHosts(root, 1, [mcp with { CommandLine = "host.exe hooks install --agent codex" }]));
        Assert.NotNull(HostUpdateGate.OtherHosts(root, 1, [mcp with { CommandLine = "host.exe hooks remove --agent claude" }]));
        Assert.NotNull(HostUpdateGate.OtherHosts(root, 1, [mcp with { CommandLine = "host.exe hooks cleanup" }]));
        Assert.NotNull(HostUpdateGate.OtherHosts(root, 1, [mcp with { CommandLine = "host.exe sign-in --relay https://relay.example" }]));
        Assert.NotNull(HostUpdateGate.OtherHosts(root, 1, [mcp with { CommandLine = "host.exe config set messageDelivery.mailbox off" }]));
        Assert.NotNull(HostUpdateGate.OtherHosts(root, 1, [mcp with { CommandLine = "host.exe audit archive" }]));
        Assert.NotNull(HostUpdateGate.OtherHosts(root, 1, [mcp with { CommandLine = "host.exe whoami" }]));
        Assert.NotNull(HostUpdateGate.OtherHosts(root, 1, [mcp with { CommandLine = "host.exe agents lite kill" }]));
        Assert.Null(HostUpdateGate.OtherHosts(root, 1, [mcp with { CommandLine = "host.exe audit gate --since 2026-12-16T00:00:00Z" }]));
        Assert.NotNull(HostUpdateGate.OtherHosts(root, 1, [mcp with { CommandLine = "host.exe keeper --profile work" }]));
        Assert.NotNull(HostUpdateGate.OtherHosts(root, 1, [mcp with { CommandLine = "host.exe serve --profile work" }]));
        // This host itself is not another one.
        Assert.Null(HostUpdateGate.OtherHosts(root, mcp.Pid, [mcp with { CommandLine = "host.exe serve --profile work" }]));
        Assert.Null(HostUpdateGate.OtherHosts(root, 1, [mcp with { Image = Path.Combine(root + "-other", "host.exe") }]));
        Assert.Null(HostUpdateGate.OtherHosts(root, 1,
            [mcp with { Image = Path.Combine(root + "-other", "host.exe"), CommandLine = "host.exe serve --profile work" }]));
    }

    // A release carrying both architectures, as build/publish-prerelease.ps1 publishes it: x64's
    // packages in the feed copies installed before Arm64 builds read (releases.win.json), Arm64's in
    // their own, named as vpk names them (build/app-channels.ps1). Arm64's is the newer here, so an
    // x64 copy that took it would show.
    [Theory]
    [InlineData("win", "0.1.600", "0.1.601")]
    [InlineData("win", "0.1.601", null)]
    [InlineData("win-arm64", "0.1.600", "0.1.602")]
    [InlineData("win-arm64", "0.1.602", null)]
    public async Task An_installed_copy_is_offered_only_its_own_architectures_release_from_a_feed_carrying_both(string channel, string installed, string? offered)
    {
        var feed = Path.Combine(root, "releases");
        Directory.CreateDirectory(feed);
        static string Feed(string version, string file) =>
            $$"""{"Assets":[{"PackageId":"AgentBridgeApp","Version":"{{version}}","Type":"Full","FileName":"{{file}}","SHA1":"0000000000000000000000000000000000000000","SHA256":"0000000000000000000000000000000000000000000000000000000000000000","Size":1}]}""";
        File.WriteAllText(Path.Combine(feed, "releases.win.json"), Feed("0.1.601", "AgentBridgeApp-0.1.601-full.nupkg"));
        File.WriteAllText(Path.Combine(feed, "releases.win-arm64.json"), Feed("0.1.602", "AgentBridgeApp-0.1.602-win-arm64-full.nupkg"));
        var packages = Directory.CreateDirectory(Path.Combine(root, "packages")).FullName;
        var copy = new TestVelopackLocator("AgentBridgeApp", installed, packages, null, null, null, channel);

        var found = await new UpdateManager(new SimpleFileSource(new DirectoryInfo(feed)), null, copy).CheckForUpdatesAsync();

        Assert.Equal(offered, found?.TargetFullRelease.Version.ToString());
    }

    [Fact]
    public async Task Checks_on_GitHub_go_through_the_machines_shared_discovery_so_a_limit_holds_every_check_until_it_resets()
    {
        var packages = Directory.CreateDirectory(Path.Combine(root, "packages")).FullName;
        var copy = new TestVelopackLocator("AgentBridgeApp", "0.1.600", packages, null, null, null, "win");
        var time = new FakeTimeProvider(new DateTimeOffset(2026, 11, 4, 20, 0, 0, TimeSpan.Zero));
        var github = new FakeGitHub();
        using var discovery = new ReleaseDiscovery(Path.Combine(root, "app"), github, time, random: () => 0, cdn: false);
        github.Answer = () => new HttpResponseMessage(HttpStatusCode.TooManyRequests) { Headers = { RetryAfter = new(TimeSpan.FromMinutes(2)) } };

        var limited = await Assert.ThrowsAsync<ReleaseDiscoveryException>(() => CheckAsync(discovery, copy));
        Assert.True(limited.Limited);
        await Assert.ThrowsAsync<ReleaseDiscoveryException>(() => CheckAsync(discovery, copy));
        Assert.Equal(1, github.Requests);

        // A release without this channel's feed offers nothing, as Velopack's own source treats it.
        time.Advance(TimeSpan.FromMinutes(2));
        github.Answer = () => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent("""[{"name":"Agent Bridge 0.1.601","prerelease":true,"published_at":"2026-11-04T19:00:00Z","assets":[]}]"""),
        };
        Assert.Null(await CheckAsync(discovery, copy));
        Assert.Null(await CheckAsync(discovery, copy));
        Assert.Equal(2, github.Requests);
        Assert.Equal("https://api.github.com/repos/danswett/agent-bridge/releases?per_page=10&page=1", github.Url);
    }

    // #3441: a check a person pressed must not be answered from the shared list a background check
    // would reuse.
    [Fact]
    public async Task A_pressed_check_asks_past_the_shared_list_and_a_background_check_does_not()
    {
        var packages = Directory.CreateDirectory(Path.Combine(root, "packages")).FullName;
        var copy = new TestVelopackLocator("AgentBridgeApp", "0.1.600", packages, null, null, null, "win");
        var github = new FakeGitHub
        {
            Answer = () => new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("""[{"name":"Agent Bridge 0.1.601","prerelease":true,"published_at":"2026-11-04T19:00:00Z","assets":[]}]"""),
            },
        };
        using var discovery = new ReleaseDiscovery(Path.Combine(root, "app"), github, random: () => 0, cdn: false);

        Assert.Null(await CheckAsync(discovery, copy));
        Assert.Null(await CheckAsync(discovery, copy, pressed: false));
        Assert.Equal(1, github.Requests);
        Assert.Null(await CheckAsync(discovery, copy, pressed: true));
        Assert.Equal(2, github.Requests);
    }

    // GitHub's own shape, as the API lists releases: the adapter keeps each release's assets, so
    // Velopack finds the channel's feed among them, and leaves pre-releases out when they are off.
    [Theory]
    [InlineData(true, "0.1.602", "Slipgates")]
    [InlineData(false, "0.1.601", "Slipgates")]
    [InlineData(true, "0.1.602", "AgentBridgeApp")]
    [InlineData(false, "0.1.601", "AgentBridgeApp")]
    public async Task A_release_GitHub_lists_is_offered_from_its_channel_feed_and_a_pre_release_only_when_they_are_on(bool prereleases, string offered, string downloadName)
    {
        var packages = Directory.CreateDirectory(Path.Combine(root, "packages")).FullName;
        var copy = new TestVelopackLocator("AgentBridgeApp", "0.1.600", packages, null, null, null, "win");
        static string Download(string version, string file) => $"https://github.com/danswett/agent-bridge/releases/download/v{version}/{file}";
        string Release(string version, bool pre, string published) => $$"""
            {"name":"Agent Bridge {{version}}","prerelease":{{(pre ? "true" : "false")}},"published_at":"{{published}}","assets":[
              {"name":"releases.win.json","url":"https://api.github.com/repos/danswett/agent-bridge/releases/assets/1","browser_download_url":"{{Download(version, "releases.win.json")}}","content_type":"application/json"},
              {"name":"AgentBridgeApp-{{version}}-full.nupkg","url":"https://api.github.com/repos/danswett/agent-bridge/releases/assets/2","browser_download_url":"{{Download(version, $"AgentBridgeApp-{version}-full.nupkg")}}","content_type":"application/octet-stream"},
              {"name":"{{downloadName}}-win-Setup.exe","browser_download_url":"{{Download(version, $"{downloadName}-win-Setup.exe")}}","content_type":"application/octet-stream"},
              {"name":"{{downloadName}}-win-Portable.zip","browser_download_url":"{{Download(version, $"{downloadName}-win-Portable.zip")}}","content_type":"application/zip"},
              {"name":"{{downloadName}}-win-arm64-Setup.exe","browser_download_url":"{{Download(version, $"{downloadName}-win-arm64-Setup.exe")}}","content_type":"application/octet-stream"},
              {"name":"{{downloadName}}-win-arm64-Portable.zip","browser_download_url":"{{Download(version, $"{downloadName}-win-arm64-Portable.zip")}}","content_type":"application/zip"}]}
            """;
        static string Feed(string version) =>
            $$"""{"Assets":[{"PackageId":"AgentBridgeApp","Version":"{{version}}","Type":"Full","FileName":"AgentBridgeApp-{{version}}-full.nupkg","SHA1":"0000000000000000000000000000000000000000","SHA256":"0000000000000000000000000000000000000000000000000000000000000000","Size":1}]}""";
        var github = new FakeGitHub();
        github.Answer = () => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent($"[{Release("0.1.602", true, "2026-11-04T20:00:00Z")},{Release("0.1.601", false, "2026-11-04T19:00:00Z")}]"),
        };
        using var discovery = new ReleaseDiscovery(Path.Combine(root, "app"), github, random: () => 0, cdn: false);
        var feeds = new FakeDownloads(new()
        {
            [Download("0.1.602", "releases.win.json")] = Feed("0.1.602"),
            [Download("0.1.601", "releases.win.json")] = Feed("0.1.601"),
        });
        var source = new DiscoveredGithubSource(Repository, prereleases, discovery, feeds);

        var found = await new UpdateManager(source, null, copy).CheckForUpdatesAsync();

        Assert.Equal(offered, found?.TargetFullRelease.Version.ToString());
        Assert.Equal(1, github.Requests);
    }

    // A list whose releases have a field of the wrong type is GitHub's answer that couldn't be
    // read, backed off and never kept, rather than a JsonException from the cache at every check.
    [Theory]
    [InlineData("""[{"name":"Agent Bridge 0.1.601","prerelease":{},"assets":[]}]""")]
    [InlineData("""[{"name":"Agent Bridge 0.1.601","prerelease":true,"published_at":"soon","assets":[]}]""")]
    [InlineData("""[{"name":"Agent Bridge 0.1.601","prerelease":true,"assets":{"name":"releases.win.json"}}]""")]
    public async Task A_release_list_with_a_field_the_updater_cannot_read_is_a_failure_backed_off_not_kept(string list)
    {
        var packages = Directory.CreateDirectory(Path.Combine(root, "packages")).FullName;
        var copy = new TestVelopackLocator("AgentBridgeApp", "0.1.600", packages, null, null, null, "win");
        var time = new FakeTimeProvider(new DateTimeOffset(2026, 11, 4, 20, 0, 0, TimeSpan.Zero));
        var github = new FakeGitHub { Answer = () => new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(list) } };
        using var discovery = new ReleaseDiscovery(Path.Combine(root, "app"), github, time, random: () => 0, cdn: false);

        var failed = await Assert.ThrowsAsync<ReleaseDiscoveryException>(() => CheckAsync(discovery, copy));
        Assert.StartsWith("GitHub's answer to the update check could not be read.", failed.Message);
        await Assert.ThrowsAsync<ReleaseDiscoveryException>(() => CheckAsync(discovery, copy));
        Assert.Equal(1, github.Requests);

        time.Advance(ReleaseDiscovery.FirstBackoff);
        github.Answer = () => new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("[]") };
        Assert.Null(await CheckAsync(discovery, copy));
        Assert.Equal(2, github.Requests);
    }

    sealed class FakeDownloads(Dictionary<string, string> files) : IFileDownloader
    {
        public Task<byte[]> DownloadBytes(string url, IDictionary<string, string>? headers = null, double timeout = 30) =>
            Task.FromResult(System.Text.Encoding.UTF8.GetBytes(files[url]));
        public Task<string> DownloadString(string url, IDictionary<string, string>? headers = null, double timeout = 30) =>
            Task.FromResult(files[url]);
        public Task DownloadFile(string url, string targetFile, Action<int> progress, IDictionary<string, string>? headers = null, double timeout = 30, CancellationToken cancelToken = default) =>
            throw new InvalidOperationException("nothing is downloaded here");
    }

    sealed class FakeGitHub : HttpMessageHandler
    {
        public Func<HttpResponseMessage> Answer = () => new(HttpStatusCode.InternalServerError);
        public int Requests;
        public string? Url;

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref Requests);
            Url = request.RequestUri?.ToString();
            return Task.FromResult(Answer());
        }
    }

    // #927: the release list from the CDN first while the switch is on, and from GitHub whenever
    // the CDN's can't be trusted. Releases name their feeds under this repository's GitHub releases.
    static string Downloaded(string version, string file) => $"{ReleaseDiscovery.DownloadPrefix}v{version}/{file}";

    static string Listed(string version, string? feed = null, string index = "releases.win.json", bool pre = true) => $$"""
        {"tag_name":"v{{version}}","name":"Agent Bridge {{version}}","draft":false,"prerelease":{{(pre ? "true" : "false")}},"published_at":"2026-11-07T18:00:00Z","assets":[
          {"name":"{{index}}","url":"https://api.github.com/repos/danswett/agent-bridge/releases/assets/1","browser_download_url":"{{feed ?? Downloaded(version, index)}}","content_type":"application/json"}]}
        """;

    static string ChannelFeed(string version) =>
        $$"""{"Assets":[{"PackageId":"AgentBridgeApp","Version":"{{version}}","Type":"Full","FileName":"AgentBridgeApp-{{version}}-full.nupkg","SHA1":"0000000000000000000000000000000000000000","SHA256":"0000000000000000000000000000000000000000000000000000000000000000","Size":1}]}""";

    static HttpResponseMessage Listing(string json)
    {
        return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(json) };
    }

    // The CDN's answer, saying how old its copy is, as it must for it to be used.
    static HttpResponseMessage Relayed(string json, TimeSpan age = default)
    {
        var answer = Listing(json);
        answer.Headers.Age = age;
        return answer;
    }

    const string Foreign = "https://example.com/releases.win.json";

    const string Repository = "https://github.com/danswett/agent-bridge";

    // One check through the shared source, as the app's updater makes it. pressed: a person asked, so the list kept for
    // background checks is asked past (#3441).
    static async Task<string?> CheckAsync(ReleaseDiscovery discovery, IVelopackLocator copy, bool pressed = false, IFileDownloader? feeds = null)
    {
        DiscoveredGithubSource.Pressed.Value = pressed;
        var source = new DiscoveredGithubSource(Repository, true, discovery, feeds, () => copy.CurrentlyInstalledVersion?.ToString());
        return (await new UpdateManager(source, null, copy).CheckForUpdatesAsync())?.TargetFullRelease.Version.ToString();
    }

    // What an installed copy is offered through the shared source, its feeds served from here:
    // each version's own, and one elsewhere offering 0.1.666, which no trusted list names.
    async Task<string?> OfferedAsync(ReleaseDiscovery discovery, string installed = "0.1.600", bool prereleases = true)
    {
        var packages = Directory.CreateDirectory(Path.Combine(root, "packages")).FullName;
        var copy = new TestVelopackLocator("AgentBridgeApp", installed, packages, null, null, null, "win");
        var feeds = new FakeDownloads(new()
        {
            [Downloaded("0.1.599", "releases.win.json")] = ChannelFeed("0.1.599"),
            [Downloaded("0.1.601", "releases.win.json")] = ChannelFeed("0.1.601"),
            [Downloaded("0.1.602", "releases.win.json")] = ChannelFeed("0.1.602"),
            [Downloaded("0.1.603", "releases.win.json")] = ChannelFeed("0.1.603"),
            [Foreign] = ChannelFeed("0.1.666"),
            ["https://github.com/someone/agent-bridge/releases/download/v0.1.666/releases.win.json"] = ChannelFeed("0.1.666"),
            [Downloaded("0.1.665", "releases.win.json")] = ChannelFeed("0.1.666"),
        });
        var source = new DiscoveredGithubSource(Repository, prereleases, discovery, feeds, () => installed);
        return (await new UpdateManager(source, null, copy).CheckForUpdatesAsync())?.TargetFullRelease.Version.ToString();
    }

    sealed class FakeWeb : HttpMessageHandler
    {
        public Func<HttpResponseMessage> Cdn = () => new(HttpStatusCode.ServiceUnavailable);
        public Func<HttpResponseMessage> GitHub = () => new(HttpStatusCode.InternalServerError);
        public int CdnRequests;
        public int GitHubRequests;
        public string? CdnUrl;

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (request.RequestUri!.Host == "releases.slipgates.com")
            {
                Interlocked.Increment(ref CdnRequests);
                CdnUrl = request.RequestUri.AbsoluteUri;
                return Task.FromResult(Cdn());
            }
            Interlocked.Increment(ref GitHubRequests);
            return Task.FromResult(GitHub());
        }
    }

    // The discovery's state file as a machine leaves it when GitHub last answered at that time: the
    // CDN is only read within GithubRevalidateEvery of it, so a test of the CDN says when.
    void GitHubAnsweredAt(DateTimeOffset at)
    {
        Directory.CreateDirectory(Path.Combine(root, "app"));
        File.WriteAllText(Path.Combine(root, "app", ReleaseDiscovery.FileName), $$"""{"gitHubAnsweredAt":"{{at:O}}"}""");
    }

    static DateTimeOffset AMinuteAgo() => DateTimeOffset.UtcNow.AddMinutes(-1);

    [Fact]
    public async Task With_the_switch_on_the_release_list_is_read_from_the_cdn_first_and_github_is_not_asked()
    {
        var web = new FakeWeb { Cdn = () => Relayed($"[{Listed("0.1.602")},{Listed("0.1.601")}]"), GitHub = () => Listing($"[{Listed("0.1.601")}]") };
        var said = new List<string>();
        GitHubAnsweredAt(AMinuteAgo());
        using var discovery = new ReleaseDiscovery(Path.Combine(root, "app"), web, random: () => 0, log: said.Add, cdn: true);

        Assert.Equal("0.1.602", await OfferedAsync(discovery));

        Assert.Equal((1, 0), (web.CdnRequests, web.GitHubRequests));
        Assert.Equal(ReleaseDiscovery.CdnList, web.CdnUrl);
        Assert.Equal(ReleaseDiscovery.Sources.Cdn, discovery.Source);
        Assert.Contains(said, line => line.StartsWith("update check: the release list came from the CDN", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData(HttpStatusCode.BadGateway)]
    [InlineData(HttpStatusCode.ServiceUnavailable)]
    [InlineData(HttpStatusCode.Found)]
    [InlineData(HttpStatusCode.NotFound)]
    public async Task A_cdn_that_answers_with_anything_but_a_list_falls_back_to_github(HttpStatusCode status)
    {
        GitHubAnsweredAt(AMinuteAgo());
        var web = new FakeWeb { Cdn = () => new HttpResponseMessage(status), GitHub = () => Listing($"[{Listed("0.1.601")}]") };
        var said = new List<string>();
        using var discovery = new ReleaseDiscovery(Path.Combine(root, "app"), web, random: () => 0, log: said.Add, cdn: true);

        Assert.Equal("0.1.601", await OfferedAsync(discovery));

        Assert.Equal((1, 1), (web.CdnRequests, web.GitHubRequests));
        Assert.Equal(ReleaseDiscovery.Sources.GitHub, discovery.Source);
        Assert.Contains($"update check: the CDN's release list was not used, as the CDN answered {(int)status}; asking GitHub", said);
    }

    [Fact]
    public async Task A_pressed_check_re_reads_the_CDN_fresh_and_asks_GitHub_nothing_with_the_CDN_switch_on()
    {
        GitHubAnsweredAt(AMinuteAgo());
        var web = new FakeWeb
        {
            Cdn = () => Relayed($"[{Listed("0.1.601")}]"),
            GitHub = () => Listing("[]"),
        };
        using var discovery = new ReleaseDiscovery(Path.Combine(root, "app"), web, random: () => 0, cdn: true);
        Assert.Equal("0.1.601", await OfferedAsync(discovery));
        Assert.Equal(ReleaseDiscovery.Sources.Cdn, discovery.Source);
        var packages = Path.Combine(root, "packages");
        var copy = new TestVelopackLocator("AgentBridgeApp", "0.1.600", packages, null, null, null, "win");
        web.Cdn = () => Relayed($"[{Listed("0.1.602")}]");
        var feeds = new FakeDownloads(new() { [Downloaded("0.1.602", "releases.win.json")] = ChannelFeed("0.1.602") });

        Assert.Equal("0.1.602", await CheckAsync(discovery, copy, pressed: true, feeds));
        Assert.Equal((2, 0), (web.CdnRequests, web.GitHubRequests));
        Assert.Equal(ReleaseDiscovery.Sources.Cdn, discovery.Source);
    }

    [Fact]
    public async Task The_switch_is_on_by_default_so_a_discovery_made_without_saying_asks_the_cdn_first()
    {
        GitHubAnsweredAt(AMinuteAgo());
        var web = new FakeWeb { Cdn = () => Relayed($"[{Listed("0.1.602")}]"), GitHub = () => Listing($"[{Listed("0.1.601")}]") };
        using var discovery = new ReleaseDiscovery(Path.Combine(root, "app"), web, random: () => 0);

        Assert.Equal("0.1.602", await OfferedAsync(discovery));

        Assert.Equal((1, 0), (web.CdnRequests, web.GitHubRequests));
        Assert.Equal(ReleaseDiscovery.Sources.Cdn, discovery.Source);
    }

    // What the relay's Worker answers when it has no copy and GitHub fails: a 502 with a JSON error body.
    [Fact]
    public async Task A_502_from_the_cdn_with_the_relays_error_body_falls_back_to_github()
    {
        GitHubAnsweredAt(AMinuteAgo());
        var web = new FakeWeb
        {
            Cdn = () => new HttpResponseMessage(HttpStatusCode.BadGateway) { Content = new StringContent("""{"error":"release list unavailable"}""") },
            GitHub = () => Listing($"[{Listed("0.1.601")}]"),
        };
        using var discovery = new ReleaseDiscovery(Path.Combine(root, "app"), web, random: () => 0);

        Assert.Equal("0.1.601", await OfferedAsync(discovery));

        Assert.Equal((1, 1), (web.CdnRequests, web.GitHubRequests));
        Assert.Equal(ReleaseDiscovery.Sources.GitHub, discovery.Source);
    }

    [Theory]
    [InlineData("<html><body>Bad gateway</body></html>")]
    [InlineData("""{"error":"release list unavailable"}""")]
    public async Task A_200_from_the_cdn_with_a_body_that_is_not_a_release_list_falls_back_to_github(string body)
    {
        GitHubAnsweredAt(AMinuteAgo());
        var web = new FakeWeb { Cdn = () => Relayed(body), GitHub = () => Listing($"[{Listed("0.1.601")}]") };
        var said = new List<string>();
        using var discovery = new ReleaseDiscovery(Path.Combine(root, "app"), web, random: () => 0, log: said.Add);

        Assert.Equal("0.1.601", await OfferedAsync(discovery));

        Assert.Equal((1, 1), (web.CdnRequests, web.GitHubRequests));
        Assert.Contains("update check: the CDN's release list was not used, as its list could not be read; asking GitHub", said);
    }

    // The list the relay answered live on 2026-11-07, trimmed to three releases: read by the same
    // checks and the same source the app uses, its asset URLs the canonical GitHub ones.
    [Fact]
    public async Task A_release_list_the_cdn_answered_live_is_used_and_offers_the_newest_release_for_the_win_channel()
    {
        GitHubAnsweredAt(AMinuteAgo());
        var live = await File.ReadAllTextAsync(Path.Combine(AppContext.BaseDirectory, "fixtures", "updates", "cdn-releases-live.json"));
        var web = new FakeWeb { Cdn = () => Relayed(live, TimeSpan.FromSeconds(76)), GitHub = () => new HttpResponseMessage(HttpStatusCode.InternalServerError) };
        using var discovery = new ReleaseDiscovery(Path.Combine(root, "app"), web, random: () => 0);
        var packages = Directory.CreateDirectory(Path.Combine(root, "packages")).FullName;
        var copy = new TestVelopackLocator("AgentBridgeApp", "0.1.3000", packages, null, null, null, "win");
        var feeds = new FakeDownloads(new()
        {
            [Downloaded("0.1.3570", "releases.win.json")] = ChannelFeed("0.1.3570"),
            [Downloaded("0.1.3534", "releases.win.json")] = ChannelFeed("0.1.3534"),
            [Downloaded("0.1.3522", "releases.win.json")] = ChannelFeed("0.1.3522"),
        });
        var source = new DiscoveredGithubSource(Repository, true, discovery, feeds, () => "0.1.3000");

        var offered = (await new UpdateManager(source, null, copy).CheckForUpdatesAsync())?.TargetFullRelease.Version.ToString();

        Assert.Equal("0.1.3570", offered);
        Assert.Equal((1, 0), (web.CdnRequests, web.GitHubRequests));
        Assert.Equal(ReleaseDiscovery.Sources.Cdn, discovery.Source);
    }

    [Theory]
    [InlineData(Foreign)]
    [InlineData("https://github.com/someone/agent-bridge/releases/download/v0.1.666/releases.win.json")]
    [InlineData("https://github.com/danswett/agent-bridge/releases/download/v0.1.665/releases.win.json")]
    public async Task A_cdn_list_naming_a_download_outside_this_projects_github_releases_is_refused_and_github_is_used(string feed)
    {
        GitHubAnsweredAt(AMinuteAgo());
        var web = new FakeWeb { Cdn = () => Relayed($"[{Listed("0.1.666", feed)},{Listed("0.1.601")}]"), GitHub = () => Listing($"[{Listed("0.1.601")}]") };
        using var discovery = new ReleaseDiscovery(Path.Combine(root, "app"), web, random: () => 0, cdn: true);

        Assert.Equal("0.1.601", await OfferedAsync(discovery));

        Assert.Equal((1, 1), (web.CdnRequests, web.GitHubRequests));
    }

    [Fact]
    public async Task A_cdn_list_older_than_the_version_installed_here_is_refused_and_github_is_used()
    {
        GitHubAnsweredAt(AMinuteAgo());
        var web = new FakeWeb { Cdn = () => Relayed($"[{Listed("0.1.599")}]"), GitHub = () => Listing($"[{Listed("0.1.601")}]") };
        using var discovery = new ReleaseDiscovery(Path.Combine(root, "app"), web, random: () => 0, cdn: true);

        Assert.Equal("0.1.601", await OfferedAsync(discovery));

        Assert.Equal((1, 1), (web.CdnRequests, web.GitHubRequests));
    }

    // A failed read, never "nothing newer": an empty list, one cut short, or one with no feed to install from.
    [Theory]
    [InlineData("[]")]
    [InlineData("""[{"tag_name":"v0.1.602","name":"Agent Bridge 0.1.602","draft":false,"prerelease":true,"assets":[]}]""")]
    [InlineData("""[{"tag_name":"v0.1.602","name":"Agent Bridge 0.1.602","draft":false,"prerelease":true,"assets":[""")]
    public async Task An_empty_cut_short_or_uninstallable_list_from_the_cdn_is_a_failed_read_and_github_is_asked(string list)
    {
        GitHubAnsweredAt(AMinuteAgo());
        var web = new FakeWeb { Cdn = () => Relayed(list), GitHub = () => Listing($"[{Listed("0.1.601")}]") };
        using var discovery = new ReleaseDiscovery(Path.Combine(root, "app"), web, random: () => 0, cdn: true);

        Assert.Equal("0.1.601", await OfferedAsync(discovery));

        Assert.Equal((1, 1), (web.CdnRequests, web.GitHubRequests));
    }

    [Fact]
    public async Task A_cdn_copy_counts_as_old_as_the_cdn_says_and_does_not_end_githubs_backoff()
    {
        var time = new FakeTimeProvider(new DateTimeOffset(2026, 11, 7, 18, 0, 0, TimeSpan.Zero));
        GitHubAnsweredAt(time.GetUtcNow().AddMinutes(-1));
        var web = new FakeWeb { GitHub = () => new HttpResponseMessage(HttpStatusCode.TooManyRequests) { Headers = { RetryAfter = new(TimeSpan.FromMinutes(30)) } } };
        using var discovery = new ReleaseDiscovery(Path.Combine(root, "app"), web, time, random: () => 0, cdn: true);
        Assert.True((await Assert.ThrowsAsync<ReleaseDiscoveryException>(() => OfferedAsync(discovery))).Limited);

        time.Advance(TimeSpan.FromMinutes(5));
        web.Cdn = () => Relayed($"[{Listed("0.1.602")}]", TimeSpan.FromMinutes(3));
        Assert.Equal("0.1.602", await OfferedAsync(discovery));
        Assert.Equal(time.GetUtcNow() - TimeSpan.FromMinutes(3), discovery.FetchedAt);

        // The CDN's copy gone stale and the CDN down: GitHub's refusal still holds, unasked.
        time.Advance(ReleaseDiscovery.Interval);
        web.Cdn = () => new HttpResponseMessage(HttpStatusCode.BadGateway);
        Assert.True((await Assert.ThrowsAsync<ReleaseDiscoveryException>(() => OfferedAsync(discovery))).Limited);
        Assert.Equal((3, 1), (web.CdnRequests, web.GitHubRequests));
    }

    [Fact]
    public async Task With_the_switch_off_the_cdn_is_never_asked()
    {
        var web = new FakeWeb { Cdn = () => Relayed($"[{Listed("0.1.602")}]"), GitHub = () => Listing($"[{Listed("0.1.601")}]") };
        using var discovery = new ReleaseDiscovery(Path.Combine(root, "app"), web, random: () => 0, cdn: false);

        Assert.Equal("0.1.601", await OfferedAsync(discovery));

        Assert.Equal((0, 1), (web.CdnRequests, web.GitHubRequests));
    }

    // Review 6711939053: a copy of unknown age could be any age, so it is not used.
    [Fact]
    public async Task A_cdn_list_that_does_not_say_how_old_it_is_is_not_used_and_github_is_asked()
    {
        GitHubAnsweredAt(AMinuteAgo());
        var web = new FakeWeb { Cdn = () => Listing($"[{Listed("0.1.602")}]"), GitHub = () => Listing($"[{Listed("0.1.601")}]") };
        var said = new List<string>();
        using var discovery = new ReleaseDiscovery(Path.Combine(root, "app"), web, random: () => 0, log: said.Add, cdn: true);

        Assert.Equal("0.1.601", await OfferedAsync(discovery));

        Assert.Equal((1, 1), (web.CdnRequests, web.GitHubRequests));
        Assert.Contains("update check: the CDN's release list was not used, as the CDN didn't say how old its copy is; asking GitHub", said);
    }

    // Review 6711939053: judged by what this machine's channel would be offered, not by the newest
    // tag anywhere: a forged newer release carrying only another channel's index, beside a genuine
    // older Windows one, is a list that would take this machine back.
    [Fact]
    public async Task A_cdn_list_whose_newest_release_carries_only_another_channels_feed_is_refused_below_githubs_last_list()
    {
        var time = new FakeTimeProvider(new DateTimeOffset(2026, 11, 7, 18, 0, 0, TimeSpan.Zero));
        GitHubAnsweredAt(time.GetUtcNow().AddMinutes(-1));
        var web = new FakeWeb { GitHub = () => Listing($"[{Listed("0.1.602")},{Listed("0.1.601")}]") };
        using var discovery = new ReleaseDiscovery(Path.Combine(root, "app"), web, time, random: () => 0, cdn: true);
        Assert.Equal("0.1.602", await OfferedAsync(discovery));

        time.Advance(ReleaseDiscovery.Interval);
        web.Cdn = () => Relayed($"[{Listed("0.1.999", index: "releases.linux.json")},{Listed("0.1.601")}]");
        Assert.Equal("0.1.602", await OfferedAsync(discovery));

        Assert.Equal((2, 2), (web.CdnRequests, web.GitHubRequests));
    }

    // Review 6711939053: only GitHub's own list sets the floor, so a relay's list naming a release
    // GitHub doesn't have (its feed can't be read, so the check fails) can't make later genuine
    // relay lists look old.
    [Fact]
    public async Task A_forged_newer_release_from_the_cdn_does_not_make_its_later_genuine_lists_look_old()
    {
        var time = new FakeTimeProvider(new DateTimeOffset(2026, 11, 7, 18, 0, 0, TimeSpan.Zero));
        GitHubAnsweredAt(time.GetUtcNow().AddMinutes(-1));
        var web = new FakeWeb { Cdn = () => Relayed($"[{Listed("0.1.999")},{Listed("0.1.601")}]") };
        using var discovery = new ReleaseDiscovery(Path.Combine(root, "app"), web, time, random: () => 0, cdn: true);
        await Assert.ThrowsAnyAsync<Exception>(() => OfferedAsync(discovery));

        time.Advance(ReleaseDiscovery.Interval);
        web.Cdn = () => Relayed($"[{Listed("0.1.602")},{Listed("0.1.601")}]");
        Assert.Equal("0.1.602", await OfferedAsync(discovery));

        Assert.Equal((2, 0), (web.CdnRequests, web.GitHubRequests));
    }

    // Review 6712185589: a list kept from the relay is judged again for each caller. One a
    // pre-release caller took (a pre-release above GitHub's floor, beside an older stable release)
    // would take a stable caller below the stable floor GitHub set.
    [Fact]
    public async Task A_cdn_list_kept_for_a_pre_release_check_is_not_served_to_a_stable_check_below_githubs_floor()
    {
        var time = new FakeTimeProvider(new DateTimeOffset(2026, 11, 7, 18, 0, 0, TimeSpan.Zero));
        GitHubAnsweredAt(time.GetUtcNow().AddMinutes(-1));
        var web = new FakeWeb { GitHub = () => Listing($"[{Listed("0.1.602", pre: false)},{Listed("0.1.601", pre: false)}]") };
        using var discovery = new ReleaseDiscovery(Path.Combine(root, "app"), web, time, random: () => 0, cdn: true);
        Assert.Equal("0.1.602", await OfferedAsync(discovery, prereleases: false));

        time.Advance(ReleaseDiscovery.Interval);
        web.Cdn = () => Relayed($"[{Listed("0.1.603")},{Listed("0.1.601", pre: false)}]");
        Assert.Equal("0.1.603", await OfferedAsync(discovery));
        Assert.Equal(ReleaseDiscovery.Sources.Cdn, discovery.Source);

        Assert.Equal("0.1.602", await OfferedAsync(discovery, prereleases: false));
        Assert.Equal((2, 2), (web.CdnRequests, web.GitHubRequests));
    }

    // Review 6712407884: a kept relay copy is judged by its age when it is served, not only when
    // it was fetched, so one taken just under the hour isn't served past it.
    [Fact]
    public async Task A_kept_cdn_copy_is_served_until_it_is_an_hour_old_and_not_after()
    {
        var time = new FakeTimeProvider(new DateTimeOffset(2026, 11, 7, 18, 0, 0, TimeSpan.Zero));
        GitHubAnsweredAt(time.GetUtcNow().AddMinutes(-1));
        var web = new FakeWeb { Cdn = () => Relayed($"[{Listed("0.1.602")}]", TimeSpan.FromMinutes(58)), GitHub = () => Listing($"[{Listed("0.1.601")}]") };
        using var discovery = new ReleaseDiscovery(Path.Combine(root, "app"), web, time, random: () => 0, cdn: true);
        Assert.Equal("0.1.602", await OfferedAsync(discovery));

        time.Advance(TimeSpan.FromMinutes(1));
        Assert.Equal("0.1.602", await OfferedAsync(discovery));
        Assert.Equal((1, 0), (web.CdnRequests, web.GitHubRequests));

        time.Advance(TimeSpan.FromMinutes(2));
        Assert.Equal("0.1.601", await OfferedAsync(discovery));
        Assert.Equal((1, 1), (web.CdnRequests, web.GitHubRequests));
    }

    // The relay says how old its copy is, so a compromised one could serve an old but valid list with
    // Age 0 for ever: GitHub must answer at least every GithubRevalidateEvery, whatever the relay says.
    [Fact]
    public async Task A_stale_but_valid_cdn_list_served_with_age_zero_is_not_used_past_the_deadline_and_github_is_asked()
    {
        var time = new FakeTimeProvider(new DateTimeOffset(2026, 11, 7, 18, 0, 0, TimeSpan.Zero));
        GitHubAnsweredAt(time.GetUtcNow().AddMinutes(-1));
        var web = new FakeWeb { Cdn = () => Relayed($"[{Listed("0.1.602")}]"), GitHub = () => Listing($"[{Listed("0.1.603")},{Listed("0.1.602")}]") };
        var said = new List<string>();
        using var discovery = new ReleaseDiscovery(Path.Combine(root, "app"), web, time, random: () => 0, log: said.Add);
        Assert.Equal("0.1.602", await OfferedAsync(discovery));
        time.Advance(TimeSpan.FromHours(5));
        Assert.Equal("0.1.602", await OfferedAsync(discovery));
        Assert.Equal((2, 0), (web.CdnRequests, web.GitHubRequests));

        time.Advance(TimeSpan.FromHours(1));
        Assert.Equal("0.1.603", await OfferedAsync(discovery));

        Assert.Equal((2, 1), (web.CdnRequests, web.GitHubRequests));
        Assert.Equal(ReleaseDiscovery.Sources.GitHub, discovery.Source);
        Assert.Contains("update check: GitHub is asked first, as it has not answered here in the last 6 hours, and the CDN is the fallback if it refuses; asking GitHub", said);

        // GitHub answering starts the window again: the relay is read once more.
        web.Cdn = () => Relayed($"[{Listed("0.1.603")}]");
        time.Advance(ReleaseDiscovery.Interval);
        Assert.Equal("0.1.603", await OfferedAsync(discovery));
        Assert.Equal((3, 1), (web.CdnRequests, web.GitHubRequests));
    }

    [Fact]
    public async Task A_cdn_answer_never_moves_the_time_github_last_answered()
    {
        var time = new FakeTimeProvider(new DateTimeOffset(2026, 11, 7, 18, 0, 0, TimeSpan.Zero));
        var seeded = time.GetUtcNow().AddHours(-5);
        GitHubAnsweredAt(seeded);
        var web = new FakeWeb { Cdn = () => Relayed($"[{Listed("0.1.602")}]") };
        using var discovery = new ReleaseDiscovery(Path.Combine(root, "app"), web, time, random: () => 0);

        Assert.Equal("0.1.602", await OfferedAsync(discovery));
        time.Advance(ReleaseDiscovery.Interval);
        Assert.Equal("0.1.602", await OfferedAsync(discovery));

        Assert.Equal((2, 0), (web.CdnRequests, web.GitHubRequests));
        using var saved = JsonDocument.Parse(File.ReadAllText(Path.Combine(root, "app", ReleaseDiscovery.FileName)));
        Assert.Equal(seeded, saved.RootElement.GetProperty("gitHubAnsweredAt").GetDateTimeOffset());
    }

    [Theory]
    [InlineData("missing")]
    [InlineData("in the future")]
    [InlineData("unreadable")]
    public async Task A_time_github_last_answered_that_is_missing_unreadable_or_in_the_future_counts_as_expired_and_github_is_asked(string kept)
    {
        switch (kept)
        {
            case "in the future": GitHubAnsweredAt(DateTimeOffset.UtcNow.AddHours(1)); break;
            case "unreadable":
                Directory.CreateDirectory(Path.Combine(root, "app"));
                File.WriteAllText(Path.Combine(root, "app", ReleaseDiscovery.FileName), """{"gitHubAnsweredAt":"soon"}""");
                break;
        }
        var web = new FakeWeb { Cdn = () => Relayed($"[{Listed("0.1.602")}]"), GitHub = () => Listing($"[{Listed("0.1.601")}]") };
        using var discovery = new ReleaseDiscovery(Path.Combine(root, "app"), web, random: () => 0);

        Assert.Equal("0.1.601", await OfferedAsync(discovery));

        Assert.Equal((0, 1), (web.CdnRequests, web.GitHubRequests));
    }

    [Fact]
    public async Task Past_the_deadline_with_github_failing_the_check_fails_as_a_github_failure_does_and_no_cdn_list_is_used()
    {
        var time = new FakeTimeProvider(new DateTimeOffset(2026, 11, 7, 18, 0, 0, TimeSpan.Zero));
        GitHubAnsweredAt(time.GetUtcNow() - ReleaseDiscovery.GithubRevalidateEvery + TimeSpan.FromMinutes(2));
        var web = new FakeWeb { Cdn = () => Relayed($"[{Listed("0.1.602")}]") };
        using var discovery = new ReleaseDiscovery(Path.Combine(root, "app"), web, time, random: () => 0);
        Assert.Equal("0.1.602", await OfferedAsync(discovery));

        // The relay's list is still fresh here, and the relay still answering, but GitHub is due.
        time.Advance(TimeSpan.FromMinutes(3));
        await Assert.ThrowsAsync<ReleaseDiscoveryException>(() => OfferedAsync(discovery));
        Assert.Equal((1, 1), (web.CdnRequests, web.GitHubRequests));

        // GitHub's backoff holds as it does today: not asked again, and still not the relay.
        time.Advance(TimeSpan.FromSeconds(1));
        await Assert.ThrowsAsync<ReleaseDiscoveryException>(() => OfferedAsync(discovery));
        Assert.Equal((1, 1), (web.CdnRequests, web.GitHubRequests));
    }

    // Only GitHub's answer to its list for this repository renews the deadline, not one for any other address.
    [Fact]
    public async Task A_github_answer_for_some_other_address_does_not_renew_the_deadline()
    {
        var web = new FakeWeb { Cdn = () => Relayed($"[{Listed("0.1.602")}]"), GitHub = () => Listing($"[{Listed("0.1.601")}]") };
        using var discovery = new ReleaseDiscovery(Path.Combine(root, "app"), web, random: () => 0);
        await discovery.ReleasesAsync("https://api.github.com/repos/someone/else/releases?per_page=10&page=1", body => body, CancellationToken.None);
        Assert.Equal((0, 1), (web.CdnRequests, web.GitHubRequests));

        Assert.Equal("0.1.601", await OfferedAsync(discovery));

        Assert.Equal((0, 2), (web.CdnRequests, web.GitHubRequests));
    }

    [Fact]
    public async Task A_state_file_that_becomes_unreadable_forgets_when_github_last_answered_and_github_is_asked()
    {
        var time = new FakeTimeProvider(new DateTimeOffset(2026, 11, 7, 18, 0, 0, TimeSpan.Zero));
        GitHubAnsweredAt(time.GetUtcNow().AddMinutes(-1));
        var web = new FakeWeb { Cdn = () => Relayed($"[{Listed("0.1.602")}]"), GitHub = () => Listing($"[{Listed("0.1.601")}]") };
        using var discovery = new ReleaseDiscovery(Path.Combine(root, "app"), web, time, random: () => 0);
        Assert.Equal("0.1.602", await OfferedAsync(discovery));

        File.WriteAllText(Path.Combine(root, "app", ReleaseDiscovery.FileName), "not json");
        time.Advance(ReleaseDiscovery.Interval);

        Assert.Equal("0.1.601", await OfferedAsync(discovery));
        Assert.Equal((1, 1), (web.CdnRequests, web.GitHubRequests));
    }
}
