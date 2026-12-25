using System.Globalization;
using System.Net;
using System.Security.Authentication;
using System.Text.Json;
using System.Text.Json.Serialization;
using AgentBridge.Protocol;

namespace AgentBridge.Host.Core.Updates;

// How the app and the host find the newest release on GitHub (#530). Velopack's GithubSource asks
// api.github.com for the release list at every check, unauthenticated: 60 requests an hour for
// the whole IP address, shared with everything else behind it (a Cloud PC's or an office's NAT).
// Every profile's app checks on start and every half hour, every profile's host for its Home
// Assistant buttons too, and Settings' Check on every click, so the budget ran out and "Check for
// updates" answered "rate limit exceeded" over and over, signed in or not: the app's GitHub
// sign-in is the relay's, never a token for the API, and the updater borrows no credential.
//
// So every check on this machine comes here, and here goes to GitHub at most once per Interval,
// whichever process or profile asks: the answer, its ETag and when GitHub may be asked again live
// in one file beside the app's (release-discovery.json in %LOCALAPPDATA%\AgentBridge\app), and a
// lock file beside it makes the processes take turns, so overlapping checks wait for one request
// rather than each making their own. After the interval the request is conditional: an unchanged
// list is a 304, answered from the file. A refusal (403 or 429) is not asked again until GitHub
// says (Retry-After, or X-RateLimit-Reset once X-RateLimit-Remaining is 0), and any other failure
// is backed off, doubling up to an hour; jitter spreads the machines behind one address so they
// don't all ask the moment a limit resets. Until then a check fails at once with words saying when
// the next try is, never with "up to date": nothing newer than the last answer is known. Only the
// list counts against the limit; each release's releases.<channel>.json comes from its browser
// download URL, which does not.
//
// The CDN (#927): with ReadCdnFirst on, the list is asked of a relay at releases.slipgates.com
// first, which caches GitHub's answer for every machine, and of GitHub only when the relay can't
// give a list this trusts. The relay is untrusted transport: its list is used only if every asset
// it names downloads from this repository's own GitHub releases (DownloadPrefix), in the release
// that names it, it has a feed for this machine's channel, and that channel's newest release in it
// is no older than the newest GitHub last listed for the channel here, nor than what is installed;
// anything else is GitHub's to answer, as before. Feeds and packages still
// come from GitHub's download URLs and are still checked against their checksums. A list from the
// relay is as old as the relay's copy (its Age header, which it must send), never "GitHub answered
// now": FetchedAt says so, and GitHub's own backoff stays in force until GitHub itself answers.
//
// The relay controls Age, so GitHub revalidation is due every GithubRevalidateEvery regardless.
// On rate-limit refusals, validated relay lists are allowed for GithubRelayAtMost from GitHubAnsweredAt,
// or one persisted bootstrap if missing. Relay replies never renew it; invalid anchors require GitHub success.
public sealed partial class ReleaseDiscovery : IDisposable
{
    // The switch, on now the relay is live (SRE's Worker, #927): flipped by a release, never by a setting.
    public const bool ReadCdnFirst = true;
    public const string Repository = "https://github.com/danswett/agent-bridge";
    // Pinned here, not configurable: feed.txt is the only override, and a test's alone.
    public const string GitHubList = "https://api.github.com/repos/danswett/agent-bridge/releases?per_page=10&page=1";
    public const string CdnList = "https://releases.slipgates.com/repos/danswett/agent-bridge/releases?per_page=10&page=1";
    public const string DownloadPrefix = "https://github.com/danswett/agent-bridge/releases/download/";
    const string AssetApiPrefix = "https://api.github.com/repos/danswett/agent-bridge/releases/assets/";
    // A relay copy older than this is not used: GitHub is asked, or its backoff says when it will be.
    public static readonly TimeSpan CdnOldest = TimeSpan.FromHours(1);
    // A person's press reads the CDN fresh (owner, Nov 22): a copy older than this is not used for it.
    public static readonly TimeSpan PressCdnOldest = TimeSpan.FromMinutes(5);
    // A relay copy older than this can still OFFER a newer release (an offer meets the halt and digest checks as any does) but can never say there
    // is nothing newer: it may predate a publish (a 27-minute-old copy said "up to date" while the next release existed). That is "unknown": the check
    // fails with words and tries again, as for any refused answer. The length of the check interval: a copy kept for it is never older than twice this.
    public static readonly TimeSpan CdnFreshFor = TimeSpan.FromMinutes(10);
    // GitHub is asked at least this often, whatever the relay says.
    public static readonly TimeSpan GithubRevalidateEvery = TimeSpan.FromHours(6);
    public static readonly TimeSpan GithubRelayAtMost = TimeSpan.FromHours(24);
    // The relay's verified policy extends the grace only until this long after GitHub last answered here (owner decision, Chief, Nov 23):
    // a newer halt a relay hides is hidden at most this long.
    public static readonly TimeSpan GithubRelayExtendedAtMost = TimeSpan.FromHours(72);
    static readonly TimeSpan CdnWait = TimeSpan.FromSeconds(10);
    // GitHub's page of ten releases is tens of KiB.
    const int CdnLargest = 4 * 1024 * 1024;
    public const string FileName = "release-discovery.json";
    public static readonly TimeSpan Interval = TimeSpan.FromMinutes(10);
    public static readonly TimeSpan IntervalJitter = TimeSpan.FromMinutes(2);
    // GitHub asks for at least a minute after a secondary limit that names no time.
    public static readonly TimeSpan FirstBackoff = TimeSpan.FromMinutes(1);
    public static readonly TimeSpan LongestBackoff = TimeSpan.FromHours(1);
    // A primary limit resets within the hour; a header naming later than that is not believed,
    // so one bad answer cannot stop updates for good.
    public static readonly TimeSpan LongestWait = TimeSpan.FromHours(1);
    public static readonly TimeSpan BackoffJitter = TimeSpan.FromSeconds(60);
    static readonly TimeSpan LockWait = TimeSpan.FromSeconds(45);
    static readonly HttpClient Shared = Client(new SocketsHttpHandler());
    // The relay's answer is its own or nothing: a redirect elsewhere is not followed.
    static readonly HttpClient SharedCdn = Client(new SocketsHttpHandler { AllowAutoRedirect = false });

    readonly string folder;
    readonly HttpClient http;
    readonly HttpClient cdnHttp;
    readonly bool ownsClient;
    readonly bool cdn;
    readonly Action<string>? log;
    readonly TimeProvider time;
    readonly Func<double> random;
    readonly SemaphoreSlim turn = new(1, 1);
    // The state as last read or written, for when the folder cannot be: this process's checks
    // stay bounded even then.
    State memory = new();
    // Whether memory holds a write the file didn't take, and which file it was laid over (its
    // Saved stamp when read): kept over that file, but not over one another process has written
    // since. Compared by identity, not by time, as a clock put back makes every new stamp older.
    bool unsaved;
    DateTimeOffset? underneath;

    // How the lock file is opened; a test stands in for a disk that fails.
    internal Func<string, FileStream> OpenLock { get; set; } =
        path => new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
    internal Func<string, string> ReadState { get; set; } = File.ReadAllText;
    internal Action<string, string> ReplaceState { get; set; } = (path, text) =>
    {
        File.WriteAllText(path + ".tmp", text);
        File.Move(path + ".tmp", path, overwrite: true);
    };

    // folder: the app's data folder, which the app and every profile's host share. log: where
    // which source answered is said (the app's or the host's log). cdn: ReadCdnFirst, which only
    // a test sets otherwise.
    public ReleaseDiscovery(string folder, HttpMessageHandler? handler = null, TimeProvider? time = null, Func<double>? random = null,
        Action<string>? log = null, bool cdn = ReadCdnFirst)
    {
        this.folder = folder;
        (http, cdnHttp, ownsClient) = handler is null ? (Shared, SharedCdn, false) : (Client(handler), Client(handler), true);
        this.time = time ?? TimeProvider.System;
        this.random = random ?? Random.Shared.NextDouble;
        this.log = log;
        this.cdn = cdn;
    }

    static HttpClient Client(HttpMessageHandler handler)
    {
        // The handler is the caller's: a test's fake GitHub serves several of these at once.
        var c = new HttpClient(handler, disposeHandler: false) { Timeout = TimeSpan.FromSeconds(30) };
        c.DefaultRequestHeaders.UserAgent.ParseAdd("AgentBridge-updater");
        return c;
    }

    // The API's release list for a repository's web address, as Velopack's GithubSource asks for it.
    public static string ReleasesUrl(string repository)
    {
        var path = new Uri(repository.TrimEnd('/')).AbsolutePath;
        return $"https://api.github.com/repos{path}/releases?per_page=10&page=1";
    }

    string StatePath => Path.Combine(folder, FileName);
    string LockPath => Path.Combine(folder, "release-discovery.lock");

    // When GitHub last answered, as of the last list this process was given: a list from the
    // shared file may be older than the check that read it.
    public DateTimeOffset? FetchedAt => memory.FetchedAt;
    // Which answered the list given last: Sources.Cdn or Sources.GitHub (null before any).
    public string? Source => memory.Source;
    public int? GitHubRemaining => memory.GitHubQuota?.Remaining;
    public DateTimeOffset? GitHubQuotaAt => memory.GitHubQuota?.At;

    // The release list's JSON: GitHub's, or the last one it gave while that is fresh. When there
    // is neither, throws a ReleaseDiscoveryException (or, cancelled, OperationCanceledException),
    // never anything else.
    public Task<string> ReleasesAsync(string url, CancellationToken cancellationToken) =>
        ReleasesAsync(url, body => body, cancellationToken);

    // The release list as read: a list that read throws JsonException for (a field of the wrong
    // type, `[{"prerelease":{}}]`) is an answer that couldn't be read, so it is neither kept nor
    // served from the file, and is backed off like any other failure, never a raw JsonException.
    // installed: the version installed here, channel: this machine's Velopack channel (`win`,
    // `win-arm64`) and prereleases: whether they are offered, which a relay's list is judged by;
    // without a channel the relay isn't asked.
    public async Task<T> ReleasesAsync<T>(string url, Func<string, T> read, CancellationToken cancellationToken, string? installed = null, string? channel = null, bool prereleases = true, bool pressed = false)
    {
        await turn.WaitAsync(cancellationToken);
        try
        {
            using var held = await LockAsync(cancellationToken);
            // Read under the lock: another process may have just asked.
            var readState = Read();
            var state = Sane(readState, time.GetUtcNow());
            if (state != readState) { Write(state); }
            var now = time.GetUtcNow();
            T releases = default!;
            var cached = state.Url == url && state.Body is not null && Readable(state.Body, read, out releases);
            var kept = releases;
            // A backoff first: a clock put back can make an older answer's FreshUntil future again,
            // and serving it then would say a check succeeded that GitHub has just refused. A list
            // the relay gave since GitHub refused is not GitHub's answer, and that refusal doesn't
            // touch it.
            var holding = state.NotBefore is { } wait && now < wait;
            // The floor is only ever GitHub's: a relay's list, however it checked out, never
            // raises it, so a forged high version can't make later genuine lists look old.
            var floor = channel is not null && state.Url == url && state.Floors?.TryGetValue(Floor(channel, prereleases), out var f) == true ? f : null;
            var askCdn = cdn && url == GitHubList && channel is not null;
            var relayRefresh = url == GitHubList && refreshRelay;
            if (relayRefresh) { refreshRelay = false; }
            // Only GitHub's own answer moves this, so a relay can't renew its own list's welcome.
            var revalidate = GitHubRevalidationDue(state, now);
            var press = pressed && !holding;
            // A person's press reads the CDN first, fresh, past any copy kept here (owner, Nov 22): its
            // answer is used when it validates as a background one does and is at most PressCdnOldest old.
            // Not while GitHub's revalidation is due (it answers that first, as before) and under the same
            // grace as the background check while GitHub is limited. Otherwise GitHub, as before.
            if ((pressed || relayRefresh) && askCdn && RelayAllowed(state, now, holding))
            {
                var (fresh, freshAge, freshRefused) = await AskCdnAsync(floor, installed, channel!, prereleases, cancellationToken, pressed ? PressCdnOldest : CdnOldest);
                now = time.GetUtcNow();
                holding = state.NotBefore is { } retry && now < retry;
                press = pressed && !holding;
                revalidate = GitHubRevalidationDue(state, now);
                if (!RelayAllowed(state, now, holding)) { fresh = null; freshRefused = "GitHub revalidation or the relay grace deadline was reached"; }
                if (fresh is not null && freshAge is { } freshBy && Readable(fresh, read, out var freshList))
                {
                    state = state with { Url = url, Body = fresh, ETag = null, FetchedAt = now - freshBy, FreshUntil = now + Interval + IntervalJitter * random(), Source = Sources.Cdn };
                    Write(state);
                    log?.Invoke($"update check: the release list came from the CDN for a {(pressed ? "pressed" : "probe-triggered")} check, from its copy of {Span(freshBy)} ago");
                    return freshList;
                }
                log?.Invoke($"update check: the CDN's fresh list was not used, as {freshRefused ?? "it could not be read"}; {(holding ? "GitHub is not asked again yet" : "using the normal shared-cache schedule")}");
                if (holding) { throw Held(state); }
                if (relayRefresh && !pressed) { askCdn = false; }
            }
            if (cached && now < state.FreshUntil && (!holding || state.Source == Sources.Cdn))
            {
                // A relay's list kept here is judged for every caller as a fresh one would be: it
                // passed for the caller that fetched it, whose channel or pre-release choice may
                // not be this one's (a list with a pre-release above GitHub's floor and an older
                // stable release would take a stable caller back; review 6712185589).
                var problem = state.Source != Sources.Cdn ? null : KeptCdnProblem(state, now, holding, channel, prereleases, floor, installed);
                if (problem is null) { if (!pressed) { return releases; } }
                else
                {
                    log?.Invoke($"update check: the CDN's release list kept here was not used for this check, as {problem}; {(holding ? "GitHub is not asked again yet" : "asking GitHub")}");
                    // Keep the GitHub fallback unless its persisted hold requires trying
                    // a fresh CDN answer under the normal source/grace checks below.
                    askCdn = askCdn && holding;
                }
            }
            Answer? rechecked = null;
            if (cdn && url == GitHubList && channel is not null && (revalidate || press))
            {
                // GitHub first; the CDN is the fallback if it refuses (it is asked below once GitHub has).
                log?.Invoke(revalidate
                    ? $"update check: GitHub is asked first, as it has not answered here in the last {Span(GithubRevalidateEvery)}, and the CDN is the fallback if it refuses; {(holding ? "GitHub is not asked again yet" : "asking GitHub")}"
                    : "update check: GitHub is asked first, as a person asked for this check, and the CDN is the fallback if it refuses; asking GitHub");
                if (!holding)
                {
                    rechecked = await AskAsync(url, cached && state.Source != Sources.Cdn ? state.ETag : null, cancellationToken);
                    now = time.GetUtcNow();
                    state = ObservedQuota(state, rechecked);
                    if (rechecked.Status is HttpStatusCode.Forbidden or HttpStatusCode.TooManyRequests)
                    {
                        state = BackedOff(state, rechecked, now, url);
                        Write(state);
                        holding = true;
                    }
                }
                if (holding && state.Problem == Problems.Limited && state.GitHubAnsweredAt is null && state.RelayBootstrapAt is null && (state.Url is null || state.Url == url))
                {
                    state = state with { RelayBootstrapAt = now };
                    Write(state);
                }
                askCdn = holding && state.Problem == Problems.Limited && RelayWindow(state, now);
            }
            if (askCdn)
            {
                var (body, age, refused) = await AskCdnAsync(floor, installed, channel!, prereleases, cancellationToken, pressed ? PressCdnOldest : CdnOldest);
                now = time.GetUtcNow();
                // The deadline may have passed while the relay was answering.
                if (!RelayAllowed(state, now, holding))
                {
                    body = null;
                    refused = $"GitHub has not answered here in the last {Span(GithubRevalidateEvery)}";
                }
                if (body is not null && age is { } a && Readable(body, read, out var relayed))
                {
                    // GitHub's backoff, its failures and its problem stay as they were: only
                    // GitHub answering ends them (Platform on #927, 6711518771).
                    state = state with
                    {
                        Url = url,
                        Body = body,
                        ETag = null,
                        FetchedAt = now - a,
                        FreshUntil = now + Interval + IntervalJitter * random(),
                        Source = Sources.Cdn,
                    };
                    Write(state);
                    log?.Invoke($"update check: the release list came from the CDN, from its copy of {Span(a)} ago");
                    if (holding && state.Problem == Problems.Limited && RelayAnchor(state) is { } start) { log?.Invoke($"update check: using the relay under a grace window ending {(start + GithubRelayAtMost):O}"); }
                    return relayed;
                }
                log?.Invoke($"update check: the CDN's release list was not used, as {refused ?? "it could not be read"}; {(holding ? "GitHub is not asked again yet" : "asking GitHub")}");
            }
            if (holding) { throw Held(state); }
            var answer = rechecked ?? await AskAsync(url, cached && state.Source != Sources.Cdn ? state.ETag : null, cancellationToken);
            now = time.GetUtcNow();
            state = ObservedQuota(state, answer);
            var unchanged = answer.Status == HttpStatusCode.NotModified && cached;
            if (unchanged || answer.Status == HttpStatusCode.OK && answer.Body is not null && Readable(answer.Body, read, out releases))
            {
                var body = unchanged ? state.Body : answer.Body;
                state = state with
                {
                    Url = url,
                    Body = body,
                    ETag = answer.ETag ?? (unchanged ? state.ETag : null),
                    FetchedAt = now,
                    FreshUntil = now + Interval + IntervalJitter * random(),
                    NotBefore = null,
                    Failures = 0,
                    Problem = null,
                    Source = Sources.GitHub,
                    GitHubAnsweredAt = url == GitHubList ? now : state.GitHubAnsweredAt,
                    RelayBootstrapAt = url == GitHubList ? null : state.RelayBootstrapAt,
                    RelayExpired = url == GitHubList ? false : state.RelayExpired,
                    Floors = ChannelNewest(body),
                };
                Write(state);
                if (cdn) { log?.Invoke("update check: the release list came from GitHub"); }
                return releases;
            }
            if (press && answer.Problem != Problems.Limited && cached && now < state.FreshUntil
                && (state.Source != Sources.Cdn || KeptCdnProblem(state, now, holding, channel, prereleases, floor, installed) is null))
            {
                Write(state);
                log?.Invoke("update check: GitHub did not answer the pressed check with a readable list; using the fresh release list kept here without starting a backoff");
                return kept;
            }
            state = BackedOff(state, answer, now, url);
            Write(state);
            throw Held(state, answer.Error);
        }
        finally { turn.Release(); }
    }

    string? KeptCdnProblem(State state, DateTimeOffset now, bool holding, string? channel, bool prereleases, string? floor, string? installed)
    {
        return channel is null ? "this check's channel isn't known"
            : !RelayAllowed(state, now, holding) ? $"GitHub has not answered here in the last {Span(GithubRevalidateEvery)}"
            : state.FetchedAt is not { } copied || now - copied > CdnOldest ? $"its copy is more than {Span(CdnOldest)} old now"
            : CdnProblem(state.Body!, channel, prereleases, floor, installed, now - copied);
    }

    static bool GitHubRevalidationDue(State state, DateTimeOffset now) =>
        state.RelayExpired || state.GitHubAnsweredAt is not { } answered || answered > now || now - answered >= GithubRevalidateEvery;

    bool RelayAllowed(State state, DateTimeOffset now, bool holding, bool persist = true) =>
        !state.RelayExpired && (!GitHubRevalidationDue(state, now) || holding && state.Problem == Problems.Limited && RelayWindow(state, now, persist));

    bool RelayWindow(State state, DateTimeOffset now, bool persist = true)
    {
        var sane = Sane(state, now);
        if (persist && sane != state) { Write(sane); }
        return !unsaved && !sane.RelayExpired && RelayAnchor(sane) is { } start && start <= now && RelayGraceEnd(sane) is { } end && now < end;
    }

    // What the relay grace counts from: the later of when GitHub last answered here (or the rate-limit bootstrap) and when the relay last
    // served a verified halt policy.
    static DateTimeOffset? RelayAnchor(State state)
    {
        var github = state.GitHubAnsweredAt ?? state.RelayBootstrapAt;
        return github is { } g && state.RelayVerifiedAt is { } v ? (g > v ? g : v) : github ?? state.RelayVerifiedAt;
    }

    // The end of the relay grace: 24 hours after the anchor, but never later than 72 hours after GitHub last answered here, so the relay's own
    // verified lists cannot keep it open for ever.
    static DateTimeOffset? RelayGraceEnd(State state)
    {
        if (RelayAnchor(state) is not { } anchor) { return null; }
        var end = anchor + GithubRelayAtMost;
        return (state.GitHubAnsweredAt ?? state.RelayBootstrapAt) is { } github && github + GithubRelayExtendedAtMost < end ? github + GithubRelayExtendedAtMost : end;
    }

    State BackedOff(State state, Answer answer, DateTimeOffset now, string url)
    {
        var failures = state.Failures + 1;
        var backoff = TimeSpan.FromTicks(Math.Min(LongestBackoff.Ticks, FirstBackoff.Ticks << Math.Min(failures - 1, 16)));
        var after = answer.Wait is { } asked ? Clamp(asked) : backoff;
        return Sane(state with
        {
            NotBefore = now + after + BackoffJitter * random(), Failures = failures, Problem = answer.Problem ?? Problems.Unexpected,
            RelayBootstrapAt = url == GitHubList && answer.Problem == Problems.Limited && state.GitHubAnsweredAt is null
                ? state.RelayBootstrapAt ?? now : state.RelayBootstrapAt,
        }, now);
    }

    static TimeSpan Clamp(TimeSpan wait) => wait < FirstBackoff ? FirstBackoff : wait > LongestWait ? LongestWait : wait;

    static bool Readable<T>(string body, Func<string, T> read, out T releases)
    {
        try { releases = read(body); return true; }
        catch (JsonException) { releases = default!; return false; }
    }

    // Times further off than anything here sets were written under a clock since put back (a VM
    // restored from a snapshot): believed, they would hold every check for the whole difference.
    static State Sane(State state, DateTimeOffset now) => state with
    {
        FreshUntil = state.FreshUntil > now + Interval + IntervalJitter ? now : state.FreshUntil,
        NotBefore = state.NotBefore > now + LongestWait + BackoffJitter ? now : state.NotBefore,
        RelayBootstrapAt = state.RelayBootstrapAt > now || state.GitHubAnsweredAt > now ? DateTimeOffset.MinValue : state.RelayBootstrapAt,
        GitHubAnsweredAt = state.GitHubAnsweredAt > now ? null : state.GitHubAnsweredAt,
        RelayVerifiedAt = state.RelayVerifiedAt > now ? null : state.RelayVerifiedAt,
        RelayExpired = state.RelayExpired || RelayGraceEnd(state with { RelayVerifiedAt = state.RelayVerifiedAt > now ? null : state.RelayVerifiedAt }) is { } end && now >= end,
    };

    internal sealed record Quota(int Remaining, DateTimeOffset At);
    sealed record Answer(HttpStatusCode Status, string? Body = null, string? ETag = null, TimeSpan? Wait = null, string? Problem = null, Quota? Quota = null, Exception? Error = null);
    static State ObservedQuota(State state, Answer answer) => answer.Quota is { } quota ? state with { GitHubQuota = quota } : state;

    // The relay's list and how old its copy is, or why it is not used: words for the log, never
    // an exception's text or the relay's body. A copy of unknown age is not used: it could be any
    // age, and counted fresh it would end holds only a new answer may end (#934, review 6711939053).
    async Task<(string? Body, TimeSpan? Age, string? Refused)> AskCdnAsync(string? floor, string? installed, string channel, bool prereleases, CancellationToken cancellationToken, TimeSpan? oldest = null)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, CdnList);
        request.Headers.Accept.ParseAdd("application/vnd.github+json");
        using var bounded = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        bounded.CancelAfter(CdnWait);
        try
        {
            using var response = await cdnHttp.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, bounded.Token);
            if (response.StatusCode != HttpStatusCode.OK) { return (null, null, $"the CDN answered {(int)response.StatusCode}"); }
            // Whatever the handler did, the answer must be the relay's own for exactly this
            // page: a redirect followed elsewhere is not it.
            if (response.RequestMessage?.RequestUri?.AbsoluteUri is { } answered && answered != CdnList) { return (null, null, "the CDN sent the check elsewhere"); }
            if (response.Headers.Age is not { } age) { return (null, null, "the CDN didn't say how old its copy is"); }
            if (age > (oldest ?? CdnOldest)) { return (null, age, $"its copy was {Span(age)} old"); }
            var received = time.GetTimestamp();
            // Read as UTF-8 whatever charset it claims (GitHub's list is JSON), and only so much:
            // a reply this can't decode or that never ends is the relay's failure, not the check's.
            if (response.Content.Headers.ContentLength > CdnLargest) { return (null, age, "its list was too large"); }
            await using var stream = await response.Content.ReadAsStreamAsync(bounded.Token);
            using var bytes = new MemoryStream();
            var buffer = new byte[81920];
            int read;
            while ((read = await stream.ReadAsync(buffer, bounded.Token)) > 0)
            {
                if (bytes.Length + read > CdnLargest) { return (null, age, "its list was too large"); }
                bytes.Write(buffer, 0, read);
            }
            var body = System.Text.Encoding.UTF8.GetString(bytes.GetBuffer(), 0, (int)bytes.Length);
            age += time.GetElapsedTime(received);
            if (age > (oldest ?? CdnOldest)) { return (null, age, $"its copy was {Span(age)} old"); }
            return CdnProblem(body, channel, prereleases, floor, installed, age) is { } problem ? (null, age, problem) : (body, age, null);
        }
        catch (Exception e) when (e is HttpRequestException or IOException or InvalidOperationException || e is OperationCanceledException && !cancellationToken.IsCancellationRequested)
        {
            return (null, null, "the CDN could not be reached");
        }
    }

    // Why a list from the relay is not used, or null. It must be a list GitHub could have given
    // (IsList), every release in it published (not a draft) and every asset downloading from this
    // repository's own releases, in the release that names it: a checksum only proves a package
    // matches the feed that names it, so a list naming another host's feed could name a hostile
    // package (SRE, #927). Empty, cut short, or with nothing for this machine's channel is a failed
    // read, never "nothing newer". And it may not go backwards: the newest release Velopack can
    // offer this channel from it (Selected) may not be older than what GitHub's last list here
    // offered it (floor), nor than what is installed. Judged by that, not by the newest tag
    // anywhere in the list: a forged newer release carrying only another channel's feed would
    // otherwise pass while Velopack took an older one (review 6711939053).
    internal static string? CdnProblem(string body, string channel, bool prereleases, string? floor, string? installed, TimeSpan? age = null)
    {
        if (!IsList(body)) { return "its list could not be read"; }
        using var doc = JsonDocument.Parse(body);
        foreach (var release in doc.RootElement.EnumerateArray())
        {
            if (release.TryGetProperty("draft", out var draft) && draft.ValueKind != JsonValueKind.False) { return "its list named an unpublished release"; }
            if (!release.TryGetProperty("tag_name", out var tagValue) || tagValue.GetString() is not { } tag || TagVersion(tag) is null)
            {
                return "its list named a release without a version";
            }
            if (!release.TryGetProperty("assets", out var assets) || assets.ValueKind != JsonValueKind.Array) { continue; }
            foreach (var asset in assets.EnumerateArray())
            {
                var name = asset.TryGetProperty("name", out var n) ? n.GetString() : null;
                var download = asset.TryGetProperty("browser_download_url", out var d) ? d.GetString() : null;
                var api = asset.TryGetProperty("url", out var u) ? u.GetString() : null;
                if (name is null || download != DownloadPrefix + tag + "/" + name || !Canonical(download, DownloadPrefix + tag + "/")
                    || api is not null && !Canonical(api, AssetApiPrefix))
                {
                    return "its list named a download outside this project's GitHub releases";
                }
            }
        }
        if (Selected(doc.RootElement, channel, prereleases) is not { } selected) { return "its list had nothing to install on this machine"; }
        if (floor is not null && Version.TryParse(floor, out var before) && selected < before) { return "its list was older than GitHub's last list here"; }
        if (installed is not null && Version.TryParse(installed, out var current) && selected < current) { return "its list was older than the version installed here"; }
        // Older than CdnFreshFor, the copy is only an offer: it names a release newer than what is installed, or it says nothing about whether one exists.
        if (age is { } old && old > CdnFreshFor && !(installed is not null && Version.TryParse(installed, out var running) && selected > running))
        {
            return $"its copy was {Span(old)} old and names nothing newer than what is installed, so it could predate a publish";
        }
        return null;
    }

    // The newest release Velopack's GithubSource can offer this channel from a list: it reads the
    // releases.<channel>.json of every release that carries one (pre-releases only when they are
    // on, as DiscoveredGithubSource filters them) and offers the newest version among them, and a
    // feed it can't download fails the whole check. So a release without this channel's index
    // never counts, and one naming an index GitHub doesn't have fails rather than steers.
    static Version? Selected(JsonElement list, string channel, bool prereleases)
    {
        var index = $"releases.{channel}.json";
        Version? newest = null;
        foreach (var release in list.EnumerateArray())
        {
            if (release.ValueKind != JsonValueKind.Object
                || !release.TryGetProperty("tag_name", out var t) || t.ValueKind != JsonValueKind.String || TagVersion(t.GetString()!) is not { } version
                || !prereleases && release.TryGetProperty("prerelease", out var pre) && pre.ValueKind == JsonValueKind.True
                || !release.TryGetProperty("assets", out var assets) || assets.ValueKind != JsonValueKind.Array
                || !assets.EnumerateArray().Any(a => a.ValueKind == JsonValueKind.Object && a.TryGetProperty("name", out var n) && n.ValueKind == JsonValueKind.String && n.GetString() == index))
            {
                continue;
            }
            if (newest is null || version > newest) { newest = version; }
        }
        return newest;
    }

    // The pre-release a check with pre-releases off passed over (#8409): the newest this channel
    // would be offered with them on, when that is not what it is offered without them and is newer
    // than what is installed. Null when nothing was skipped or the list can't be read.
    public static string? SkippedPrerelease(string body, string channel, string? installed)
    {
        try
        {
            using var doc = JsonDocument.Parse(body);
            if (doc.RootElement.ValueKind != JsonValueKind.Array) { return null; }
            var all = Selected(doc.RootElement, channel, true);
            return all is not null && all != Selected(doc.RootElement, channel, false)
                && (installed is null || !Version.TryParse(installed, out var have) || all > have)
                ? all.ToString() : null;
        }
        catch (JsonException) { return null; }
    }

    // What GitHub's own list gives each channel, with and without pre-releases: the floor a
    // relay's list for that channel may not fall below.
    static Dictionary<string, string>? ChannelNewest(string? body)
    {
        if (body is null) { return null; }
        try
        {
            using var doc = JsonDocument.Parse(body);
            if (doc.RootElement.ValueKind != JsonValueKind.Array) { return null; }
            var floors = new Dictionary<string, string>(StringComparer.Ordinal);
            var channels = doc.RootElement.EnumerateArray()
                .Where(r => r.ValueKind == JsonValueKind.Object && r.TryGetProperty("assets", out var a) && a.ValueKind == JsonValueKind.Array)
                .SelectMany(r => r.GetProperty("assets").EnumerateArray())
                .Select(a => a.ValueKind == JsonValueKind.Object && a.TryGetProperty("name", out var n) && n.ValueKind == JsonValueKind.String ? n.GetString()! : "")
                .Where(n => n.StartsWith("releases.", StringComparison.Ordinal) && n.EndsWith(".json", StringComparison.Ordinal) && n.Length > "releases..json".Length)
                .Select(n => n["releases.".Length..^".json".Length])
                .Distinct(StringComparer.Ordinal)
                .ToList();
            foreach (var channel in channels)
            {
                foreach (var prereleases in new[] { true, false })
                {
                    if (Selected(doc.RootElement, channel, prereleases) is { } v) { floors[Floor(channel, prereleases)] = v.ToString(); }
                }
            }
            return floors;
        }
        catch (JsonException) { return null; }
    }

    static string Floor(string channel, bool prereleases) => $"{channel}|{(prereleases ? "pre" : "stable")}";

    // Exactly the prefix and one more plain path segment: no query, fragment, escape, credentials
    // or dot segments that could lead the download anywhere else.
    static bool Canonical(string url, string prefix)
    {
        if (!url.StartsWith(prefix, StringComparison.Ordinal)) { return false; }
        var rest = url[prefix.Length..];
        return rest.Length > 0 && rest is not "." and not ".."
            && rest.All(c => char.IsAsciiLetterOrDigit(c) || c is '.' or '-' or '_')
            && Uri.TryCreate(url, UriKind.Absolute, out var uri) && uri.AbsoluteUri == url;
    }

    static Version? TagVersion(string tag) =>
        tag.Length > 1 && tag[0] == 'v' && tag.Skip(1).All(c => char.IsAsciiDigit(c) || c == '.')
        && Version.TryParse(tag[1..], out var version) ? version : null;

    static string Span(TimeSpan span) =>
        span < TimeSpan.FromMinutes(1) ? "under a minute"
        : span < TimeSpan.FromHours(2) ? $"{(int)span.TotalMinutes} minute{((int)span.TotalMinutes == 1 ? "" : "s")}"
        : $"{(int)span.TotalHours} hours";

    async Task<Answer> AskAsync(string url, string? etag, CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        request.Headers.Accept.ParseAdd("application/vnd.github+json");
        request.Headers.TryAddWithoutValidation("X-GitHub-Api-Version", "2022-11-28");
        if (etag is not null) { request.Headers.TryAddWithoutValidation("If-None-Match", etag); }
        Quota? quota = null;
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(http.Timeout);
            using var response = await http.SendAsync(request, url == HaltPolicyList
                ? HttpCompletionOption.ResponseHeadersRead : HttpCompletionOption.ResponseContentRead, timeout.Token);
            if (url is GitHubList or HaltPolicyList && int.TryParse(Header(response, "X-RateLimit-Remaining"), NumberStyles.None, CultureInfo.InvariantCulture, out var remaining))
            {
                quota = new(remaining, time.GetUtcNow());
            }
            var status = response.StatusCode;
            var tag = response.Headers.ETag?.ToString();
            if (status == HttpStatusCode.NotModified) { return new Answer(status, ETag: tag, Quota: quota); }
            if (status == HttpStatusCode.OK)
            {
                if (url == HaltPolicyList) { await response.Content.LoadIntoBufferAsync(PolicyLargest, timeout.Token); }
                var body = await response.Content.ReadAsStringAsync(timeout.Token);
                // Only a list is kept: anything else would be served as the answer for an interval.
                return IsList(body) ? new Answer(status, body, tag, Quota: quota) : new Answer(status, Problem: Problems.Unexpected, Quota: quota);
            }
            // The body is never kept or shown: GitHub's names the address it limited. For a
            // public repository's releases, unauthenticated, a 403 is a limit, primary or secondary.
            var problem = status is HttpStatusCode.Forbidden or HttpStatusCode.TooManyRequests ? Problems.Limited
                : (int)status >= 500 ? Problems.Unreachable : Problems.Refused;
            return new Answer(status, Wait: Wait(response), Problem: problem, Quota: quota);
        }
        catch (Exception e) when (e is HttpRequestException or IOException || e is OperationCanceledException && !cancellationToken.IsCancellationRequested)
        {
            var tls = false;
            for (Exception? cause = e; cause is not null; cause = cause.InnerException)
            {
                if (cause is AuthenticationException or HttpRequestException { HttpRequestError: HttpRequestError.SecureConnectionError }) { tls = true; break; }
            }
            return new Answer(0, Problem: tls ? Problems.Tls : Problems.Unreachable, Quota: quota, Error: tls ? e : null);
        }
    }

    // A list of releases, each an object whose fields the adapters read (Velopack's GithubRelease)
    // have their types: `[null]` would read as no releases, so "up to date", and `[1]` or
    // `[{"prerelease":{}}]` would be kept as a success that then failed every check for the
    // interval, so each is an answer that couldn't be read. A field left out is the default.
    static bool IsList(string body)
    {
        try
        {
            using var doc = JsonDocument.Parse(body);
            return doc.RootElement.ValueKind == JsonValueKind.Array
                && doc.RootElement.EnumerateArray().All(IsRelease);
        }
        catch (JsonException) { return false; }
    }

    static bool IsRelease(JsonElement release) =>
        release.ValueKind == JsonValueKind.Object
        && Is(release, "tag_name", JsonValueKind.String) && Is(release, "name", JsonValueKind.String)
        && Is(release, "prerelease", JsonValueKind.True, JsonValueKind.False)
        && (!release.TryGetProperty("published_at", out var published) || published.ValueKind == JsonValueKind.Null
            || published.ValueKind == JsonValueKind.String && published.TryGetDateTimeOffset(out _))
        && Is(release, "assets", JsonValueKind.Array)
        && (!release.TryGetProperty("assets", out var assets) || assets.ValueKind == JsonValueKind.Null
            || assets.EnumerateArray().All(a => a.ValueKind == JsonValueKind.Object
                && Is(a, "url", JsonValueKind.String) && Is(a, "browser_download_url", JsonValueKind.String)
                && Is(a, "name", JsonValueKind.String) && Is(a, "content_type", JsonValueKind.String)));

    // Absent, or of one of these kinds; null only where the adapters' type takes it (not a bool).
    static bool Is(JsonElement o, string name, params JsonValueKind[] kinds) =>
        !o.TryGetProperty(name, out var v) || kinds.Contains(v.ValueKind)
        || v.ValueKind == JsonValueKind.Null && !kinds.Contains(JsonValueKind.True);

    // How long GitHub asked to be left alone: Retry-After (seconds or a date), else the primary
    // limit's reset once none of it remains.
    TimeSpan? Wait(HttpResponseMessage response)
    {
        var now = time.GetUtcNow();
        if (response.Headers.RetryAfter is { } retry)
        {
            if (retry.Delta is { } delta) { return delta; }
            if (retry.Date is { } date) { return date - now; }
        }
        if (Header(response, "X-RateLimit-Remaining") == "0"
            && long.TryParse(Header(response, "X-RateLimit-Reset"), NumberStyles.None, CultureInfo.InvariantCulture, out var reset)
            // FromUnixTimeSeconds throws past year 9999; a header that far off is no answer.
            && reset <= DateTimeOffset.MaxValue.ToUnixTimeSeconds())
        {
            return DateTimeOffset.FromUnixTimeSeconds(reset) - now;
        }
        return null;
    }

    static string? Header(HttpResponseMessage response, string name) =>
        response.Headers.TryGetValues(name, out var values) ? values.FirstOrDefault()?.Trim() : null;

    ReleaseDiscoveryException Held(State state, Exception? error = null)
    {
        var at = state.NotBefore ?? time.GetUtcNow();
        var what = state.Problem switch
        {
            Problems.Limited => "GitHub is limiting how often this network can check for updates.",
            Problems.Tls => "TLS failed while checking GitHub's release list.",
            Problems.Unreachable => "GitHub could not be reached to check for updates.",
            Problems.Unexpected => "GitHub's answer to the update check could not be read.",
            _ => "GitHub turned the update check away.",
        };
        return new ReleaseDiscoveryException(what, at, state.Problem == Problems.Limited, state.FetchedAt, error);
    }

    // The processes take turns through a file none of them shares while it holds it. A folder
    // that cannot be written leaves only this process's turn, which still bounds its own checks.
    async Task<IDisposable?> LockAsync(CancellationToken cancellationToken)
    {
        try { Directory.CreateDirectory(folder); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return null; }
        var waited = System.Diagnostics.Stopwatch.StartNew();
        while (true)
        {
            try { return OpenLock(LockPath); }
            catch (UnauthorizedAccessException) { return null; }
            // Only another process holding it is worth waiting for. Any other failure (a disk
            // error, a path that can't be made) won't pass by waiting: this process's turn alone.
            catch (IOException e) when (!Contended(e)) { return null; }
            catch (IOException) when (waited.Elapsed < LockWait) { await Task.Delay(100, cancellationToken); }
            catch (IOException)
            {
                throw new ReleaseDiscoveryException("Another update check on this machine is taking a long time.", time.GetUtcNow() + FirstBackoff, false);
            }
        }
    }

    // A sharing or lock violation on Windows; elsewhere the lock .NET takes for FileShare.None
    // fails with EWOULDBLOCK, which it reports as the errno (11 on Linux, 35 on macOS and BSD).
    internal static bool Contended(IOException e) => OperatingSystem.IsWindows()
        ? (e.HResult & 0xFFFF) is 32 or 33
        : e.HResult is 11 or 35;

    // The file, unless this process's last write didn't take and the file is still the one it
    // was laid over: then what this process holds is newer, and the older file must not undo its
    // backoff (a full disk, a file another process holds).
    State Read() => Read(out _);
    State Read(out bool unavailable)
    {
        unavailable = false;
        try
        {
            if (!File.Exists(StatePath)) { return memory; }
            var disk = JsonSerializer.Deserialize(ReadState(StatePath), ReleaseDiscoveryJson.Default.State) ?? new State();
            var now = time.GetUtcNow();
            var backoff = Sane(memory, now).NotBefore is { } wait && wait > now && wait > (Sane(disk, now).NotBefore ?? DateTimeOffset.MinValue) ? memory : disk;
            disk = disk with { HaltPolicy = MergePolicy(memory.HaltPolicy, disk.HaltPolicy),
                NotBefore = backoff.NotBefore, Failures = backoff.Failures, Problem = backoff.Problem };
            if (unsaved && disk.Saved == underneath) { return memory = memory with { HaltPolicy = disk.HaltPolicy, NotBefore = disk.NotBefore, Failures = disk.Failures, Problem = disk.Problem }; }
            (unsaved, underneath) = (false, disk.Saved);
            return memory = disk;
        }
        catch (JsonException) { return memory = memory with { GitHubAnsweredAt = null, RelayBootstrapAt = DateTimeOffset.MinValue }; }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { unavailable = true; return memory; }
    }

    // Unsaved expiry fails closed here, but cannot revoke an older file across a
    // restart and clock rollback; durable expiry requires a successful replacement.
    void Write(State state)
    {
        memory = state = state with { Saved = time.GetUtcNow() };
        try
        {
            ReplaceState(StatePath, JsonSerializer.Serialize(state, ReleaseDiscoveryJson.Default.State));
            (unsaved, underneath) = (false, state.Saved);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { unsaved = true; }
    }

    public void Dispose()
    {
        if (ownsClient) { http.Dispose(); cdnHttp.Dispose(); }
        turn.Dispose();
    }

    // Which answered a list: said in the log and kept with the list (Source).
    public static class Sources
    {
        public const string Cdn = "cdn";
        public const string GitHub = "github";
    }

    internal static class Problems
    {
        public const string Limited = "limited";
        public const string Unreachable = "unreachable";
        public const string Tls = "tls";
        public const string Refused = "refused";
        public const string Unexpected = "unexpected";
    }

    internal sealed record State
    {
        public string? Url { get; init; }
        public string? ETag { get; init; }
        public string? Body { get; init; }
        public DateTimeOffset? FetchedAt { get; init; }
        public DateTimeOffset FreshUntil { get; init; }
        public DateTimeOffset? NotBefore { get; init; }
        public int Failures { get; init; }
        public string? Problem { get; init; }
        public DateTimeOffset? Saved { get; init; }
        public string? Source { get; init; }
        // The last quota header GitHub itself supplied; cached/relay reads never renew it.
        public Quota? GitHubQuota { get; init; }
        // When GitHub itself last answered a check (a 200, or a 304 for a list it gave): never a relay's.
        public DateTimeOffset? GitHubAnsweredAt { get; init; }
        // Only this repository's GitHub list can start or clear the missing-answer bootstrap.
        public DateTimeOffset? RelayBootstrapAt { get; init; }
        // When the relay last served a halt policy that passed the whole verification here (HaltPolicy.cs): it extends the relay grace as
        // a GitHub answer does (owner decision, Chief, #2225, Nov 23). Never a GitHub answer: GitHubAnsweredAt stays GitHub's alone.
        public DateTimeOffset? RelayVerifiedAt { get; init; }
        public bool RelayExpired { get; init; }
        // What GitHub's last list offered each channel (ChannelNewest), never a relay's.
        public Dictionary<string, string>? Floors { get; init; }
        public HaltPolicyCache? HaltPolicy { get; init; }
    }
}

[JsonSerializable(typeof(ReleaseDiscovery.State))]
[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
internal sealed partial class ReleaseDiscoveryJson : JsonSerializerContext;

// A check that could not ask GitHub now, and when it next will. It carries its times as instants
// (RetryAt, LastSuccess), and its message says them in the local time of the process that reads
// it, where it is shown (Settings' status), as the product shows times (docs/status.md, 11-04):
// a status, not an alarm.
public sealed class ReleaseDiscoveryException(string what, DateTimeOffset retryAt, bool limited, DateTimeOffset? lastSuccess = null, Exception? inner = null) : Exception(what, inner)
{
    public string What { get; } = what;
    public DateTimeOffset RetryAt { get; } = retryAt;
    public bool Limited { get; } = limited;
    public DateTimeOffset? LastSuccess { get; } = lastSuccess;

    public override string Message => Describe(TimeZoneInfo.Local, DateTimeOffset.UtcNow, CultureInfo.CurrentCulture);

    public string Describe(TimeZoneInfo zone, DateTimeOffset now, IFormatProvider culture)
    {
        var today = TimeZoneInfo.ConvertTime(now, zone).Date;
        string When(DateTimeOffset at)
        {
            var local = TimeZoneInfo.ConvertTime(at, zone);
            return local.ToString(local.Date == today ? "t" : "g", culture);
        }
        var last = LastSuccess is { } fetched ? $" The last successful check was at {When(fetched)}." : "";
        return $"{What} {Product.Name} will check again after {When(RetryAt)}.{last}";
    }
}
