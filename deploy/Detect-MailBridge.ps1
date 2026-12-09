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
    When more than one MailBridge product is registered (which the installer prevents) the newest version
    is reported.

    NOTE: written on a Linux host and tested there with deploy\tests\Test-DeployLogic.ps1; its author has
    not run it on Windows. See installer\README.md ("Not yet validated on Windows").

.PARAMETER MinimumVersion
    Lowest acceptable version (for example 0.2.0). When omitted, any installed version is accepted.
    Windows Installer compares major.minor.build only, and so does this script.

.EXAMPLE
    .\Detect-MailBridge.ps1

.EXAMPLE
    .\Detect-MailBridge.ps1 -MinimumVersion 0.2.0

.NOTES
    Exit codes:
      0  installed and (if -MinimumVersion was given) at least that version; the version is on standard output
      1  not installed, older than -MinimumVersion, or the detection itself failed
      2  invalid arguments (a -MinimumVersion that is not a version, or an unknown parameter)

    The parameter is deliberately declared without validation attributes: a value PowerShell itself
    rejected would end the script with exit code 1 before it could return the documented code 2.
#>
param(
    [string]$MinimumVersion
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

$script:ProductName = 'SnelsonServer MailBridge'
$script:Publisher = 'SnelsonServer'
$script:UpgradeCode = '{19773C68-79B3-4114-BB1C-D00F22EA6F50}'

# ---- pure logic (no registry access; exercised by deploy\tests\Test-DeployLogic.ps1)

function ConvertTo-ProductVersion {
    # Windows Installer compares the first three fields of a version and ignores a fourth.
    # Returns a [version] major.minor.build, or $null when the text is not a version.
    param([string]$Text)
    $parsed = $null
    if (-not [version]::TryParse(([string]$Text).Trim(), [ref]$parsed)) { return $null }
    $build = [int]$parsed.Build
    if ($build -lt 0) { $build = 0 }
    return (New-Object System.Version([int]$parsed.Major, [int]$parsed.Minor, $build))
}

function Get-DetectArgumentProblem {
    # What is wrong with the arguments, or '' when they are acceptable.
    param([string]$MinimumVersion, [object[]]$Unknown)
    if ($null -ne $Unknown -and $Unknown.Count -gt 0) {
        return 'Invalid arguments: ' + (@($Unknown | ForEach-Object { [string]$_ }) -join ' ')
    }
    if (-not [string]::IsNullOrWhiteSpace($MinimumVersion) -and $null -eq (ConvertTo-ProductVersion -Text $MinimumVersion)) {
        return "Invalid -MinimumVersion '$MinimumVersion' (expected for example 0.2.0)."
    }
    return ''
}

function Get-DetectionResult {
    # Decides what the script prints and returns. $InstalledVersions: the DisplayVersion of every registered
    # MailBridge product. Returns an object with ExitCode (0 or 1) and Text.
    param([string[]]$InstalledVersions, [string]$MinimumVersion)
    $minimum = $null
    if (-not [string]::IsNullOrWhiteSpace($MinimumVersion)) { $minimum = ConvertTo-ProductVersion -Text $MinimumVersion }
    if ($null -eq $InstalledVersions -or $InstalledVersions.Count -eq 0) {
        return [pscustomobject]@{ ExitCode = 1; Text = 'NotInstalled' }
    }
    $newestText = ''
    $newest = $null
    foreach ($text in $InstalledVersions) {
        $version = ConvertTo-ProductVersion -Text $text
        if ($null -eq $version) { $version = New-Object System.Version(0, 0, 0) }
        if ($null -eq $newest -or [int]$version.CompareTo($newest) -gt 0) {
            $newest = $version
            $newestText = [string]$text
        }
    }
    if ($null -ne $minimum -and [int]$newest.CompareTo($minimum) -lt 0) {
        return [pscustomobject]@{ ExitCode = 1; Text = "Outdated: installed $newestText, required at least $MinimumVersion" }
    }
    return [pscustomobject]@{ ExitCode = 0; Text = $newestText }
}

# ---- everything below reads the registry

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

function Get-InstalledMailBridgeVersion {
    # The DisplayVersion of every registered MailBridge product (normally none or one).
    $found = @{}
    $base = [Microsoft.Win32.RegistryKey]::OpenBaseKey([Microsoft.Win32.RegistryHive]::LocalMachine, [Microsoft.Win32.RegistryView]::Registry64)
    try {
        $codes = @()
        $packed = ConvertTo-PackedGuid -Guid $script:UpgradeCode
        foreach ($root in @('SOFTWARE\Classes\Installer\UpgradeCodes', 'SOFTWARE\Microsoft\Windows\CurrentVersion\Installer\UpgradeCodes')) {
            $upgradeKey = $base.OpenSubKey("$root\$packed")
            if ($null -eq $upgradeKey) { continue }
            try {
                foreach ($name in $upgradeKey.GetValueNames()) {
                    if ($name -match '^[0-9A-Fa-f]{32}$') {
                        $codes += ([guid](ConvertTo-PackedGuid -Guid $name)).ToString('B').ToUpperInvariant()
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
                        $byCode = ($codes -contains $code)
                        $byName = ($displayName -eq $script:ProductName -and $publisher -eq $script:Publisher)
                        if (-not ($byCode -or $byName)) { continue }
                        $found[$code] = [string]$key.GetValue('DisplayVersion')
                    }
                    finally { $key.Close() }
                }
            }
            finally { $uninstall.Close() }
        }
    }
    finally { $base.Close() }
    return @($found.Values | ForEach-Object { [string]$_ })
}

try {
    # Arguments are judged first, so that a mistake is reported as such (exit code 2) on every computer.
    $problem = Get-DetectArgumentProblem -MinimumVersion $MinimumVersion -Unknown $args
    if ($problem) {
        Write-Output $problem
        exit 2
    }
    $versions = @(Get-InstalledMailBridgeVersion)
    $result = Get-DetectionResult -InstalledVersions $versions -MinimumVersion $MinimumVersion
    Write-Output ([string]$result.Text)
    exit ([int]$result.ExitCode)
}
catch {
    Write-Output "DetectionFailed: $($_.Exception.Message)"
    exit 1
}
