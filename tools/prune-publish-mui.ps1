<#
.SYNOPSIS
Removes .mui language resources that Snapwell does not ship from a publish folder.

.DESCRIPTION
The self-contained Windows App SDK publish output has .mui files for many languages, one folder
per language. This script deletes the .mui files whose folder name is not in KeepLanguages, then
removes the language folders that became empty. Nothing else is touched: files directly in
PublishDir and files with another extension are never deleted.
Works on Windows PowerShell 5.1 and PowerShell 7.
Keep this file ASCII only (PowerShell 5.1 misreads BOM-less UTF-8).

.PARAMETER PublishDir
The publish output folder.

.PARAMETER KeepLanguages
Language folder names to keep (case-insensitive).
#>
[CmdletBinding()]
param(
    [Parameter(Mandatory = $true)][string]$PublishDir,
    [string[]]$KeepLanguages = @('en-US', 'ja-JP', 'zh-CN', 'zh-TW', 'zh-Hans', 'zh-Hant')
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

if (-not (Test-Path -LiteralPath $PublishDir -PathType Container)) {
    Write-Host ("Publish folder not found: {0}" -f $PublishDir)
    exit 1
}

$removed = 0
$kept = 0
$bytes = 0L

# Junctions and symbolic links are never followed: they may point outside PublishDir.
# Get-ChildItem -Recurse is not used because Windows PowerShell 5.1 follows them.
function Get-RealSubdirectory([string]$Path) {
    Get-ChildItem -LiteralPath $Path -Directory -Force |
        Where-Object { -not ($_.Attributes -band [System.IO.FileAttributes]::ReparsePoint) }
}

$pending = New-Object System.Collections.Queue
foreach ($child in @(Get-RealSubdirectory $PublishDir)) {
    $pending.Enqueue($child)
}

while ($pending.Count -gt 0) {
    $directory = $pending.Dequeue()
    foreach ($child in @(Get-RealSubdirectory $directory.FullName)) {
        $pending.Enqueue($child)
    }

    $files = @(Get-ChildItem -LiteralPath $directory.FullName -File -Force |
            Where-Object { $_.Extension -eq '.mui' })
    if ($files.Count -eq 0) {
        continue
    }

    # The language is the name of the folder that directly holds the file.
    if ($KeepLanguages -contains $directory.Name) {
        $kept += $files.Count
        continue
    }

    foreach ($file in $files) {
        $bytes += $file.Length
        $removed++
        Remove-Item -LiteralPath $file.FullName -Force
    }

    if (@(Get-ChildItem -LiteralPath $directory.FullName -Force).Count -eq 0) {
        Remove-Item -LiteralPath $directory.FullName -Force
    }
}

Write-Host ("Pruned .mui: removed={0} kept={1} removed_bytes={2}" -f $removed, $kept, $bytes)
exit 0
