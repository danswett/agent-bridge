# Scan the existing publish folder and enrich that same SBOM with its distribution licences.
#Requires -Version 7
[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$Publish,
    [Parameter(Mandatory)][string]$Version,
    [Parameter(Mandatory)][string]$Runtime,
    [Parameter(Mandatory)][string]$Out
)
$ErrorActionPreference = 'Stop'
New-Item -ItemType Directory -Force $Out | Out-Null
$sbom = Join-Path $Out "agent-bridge-windows-$Runtime-$Version.cdx.json"
trivy fs --format cyclonedx --output $sbom $Publish
if ($LASTEXITCODE) { exit $LASTEXITCODE }
. (Join-Path $PSScriptRoot 'app-notices.ps1')
Add-AppSbomLicences -Publish $Publish -Version $Version -Runtime $Runtime -Sbom $sbom
