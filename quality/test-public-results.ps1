#Requires -Version 7.4
# The test results a self-hosted runner may publish (quality/stage-test-results.ps1, quality/README.md §5): only
# allow-listed values survive. The sample below has a real file's shape with made-up values. Run by CiPublicResultsTests.
$ErrorActionPreference = 'Stop'
function Require([bool]$ok, [string]$message) { if (-not $ok) { throw $message } }
$stage = Join-Path $PSScriptRoot 'stage-test-results.ps1'
$scratch = Join-Path ([IO.Path]::GetTempPath()) "ab-public-results-$([guid]::NewGuid().ToString('N'))"
$identity = @{}
foreach ($name in 'COMPUTERNAME', 'USERNAME', 'USER', 'RUNNER_NAME') { $identity[$name] = [Environment]::GetEnvironmentVariable($name) }
$env:COMPUTERNAME = 'ZEBRABOX'; $env:USERNAME = 'quagga'; $env:USER = 'quokka'; $env:RUNNER_NAME = 'okapi'

# Joined here so no secret scanner takes the made-up value for a key.
$token = 'gh' + 'p_' + ('Zz9' * 12)
$folder = 'C:\Users\quagga\work\checkout\tests\Fake.Hooks.Tests\bin\Release\net10.0'
$blame = "Data collector 'Blame' message: The specified inactivity time of 5 minutes has elapsed. Collecting hang dumps from testhost and its child processes."
$ids = '11111111-2222-3333-4444-555555555555', '66666666-7777-8888-9999-000000000000'
$sample = @"
<?xml version="1.0" encoding="utf-8"?>
<TestRun id="aaaaaaaa-bbbb-cccc-dddd-eeeeeeeeeeee" name="quagga@ZEBRABOX 2026-01-02 03:04:05" runUser="ZEBRABOX\quagga" xmlns="http://microsoft.com/schemas/VisualStudio/TeamTest/2010">
  <Times creation="2026-01-02T03:04:05.0000000-08:00" queuing="2026-01-02T03:04:05.0000000-08:00" start="2026-01-02T03:04:05.0000000-08:00" finish="2026-01-02T03:10:05.0000000-08:00" />
  <TestSettings name="default" id="bbbbbbbb-bbbb-cccc-dddd-eeeeeeeeeeee"><Deployment runDeploymentRoot="quagga_ZEBRABOX_2026-01-02_03_04_05" /></TestSettings>
  <Results>
    <UnitTestResult executionId="cccccccc-bbbb-cccc-dddd-eeeeeeeeeeee" testId="$($ids[0])" testName="Fake.Hooks.Tests.ClientTests.Only_an_exact_answer_counts(reply: &quot;$token&quot;, path: &quot;C:\Users\quagga\secretive&quot;)" computerName="ZEBRABOX" duration="00:00:01.5000000" startTime="2026-01-02T03:04:06.0000000-08:00" endTime="2026-01-02T03:04:07.5000000-08:00" outcome="Failed" relativeResultsDirectory="cccccccc">
      <Output><StdOut>read $folder\secretive.txt on ZEBRABOX</StdOut><ErrorInfo><Message>quagga could not open $folder</Message><StackTrace>at Fake in $folder\x.cs:line 3</StackTrace></ErrorInfo></Output>
    </UnitTestResult>
    <UnitTestResult testId="$($ids[1])" testName="Fake.Hooks.Tests.Outer+Inner.Skipped" computerName="ZEBRABOX" outcome="NotExecuted" />
  </Results>
  <TestDefinitions>
    <UnitTest name="Fake.Hooks.Tests.ClientTests.Only_an_exact_answer_counts(reply: &quot;$token&quot;)" storage="$($folder.ToLowerInvariant())\fake.hooks.tests.dll" id="$($ids[0])">
      <Execution id="cccccccc-bbbb-cccc-dddd-eeeeeeeeeeee" />
      <TestMethod codeBase="$folder\Fake.Hooks.Tests.dll" adapterTypeName="executor://xunit/VsTestRunner2/netcoreapp" className="Fake.Hooks.Tests.ClientTests" name="Only_an_exact_answer_counts" />
    </UnitTest>
    <UnitTest name="Fake.Hooks.Tests.Outer+Inner.Skipped" storage="$folder\fake.hooks.tests.dll" id="$($ids[1])">
      <TestMethod codeBase="$folder\Fake.Hooks.Tests.dll" className="Fake.Hooks.Tests.Outer+Inner" name="Skipped" />
    </UnitTest>
  </TestDefinitions>
  <TestEntries><TestEntry testId="$($ids[0])" executionId="cccccccc-bbbb-cccc-dddd-eeeeeeeeeeee" testListId="dddddddd-bbbb-cccc-dddd-eeeeeeeeeeee" /></TestEntries>
  <ResultSummary outcome="Failed">
    <Counters total="2" executed="1" passed="0" failed="1" error="0" timeout="0" aborted="0" inconclusive="0" passedButRunAborted="0" notRunnable="0" notExecuted="0" disconnected="0" warning="0" completed="0" inProgress="0" pending="0" />
    <Output><StdOut>Results File: $folder\quagga_ZEBRABOX.trx</StdOut></Output>
    <RunInfos>
      <RunInfo computerName="ZEBRABOX" outcome="Error" timestamp="2026-01-02T03:10:00.0000000-08:00"><Text>$blame</Text></RunInfo>
      <RunInfo computerName="ZEBRABOX" outcome="Error" timestamp="2026-01-02T03:10:01.0000000-08:00"><Text>The active test run was aborted. Reason: Test host process crashed : at $folder</Text></RunInfo>
      <RunInfo computerName="ZEBRABOX" outcome="Warning" timestamp="2026-01-02T03:10:02.0000000-08:00"><Text>quagga on ZEBRABOX wrote $folder $token</Text></RunInfo>
    </RunInfos>
    <CollectorDataEntries><Collector agentName="ZEBRABOX" uri="datacollector://microsoft/TestPlatform/Extensions/Blame/v1" collectorDisplayName="Blame"><UriAttachments><UriAttachment><A href="ZEBRABOX\Sequence_1.xml" /></UriAttachment></UriAttachments></Collector></CollectorDataEntries>
  </ResultSummary>
</TestRun>
"@
# Nothing of the sample's identity, folders, arguments or free text may survive.
$private = 'zebrabox|quagga|quokka|okapi|secretive|checkout|Users|work|\\|ghp_|Zz9|computerName|runUser|StdOut|StackTrace|-08:00'

function Invoke-Stage([System.Collections.IDictionary]$Files) {
    $case = Join-Path $scratch ([guid]::NewGuid().ToString('N'))
    New-Item -ItemType Directory (Join-Path $case 'results') -Force | Out-Null
    foreach ($file in $Files.GetEnumerator()) {
        $path = Join-Path $case 'results' $file.Key
        New-Item -ItemType Directory (Split-Path $path) -Force | Out-Null
        [IO.File]::WriteAllText($path, $file.Value)
    }
    $out = Join-Path $case 'out'
    $said = @(& pwsh -NoProfile -NonInteractive -File $stage -Results (Join-Path $case 'results') -Out $out 2>&1) -join "`n"
    [pscustomobject]@{ Code = $LASTEXITCODE; Said = $said; Out = $out; Files = @(Get-ChildItem -LiteralPath $out -Recurse -File -ErrorAction SilentlyContinue) }
}

try {
    $driver = Join-Path $scratch 'inherited-output.ps1'
    $inputResults = Join-Path $scratch 'inherited-results'
    New-Item -ItemType Directory $inputResults -Force | Out-Null
    [IO.File]::WriteAllText((Join-Path $inputResults 'run.trx'), $sample)
    [IO.File]::WriteAllText($driver, @'
param($Stage, $Results, $Out, $CallerFolder)
$to = $CallerFolder
& $Stage -Results $Results -Out $Out
exit $LASTEXITCODE
'@)
    foreach ($sameFolder in $true, $false) {
        $callerFolder = Join-Path $scratch "caller-$sameFolder"
        $existingOutput = $sameFolder ? $callerFolder : (Join-Path $scratch 'other-output')
        New-Item -ItemType Directory $callerFolder -Force | Out-Null
        $sentinel = Join-Path $callerFolder 'keep.txt'
        [IO.File]::WriteAllText($sentinel, 'caller-owned')
        New-Item -ItemType Directory $existingOutput -Force | Out-Null
        $said = @(& pwsh -NoProfile -NonInteractive -File $driver -Stage $stage -Results $inputResults -Out $existingOutput -CallerFolder $callerFolder 2>&1) -join "`n"
        Require ($LASTEXITCODE -eq 1 -and $said.Contains('staging failed; nothing is uploaded.')) "An output collision must fail explicitly: $said"
        Require ((Test-Path -LiteralPath $sentinel) -and [IO.File]::ReadAllText($sentinel) -ceq 'caller-owned') 'A failure before staging owns an output must preserve the caller''s $to folder and contents.'
        Require (Test-Path -LiteralPath $existingOutput) 'The pre-existing output folder must be left alone.'
    }

    $r = Invoke-Stage ([ordered]@{ 'quagga_ZEBRABOX_1.trx' = $sample; 'retry-Fake.Hooks.Tests/quagga_ZEBRABOX_2.trx' = $sample })
    Require ($r.Code -eq 0 -and $r.Files.Count -eq 2) "A real-shape file must be rebuilt. Exit $($r.Code): $($r.Said)"
    $names = @($r.Files | ForEach-Object { [IO.Path]::GetRelativePath($r.Out, $_.FullName).Replace('\', '/') } | Sort-Object)
    Require (($names -join ' ') -cmatch '\Aresults-\d\.trx retry-results/results-\d\.trx\z') "Output names must be our own, retries still marked: $names"
    Require ($r.Said -notmatch $private) "The step's output is public too: $($r.Said)"
    $text = Get-Content -Raw -LiteralPath $r.Files[0].FullName
    Require ($text -notmatch $private) "Private text survived: $([regex]::Match($text, $private).Value)"
    $run = ([xml]$text).TestRun
    $rows = @($run.Results.UnitTestResult)
    Require ($rows.Count -eq 2 -and $rows[0].testName -ceq 'Fake.Hooks.Tests.ClientTests.Only_an_exact_answer_counts') 'A test is named class.method, without arguments.'
    Require ($rows[0].outcome -ceq 'Failed' -and $rows[0].duration -ceq '00:00:01.5000000') 'Outcome and duration must be kept.'
    Require ($text.Contains('startTime="2026-01-02T11:04:06.0000000+00:00"')) 'Times must be kept, in UTC.'
    Require ($rows[1].outcome -ceq 'NotExecuted' -and -not $rows[1].HasAttribute('duration')) 'A skipped test has no duration to keep.'
    $unit = @($run.TestDefinitions.UnitTest)[0]
    Require ($unit.id -ceq $rows[0].testId -and $unit.id -cne $ids[0]) 'Results still join their definitions, under new ids.'
    Require ($unit.TestMethod.codeBase -ceq 'Fake.Hooks.Tests.dll' -and $unit.storage -ceq 'fake.hooks.tests.dll') 'Only the assembly''s file name is kept.'
    Require ($unit.TestMethod.className -ceq 'Fake.Hooks.Tests.ClientTests' -and $unit.TestMethod.name -ceq 'Only_an_exact_answer_counts') 'Class and method must be kept.'
    Require ($run.ResultSummary.outcome -ceq 'Failed' -and $run.ResultSummary.Counters.total -ceq '2') 'The summary must be kept.'
    $messages = @($run.ResultSummary.RunInfos.RunInfo.Text)
    Require (($messages -join '|') -ceq "Data collector 'Blame' message: The specified inactivity time of 5 minutes has elapsed|The test run was aborted: Test host process crashed") "Only fixed run messages may be written: $($messages -join '|')"

    $r = Invoke-Stage ([ordered]@{
        'project-0/run.trx' = $sample; 'project-0/retry-Fake.Hooks.Tests/run.trx' = $sample
        'project-0/not-retry-Fake.Hooks.Tests/run.trx' = $sample; 'project-0/retry-Fake.Hooks.Tests.trx' = $sample
    })
    Require ($r.Code -eq 0 -and $r.Files.Count -eq 4) "Nested project results must be rebuilt. Exit $($r.Code): $($r.Said)"
    $retries = @($r.Files | Where-Object { $_.Directory.Name -ceq 'retry-results' })
    Require ($retries.Count -eq 1) 'Only a retry directory component marks a nested result as a retry, not a filename or part of another directory name.'

    function Edit-Sample([string]$Old, [string]$New) {
        Require $sample.Contains($Old) "The sample no longer holds: $Old"
        $sample.Replace($Old, $New)
    }
    $skipped = 'name="Skipped" />'
    # Each case: the reason the step must give, then the file.
    $bad = [ordered]@{
        'an empty file' = 'empty', ''
        'a truncated file' = 'not readable XML', $sample.Substring(0, $sample.Length - 40)
        'a file that is not XML' = 'not readable XML', 'C:\Users\quagga'
        'a document type' = 'not readable XML', (Edit-Sample '<TestRun ' "<!DOCTYPE TestRun [<!ENTITY x `"y`">]>`n<TestRun ")
        'another root' = 'not a TRX document', (Edit-Sample '<TestRun ' '<Report ').Replace('</TestRun>', '</Report>')
        'a root in another namespace' = 'not a TRX document', (Edit-Sample '<TestRun ' '<o:TestRun xmlns:o="urn:other" ').Replace('</TestRun>', '</o:TestRun>')
        'no summary' = 'no result summary or times', ($sample -replace '(?s)<ResultSummary.*</ResultSummary>', '')
        'no times' = 'no result summary or times', ($sample -replace '<Times [^>]*/>', '')
        'an unknown outcome' = 'an unknown outcome', (Edit-Sample 'outcome="NotExecuted"' 'outcome="ZEBRABOX"')
        'an unknown summary outcome' = 'an unknown outcome', (Edit-Sample '<ResultSummary outcome="Failed">' '<ResultSummary outcome="quagga">')
        'a counter that is not a number' = 'a count that cannot be read', (Edit-Sample 'total="2"' 'total="quagga"')
        'a missing counter' = 'a count that cannot be read', (Edit-Sample ' pending="0"' '')
        'a duration that is not one' = 'a duration that cannot be read', (Edit-Sample 'duration="00:00:01.5000000"' 'duration="quagga"')
        'a time that is not one' = 'a time that cannot be read', (Edit-Sample 'endTime="2026-01-02T03:04:07.5000000-08:00"' 'endTime="quagga"')
        'a result with no definition' = 'a result with no definition', (Edit-Sample "<UnitTestResult testId=`"$($ids[1])`"" '<UnitTestResult testId="quagga"')
        'a definition twice' = 'a test definition without one id and method', ($sample -replace '(?s)(<UnitTest name="Fake\.Hooks\.Tests\.Outer.*?</UnitTest>)', '$1$1')
        'a definition without a method' = 'a test definition without one id and method', ($sample -replace '<TestMethod [^>]*Outer[^>]*/>', '')
        'a class that is a path' = 'a class name is not in the expected form', (Edit-Sample 'className="Fake.Hooks.Tests.ClientTests"' "className=`"$folder`"")
        'a method with arguments' = 'a method name is not in the expected form', (Edit-Sample $skipped 'name="Skipped(quagga)" />')
        'a class holding the machine name' = 'a class name holds a machine or user name', $sample.Replace('Outer+Inner', 'On_zebrabox')
        'a method holding the user name' = 'a method name holds a machine or user name', (Edit-Sample $skipped 'name="By_Quagga" />')
        'a method holding the shell user name' = 'a method name holds a machine or user name', (Edit-Sample $skipped 'name="By_quokka" />')
        'a method holding the runner name' = 'a method name holds a machine or user name', (Edit-Sample $skipped 'name="In_okapi" />')
        'a method holding a numbered VM' = 'a method name holds a machine or user name', (Edit-Sample $skipped "name=`"On_$('v' + 'm3')`" />")
        'an assembly holding the user name' = 'an assembly name holds a machine or user name', $sample.Replace('\Fake.Hooks.Tests.dll"', '\Fake.quagga.dll"')
        'an assembly that is not a library name' = 'an assembly name is not in the expected form', $sample.Replace('\Fake.Hooks.Tests.dll"', '\Fake Hooks"')
    }
    foreach ($case in $bad.GetEnumerator()) {
        $why, $content = $case.Value
        Require ($content -cne $sample) "$($case.Key): the case must differ from the sample."
        $r = Invoke-Stage @{ 'quagga_ZEBRABOX.trx' = $content }
        Require ($r.Code -eq 1 -and -not (Test-Path -LiteralPath $r.Out)) "$($case.Key) must publish nothing. Exit $($r.Code): $($r.Said)"
        Require ($r.Said.Contains("file 1 of 1 not published: $why")) "$($case.Key): the step must say why: $($r.Said)"
        Require ($r.Said -notmatch $private) "$($case.Key): the output repeated a value: $($r.Said)"
    }
    # A link can lead anywhere. Making one needs a right some Windows accounts lack; hosted runners have it.
    $linked = Join-Path $scratch 'linked'
    New-Item -ItemType Directory (Join-Path $linked 'results') -Force | Out-Null
    [IO.File]::WriteAllText((Join-Path $linked 'elsewhere.xml'), $sample)
    $link = try { New-Item -ItemType SymbolicLink -Path (Join-Path $linked 'results' 'a.trx') -Target (Join-Path $linked 'elsewhere.xml') } catch { $null }
    if ($link) {
        $said = @(& pwsh -NoProfile -NonInteractive -File $stage -Results (Join-Path $linked 'results') -Out (Join-Path $linked 'out')) -join "`n"
        Require ($LASTEXITCODE -eq 1 -and $said.Contains('not published: a linked file or folder')) "A linked file must be refused: $said"
    }
    else { Write-Host 'NOT RUN: this account cannot make a symbolic link, so the linked-file case was skipped.' }
    # One bad file costs that file alone, and leaves a marker no reader can take for a measured host.
    $r = Invoke-Stage ([ordered]@{ 'a.trx' = $sample; 'b.trx' = '' })
    Require ($r.Code -eq 0 -and $r.Said -match '::warning.*file 2 of 2 not published: empty') "The good file is published and the other named: $($r.Said)"
    Require ((@($r.Files.Name | Sort-Object) -join ' ') -ceq 'not-published-2.trx results-1.trx') "Unexpected files: $($r.Files.Name)"
    Require ((Get-Content -Raw -LiteralPath (Join-Path $r.Out 'not-published-2.trx')).Trim() -ceq '<NotPublished />') 'The marker holds nothing.'
    $r = Invoke-Stage @{}
    Require ($r.Code -eq 1 -and -not (Test-Path -LiteralPath $r.Out) -and $r.Said -match 'no results file') "No file at all publishes nothing and says so: $($r.Said)"
    # An output folder already there may hold anything: refuse it.
    $used = Join-Path $scratch 'used'
    New-Item -ItemType Directory $used, (Join-Path $scratch 'one') | Out-Null
    [IO.File]::WriteAllText((Join-Path $scratch 'one' 'a.trx'), $sample)
    [IO.File]::WriteAllText((Join-Path $used 'left.txt'), 'x')
    & pwsh -NoProfile -NonInteractive -File $stage -Results (Join-Path $scratch 'one') -Out $used *> $null
    Require ($LASTEXITCODE -eq 1 -and @(Get-ChildItem -LiteralPath $used).Count -eq 1) 'An existing output folder must be refused and left alone.'
    $to = Join-Path $scratch 'caller-owned'
    New-Item -ItemType Directory $to | Out-Null
    $sentinel = Join-Path $to 'keep.txt'
    [IO.File]::WriteAllText($sentinel, 'caller data')
    & $stage -Results (Join-Path $scratch 'one') -Out $used *> $null
    Require ($LASTEXITCODE -eq 1) 'An in-process staging failure must remain a failure.'
    Require ((Test-Path -LiteralPath $sentinel) -and [IO.File]::ReadAllText($sentinel) -ceq 'caller data') 'A staging failure before output creation must leave the caller-owned directory alone.'
    Require ((Get-Content -Raw -LiteralPath (Join-Path $used 'left.txt')) -ceq 'x') 'Refused output must remain untouched in process too.'
    & (Join-Path $PSScriptRoot 'test-ci-diagnostics.ps1') -Trx $sample
    Write-Host 'PASS: published test results carry class, method, outcome and times only, and refuse what they cannot check.'
}
finally {
    foreach ($name in $identity.Keys) { [Environment]::SetEnvironmentVariable($name, $identity[$name]) }
    Remove-Item -LiteralPath $scratch -Recurse -Force -ErrorAction SilentlyContinue
}
