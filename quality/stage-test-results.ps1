#Requires -Version 7.4
<#
.SYNOPSIS
  Rebuilds a run's TRX files as the only form of them a self-hosted runner publishes (quality/README.md §5).
.DESCRIPTION
  This repository is public, and so are its artifacts, so no file or element is copied: a new file is written under a
  new name, holding only each test's class and method (no arguments), assembly file name, outcome, duration and times
  (UTC), the counts, and fixed words for a watchdog kill or an aborted run.
  A file that is empty, unreadable, not a TRX, or holds one of those values in another form is not published; a
  marker without content takes its place, so a reader does not take the host for measured. With nothing to publish
  the script exits 1 and leaves no output folder. It says which file by number and why, never by name or value: the
  job log is public too.
#>
param(
    [Parameter(Mandatory)][string]$Results,
    [Parameter(Mandatory)][string]$Out
)
$ErrorActionPreference = 'Stop'
$ns = 'http://microsoft.com/schemas/VisualStudio/TeamTest/2010'
$identifier = '[\p{L}_][\p{L}\p{M}\p{Nd}_]*(?:`[0-9]+)?'
$outcomes = 'Passed', 'Failed', 'NotExecuted', 'Error', 'Timeout', 'Aborted', 'Inconclusive', 'PassedButRunAborted',
    'NotRunnable', 'Disconnected', 'Warning', 'Completed', 'InProgress', 'Pending'
$counters = 'total', 'executed', 'passed', 'failed', 'error', 'timeout', 'aborted', 'inconclusive', 'passedButRunAborted',
    'notRunnable', 'notExecuted', 'disconnected', 'warning', 'completed', 'inProgress', 'pending'
# The hosted runners' and the system's account names are ordinary words that say nothing about a machine of ours.
$private = @($env:COMPUTERNAME, [Environment]::MachineName, $env:RUNNER_NAME, $env:USERNAME, $env:USER, [Environment]::UserName) |
    Where-Object { $_ -and $_ -notin 'runner', 'runneradmin', 'root', 'system' } | Sort-Object -Unique |
    ForEach-Object { "(?<![\p{L}\p{Nd}])$([regex]::Escape($_))(?![\p{L}\p{Nd}])" }
$private = @($private) + '(?<![\p{L}\p{Nd}])vm[0-9]+(?![\p{L}\p{Nd}])'

class Refusal : Exception { Refusal([string]$why) : base($why) {} }
function Stop-File([string]$Why) { throw [Refusal]::new($Why) }

function Assert-Name([string]$Value, [string]$Pattern, [string]$What) {
    if ($Value.Length -gt 600 -or $Value -cnotmatch "\A(?:$Pattern)\z") { Stop-File "$What is not in the expected form" }
    if (@($private | Where-Object { $Value -match $_ }).Count) { Stop-File "$What holds a machine or user name" }
    $Value
}
function Get-Outcome($Node) {
    $value = $Node.GetAttribute('outcome')
    if ($value -cnotin $outcomes) { Stop-File 'an unknown outcome' }
    $value
}
function Get-Time($Node, [string]$Attribute) {
    $parsed = [DateTimeOffset]::MinValue
    if (-not [DateTimeOffset]::TryParse($Node.GetAttribute($Attribute), [Globalization.CultureInfo]::InvariantCulture, [Globalization.DateTimeStyles]::None, [ref]$parsed)) {
        Stop-File 'a time that cannot be read'
    }
    $parsed.ToUniversalTime().ToString('o', [Globalization.CultureInfo]::InvariantCulture)
}
function Add-Element($Parent, [string]$Name, [Collections.IDictionary]$Attributes = @{}) {
    $document = $Parent -is [Xml.XmlDocument] ? $Parent : $Parent.OwnerDocument
    $element = $document.CreateElement($Name, $ns)
    foreach ($key in $Attributes.Keys) { $element.SetAttribute($key, [string]$Attributes[$key]) }
    $Parent.AppendChild($element)
}

function Convert-Run([IO.FileInfo]$File) {
    if (-not $File.Length) { Stop-File 'empty' }
    $source = [Xml.XmlDocument]::new()
    $source.XmlResolver = $null
    # The parser's own message can quote the file, so it is not passed on.
    try {
        $settings = [Xml.XmlReaderSettings]::new()
        $settings.DtdProcessing = [Xml.DtdProcessing]::Prohibit
        $settings.XmlResolver = $null
        $reader = [Xml.XmlReader]::Create($File.FullName, $settings)
        try { $source.Load($reader) } finally { $reader.Dispose() }
    }
    catch { Stop-File 'not readable XML' }
    $names = [Xml.XmlNamespaceManager]::new($source.NameTable)
    $names.AddNamespace('t', $ns)
    $run = $source.DocumentElement
    if ($run.LocalName -cne 'TestRun' -or $run.NamespaceURI -cne $ns) { Stop-File 'not a TRX document' }
    $summary = $run.SelectSingleNode('t:ResultSummary', $names)
    $counts = $summary ? $summary.SelectSingleNode('t:Counters', $names) : $null
    $times = $run.SelectSingleNode('t:Times', $names)
    if (-not $counts -or -not $times) { Stop-File 'no result summary or times' }

    $target = [Xml.XmlDocument]::new()
    $root = Add-Element $target 'TestRun'
    $null = Add-Element $root 'Times' ([ordered]@{ start = Get-Time $times 'start'; finish = Get-Time $times 'finish' })
    $results = Add-Element $root 'Results'
    $definitions = Add-Element $root 'TestDefinitions'
    # Ids are numbered anew: VSTest derives its own from the assembly's path and the case's arguments.
    $ids = @{}
    $tests = @{}
    foreach ($unit in $run.SelectNodes('t:TestDefinitions/t:UnitTest', $names)) {
        $old = $unit.GetAttribute('id')
        $method = $unit.SelectSingleNode('t:TestMethod', $names)
        if (-not $old -or $ids.ContainsKey($old) -or -not $method) { Stop-File 'a test definition without one id and method' }
        $class = Assert-Name $method.GetAttribute('className') "$identifier(?:[.+]$identifier)*" 'a class name'
        $name = Assert-Name $method.GetAttribute('name') $identifier 'a method name'
        $library = Assert-Name (($method.GetAttribute('codeBase') -split '[\\/]')[-1]) '[\p{L}\p{Nd}_.-]+\.dll' 'an assembly name'
        $ids[$old] = [guid]::new($ids.Count + 1, 0, 0, [byte[]]::new(8)).ToString()
        $tests[$old] = "$class.$name"
        $new = Add-Element $definitions 'UnitTest' ([ordered]@{ name = "$class.$name"; storage = $library.ToLowerInvariant(); id = $ids[$old] })
        $null = Add-Element $new 'TestMethod' ([ordered]@{ codeBase = $library; className = $class; name = $name })
    }
    foreach ($result in $run.SelectNodes('t:Results/t:UnitTestResult', $names)) {
        $old = $result.GetAttribute('testId')
        if (-not $old -or -not $ids.ContainsKey($old)) { Stop-File 'a result with no definition' }
        $kept = [ordered]@{ testId = $ids[$old]; testName = $tests[$old]; outcome = Get-Outcome $result }
        if ($result.HasAttribute('duration')) {
            $duration = [timespan]::Zero
            if (-not [timespan]::TryParse($result.GetAttribute('duration'), [Globalization.CultureInfo]::InvariantCulture, [ref]$duration)) { Stop-File 'a duration that cannot be read' }
            $kept.duration = $duration.ToString('hh\:mm\:ss\.fffffff')
        }
        foreach ($attribute in 'startTime', 'endTime') { if ($result.HasAttribute($attribute)) { $kept[$attribute] = Get-Time $result $attribute } }
        $null = Add-Element $results 'UnitTestResult' $kept
    }
    $end = Add-Element $root 'ResultSummary' @{ outcome = Get-Outcome $summary }
    $kept = [ordered]@{}
    foreach ($counter in $counters) {
        $value = 0
        if (-not [int]::TryParse($counts.GetAttribute($counter), [Globalization.NumberStyles]::None, [Globalization.CultureInfo]::InvariantCulture, [ref]$value)) { Stop-File 'a count that cannot be read' }
        $kept[$counter] = $value
    }
    $null = Add-Element $end 'Counters' $kept
    # Run messages are free text. What the readers look for is written again in fixed words (quality/watchdog.ps1).
    $messages = @(foreach ($text in $summary.SelectNodes('t:RunInfos/t:RunInfo/t:Text', $names)) {
            if ($text.InnerText -match "\AData collector 'Blame' message: The specified inactivity time of (?<time>[0-9]+(?:\.[0-9]+)? (?:minute|second)s?) has elapsed") {
                "Data collector 'Blame' message: The specified inactivity time of $($Matches['time']) has elapsed"
            }
            else {
                $words = @(
                    if ($text.InnerText -match '\btest run (was )?aborted\b') { 'The test run was aborted' }
                    if ($text.InnerText -match 'Test host process crashed') { 'Test host process crashed' })
                if ($words) { $words -join ': ' }
            }
        })
    if ($messages) {
        $infos = Add-Element $end 'RunInfos'
        foreach ($message in $messages) { (Add-Element (Add-Element $infos 'RunInfo') 'Text').InnerText = $message }
    }
    $target
}

# Cleanup must never inherit a caller's directory before this invocation creates its own.
$to = $null
try {
    $base = (Resolve-Path -LiteralPath $Results -ErrorAction SilentlyContinue)?.ProviderPath
    $files = @(if ($base) { Get-ChildItem -LiteralPath $base -Recurse -File -Filter *.trx | Sort-Object FullName })
    if (-not $files.Count) { Write-Host '::error title=Test results not published::no results file to publish.'; exit 1 }
    # Never -Force: a folder already there may hold anything, and everything in it would be uploaded.
    $to = (New-Item -ItemType Directory -Path $Out).FullName
    $published = 0
    $markers = @()
    $number = 0
    foreach ($file in $files) {
        $number++
        # A retry's results stay told apart (a folder of the runner's own naming is not).
        $folder = [IO.Path]::GetRelativePath($base, $file.FullName) -match '(?:\A|[\\/])retry-[^\\/]*[\\/]' ? (Join-Path $to 'retry-results') : $to
        try {
            for ($item = $file; $item -and $item.FullName -ne $base; $item = $item -is [IO.FileInfo] ? $item.Directory : $item.Parent) {
                if ($item.Attributes -band [IO.FileAttributes]::ReparsePoint) { Stop-File 'a linked file or folder' }
            }
            $document = Convert-Run $file
            $null = New-Item -ItemType Directory -Path $folder -Force
            $document.Save((Join-Path $folder "results-$number.trx"))
            $published++
        }
        catch {
            $why = $_.Exception -is [Refusal] ? $_.Exception.Message : 'unexpected content'
            Write-Host "::warning title=Test results not published::file $number of $($files.Count) not published: $why"
            $markers += Join-Path $to "not-published-$number.trx"
        }
    }
    if (-not $published) {
        Remove-Item -LiteralPath $to -Recurse -Force
        Write-Host '::error title=Test results not published::no results file passed the checks; nothing is uploaded.'
        exit 1
    }
    foreach ($marker in $markers) { [IO.File]::WriteAllText($marker, '<NotPublished />') }
    Write-Host "$published of $($files.Count) results files rebuilt for publishing."
    exit 0
}
catch {
    if ($to) { Remove-Item -LiteralPath $to -Recurse -Force -ErrorAction SilentlyContinue }
    Write-Host '::error title=Test results not published::staging failed; nothing is uploaded.'
    exit 1
}
