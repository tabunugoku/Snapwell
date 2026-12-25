<#
.SYNOPSIS
Starts Snapwell.Settings.exe with --smoke-test and reports whether every page opened.

.DESCRIPTION
Exit code 0: the app exited with code 0 within the timeout and wrote the completion line
"smoke test passed: pages=N" to stderr. The exit code alone is not enough: an executable without
--smoke-test support can ignore the argument and exit with 0.
Exit code 1: the app failed, or did not exit in time (it is then killed).
Exit code 2: the executable was not found.
Works on Windows PowerShell 5.1 and PowerShell 7.
Keep this file ASCII only (PowerShell 5.1 misreads BOM-less UTF-8).

.PARAMETER ExePath
Path to Snapwell.Settings.exe (published or built).

.PARAMETER TimeoutSeconds
Seconds to wait for the app to exit.
#>
[CmdletBinding()]
param(
    [Parameter(Mandatory = $true)][string]$ExePath,
    [ValidateRange(1, 3600)][int]$TimeoutSeconds = 30
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

if (-not (Test-Path -LiteralPath $ExePath -PathType Leaf)) {
    Write-Host ("Smoke test: executable not found: {0}" -f $ExePath)
    exit 2
}

$fullPath = (Resolve-Path -LiteralPath $ExePath).ProviderPath

# Process.Start instead of Start-Process: 5.1 can leave ExitCode empty with -PassThru.
# The app is a GUI executable, so its stderr is visible only when redirected.
$startInfo = New-Object System.Diagnostics.ProcessStartInfo
$startInfo.FileName = $fullPath
$startInfo.Arguments = '--smoke-test'
$startInfo.WorkingDirectory = Split-Path -Parent $fullPath
$startInfo.UseShellExecute = $false
$startInfo.RedirectStandardError = $true

Write-Host ("Smoke test: {0} --smoke-test (timeout {1} s)" -f $fullPath, $TimeoutSeconds)
$process = [System.Diagnostics.Process]::Start($startInfo)
try {
    $errorText = $process.StandardError.ReadToEndAsync()
    $exited = $process.WaitForExit($TimeoutSeconds * 1000)
    if (-not $exited) {
        # The process may exit between the timeout and Kill: it is still a timeout.
        try {
            $process.Kill()
        }
        catch {
            Write-Host ("Smoke test: kill failed: {0}" -f $_.Exception.Message)
        }

        if (-not $process.WaitForExit(5000)) {
            Write-Host 'Smoke test: the process did not stop within 5 s after Kill.'
        }
    }

    $output = ''
    if ($errorText.Wait(5000)) {
        $output = [string]$errorText.Result
    }

    if ($output) {
        Write-Host $output.TrimEnd()
    }

    if (-not $exited) {
        Write-Host ("Smoke test FAILED: no exit within {0} s; the process was killed." -f $TimeoutSeconds)
        exit 1
    }

    if ($process.ExitCode -ne 0) {
        Write-Host ("Smoke test FAILED: exit code {0}." -f $process.ExitCode)
        exit 1
    }

    if ($output -notmatch '(?m)^smoke test passed: pages=[1-9][0-9]*\r?$') {
        Write-Host 'Smoke test FAILED: exit code 0 but no completion line.'
        exit 1
    }
}
finally {
    $process.Dispose()
}

Write-Host 'Smoke test succeeded.'
exit 0
