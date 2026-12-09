#Requires -Version 5.1
<#
.SYNOPSIS
    Runs every test project that was already built, keeps going after a failure, and reports each failed test.
.DESCRIPTION
    For the Windows validation workflow: unlike scripts\build.ps1, which stops at the first failing project,
    this runs them all so one run shows everything. Exit code 0 when all pass; 1 otherwise.
#>
[CmdletBinding()]
param(
    [string]$Configuration = 'Release',
    [string]$ResultsDirectory
)
Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
$root = (Resolve-Path (Join-Path $PSScriptRoot '..\..')).Path
if (-not $ResultsDirectory) { $ResultsDirectory = Join-Path $root 'artifacts\test-results' }
New-Item -ItemType Directory -Force -Path $ResultsDirectory | Out-Null

$projects = @(Get-ChildItem -Path (Join-Path $root 'tests') -Recurse -Filter '*.csproj' -File |
    Where-Object { $_.FullName -notmatch '\\(bin|obj)\\' -and (Select-String -LiteralPath $_.FullName -Pattern 'Microsoft\.NET\.Test\.Sdk' -Quiet) } |
    Sort-Object FullName)
$failedProjects = @()
$summary = New-Object System.Collections.Generic.List[string]
$summary.Add('| Project | Passed | Failed | Skipped |')
$summary.Add('|---|---|---|---|')
foreach ($project in $projects) {
    $name = $project.BaseName
    Write-Host "::group::$name"
    & dotnet test $project.FullName -c $Configuration --no-build --logger 'console;verbosity=normal' --logger "trx;LogFileName=$name.trx" --results-directory $ResultsDirectory
    $code = $LASTEXITCODE
    Write-Host '::endgroup::'
    $trx = Join-Path $ResultsDirectory "$name.trx"
    $passed = '?'; $failed = '?'; $skipped = '?'
    if (Test-Path -LiteralPath $trx) {
        [xml]$doc = Get-Content -LiteralPath $trx -Raw
        $counters = $doc.TestRun.ResultSummary.Counters
        $passed = $counters.passed; $failed = $counters.failed
        $skipped = [int]$counters.total - [int]$counters.executed
        foreach ($result in @($doc.TestRun.Results.UnitTestResult | Where-Object { $_.outcome -eq 'Failed' })) {
            $message = ''
            if ($result.Output -and $result.Output.ErrorInfo) { $message = [string]$result.Output.ErrorInfo.Message + ' | ' + [string]$result.Output.ErrorInfo.StackTrace }
            $message = ($message -replace '\s+', ' ')
            if ($message.Length -gt 1500) { $message = $message.Substring(0, 1500) }
            Write-Host ("::error title={0}::{1}: {2}" -f $name, $result.testName, $message)
        }
    }
    else {
        # No results file means that nothing ran (for example the project was never built). That is a failure, not a pass.
        Write-Host "::error title=$name::dotnet test exited with $code and wrote no results"
        if ($code -eq 0) { $code = 1 }
    }
    if ($code -ne 0) { $failedProjects += $name }
    $summary.Add("| $name | $passed | $failed | $skipped |")
    Write-Host "::notice title=$name::passed=$passed failed=$failed skipped=$skipped exit=$code"
}
if ($env:GITHUB_STEP_SUMMARY) { Add-Content -LiteralPath $env:GITHUB_STEP_SUMMARY -Value ($summary -join "`n") -Encoding UTF8 }
$summary | ForEach-Object { Write-Host $_ }
if ($failedProjects.Count -gt 0) { Write-Host "Failed: $($failedProjects -join ', ')"; exit 1 }
exit 0
