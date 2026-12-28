Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

$repoRoot = Resolve-Path (Join-Path $PSScriptRoot '..\..')

$exportArtifactsProject = Join-Path $repoRoot 'IntelligenceX.Chat\IntelligenceX.Chat.ExportArtifacts\IntelligenceX.Chat.ExportArtifacts.csproj'
$chatTestsProject = Join-Path $repoRoot 'IntelligenceX.Chat\IntelligenceX.Chat.Tests\IntelligenceX.Chat.Tests.csproj'

$packageModeProperty = '-p:UseLocalOfficeImoCheckout=false'
Write-Output 'Running OfficeIMO markdown package-mode gate...'

function Invoke-DotNet {
    param(
        [Parameter(Mandatory)]
        [string[]] $Arguments
    )

    & dotnet @Arguments
    if ($LASTEXITCODE -ne 0) {
        throw "dotnet $($Arguments -join ' ') failed with exit code $LASTEXITCODE."
    }
}

function Assert-PackageMode($projectPath) {
    $effectiveMode = (& dotnet msbuild $projectPath -nologo -getProperty:UseLocalOfficeImoCheckout $packageModeProperty | Select-Object -Last 1).Trim()
    if ($LASTEXITCODE -ne 0) {
        throw "dotnet msbuild property lookup failed for $projectPath with exit code $LASTEXITCODE."
    }

    if ($effectiveMode -ne 'false') {
        throw "Expected UseLocalOfficeImoCheckout=false for $projectPath but got '$effectiveMode'."
    }
}

Assert-PackageMode -projectPath $exportArtifactsProject
Assert-PackageMode -projectPath $chatTestsProject

Invoke-DotNet -Arguments @('restore', $exportArtifactsProject, $packageModeProperty, '--force-evaluate')
Invoke-DotNet -Arguments @('restore', $chatTestsProject, $packageModeProperty, '--force-evaluate')
Invoke-DotNet -Arguments @('build', $exportArtifactsProject, $packageModeProperty, '--configuration', 'Release', '--no-restore')
Invoke-DotNet -Arguments @('build', $chatTestsProject, $packageModeProperty, '--configuration', 'Release', '--no-restore')
