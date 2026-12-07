#Requires -Version 5.1
<#
.SYNOPSIS
    Detects whether SnelsonServer MailBridge is installed and, optionally, whether it is at least a given version.

.DESCRIPTION
    Detection script for RMM tools and software-deployment systems. It only reads the registry
    (HKLM, 64-bit view); it changes nothing, needs no elevation, writes no log file and contacts nothing.

    The product is found through its fixed Windows Installer UpgradeCode
    {19773C68-79B3-4114-BB1C-D00F22EA6F50}; if that lookup finds nothing, the uninstall entries are
    searched for DisplayName "SnelsonServer MailBridge" with Publisher "SnelsonServer".

    Output: on success the installed version (for example 0.1.0) is the ONLY text written to standard
    output, so it can be stored directly in an RMM custom field. Otherwise one explanatory line is written.

    NOTE: authored on a Linux host; not yet executed on Windows. See installer\README.md.

.PARAMETER MinimumVersion
    Lowest acceptable version (for example 0.2.0). When omitted, any installed version is accepted.

.EXAMPLE
    .\Detect-MailBridge.ps1

.EXAMPLE
    .\Detect-MailBridge.ps1 -MinimumVersion 0.2.0

.NOTES
    Exit codes:
      0  installed and (if -MinimumVersion was given) at least that version; the version is on standard output
      1  not installed, older than -MinimumVersion, or the detection itself failed
      2  invalid arguments
#>
[CmdletBinding()]
param(
    [string]$MinimumVersion
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

$script:ProductName = 'SnelsonServer MailBridge'
$script:Publisher = 'SnelsonServer'
$script:UpgradeCode = '{19773C68-79B3-4114-BB1C-D00F22EA6F50}'

function ConvertTo-PackedGuid {
    # Windows Installer "packed" GUID form used under Installer\UpgradeCodes. The transformation is its own inverse.
    param([string]$Guid)
    $hex = ([guid]$Guid).ToString('N').ToUpperInvariant()
    $builder = New-Object System.Text.StringBuilder
    foreach ($range in @(@(0, 8), @(8, 4), @(12, 4))) {
        $chars = $hex.Substring($range[0], $range[1]).ToCharArray()
        [array]::Reverse($chars)
        [void]$builder.Append((-join $chars))
    }
    for ($i = 16; $i -lt 32; $i += 2) {
        [void]$builder.Append($hex[$i + 1])
        [void]$builder.Append($hex[$i])
    }
    return $builder.ToString()
}

function Get-InstalledMailBridge {
    # Returns one object per installed MailBridge product (normally none or one), newest first.
    $found = @{}
    $base = [Microsoft.Win32.RegistryKey]::OpenBaseKey([Microsoft.Win32.RegistryHive]::LocalMachine, [Microsoft.Win32.RegistryView]::Registry64)
    try {
        $codes = New-Object System.Collections.Generic.List[string]
        $packed = ConvertTo-PackedGuid -Guid $script:UpgradeCode
        foreach ($root in @('SOFTWARE\Classes\Installer\UpgradeCodes', 'SOFTWARE\Microsoft\Windows\CurrentVersion\Installer\UpgradeCodes')) {
            $upgradeKey = $base.OpenSubKey("$root\$packed")
            if ($null -eq $upgradeKey) { continue }
            try {
                foreach ($name in $upgradeKey.GetValueNames()) {
                    if ($name -match '^[0-9A-Fa-f]{32}$') {
                        $codes.Add(([guid](ConvertTo-PackedGuid -Guid $name)).ToString('B').ToUpperInvariant())
                    }
                }
            }
            finally { $upgradeKey.Close() }
        }

        $uninstall = $base.OpenSubKey('SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall')
        if ($null -ne $uninstall) {
            try {
                foreach ($sub in $uninstall.GetSubKeyNames()) {
                    if ($sub -notmatch '^\{[0-9A-Fa-f-]{36}\}$') { continue }
                    $key = $uninstall.OpenSubKey($sub)
                    if ($null -eq $key) { continue }
                    try {
                        $code = $sub.ToUpperInvariant()
                        $displayName = [string]$key.GetValue('DisplayName')
                        $publisher = [string]$key.GetValue('Publisher')
                        $byCode = $codes.Contains($code)
                        $byName = ($displayName -eq $script:ProductName -and $publisher -eq $script:Publisher)
                        if (-not ($byCode -or $byName)) { continue }
                        $text = [string]$key.GetValue('DisplayVersion')
                        $parsed = $null
                        if (-not [version]::TryParse($text, [ref]$parsed)) { $parsed = New-Object System.Version(0, 0) }
                        $found[$code] = [pscustomobject]@{
                            ProductCode    = $code
                            DisplayVersion = $text
                            Version        = $parsed
                        }
                    }
                    finally { $key.Close() }
                }
            }
            finally { $uninstall.Close() }
        }
    }
    finally { $base.Close() }
    return @($found.Values | Sort-Object -Property Version -Descending)
}

try {
    $minimum = $null
    if ($MinimumVersion) {
        if (-not [version]::TryParse($MinimumVersion.Trim(), [ref]$minimum)) {
            Write-Output "Invalid -MinimumVersion '$MinimumVersion' (expected for example 0.2.0)."
            exit 2
        }
    }

    $installed = @(Get-InstalledMailBridge)
    if ($installed.Count -eq 0) {
        Write-Output 'NotInstalled'
        exit 1
    }

    $newest = $installed[0]
    if ($null -ne $minimum -and $newest.Version -lt $minimum) {
        Write-Output "Outdated: installed $($newest.DisplayVersion), required at least $MinimumVersion"
        exit 1
    }

    Write-Output $newest.DisplayVersion
    exit 0
}
catch {
    Write-Output "DetectionFailed: $($_.Exception.Message)"
    exit 1
}
