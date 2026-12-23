using YamlDotNet.Core;
using YamlDotNet.RepresentationModel;

namespace AgentBridge.Quality;

static class RunnerPoolPolicy
{
    // The pool's own read-only App key, and the automation App's key it falls back to until the owner sets the
    // first (the merge step needs that one only in its merge-step environment).
    static readonly string[] PoolKeys = ["AB_CI_RUNNER_POOL_APP_KEY", "AB_CI_AUTOMATION_APP_PRIVATE_KEY"];
    const string WorkflowEnvironment = """
        APP_VERSION: 0.1.${{ github.run_number }}
        APP_RELEASE: ${{ github.event_name != 'pull_request' && github.event_name != 'schedule' && !(github.event_name == 'workflow_dispatch' && !inputs.critical-release && inputs.release != 'dev' && inputs.release != 'train') && github.ref == 'refs/heads/main' && github.repository == 'danswett/agent-bridge' }}
        APP_SIGNING: ${{ github.event_name != 'pull_request' && github.event_name != 'schedule' && !(github.event_name == 'workflow_dispatch' && !inputs.critical-release && inputs.release != 'dev' && inputs.release != 'train') && github.ref == 'refs/heads/main' && github.repository == 'danswett/agent-bridge' && vars.APP_SIGNING == 'true' }}
        """;
    // The App token survives until post-job revocation. Pin the entire job, not command-name fragments:
    // another action, script, environment or dependency could otherwise execute repository code beside it.
    const string Contract = """
        if: "!(github.event_name == 'push' && github.ref == 'refs/heads/main' && vars.AB_CI_MAIN_PUSH_SHARDS != '' && vars.AB_CI_MAIN_BORROW_PR != 'true') && !(github.event_name == 'workflow_dispatch' && github.ref == 'refs/heads/main' && inputs.use_ab_ci) && !(github.event_name == 'pull_request' && vars.AB_CI_PR_STATIC_SHARDS != '')"
        runs-on: ubuntu-latest
        timeout-minutes: 5
        permissions:
          actions: read
        outputs:
          shards: ${{ steps.runner-pool.outcome == 'success' && !contains(github.event.pull_request.labels.*.name, 'fixes-main') && steps.runner-pool.outputs.shards || '[]' }}
          ubuntu-product: ${{ steps.runner-pool.outcome == 'success' && steps.runner-pool.outputs.ubuntu-product || '[]' }}
          borrow: ${{ steps.runner-pool.outcome == 'success' && github.event_name == 'push' && github.ref == 'refs/heads/main' && vars.AB_CI_MAIN_BORROW_PR == 'true' && steps.runner-pool.outputs.borrow || '[]' }}
        steps:
          - id: pool-credentials
            if: vars.AB_CI_SELF_HOSTED == 'true' && (github.event_name == 'push' || (github.event_name == 'pull_request' && github.event.pull_request.head.repo.full_name == github.repository && !github.event.pull_request.draft))
            shell: pwsh
            env:
              HAS_POOL_KEY: ${{ (secrets.AB_CI_RUNNER_POOL_APP_KEY || secrets.AB_CI_AUTOMATION_APP_PRIVATE_KEY) != '' }}
            run: |
              "available=$env:HAS_POOL_KEY" >> $env:GITHUB_OUTPUT
              if ($env:HAS_POOL_KEY -ne 'true') { '::warning title=runner pool::no runner pool key (AB_CI_RUNNER_POOL_APP_KEY or AB_CI_AUTOMATION_APP_PRIVATE_KEY); inventory-admitted shards stay hosted' }
          - id: pool-token
            if: steps.pool-credentials.outputs.available == 'true'
            continue-on-error: true
            timeout-minutes: 1
            uses: actions/create-github-app-token@f418cff399f7aef4c2f0ad47e25ca7a6abbdd6fc
            with:
              app-id: ${{ secrets.AB_CI_RUNNER_POOL_APP_KEY != '' && vars.AB_CI_RUNNER_POOL_APP_ID || '6005029' }}
              private-key: ${{ secrets.AB_CI_RUNNER_POOL_APP_KEY || secrets.AB_CI_AUTOMATION_APP_PRIVATE_KEY }}
              permission-administration: read
          - id: runner-pool
            if: steps.pool-token.outcome == 'success'
            continue-on-error: true
            timeout-minutes: 1
            shell: pwsh
            env:
              GH_TOKEN: ${{ steps.pool-token.outputs.token }}
              REPO: ${{ github.repository }}
              EVENT: ${{ github.event_name }}
              PER_VM_CAP: ${{ vars.AB_CI_PER_VM_CAP }}
              RUN_TOKEN: ${{ github.token }}
              RUN_ID: ${{ github.run_id }}
              RUN_ATTEMPT: ${{ github.run_attempt }}
              BORROW: ${{ github.ref == 'refs/heads/main' && vars.AB_CI_MAIN_BORROW_PR || '' }}
              PUSH_SHARDS: ${{ vars.AB_CI_MAIN_PUSH_SHARDS }}
              PR_POOL_WAIT: ${{ vars.AB_CI_PR_POOL_WAIT }}
            run: |
              $shards = @()
              $borrow = @()
              $ubuntu = @()
              $counts = @{}
              $reason = 'runner inventory unavailable'
              try {
                $pages = @(gh api "repos/$env:REPO/actions/runners?per_page=100" --paginate --slurp | ConvertFrom-Json)
                if ($LASTEXITCODE -ne 0 -or -not $pages.Count -or @($pages | Where-Object { $null -eq $_.runners -or $_.total_count -ne $pages[0].total_count }).Count -or @($pages | ForEach-Object { $_.runners }).Count -ne $pages[0].total_count) { throw 'unreadable runner inventory' }
                # This run's plan holds an ab-ci-main runner beside this check and frees it before any shard starts. A plan still in
                # progress after the inventory was read held that runner then too, so the cap does not count it busy. Run data is
                # public (actions: read); any failure counts it as before.
                $ownPlan = ''
                if ($env:EVENT -eq 'push') {
                  try {
                    $env:GH_TOKEN = $env:RUN_TOKEN
                    $names = @(gh api "repos/$env:REPO/actions/runs/$env:RUN_ID/attempts/$env:RUN_ATTEMPT/jobs?per_page=100" --jq '.jobs[] | select(.name == "plan" and .status == "in_progress") | .runner_name')
                    if ($LASTEXITCODE -eq 0) { $ownPlan = "$(@($names | Where-Object { "$_" -cmatch '^ab-ci-(?:rel-)?vm\d+-[A-Za-z0-9-]+$' }) | Select-Object -First 1)" }
                  } catch { $ownPlan = '' }
                }
                foreach ($pool in 'ab-ci-main', 'ab-ci-pr') {
                  $other = if ($pool -eq 'ab-ci-main') { 'ab-ci-pr' } else { 'ab-ci-main' }
                  $counts[$pool] = @($pages.runners | Where-Object {
                    $labels = @($_.labels.name)
                    $_.status -eq 'online' -and $_.busy -eq $false -and
                      @('self-hosted', 'windows', 'x64', 'ab-ci', $pool).Where({ $_ -notin $labels }).Count -eq 0 -and $other -notin $labels
                  }).Count
                }
                if (@($pages.runners | Where-Object { 'ab-ci-main' -in $_.labels.name -and 'ab-ci-pr' -in $_.labels.name }).Count) { $reason = 'overlapping runner pools'; throw 'overlapping runner pools' }
                $counts['ab-ci-linux'] = @($pages.runners | Where-Object {
                  $labels = @($_.labels.name)
                  $_.status -eq 'online' -and $_.busy -eq $false -and
                    @('self-hosted', 'linux', 'x64', 'ab-ci-linux').Where({ $_ -notin $labels }).Count -eq 0
                }).Count
                $ubuntu = @(2..4 | Select-Object -First $counts['ab-ci-linux'])
                $pool = if ($env:EVENT -eq 'push') { 'ab-ci-main' } else { 'ab-ci-pr' }
                # Lightest Windows shards first, push and pull request alike: a self-hosted runner runs a shard slower than a hosted one, so
                # shards 1-2 stay hosted longest. A pull request takes idle ab-ci-pr runners too (Dec 14: its hosted shards 4-9 waited 4-15 min).
                $eligible = @(7, 5, 6, 8, 9, 3, 4, 1, 2)
                $kept = if ($env:EVENT -eq 'push') { 1 } else { 0 }
                # Over about 3 CI jobs on one VM, each shard takes about twice as long as hosted (Dec 14 measure, 683 shards): admit at
                # most the cap minus the VM's busy runners, Windows (any pool), Linux (ab-ci-linux-vmN-*) and release (ab-ci-rel-vmN-*, ab-ci-rel-linux-vmN-*) alike, of its idle Windows
                # ones (ab-ci-vmN-*), and route the rest hosted. Linux shards then take only what the VM has left (#7594: one VM's Linux
                # runners timed out Host.Tests while its Windows runners ran beside them). A main push with static shard lists skips
                # this check (#7498), so a pull request's Linux shards cannot shut a push out. A runner whose name names no VM is not
                # capped. GitHub picks which idle runner takes a job, so the cap per VM is approximate; the total admitted is exact.
                $cap = if ($env:PER_VM_CAP -match '^\d{1,2}$' -and [int]$env:PER_VM_CAP -ge 1 -and [int]$env:PER_VM_CAP -le 16) { [int]$env:PER_VM_CAP } else { 3 }
                $idle = @($pages.runners | Where-Object {
                  $labels = @($_.labels.name)
                  $_.status -eq 'online' -and $_.busy -eq $false -and
                    @('self-hosted', 'windows', 'x64', 'ab-ci', $pool).Where({ $_ -notin $labels }).Count -eq 0
                })
                $admitted = @($idle | Where-Object { "$($_.name)" -notmatch '^ab-ci-vm\d+-' }).Count
                $used = @{}
                function Busy($vm) { @($pages.runners | Where-Object { $_.status -eq 'online' -and $_.busy -eq $true -and "$($_.name)" -match "^ab-ci-(?:rel-)?(?:linux-)?$vm-" -and "$($_.name)" -ne $ownPlan }).Count }
                foreach ($vm in @($idle | ForEach-Object { if ("$($_.name)" -match '^ab-ci-(vm\d+)-') { $Matches[1] } } | Sort-Object -Unique)) {
                  $busy = Busy $vm
                  $free = @($idle | Where-Object { "$($_.name)" -match "^ab-ci-$vm-" }).Count
                  $take = [Math]::Min($free, [Math]::Max(0, $cap - $busy))
                  $admitted += $take
                  $used[$vm] = $busy + $take
                }
                $linuxIdle = @($pages.runners | Where-Object {
                  $labels = @($_.labels.name)
                  $_.status -eq 'online' -and $_.busy -eq $false -and
                    @('self-hosted', 'linux', 'x64', 'ab-ci-linux').Where({ $_ -notin $labels }).Count -eq 0
                })
                $linux = @($linuxIdle | Where-Object { "$($_.name)" -notmatch '^ab-ci-linux-vm\d+-' }).Count
                foreach ($vm in @($linuxIdle | ForEach-Object { if ("$($_.name)" -match '^ab-ci-linux-(vm\d+)-') { $Matches[1] } } | Sort-Object -Unique)) {
                  $base = if ($used.ContainsKey($vm)) { $used[$vm] } else { Busy $vm }
                  $linux += [Math]::Min(@($linuxIdle | Where-Object { "$($_.name)" -match "^ab-ci-linux-$vm-" }).Count, [Math]::Max(0, $cap - $base))
                }
                $ubuntu = @(2..4 | Select-Object -First $linux)
                $shards = @($eligible | Select-Object -First ([Math]::Max(0, [Math]::Min($admitted, $counts[$pool] - $kept))))
                $reason = if ($counts[$pool] -eq 0) { 'no eligible runners' } elseif ($shards.Count -lt $eligible.Count -and $admitted -lt $counts[$pool] - $kept) { "per-VM cap ($cap)" } elseif ($shards.Count -lt $eligible.Count) { 'insufficient eligible runners' } else { 'none' }
                # Main's test shards borrow idle ab-ci-pr runners (AB_CI_MAIN_BORROW_PR; SRE's C1-C4, docs/design/ci-runners.md): only a main
                # push's static list, only while no ab-ci-main runner is idle (C2), within the per-VM cap, never shard 7, main's NuGet cache
                # writer (C1). Product has no secret and a read-only token, and a release dispatch never runs this job (C3).
                if ($env:EVENT -eq 'push' -and $env:BORROW -eq 'true' -and $counts['ab-ci-main'] -eq 0 -and $env:PUSH_SHARDS) {
                  $prIdle = @($pages.runners | Where-Object {
                    $labels = @($_.labels.name)
                    $_.status -eq 'online' -and $_.busy -eq $false -and
                      @('self-hosted', 'windows', 'x64', 'ab-ci', 'ab-ci-pr').Where({ $_ -notin $labels }).Count -eq 0
                  })
                  $lend = @($prIdle | Where-Object { "$($_.name)" -notmatch '^ab-ci-vm\d+-' }).Count
                  foreach ($vm in @($prIdle | ForEach-Object { if ("$($_.name)" -match '^ab-ci-(vm\d+)-') { $Matches[1] } } | Sort-Object -Unique)) {
                    $base = if ($used.ContainsKey($vm)) { $used[$vm] } else { Busy $vm }
                    $lend += [Math]::Min(@($prIdle | Where-Object { "$($_.name)" -match "^ab-ci-$vm-" }).Count, [Math]::Max(0, $cap - $base))
                  }
                  $listed = @($env:PUSH_SHARDS -split ',' | ForEach-Object { $_.Trim() })
                  $borrow = @(@(5, 6, 8, 9, 3, 4, 2, 1) | Where-Object { "$_" -in $listed } | Select-Object -First $lend)
                }
                # A main push with static lists runs this job only to borrow: product keeps its static lists, so admit nothing else.
                if ($env:EVENT -eq 'push' -and $env:PUSH_SHARDS) { $shards = @(); $ubuntu = @() }
                # While a release of main (a ci.yml dispatch run-named Release dev, train or critical) is queued or running, a pull
                # request's Windows shards all wait for ab-ci-pr rather than take the hosted runners the release's own hosted jobs need.
                # Only with at least 3 ab-ci-pr runners online, and only for a release started in the last 3 hours (a stuck one doesn't hold
                # every PR); a failed read holds nothing. The 100 newest dispatches span days, far more than those 3 hours.
                # Only when the cap admitted every idle ab-ci-pr runner: one it held back would take a waiting shard at once.
                if ($env:EVENT -eq 'pull_request' -and $shards.Count -lt $eligible.Count -and $admitted -ge $counts[$pool]) {
                  $online = @($pages.runners | Where-Object {
                    $labels = @($_.labels.name)
                    $_.status -eq 'online' -and @('self-hosted', 'windows', 'x64', 'ab-ci', 'ab-ci-pr').Where({ $_ -notin $labels }).Count -eq 0
                  }).Count
                  # AB_CI_PR_POOL_WAIT=true holds all Windows shards even when no release is in flight (exactly true, case-sensitive; unset or anything else: off).
                  if ($online -ge 3 -and $env:PR_POOL_WAIT -ceq 'true') { $shards = $eligible; $reason = 'none (AB_CI_PR_POOL_WAIT: every Windows shard waits for ab-ci-pr)' }
                  elseif ($online -ge 3) {
                    try {
                      $env:GH_TOKEN = $env:RUN_TOKEN
                      $runs = @(gh api "repos/$env:REPO/actions/workflows/ci.yml/runs?event=workflow_dispatch&branch=main&per_page=100")
                      if ($LASTEXITCODE -eq 0) {
                        $since = [DateTimeOffset]::UtcNow.AddHours(-3)
                        $releases = @((($runs -join "`n") | ConvertFrom-Json).workflow_runs | Where-Object {
                          $_.status -ne 'completed' -and "$($_.display_title)" -match '^Release (dev|train|critical) ' -and
                            [DateTimeOffset]$(if ($_.run_started_at) { $_.run_started_at } else { $_.created_at }) -gt $since
                        })
                        if ($releases.Count) { $shards = $eligible; $reason = 'none (a release is in flight: every Windows shard waits for ab-ci-pr)' }
                      }
                    } catch { }
                  }
                }
              } catch { $shards = @(); $borrow = @(); $ubuntu = @(); '::warning title=runner pool::Runner inventory unavailable; inventory-admitted shards stay hosted' }
              "shards=$(ConvertTo-Json -InputObject @($shards) -Compress)" >> $env:GITHUB_OUTPUT
              "borrow=$(ConvertTo-Json -InputObject @($borrow) -Compress)" >> $env:GITHUB_OUTPUT
              "ubuntu-product=$(ConvertTo-Json -InputObject @($ubuntu) -Compress)" >> $env:GITHUB_OUTPUT
              "linux=$($counts['ab-ci-linux'] ?? 'unknown')" >> $env:GITHUB_OUTPUT
              "main=$($counts['ab-ci-main'] ?? 'unknown')" >> $env:GITHUB_OUTPUT
              "pr=$($counts['ab-ci-pr'] ?? 'unknown')" >> $env:GITHUB_OUTPUT
              "reason=$reason" >> $env:GITHUB_OUTPUT
              $global:LASTEXITCODE = 0
          - id: pool-summary
            if: always()
            shell: pwsh
            env:
              POOLS_ENABLED: ${{ vars.AB_CI_RUNNER_POOLS }}
              SELF_HOSTED: ${{ vars.AB_CI_SELF_HOSTED }}
              LINUX_PRODUCT: ${{ vars.AB_CI_LINUX_PRODUCT }}
              CREDENTIALS: ${{ steps.pool-credentials.outcome }}
              KEY_AVAILABLE: ${{ steps.pool-credentials.outputs.available }}
              TOKEN: ${{ steps.pool-token.outcome }}
              INVENTORY: ${{ steps.runner-pool.outcome }}
              MAIN_COUNT: ${{ steps.runner-pool.outputs.main }}
              PR_COUNT: ${{ steps.runner-pool.outputs.pr }}
              LINUX_COUNT: ${{ steps.runner-pool.outputs.linux }}
              UBUNTU_SHARDS: ${{ steps.runner-pool.outputs.ubuntu-product }}
              REASON: ${{ steps.runner-pool.outputs.reason }}
              BORROWED: ${{ steps.runner-pool.outputs.borrow }}
            run: |
              # C4: the run names the main shards it sent to ab-ci-pr.
              if ($env:BORROWED -and $env:BORROWED -ne '[]') { "Borrowed PR runners: main's Windows shards $env:BORROWED queue for ab-ci-pr (AB_CI_MAIN_BORROW_PR; no ab-ci-main runner idle)" >> $env:GITHUB_STEP_SUMMARY }
              $main = $pr = 'unknown'
              $reason = if ($env:POOLS_ENABLED -ne 'true') { 'runner pools disabled (legacy routing)' }
                elseif ($env:SELF_HOSTED -ne 'true') { 'self-hosted disabled' }
                elseif ($env:CREDENTIALS -eq 'skipped') { 'event not eligible for reserved pools' }
                elseif ($env:KEY_AVAILABLE -ne 'true') { 'pool key absent' }
                elseif ($env:TOKEN -ne 'success') { 'token unavailable' }
                elseif ($env:INVENTORY -ne 'success') { 'runner inventory unavailable' }
                else { $main = $env:MAIN_COUNT; $pr = $env:PR_COUNT; $env:REASON }
              "Runner pool: ab-ci-main=$main; ab-ci-pr=$pr; hosted fallback reason: $reason" >> $env:GITHUB_STEP_SUMMARY
              $linux = 'unknown'
              $linuxReason = if ($env:SELF_HOSTED -ne 'true') { 'self-hosted disabled' }
                elseif ($env:LINUX_PRODUCT -ne 'true') { 'Linux product routing disabled' }
                elseif ($env:CREDENTIALS -eq 'skipped') { 'event not eligible for Linux pool' }
                elseif ($env:KEY_AVAILABLE -ne 'true') { 'pool key absent' }
                elseif ($env:TOKEN -ne 'success') { 'token unavailable' }
                elseif ($env:INVENTORY -ne 'success' -or $env:LINUX_COUNT -eq 'unknown' -or !$env:LINUX_COUNT) { 'runner inventory unavailable' }
                else { $linux = $env:LINUX_COUNT; if ($linux -eq '0') { 'no eligible runners' } elseif (@($env:UBUNTU_SHARDS | ConvertFrom-Json).Count -lt 3) { 'insufficient eligible runners' } else { 'none' } }
              "Linux pool: ab-ci-linux=$linux; hosted fallback reason: $linuxReason" >> $env:GITHUB_STEP_SUMMARY
        """;

    public static IReadOnlyList<string> Violations(string yaml)
    {
        var stream = new YamlStream();
        try { stream.Load(new StringReader(yaml)); }
        catch (Exception e) when (e is YamlException or ArgumentException)
        {
            return ["ci.yml runner-pool: unreadable YAML"];
        }
        if (stream.Documents.Count != 1 || stream.Documents[0].RootNode is not YamlMappingNode root
            || !root.Children.TryGetValue(new YamlScalarNode("jobs"), out var node) || node is not YamlMappingNode jobs
            || !jobs.Children.TryGetValue(new YamlScalarNode("runner-pool"), out node) || node is not YamlMappingNode pool)
            return ["ci.yml runner-pool: missing job map"];

        var problems = new List<string>();
        if (root.Children.Any(p => p.Key.ToString() != "jobs" && ReferencesKey(p.Value))
            || jobs.Children.Any(p => p.Key.ToString() != "runner-pool" && ReferencesKey(p.Value)))
            problems.Add("ci.yml runner-pool: the pool private key must stay in the isolated pool job");

        var expected = new YamlStream();
        expected.Load(new StringReader(WorkflowEnvironment));
        if (!root.Children.TryGetValue(new YamlScalarNode("env"), out var environment)
            || Difference(environment, expected.Documents[0].RootNode, "env") is not null)
            problems.Add("ci.yml runner-pool: preserve the pinned inherited workflow env (RunnerPoolPolicy)");
        expected.Load(new StringReader(Contract));
        pool.Children.Remove(new YamlScalarNode("name"));
        if (pool.Children.TryGetValue(new YamlScalarNode("steps"), out var steps) && steps is YamlSequenceNode sequence)
            foreach (var step in sequence.Children.OfType<YamlMappingNode>()) step.Children.Remove(new YamlScalarNode("name"));
        if (Difference(pool, expected.Documents[0].RootNode, "runner-pool") is { } path)
            problems.Add($"ci.yml {path}: preserve the isolated hosted, read-only, shards-only fail-open contract (RunnerPoolPolicy)");
        return problems;
    }

    static bool ReferencesKey(YamlNode node) => node switch
    {
        YamlScalarNode scalar => PoolKeys.Any(k => scalar.Value?.Contains(k, StringComparison.OrdinalIgnoreCase) == true),
        YamlMappingNode map => map.Children.Any(p => ReferencesKey(p.Key) || ReferencesKey(p.Value)),
        YamlSequenceNode sequence => sequence.Children.Any(ReferencesKey),
        _ => false,
    };

    static string? Difference(YamlNode actual, YamlNode expected, string path)
    {
        if (actual is YamlScalarNode a && expected is YamlScalarNode b)
            return a.Value?.Replace("\r\n", "\n", StringComparison.Ordinal).TrimEnd('\n')
                == b.Value?.Replace("\r\n", "\n", StringComparison.Ordinal).TrimEnd('\n') ? null : path;
        if (actual is YamlMappingNode am && expected is YamlMappingNode bm)
        {
            if (am.Children.Count != bm.Children.Count) return path;
            foreach (var pair in bm.Children)
            {
                var child = $"{path}.{pair.Key}";
                if (!am.Children.TryGetValue(pair.Key, out var value)) return child;
                if (Difference(value, pair.Value, child) is { } difference) return difference;
            }
            return null;
        }
        if (actual is YamlSequenceNode aq && expected is YamlSequenceNode bq)
        {
            if (aq.Children.Count != bq.Children.Count) return path;
            for (var i = 0; i < aq.Children.Count; i++)
                if (Difference(aq.Children[i], bq.Children[i], $"{path}[{i}]") is { } difference) return difference;
            return null;
        }
        return path;
    }
}
