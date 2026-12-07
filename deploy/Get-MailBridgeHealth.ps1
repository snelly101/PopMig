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

    How each snapshot is classified (exit codes are those of the MailBridge CLI):
        1  the snapshot cannot be read or parsed
        6  heartbeat older than -StaleMinutes while the user is signed in (agent hung or not running)
        3  heartbeat older than -StaleMinutes and the user is not signed in; or sessionAvailable is false;
           or state is "stopped"
        5  authRequired is true (the user must sign in to Microsoft 365 again)
        4  errors, conflicts or failed items are present, state is "error", or the snapshot file is not
           owned by the user it claims to describe
        7  only with -RequireCutoverReady: cutoverReadiness is not "ready"
        0  none of the above
    A stale snapshot is judged on its staleness alone: its other fields are out of date.

    Overall result: the worst state wins, in this order (worst first): 1, 6, 5, 4, 3, 7, 0.
    With no snapshots at all the result is 3.

    Output (standard output): one JSON document, then a one-line summary as the LAST line.
    Use -SummaryOnly or -JsonOnly to get just one of them.

    NOTE: authored on a Linux host; not yet executed on Windows. See installer\README.md.

.PARAMETER StaleMinutes
    Age after which a heartbeat is stale. Default 10 (the product definition).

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
      2  invalid arguments
      3  agent not running / no interactive user session / no snapshots
      4  attention needed (errors, conflicts, failed items)
      5  sign-in (authentication) required
      6  stale heartbeat / stale snapshot
      7  not ready for cut-over (only with -RequireCutoverReady) or verification discrepancies reported by the CLI
#>
[CmdletBinding()]
param(
    [ValidateRange(1, 10080)]
    [int]$StaleMinutes = 10,

    [switch]$IgnoreSignedOutUsers,

    [switch]$RequireCutoverReady,

    [switch]$NoCli,

    [string]$HealthDirectory,

    [switch]$SummaryOnly,

    [switch]$JsonOnly
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

$script:MaxSnapshotBytes = 1MB
# Worst first. Index in this list = severity rank.
$script:SeverityOrder = @(1, 6, 5, 4, 3, 7, 0)
$script:StatusNames = @{ 0 = 'OK'; 1 = 'ERROR'; 3 = 'NOT_RUNNING'; 4 = 'ATTENTION'; 5 = 'SIGN_IN_REQUIRED'; 6 = 'STALE'; 7 = 'NOT_READY' }

function Get-WorstCode {
    param([int[]]$Codes)
    foreach ($candidate in $script:SeverityOrder) {
        if ($Codes -contains $candidate) { return $candidate }
    }
    # Codes outside the contract are treated as a general error.
    if ($Codes.Count -gt 0) { return 1 }
    return 0
}

function Get-Field {
    # Safe property access under strict mode.
    param($Object, [string]$Name, $Default = $null)
    if ($null -eq $Object) { return $Default }
    $property = $Object.PSObject.Properties[$Name]
    if ($null -eq $property -or $null -eq $property.Value) { return $Default }
    return $property.Value
}

function ConvertTo-Count {
    param($Value)
    $number = [long]0
    if ($null -ne $Value -and [long]::TryParse(([string]$Value), [ref]$number)) { return $number }
    return [long]0
}

function ConvertTo-UtcTime {
    # Windows PowerShell 5.1 leaves ISO-8601 strings as strings; PowerShell 7 converts them to DateTime.
    param($Value)
    if ($null -eq $Value) { return $null }
    if ($Value -is [datetime]) { return $Value.ToUniversalTime() }
    if ($Value -is [System.DateTimeOffset]) { return $Value.UtcDateTime }
    $parsed = [System.DateTimeOffset]::MinValue
    $styles = [System.Globalization.DateTimeStyles]'AssumeUniversal'
    if ([System.DateTimeOffset]::TryParse(([string]$Value), [System.Globalization.CultureInfo]::InvariantCulture, $styles, [ref]$parsed)) {
        return $parsed.UtcDateTime
    }
    return $null
}

function Format-UtcTime {
    param($Value)
    if ($null -eq $Value) { return $null }
    return ([datetime]$Value).ToString('yyyy-MM-ddTHH:mm:ssZ')
}

function Get-SignedInUser {
    # DOMAIN\user of every interactive session, taken from the owners of explorer.exe.
    # Returns $null when this cannot be determined (then stale snapshots are reported as stale, code 6).
    try {
        $users = New-Object System.Collections.Generic.List[string]
        foreach ($process in @(Get-CimInstance -ClassName Win32_Process -Filter "Name = 'explorer.exe'")) {
            $owner = Invoke-CimMethod -InputObject $process -MethodName GetOwner
            if ($null -ne $owner -and $owner.ReturnValue -eq 0) {
                $users.Add(('{0}\{1}' -f $owner.Domain, $owner.User))
            }
        }
        return , $users.ToArray()
    }
    catch {
        return $null
    }
}

function Test-SnapshotOwner {
    # $true: the file is owned by the user it describes, or by SYSTEM / Administrators.
    # $false: owned by somebody else (possible spoofing). $null: could not be determined.
    param([string]$Path, [string]$User)
    try {
        $sidType = [System.Security.Principal.SecurityIdentifier]
        $ownerSid = (Get-Acl -LiteralPath $Path).GetOwner($sidType)
        if ($ownerSid.Value -eq 'S-1-5-18' -or $ownerSid.Value -eq 'S-1-5-32-544') { return $true }
        if ([string]::IsNullOrWhiteSpace($User)) { return $null }
        $userSid = (New-Object System.Security.Principal.NTAccount($User)).Translate($sidType)
        return ($ownerSid.Value -eq $userSid.Value)
    }
    catch {
        return $null
    }
}

function Get-SnapshotReport {
    # Reads and classifies one snapshot file. Always returns an ordered dictionary with an exitCode.
    param([System.IO.FileInfo]$File, [datetime]$NowUtc, $SignedInUsers)

    $report = [ordered]@{
        file                = $File.Name
        user                = $null
        exitCode            = 1
        status              = $script:StatusNames[1]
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
    $reasons = New-Object System.Collections.Generic.List[string]

    # ---- read
    $snapshot = $null
    try {
        if (($File.Attributes -band [System.IO.FileAttributes]::ReparsePoint) -ne 0) { throw 'the file is a link (reparse point)' }
        if ($File.Length -gt $script:MaxSnapshotBytes) { throw "the file is larger than $($script:MaxSnapshotBytes) bytes" }
        $text = [System.IO.File]::ReadAllText($File.FullName, [System.Text.Encoding]::UTF8)
        $snapshot = $text | ConvertFrom-Json
        if ($null -eq $snapshot -or $snapshot -is [array] -or $snapshot -is [string] -or $snapshot -is [ValueType]) { throw 'the content is not a JSON object' }
    }
    catch {
        $reasons.Add("unreadable snapshot: $($_.Exception.Message)")
        $report.reasons = $reasons.ToArray()
        return $report
    }

    # ---- copy the informative fields
    $user = [string](Get-Field $snapshot 'user' '')
    $report.user = $user
    $report.state = Get-Field $snapshot 'state'
    $report.sessionAvailable = Get-Field $snapshot 'sessionAvailable'
    $report.authRequired = [bool](Get-Field $snapshot 'authRequired' $false)
    $report.activeAccounts = Get-Field $snapshot 'activeAccounts'
    $report.activeMappings = Get-Field $snapshot 'activeMappings'
    $progress = Get-Field $snapshot 'progress'
    $report.progress = [ordered]@{
        inScope = ConvertTo-Count (Get-Field $progress 'inScope')
        done    = ConvertTo-Count (Get-Field $progress 'done')
        pending = ConvertTo-Count (Get-Field $progress 'pending')
        failed  = ConvertTo-Count (Get-Field $progress 'failed')
    }
    $report.bytesCopied = ConvertTo-Count (Get-Field $snapshot 'bytesCopied')
    $report.queueDepth = ConvertTo-Count (Get-Field $snapshot 'queueDepth')
    $report.pendingMoves = ConvertTo-Count (Get-Field $snapshot 'pendingMoves')
    $report.conflicts = ConvertTo-Count (Get-Field $snapshot 'conflicts')
    $report.errors = ConvertTo-Count (Get-Field $snapshot 'errors')
    $report.lastSuccessfulCheck = Format-UtcTime (ConvertTo-UtcTime (Get-Field $snapshot 'lastSuccessfulCheck'))
    $report.cutoverReadiness = Get-Field $snapshot 'cutoverReadiness'
    $report.version = Get-Field $snapshot 'version'

    if ($null -ne $SignedInUsers -and $user) {
        $report.signedIn = (@($SignedInUsers) -contains $user)
    }
    $report.ownerVerified = Test-SnapshotOwner -Path $File.FullName -User $user

    # ---- heartbeat
    $heartbeat = ConvertTo-UtcTime (Get-Field $snapshot 'heartbeat')
    $isStale = $true
    if ($null -eq $heartbeat) {
        $reasons.Add('no valid heartbeat in the snapshot')
    }
    else {
        $age = ($NowUtc - $heartbeat).TotalMinutes
        $report.heartbeat = Format-UtcTime $heartbeat
        $report.ageMinutes = [math]::Round($age, 1)
        $isStale = ($age -gt $StaleMinutes)
        if ($isStale) { $reasons.Add(('heartbeat is {0:N0} minute(s) old (limit {1})' -f $age, $StaleMinutes)) }
        elseif ($age -lt -5) { $reasons.Add('heartbeat is in the future: check the clock on this computer') }
    }
    $report.stale = $isStale

    # ---- classify
    $codes = New-Object System.Collections.Generic.List[int]
    if ($isStale) {
        # Everything else in a stale snapshot is out of date, so only staleness is judged.
        if ($report.signedIn -eq $false) {
            $codes.Add(3)
            $reasons.Add('the user is not signed in')
        }
        else {
            $codes.Add(6)
        }
    }
    else {
        $codes.Add(0)
        $state = [string]$report.state
        if ($report.sessionAvailable -eq $false) { $codes.Add(3); $reasons.Add('no interactive session available to the agent') }
        if ($state -ieq 'stopped') { $codes.Add(3); $reasons.Add('agent state is stopped') }
        if ($report.authRequired) { $codes.Add(5); $reasons.Add('Microsoft 365 sign-in required') }
        if ($state -ieq 'error') { $codes.Add(4); $reasons.Add('agent state is error') }
        if ($report.errors -gt 0) { $codes.Add(4); $reasons.Add("$($report.errors) error(s)") }
        if ($report.conflicts -gt 0) { $codes.Add(4); $reasons.Add("$($report.conflicts) conflict(s)") }
        if ($report.progress.failed -gt 0) { $codes.Add(4); $reasons.Add("$($report.progress.failed) failed item(s)") }
        if ($report.ownerVerified -eq $false) { $codes.Add(4); $reasons.Add('snapshot file is not owned by the user it describes') }
        if ($RequireCutoverReady -and ([string]$report.cutoverReadiness -ine 'ready')) {
            $codes.Add(7)
            $reasons.Add("cut-over readiness is '$($report.cutoverReadiness)'")
        }
    }

    $code = Get-WorstCode -Codes $codes.ToArray()
    $report.exitCode = $code
    $report.status = $script:StatusNames[$code]
    $report.reasons = $reasons.ToArray()
    return $report
}

function Get-InstallFolder {
    $default = Join-Path $env:ProgramFiles 'SnelsonServer\MailBridge'
    try {
        $base = [Microsoft.Win32.RegistryKey]::OpenBaseKey([Microsoft.Win32.RegistryHive]::LocalMachine, [Microsoft.Win32.RegistryView]::Registry64)
        try {
            $key = $base.OpenSubKey('SOFTWARE\SnelsonServer\MailBridge')
            if ($null -ne $key) {
                try {
                    $value = [string]$key.GetValue('InstallFolder')
                    if (-not [string]::IsNullOrWhiteSpace($value)) { return $value }
                }
                finally { $key.Close() }
            }
        }
        finally { $base.Close() }
    }
    catch {
        return $default
    }
    return $default
}

function Get-DefaultHealthDirectory {
    $default = Join-Path $env:ProgramData 'SnelsonServer\MailBridge\Health'
    try {
        $base = [Microsoft.Win32.RegistryKey]::OpenBaseKey([Microsoft.Win32.RegistryHive]::LocalMachine, [Microsoft.Win32.RegistryView]::Registry64)
        try {
            $key = $base.OpenSubKey('SOFTWARE\SnelsonServer\MailBridge')
            if ($null -ne $key) {
                try {
                    $value = [string]$key.GetValue('HealthDirectory')
                    if (-not [string]::IsNullOrWhiteSpace($value)) { return $value }
                }
                finally { $key.Close() }
            }
        }
        finally { $base.Close() }
    }
    catch {
        return $default
    }
    return $default
}

function Invoke-HealthCli {
    # Runs "MailBridge.exe --health-check --json" as the current (non-elevated) user.
    param([string]$CliPath)
    $result = [ordered]@{ path = $CliPath; exitCode = $null; output = $null; note = $null }
    # Windows PowerShell 5.1 turns redirected native stderr into terminating errors under 'Stop'.
    $ErrorActionPreference = 'Continue'
    try {
        $lines = & $CliPath '--health-check' '--json' 2>$null
        $result.exitCode = $LASTEXITCODE
        $text = (@($lines) -join "`n").Trim()
        if ($text) {
            try { $result.output = $text | ConvertFrom-Json }
            catch { $result.note = 'the CLI output was not valid JSON' }
        }
    }
    catch {
        $result.exitCode = 1
        $result.note = "the CLI could not be run: $($_.Exception.Message)"
    }
    return $result
}

# =============================================================================================== main
if ($SummaryOnly -and $JsonOnly) {
    Write-Output 'MailBridge health: ERROR (exit 2) | -SummaryOnly and -JsonOnly cannot be combined'
    exit 2
}

try {
    $nowUtc = [DateTime]::UtcNow
    $identity = [System.Security.Principal.WindowsIdentity]::GetCurrent()
    $principal = New-Object System.Security.Principal.WindowsPrincipal($identity)
    $isElevated = $identity.IsSystem -or $principal.IsInRole([System.Security.Principal.WindowsBuiltInRole]::Administrator)

    if (-not $HealthDirectory) { $HealthDirectory = Get-DefaultHealthDirectory }
    $mode = 'currentUser'
    if ($isElevated) { $mode = 'allUsers' }

    $reports = New-Object System.Collections.Generic.List[object]
    $notes = New-Object System.Collections.Generic.List[string]
    $cli = $null
    $installFolder = Get-InstallFolder
    $installed = Test-Path -LiteralPath (Join-Path $installFolder 'MailBridge.exe') -PathType Leaf
    if (-not $installed) { $notes.Add('MailBridge does not appear to be installed on this computer') }

    if ($mode -eq 'allUsers') {
        $signedInUsers = Get-SignedInUser
        if ($null -eq $signedInUsers) { $notes.Add('signed-in users could not be determined; stale snapshots are reported as stale') }
        if (Test-Path -LiteralPath $HealthDirectory -PathType Container) {
            foreach ($file in @(Get-ChildItem -LiteralPath $HealthDirectory -Filter '*.json' -File -Force | Sort-Object -Property Name)) {
                $reports.Add((Get-SnapshotReport -File $file -NowUtc $nowUtc -SignedInUsers $signedInUsers))
            }
        }
        else {
            $notes.Add("health directory not found: $HealthDirectory")
        }
    }
    else {
        # Standard user: the directory cannot be listed (by design); open the user's own snapshot by name.
        $ownName = '{0}_{1}.json' -f $env:USERDOMAIN, $env:USERNAME
        $ownPath = Join-Path $HealthDirectory $ownName
        $ownFile = $null
        try { $ownFile = Get-Item -LiteralPath $ownPath -Force -ErrorAction Stop } catch { $ownFile = $null }
        if ($null -ne $ownFile) {
            $reports.Add((Get-SnapshotReport -File $ownFile -NowUtc $nowUtc -SignedInUsers @(('{0}\{1}' -f $env:USERDOMAIN, $env:USERNAME))))
        }
        else {
            $notes.Add("no snapshot for the current user ($ownName)")
        }
        if (-not $NoCli -and $installed) {
            $cli = Invoke-HealthCli -CliPath (Join-Path $installFolder 'MailBridge.exe')
        }
    }

    # ---- overall result: worst state wins
    $considered = @($reports)
    if ($IgnoreSignedOutUsers) {
        $active = @($reports | Where-Object { -not ($_.exitCode -eq 3 -and $_.stale -eq $true -and $_.signedIn -eq $false) })
        if ($active.Count -gt 0) { $considered = $active }
    }
    $codes = New-Object System.Collections.Generic.List[int]
    foreach ($report in $considered) { $codes.Add([int]$report.exitCode) }
    if ($null -ne $cli -and $null -ne $cli.exitCode) { $codes.Add([int]$cli.exitCode) }
    if ($codes.Count -eq 0) {
        $codes.Add(3)
        $notes.Add('no health snapshots: MailBridge has not run for any user, or no agent is running')
    }
    $overall = Get-WorstCode -Codes $codes.ToArray()

    $counts = [ordered]@{
        snapshots      = $reports.Count
        healthy        = @($reports | Where-Object { $_.exitCode -eq 0 }).Count
        attention      = @($reports | Where-Object { $_.exitCode -eq 4 }).Count
        signInRequired = @($reports | Where-Object { $_.exitCode -eq 5 }).Count
        stale          = @($reports | Where-Object { $_.exitCode -eq 6 }).Count
        notRunning     = @($reports | Where-Object { $_.exitCode -eq 3 }).Count
        notReady       = @($reports | Where-Object { $_.exitCode -eq 7 }).Count
        unreadable     = @($reports | Where-Object { $_.exitCode -eq 1 }).Count
    }

    # ---- one-line summary
    $detail = ''
    $worstReport = @($considered | Where-Object { $_.exitCode -eq $overall -and $overall -ne 0 } | Select-Object -First 1)
    if ($worstReport.Count -gt 0) {
        $who = $worstReport[0].user
        if (-not $who) { $who = $worstReport[0].file }
        $detail = ' | {0}: {1}' -f $who, (@($worstReport[0].reasons) -join '; ')
    }
    elseif ($overall -ne 0 -and $notes.Count -gt 0) {
        $detail = ' | ' + $notes[$notes.Count - 1]
    }
    $summary = 'MailBridge health: {0} (exit {1}) | users={2} healthy={3} attention={4} signInRequired={5} stale={6} notRunning={7} unreadable={8}{9}' -f `
        $script:StatusNames[$overall], $overall, $counts.snapshots, $counts.healthy, $counts.attention, $counts.signInRequired,
        $counts.stale, $counts.notRunning, $counts.unreadable, $detail

    $document = [ordered]@{
        schema                = 1
        generatedUtc          = Format-UtcTime $nowUtc
        computer              = $env:COMPUTERNAME
        mode                  = $mode
        runAs                 = $identity.Name
        installed             = $installed
        healthDirectory       = $HealthDirectory
        staleThresholdMinutes = $StaleMinutes
        exitCode              = $overall
        status                = $script:StatusNames[$overall]
        summary               = $summary
        counts                = $counts
        notes                 = $notes.ToArray()
        users                 = $reports.ToArray()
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
    Write-Output "MailBridge health: ERROR (exit 1) | the health script failed: $($_.Exception.Message)"
    exit 1
}
