<#
.SYNOPSIS
Runs the same build, test and format checks as .github/workflows/ci.yml.

.DESCRIPTION
Builds src/Snapwell.App and src/Snapwell.Settings for win-x64 and win-arm64,
runs dotnet test, then dotnet format --verify-no-changes.
Works on Windows PowerShell 5.1 and PowerShell 7.
Keep this file ASCII only (PowerShell 5.1 misreads BOM-less UTF-8).

.PARAMETER Restore
Run dotnet restore Snapwell.sln first (needed in a fresh worktree).

.PARAMETER SkipTests
Skip dotnet test.

.PARAMETER SkipFormat
Skip dotnet format.

.PARAMETER SmokeTestExe
Path to a Snapwell.Settings.exe. When given, run tools/smoke-test-settings.ps1 against it last.
It is not built here: pass a published (or built) executable.
#>
[CmdletBinding()]
param(
    [switch]$Restore,
    [switch]$SkipTests,
    [switch]$SkipFormat,
    [string]$SmokeTestExe
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

$RepoRoot = Split-Path -Parent $PSScriptRoot

# Make a relative path absolute before Push-Location changes what it means.
if ($SmokeTestExe) {
    $SmokeTestExe = $ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($SmokeTestExe)
}

# Run one dotnet command, print it with the elapsed time, and stop on the first failure.
function Invoke-Step {
    param(
        [Parameter(Mandatory = $true)][string]$Title,
        [Parameter(Mandatory = $true)][string[]]$Arguments
    )

    Write-Host ''
    Write-Host ("==> {0}" -f $Title)
    Write-Host ("    dotnet {0}" -f ($Arguments -join ' '))

    # Judge success only by the exit code: stderr output must not become a terminating error.
    # Function scope, so these revert when Invoke-Step returns.
    $ErrorActionPreference = 'Continue'
    $PSNativeCommandUseErrorActionPreference = $false

    $stopwatch = [System.Diagnostics.Stopwatch]::StartNew()
    & dotnet @Arguments
    $exitCode = $LASTEXITCODE
    $stopwatch.Stop()

    Write-Host ("    elapsed: {0:N1} s" -f $stopwatch.Elapsed.TotalSeconds)

    if ($exitCode -ne 0) {
        Write-Error ("Step failed (exit code {0}): {1}" -f $exitCode, $Title) -ErrorAction Continue
        exit $exitCode
    }
}

$total = [System.Diagnostics.Stopwatch]::StartNew()

Push-Location $RepoRoot
try {
    if ($Restore) {
        Invoke-Step 'Restore' @('restore', 'Snapwell.sln')
    }

    Invoke-Step 'Build App (win-x64)' @(
        'build', 'src/Snapwell.App/Snapwell.App.csproj', '-c', 'Release', '-r', 'win-x64', '--no-restore')
    Invoke-Step 'Build App (win-arm64)' @(
        'build', 'src/Snapwell.App/Snapwell.App.csproj', '-c', 'Release', '-r', 'win-arm64', '--no-restore')
    Invoke-Step 'Build Settings (win-x64)' @(
        'build', 'src/Snapwell.Settings/Snapwell.Settings.csproj', '-c', 'Release', '-r', 'win-x64', '--no-restore')
    Invoke-Step 'Build Settings (win-arm64)' @(
        'build', 'src/Snapwell.Settings/Snapwell.Settings.csproj', '-c', 'Release', '-r', 'win-arm64', '--no-restore')

    if (-not $SkipTests) {
        Invoke-Step 'Test' @(
            'test', 'Snapwell.sln', '-c', 'Release', '--no-restore', '--', 'xUnit.ParallelizeTestCollections=false')
    }

    if (-not $SkipFormat) {
        Invoke-Step 'Format check' @('format', 'Snapwell.sln', '--verify-no-changes', '--no-restore')
    }

    if ($SmokeTestExe) {
        Write-Host ''
        Write-Host '==> Smoke test (Settings)'
        & (Join-Path $PSScriptRoot 'smoke-test-settings.ps1') -ExePath $SmokeTestExe
        if ($LASTEXITCODE -ne 0) {
            exit $LASTEXITCODE
        }
    }

    $total.Stop()
    Write-Host ''
    Write-Host ("All steps succeeded. Total: {0:N1} s" -f $total.Elapsed.TotalSeconds)
    Write-Host 'Reminder: if you changed WinUI XAML, launch Snapwell.Settings.exe and confirm it opens.'
}
finally {
    Pop-Location
}
