# Synthesized logs of a test host that stopped mid-test; no test ever hangs to make them. The words are
# VSTest's own: the Blame collector's message (console, and a TRX run message) and its execution
# sequence, Sequence_<guid>.xml, where a test in progress has Completed="False".
$script:KilledText = "Data collector 'Blame' message: The specified inactivity time of 5 minutes has elapsed. Collecting hang dumps from testhost and its child processes."
$script:CrashText = 'The active test run was aborted. Reason: Test host process crashed'
$script:UnexpectedText = 'The active Test Run was aborted because the host process exited unexpectedly.'

# What dotnet test prints: a crash says the same as a watchdog kill, apart from the collector's message.
function Get-HostLogOutput([switch]$Watchdog) {
    if ($Watchdog) { $script:KilledText }
    $script:CrashText
    $script:UnexpectedText
    'Test Run Aborted.'
}

# Each test is @{ Name; Done }, in the order it started; Display is a theory case's name.
function Write-BlameSequence([string]$Directory, [object[]]$Tests, [string]$Assembly = 'Example.Tests', [string]$File = "Sequence_$([guid]::NewGuid().ToString('N')).xml") {
    New-Item -ItemType Directory -Force $Directory | Out-Null
    $rows = foreach ($test in $Tests) {
        $name = [Security.SecurityElement]::Escape($test.Name)
        $display = if ($test.Display) { [Security.SecurityElement]::Escape($test.Display).Replace("`n", '&#xA;') } else { $name }
        "  <Test Name=`"$name`" DisplayName=`"$display`" Source=`"C:\work\bin\$Assembly.dll`" Completed=`"$([bool]$test.Done)`" />"
    }
    "<?xml version=`"1.0`"?>`n<TestSequence>`n$($rows -join "`n")`n</TestSequence>" | Set-Content (Join-Path $Directory $File)
    $File
}

# The TRX of a project whose host stopped: its run messages, no result for the test in progress, and the host's own
# sequence logs as the Blame collector's attachments (none when no test was in progress).
function Write-StoppedTrx([string]$Directory, [switch]$Watchdog, [string[]]$Logs = @(), [string]$Name = 'stopped', [string]$Assembly = '') {
    New-Item -ItemType Directory -Force $Directory | Out-Null
    $infos = @(
        if ($Watchdog) { "<RunInfo outcome=`"Warning`"><Text>$([Security.SecurityElement]::Escape($script:KilledText))</Text></RunInfo>" }
        "<RunInfo outcome=`"Error`"><Text>$($script:CrashText)</Text></RunInfo>"
    )
    $defined = if ($Assembly) { "<TestDefinitions><UnitTest><TestMethod codeBase=`"C:\work\bin\$Assembly.dll`" /></UnitTest></TestDefinitions>" } else { '' }
    $attached = @($Logs | ForEach-Object { "<UriAttachment><A href=`"runner\$_`" /></UriAttachment>" }) -join ''
    if ($attached) { $attached = "<CollectorDataEntries><Collector><UriAttachments>$attached</UriAttachments></Collector></CollectorDataEntries>" }
    "<TestRun xmlns=`"http://microsoft.com/schemas/VisualStudio/TeamTest/2010`">$defined<ResultSummary outcome=`"Failed`"><RunInfos>$($infos -join '')</RunInfos>$attached</ResultSummary></TestRun>" |
        Set-Content (Join-Path $Directory "$Name.trx")
}
