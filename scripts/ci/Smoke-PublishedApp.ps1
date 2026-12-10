#Requires -Version 5.1
<#
.SYNOPSIS
    Starts the real published MailBridge on this Windows computer and checks that it works end to end
    without any mail account: desktop application, per-user agent, command line, health snapshot.
.DESCRIPTION
    Uses a private data folder (MAILBRIDGE_DATA / MAILBRIDGE_MACHINE_DATA), so nothing of an installed
    MailBridge is touched. Needs an interactive session. Writes screenshots and logs to -Out.
    Exit code 0 when every check passed; 1 otherwise.
#>
[CmdletBinding()]
param(
    [string]$Layout,
    [string]$Out
)
Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
$root = (Resolve-Path (Join-Path $PSScriptRoot '..\..')).Path
if (-not $Layout) { $Layout = Join-Path $root 'artifacts\publish\win-x64' }
if (-not $Out) { $Out = Join-Path $root 'artifacts\smoke' }
if (Test-Path -LiteralPath $Out) { Remove-Item -LiteralPath $Out -Recurse -Force }
New-Item -ItemType Directory -Force -Path $Out | Out-Null
$cli = Join-Path $Layout 'MailBridge.exe'
$uiExe = Join-Path $Layout 'MailBridge.UI.exe'
$script:Problems = New-Object System.Collections.Generic.List[string]
$script:Shot = 0

function Add-Problem { param([string]$Text) $script:Problems.Add($Text); Write-Host "::error title=Smoke::$Text" }

function Invoke-Cli {
    param([string[]]$Arguments)
    $previous = $ErrorActionPreference; $ErrorActionPreference = 'Continue'
    try { $text = (& $cli @Arguments 2>&1 | Out-String).Trim() } finally { $ErrorActionPreference = $previous }
    [pscustomobject]@{ Code = $LASTEXITCODE; Text = $text }
}

function Test-Cli {
    param([string]$Name, [string[]]$Arguments, [int[]]$Expected)
    $r = Invoke-Cli -Arguments $Arguments
    $shown = $r.Text; if ($shown.Length -gt 1200) { $shown = $shown.Substring(0, 1200) + ' ...' }
    Write-Host "--- $Name : MailBridge.exe $($Arguments -join ' ') -> exit $($r.Code)"
    Write-Host $shown
    if ($Expected -notcontains $r.Code) { Add-Problem "$Name returned exit code $($r.Code); expected $($Expected -join ' or '). Output: $($shown -replace '\s+', ' ')" }
    return $r
}

function Save-Desktop {
    param([string]$Name)
    try {
        Add-Type -AssemblyName System.Windows.Forms, System.Drawing
        $bounds = [System.Windows.Forms.SystemInformation]::VirtualScreen
        $bitmap = New-Object System.Drawing.Bitmap $bounds.Width, $bounds.Height
        $graphics = [System.Drawing.Graphics]::FromImage($bitmap)
        $graphics.CopyFromScreen($bounds.Location, [System.Drawing.Point]::Empty, $bounds.Size)
        $script:Shot++
        $file = Join-Path $Out ('desktop-{0:00}-{1}.png' -f $script:Shot, $Name)
        $bitmap.Save($file, [System.Drawing.Imaging.ImageFormat]::Png)
        $graphics.Dispose(); $bitmap.Dispose()
        Write-Host "screenshot $file ($($bounds.Width)x$($bounds.Height))"
    }
    catch { Write-Host "screenshot '$Name' not possible: $($_.Exception.Message)" }
}

$identity = [System.Security.Principal.WindowsIdentity]::GetCurrent()
$elevated = (New-Object System.Security.Principal.WindowsPrincipal $identity).IsInRole([System.Security.Principal.WindowsBuiltInRole]::Administrator)
Write-Host "user=$($identity.Name) elevated=$elevated interactive=$([Environment]::UserInteractive) session=$((Get-Process -Id $PID).SessionId) os=$([Environment]::OSVersion.VersionString)"

$env:MAILBRIDGE_DATA = Join-Path $Out 'user-data'
$env:MAILBRIDGE_MACHINE_DATA = Join-Path $Out 'machine-data'
# The installer creates the health folder (with its access rules); the agent never creates it by itself.
New-Item -ItemType Directory -Force -Path (Join-Path $env:MAILBRIDGE_MACHINE_DATA 'Health') | Out-Null
# Build machines often start with a tiny desktop; make room for the 1280 x 760 window.
try { if (Get-Command Set-DisplayResolution -ErrorAction SilentlyContinue) { Set-DisplayResolution -Width 1920 -Height 1080 -Force | Out-Null } }
catch { Write-Host "display resolution unchanged: $($_.Exception.Message)" }

# ---- command line with no agent --------------------------------------------------------------
[void](Test-Cli 'version' @('--version') @(0))
[void](Test-Cli 'help' @('--help') @(0))
[void](Test-Cli 'invalid argument' @('--no-such-option') @(2))
[void](Test-Cli 'status without agent' @('--status', '--json') @(3))
[void](Test-Cli 'health check without agent' @('--health-check', '--json') @(3))
[void](Test-Cli 'shutdown without agent' @('--shutdown') @(0))

# ---- desktop application starts the agent ----------------------------------------------------
$ui = Start-Process -FilePath $uiExe -PassThru
$deadline = (Get-Date).AddSeconds(120)
$status = $null
do { Start-Sleep -Seconds 2; $status = Invoke-Cli @('--status', '--json') } while ($status.Code -eq 3 -and (Get-Date) -lt $deadline -and -not $ui.HasExited)
if ($ui.HasExited) { Add-Problem "MailBridge.UI.exe exited at start-up with code $($ui.ExitCode)" }
Write-Host "status after start: exit $($status.Code)"
Write-Host $status.Text
if (@(0, 4) -notcontains $status.Code) { Add-Problem "The agent did not come up after starting the desktop application (status exit $($status.Code)): $($status.Text -replace '\s+', ' ')" }
else {
    try { $parsed = $status.Text | ConvertFrom-Json; Write-Host "status JSON parsed: state=$($parsed.state) version=$($parsed.version)" }
    catch { Add-Problem "--status --json did not print valid JSON: $($_.Exception.Message)" }
}
$agents = @(Get-Process -Name 'MailBridge.Agent' -ErrorAction SilentlyContinue)
Write-Host "agent processes: $($agents.Count); UI process alive: $(-not $ui.HasExited)"
if ($agents.Count -ne 1) { Add-Problem "Expected exactly one MailBridge.Agent process, found $($agents.Count)" }

# main window
$title = ''
for ($i = 0; $i -lt 30 -and -not $ui.HasExited; $i++) { $ui.Refresh(); if ($ui.MainWindowHandle -ne [IntPtr]::Zero) { $title = $ui.MainWindowTitle; break }; Start-Sleep -Seconds 1 }
Write-Host "main window title: '$title'"
if (-not $title) { Add-Problem 'The desktop application showed no main window within 30 seconds' }
elseif ($title -notlike '*MailBridge*') { Add-Problem "Unexpected main window title '$title'" }
Start-Sleep -Seconds 3
Save-Desktop 'started'

# ---- drive the real window through UI Automation: every page in the sidebar ------------------
try {
    Add-Type -AssemblyName UIAutomationClient, UIAutomationTypes
    $ae = [System.Windows.Automation.AutomationElement]
    $window = $ae::FromHandle($ui.MainWindowHandle)
    $buttons = $window.FindAll([System.Windows.Automation.TreeScope]::Descendants,
        (New-Object System.Windows.Automation.PropertyCondition($ae::ControlTypeProperty, [System.Windows.Automation.ControlType]::Button)))
    $names = @($buttons | ForEach-Object { $_.Current.Name })
    Write-Host "buttons visible at start: $($names -join ' | ')"
    # The first-launch guide is open on a new profile. Its Skip button leads to the pages.
    $skip = $buttons | Where-Object { $_.Current.Name -like 'Leave the guide*' -or $_.Current.Name -like 'Skip*' } | Select-Object -First 1
    if ($skip) {
        $skip.GetCurrentPattern([System.Windows.Automation.InvokePattern]::Pattern).Invoke()
        Start-Sleep -Seconds 2
        Save-Desktop 'guide-skipped'
    }
    foreach ($page in @('Dashboard', 'Source Accounts', 'Microsoft 365 Accounts', 'Folder Mappings', 'Migration Queue', 'Live Activity', 'Errors and Warnings', 'Verification and Reports', 'Settings and About')) {
        # The accessible name is the page title, followed by ", current" for the page on screen or by a count that needs attention.
        $all = $window.FindAll([System.Windows.Automation.TreeScope]::Descendants,
            (New-Object System.Windows.Automation.PropertyCondition($ae::ControlTypeProperty, [System.Windows.Automation.ControlType]::Button)))
        $button = $all | Where-Object { $_.Current.Name -eq $page -or $_.Current.Name -like "$page,*" } | Select-Object -First 1
        if (-not $button) { Add-Problem "Sidebar button '$page' was not found through UI Automation"; continue }
        $button.GetCurrentPattern([System.Windows.Automation.InvokePattern]::Pattern).Invoke()
        Start-Sleep -Seconds 2
        if ($ui.HasExited) { Add-Problem "The desktop application exited after opening '$page'"; break }
        $texts = $window.FindAll([System.Windows.Automation.TreeScope]::Descendants,
            (New-Object System.Windows.Automation.PropertyCondition($ae::ControlTypeProperty, [System.Windows.Automation.ControlType]::Text)))
        $sample = @($texts | ForEach-Object { $_.Current.Name } | Where-Object { $_ } | Select-Object -First 12) -join ' | '
        Write-Host "page '$page': $($texts.Count) text elements: $sample"
        Save-Desktop ($page -replace '[^A-Za-z0-9]', '-')
    }
}
catch { Add-Problem "UI Automation pass failed: $($_.Exception.Message)" }

# ---- second start must not create a second instance -----------------------------------------
$second = Start-Process -FilePath $uiExe -PassThru
if (-not $second.WaitForExit(30000)) { Add-Problem 'A second MailBridge.UI.exe did not exit (single-instance rule)'; $second.Kill() }
else { Write-Host "second instance exited with $($second.ExitCode)" }
if (@(Get-Process -Name 'MailBridge.Agent' -ErrorAction SilentlyContinue).Count -ne 1) { Add-Problem 'A second start changed the number of agent processes' }

# ---- command line against the running agent -------------------------------------------------
[void](Test-Cli 'pause' @('--pause') @(0))
$paused = Test-Cli 'status while paused' @('--status', '--json') @(0, 4)
try { if (($paused.Text | ConvertFrom-Json).state -ne 'paused') { Add-Problem "State after --pause is '$(($paused.Text | ConvertFrom-Json).state)', expected 'paused'" } } catch { Add-Problem 'Status JSON unreadable while paused' }
[void](Test-Cli 'resume' @('--resume') @(0))
[void](Test-Cli 'delta' @('--delta') @(0))
[void](Test-Cli 'verify' @('--verify') @(0, 7))
$reportDir = Join-Path $Out 'report'
[void](Test-Cli 'export report' @('--export-report', 'all', '--out', $reportDir) @(0))
$reportFiles = @(Get-ChildItem -LiteralPath $reportDir -File -ErrorAction SilentlyContinue)
Write-Host "report files: $(@($reportFiles | ForEach-Object { '{0} ({1} bytes)' -f $_.Name, $_.Length }) -join ', ')"
foreach ($ext in @('.pdf', '.csv', '.json')) { if (-not ($reportFiles | Where-Object { $_.Extension -eq $ext -and $_.Length -gt 0 })) { Add-Problem "No $ext report was written" } }
$pdf = $reportFiles | Where-Object { $_.Extension -eq '.pdf' } | Select-Object -First 1
if ($pdf) { $head = [System.Text.Encoding]::ASCII.GetString([System.IO.File]::ReadAllBytes($pdf.FullName), 0, 5); if ($head -ne '%PDF-') { Add-Problem "The PDF report does not start with %PDF- ('$head')" } }
[void](Test-Cli 'health check' @('--health-check', '--json') @(0, 4, 7))

# ---- health snapshot and the RMM script ------------------------------------------------------
$healthDir = Join-Path $env:MAILBRIDGE_MACHINE_DATA 'Health'
$snapshots = @(Get-ChildItem -LiteralPath $healthDir -Filter '*.json' -File -ErrorAction SilentlyContinue)
Write-Host "health snapshots: $(@($snapshots | ForEach-Object { $_.Name }) -join ', ')"
if ($snapshots.Count -ne 1) { Add-Problem "Expected one health snapshot in $healthDir, found $($snapshots.Count)" }
else {
    $snapshotText = Get-Content -LiteralPath $snapshots[0].FullName -Raw
    Write-Host $snapshotText
    $previous = $ErrorActionPreference; $ErrorActionPreference = 'Continue'
    $healthOut = (& powershell.exe -NoProfile -ExecutionPolicy Bypass -File (Join-Path $root 'deploy\Get-MailBridgeHealth.ps1') -HealthDirectory $healthDir -NoCli 2>&1 | Out-String).Trim()
    $healthCode = $LASTEXITCODE
    $ErrorActionPreference = $previous
    Write-Host "Get-MailBridgeHealth.ps1 -> exit $healthCode"
    Write-Host $healthOut
    if (@(0, 4, 7) -notcontains $healthCode) {
        Add-Problem "Get-MailBridgeHealth.ps1 returned $healthCode for a running, unconfigured agent: $($healthOut -replace '\s+', ' ')"
        # Show where it went wrong: the last lines executed before the script's own error handler.
        $previous = $ErrorActionPreference; $ErrorActionPreference = 'Continue'
        $trace = & powershell.exe -NoProfile -ExecutionPolicy Bypass -Command "Set-PSDebug -Trace 1; & '$(Join-Path $root 'deploy\Get-MailBridgeHealth.ps1')' -HealthDirectory '$healthDir' -NoCli" 2>&1 | Out-String
        $ErrorActionPreference = $previous
        $lines = @($trace -split "`r?`n" | Where-Object { $_ -match 'DEBUG:' })
        Write-Host '::group::health script trace (last 40 executed lines)'
        $lines | Select-Object -Last 40 | ForEach-Object { Write-Host $_ }
        Write-Host '::endgroup::'
        $tail = @($lines | Select-Object -Last 6) -join ' || '
        Write-Host "::error title=Health script trace::$tail"
    }
}

# ---- clean shutdown -------------------------------------------------------------------------
[void](Test-Cli 'shutdown' @('--shutdown') @(0))
$gone = $false
for ($i = 0; $i -lt 30; $i++) { if (@(Get-Process -Name 'MailBridge.Agent' -ErrorAction SilentlyContinue).Count -eq 0) { $gone = $true; break }; Start-Sleep -Seconds 1 }
if (-not $gone) { Add-Problem 'The agent was still running 30 seconds after --shutdown'; Get-Process -Name 'MailBridge.Agent' -ErrorAction SilentlyContinue | Stop-Process -Force }
elseif ($snapshots.Count -eq 1) {
    try { $state = (Get-Content -LiteralPath $snapshots[0].FullName -Raw | ConvertFrom-Json).state; Write-Host "snapshot state after shutdown: $state"; if ($state -ne 'stopped') { Add-Problem "Health snapshot says '$state' after a clean shutdown, expected 'stopped'" } }
    catch { Add-Problem "Health snapshot unreadable after shutdown: $($_.Exception.Message)" }
}
# --shutdown stops the whole application for this user: the desktop application must have gone too, and stay gone.
Start-Sleep -Seconds 4
Save-Desktop 'after-shutdown'
if (-not $ui.HasExited) { Add-Problem 'The desktop application was still running after --shutdown returned 0'; $ui.Kill(); [void]$ui.WaitForExit(10000) }
Start-Sleep -Seconds 12
if (@(Get-Process -Name 'MailBridge.Agent' -ErrorAction SilentlyContinue).Count -ne 0) { Add-Problem 'The agent was started again after a deliberate --shutdown'; Get-Process -Name 'MailBridge.Agent' -ErrorAction SilentlyContinue | Stop-Process -Force }

# ---- nothing unexpected in the logs ----------------------------------------------------------
$logs = Join-Path $env:MAILBRIDGE_DATA 'logs'
$uiErrors = Join-Path $logs 'ui-errors.log'
if (Test-Path -LiteralPath $uiErrors) { Add-Problem "The desktop application logged an unexpected problem: $((Get-Content -LiteralPath $uiErrors -Raw) -replace '\s+', ' ')" }
foreach ($log in @(Get-ChildItem -LiteralPath $logs -File -ErrorAction SilentlyContinue)) {
    Write-Host "::group::log $($log.Name)"
    Get-Content -LiteralPath $log.FullName -Tail 80 | ForEach-Object { Write-Host $_ }
    Write-Host '::endgroup::'
}
Write-Host "data folder contents: $(@(Get-ChildItem -LiteralPath $env:MAILBRIDGE_DATA -Recurse -File -ErrorAction SilentlyContinue | ForEach-Object { $_.FullName.Substring($env:MAILBRIDGE_DATA.Length) }) -join ', ')"

if ($script:Problems.Count -gt 0) { Write-Host "$($script:Problems.Count) problem(s):"; $script:Problems | ForEach-Object { Write-Host " - $_" }; exit 1 }
Write-Host 'Smoke test passed.'
exit 0
