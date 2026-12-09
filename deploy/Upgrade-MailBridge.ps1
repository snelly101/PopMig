#Requires -Version 5.1
<#
.SYNOPSIS
    Silently upgrades an existing SnelsonServer MailBridge installation to the package in the supplied MSI.

.DESCRIPTION
    Intended for RMM tools (NinjaOne or any other) and for manual use from an elevated PowerShell prompt.
    Run as SYSTEM or as an administrator.

    Differences from Install-MailBridge.ps1:
      * does nothing (exit 0) when a newer version than the MSI is installed; downgrades are never
        attempted (the MSI blocks them too, because a newer local database schema may not be readable
        by older binaries);
      * fails (exit 1) when MailBridge is not installed, unless -InstallIfMissing is given.

    What happens with a version that is already there (the same rules as Install-MailBridge.ps1; the MSI
    is a Windows Installer major upgrade that also accepts an equal version):
      * an older version installed             -> upgraded
      * this very package installed            -> nothing to do (exit 0)
      * the same version from another build    -> replaced by the new build, so that a rebuilt package
                                                  never ends up registered next to the old one
      * a newer version installed              -> nothing to do (exit 0)

    What an upgrade preserves: every user's migration state in %LocalAppData%\SnelsonServer\MailBridge
    (state.db, logs, token cache, settings). The installer never reads or writes that location.
    Health snapshots in %ProgramData%\SnelsonServer\MailBridge\Health are transient; they are removed with
    the old version and rewritten by each running agent at its next heartbeat.

    Running instances: msiexec asks the installing session's MailBridge to stop. When this script runs as
    SYSTEM there is no MailBridge in its session, so run "MailBridge.exe --shutdown" as the logged-on user
    first (see NinjaOne.md). That command stops the whole application for that user (the desktop
    application and the background agent) and returns 0 once both have exited, or 8 when one of them is
    still running after 30 seconds (--timeout changes the limit). Instances that keep running (for
    example those of other signed-in users) keep the old binaries in use; the files are replaced at the
    next restart and this script returns 3010. Outlook is never closed, signalled or automated. The
    computer is never restarted.

    Staging, SHA-256 verification, logging and exit codes are the same as Install-MailBridge.ps1.
    Logs: %ProgramData%\SnelsonServer\MailBridge\Logs\Upgrade-MailBridge-<UTC timestamp>.log and ...-msi.log.

    NOTE: written on a Linux host and tested there with deploy\tests\Test-DeployLogic.ps1; its author has
    not run it on Windows. See installer\README.md ("Not yet validated on Windows").

.PARAMETER InstallerPath
    Location of the MSI: a local path, a UNC path or an https:// URL. Plain http:// is refused. Required.

.PARAMETER Sha256
    Expected SHA-256 of the MSI (64 hexadecimal characters). When supplied, a mismatch stops the upgrade.
    Required when InstallerPath is a URL.

.PARAMETER RequireValidSignature
    Refuse to upgrade unless the MSI carries a valid Authenticode signature.

.PARAMETER InstallIfMissing
    Install when MailBridge is not present instead of failing.

.PARAMETER LogDirectory
    Directory for the log files. Default: %ProgramData%\SnelsonServer\MailBridge\Logs.

.EXAMPLE
    .\Upgrade-MailBridge.ps1 -InstallerPath '\\fileserver\deploy\SnelsonServer.MailBridge-0.2.0-x64.msi' -Sha256 '<hash>'

.NOTES
    Exit codes:
      0     upgraded successfully, or this package or a newer version is already installed
      3010  upgraded successfully; a restart is required to finish replacing files that were in use
      1     failure (not installed, hash mismatch, download failure, msiexec failure ...)
      2     invalid arguments (missing or malformed parameter, unknown parameter)

    The parameters are deliberately declared without validation attributes: a value PowerShell itself
    rejected would end the script with exit code 1 before it could return the documented code 2.
#>
param(
    [string]$InstallerPath,

    [string]$Sha256,

    [switch]$RequireValidSignature,

    [switch]$InstallIfMissing,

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

# ---- arguments: answered with exit code 2 before anything on the computer is looked at or changed
$problem = ''
if ($args.Count -gt 0) { $problem = 'unknown argument(s): ' + (@($args | ForEach-Object { [string]$_ }) -join ' ') }
if (-not $problem) { $problem = Get-InstallerArgumentProblem -InstallerPath $InstallerPath -Sha256 $Sha256 }
if ($problem) {
    Write-Host "ERROR: $problem Nothing was changed."
    exit 2
}
$Sha256 = ([string]$Sha256).Trim()

$exitCode = 1
$staging = $null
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
    $script:LogFile = Join-Path $LogDirectory "Upgrade-MailBridge-$stamp.log"
    $msiLog = Join-Path $LogDirectory "Upgrade-MailBridge-$stamp-msi.log"

    Write-Log "Upgrade-MailBridge starting on $env:COMPUTERNAME as $([System.Security.Principal.WindowsIdentity]::GetCurrent().Name)"
    $before = @(Get-InstalledMailBridge)
    if ($before.Count -eq 0) {
        if (-not $InstallIfMissing) {
            Write-Log 'MailBridge is not installed and -InstallIfMissing was not given. Nothing was changed.' 'ERROR'
            exit 1
        }
        Write-Log 'MailBridge is not installed; installing because -InstallIfMissing was given.'
    }
    foreach ($product in $before) { Write-Log "Currently installed: version $($product.DisplayVersion) ($($product.ProductCode))" }
    if ($before.Count -gt 1) { Write-Log "$($before.Count) MailBridge products are registered; there should be exactly one. Installing a package replaces every one of the same or an older version." 'WARN' }

    # ---- stage and verify
    $staging = New-StagingDirectory
    $msi = Copy-InstallerToStaging -Source $InstallerPath -StagingDirectory $staging
    Test-InstallerFile -MsiPath $msi -ExpectedSha256 $Sha256 -SignatureRequired ([bool]$RequireValidSignature)

    $msiName = Get-MsiProperty -MsiPath $msi -Property 'ProductName'
    $msiVersion = [string](Get-MsiProperty -MsiPath $msi -Property 'ProductVersion')
    $msiCode = [string](Get-MsiProperty -MsiPath $msi -Property 'ProductCode')
    if ($msiName -ne $script:ProductName) { throw "The file is not a $($script:ProductName) installer (ProductName is '$msiName')." }
    Write-Log "Installer contains $msiName version $msiVersion ($msiCode)"

    $installedVersion = ''
    $installedCode = ''
    $reference = Select-InstalledProduct -Products $before -PackageProductCode $msiCode
    if ($null -ne $reference) {
        $installedVersion = [string]$reference.DisplayVersion
        $installedCode = [string]$reference.ProductCode
    }
    $action = Get-InstallAction -InstalledVersion $installedVersion -InstalledProductCode $installedCode -PackageVersion $msiVersion -PackageProductCode $msiCode
    if ($action -eq 'Invalid') {
        throw "The installer has an unreadable ProductVersion ('$msiVersion')."
    }
    elseif ($action -eq 'Downgrade') {
        Write-Log "A newer version ($installedVersion) is installed. Downgrades are not performed. Nothing was changed." 'WARN'
        $exitCode = 0
    }
    elseif ($action -eq 'None' -and $before.Count -gt 1) {
        Write-Log "This package (version $msiVersion, $msiCode) is already installed, but $($before.Count) MailBridge products are registered and there must be exactly one. Run Uninstall-MailBridge.ps1 (it removes every registered MailBridge product and keeps each user's migration state), then install again." 'ERROR'
        $exitCode = 1
    }
    elseif ($action -eq 'None') {
        Write-Log "This package (version $msiVersion, $msiCode) is already installed. Nothing to do."
        $exitCode = 0
    }
    else {
        if ($action -eq 'Reinstall') {
            Write-Log "Version $msiVersion is already installed from another build ($installedCode). This build replaces it (same-version major upgrade). Give every released build a higher version number." 'WARN'
        }
        $running = @(Get-Process -Name 'MailBridge.UI', 'MailBridge.Agent' -ErrorAction SilentlyContinue)
        if ($running.Count -gt 0) {
            Write-Log "$($running.Count) MailBridge process(es) are running in user sessions. Files they hold open are replaced at the next restart (exit code 3010). To avoid that, run 'MailBridge.exe --shutdown' as each logged-on user first; it returns 0 once that user's MailBridge has stopped and 8 when it is still running after the time limit." 'WARN'
        }

        $arguments = '/i "{0}" /qn /norestart REBOOT=ReallySuppress /l*v "{1}"' -f $msi, $msiLog
        Write-Log "Running: msiexec $arguments"
        $msiExit = Invoke-Msiexec -Arguments $arguments
        $exitCode = ConvertTo-ScriptExitCode -MsiExitCode $msiExit
        Write-Log "msiexec exit code: $msiExit (script exit code: $exitCode). Verbose log: $msiLog"

        if ($exitCode -ne 1) {
            $after = @(Get-InstalledMailBridge)
            if ($after.Count -eq 0) {
                Write-Log 'msiexec reported success but the product is not registered.' 'ERROR'
                $exitCode = 1
            }
            elseif ($after.Count -gt 1) {
                foreach ($product in $after) { Write-Log "Registered: version $($product.DisplayVersion) ($($product.ProductCode))" 'ERROR' }
                Write-Log "msiexec reported success but $($after.Count) MailBridge products are registered and there must be exactly one. Run Uninstall-MailBridge.ps1 (it removes every registered MailBridge product and keeps each user's migration state), then install again." 'ERROR'
                $exitCode = 1
            }
            elseif ((Get-InstallAction -InstalledVersion ([string]$after[0].DisplayVersion) -InstalledProductCode ([string]$after[0].ProductCode) -PackageVersion $msiVersion -PackageProductCode $msiCode) -ne 'None') {
                Write-Log "msiexec reported success but the registered product is version $($after[0].DisplayVersion) ($($after[0].ProductCode)), not this package." 'ERROR'
                $exitCode = 1
            }
            else {
                Write-Log "Installed: version $($after[0].DisplayVersion) ($($after[0].ProductCode))"
                if ($exitCode -eq 3010) {
                    Write-Log 'A restart is required to finish replacing files that were in use. The computer was NOT restarted.' 'WARN'
                }
                Write-Log 'Per-user migration state was not touched. MailBridge starts for each user at their next sign-in (or from the Start menu).'
            }
        }
        else {
            Write-Log 'The upgrade failed. Windows Installer rolls back to the previously installed version; confirm with Detect-MailBridge.ps1 and see the verbose log.' 'ERROR'
        }
    }
}
catch {
    Write-Log "Upgrade failed: $($_.Exception.Message)" 'ERROR'
    $exitCode = 1
}
finally {
    if ($staging -and (Test-Path -LiteralPath $staging)) {
        try { Remove-Item -LiteralPath $staging -Recurse -Force } catch { Write-Log "Could not remove the staging directory ${staging}: $($_.Exception.Message)" 'WARN' }
    }
}
exit $exitCode
