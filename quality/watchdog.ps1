#Requires -Version 5.1
# --blame-hang kills a test host that has been quiet for its timeout, and VSTest then reports a crash: "the host
# process exited unexpectedly". Read that way, a hung test cost hours (#4693). The truth is in what the run leaves:
# the Blame collector's own message (console, and a TRX run message) and its execution sequence,
# Sequence_<guid>.xml, where a test still in progress has Completed="False".

# Only a console line, or a TRX run message, that starts with the collector's message counts, so a failure that quotes
# it after other words is not a kill. A test that prints it at the start of a console line still reads as one, and
# that run stays red.
$script:InactivityKill = "\AData collector 'Blame' message: The specified inactivity time of (?<time>[0-9]+(?:\.[0-9]+)? (?:minute|second)s?) has elapsed"

# One line for each watchdog kill, or nothing when the watchdog did not fire.
function Get-WatchdogKill([string]$ResultsDirectory, [object[]]$Output = @()) {
    $files = @(Get-ChildItem -LiteralPath $ResultsDirectory -Recurse -File -ErrorAction SilentlyContinue)
    $printed = @($Output | ForEach-Object { [string]$_ } | Where-Object { $_ -match $script:InactivityKill })
    # A killed host's results file says so in a run message and lists that host's own sequence log: nothing else
    # ties a log to a kill, since a crash in another project leaves the same kind of log.
    $kills = @(foreach ($file in $files | Where-Object Extension -EQ '.trx') {
        # A damaged TRX leaves the other evidence to speak.
        try { $run = ([xml](Get-Content -LiteralPath $file.FullName -Raw)).TestRun }
        catch { Write-Verbose "Not read: $($file.Name)"; continue }
        $message = @($run.ResultSummary.RunInfos.RunInfo.Text) -match $script:InactivityKill | Select-Object -First 1
        if (-not $message -or $message -notmatch $script:InactivityKill) { continue }
        [pscustomobject]@{
            Time = $Matches['time']
            Project = [string](@($run.TestDefinitions.UnitTest)[0].TestMethod.codeBase -split '[\\/]')[-1] -replace '\.dll$', ''
            Logs = @($run.ResultSummary.CollectorDataEntries.Collector.UriAttachments.UriAttachment.A.href |
                    Where-Object { $_ } | ForEach-Object { ($_ -split '[\\/]')[-1] } | Sort-Object -Unique)
        }
    })
    if (-not $kills.Count -and -not $printed.Count) { return }

    # Each sequence log with a test in progress. The TRX logger copies attachments, so one log can be here twice
    # under one name: the first copy that can be read counts.
    $stopped = @{}
    foreach ($copies in $files | Where-Object Name -Like 'Sequence_*.xml' | Group-Object Name) {
        foreach ($file in $copies.Group) {
            try { $tests = @(([xml](Get-Content -LiteralPath $file.FullName -Raw)).TestSequence.Test | Where-Object Completed -EQ 'False') }
            catch { continue }
            if ($tests.Count) { $stopped[$copies.Name] = Format-UnfinishedTests $tests }
            break
        }
    }

    if (-not $kills.Count) {
        $null = $printed[0] -match $script:InactivityKill
        $says = "killed by the inactivity watchdog after $($Matches['time']): last test running:"
        if (-not $stopped.Count) { return "$says unknown (no blame sequence log names an unfinished test)" }
        return $stopped.Values | ForEach-Object { "$says $_ (not paired: no results file shows which host the watchdog killed)" }
    }
    foreach ($kill in $kills) {
        $says = "killed by the inactivity watchdog after $($kill.Time): last test running:"
        $named = @($kill.Logs | Where-Object { $stopped.ContainsKey($_) })
        $named | ForEach-Object { "$says $($stopped[$_])" }
        if (-not $named.Count) {
            $project = if ($kill.Project) { " [$($kill.Project)]" } else { '' }
            "$says unknown$project (the killed host's results file lists no readable sequence log with an unfinished test)"
        }
    }
    if ($printed.Count -gt $kills.Count) {
        "$says unknown ($($printed.Count - $kills.Count) more in the console log than in readable results files)"
    }
}

# "<last test started> [<project>]; also unfinished: ...": the sequence is in start order. A theory case is told apart
# by its display name. One line each, and not a screenful.
function Format-UnfinishedTests([object[]]$Tests) {
    $names = @(foreach ($test in $Tests) {
        $name = [string]$(if ($test.DisplayName) { $test.DisplayName } else { $test.Name })
        $name = $name -replace '[\x00-\x1f]+', ' '
        if ($name.Length -gt 300) { $name.Substring(0, 300) + '...' } else { $name }
    })
    [array]::Reverse($names)
    $text = "$($names[0]) [$(([string]$Tests[0].Source -split '[\\/]')[-1] -replace '\.dll$', '')]"
    if ($names.Count -gt 1) {
        $text += "; also unfinished: $(($names | Select-Object -Skip 1 -First 5) -join ', ')"
        if ($names.Count -gt 6) { $text += " and $($names.Count - 6) more" }
    }
    return $text
}

# A red annotation at the top of the job, where the cause is looked for first.
function Write-WatchdogAnnotation([string[]]$Lines) {
    foreach ($line in $Lines) { Write-Host "::error title=Inactivity watchdog::$($line.Replace('%', '%25'))" }
}
