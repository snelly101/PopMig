#Requires -Version 5.1
<#
.SYNOPSIS
    Reports the health of SnelsonServer MailBridge on this computer from the per-user health snapshots.

.DESCRIPTION
    Health check for RMM tools (NinjaOne or any other). It is read-only: it reads snapshot files and
    process/registry information, changes nothing, writes no log file, sends nothing anywhere and never
    starts, signals or automates Outlook or MailBridge.

    Each signed-in user's MailBridge agent atomically writes a small JSON snapshot to
        %ProgramData%\SnelsonServer\MailBridge\Health\<DOMAIN_user>.json
    (format: see sample-health.json). Snapshots contain no credentials and no message content.

    Run as SYSTEM or as an administrator (the normal RMM case):
        every snapshot in the Health directory is read and evaluated. Nothing else is consulted; in
        particular the script does not try to reach a user's agent from Session 0.

    Run as a standard user (for example an RMM "run as logged-on user" task):
        the Health directory cannot be listed by design, so only the current user's own snapshot is read,
        and, unless -NoCli is given, "MailBridge.exe --health-check --json" is run as well; the worse of
        the two results wins.

    How each snapshot is classified (exit codes are those of the MailBridge CLI). The tests are made in
    this order and the first that applies decides, exactly as "MailBridge.exe --health-check" does:
        1  the snapshot cannot be read or parsed
        3  state is "stopped" (MailBridge was closed cleanly; decided before staleness, because a stopped
           agent no longer writes heartbeats)
        6  heartbeat older than -StaleMinutes (agent hung or not running); but
        3  when that user is known not to be signed in (this script only: the CLI cannot know)
    For a fresh snapshot of a running agent the worst of the following wins:
        5  authRequired is true (the user must sign in to Microsoft 365 again)
        4  errors, conflicts or failed items are present, state is "error" or "attention", or the snapshot
           file is not owned by the user it claims to describe
        3  sessionAvailable is false
        7  only with -RequireCutoverReady: cutoverReadiness is not "ready"
        0  none of the above

    Overall result: the worst state wins, in this order (worst first): 1, 6, 5, 4, 3, 7, 0.
    With no snapshots at all the result is 3.

    Output (standard output): one JSON document, then a one-line summary as the LAST line.
    Use -SummaryOnly or -JsonOnly to get just one of them. If the script itself fails, the lines before the
    summary say where (line number and call stack, never data).

    NOTE: written on a Linux host and tested there with deploy\tests\Test-DeployLogic.ps1; its author has
    not run it on Windows. See installer\README.md ("Not yet validated on Windows").

.PARAMETER StaleMinutes
    Age after which a heartbeat is stale, 1 to 10080. Default 10 (the product definition).

.PARAMETER IgnoreSignedOutUsers
    Do not let users who are simply signed out (stale snapshot, no session) affect the exit code, as long
    as at least one other snapshot exists. Useful on shared computers. They are still listed in the JSON.

.PARAMETER RequireCutoverReady
    Treat a healthy user whose cutoverReadiness is not "ready" as exit code 7 (cut-over gate).

.PARAMETER NoCli
    When run as a standard user, do not call MailBridge.exe; use the snapshot only.

.PARAMETER HealthDirectory
    Override the snapshot directory (testing). Default: registry value
    HKLM\Software\SnelsonServer\MailBridge\HealthDirectory, else %ProgramData%\SnelsonServer\MailBridge\Health.

.PARAMETER SummaryOnly
    Write only the one-line summary.

.PARAMETER JsonOnly
    Write only the JSON document (compressed to one line).

.EXAMPLE
    .\Get-MailBridgeHealth.ps1

.EXAMPLE
    .\Get-MailBridgeHealth.ps1 -IgnoreSignedOutUsers -SummaryOnly

.NOTES
    Exit codes (aligned with MailBridge.exe):
      0  healthy
      1  general error (unreadable snapshot, or the script itself failed)
      2  invalid arguments (unknown parameter, -StaleMinutes out of range, -SummaryOnly with -JsonOnly)
      3  agent not running / no interactive user session / no snapshots
      4  attention needed (errors, conflicts, failed items)
      5  sign-in (authentication) required
      6  stale heartbeat / stale snapshot
      7  not ready for cut-over (only with -RequireCutoverReady) or verification discrepancies reported by the CLI

    The parameters are deliberately declared without validation attributes: a value PowerShell itself
    rejected would end the script with exit code 1 before it could return the documented code 2.
#>
param(
    [string]$StaleMinutes = '10',

    [switch]$IgnoreSignedOutUsers,

    [switch]$RequireCutoverReady,

    [switch]$NoCli,

    [string]$HealthDirectory,

    [switch]$SummaryOnly,

    [switch]$JsonOnly
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

$script:MaxSnapshotBytes = 1048576
$script:StatusNames = @{ 0 = 'OK'; 1 = 'ERROR'; 2 = 'INVALID_ARGUMENTS'; 3 = 'NOT_RUNNING'; 4 = 'ATTENTION'; 5 = 'SIGN_IN_REQUIRED'; 6 = 'STALE'; 7 = 'NOT_READY' }

#region Pure logic (no file, registry, process or clock access; exercised by deploy\tests\Test-DeployLogic.ps1)

function ConvertTo-UserKey {
    # The file-name-safe key of a Windows user; a user's snapshot is <key>.json.
    # THE RULE (stated here and in src\MailBridge.Hosting\AppPaths.cs, UserKey; keep the two the same):
    # the name is DOMAIN, '_' and the user name (just the user name when there is no domain); then every
    # UTF-16 character for which System.Char.IsLetterOrDigit is false and which is not '_', '-' or '.' is
    # replaced by '_'. Nothing is removed, trimmed or case-folded.
    param([string]$Domain, [string]$User)
    $name = [string]$User
    if (-not [string]::IsNullOrEmpty($Domain)) { $name = [string]$Domain + '_' + [string]$User }
    $builder = New-Object System.Text.StringBuilder
    foreach ($character in $name.ToCharArray()) {
        $code = [int]$character
        # 95 '_', 45 '-', 46 '.'
        if ([char]::IsLetterOrDigit([char]$character) -or $code -eq 95 -or $code -eq 45 -or $code -eq 46) { [void]$builder.Append([char]$character) }
        else { [void]$builder.Append('_') }
    }
    return $builder.ToString()
}

function Get-WorstCode {
    # Worst first: 1, 6, 5, 4, 3, 7, 0. A code outside the contract counts as a general error (1).
    param([int[]]$Codes)
    if ($null -eq $Codes -or $Codes.Length -eq 0) { return 0 }
    $order = @(1, 6, 5, 4, 3, 7, 0)
    foreach ($code in $Codes) {
        if ($order -notcontains [int]$code) { return 1 }
    }
    foreach ($candidate in $order) {
        foreach ($code in $Codes) {
            if ([int]$code -eq [int]$candidate) { return [int]$candidate }
        }
    }
    return 1
}

function ConvertTo-StaleMinutes {
    # The -StaleMinutes argument as a whole number from 1 to 10080, or $null when it is not one.
    param([string]$Text)
    $trimmed = ([string]$Text).Trim()
    if ($trimmed -notmatch '^[0-9]{1,5}$') { return $null }
    $value = [int]$trimmed
    if ($value -lt 1 -or $value -gt 10080) { return $null }
    return $value
}

function Get-SnapshotExitCode {
    # Classifies one readable snapshot. Returns a hashtable: Code (int) and Reasons (string[]).
    # The order is that of MailBridge.exe --health-check (src\MailBridge.Cli\Program.cs, HealthCheck):
    # "stopped" is decided before "stale", then sign-in required, then attention. Two things only this
    # script can know are added: a stale snapshot of a user who is not signed in is "not running" (3), and
    # the owner of the snapshot file.
    # $SignedIn, $SessionAvailable and $OwnerVerified are $true, $false or $null (not known).
    param(
        [string]$State,
        [bool]$Stale,
        $SignedIn,
        $SessionAvailable,
        [bool]$AuthRequired,
        [long]$Errors,
        [long]$Conflicts,
        [long]$Failed,
        $OwnerVerified,
        [bool]$RequireCutoverReady,
        [string]$CutoverReadiness
    )
    $reasons = @()
    if ([string]$State -ieq 'stopped') {
        $reasons += 'agent state is stopped'
        return @{ Code = 3; Reasons = $reasons }
    }
    if ($Stale) {
        # Everything else in a stale snapshot is out of date, so only staleness is judged.
        if ($null -ne $SignedIn -and -not [bool]$SignedIn) {
            $reasons += 'the user is not signed in'
            return @{ Code = 3; Reasons = $reasons }
        }
        return @{ Code = 6; Reasons = $reasons }
    }
    $codes = @(0)
    if ($AuthRequired) { $codes += 5; $reasons += 'Microsoft 365 sign-in required' }
    if ([string]$State -ieq 'error') { $codes += 4; $reasons += 'agent state is error' }
    if ([string]$State -ieq 'attention') { $codes += 4; $reasons += 'agent state is attention (sign-in, conflicts or operations waiting for a decision)' }
    if ($Errors -gt 0) { $codes += 4; $reasons += ('{0} error(s)' -f $Errors) }
    if ($Conflicts -gt 0) { $codes += 4; $reasons += ('{0} conflict(s)' -f $Conflicts) }
    if ($Failed -gt 0) { $codes += 4; $reasons += ('{0} failed item(s)' -f $Failed) }
    if ($null -ne $OwnerVerified -and -not [bool]$OwnerVerified) { $codes += 4; $reasons += 'snapshot file is not owned by the user it describes' }
    if ($null -ne $SessionAvailable -and -not [bool]$SessionAvailable) { $codes += 3; $reasons += 'no interactive session available to the agent' }
    if ($RequireCutoverReady -and ([string]$CutoverReadiness -ine 'ready')) {
        $codes += 7
        $reasons += ("cut-over readiness is '{0}'" -f [string]$CutoverReadiness)
    }
    return @{ Code = (Get-WorstCode -Codes ([int[]]$codes)); Reasons = $reasons }
}

#endregion Pure logic

function Get-Field {
    # Safe property access under strict mode.
    param($Object, [string]$Name, $Default = $null)
    if ($null -eq $Object) { return $Default }
    $property = $Object.PSObject.Properties[$Name]
    if ($null -eq $property) { return $Default }
    $value = $property.Value
    if ($null -eq $value) { return $Default }
    return $value
}

function ConvertTo-Count {
    # A whole number from a JSON value (Windows PowerShell 5.1 yields Int32, Int64 or Decimal depending on the value).
    param($Value)
    if ($null -eq $Value) { return [long]0 }
    try { return [long]::Parse(([string]$Value), [System.Globalization.CultureInfo]::InvariantCulture) }
    catch { return [long]0 }
}

function ConvertTo-UtcTime {
    # Windows PowerShell 5.1 leaves ISO-8601 strings as strings; PowerShell 7 converts them to DateTime.
    # Returns a UTC DateTime, or $null when the value is not a time.
    param($Value)
    if ($null -eq $Value) { return $null }
    if ($Value -is [datetime]) { return ([datetime]$Value).ToUniversalTime() }
    if ($Value -is [System.DateTimeOffset]) { return ([System.DateTimeOffset]$Value).UtcDateTime }
    try {
        $styles = [System.Globalization.DateTimeStyles]::AssumeUniversal
        $parsed = [System.DateTimeOffset]::Parse(([string]$Value), [System.Globalization.CultureInfo]::InvariantCulture, $styles)
        return $parsed.UtcDateTime
    }
    catch { return $null }
}

function Format-UtcTime {
    param($Value)
    if ($null -eq $Value) { return $null }
    return ([datetime]$Value).ToString('yyyy-MM-ddTHH:mm:ssZ', [System.Globalization.CultureInfo]::InvariantCulture)
}

function Get-SignedInUser {
    # DOMAIN\user of every interactive session, taken from the owners of explorer.exe.
    # Returns @{ Known = $false } when this cannot be determined (stale snapshots are then reported as stale, code 6).
    $names = @()
    try {
        foreach ($process in @(Get-CimInstance -ClassName Win32_Process -Filter "Name = 'explorer.exe'")) {
            $owner = Invoke-CimMethod -InputObject $process -MethodName GetOwner
            if ($null -ne $owner -and [int]$owner.ReturnValue -eq 0) {
                $names += ('{0}\{1}' -f [string]$owner.Domain, [string]$owner.User)
            }
        }
    }
    catch {
        return @{ Known = $false; Names = @() }
    }
    return @{ Known = $true; Names = $names }
}

function Test-SnapshotOwner {
    # $true: the file is owned by the user it describes, or by SYSTEM / Administrators.
    # $false: owned by somebody else (possible spoofing). $null: could not be determined.
    param([string]$Path, [string]$User)
    try {
        $sidType = [System.Security.Principal.SecurityIdentifier]
        $ownerSid = [string](Get-Acl -LiteralPath $Path).GetOwner($sidType).Value
        if ($ownerSid -eq 'S-1-5-18' -or $ownerSid -eq 'S-1-5-32-544') { return $true }
        if ([string]::IsNullOrWhiteSpace($User)) { return $null }
        $userSid = [string](New-Object System.Security.Principal.NTAccount($User)).Translate($sidType).Value
        return ($ownerSid -eq $userSid)
    }
    catch {
        return $null
    }
}

function Get-SnapshotReport {
    # Reads and classifies one snapshot file. Always returns an ordered dictionary with an exitCode.
    # $SignedInUsers: array of DOMAIN\user, or $null when the signed-in users are not known.
    param([System.IO.FileInfo]$File, [datetime]$NowUtc, $SignedInUsers, [int]$StaleAfterMinutes, [bool]$CutoverGate)

    $report = [ordered]@{
        file                = [string]$File.Name
        user                = $null
        exitCode            = 1
        status              = [string]$script:StatusNames[1]
        reasons             = @()
        signedIn            = $null
        heartbeat           = $null
        ageMinutes          = $null
        stale               = $null
        state               = $null
        sessionAvailable    = $null
        authRequired        = $null
        activeAccounts      = $null
        activeMappings      = $null
        progress            = $null
        bytesCopied         = $null
        queueDepth          = $null
        pendingMoves        = $null
        conflicts           = $null
        errors              = $null
        lastSuccessfulCheck = $null
        cutoverReadiness    = $null
        version             = $null
        ownerVerified       = $null
    }
    $reasons = @()

    # ---- read
    $snapshot = $null
    try {
        if (([int]$File.Attributes -band [int][System.IO.FileAttributes]::ReparsePoint) -ne 0) { throw 'the file is a link (reparse point)' }
        if ([long]$File.Length -gt [long]$script:MaxSnapshotBytes) { throw "the file is larger than $($script:MaxSnapshotBytes) bytes" }
        $text = [System.IO.File]::ReadAllText($File.FullName, [System.Text.Encoding]::UTF8)
        $snapshot = $text | ConvertFrom-Json
        if ($null -eq $snapshot -or $snapshot -is [array] -or $snapshot -is [string] -or $snapshot -is [ValueType]) { throw 'the content is not a JSON object' }
    }
    catch {
        $reasons += ('unreadable snapshot: {0}' -f [string]$_.Exception.Message)
        $report.reasons = $reasons
        return $report
    }

    # ---- copy the informative fields
    $user = [string](Get-Field $snapshot 'user' '')
    $state = [string](Get-Field $snapshot 'state' '')
    $report.user = $user
    $report.state = $state
    $sessionAvailable = Get-Field $snapshot 'sessionAvailable'
    if ($null -ne $sessionAvailable) { $sessionAvailable = [bool]$sessionAvailable }
    $report.sessionAvailable = $sessionAvailable
    $authRequired = [bool](Get-Field $snapshot 'authRequired' $false)
    $report.authRequired = $authRequired
    $report.activeAccounts = ConvertTo-Count (Get-Field $snapshot 'activeAccounts')
    $report.activeMappings = ConvertTo-Count (Get-Field $snapshot 'activeMappings')
    $progress = Get-Field $snapshot 'progress'
    $failed = ConvertTo-Count (Get-Field $progress 'failed')
    $report.progress = [ordered]@{
        inScope = ConvertTo-Count (Get-Field $progress 'inScope')
        done    = ConvertTo-Count (Get-Field $progress 'done')
        pending = ConvertTo-Count (Get-Field $progress 'pending')
        failed  = $failed
    }
    $report.bytesCopied = ConvertTo-Count (Get-Field $snapshot 'bytesCopied')
    $report.queueDepth = ConvertTo-Count (Get-Field $snapshot 'queueDepth')
    $report.pendingMoves = ConvertTo-Count (Get-Field $snapshot 'pendingMoves')
    $conflicts = ConvertTo-Count (Get-Field $snapshot 'conflicts')
    $errors = ConvertTo-Count (Get-Field $snapshot 'errors')
    $report.conflicts = $conflicts
    $report.errors = $errors
    $report.lastSuccessfulCheck = Format-UtcTime (ConvertTo-UtcTime (Get-Field $snapshot 'lastSuccessfulCheck'))
    $cutoverReadiness = [string](Get-Field $snapshot 'cutoverReadiness' '')
    $report.cutoverReadiness = $cutoverReadiness
    $report.version = [string](Get-Field $snapshot 'version' '')

    $signedIn = $null
    if ($null -ne $SignedInUsers -and $user.Length -gt 0) {
        $signedIn = $false
        foreach ($name in $SignedInUsers) {
            if ([string]$name -ieq $user) { $signedIn = $true }
        }
    }
    $report.signedIn = $signedIn
    $ownerVerified = Test-SnapshotOwner -Path $File.FullName -User $user
    $report.ownerVerified = $ownerVerified

    # ---- heartbeat
    $heartbeat = ConvertTo-UtcTime (Get-Field $snapshot 'heartbeat')
    $isStale = $true
    if ($null -eq $heartbeat) {
        $reasons += 'no valid heartbeat in the snapshot'
    }
    else {
        $age = [double]($NowUtc - [datetime]$heartbeat).TotalMinutes
        $report.heartbeat = Format-UtcTime $heartbeat
        $report.ageMinutes = [math]::Round($age, 1)
        $isStale = ($age -gt [double]$StaleAfterMinutes)
        if ($isStale) { $reasons += ('heartbeat is {0} minute(s) old (limit {1})' -f [long][math]::Floor($age), $StaleAfterMinutes) }
        elseif ($age -lt -5.0) { $reasons += 'heartbeat is in the future: check the clock on this computer' }
    }
    $report.stale = $isStale

    # ---- classify
    $verdict = Get-SnapshotExitCode -State $state -Stale $isStale -SignedIn $signedIn -SessionAvailable $sessionAvailable -AuthRequired $authRequired `
        -Errors $errors -Conflicts $conflicts -Failed $failed -OwnerVerified $ownerVerified -RequireCutoverReady $CutoverGate -CutoverReadiness $cutoverReadiness
    foreach ($reason in $verdict.Reasons) { $reasons += [string]$reason }
    $code = [int]$verdict.Code
    $report.exitCode = $code
    $report.status = [string]$script:StatusNames[$code]
    $report.reasons = $reasons
    return $report
}

function Get-RegistryText {
    # One string value below HKLM\SOFTWARE\SnelsonServer\MailBridge (64-bit view), or '' when absent or unreadable.
    param([string]$Name)
    try {
        $base = [Microsoft.Win32.RegistryKey]::OpenBaseKey([Microsoft.Win32.RegistryHive]::LocalMachine, [Microsoft.Win32.RegistryView]::Registry64)
        try {
            $key = $base.OpenSubKey('SOFTWARE\SnelsonServer\MailBridge')
            if ($null -eq $key) { return '' }
            try { return [string]$key.GetValue($Name) }
            finally { $key.Close() }
        }
        finally { $base.Close() }
    }
    catch {
        return ''
    }
}

function Get-InstallFolder {
    $value = Get-RegistryText -Name 'InstallFolder'
    if (-not [string]::IsNullOrWhiteSpace($value)) { return $value }
    return (Join-Path ([string]$env:ProgramFiles) 'SnelsonServer\MailBridge')
}

function Get-DefaultHealthDirectory {
    $value = Get-RegistryText -Name 'HealthDirectory'
    if (-not [string]::IsNullOrWhiteSpace($value)) { return $value }
    return (Join-Path ([string]$env:ProgramData) 'SnelsonServer\MailBridge\Health')
}

function Invoke-HealthCli {
    # Runs "MailBridge.exe --health-check --json" as the current (non-elevated) user.
    param([string]$CliPath)
    $result = [ordered]@{ path = $CliPath; exitCode = $null; output = $null; note = $null }
    # Windows PowerShell 5.1 turns redirected native stderr into terminating errors under 'Stop'.
    $ErrorActionPreference = 'Continue'
    try {
        $lines = & $CliPath '--health-check' '--json' 2>$null
        $result.exitCode = [int]$LASTEXITCODE
        $text = (@($lines) -join "`n").Trim()
        if ($text) {
            try { $result.output = $text | ConvertFrom-Json }
            catch { $result.note = 'the CLI output was not valid JSON' }
        }
    }
    catch {
        $result.exitCode = 1
        $result.note = ('the CLI could not be run: {0}' -f [string]$_.Exception.Message)
    }
    return $result
}

# =============================================================================================== main
# Invalid arguments are answered with exit code 2, as documented.
if ($args.Count -gt 0) {
    Write-Output ('MailBridge health: INVALID_ARGUMENTS (exit 2) | unknown argument(s): {0}' -f (@($args | ForEach-Object { [string]$_ }) -join ' '))
    exit 2
}
$staleAfter = ConvertTo-StaleMinutes -Text $StaleMinutes
if ($null -eq $staleAfter) {
    Write-Output 'MailBridge health: INVALID_ARGUMENTS (exit 2) | -StaleMinutes must be a whole number from 1 to 10080'
    exit 2
}
if ($SummaryOnly -and $JsonOnly) {
    Write-Output 'MailBridge health: INVALID_ARGUMENTS (exit 2) | -SummaryOnly and -JsonOnly cannot be combined'
    exit 2
}

try {
    $nowUtc = [DateTime]::UtcNow
    # Who runs this, and with what rights. When Windows does not say, the script works as a standard user.
    $runAs = [string][Environment]::UserName
    $isElevated = $false
    try {
        $identity = [System.Security.Principal.WindowsIdentity]::GetCurrent()
        $principal = New-Object System.Security.Principal.WindowsPrincipal($identity)
        $runAs = [string]$identity.Name
        $isElevated = ([bool]$identity.IsSystem) -or ([bool]$principal.IsInRole([System.Security.Principal.WindowsBuiltInRole]::Administrator))
    }
    catch {
        $isElevated = $false
    }

    if (-not $HealthDirectory) { $HealthDirectory = Get-DefaultHealthDirectory }
    $mode = 'currentUser'
    if ($isElevated) { $mode = 'allUsers' }

    $reports = @()
    $notes = @()
    $cli = $null
    $installFolder = Get-InstallFolder
    $installed = [bool](Test-Path -LiteralPath (Join-Path $installFolder 'MailBridge.exe') -PathType Leaf)
    if (-not $installed) { $notes += 'MailBridge does not appear to be installed on this computer' }

    if ($mode -eq 'allUsers') {
        $signedInLookup = Get-SignedInUser
        $signedInUsers = $null
        if ([bool]$signedInLookup.Known) { $signedInUsers = @($signedInLookup.Names) }
        else { $notes += 'signed-in users could not be determined; stale snapshots are reported as stale' }
        if (Test-Path -LiteralPath $HealthDirectory -PathType Container) {
            foreach ($file in @(Get-ChildItem -LiteralPath $HealthDirectory -Filter '*.json' -File -Force | Sort-Object -Property Name)) {
                $one = Get-SnapshotReport -File $file -NowUtc $nowUtc -SignedInUsers $signedInUsers -StaleAfterMinutes $staleAfter -CutoverGate ([bool]$RequireCutoverReady)
                $reports += , $one
            }
        }
        else {
            $notes += ('health directory not found: {0}' -f $HealthDirectory)
        }
    }
    else {
        # Standard user: the directory cannot be listed (by design); open the user's own snapshot by name.
        # The name is built exactly as the agent builds it (ConvertTo-UserKey above, AppPaths.UserKey in the agent).
        $domain = [string][Environment]::UserDomainName
        $userName = [string][Environment]::UserName
        $ownName = (ConvertTo-UserKey -Domain $domain -User $userName) + '.json'
        $ownPath = Join-Path $HealthDirectory $ownName
        $ownFile = $null
        try { $ownFile = Get-Item -LiteralPath $ownPath -Force -ErrorAction Stop } catch { $ownFile = $null }
        if ($null -ne $ownFile) {
            $self = @(('{0}\{1}' -f $domain, $userName))
            $one = Get-SnapshotReport -File $ownFile -NowUtc $nowUtc -SignedInUsers $self -StaleAfterMinutes $staleAfter -CutoverGate ([bool]$RequireCutoverReady)
            $reports += , $one
        }
        else {
            $notes += ('no snapshot for the current user ({0})' -f $ownName)
        }
        if (-not $NoCli -and $installed) {
            $cli = Invoke-HealthCli -CliPath (Join-Path $installFolder 'MailBridge.exe')
        }
    }

    # ---- overall result: worst state wins
    $considered = $reports
    if ($IgnoreSignedOutUsers) {
        $active = @($reports | Where-Object { -not ([int]$_.exitCode -eq 3 -and $_.stale -eq $true -and $_.signedIn -eq $false) })
        if ($active.Count -gt 0) { $considered = $active }
    }
    $codes = @()
    foreach ($report in $considered) { $codes += [int]$report.exitCode }
    if ($null -ne $cli -and $null -ne $cli.exitCode) { $codes += [int]$cli.exitCode }
    if ($codes.Count -eq 0) {
        $codes += 3
        $notes += 'no health snapshots: MailBridge has not run for any user, or no agent is running'
    }
    $overall = [int](Get-WorstCode -Codes ([int[]]$codes))

    $counts = [ordered]@{
        snapshots      = [int]$reports.Count
        healthy        = [int]@($reports | Where-Object { [int]$_.exitCode -eq 0 }).Count
        attention      = [int]@($reports | Where-Object { [int]$_.exitCode -eq 4 }).Count
        signInRequired = [int]@($reports | Where-Object { [int]$_.exitCode -eq 5 }).Count
        stale          = [int]@($reports | Where-Object { [int]$_.exitCode -eq 6 }).Count
        notRunning     = [int]@($reports | Where-Object { [int]$_.exitCode -eq 3 }).Count
        notReady       = [int]@($reports | Where-Object { [int]$_.exitCode -eq 7 }).Count
        unreadable     = [int]@($reports | Where-Object { [int]$_.exitCode -eq 1 }).Count
    }

    # ---- one-line summary
    $detail = ''
    $worstReport = $null
    if ($overall -ne 0) {
        foreach ($report in $considered) {
            if ($null -eq $worstReport -and [int]$report.exitCode -eq $overall) { $worstReport = $report }
        }
    }
    if ($null -ne $worstReport) {
        $who = [string]$worstReport.user
        if (-not $who) { $who = [string]$worstReport.file }
        $detail = ' | {0}: {1}' -f $who, (@($worstReport.reasons) -join '; ')
    }
    elseif ($overall -ne 0 -and $notes.Count -gt 0) {
        $detail = ' | ' + [string]$notes[$notes.Count - 1]
    }
    $summary = 'MailBridge health: {0} (exit {1}) | users={2} healthy={3} attention={4} signInRequired={5} stale={6} notRunning={7} unreadable={8}{9}' -f `
        [string]$script:StatusNames[$overall], $overall, $counts.snapshots, $counts.healthy, $counts.attention, $counts.signInRequired,
        $counts.stale, $counts.notRunning, $counts.unreadable, $detail

    $document = [ordered]@{
        schema                = 1
        generatedUtc          = Format-UtcTime $nowUtc
        computer              = [string]$env:COMPUTERNAME
        mode                  = $mode
        runAs                 = $runAs
        installed             = $installed
        healthDirectory       = [string]$HealthDirectory
        staleThresholdMinutes = [int]$staleAfter
        exitCode              = $overall
        status                = [string]$script:StatusNames[$overall]
        summary               = $summary
        counts                = $counts
        notes                 = $notes
        users                 = $reports
        cli                   = $cli
    }

    if (-not $SummaryOnly) {
        if ($JsonOnly) { Write-Output (ConvertTo-Json -InputObject $document -Depth 8 -Compress) }
        else { Write-Output (ConvertTo-Json -InputObject $document -Depth 8) }
    }
    if (-not $JsonOnly) { Write-Output $summary }
    exit $overall
}
catch {
    # Where it failed (never what it was reading), so that a failure in the field can be diagnosed.
    # The summary stays the LAST line of the output.
    $line = 0
    try { $line = [int]$_.InvocationInfo.ScriptLineNumber } catch { $line = 0 }
    try {
        foreach ($frame in ([string]$_.ScriptStackTrace -split "`r?`n")) {
            if ($frame) { Write-Output ('MailBridge health: trace: {0}' -f $frame) }
        }
    }
    catch { $line = $line }
    Write-Output ('MailBridge health: ERROR (exit 1) | the health script failed at line {0}: {1}' -f $line, [string]$_.Exception.Message)
    exit 1
}
