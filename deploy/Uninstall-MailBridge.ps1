#Requires -Version 5.1
<#
.SYNOPSIS
    Silently uninstalls SnelsonServer MailBridge. Per-user migration state is kept unless its deletion is explicitly confirmed.

.DESCRIPTION
    Intended for RMM tools (NinjaOne or any other) and for manual use from an elevated PowerShell prompt.
    Run as SYSTEM or as an administrator.

    Ordinary uninstall (no switches) runs  msiexec /x {ProductCode} /qn /norestart REBOOT=ReallySuppress
    for every registered MailBridge product and removes: the program files, the Start-menu shortcut, the
    sign-in (Run) entry and the Health snapshot directory. It LEAVES every user's migration state in
    %LocalAppData%\SnelsonServer\MailBridge (state.db, logs, token cache, settings) so that a later
    reinstall continues where it stopped, and it leaves the deployment logs in
    %ProgramData%\SnelsonServer\MailBridge\Logs and the machine-wide settings in
    HKLM\SOFTWARE\SnelsonServer\MailBridge (for example EntraClientId).

    Deleting migration state is a separate, deliberate act:
        -RemoveUserData -ConfirmRemoveUserData 'DELETE MIGRATION STATE'
    Both parameters are required and the confirmation text must match exactly (case-sensitive).
    WARNING: the migration state records which messages MailBridge has already copied and which target
    items it owns. Deleting it destroys that ownership and duplicate-prevention knowledge: a later
    migration of the same mailbox starts from nothing and has to rediscover existing items by
    correlation, with a higher risk of duplicates. Deleting migration state NEVER deletes mailbox
    content: nothing in Outlook, in PST files, on the source mail server or in Microsoft 365 is removed.
    (One user can remove that user's own state without this script, while MailBridge is still installed:
    MailBridge.exe --remove-local-state --confirm "DELETE MIGRATION STATE". That also signs the user out.)

    How the state is deleted, given that this script runs with full privileges inside directories that
    belong to ordinary users:
      * Only  <profile>\AppData\Local\SnelsonServer\MailBridge  is deleted, for the profiles listed in the
        registry ProfileList whose path is a plain path on a local drive. A redirected LocalAppData is not
        followed.
      * Every directory and file is opened without following links, and its REAL location (as Windows
        reports it for the open handle) must be exactly where it is expected inside that profile.
        Anything else stops the removal for that profile with an error. Deletion happens through that
        same open handle, so there is no moment between checking an item and deleting it in which the
        item could be exchanged for a link to somewhere else.
      * A junction or symbolic link found inside the state directory is removed as a link; what it
        points to is never opened, listed or deleted.
      * User data is only removed after a successful uninstall and only when no MailBridge process is
        still running.
    The handle-based deletion needs a small piece of compiled code (Add-Type). Where PowerShell may not
    compile code (an application control policy, constrained language mode) the script stops before it
    uninstalls anything and removes no user data. A read-only file inside the state directory is
    deleted on Windows 10 version 1809 and later; on older systems it is reported and left in place.

    Logs: %ProgramData%\SnelsonServer\MailBridge\Logs\Uninstall-MailBridge-<UTC timestamp>.log and ...-msi.log.

    NOTE: written on a Linux host and tested there with deploy\tests\Test-DeployLogic.ps1; its author has
    not run it on Windows. See installer\README.md ("Not yet validated on Windows").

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
      2     invalid arguments (for example -RemoveUserData without the exact confirmation text, or an
            unknown parameter)

    The parameters are deliberately declared without validation attributes: a value PowerShell itself
    rejected would end the script with exit code 1 before it could return the documented code 2.
#>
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
$script:DataRoot = Join-Path ([string]$env:ProgramData) 'SnelsonServer\MailBridge'
$script:LogFile = $null

# ---- pure logic (no file, registry or process access; exercised by deploy\tests\Test-DeployLogic.ps1)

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

function Get-InstallAction {
    # What installing a package means, given what is installed. The MSI is a major upgrade that also accepts
    # an equal version (installer\Package.wxs, MajorUpgrade AllowSameVersionUpgrades="yes"), so:
    #   Install    nothing is installed
    #   Upgrade    an older version is installed (or its version cannot be read: Windows Installer decides)
    #   None       this very package (same ProductCode) is installed
    #   Reinstall  the same version from another build is installed; the new build replaces it
    #   Downgrade  a newer version is installed; the MSI refuses
    #   Invalid    the package's own version cannot be read
    param([string]$InstalledVersion, [string]$InstalledProductCode, [string]$PackageVersion, [string]$PackageProductCode)
    $package = ConvertTo-ProductVersion -Text $PackageVersion
    if ($null -eq $package) { return 'Invalid' }
    if ([string]::IsNullOrWhiteSpace($InstalledVersion) -and [string]::IsNullOrWhiteSpace($InstalledProductCode)) { return 'Install' }
    $installed = ConvertTo-ProductVersion -Text $InstalledVersion
    if ($null -eq $installed) { return 'Upgrade' }
    $order = [int]$installed.CompareTo($package)
    if ($order -gt 0) { return 'Downgrade' }
    if ($order -lt 0) { return 'Upgrade' }
    $a = ([string]$InstalledProductCode).Trim().Trim('{', '}')
    $b = ([string]$PackageProductCode).Trim().Trim('{', '}')
    if ($a.Length -gt 0 -and $a -ieq $b) { return 'None' }
    return 'Reinstall'
}

function Select-InstalledProduct {
    # Which registered product a package is compared with: the one that has the package's own ProductCode
    # when that is registered, otherwise the newest. $Products: objects with a ProductCode, newest first.
    param([object[]]$Products, [string]$PackageProductCode)
    if ($null -eq $Products -or $Products.Count -eq 0) { return $null }
    $wanted = ([string]$PackageProductCode).Trim().Trim('{', '}')
    foreach ($product in $Products) {
        if ($wanted.Length -gt 0 -and ([string]$product.ProductCode).Trim().Trim('{', '}') -ieq $wanted) { return $product }
    }
    return $Products[0]
}

function Get-InstallerArgumentProblem {
    # What is wrong with the arguments that name the installer, or '' when they are acceptable.
    param([string]$InstallerPath, [string]$Sha256)
    if ([string]::IsNullOrWhiteSpace($InstallerPath)) { return '-InstallerPath is required: a local path, a UNC path or an https:// URL of the MSI.' }
    if ($InstallerPath -match '^\s*http://') { return 'plain http:// sources are refused. Use https://, a UNC path or a local path.' }
    $hash = ([string]$Sha256).Trim()
    if ($hash.Length -gt 0 -and $hash -notmatch '^[0-9A-Fa-f]{64}$') { return '-Sha256 must be 64 hexadecimal characters.' }
    if ($hash.Length -eq 0 -and $InstallerPath -match '^\s*https://') { return '-Sha256 is mandatory when the installer is downloaded from a URL.' }
    return ''
}

function Test-GuidText {
    # $true for a GUID in the plain form 8-4-4-4-12 (what the Entra admin centre shows).
    param([string]$Text)
    return (([string]$Text).Trim() -match '^[0-9a-fA-F]{8}-([0-9a-fA-F]{4}-){3}[0-9a-fA-F]{12}$')
}

# ---- everything below touches the computer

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
    return (([int]$item.Attributes -band [int][System.IO.FileAttributes]::ReparsePoint) -ne 0)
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
    $companyRoot = Join-Path ([string]$env:ProgramData) 'SnelsonServer'
    foreach ($candidate in @($companyRoot, $script:DataRoot, $Path)) {
        if (-not (Test-Path -LiteralPath $candidate)) { New-Item -ItemType Directory -Path $candidate -Force | Out-Null }
        if (Test-IsReparsePoint -Path $candidate) { throw "Refusing to use '$candidate': it is a reparse point (junction or symbolic link)." }
    }
    Set-AdminOnlyAcl -Path $Path
}

function New-StagingDirectory {
    # A fresh, randomly named, administrators-only directory for the MSI.
    $path = Join-Path ([string]$env:SystemRoot) ('Temp\MailBridge-' + [guid]::NewGuid().ToString('N'))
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
                        $text = [string]$key.GetValue('DisplayVersion')
                        $parsed = ConvertTo-ProductVersion -Text $text
                        if ($null -eq $parsed) { $parsed = New-Object System.Version(0, 0, 0) }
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
    param([string]$MsiPath, [string]$Property)
    if ($Property -notmatch '^[A-Za-z_][A-Za-z0-9_.]*$') { throw "Not a Windows Installer property name: $Property" }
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
    $msiexec = Join-Path ([string]$env:SystemRoot) 'System32\msiexec.exe'
    $attempt = 0
    while ($true) {
        $attempt++
        $process = Start-Process -FilePath $msiexec -ArgumentList $Arguments -Wait -PassThru -WindowStyle Hidden
        $code = [int]$process.ExitCode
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

function Get-RemoveDataArgumentProblem {
    # What is wrong with the two data-removal arguments, or '' when they are acceptable. Pure.
    param([bool]$RemoveUserData, [string]$Confirmation)
    if ($RemoveUserData) {
        if ([string]$Confirmation -cne $script:ConfirmationText) {
            return "-RemoveUserData requires -ConfirmRemoveUserData '$($script:ConfirmationText)' (exact text, case-sensitive)."
        }
        return ''
    }
    if (-not [string]::IsNullOrEmpty($Confirmation)) { return '-ConfirmRemoveUserData was given without -RemoveUserData.' }
    return ''
}

function Get-ProfileStatePath {
    # The migration state directory of one user profile, or '' when the profile path is not a plain,
    # absolute path on a local drive; nothing is ever deleted for such a profile. Pure: no file access.
    param([string]$ProfilePath)
    $text = ([string]$ProfilePath).Trim()
    while ($text.Length -gt 3 -and $text.EndsWith('\')) { $text = $text.Substring(0, $text.Length - 1) }
    if ($text -notmatch '^[A-Za-z]:\\[^\\]') { return '' }
    foreach ($segment in $text.Substring(3).Split('\')) {
        if ($segment.Length -eq 0) { return '' }
        if ($segment -match '[<>:"/|?*\x00-\x1F]') { return '' }
        if ($segment -eq '.' -or $segment -eq '..') { return '' }
        # Windows silently drops a trailing dot or space, so such a name would open something else.
        if ($segment.EndsWith('.') -or $segment.EndsWith(' ')) { return '' }
    }
    return $text + '\AppData\Local\SnelsonServer\MailBridge'
}

function Test-UserAccountSid {
    # Real user accounts only: domain and local accounts (S-1-5-21-...) and Entra ID accounts (S-1-12-1-...). Pure.
    param([string]$Sid)
    return ([string]$Sid -match '^S-1-5-21-(\d+-){3}\d+$' -or [string]$Sid -match '^S-1-12-1-(\d+-){3}\d+$')
}

function Get-InnermostMessage {
    # The message of the innermost exception: PowerShell wraps what a .NET method throws.
    param($ErrorRecord)
    $exception = $ErrorRecord.Exception
    while ($null -ne $exception.InnerException) { $exception = $exception.InnerException }
    return [string]$exception.Message
}

function Get-UserProfileDirectory {
    # One object per user profile registered on this computer (registry ProfileList, 64-bit view).
    $base = [Microsoft.Win32.RegistryKey]::OpenBaseKey([Microsoft.Win32.RegistryHive]::LocalMachine, [Microsoft.Win32.RegistryView]::Registry64)
    try {
        $list = $base.OpenSubKey('SOFTWARE\Microsoft\Windows NT\CurrentVersion\ProfileList')
        if ($null -eq $list) { return }
        try {
            foreach ($sid in $list.GetSubKeyNames()) {
                if (-not (Test-UserAccountSid -Sid $sid)) { continue }
                $key = $list.OpenSubKey($sid)
                if ($null -eq $key) { continue }
                try { $profilePath = [string]$key.GetValue('ProfileImagePath') }
                finally { $key.Close() }
                if ([string]::IsNullOrWhiteSpace($profilePath)) { continue }
                [pscustomobject]@{ Sid = $sid; ProfilePath = $profilePath }
            }
        }
        finally { $list.Close() }
    }
    finally { $base.Close() }
}

# Deleting inside a directory an ordinary user controls, with SYSTEM's privileges, must never follow a
# junction or symbolic link, and must leave no gap between looking at an item and deleting it. Windows
# PowerShell has no cmdlet that does that, hence this small class (plain C# 5, compiled by Add-Type):
#   * every item is opened with FILE_FLAG_OPEN_REPARSE_POINT, so a link is opened as a link;
#   * the open handle is asked where the item really is; that must be the expected path exactly;
#   * the item is deleted through the same handle (no second look-up by name);
#   * a directory's handle stays open, without delete sharing, while its children are dealt with, so
#     the directory cannot be renamed or replaced meanwhile. Names of children are listed by path, but a
#     name is only ever a candidate: each child goes through the same open-and-verify step, so listing
#     the wrong place could at worst make the removal stop with an error.
# No attribute, permission or content of any file is changed; names are removed and nothing else.
$script:SafeDeleteSource = @'
using System;
using System.ComponentModel;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace SnelsonServer.MailBridge.Deploy
{
    public static class SafeDelete
    {
        private const uint AccessDelete = 0x00010000;
        private const uint AccessSynchronize = 0x00100000;
        private const uint AccessReadAttributes = 0x00000080;
        private const uint ShareRead = 0x00000001;
        private const uint ShareWrite = 0x00000002;
        private const uint OpenExisting = 3;
        private const uint FlagBackupSemantics = 0x02000000;
        private const uint FlagOpenReparsePoint = 0x00200000;
        private const uint AttributeDirectory = 0x00000010;
        private const uint AttributeReparsePoint = 0x00000400;
        private const int ClassDispositionInfo = 4;
        private const int ClassAttributeTagInfo = 9;
        private const int ClassDispositionInfoEx = 21;
        private const uint DispositionDelete = 0x00000001;
        private const uint DispositionPosixSemantics = 0x00000002;
        private const uint DispositionIgnoreReadOnly = 0x00000010;
        private const int ErrorFileNotFound = 2;
        private const int ErrorPathNotFound = 3;
        private const int MaximumDepth = 64;
        private const string Prefix = @"\\?\";

        [StructLayout(LayoutKind.Sequential)]
        private struct AttributeTagInfo
        {
            public uint FileAttributes;
            public uint ReparseTag;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct DispositionInfo
        {
            public byte DeleteFile;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct DispositionInfoEx
        {
            public uint Flags;
        }

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern SafeFileHandle CreateFileW(string fileName, uint desiredAccess, uint shareMode, IntPtr securityAttributes, uint creationDisposition, uint flagsAndAttributes, IntPtr templateFile);

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern uint GetFinalPathNameByHandleW(SafeFileHandle file, StringBuilder filePath, uint filePathLength, uint flags);

        [DllImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool GetFileInformationByHandleEx(SafeFileHandle file, int informationClass, out AttributeTagInfo information, uint bufferSize);

        [DllImport("kernel32.dll", EntryPoint = "SetFileInformationByHandle", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool SetDisposition(SafeFileHandle file, int informationClass, ref DispositionInfo information, uint bufferSize);

        [DllImport("kernel32.dll", EntryPoint = "SetFileInformationByHandle", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool SetDispositionEx(SafeFileHandle file, int informationClass, ref DispositionInfoEx information, uint bufferSize);

        // Deletes the directory tree at 'path' (a plain absolute path on a local drive, without a trailing
        // separator). Returns the number of items removed; 0 when there is nothing at that path.
        // Throws an IOException, having deleted nothing further, as soon as anything is not exactly
        // where it is expected.
        public static int DeleteTree(string path)
        {
            if (string.IsNullOrEmpty(path)) throw new ArgumentException("A path is required.", "path");
            return DeleteEntry(path, Prefix + path, 0);
        }

        // Removes the directory at 'path' when it is a real, empty directory at exactly that location.
        // Returns false, changing nothing, in every other case.
        public static bool DeleteDirectoryIfEmpty(string path)
        {
            if (string.IsNullOrEmpty(path)) return false;
            int error;
            using (SafeFileHandle handle = Open(path, out error))
            {
                if (handle.IsInvalid) return false;
                if (!string.Equals(FinalPath(handle, path), Prefix + path, StringComparison.OrdinalIgnoreCase)) return false;
                uint attributes = Attributes(handle, path);
                if ((attributes & AttributeDirectory) == 0 || (attributes & AttributeReparsePoint) != 0) return false;
                return TryMarkForDeletion(handle, out error);
            }
        }

        private static int DeleteEntry(string path, string expected, int depth)
        {
            if (depth > MaximumDepth) throw new IOException("Refusing to go deeper than " + MaximumDepth + " levels: " + path);
            int removed = 0;
            int error;
            using (SafeFileHandle handle = Open(path, out error))
            {
                if (handle.IsInvalid)
                {
                    if (error == ErrorFileNotFound || error == ErrorPathNotFound) return 0;
                    throw new IOException("Cannot open " + path + ": " + new Win32Exception(error).Message);
                }

                string actual = FinalPath(handle, path);
                if (!string.Equals(actual, expected, StringComparison.OrdinalIgnoreCase))
                {
                    throw new IOException("Refusing to delete " + path + ": it is really at " + actual + ", which is not the expected location inside the user profile.");
                }

                uint attributes = Attributes(handle, path);
                bool isLink = (attributes & AttributeReparsePoint) != 0;
                bool isDirectory = (attributes & AttributeDirectory) != 0;
                if (isDirectory && !isLink)
                {
                    // Names only. Each child is opened and verified by the recursive call before anything happens to it.
                    foreach (string child in Directory.GetFileSystemEntries(path))
                    {
                        string name = Path.GetFileName(child);
                        if (string.IsNullOrEmpty(name)) throw new IOException("Unexpected entry in " + path);
                        removed += DeleteEntry(path + "\\" + name, expected + "\\" + name, depth + 1);
                    }
                }

                // A link is removed as a link: its target was never opened.
                if (!TryMarkForDeletion(handle, out error))
                {
                    throw new IOException("Cannot delete " + path + ": " + new Win32Exception(error).Message);
                }
                removed++;
            }
            return removed;
        }

        private static SafeFileHandle Open(string path, out int error)
        {
            SafeFileHandle handle = CreateFileW(path, AccessDelete | AccessReadAttributes | AccessSynchronize, ShareRead | ShareWrite, IntPtr.Zero, OpenExisting, FlagBackupSemantics | FlagOpenReparsePoint, IntPtr.Zero);
            error = handle.IsInvalid ? Marshal.GetLastWin32Error() : 0;
            return handle;
        }

        private static uint Attributes(SafeFileHandle handle, string path)
        {
            AttributeTagInfo information;
            if (!GetFileInformationByHandleEx(handle, ClassAttributeTagInfo, out information, (uint)Marshal.SizeOf(typeof(AttributeTagInfo))))
            {
                int error = Marshal.GetLastWin32Error();
                throw new IOException("Cannot read the attributes of " + path + ": " + new Win32Exception(error).Message);
            }
            return information.FileAttributes;
        }

        private static string FinalPath(SafeFileHandle handle, string path)
        {
            StringBuilder buffer = new StringBuilder(1024);
            uint length = GetFinalPathNameByHandleW(handle, buffer, (uint)buffer.Capacity, 0);
            if (length == 0)
            {
                int error = Marshal.GetLastWin32Error();
                throw new IOException("Cannot determine the real location of " + path + ": " + new Win32Exception(error).Message);
            }
            if (length >= (uint)buffer.Capacity)
            {
                buffer = new StringBuilder((int)length + 1);
                length = GetFinalPathNameByHandleW(handle, buffer, (uint)buffer.Capacity, 0);
                if (length == 0 || length >= (uint)buffer.Capacity) throw new IOException("Cannot determine the real location of " + path + ".");
            }
            return buffer.ToString();
        }

        private static bool TryMarkForDeletion(SafeFileHandle handle, out int error)
        {
            // Preferred: the name disappears as soon as this handle closes and a read-only file needs no
            // attribute change (Windows 10 1809 and later). Otherwise the classic request is used.
            DispositionInfoEx modern = new DispositionInfoEx();
            modern.Flags = DispositionDelete | DispositionPosixSemantics | DispositionIgnoreReadOnly;
            if (SetDispositionEx(handle, ClassDispositionInfoEx, ref modern, (uint)Marshal.SizeOf(typeof(DispositionInfoEx))))
            {
                error = 0;
                return true;
            }
            DispositionInfo classic = new DispositionInfo();
            classic.DeleteFile = 1;
            if (SetDisposition(handle, ClassDispositionInfo, ref classic, (uint)Marshal.SizeOf(typeof(DispositionInfo))))
            {
                error = 0;
                return true;
            }
            error = Marshal.GetLastWin32Error();
            return false;
        }
    }
}
'@

function Initialize-SafeDelete {
    # Compiles the class above once per PowerShell session.
    if ($null -eq ('SnelsonServer.MailBridge.Deploy.SafeDelete' -as [type])) {
        # -IgnoreWarnings: the compiler warns that the fields of the interop structures are "never assigned"
        # (Windows fills them in), and Add-Type would otherwise treat that warning as an error.
        Add-Type -TypeDefinition $script:SafeDeleteSource -Language CSharp -IgnoreWarnings
    }
}

function Remove-UserState {
    # Deletes one profile's migration state. Returns the number of items removed (0: there was none).
    # Throws, leaving the rest in place, when anything is not exactly where it is expected.
    param([string]$StatePath)
    $removed = [int][SnelsonServer.MailBridge.Deploy.SafeDelete]::DeleteTree($StatePath)
    if ($removed -gt 0) {
        # %LocalAppData%\SnelsonServer is removed too when nothing else is in it.
        [void][SnelsonServer.MailBridge.Deploy.SafeDelete]::DeleteDirectoryIfEmpty((Split-Path -Parent $StatePath))
    }
    return $removed
}

# ---- arguments: answered with exit code 2 before anything on the computer is looked at or changed
$problem = ''
if ($args.Count -gt 0) { $problem = 'unknown argument(s): ' + (@($args | ForEach-Object { [string]$_ }) -join ' ') }
if (-not $problem) { $problem = Get-RemoveDataArgumentProblem -RemoveUserData ([bool]$RemoveUserData) -Confirmation $ConfirmRemoveUserData }
if ($problem) {
    Write-Host "ERROR: $problem Nothing was changed."
    exit 2
}

$exitCode = 1
try {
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
        # Prepared before anything is uninstalled, so that a computer that cannot do the safe deletion is left untouched.
        try { Initialize-SafeDelete }
        catch {
            Write-Log "The safe deletion of user data cannot be prepared on this computer (PowerShell could not compile its helper: an application control policy or constrained language mode?): $(Get-InnermostMessage -ErrorRecord $_). Nothing was changed. Run the script without -RemoveUserData, or from an unrestricted PowerShell." 'ERROR'
            exit 1
        }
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
                $deletedAny = $false
                foreach ($entry in @(Get-UserProfileDirectory)) {
                    $statePath = Get-ProfileStatePath -ProfilePath ([string]$entry.ProfilePath)
                    if (-not $statePath) {
                        Write-Log "Skipped the profile of $($entry.Sid): its registered path is not a plain path on a local drive, so nothing is deleted there." 'WARN'
                        continue
                    }
                    try {
                        $removed = Remove-UserState -StatePath $statePath
                        if ($removed -gt 0) {
                            $deletedAny = $true
                            Write-Log "Deleted migration state: $statePath ($removed item(s))" 'WARN'
                        }
                    }
                    catch {
                        Write-Log "Could not delete $statePath completely: $(Get-InnermostMessage -ErrorRecord $_)" 'ERROR'
                        $exitCode = 1
                    }
                }
                if (-not $deletedAny -and $exitCode -ne 1) { Write-Log 'No per-user migration state was found.' }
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
