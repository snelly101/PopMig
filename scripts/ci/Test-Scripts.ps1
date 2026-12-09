#Requires -Version 5.1
<#
.SYNOPSIS
    Parses every PowerShell script of the kit with the PowerShell that runs this file and reads its help.
.DESCRIPTION
    Run it under Windows PowerShell 5.1 (powershell.exe), which is what NinjaOne and a default Windows
    installation use. Exit code 0 when every script parses; 1 otherwise.
#>
[CmdletBinding()]
param()
Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
$root = (Resolve-Path (Join-Path $PSScriptRoot '..\..')).Path
$bad = 0
$files = @(Get-ChildItem -Path (Join-Path $root 'deploy'), (Join-Path $root 'scripts') -Recurse -Filter '*.ps1' -File)
foreach ($file in $files) {
    $tokens = $null; $errors = $null
    [void][System.Management.Automation.Language.Parser]::ParseFile($file.FullName, [ref]$tokens, [ref]$errors)
    foreach ($e in @($errors)) {
        $bad++
        Write-Host ("::error file={0},line={1}::{2}" -f $file.Name, $e.Extent.StartLineNumber, $e.Message)
    }
    $synopsis = ''
    try { $synopsis = ([string](Get-Help -Name $file.FullName -ErrorAction Stop).Synopsis).Trim() }
    catch { $bad++; Write-Host ("::error file={0}::Get-Help failed: {1}" -f $file.Name, $_.Exception.Message) }
    Write-Host ("{0,-28} parsed by PowerShell {1}; help: {2}" -f $file.Name, $PSVersionTable.PSVersion, $synopsis)
}
Write-Host "$($files.Count) script(s), $bad problem(s)"
if ($bad -gt 0) { exit 1 }
exit 0
