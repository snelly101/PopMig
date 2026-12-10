#Requires -Version 5.1
<#
.SYNOPSIS
    Installs, upgrades and removes MailBridge on this Windows computer with the deployment kit, using two MSI
    packages built beforehand, and checks each step.
.DESCRIPTION
    For a throw-away build machine only: it really installs and uninstalls the product and, at the end, deletes
    the current user's MailBridge data. Needs elevation and an interactive session.
    -Old and -New are the two MSI files (lower and higher version). Exit code 0 when every check passed.
#>
[CmdletBinding()]
param(
    [Parameter(Mandatory = $true)][string]$Old,
    [Parameter(Mandatory = $true)][string]$New,
    [string]$Out
)
Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
$root = (Resolve-Path (Join-Path $PSScriptRoot '..\..')).Path
if (-not $Out) { $Out = Join-Path $root 'artifacts\installer-smoke' }
New-Item -ItemType Directory -Force -Path $Out | Out-Null
$deploy = Join-Path $root 'deploy'
$install = Join-Path $env:ProgramFiles 'SnelsonServer\MailBridge'
$cli = Join-Path $install 'MailBridge.exe'
$clientId = '11111111-2222-3333-4444-555555555555'
$script:Problems = @()

function Add-Problem { param([string]$Text) $script:Problems += $Text; Write-Host "::error title=Installer smoke::$Text" }

function Invoke-Kit {
    # Runs one script of the kit the way an RMM does: Windows PowerShell 5.1, no profile, by file.
    param([string]$Script, [string[]]$Arguments, [int[]]$Expected, [string]$Name)
    $all = @('-NoProfile', '-ExecutionPolicy', 'Bypass', '-File', (Join-Path $deploy $Script)) + $Arguments
    $previous = $ErrorActionPreference; $ErrorActionPreference = 'Continue'
    try { $text = (& powershell.exe @all 2>&1 | Out-String).Trim() } finally { $ErrorActionPreference = $previous }
    $code = $LASTEXITCODE
    Write-Host "--- $Name : $Script $($Arguments -join ' ') -> exit $code"
    Write-Host $text
    if ($Expected -notcontains $code) { Add-Problem "$Name returned $code; expected $($Expected -join ' or ')" }
    [pscustomobject]@{ Code = $code; Text = $text }
}

function Invoke-Cli {
    param([string[]]$Arguments)
    $previous = $ErrorActionPreference; $ErrorActionPreference = 'Continue'
    try { $text = (& $cli @Arguments 2>&1 | Out-String).Trim() } finally { $ErrorActionPreference = $previous }
    [pscustomobject]@{ Code = $LASTEXITCODE; Text = $text }
}

function Wait-Agent {
    param([int]$Seconds = 120)
    $deadline = (Get-Date).AddSeconds($Seconds)
    do { Start-Sleep -Seconds 2; $s = Invoke-Cli @('--status', '--json') } while ($s.Code -eq 3 -and (Get-Date) -lt $deadline)
    return $s
}

$oldVersion = ([System.IO.Path]::GetFileNameWithoutExtension($Old) -replace '^.*?-(\d+\.\d+\.\d+).*$', '$1')
$newVersion = ([System.IO.Path]::GetFileNameWithoutExtension($New) -replace '^.*?-(\d+\.\d+\.\d+).*$', '$1')
Write-Host "old package $Old ($oldVersion); new package $New ($newVersion)"

# ---- nothing installed -----------------------------------------------------------------------
[void](Invoke-Kit 'Detect-MailBridge.ps1' @() @(1) 'detect before install')

# ---- install ---------------------------------------------------------------------------------
$hash = (Get-FileHash -LiteralPath $Old -Algorithm SHA256).Hash
[void](Invoke-Kit 'Install-MailBridge.ps1' @('-InstallerPath', $Old, '-Sha256', $hash, '-EntraClientId', $clientId, '-LogDirectory', $Out) @(0) 'install')
$detected = Invoke-Kit 'Detect-MailBridge.ps1' @('-MinimumVersion', $oldVersion) @(0) 'detect after install'
if ($detected.Text -notmatch [regex]::Escape($oldVersion)) { Add-Problem "Detection did not report version $oldVersion" }
foreach ($file in @('MailBridge.exe', 'MailBridge.UI.exe', 'MailBridge.Agent.exe', 'OutlookHelper\x64\MailBridge.OutlookHelper.exe', 'OutlookHelper\x86\MailBridge.OutlookHelper.exe', 'licences\third-party-licences.md')) {
    if (-not (Test-Path -LiteralPath (Join-Path $install $file) -PathType Leaf)) { Add-Problem "Not installed: $file" }
}
$key = [Microsoft.Win32.RegistryKey]::OpenBaseKey([Microsoft.Win32.RegistryHive]::LocalMachine, [Microsoft.Win32.RegistryView]::Registry64)
$product = $key.OpenSubKey('SOFTWARE\SnelsonServer\MailBridge')
$stored = if ($product) { [string]$product.GetValue('EntraClientId') } else { '' }
if ($stored -ne $clientId) { Add-Problem "The Entra client id in the registry is '$stored', expected the one given to the install script" }
$run = $key.OpenSubKey('SOFTWARE\Microsoft\Windows\CurrentVersion\Run')
$runValues = @($run.GetValueNames() | Where-Object { [string]$run.GetValue($_) -like '*MailBridge.UI.exe*' })
Write-Host "start-at-sign-in entries: $(@($runValues | ForEach-Object { '{0} = {1}' -f $_, $run.GetValue($_) }) -join '; ')"
if ($runValues.Count -ne 1) { Add-Problem "Expected one start-at-sign-in entry for MailBridge.UI.exe, found $($runValues.Count)" }
$healthDir = Join-Path $env:ProgramData 'SnelsonServer\MailBridge\Health'
if (-not (Test-Path -LiteralPath $healthDir -PathType Container)) { Add-Problem "The health folder was not created: $healthDir" }
else { Write-Host "health folder access: $((Get-Acl -LiteralPath $healthDir).Sddl)" }
[void](Invoke-Kit 'Install-MailBridge.ps1' @('-InstallerPath', $Old, '-EntraClientId', $clientId, '-LogDirectory', $Out) @(0) 'install again (nothing to do)')

# ---- run the installed application -----------------------------------------------------------
$ui = Start-Process -FilePath (Join-Path $install 'MailBridge.UI.exe') -PassThru
$status = Wait-Agent
Write-Host "installed application: status exit $($status.Code)"
if (@(0, 4) -notcontains $status.Code) { Add-Problem "The installed application did not start its agent (status exit $($status.Code)): $($status.Text -replace '\s+', ' ')" }
$paused = Invoke-Cli @('--pause')
if ($paused.Code -ne 0) { Add-Problem "--pause returned $($paused.Code)" }
Start-Sleep -Seconds 35   # one housekeeping interval, so the snapshot exists
[void](Invoke-Kit 'Get-MailBridgeHealth.ps1' @() @(0, 4, 7) 'health of the installed application')
$dataDir = Join-Path $env:LOCALAPPDATA 'SnelsonServer\MailBridge'
$database = Join-Path $dataDir 'state.db'
if (-not (Test-Path -LiteralPath $database)) { Add-Problem "No state database at $database" }

# ---- upgrade while it is running -------------------------------------------------------------
$newHash = (Get-FileHash -LiteralPath $New -Algorithm SHA256).Hash
[void](Invoke-Kit 'Upgrade-MailBridge.ps1' @('-InstallerPath', $New, '-Sha256', $newHash, '-LogDirectory', $Out) @(0, 3010) 'upgrade')
$detected = Invoke-Kit 'Detect-MailBridge.ps1' @('-MinimumVersion', $newVersion) @(0) 'detect after upgrade'
$installedVersion = (Get-Item -LiteralPath $cli).VersionInfo.ProductVersion
Write-Host "MailBridge.exe product version after upgrade: $installedVersion"
if ($installedVersion -notlike "$newVersion*") { Add-Problem "MailBridge.exe is version $installedVersion after the upgrade, expected $newVersion" }
$products = @(Get-ChildItem 'HKLM:\SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall' | ForEach-Object { Get-ItemProperty $_.PSPath } | Where-Object { $_.PSObject.Properties['DisplayName'] -and $_.DisplayName -like 'SnelsonServer MailBridge*' })
Write-Host "registered products: $(@($products | ForEach-Object { '{0} {1}' -f $_.DisplayName, $_.DisplayVersion }) -join '; ')"
if ($products.Count -ne 1) { Add-Problem "Expected exactly one registered product after the upgrade, found $($products.Count)" }
if (-not (Test-Path -LiteralPath $database)) { Add-Problem 'The state database did not survive the upgrade' }
Get-Process -Name 'MailBridge.UI', 'MailBridge.Agent' -ErrorAction SilentlyContinue | ForEach-Object { Write-Host "still running after upgrade: $($_.Name) $($_.Id)" }
if (-not (Get-Process -Name 'MailBridge.UI' -ErrorAction SilentlyContinue)) { $ui = Start-Process -FilePath (Join-Path $install 'MailBridge.UI.exe') -PassThru }
$status = Wait-Agent
if (@(0, 4) -notcontains $status.Code) { Add-Problem "The upgraded application did not start its agent (status exit $($status.Code))" }
else {
    try { if (-not ($status.Text | ConvertFrom-Json).paused) { Add-Problem 'The pause set before the upgrade was lost: state was not preserved' } }
    catch { Add-Problem 'Status JSON unreadable after the upgrade' }
}

# ---- remove ----------------------------------------------------------------------------------
[void](Invoke-Kit 'Uninstall-MailBridge.ps1' @('-LogDirectory', $Out) @(0, 3010) 'uninstall')
[void](Invoke-Kit 'Detect-MailBridge.ps1' @() @(1) 'detect after uninstall')
Start-Sleep -Seconds 3
foreach ($name in @('MailBridge.UI', 'MailBridge.Agent', 'MailBridge.OutlookHelper')) {
    if (Get-Process -Name $name -ErrorAction SilentlyContinue) { Add-Problem "$name was still running after the uninstall"; Get-Process -Name $name | Stop-Process -Force }
}
if (Test-Path -LiteralPath $cli) { Add-Problem 'MailBridge.exe is still present after the uninstall' }
if (-not (Test-Path -LiteralPath $database)) { Add-Problem 'The uninstall removed the user''s migration state although that was not asked for' }
[void](Invoke-Kit 'Uninstall-MailBridge.ps1' @('-RemoveUserData', '-LogDirectory', $Out) @(2) 'data removal without the confirmation text')
if (-not (Test-Path -LiteralPath $database)) { Add-Problem 'User data was removed without the confirmation text' }
[void](Invoke-Kit 'Uninstall-MailBridge.ps1' @('-RemoveUserData', '-ConfirmRemoveUserData', 'DELETE MIGRATION STATE', '-LogDirectory', $Out) @(0) 'confirmed data removal')
if (Test-Path -LiteralPath $database) { Add-Problem 'Confirmed data removal left the state database behind' }

if ($script:Problems.Count -gt 0) { Write-Host "$($script:Problems.Count) problem(s):"; $script:Problems | ForEach-Object { Write-Host " - $_" }; exit 1 }
Write-Host 'Installer smoke test passed.'
exit 0
