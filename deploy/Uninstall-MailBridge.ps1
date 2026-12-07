#Requires -Version 5.1
<#
.SYNOPSIS
    Silently uninstalls SnelsonServer MailBridge. Per-user migration state is kept unless its deletion is explicitly confirmed.

.DESCRIPTION
    Intended for RMM tools (NinjaOne or any other) and for manual use from an elevated PowerShell prompt.
    Run as SYSTEM or as an administrator.

    Ordinary uninstall (no switches) runs  msiexec /x {ProductCode} /qn /norestart REBOOT=ReallySuppress
    and removes: the program files, the Start-menu shortcut, the sign-in (Run) entry and the Health
    snapshot directory. It LEAVES every user's migration state in %LocalAppData%\SnelsonServer\MailBridge
    (state.db, logs, token cache, settings) so that a later reinstall continues where it stopped, and it
    leaves the deployment logs in %ProgramData%\SnelsonServer\MailBridge\Logs.

    Deleting migration state is a separate, deliberate act:
        -RemoveUserData -ConfirmRemoveUserData 'DELETE MIGRATION STATE'
    Both parameters are required and the confirmation text must match exactly (case-sensitive).
    WARNING: the migration state records which messages MailBridge has already copied and which target
    items it owns. Deleting it destroys that ownership and duplicate-prevention knowledge: a later
    migration of the same mailbox starts from nothing and has to rediscover existing items by
    correlation, with a higher risk of duplicates. Deleting migration state NEVER deletes mailbox
    content: nothing in Outlook, in PST files, on the source mail server or in Microsoft 365 is removed.

    User data is only removed after a successful uninstall and only when no MailBridge process is still
    running. Profiles are found through the registry ProfileList; a redirected LocalAppData is not followed.

    Logs: %ProgramData%\SnelsonServer\MailBridge\Logs\Uninstall-MailBridge-<UTC timestamp>.log and ...-msi.log.

    NOTE: authored on a Linux host; not yet executed on Windows. See installer\README.md.

.PARAMETER RemoveUserData
    Also delete %LocalAppData%\SnelsonServer\MailBridge for every user profile on this computer.
    Requires -ConfirmRemoveUserData.

.PARAMETER ConfirmRemoveUserData
    Must be exactly:  DELETE MIGRATION STATE

.PARAMETER LogDirectory
    Directory for the log files. Default: %ProgramData%\SnelsonServer\MailBridge\Logs.

.EXAMPLE
    .\Uninstall-MailBridge.ps1

.EXAMPLE
    .\Uninstall-MailBridge.ps1 -RemoveUserData -ConfirmRemoveUserData 'DELETE MIGRATION STATE'

.NOTES
    Exit codes:
      0     uninstalled (or was not installed); requested data removal, if any, completed
      3010  uninstalled; a restart is required to finish removing files that were in use
      1     failure (msiexec failure, or data removal refused or incomplete); see the log
      2     invalid arguments (for example -RemoveUserData without the exact confirmation text)
#>
[CmdletBinding()]
param(
    [switch]$RemoveUserData,

    [string]$ConfirmRemoveUserData,

    [string]$LogDirectory
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

#region Common helpers (kept identical in Install-, Upgrade- and Uninstall-MailBridge.ps1)
$script:ProductName = 'SnelsonServer MailBridge'
$script:Publisher = 'SnelsonServer'
$script:UpgradeCode = '{19773C68-79B3-4114-BB1C-D00F22EA6F50}'
$script:DataRoot = Join-Path $env:ProgramData 'SnelsonServer\MailBridge'
$script:LogFile = $null

function Write-Log {
    param([string]$Message, [ValidateSet('INFO', 'WARN', 'ERROR')][string]$Level = 'INFO')
    $line = '{0} [{1}] {2}' -f ([DateTime]::UtcNow.ToString('yyyy-MM-ddTHH:mm:ssZ')), $Level, $Message
    Write-Host $line
    if ($script:LogFile) {
        try { Add-Content -LiteralPath $script:LogFile -Value $line -Encoding UTF8 } catch { Write-Host "(could not write to the log file: $($_.Exception.Message))" }
    }
}

function Test-IsElevated {
    $identity = [System.Security.Principal.WindowsIdentity]::GetCurrent()
    $principal = New-Object System.Security.Principal.WindowsPrincipal($identity)
    return $principal.IsInRole([System.Security.Principal.WindowsBuiltInRole]::Administrator)
}

function Test-IsReparsePoint {
    param([string]$Path)
    $item = Get-Item -LiteralPath $Path -Force
    return (($item.Attributes -band [System.IO.FileAttributes]::ReparsePoint) -ne 0)
}

function Set-AdminOnlyAcl {
    # Owner Administrators; protected DACL; SYSTEM and Administrators full control; nobody else.
    param([string]$Path)
    $security = New-Object System.Security.AccessControl.DirectorySecurity
    $security.SetSecurityDescriptorSddlForm('O:BAD:P(A;OICI;FA;;;SY)(A;OICI;FA;;;BA)')
    Set-Acl -LiteralPath $Path -AclObject $security
}

function Initialize-AdminDirectory {
    # Creates (or adopts) an administrators-only directory below %ProgramData%\SnelsonServer\MailBridge.
    # Refuses junctions and symbolic links so that a standard user cannot redirect what SYSTEM writes.
    param([string]$Path)
    $companyRoot = Join-Path $env:ProgramData 'SnelsonServer'
    foreach ($candidate in @($companyRoot, $script:DataRoot, $Path)) {
        if (-not (Test-Path -LiteralPath $candidate)) { New-Item -ItemType Directory -Path $candidate -Force | Out-Null }
        if (Test-IsReparsePoint -Path $candidate) { throw "Refusing to use '$candidate': it is a reparse point (junction or symbolic link)." }
    }
    Set-AdminOnlyAcl -Path $Path
}

function New-StagingDirectory {
    # A fresh, randomly named, administrators-only directory for the MSI.
    $path = Join-Path $env:SystemRoot ('Temp\MailBridge-' + [guid]::NewGuid().ToString('N'))
    New-Item -ItemType Directory -Path $path | Out-Null
    Set-AdminOnlyAcl -Path $path
    return $path
}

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
    # Detection: UpgradeCode first, then DisplayName + Publisher as a fallback. Always the 64-bit registry view.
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
                        $matchedBy = 'ProductName'
                        if ($byCode) { $matchedBy = 'UpgradeCode' }
                        $found[$code] = [pscustomobject]@{
                            ProductCode    = $code
                            DisplayName    = $displayName
                            DisplayVersion = $text
                            Version        = $parsed
                            MatchedBy      = $matchedBy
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

function Get-MsiProperty {
    # Reads one value from the Property table of an MSI file (for example ProductVersion) without installing it.
    param([string]$MsiPath, [ValidatePattern('^[A-Za-z_][A-Za-z0-9_.]*$')][string]$Property)
    $installer = New-Object -ComObject WindowsInstaller.Installer
    $database = $null
    $view = $null
    try {
        $database = $installer.GetType().InvokeMember('OpenDatabase', 'InvokeMethod', $null, $installer, @($MsiPath, 0))
        $query = 'SELECT `Value` FROM `Property` WHERE `Property` = ''' + $Property + ''''
        $view = $database.GetType().InvokeMember('OpenView', 'InvokeMethod', $null, $database, @($query))
        [void]$view.GetType().InvokeMember('Execute', 'InvokeMethod', $null, $view, $null)
        $record = $view.GetType().InvokeMember('Fetch', 'InvokeMethod', $null, $view, $null)
        if ($null -eq $record) { return $null }
        $value = [string]$record.GetType().InvokeMember('StringData', 'GetProperty', $null, $record, @(1))
        [void]$view.GetType().InvokeMember('Close', 'InvokeMethod', $null, $view, $null)
        return $value
    }
    finally {
        foreach ($com in @($view, $database, $installer)) {
            if ($null -ne $com) { [void][System.Runtime.InteropServices.Marshal]::ReleaseComObject($com) }
        }
    }
}

function Invoke-Msiexec {
    # Runs msiexec with the given argument string and returns its exit code. Retries while another
    # installation is in progress (1618).
    param([string]$Arguments)
    $msiexec = Join-Path $env:SystemRoot 'System32\msiexec.exe'
    $attempt = 0
    while ($true) {
        $attempt++
        $process = Start-Process -FilePath $msiexec -ArgumentList $Arguments -Wait -PassThru -WindowStyle Hidden
        $code = $process.ExitCode
        if ($code -ne 1618 -or $attempt -ge 5) { return $code }
        Write-Log "Another installation is in progress (msiexec 1618). Waiting 60 seconds (attempt $attempt of 5)." 'WARN'
        Start-Sleep -Seconds 60
    }
}

function ConvertTo-ScriptExitCode {
    # msiexec: 0 success; 3010 success, restart required; 1641 success, restart initiated (cannot happen with
    # REBOOT=ReallySuppress, mapped defensively). Everything else is a failure.
    param([int]$MsiExitCode)
    if ($MsiExitCode -eq 0) { return 0 }
    if ($MsiExitCode -eq 3010 -or $MsiExitCode -eq 1641) { return 3010 }
    return 1
}

function Get-RedactedLocation {
    # Never log query strings: they may carry access tokens.
    param([string]$Location)
    $index = $Location.IndexOf('?')
    if ($index -ge 0) { return $Location.Substring(0, $index) + '?<redacted>' }
    return $Location
}

function Copy-InstallerToStaging {
    # Brings the MSI into the staging directory and returns the staged path.
    param([string]$Source, [string]$StagingDirectory)
    $target = Join-Path $StagingDirectory 'MailBridge.msi'
    if ($Source -match '^https://') {
        Write-Log "Downloading installer from $(Get-RedactedLocation -Location $Source)"
        [System.Net.ServicePointManager]::SecurityProtocol = [System.Net.ServicePointManager]::SecurityProtocol -bor [System.Net.SecurityProtocolType]::Tls12
        $previous = $ProgressPreference
        $ProgressPreference = 'SilentlyContinue'
        try { Invoke-WebRequest -Uri $Source -OutFile $target -UseBasicParsing }
        finally { $ProgressPreference = $previous }
    }
    else {
        if (-not (Test-Path -LiteralPath $Source -PathType Leaf)) { throw "Installer not found: $Source" }
        Write-Log "Copying installer from $Source"
        Copy-Item -LiteralPath $Source -Destination $target -Force
    }
    return $target
}

function Test-InstallerFile {
    # Hash and signature checks on the staged MSI. Throws on any violation.
    param([string]$MsiPath, [string]$ExpectedSha256, [bool]$SignatureRequired)
    $actual = (Get-FileHash -LiteralPath $MsiPath -Algorithm SHA256).Hash.ToLowerInvariant()
    Write-Log "Installer SHA-256: $actual"
    if ($ExpectedSha256) {
        if ($actual -ne $ExpectedSha256.ToLowerInvariant()) {
            throw "SHA-256 mismatch. Expected $($ExpectedSha256.ToLowerInvariant()) but the file is $actual. The installer was NOT run."
        }
        Write-Log 'SHA-256 matches the expected value.'
    }
    else {
        Write-Log 'No -Sha256 supplied: the installer hash was NOT verified.' 'WARN'
    }
    $signature = Get-AuthenticodeSignature -LiteralPath $MsiPath
    if ($signature.Status -eq 'Valid') {
        Write-Log "Authenticode signature: valid, signer $($signature.SignerCertificate.Subject)"
    }
    else {
        if ($SignatureRequired) { throw "The installer does not carry a valid Authenticode signature (status: $($signature.Status)) and -RequireValidSignature was given." }
        Write-Log "Authenticode signature: $($signature.Status). This is expected for unsigned test builds only." 'WARN'
    }
}
#endregion Common helpers

$script:ConfirmationText = 'DELETE MIGRATION STATE'

function Get-UserStateDirectory {
    # One object per user profile that has a MailBridge state directory.
    $base = [Microsoft.Win32.RegistryKey]::OpenBaseKey([Microsoft.Win32.RegistryHive]::LocalMachine, [Microsoft.Win32.RegistryView]::Registry64)
    try {
        $list = $base.OpenSubKey('SOFTWARE\Microsoft\Windows NT\CurrentVersion\ProfileList')
        if ($null -eq $list) { return }
        try {
            foreach ($sid in $list.GetSubKeyNames()) {
                # Real user accounts only: domain / local accounts (S-1-5-21-...) and Entra ID accounts (S-1-12-1-...).
                if ($sid -notmatch '^S-1-5-21-' -and $sid -notmatch '^S-1-12-1-') { continue }
                $key = $list.OpenSubKey($sid)
                if ($null -eq $key) { continue }
                try { $profilePath = [string]$key.GetValue('ProfileImagePath') }
                finally { $key.Close() }
                if ([string]::IsNullOrWhiteSpace($profilePath)) { continue }
                $statePath = Join-Path $profilePath 'AppData\Local\SnelsonServer\MailBridge'
                if (Test-Path -LiteralPath $statePath -PathType Container) {
                    [pscustomobject]@{ Sid = $sid; ProfilePath = $profilePath; StatePath = $statePath }
                }
            }
        }
        finally { $list.Close() }
    }
    finally { $base.Close() }
}

function Remove-DirectoryTree {
    # Deletes a directory tree WITHOUT following junctions or symbolic links: a link is removed, its target is not.
    param([string]$Path)
    $info = New-Object System.IO.DirectoryInfo($Path)
    if (-not $info.Exists) { return }
    if (($info.Attributes -band [System.IO.FileAttributes]::ReparsePoint) -ne 0) {
        $info.Delete()
        return
    }
    foreach ($child in $info.GetDirectories()) { Remove-DirectoryTree -Path $child.FullName }
    foreach ($file in $info.GetFiles()) {
        $file.Attributes = [System.IO.FileAttributes]::Normal
        $file.Delete()
    }
    $info.Delete()
}

$exitCode = 1
try {
    # ---- arguments
    if ($RemoveUserData) {
        if ($ConfirmRemoveUserData -cne $script:ConfirmationText) {
            Write-Host "ERROR: -RemoveUserData requires -ConfirmRemoveUserData '$($script:ConfirmationText)' (exact text, case-sensitive). Nothing was changed."
            exit 2
        }
    }
    elseif ($ConfirmRemoveUserData) {
        Write-Host 'ERROR: -ConfirmRemoveUserData was given without -RemoveUserData. Nothing was changed.'
        exit 2
    }

    if (-not (Test-IsElevated)) {
        Write-Host 'ERROR: this script must run elevated (as SYSTEM or as an administrator).'
        exit 1
    }

    # ---- logging
    if (-not $LogDirectory) { $LogDirectory = Join-Path $script:DataRoot 'Logs' }
    if ($LogDirectory.TrimEnd('\') -ieq (Join-Path $script:DataRoot 'Logs')) { Initialize-AdminDirectory -Path $LogDirectory }
    elseif (-not (Test-Path -LiteralPath $LogDirectory)) { New-Item -ItemType Directory -Path $LogDirectory -Force | Out-Null }
    $stamp = [DateTime]::UtcNow.ToString('yyyyMMddTHHmmssZ')
    $script:LogFile = Join-Path $LogDirectory "Uninstall-MailBridge-$stamp.log"

    Write-Log "Uninstall-MailBridge starting on $env:COMPUTERNAME as $([System.Security.Principal.WindowsIdentity]::GetCurrent().Name)"
    if ($RemoveUserData) {
        Write-Log 'WARNING: -RemoveUserData was confirmed. Per-user migration state will be DELETED after the uninstall.' 'WARN'
        Write-Log 'WARNING: deleting migration state destroys the record of what was already copied and which target items MailBridge owns (ownership and duplicate-prevention knowledge). A later migration of the same mailbox starts from nothing.' 'WARN'
        Write-Log 'Mailbox content is never deleted: nothing in Outlook, PST files, the source mail server or Microsoft 365 is removed.' 'WARN'
    }
    else {
        Write-Log 'Per-user migration state (%LocalAppData%\SnelsonServer\MailBridge) will be kept.'
    }

    # ---- uninstall
    $products = @(Get-InstalledMailBridge)
    $exitCode = 0
    if ($products.Count -eq 0) {
        Write-Log 'MailBridge is not installed. Nothing to uninstall.'
    }
    $index = 0
    foreach ($product in $products) {
        $index++
        $msiLog = Join-Path $LogDirectory "Uninstall-MailBridge-$stamp-msi-$index.log"
        $arguments = '/x {0} /qn /norestart REBOOT=ReallySuppress /l*v "{1}"' -f $product.ProductCode, $msiLog
        Write-Log "Uninstalling version $($product.DisplayVersion): msiexec $arguments"
        $msiExit = Invoke-Msiexec -Arguments $arguments
        if ($msiExit -eq 1605) {
            Write-Log 'msiexec 1605: the product was already removed.'
            continue
        }
        $mapped = ConvertTo-ScriptExitCode -MsiExitCode $msiExit
        Write-Log "msiexec exit code: $msiExit (mapped: $mapped). Verbose log: $msiLog"
        if ($mapped -eq 1) { $exitCode = 1 }
        elseif ($mapped -eq 3010 -and $exitCode -eq 0) { $exitCode = 3010 }
    }

    if ($exitCode -ne 1) {
        $remaining = @(Get-InstalledMailBridge)
        if ($remaining.Count -gt 0) {
            Write-Log 'msiexec reported success but MailBridge is still registered.' 'ERROR'
            $exitCode = 1
        }
        elseif ($products.Count -gt 0) {
            Write-Log 'MailBridge was uninstalled.'
            if ($exitCode -eq 3010) { Write-Log 'A restart is required to finish removing files that were in use. The computer was NOT restarted.' 'WARN' }
        }
    }

    # ---- optional, explicitly confirmed removal of per-user migration state
    if ($RemoveUserData) {
        if ($exitCode -eq 1) {
            Write-Log 'The uninstall did not succeed, so NO user data was removed.' 'ERROR'
        }
        else {
            $running = @(Get-Process -Name 'MailBridge', 'MailBridge.UI', 'MailBridge.Agent', 'MailBridge.OutlookHelper' -ErrorAction SilentlyContinue)
            if ($running.Count -gt 0) {
                Write-Log "$($running.Count) MailBridge process(es) are still running (a user is still signed in with the old version loaded). NO user data was removed. Ask the users to sign out, or restart the computer, then run this script again." 'ERROR'
                $exitCode = 1
            }
            else {
                $targets = @(Get-UserStateDirectory)
                if ($targets.Count -eq 0) { Write-Log 'No per-user migration state was found.' }
                foreach ($target in $targets) {
                    try {
                        Remove-DirectoryTree -Path $target.StatePath
                        Write-Log "Deleted migration state: $($target.StatePath)" 'WARN'
                        $companyDirectory = Split-Path -Parent $target.StatePath
                        if ((Test-Path -LiteralPath $companyDirectory) -and -not (Test-IsReparsePoint -Path $companyDirectory) -and
                            @(Get-ChildItem -LiteralPath $companyDirectory -Force).Count -eq 0) {
                            Remove-Item -LiteralPath $companyDirectory -Force
                        }
                    }
                    catch {
                        Write-Log "Could not delete $($target.StatePath): $($_.Exception.Message)" 'ERROR'
                        $exitCode = 1
                    }
                }
                Write-Log 'Mailbox content was not touched.'
            }
        }
    }
}
catch {
    Write-Log "Uninstall failed: $($_.Exception.Message)" 'ERROR'
    $exitCode = 1
}
exit $exitCode
