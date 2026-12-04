#Requires -Version 7.4
. (Join-Path $PSScriptRoot '../../../build/app-signing.ps1')

function Assert-QualityTool([string]$Directory, [string]$Commit, [string]$SignerEku) {
    Assert-AppSignerEku $SignerEku
    $files = @(Get-ChildItem -LiteralPath $Directory -Force -Recurse)
    if ($files.Count -ne 2 -or @($files | Where-Object Name -CIn @('agent-bridge-quality.exe', 'SHA256')).Count -ne 2) {
        throw 'Quality artifact must contain only the executable and SHA256.'
    }
    $exe = Join-Path $Directory 'agent-bridge-quality.exe'
    $expected = (Get-Content -LiteralPath (Join-Path $Directory 'SHA256') -Raw).Trim()
    if ($expected -cnotmatch '^[0-9a-f]{64}$' -or (Get-FileHash -LiteralPath $exe -Algorithm SHA256).Hash -ine $expected) {
        throw 'Quality SHA256 verification failed.'
    }
    $problem = Get-AppSignatureProblem $exe 'Quality' $SignerEku -Owned
    if ($problem) { throw $problem }
    # The PE version resource is inside Authenticode's signed content, unlike a sidecar manifest.
    if ((Get-Item -LiteralPath $exe).VersionInfo.ProductVersion -cne "0.1.0+$Commit") {
        throw 'Quality executable was not built from the requested commit.'
    }
}

function Get-QualityTool([string]$Repository, [string]$Commit, [string]$SignerEku, [string]$AllowBuild) {
    $ErrorActionPreference = 'Stop'
    $PSNativeCommandUseErrorActionPreference = $true
    if ($env:RUNNER_OS -ne 'Windows' -or $env:RUNNER_ARCH -ne 'X64') { throw 'Quality delivery requires Windows X64.' }
    if ($Commit -cnotmatch '^[0-9a-f]{40}$' -or $Repository -notmatch '^[\w.-]+/[\w.-]+$' -or $AllowBuild -cnotin @('true', 'false')) {
        throw 'Invalid Quality delivery input.'
    }
    $directory = Join-Path $env:RUNNER_TEMP ("quality-" + [guid]::NewGuid())
    New-Item -ItemType Directory -Path $directory | Out-Null
    try {
        $name = "quality-win-x64-$Commit"
        $artifacts = gh api "repos/$Repository/actions/artifacts?name=$name&per_page=100" | ConvertFrom-Json
        $artifact = $artifacts.artifacts | Where-Object { !$_.expired -and $_.name -ceq $name -and
            $_.workflow_run.head_sha -ceq $Commit -and $_.workflow_run.head_branch -ceq 'main' } |
            Sort-Object id -Descending | Select-Object -First 1
        if (!$artifact) { throw 'No signed Quality artifact for this commit.' }
        $run = gh api "repos/$Repository/actions/runs/$($artifact.workflow_run.id)" | ConvertFrom-Json
        if ($run.path -cne '.github/workflows/quality-tool.yml' -or $run.event -cne 'push' -or $run.head_sha -cne $Commit) {
            throw 'Quality artifact did not come from the main delivery workflow.'
        }
        $archive = Join-Path $directory 'tool.zip'
        gh api "repos/$Repository/actions/artifacts/$($artifact.id)/zip" > $archive
        $payload = Join-Path $directory 'payload'
        Expand-Archive -LiteralPath $archive -DestinationPath $payload
        Assert-QualityTool $payload $Commit $SignerEku
    } catch {
        Write-Warning 'Signed Quality artifact missing or verification failed.'
        if ($AllowBuild -eq 'false') { throw 'Quality source fallback is forbidden by this caller.' }
        Write-Warning 'Building Quality from the exact requested source commit instead.'
        return
    }
    "directory=$payload" >> $env:GITHUB_OUTPUT
    $payload >> $env:GITHUB_PATH
}
