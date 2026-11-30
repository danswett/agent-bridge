#Requires -Version 5.1
# --blame-hang kills a test host that has been quiet for its timeout, and VSTest then reports a crash: "the host
# process exited unexpectedly". Read that way, a hung test cost hours (#4704). The truth is in what the run leaves:
# the Blame collector's own message (console, and a TRX run message) and its execution sequence,
# Sequence_<guid>.xml, where a test still in progress has Completed="False".

# Only the collector's own message counts, so a test that merely quotes the words is not taken for a kill.
$script:InactivityKill = "Data collector 'Blame' message: The specified inactivity time of (?<time>[0-9]+(?:\.[0-9]+)? (?:minute|second)s?) has elapsed"

# One line for each test host that stopped mid-test, or nothing when the watchdog did not fire.
function Get-WatchdogKill([string]$ResultsDirectory, [object[]]$Output = @()) {
    $files = @(Get-ChildItem -LiteralPath $ResultsDirectory -Recurse -File -ErrorAction SilentlyContinue)
    $texts = @($Output | ForEach-Object { [string]$_ })
    foreach ($file in $files | Where-Object Extension -EQ '.trx') {
        # A damaged TRX leaves the other evidence to speak.
        try { $texts += @(([xml](Get-Content -LiteralPath $file.FullName -Raw)).TestRun.ResultSummary.RunInfos.RunInfo.Text) }
        catch { Write-Verbose "Not read: $($file.Name)" }
    }
    $time = ''
    foreach ($text in $texts) { if ($text -match $script:InactivityKill) { $time = $Matches['time']; break } }
    if (-not $time) { return }
    $says = "killed by the inactivity watchdog after ${time}: last test running:"
    # The TRX logger copies attachments, so one sequence log can be here twice under one name.
    $hosts = @(foreach ($file in $files | Where-Object Name -Like 'Sequence_*.xml' | Sort-Object Name -Unique) {
        try { $tests = @(([xml](Get-Content -LiteralPath $file.FullName -Raw)).TestSequence.Test | Where-Object Completed -EQ 'False') }
        catch { continue }
        if (-not $tests.Count) { continue }
        # A theory case is told apart by its display name. One line each, and not a screenful.
        $names = @(foreach ($test in $tests) {
            $name = [string]$(if ($test.DisplayName) { $test.DisplayName } else { $test.Name })
            $name = $name -replace '[\x00-\x1f]+', ' '
            if ($name.Length -gt 300) { $name.Substring(0, 300) + '...' } else { $name }
        })
        # The log is in start order: the last one is the last test that started and never finished.
        [array]::Reverse($names)
        $line = "$says $($names[0]) [$(([string]$tests[0].Source -split '[\\/]')[-1] -replace '\.dll$', '')]"
        if ($names.Count -gt 1) {
            $line += "; also unfinished: $(($names | Select-Object -Skip 1 -First 5) -join ', ')"
            if ($names.Count -gt 6) { $line += " and $($names.Count - 6) more" }
        }
        $line
    })
    if (-not $hosts.Count) { return "$says unknown (no blame sequence log names an unfinished test)" }
    # A crash in another project leaves the same kind of log, so with more than one none is claimed to be the kill.
    if ($hosts.Count -gt 1) { return $hosts | ForEach-Object { "$_ (several test hosts stopped mid-test; the logs do not say which the watchdog killed)" } }
    return $hosts
}

# A red annotation at the top of the job, where the cause is looked for first.
function Write-WatchdogAnnotation([string[]]$Lines) {
    foreach ($line in $Lines) { Write-Host "::error title=Inactivity watchdog::$($line.Replace('%', '%25'))" }
}
