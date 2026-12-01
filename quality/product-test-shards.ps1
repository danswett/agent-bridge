#Requires -Version 7
[CmdletBinding()]
param(
    [string]$Target,
    [int]$Shard,
    [int]$Of,
    [string]$Plan = (Join-Path $PSScriptRoot 'test-shards.json'),
    [string]$Filter = '',
    [string]$ResultsDirectory = 'TestResults',
    [string]$QualityDll = ([IO.Path]::Combine((Split-Path $PSScriptRoot), 'tools', 'AgentBridge.Quality', 'bin', 'Release', 'net10.0', 'agent-bridge-quality.dll')),
    [string]$JobFile
)
$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $false
. (Join-Path $PSScriptRoot 'product-test-retry.ps1')

if ($JobFile) {
    $job = Get-Content -LiteralPath $JobFile -Raw | ConvertFrom-Json
    if ($job.Windows) {
        $summary = $env:GITHUB_STEP_SUMMARY
        try {
            if ($summary) { $env:GITHUB_STEP_SUMMARY = Join-Path $job.Results 'summary.md' }
            $code = Invoke-ProductTestRetry -Target $job.Target -Filter $job.Filter -ResultsDirectory $job.Results
        }
        finally { $env:GITHUB_STEP_SUMMARY = $summary }
    } else {
        $argument = if ($job.Filter) { " --filter `"$($job.Filter)`"" } else { '' }
        $command = Add-DotnetCrashBlame "dotnet test `"$($job.Target)`" -c Release --no-build --nologo --blame-hang --blame-hang-timeout 5m --blame-hang-dump-type none --results-directory `"$($job.Results)`" --logger trx$argument"
        dotnet tool run dotnet-coverage collect --nologo -s build/coverage.settings.xml -f cobertura -o "$($job.Results)/coverage.cobertura.xml" $command | Out-Host
        $code = $LASTEXITCODE
    }
    $rows = @(Read-ProductTrx $job.Results -AllowEmpty)
    # VSTest lowercases TRX storage paths, including on Linux.
    if (-not $rows.Count -or @($rows | Where-Object { -not $_.Empty -and -not [string]::Equals($_.Assembly, $job.Assembly, [StringComparison]::OrdinalIgnoreCase) }).Count) {
        throw "Missing or unexpected TRX evidence for $($job.Assembly)."
    }
    exit $code
}

if (-not $Target -or $Of -lt 1 -or $Shard -lt 1 -or $Shard -gt $Of) { throw 'Target and a shard from 1 through Of are required.' }
dotnet $QualityDll shard-filter --plan $Plan --check --of $Of | Out-Host
if ($LASTEXITCODE) { throw 'The shard plan does not match the requested matrix.' }
$selection = Get-ProductTestSelection $Target
if (Test-Path -LiteralPath $ResultsDirectory) { throw 'A shard requires a fresh results directory.' }
$ResultsDirectory = [IO.Path]::GetFullPath($ResultsDirectory)
$scratch = Join-Path ([IO.Path]::GetTempPath()) "ab-product-shard-$([guid]::NewGuid().ToString('N'))"
New-Item -ItemType Directory $scratch | Out-Null
$running = [Collections.Generic.List[object]]::new()
$jobs = [Collections.Generic.List[object]]::new()
$failed = 0
try {
    foreach ($assembly in $selection.Projects.Keys | Sort-Object -CaseSensitive) {
        $choice = @(dotnet $QualityDll shard-filter --plan $Plan --project $assembly --shard $Shard --of $Of)
        if ($LASTEXITCODE -or $choice.Count -ne 1) { throw "Cannot choose shard $Shard of $Of for $assembly." }
        $choice = [string]$choice[0]
        if ($choice -ceq 'none') { Write-Host "$assembly has no tests in shard $Shard/$Of."; continue }
        if ($choice -cne 'all' -and $choice -cnotmatch '^FullyQualifiedName[!]?~.+') { throw "Invalid shard filter for $assembly." }
        $combined = if ($choice -ceq 'all') { $Filter } elseif ($Filter) { "($Filter)&($choice)" } else { $choice }
        $index = $jobs.Count
        $targetFile = Join-Path $scratch "$index.slnf"
        $relative = [IO.Path]::GetRelativePath((Split-Path $selection.Solution), $selection.Projects[$assembly])
        @{ solution = @{ path = $selection.Solution; projects = @($relative) } } | ConvertTo-Json -Depth 3 | Set-Content -LiteralPath $targetFile
        $spec = [ordered]@{
            Target = $targetFile; Filter = $combined; Assembly = $assembly; Windows = $IsWindows
            Results = Join-Path $ResultsDirectory "project-$index"
        }
        $file = Join-Path $scratch "$index.json"
        $spec | ConvertTo-Json | Set-Content -LiteralPath $file
        $jobs.Add([pscustomobject]@{ File = $file; Results = $spec.Results; Index = $index })
    }
    New-Item -ItemType Directory $ResultsDirectory | Out-Null
    @{ shard = $Shard; of = $Of; selectedProjects = @($selection.Projects.Keys); runningProjects = $jobs.Count } |
        ConvertTo-Json | Set-Content -LiteralPath (Join-Path $ResultsDirectory 'shard.json')
    $cap = Get-ProductTestCap
    # The matrix already splits hosted work four ways. Each project's xUnit host uses
    # the runner's cores; overlapping four hosts multiplies that budget again.
    $parallel = if ($cap) { $cap } else { 1 }
    $pending = [Collections.Generic.Queue[object]]::new()
    foreach ($job in $jobs) { $pending.Enqueue($job) }
    while ($pending.Count -or $running.Count) {
        while ($pending.Count -and $running.Count -lt $parallel) {
            $job = $pending.Dequeue()
            $out = Join-Path $scratch "$($job.Index).out"
            $err = Join-Path $scratch "$($job.Index).err"
            $process = Start-Process (Join-Path $PSHOME $(if ($IsWindows) { 'pwsh.exe' } else { 'pwsh' })) -ArgumentList @(
                '-NoProfile', '-NonInteractive', '-File', "`"$PSCommandPath`"", '-JobFile', "`"$($job.File)`""
            ) -WorkingDirectory $PWD.Path -RedirectStandardOutput $out -RedirectStandardError $err -PassThru
            $running.Add([pscustomobject]@{ Process = $process; Out = $out; Err = $err; Summary = (Join-Path $job.Results 'summary.md') })
            $null = $process.Handle
        }
        $null = $running[0].Process.WaitForExit(100)
        foreach ($item in @($running.ToArray())) {
            if (-not $item.Process.HasExited) { continue }
            $item.Process.WaitForExit()
            Get-Content -LiteralPath $item.Out | Out-Host
            Get-Content -LiteralPath $item.Err | Out-Host
            if ($env:GITHUB_STEP_SUMMARY -and (Test-Path -LiteralPath $item.Summary)) {
                Get-Content -LiteralPath $item.Summary | Add-Content -LiteralPath $env:GITHUB_STEP_SUMMARY
            }
            if ($item.Process.ExitCode -ne 0) { $failed++ }
            $item.Process.Dispose()
            [void]$running.Remove($item)
        }
    }
    $coverage = @($jobs | ForEach-Object {
        $path = Join-Path $_.Results 'coverage.cobertura.xml'
        if (-not (Test-Path -LiteralPath $path)) { throw "Missing shard coverage: $path" }
        $path
    })
    if ($coverage.Count) {
        dotnet tool run dotnet-coverage merge @coverage -f cobertura -o (Join-Path $ResultsDirectory 'coverage.cobertura.xml') | Out-Host
        if ($LASTEXITCODE) { throw 'Merging shard coverage failed.' }
        if (-not (Test-Path -LiteralPath (Join-Path $ResultsDirectory 'coverage.cobertura.xml'))) { throw 'Merging shard coverage produced no report.' }
    }
    if ($failed) { throw "$failed product test project(s) failed in shard $Shard/$Of." }
}
finally {
    foreach ($item in $running) {
        if (-not $item.Process.HasExited) { $item.Process.Kill($true) }
        $item.Process.WaitForExit()
        $item.Process.Dispose()
    }
    Remove-Item -LiteralPath $scratch -Recurse -Force
}
