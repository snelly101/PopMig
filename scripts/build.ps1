#Requires -Version 5.1
<#
.SYNOPSIS
    Release build of SnelsonServer MailBridge on Windows: restore, build, test, publish, sign, MSI, checksums, manifest.

.DESCRIPTION
    Steps, each failing fast with a clear message:
      1. dotnet restore --locked-mode for every project under src\ and tests\ (there is no solution file).
      2. dotnet build.
      3. dotnet test for every project under tests\ that references Microsoft.NET.Test.Sdk.
      4. dotnet publish (self-contained) of the projects listed in scripts\publish-projects.txt into
         artifacts\publish\win-x64\ (helper published twice: OutlookHelper\x64 and OutlookHelper\x86).
      5. Copy licences\ and docs\ into the layout; move *.pdb to artifacts\symbols\.
      6. Optional Authenticode signing of MailBridge*.exe / MailBridge*.dll (-Sign).
      7. Build the MSI (WiX 7) into artifacts\installer\ (signed by the installer project when -Sign).
      8. Write artifacts\installer\SHA256SUMS.txt and artifacts\installer\build-manifest.json.

    Signing configuration is read from environment variables only; nothing secret is passed on a command
    line, written to a log or stored in the repository:
      MAILBRIDGE_SIGNTOOL_PATH              path to signtool.exe (default: signtool.exe on PATH)
      MAILBRIDGE_SIGN_TIMESTAMP_URL         RFC 3161 timestamp server (a default is used when empty)
      MAILBRIDGE_SIGN_CERT_THUMBPRINT       certificate-store signing: SHA-1 thumbprint of the certificate
      MAILBRIDGE_TRUSTED_SIGNING_DLIB       Azure Trusted Signing: path to Azure.CodeSigning.Dlib.dll
      MAILBRIDGE_TRUSTED_SIGNING_METADATA   Azure Trusted Signing: path to metadata.json
    Without -Sign the build is UNSIGNED and says so loudly. With -Sign but no configuration the build fails.

    WiX v7 requires acceptance of its Open Source Maintenance Fee EULA. That is a business decision, so it
    is explicit: pass -AcceptWixEula, or set MAILBRIDGE_WIX_ACCEPT_EULA=wix7, or run "wix eula accept wix7"
    once for the build account. See installer\README.md.

    NOTE: this script was authored on a Linux host and has NOT yet been executed on Windows.

.PARAMETER Configuration
    Build configuration. Default: Release.

.PARAMETER Version
    Version to stamp on the binaries and the MSI (major.minor.build). Default: <Version> in Directory.Build.props.

.PARAMETER SkipTests
    Do not run the tests. The manifest records that tests were skipped.

.PARAMETER SkipInstaller
    Do not build the MSI (publish layout, checksums and manifest only).

.PARAMETER Sign
    Sign the product executables and the MSI using the environment configuration described above.

.PARAMETER AcceptWixEula
    Pass AcceptEula=wix7 to the WiX build. Use only if your organisation has accepted the WiX OSMF EULA.

.EXAMPLE
    .\scripts\build.ps1 -AcceptWixEula

.EXAMPLE
    $env:MAILBRIDGE_SIGN_CERT_THUMBPRINT = '<thumbprint of the certificate in the store>'
    .\scripts\build.ps1 -Version 0.2.0 -Sign -AcceptWixEula

.NOTES
    Exit codes: 0 success; 1 any failure (the message names the failing step); 2 invalid arguments or missing prerequisite.
#>
param(
    [string]$Configuration = 'Release',

    [string]$Version,

    [switch]$SkipTests,

    [switch]$SkipInstaller,

    [switch]$Sign,

    [switch]$AcceptWixEula
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

$script:RepoRoot = (Resolve-Path (Join-Path $PSScriptRoot '..')).Path
$script:StartedUtc = [DateTime]::UtcNow

function Write-Step { param([string]$Message) Write-Host ''; Write-Host "==> $Message" -ForegroundColor Cyan }
function Write-Note { param([string]$Message) Write-Host "    $Message" }

function Stop-Build {
    param([string]$Message, [int]$Code = 1)
    Write-Host ''
    Write-Host "ERROR: $Message" -ForegroundColor Red
    exit $Code
}

function Invoke-Native {
    # Runs an external program and fails the build when it returns a non-zero exit code.
    param(
        [Parameter(Mandatory = $true)][string]$FilePath,
        [Parameter(Mandatory = $true)][string[]]$Arguments,
        [Parameter(Mandatory = $true)][string]$FailureMessage
    )
    & $FilePath @Arguments
    if ($LASTEXITCODE -ne 0) {
        Stop-Build "$FailureMessage (exit code $LASTEXITCODE)."
    }
}

function Get-RelativePath {
    param([string]$Root, [string]$Path)
    $rootFull = [System.IO.Path]::GetFullPath($Root).TrimEnd('\', '/') + [System.IO.Path]::DirectorySeparatorChar
    $full = [System.IO.Path]::GetFullPath($Path)
    if ($full.StartsWith($rootFull, [System.StringComparison]::OrdinalIgnoreCase)) {
        return $full.Substring($rootFull.Length).Replace('\', '/')
    }
    return $full.Replace('\', '/')
}

function Get-FileRecord {
    param([string]$Root, [System.IO.FileInfo]$File)
    [ordered]@{
        path   = Get-RelativePath -Root $Root -Path $File.FullName
        size   = $File.Length
        sha256 = (Get-FileHash -LiteralPath $File.FullName -Algorithm SHA256).Hash.ToLowerInvariant()
    }
}

function Get-SigningConfiguration {
    # Reads signing settings from the environment. Returns $null when nothing is configured.
    $signTool = $env:MAILBRIDGE_SIGNTOOL_PATH
    if ([string]::IsNullOrWhiteSpace($signTool)) { $signTool = 'signtool.exe' }
    $thumbprint = $env:MAILBRIDGE_SIGN_CERT_THUMBPRINT
    $dlib = $env:MAILBRIDGE_TRUSTED_SIGNING_DLIB
    $metadata = $env:MAILBRIDGE_TRUSTED_SIGNING_METADATA
    $timestamp = $env:MAILBRIDGE_SIGN_TIMESTAMP_URL

    $mode = 'none'
    if (-not [string]::IsNullOrWhiteSpace($thumbprint)) { $mode = 'thumbprint' }
    if (-not [string]::IsNullOrWhiteSpace($dlib) -and -not [string]::IsNullOrWhiteSpace($metadata)) { $mode = 'trustedSigning' }
    if ($mode -eq 'none') { return $null }

    if ([string]::IsNullOrWhiteSpace($timestamp)) {
        if ($mode -eq 'trustedSigning') { $timestamp = 'http://timestamp.acs.microsoft.com' }
        else { $timestamp = 'http://timestamp.digicert.com' }
    }
    if ($mode -eq 'thumbprint') { $thumbprint = ($thumbprint -replace '\s', '') }
    if ($mode -eq 'trustedSigning') {
        foreach ($p in @($dlib, $metadata)) {
            if (-not (Test-Path -LiteralPath $p -PathType Leaf)) { Stop-Build "Trusted Signing file not found: $p" 2 }
        }
    }
    if (-not (Get-Command $signTool -ErrorAction SilentlyContinue)) {
        Stop-Build "signtool.exe was not found ('$signTool'). Install the Windows SDK signing tools or set MAILBRIDGE_SIGNTOOL_PATH." 2
    }
    return [pscustomobject]@{
        Mode         = $mode
        SignTool     = $signTool
        Thumbprint   = $thumbprint
        Dlib         = $dlib
        Metadata     = $metadata
        TimestampUrl = $timestamp
    }
}

function Invoke-CodeSign {
    param([Parameter(Mandatory = $true)]$Config, [Parameter(Mandatory = $true)][string[]]$Files)
    $common = @('sign', '/fd', 'SHA256', '/tr', $Config.TimestampUrl, '/td', 'SHA256', '/d', 'SnelsonServer MailBridge')
    if ($Config.Mode -eq 'thumbprint') { $identity = @('/sha1', $Config.Thumbprint) }
    else { $identity = @('/dlib', $Config.Dlib, '/dmdf', $Config.Metadata) }
    foreach ($file in $Files) {
        Write-Note "sign $(Get-RelativePath -Root $script:RepoRoot -Path $file)"
        Invoke-Native -FilePath $Config.SignTool -Arguments ($common + $identity + @($file)) -FailureMessage "Signing failed for $file"
    }
}

function Get-NamedLicenceText {
    # The licence text files (as shipped in licences\) that docs\third-party-licences.md names, sorted, each once.
    # Pure: exercised by deploy\tests\Test-DeployLogic.ps1.
    param([string]$ListText)
    $pattern = '[A-Za-z0-9.]+(-[A-Za-z0-9.]+)*-(LICENSE|THIRD-PARTY-NOTICES|PUBLIC-DOMAIN)\.txt'
    $names = @([regex]::Matches([string]$ListText, $pattern) | ForEach-Object { [string]$_.Value } | Sort-Object -Unique)
    return $names
}

function Get-ArgumentProblem {
    # What is wrong with the arguments, or '' when they are acceptable. Pure.
    param([string]$Configuration, [string]$Version, [object[]]$Unknown)
    if ($null -ne $Unknown -and $Unknown.Count -gt 0) { return 'unknown argument(s): ' + (@($Unknown | ForEach-Object { [string]$_ }) -join ' ') }
    if ([string]::IsNullOrWhiteSpace($Configuration)) { return '-Configuration must not be empty.' }
    if ($Configuration -notmatch '^[A-Za-z0-9_.-]+$') { return "-Configuration '$Configuration' is not a configuration name." }
    if (-not [string]::IsNullOrWhiteSpace($Version) -and $Version -notmatch '^\d+\.\d+\.\d+$') {
        return "Version '$Version' is not of the form major.minor.build. Windows Installer compares exactly three numeric fields."
    }
    return ''
}

function Read-PublishEntries {
    # Parses scripts\publish-projects.txt, the single list shared with build.sh.
    $listPath = Join-Path $PSScriptRoot 'publish-projects.txt'
    if (-not (Test-Path -LiteralPath $listPath -PathType Leaf)) { Stop-Build "Project list not found: $listPath" 2 }
    $entries = @()
    foreach ($line in [System.IO.File]::ReadAllLines($listPath)) {
        $text = $line.Trim()
        if ($text.Length -eq 0 -or $text.StartsWith('#')) { continue }
        $parts = @($text.Split('|') | ForEach-Object { $_.Trim() })
        if ($parts.Count -ne 3 -or ($parts | Where-Object { $_.Length -eq 0 })) {
            Stop-Build "Malformed line in ${listPath}: '$text' (expected: project | rid | sub-directory)." 2
        }
        $entries += [pscustomobject]@{ Project = $parts[0]; Rid = $parts[1]; SubDirectory = $parts[2] }
    }
    if ($entries.Count -eq 0) { Stop-Build "No publish entries found in $listPath." 2 }
    return $entries
}

# ------------------------------------------------------------------------------------------ arguments
# Answered with exit code 2 before anything is built. The parameters carry no validation attributes on
# purpose: a value PowerShell itself rejected would end the script with exit code 1.
$argumentProblem = Get-ArgumentProblem -Configuration $Configuration -Version $Version -Unknown $args
if ($argumentProblem) { Stop-Build $argumentProblem 2 }

# ------------------------------------------------------------------------------------------ prerequisites
if ($env:OS -ne 'Windows_NT') {
    Stop-Build 'scripts\build.ps1 is the Windows release build. On Linux or macOS use scripts/build.sh (no MSI).' 2
}
if (-not (Get-Command dotnet -ErrorAction SilentlyContinue)) {
    Stop-Build "The .NET SDK ('dotnet') was not found on PATH. Install the SDK version pinned in global.json." 2
}

Set-Location -LiteralPath $script:RepoRoot
$env:DOTNET_CLI_TELEMETRY_OPTOUT = '1'
$env:DOTNET_NOLOGO = '1'

if ([string]::IsNullOrWhiteSpace($Version)) {
    $propsPath = Join-Path $script:RepoRoot 'Directory.Build.props'
    if (-not (Test-Path -LiteralPath $propsPath -PathType Leaf)) { Stop-Build 'Directory.Build.props not found; pass -Version.' 2 }
    $match = [regex]::Match([System.IO.File]::ReadAllText($propsPath), '<Version>\s*([^<\s]+)\s*</Version>')
    if (-not $match.Success) { Stop-Build 'No <Version> element found in Directory.Build.props; pass -Version.' 2 }
    $Version = $match.Groups[1].Value
}
if ($Version -notmatch '^\d+\.\d+\.\d+$') {
    Stop-Build "Version '$Version' is not of the form major.minor.build. Windows Installer compares exactly three numeric fields." 2
}

$signing = $null
if ($Sign) {
    $signing = Get-SigningConfiguration
    if ($null -eq $signing) {
        Stop-Build ('-Sign was given but no signing identity is configured. Set MAILBRIDGE_SIGN_CERT_THUMBPRINT, or ' +
            'MAILBRIDGE_TRUSTED_SIGNING_DLIB and MAILBRIDGE_TRUSTED_SIGNING_METADATA. See installer\README.md.') 2
    }
}

$publishEntries = @(Read-PublishEntries)
$missing = @($publishEntries | Where-Object { -not (Test-Path -LiteralPath (Join-Path $script:RepoRoot $_.Project) -PathType Leaf) } |
    ForEach-Object { $_.Project } | Sort-Object -Unique)
if ($missing.Count -gt 0) {
    Stop-Build ("Project(s) listed in scripts\publish-projects.txt do not exist: " + ($missing -join ', ')) 2
}

$allProjects = @()
foreach ($dir in @('src', 'tests')) {
    $full = Join-Path $script:RepoRoot $dir
    if (Test-Path -LiteralPath $full -PathType Container) {
        $allProjects += @(Get-ChildItem -LiteralPath $full -Recurse -Filter '*.csproj' -File |
            Where-Object { $_.FullName -notmatch '[\\/](bin|obj)[\\/]' } | Sort-Object FullName)
    }
}
if ($allProjects.Count -eq 0) { Stop-Build 'No .csproj files found under src\ or tests\.' 2 }
$testsRoot = (Join-Path $script:RepoRoot 'tests') + [System.IO.Path]::DirectorySeparatorChar
$testProjects = @($allProjects | Where-Object {
        $_.FullName.StartsWith($testsRoot, [System.StringComparison]::OrdinalIgnoreCase) -and
        (Select-String -LiteralPath $_.FullName -Pattern 'Microsoft\.NET\.Test\.Sdk' -Quiet)
    })

$artifacts = Join-Path $script:RepoRoot 'artifacts'
$publishRoot = Join-Path $artifacts 'publish\win-x64'
$symbolsRoot = Join-Path $artifacts 'symbols'
$installerOut = Join-Path $artifacts 'installer'
$wixWork = Join-Path $artifacts 'wix'

$commit = 'unknown'
$dirty = $null
if (Get-Command git -ErrorAction SilentlyContinue) {
    # Windows PowerShell 5.1 turns redirected native stderr into terminating errors under 'Stop',
    # so the git queries run with a relaxed preference.
    $ErrorActionPreference = 'Continue'
    try {
        $rev = & git -C $script:RepoRoot rev-parse HEAD 2>$null
        if ($LASTEXITCODE -eq 0 -and $rev) {
            $commit = ([string]$rev).Trim()
            $status = & git -C $script:RepoRoot status --porcelain 2>$null
            $dirty = [bool]$status
        }
    }
    catch { $commit = 'unknown' }
    finally { $ErrorActionPreference = 'Stop' }
}
$sdkVersion = ([string](& dotnet --version)).Trim()

Write-Step 'SnelsonServer MailBridge release build'
Write-Note "Repository:     $script:RepoRoot"
Write-Note "Version:        $Version"
Write-Note "Configuration:  $Configuration"
Write-Note "Commit:         $commit (uncommitted changes: $dirty)"
Write-Note ".NET SDK:       $sdkVersion"
if ($Sign) { Write-Note "Signing:        yes ($($signing.Mode))" }
else { Write-Warning 'UNSIGNED BUILD: -Sign was not given. Executables and the MSI will have no publisher; SmartScreen may block them. Test use only.' }
if ($dirty) { Write-Warning 'The working tree has uncommitted changes; the manifest records this.' }

# ------------------------------------------------------------------------------------------ restore / build / test
Write-Step 'Restore (locked mode)'
foreach ($p in $allProjects) {
    Write-Note "restore $(Get-RelativePath -Root $script:RepoRoot -Path $p.FullName)"
    Invoke-Native -FilePath 'dotnet' -Arguments @('restore', $p.FullName, '--locked-mode', '--verbosity', 'quiet') `
        -FailureMessage "Restore failed for $($p.Name). If a dependency changed on purpose, regenerate packages.lock.json and commit it"
}

Write-Step "Build ($Configuration)"
foreach ($p in $allProjects) {
    Write-Note "build $(Get-RelativePath -Root $script:RepoRoot -Path $p.FullName)"
    Invoke-Native -FilePath 'dotnet' -Arguments @('build', $p.FullName, '-c', $Configuration, '--no-restore', '--verbosity', 'quiet', "-p:Version=$Version") `
        -FailureMessage "Build failed for $($p.Name)"
}

if ($SkipTests) {
    Write-Step 'Tests SKIPPED (-SkipTests)'
    Write-Warning 'Tests were skipped. Do not release a build produced with -SkipTests.'
}
elseif ($testProjects.Count -eq 0) {
    Stop-Build 'No test projects found under tests\ (pass -SkipTests to build without tests).'
}
else {
    Write-Step 'Test'
    foreach ($p in $testProjects) {
        Write-Note "test $(Get-RelativePath -Root $script:RepoRoot -Path $p.FullName)"
        Invoke-Native -FilePath 'dotnet' -Arguments @('test', $p.FullName, '-c', $Configuration, '--no-build', '--verbosity', 'quiet', "-p:Version=$Version") `
            -FailureMessage "Tests failed in $($p.Name)"
    }
}

# ------------------------------------------------------------------------------------------ publish
Write-Step "Publish self-contained layout to $publishRoot"
foreach ($dir in @($publishRoot, $symbolsRoot, $installerOut, $wixWork)) {
    if (Test-Path -LiteralPath $dir) { Remove-Item -LiteralPath $dir -Recurse -Force }
    New-Item -ItemType Directory -Path $dir -Force | Out-Null
}
foreach ($entry in $publishEntries) {
    $out = $publishRoot
    if ($entry.SubDirectory -ne '.') { $out = Join-Path $publishRoot ($entry.SubDirectory.Replace('/', '\')) }
    Write-Note "publish $($entry.Project) ($($entry.Rid)) -> $(Get-RelativePath -Root $script:RepoRoot -Path $out)"
    # The publish restores for the runtime identifier and stays in locked mode, so each project's
    # packages.lock.json must already cover the runtime (RuntimeIdentifiers in the project file).
    Invoke-Native -FilePath 'dotnet' -Arguments @(
        'publish', (Join-Path $script:RepoRoot $entry.Project), '-c', $Configuration, '-r', $entry.Rid, '--self-contained', 'true',
        "-p:Version=$Version", '-p:RestoreLockedMode=true', '-p:PublishSingleFile=false', '--verbosity', 'quiet', '-o', $out
    ) -FailureMessage "Publish failed for $($entry.Project) ($($entry.Rid))"
}

# Debug symbols are archived, not installed.
foreach ($pdb in @(Get-ChildItem -LiteralPath $publishRoot -Recurse -Filter '*.pdb' -File)) {
    $rel = Get-RelativePath -Root $publishRoot -Path $pdb.FullName
    $target = Join-Path $symbolsRoot ($rel.Replace('/', '\'))
    New-Item -ItemType Directory -Path (Split-Path -Parent $target) -Force | Out-Null
    Move-Item -LiteralPath $pdb.FullName -Destination $target -Force
}

Write-Step 'Copy licences and documentation'
$licencesDir = Join-Path $publishRoot 'licences'
$docsDir = Join-Path $publishRoot 'docs'
New-Item -ItemType Directory -Path $licencesDir, $docsDir -Force | Out-Null
$thirdParty = Join-Path $script:RepoRoot 'docs\third-party-licences.md'
if (-not (Test-Path -LiteralPath $thirdParty -PathType Leaf)) { Stop-Build 'docs\third-party-licences.md is missing; it must ship in licences\.' }
Copy-Item -LiteralPath $thirdParty -Destination $licencesDir
# The full licence texts of the bundled third-party components (docs\third-party\) ship next to the list.
$licenceTextsDir = Join-Path $script:RepoRoot 'docs\third-party'
if (-not (Test-Path -LiteralPath $licenceTextsDir -PathType Container)) {
    Stop-Build 'docs\third-party\ is missing; the licence texts of the bundled components must ship in licences\.'
}
foreach ($text in @(Get-ChildItem -LiteralPath $licenceTextsDir -Filter '*.txt' -File)) {
    Copy-Item -LiteralPath $text.FullName -Destination $licencesDir
}
foreach ($name in @('LICENSE', 'LICENSE.txt', 'LICENSE.md', 'LICENCE', 'LICENCE.txt', 'LICENCE.md', 'THIRD-PARTY-NOTICES.txt', 'THIRD-PARTY-NOTICES.md')) {
    $candidate = Join-Path $script:RepoRoot $name
    if (Test-Path -LiteralPath $candidate -PathType Leaf) { Copy-Item -LiteralPath $candidate -Destination $licencesDir }
}
foreach ($doc in @(Get-ChildItem -LiteralPath (Join-Path $script:RepoRoot 'docs') -Filter '*.md' -File)) {
    Copy-Item -LiteralPath $doc.FullName -Destination $docsDir
}

# Every licence text that docs\third-party-licences.md names must really be in the layout.
$namedTexts = @(Get-NamedLicenceText -ListText ([System.IO.File]::ReadAllText($thirdParty)))
if ($namedTexts.Count -eq 0) { Stop-Build 'docs\third-party-licences.md names no licence text (expected names such as XstReader-LICENSE.txt).' }
foreach ($name in $namedTexts) {
    $shipped = Join-Path $licencesDir $name
    if (-not (Test-Path -LiteralPath $shipped -PathType Leaf) -or (Get-Item -LiteralPath $shipped).Length -eq 0) {
        Stop-Build "docs\third-party-licences.md names $name, but docs\third-party\$name does not exist. Add the licence text or correct the list."
    }
}
Write-Note "$($namedTexts.Count) licence text(s) copied to licences\"

Write-Step 'Verify layout'
foreach ($required in @(
        'MailBridge.exe', 'MailBridge.UI.exe', 'MailBridge.Agent.exe',
        'OutlookHelper\x64\MailBridge.OutlookHelper.exe', 'OutlookHelper\x86\MailBridge.OutlookHelper.exe',
        'licences\third-party-licences.md', 'licences\XstReader-LICENSE.txt', 'licences\dotnet-runtime-LICENSE.txt')) {
    if (-not (Test-Path -LiteralPath (Join-Path $publishRoot $required) -PathType Leaf)) {
        Stop-Build "Expected file missing from the publish layout: $required"
    }
    Write-Note "ok  $required"
}

# ------------------------------------------------------------------------------------------ sign binaries
if ($Sign) {
    Write-Step 'Sign product binaries'
    # Only MailBridge's own binaries are signed; the .NET runtime files are already signed by Microsoft.
    $toSign = @(Get-ChildItem -LiteralPath $publishRoot -Recurse -File |
        Where-Object { $_.Name -like 'MailBridge*.exe' -or $_.Name -like 'MailBridge*.dll' } |
        ForEach-Object { $_.FullName })
    if ($toSign.Count -eq 0) { Stop-Build 'Nothing to sign: no MailBridge*.exe or MailBridge*.dll in the publish layout.' }
    Invoke-CodeSign -Config $signing -Files $toSign
}
else {
    Write-Step 'Signing SKIPPED'
    Write-Warning 'Product binaries are NOT signed (no -Sign).'
}

# ------------------------------------------------------------------------------------------ MSI
$msiFile = $null
if ($SkipInstaller) {
    Write-Step 'Installer SKIPPED (-SkipInstaller)'
}
else {
    Write-Step 'Build MSI (WiX 7)'
    $wixProject = Join-Path $script:RepoRoot 'installer\MailBridge.Installer.wixproj'
    if (-not (Test-Path -LiteralPath $wixProject -PathType Leaf)) { Stop-Build "Installer project not found: $wixProject" }
    $wixArgs = @(
        'build', $wixProject, '-c', $Configuration, '--verbosity', 'minimal',
        "-p:Version=$Version", "-p:ProductVersion=$Version",
        "-p:MailBridgePublishDir=$publishRoot/",
        "-p:OutputPath=$wixWork/"
    )
    if ($Sign) { $wixArgs += '-p:MailBridgeSign=true' }
    if ($AcceptWixEula) { $wixArgs += '-p:AcceptEula=wix7' }
    elseif ([string]::IsNullOrWhiteSpace($env:MAILBRIDGE_WIX_ACCEPT_EULA)) {
        Write-Warning ('The WiX v7 OSMF EULA is not being accepted by this build (-AcceptWixEula not given, MAILBRIDGE_WIX_ACCEPT_EULA not set). ' +
            'The MSI step fails unless the build account ran "wix eula accept wix7". See installer\README.md.')
    }
    Invoke-Native -FilePath 'dotnet' -Arguments $wixArgs -FailureMessage 'MSI build failed'

    $built = @(Get-ChildItem -LiteralPath $wixWork -Recurse -Filter '*.msi' -File)
    if ($built.Count -ne 1) { Stop-Build "Expected exactly one MSI under $wixWork but found $($built.Count)." }
    $msiFile = Join-Path $installerOut $built[0].Name
    Copy-Item -LiteralPath $built[0].FullName -Destination $msiFile -Force
    Write-Note "MSI: $(Get-RelativePath -Root $script:RepoRoot -Path $msiFile)"

    if ($Sign) {
        Write-Step 'Verify signatures'
        $signature = Get-AuthenticodeSignature -LiteralPath $msiFile
        if ($signature.Status -ne 'Valid') { Stop-Build "The MSI signature is not valid (status: $($signature.Status))." }
        Write-Note "MSI signed by: $($signature.SignerCertificate.Subject)"
    }
}

# ------------------------------------------------------------------------------------------ checksums and manifest
Write-Step 'Checksums and build manifest'
$publishRecords = @(Get-ChildItem -LiteralPath $publishRoot -Recurse -File | Sort-Object FullName |
    ForEach-Object { Get-FileRecord -Root $publishRoot -File $_ })

$installerRecords = @()
$sumLines = New-Object System.Collections.Generic.List[string]
if ($null -ne $msiFile) {
    $record = Get-FileRecord -Root $installerOut -File (Get-Item -LiteralPath $msiFile)
    $installerRecords += $record
    $sumLines.Add("$($record.sha256) *$($record.path)")
}

$manifest = [ordered]@{
    product        = 'SnelsonServer MailBridge'
    version        = $Version
    configuration  = $Configuration
    commit         = $commit
    workingTreeDirty = $dirty
    buildStartedUtc  = $script:StartedUtc.ToString('yyyy-MM-ddTHH:mm:ssZ')
    buildFinishedUtc = [DateTime]::UtcNow.ToString('yyyy-MM-ddTHH:mm:ssZ')
    dotnetSdk      = $sdkVersion
    testsRun       = (-not $SkipTests)
    signed         = [bool]$Sign
    signingMode    = $(if ($Sign) { $signing.Mode } else { 'none' })
    installerBuilt = ($null -ne $msiFile)
    upgradeCode    = '{19773C68-79B3-4114-BB1C-D00F22EA6F50}'
    installer      = $installerRecords
    publishLayout  = [ordered]@{
        root  = 'artifacts/publish/win-x64'
        files = $publishRecords
    }
}
$utf8NoBom = New-Object System.Text.UTF8Encoding($false)
$manifestPath = Join-Path $installerOut 'build-manifest.json'
[System.IO.File]::WriteAllText($manifestPath, ($manifest | ConvertTo-Json -Depth 8), $utf8NoBom)
$manifestRecord = Get-FileRecord -Root $installerOut -File (Get-Item -LiteralPath $manifestPath)
$sumLines.Add("$($manifestRecord.sha256) *$($manifestRecord.path)")
[System.IO.File]::WriteAllLines((Join-Path $installerOut 'SHA256SUMS.txt'), $sumLines, $utf8NoBom)

Write-Note 'artifacts\installer\build-manifest.json'
Write-Note 'artifacts\installer\SHA256SUMS.txt'
foreach ($line in $sumLines) { Write-Note $line }

Write-Step 'Done'
if (-not $Sign) { Write-Warning 'This build is UNSIGNED. See installer\README.md, section "Code signing", before distributing it.' }
exit 0
