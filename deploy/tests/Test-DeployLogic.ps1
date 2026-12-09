#Requires -Version 5.1
<#
.SYNOPSIS
    Tests the deployment kit (deploy\*.ps1) and scripts\build.ps1 without installing anything.

.DESCRIPTION
    Runs under Windows PowerShell 5.1 (what NinjaOne and a default Windows installation use) and under
    PowerShell 7 on Windows, Linux or macOS. It needs no module, no elevation and no network, and it
    changes nothing outside a temporary directory of its own.

    What it checks:
      * every script of the kit parses, uses no PowerShell-7-only syntax, and contains no character that
        Windows PowerShell 5.1 would misread;
      * no script wraps a generic List in @( ), which Windows PowerShell 5.1 answers with
        "Argument types do not match";
      * the "Common helpers" region is the same text in Install-, Upgrade- and Uninstall-MailBridge.ps1;
      * the decisions the scripts take (which exit code, install or not, which name a health snapshot
        has, which directory may be deleted), by calling the scripts' own functions;
      * that invalid arguments end every script with exit code 2;
      * Get-MailBridgeHealth.ps1 from start to finish against snapshots written for the current user;
      * on Windows only: that the removal of user data never follows a junction.

    The functions under test are read out of the scripts by their names (the scripts have no switch that
    exists only for testing) and are defined here unchanged.

.EXAMPLE
    powershell.exe -NoProfile -ExecutionPolicy Bypass -File deploy\tests\Test-DeployLogic.ps1

.EXAMPLE
    pwsh -NoProfile -File deploy/tests/Test-DeployLogic.ps1

.NOTES
    Exit codes: 0 every test passed; 1 at least one test failed; 2 invalid arguments.
#>
param()

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

if ($args.Count -gt 0) {
    Write-Host ('ERROR: unknown argument(s): ' + (@($args | ForEach-Object { [string]$_ }) -join ' '))
    exit 2
}

$script:DeployRoot = (Resolve-Path (Join-Path $PSScriptRoot '..')).Path
$script:RepoRoot = (Resolve-Path (Join-Path $PSScriptRoot '..\..')).Path
$script:ScriptsRoot = Join-Path $script:RepoRoot 'scripts'
$script:OnWindows = ([string]$env:OS -eq 'Windows_NT')
$script:Passed = 0
$script:Failed = 0
$script:Skipped = 0

# ------------------------------------------------------------------------------------------ test harness

function Test-Case {
    # Runs one test. A test fails by throwing.
    param([string]$Name, [scriptblock]$Body, [switch]$WindowsOnly)
    if ($WindowsOnly -and -not $script:OnWindows) {
        $script:Skipped++
        Write-Host "SKIP  $Name (Windows only)"
        return
    }
    try {
        & $Body
        $script:Passed++
        Write-Host "PASS  $Name"
    }
    catch {
        $script:Failed++
        Write-Host "FAIL  $Name"
        Write-Host "      $([string]$_.Exception.Message)"
        Write-Host "      at line $([int]$_.InvocationInfo.ScriptLineNumber)"
    }
}

function Assert-Equal {
    param($Expected, $Actual, [string]$About = '')
    $same = $false
    if ($null -eq $Expected -and $null -eq $Actual) { $same = $true }
    elseif ($null -ne $Expected -and $null -ne $Actual) {
        if ($Expected -is [string] -or $Actual -is [string]) { $same = ([string]$Expected -ceq [string]$Actual) }
        else { $same = ($Expected -eq $Actual) }
    }
    if (-not $same) { throw "expected <$Expected> but was <$Actual>. $About" }
}

function Assert-True {
    param($Condition, [string]$About = '')
    if (-not [bool]$Condition) { throw "expected true. $About" }
}

function Assert-False {
    param($Condition, [string]$About = '')
    if ([bool]$Condition) { throw "expected false. $About" }
}

function Assert-Match {
    param([string]$Pattern, [string]$Text, [string]$About = '')
    if ($Text -notmatch $Pattern) { throw "expected text matching <$Pattern> but was <$Text>. $About" }
}

# ------------------------------------------------------------------------------------------ reading the scripts

function Get-ScriptAst {
    param([string]$Path)
    $tokens = $null
    $errors = $null
    $ast = [System.Management.Automation.Language.Parser]::ParseFile($Path, [ref]$tokens, [ref]$errors)
    return [pscustomobject]@{ Ast = $ast; Tokens = $tokens; Errors = $errors }
}

function Get-FunctionText {
    # The unchanged source text of the named functions of one script.
    param([string]$Path, [string[]]$Names)
    $parsed = Get-ScriptAst -Path $Path
    $texts = @()
    foreach ($name in $Names) {
        $match = $null
        $count = 0
        foreach ($node in $parsed.Ast.FindAll({ param($n) $n -is [System.Management.Automation.Language.FunctionDefinitionAst] }, $true)) {
            if ([string]$node.Name -eq $name) { $match = $node; $count++ }
        }
        if ($count -ne 1) { throw "function $name was found $count time(s) in $Path" }
        $texts += [string]$match.Extent.Text
    }
    return ($texts -join "`n")
}

function Get-AssignmentText {
    # The unchanged source text of the one statement that assigns the named variable at the top level of a script.
    param([string]$Path, [string]$Variable)
    $parsed = Get-ScriptAst -Path $Path
    $match = $null
    $count = 0
    foreach ($node in $parsed.Ast.FindAll({ param($n) $n -is [System.Management.Automation.Language.AssignmentStatementAst] }, $false)) {
        if ([string]$node.Left.Extent.Text -ieq $Variable) { $match = $node; $count++ }
    }
    if ($count -ne 1) { throw "an assignment to $Variable was found $count time(s) in $Path" }
    return [string]$match.Extent.Text
}

function Get-KitScript {
    # Every PowerShell script of the kit: deploy\ and scripts\, sub-directories included.
    $files = @()
    foreach ($directory in @($script:DeployRoot, $script:ScriptsRoot)) {
        foreach ($file in @(Get-ChildItem -LiteralPath $directory -Recurse -Filter '*.ps1' -File | Sort-Object -Property FullName)) { $files += $file }
    }
    return $files
}

function Find-WrappedGenericList {
    # Finds  @($variable)  where $variable is, anywhere in the same script, given a generic List
    # (New-Object ...Generic.List[...], [...Generic.List[...]]::new(), or a variable typed as one).
    # Windows PowerShell 5.1 fails on that expression with "Argument types do not match".
    param([System.Management.Automation.Language.Ast]$Ast)
    $listVariables = @{}
    foreach ($assignment in $Ast.FindAll({ param($n) $n -is [System.Management.Automation.Language.AssignmentStatementAst] }, $true)) {
        $left = $assignment.Left
        $typedAsList = $false
        while ($left -is [System.Management.Automation.Language.ConvertExpressionAst]) {
            if ([string]$left.Type.TypeName.FullName -match 'Generic\.List') { $typedAsList = $true }
            $left = $left.Child
        }
        if ($left -isnot [System.Management.Automation.Language.VariableExpressionAst]) { continue }
        if ($typedAsList -or ([string]$assignment.Right.Extent.Text -match 'Generic\.List\b')) {
            $key = ([string]$left.VariablePath.UserPath -replace '^(script|global|local|private):', '').ToLowerInvariant()
            $listVariables[$key] = $true
        }
    }
    $findings = @()
    foreach ($array in $Ast.FindAll({ param($n) $n -is [System.Management.Automation.Language.ArrayExpressionAst] }, $true)) {
        $statements = $array.SubExpression.Statements
        if ($statements.Count -ne 1) { continue }
        $pipeline = $statements[0]
        if ($pipeline -isnot [System.Management.Automation.Language.PipelineAst]) { continue }
        if ($pipeline.PipelineElements.Count -ne 1) { continue }
        $element = $pipeline.PipelineElements[0]
        if ($element -isnot [System.Management.Automation.Language.CommandExpressionAst]) { continue }
        $expression = $element.Expression
        if ($expression -isnot [System.Management.Automation.Language.VariableExpressionAst]) { continue }
        $key = ([string]$expression.VariablePath.UserPath -replace '^(script|global|local|private):', '').ToLowerInvariant()
        if ($listVariables.ContainsKey($key)) {
            $findings += ('line {0}: {1}' -f [int]$array.Extent.StartLineNumber, [string]$array.Extent.Text)
        }
    }
    return $findings
}

function Get-CommonHelperRegion {
    param([string]$Path)
    $lines = [System.IO.File]::ReadAllLines($Path)
    $inside = $false
    $kept = @()
    foreach ($line in $lines) {
        if ($line.StartsWith('#region Common helpers')) { $inside = $true }
        if ($inside) { $kept += $line }
        if ($line.StartsWith('#endregion Common helpers')) { $inside = $false }
    }
    return ($kept -join "`n")
}

function Invoke-KitScript {
    # Runs one script in a new PowerShell of the kind that runs this file. Returns ExitCode and Output.
    param([string]$Path, [string[]]$Arguments)
    $executable = [string](Get-Process -Id $PID).Path
    $all = @()
    if ([System.IO.Path]::GetFileNameWithoutExtension($executable) -ieq 'dotnet') {
        # PowerShell installed as a .NET tool runs as: dotnet <path>/pwsh.dll
        $all += [string][Environment]::GetCommandLineArgs()[0]
    }
    $all += @('-NoProfile', '-NonInteractive')
    if ($script:OnWindows) { $all += @('-ExecutionPolicy', 'Bypass') }
    $all += @('-File', $Path)
    if ($null -ne $Arguments) { $all += $Arguments }
    # Windows PowerShell 5.1 turns redirected native stderr into terminating errors under 'Stop'.
    $previous = $ErrorActionPreference
    $ErrorActionPreference = 'Continue'
    $output = $null
    $code = -1
    try {
        $output = & $executable @all 2>&1
        $code = [int]$LASTEXITCODE
    }
    finally { $ErrorActionPreference = $previous }
    $text = ''
    if ($null -ne $output) { $text = (@($output | ForEach-Object { [string]$_ }) -join "`n") }
    return [pscustomobject]@{ ExitCode = $code; Output = $text }
}

function New-TestDirectory {
    $path = Join-Path ([System.IO.Path]::GetTempPath()) ('MailBridgeDeployTests-' + [guid]::NewGuid().ToString('N'))
    [void](New-Item -ItemType Directory -Path $path)
    return $path
}

function Remove-TestDirectory {
    param([string]$Path)
    if (-not $Path -or -not (Test-Path -LiteralPath $Path)) { return }
    if ($script:OnWindows) {
        # rd removes a junction as a link and never follows it; Remove-Item in Windows PowerShell 5.1 may follow it.
        & "$env:SystemRoot\System32\cmd.exe" /c rd /s /q "$Path" | Out-Null
    }
    else {
        Remove-Item -LiteralPath $Path -Recurse -Force
    }
}

# ------------------------------------------------------------------------------------------ the scripts' own functions

$installScript = Join-Path $script:DeployRoot 'Install-MailBridge.ps1'
$upgradeScript = Join-Path $script:DeployRoot 'Upgrade-MailBridge.ps1'
$uninstallScript = Join-Path $script:DeployRoot 'Uninstall-MailBridge.ps1'
$detectScript = Join-Path $script:DeployRoot 'Detect-MailBridge.ps1'
$healthScript = Join-Path $script:DeployRoot 'Get-MailBridgeHealth.ps1'
$buildScript = Join-Path $script:ScriptsRoot 'build.ps1'

# Defined here, unchanged, at the top level of this file so that every test can call them.
. ([scriptblock]::Create((Get-FunctionText -Path $healthScript -Names @('ConvertTo-UserKey', 'Get-WorstCode', 'ConvertTo-StaleMinutes', 'Get-SnapshotExitCode'))))
. ([scriptblock]::Create((Get-FunctionText -Path $installScript -Names @(
                'ConvertTo-ProductVersion', 'Get-InstallAction', 'Select-InstalledProduct', 'Get-InstallerArgumentProblem', 'Test-GuidText',
                'ConvertTo-PackedGuid', 'ConvertTo-ScriptExitCode', 'Get-RedactedLocation'))))
. ([scriptblock]::Create((Get-AssignmentText -Path $uninstallScript -Variable '$script:ConfirmationText')))
. ([scriptblock]::Create((Get-AssignmentText -Path $uninstallScript -Variable '$script:SafeDeleteSource')))
. ([scriptblock]::Create((Get-FunctionText -Path $uninstallScript -Names @(
                'Get-RemoveDataArgumentProblem', 'Get-ProfileStatePath', 'Test-UserAccountSid', 'Initialize-SafeDelete', 'Remove-UserState'))))
. ([scriptblock]::Create((Get-FunctionText -Path $detectScript -Names @('Get-DetectArgumentProblem', 'Get-DetectionResult'))))
. ([scriptblock]::Create((Get-FunctionText -Path $buildScript -Names @('Get-NamedLicenceText', 'Get-ArgumentProblem'))))

# The scripts read %ProgramFiles% and %ProgramData%, which exist on every Windows computer. Where this
# file runs on another system they are pointed at the temporary directory for the scripts it starts.
$script:RestoreEnvironment = @{}
foreach ($name in @('ProgramFiles', 'ProgramData')) {
    if ([string]::IsNullOrEmpty([Environment]::GetEnvironmentVariable($name))) {
        $script:RestoreEnvironment[$name] = $true
        [Environment]::SetEnvironmentVariable($name, [System.IO.Path]::GetTempPath())
    }
}

# ------------------------------------------------------------------------------------------ every script of the kit

Test-Case 'Every script parses and uses no PowerShell-7-only syntax' {
    $files = Get-KitScript
    Assert-True ($files.Count -ge 7) "only $($files.Count) script(s) found"
    $problems = @()
    foreach ($file in $files) {
        $parsed = Get-ScriptAst -Path $file.FullName
        foreach ($problem in $parsed.Errors) { $problems += ('{0}:{1}: {2}' -f $file.Name, [int]$problem.Extent.StartLineNumber, [string]$problem.Message) }
        foreach ($node in $parsed.Ast.FindAll({ param($n) $null -ne $n }, $true)) {
            $kind = [string]$node.GetType().Name
            if ($kind -eq 'TernaryExpressionAst' -or $kind -eq 'PipelineChainAst') { $problems += ('{0}:{1}: {2}' -f $file.Name, [int]$node.Extent.StartLineNumber, $kind) }
        }
        foreach ($token in $parsed.Tokens) {
            $kind = [string]$token.Kind
            if (@('QuestionQuestion', 'QuestionQuestionEquals', 'QuestionDot', 'QuestionLBracket', 'AndAnd', 'OrOr') -contains $kind) {
                $problems += ('{0}:{1}: token {2}' -f $file.Name, [int]$token.Extent.StartLineNumber, $kind)
            }
        }
    }
    Assert-Equal 0 $problems.Count ($problems -join ' | ')
}

Test-Case 'Every script is plain ASCII or starts with a byte-order mark (Windows PowerShell 5.1 reads anything else as ANSI)' {
    $problems = @()
    foreach ($file in (Get-KitScript)) {
        $bytes = [System.IO.File]::ReadAllBytes($file.FullName)
        $hasMark = ($bytes.Length -ge 3 -and $bytes[0] -eq 0xEF -and $bytes[1] -eq 0xBB -and $bytes[2] -eq 0xBF)
        if ($hasMark) { continue }
        $line = 1
        foreach ($byte in $bytes) {
            if ($byte -eq 10) { $line++ }
            if ($byte -gt 127) {
                $problems += ('{0}:{1}' -f $file.Name, $line)
                break
            }
        }
    }
    Assert-Equal 0 $problems.Count ($problems -join ' | ')
}

Test-Case 'The check for a generic List inside @( ) finds the pattern and nothing else' {
    $bad = @'
$reports = New-Object System.Collections.Generic.List[object]
$reports.Add(1)
$considered = @($reports)
$script:names = [System.Collections.Generic.List[string]]::new()
$copy = @($script:names)
[System.Collections.Generic.List[int]]$typed = $null
$again = @($typed)
'@
    $errors = $null
    $tokens = $null
    $ast = [System.Management.Automation.Language.Parser]::ParseInput($bad, [ref]$tokens, [ref]$errors)
    $found = @(Find-WrappedGenericList -Ast $ast)
    Assert-Equal 3 $found.Count ($found -join ' | ')
    Assert-Match '^line 3: ' ([string]$found[0])

    $good = @'
$reports = New-Object System.Collections.Generic.List[object]
$a = @($reports | Where-Object { $_ })
$b = $reports.ToArray()
$c = @($reports.ToArray())
$plain = @()
$d = @($plain)
'@
    $ast = [System.Management.Automation.Language.Parser]::ParseInput($good, [ref]$tokens, [ref]$errors)
    $found = @(Find-WrappedGenericList -Ast $ast)
    Assert-Equal 0 $found.Count ($found -join ' | ')
}

Test-Case 'No script wraps a generic List in @( )' {
    $problems = @()
    foreach ($file in (Get-KitScript)) {
        $parsed = Get-ScriptAst -Path $file.FullName
        foreach ($finding in @(Find-WrappedGenericList -Ast $parsed.Ast)) { $problems += ('{0} {1}' -f $file.Name, [string]$finding) }
    }
    Assert-Equal 0 $problems.Count ($problems -join ' | ')
}

Test-Case 'The common helpers are the same text in the install, upgrade and uninstall scripts' {
    $install = Get-CommonHelperRegion -Path $installScript
    Assert-True ($install.Length -gt 2000) 'the region was not found in Install-MailBridge.ps1'
    Assert-Match '#endregion Common helpers$' $install
    Assert-True ($install -ceq (Get-CommonHelperRegion -Path $upgradeScript)) 'Upgrade-MailBridge.ps1 differs'
    Assert-True ($install -ceq (Get-CommonHelperRegion -Path $uninstallScript)) 'Uninstall-MailBridge.ps1 differs'
    $a = Get-FunctionText -Path $installScript -Names @('ConvertTo-ProductVersion', 'ConvertTo-PackedGuid')
    $b = Get-FunctionText -Path $detectScript -Names @('ConvertTo-ProductVersion', 'ConvertTo-PackedGuid')
    Assert-True ($a -ceq $b) 'Detect-MailBridge.ps1 has its own variant of a shared function'
}

Test-Case 'No deployment script declares parameters PowerShell would reject with exit code 1' {
    # [CmdletBinding()] and validation attributes on the script's own parameters turn a mistake in the
    # arguments into a PowerShell error (exit code 1) instead of the documented exit code 2.
    foreach ($path in @($installScript, $upgradeScript, $uninstallScript, $detectScript, $healthScript, $buildScript)) {
        $parsed = Get-ScriptAst -Path $path
        $block = $parsed.Ast.ParamBlock
        Assert-True ($null -ne $block) "$path has no param block"
        Assert-Equal 0 $block.Attributes.Count "${path}: attributes on the param block"
        foreach ($parameter in $block.Parameters) {
            foreach ($attribute in $parameter.Attributes) {
                $isType = ($attribute -is [System.Management.Automation.Language.TypeConstraintAst])
                Assert-True $isType "${path}: parameter $([string]$parameter.Name.Extent.Text) carries $([string]$attribute.Extent.Text)"
                $typeName = [string]$attribute.TypeName.FullName
                Assert-True (@('string', 'switch') -contains $typeName) "${path}: parameter $([string]$parameter.Name.Extent.Text) is typed $typeName, which PowerShell itself would validate"
            }
        }
    }
}

# ------------------------------------------------------------------------------------------ health check logic

Test-Case 'A snapshot name is built by the same rule as the agent builds it' {
    # The same vectors as The_user_key_keeps_letters_digits_underscore_hyphen_and_dot_and_replaces_everything_else
    # in tests\MailBridge.Host.Tests\CliTests.cs (AppPaths.UserKey).
    $umlaut = [string][char]0x00FC
    $kanji = ([string][char]0x540D) + ([string][char]0x524D)
    $quote = [string][char]34
    $vectors = @(
        @('CONTOSO', 'alice', 'CONTOSO_alice'),
        @('', 'alice', 'alice'),
        @('AzureAD', 'Jane Doe', 'AzureAD_Jane_Doe'),
        @('CONTOSO', "o'brien", 'CONTOSO_o_brien'),
        @('CORP', ('anna.m' + $umlaut + 'ller-2'), ('CORP_anna.m' + $umlaut + 'ller-2')),
        @('NT AUTHORITY', 'SYSTEM', 'NT_AUTHORITY_SYSTEM'),
        @('D', ('a\b/c:d*e?f' + $quote + 'g<h>i|j'), 'D_a_b_c_d_e_f_g_h_i_j'),
        @('D', 'user@example.com', 'D_user_example.com'),
        @('D', $kanji, ('D_' + $kanji)),
        @('D', '..', 'D_..')
    )
    foreach ($vector in $vectors) {
        Assert-Equal $vector[2] (ConvertTo-UserKey -Domain $vector[0] -User $vector[1]) "domain <$($vector[0])> user <$($vector[1])>"
    }
    Assert-Equal 'alice' (ConvertTo-UserKey -Domain $null -User 'alice')
}

Test-Case 'The worst exit code wins in the documented order 1, 6, 5, 4, 3, 7, 0' {
    Assert-Equal 0 (Get-WorstCode -Codes @())
    Assert-Equal 0 (Get-WorstCode -Codes @(0, 0))
    Assert-Equal 7 (Get-WorstCode -Codes @(0, 7))
    Assert-Equal 3 (Get-WorstCode -Codes @(7, 3, 0))
    Assert-Equal 4 (Get-WorstCode -Codes @(3, 4, 7))
    Assert-Equal 5 (Get-WorstCode -Codes @(4, 5, 3))
    Assert-Equal 6 (Get-WorstCode -Codes @(5, 6, 4))
    Assert-Equal 1 (Get-WorstCode -Codes @(6, 1, 5))
    Assert-Equal 1 (Get-WorstCode -Codes @(0, 99)) 'a code outside the contract is a general error'
}

Test-Case '-StaleMinutes accepts whole numbers from 1 to 10080 and nothing else' {
    Assert-Equal 10 (ConvertTo-StaleMinutes -Text '10')
    Assert-Equal 1 (ConvertTo-StaleMinutes -Text ' 1 ')
    Assert-Equal 10080 (ConvertTo-StaleMinutes -Text '10080')
    foreach ($text in @('', '0', '10081', '-5', '1.5', 'ten', '1e3', '999999', '0x10')) {
        Assert-True ($null -eq (ConvertTo-StaleMinutes -Text $text)) "<$text> was accepted"
    }
}

function Get-Verdict {
    # Get-SnapshotExitCode with the values of a healthy, running snapshot unless a test says otherwise.
    param([hashtable]$With)
    $values = @{
        State = 'running'; Stale = $false; SignedIn = $true; SessionAvailable = $true; AuthRequired = $false
        Errors = 0; Conflicts = 0; Failed = 0; OwnerVerified = $true; RequireCutoverReady = $false; CutoverReadiness = 'notReady'
    }
    foreach ($key in $With.Keys) { $values[$key] = $With[$key] }
    return (Get-SnapshotExitCode @values)
}

Test-Case 'A snapshot in state attention is reported as attention needed (4)' {
    Assert-Equal 0 ([int](Get-Verdict -With @{}).Code)
    $verdict = Get-Verdict -With @{ State = 'attention' }
    Assert-Equal 4 ([int]$verdict.Code)
    Assert-Match 'attention' (@($verdict.Reasons) -join '; ')
    Assert-Equal 4 ([int](Get-Verdict -With @{ State = 'Attention' }).Code) 'the state is compared without regard to case'
    Assert-Equal 4 ([int](Get-Verdict -With @{ State = 'error' }).Code)
    Assert-Equal 4 ([int](Get-Verdict -With @{ Errors = 2 }).Code)
    Assert-Equal 4 ([int](Get-Verdict -With @{ Conflicts = 1 }).Code)
    Assert-Equal 4 ([int](Get-Verdict -With @{ Failed = 1 }).Code)
    Assert-Equal 4 ([int](Get-Verdict -With @{ OwnerVerified = $false }).Code)
    Assert-Equal 0 ([int](Get-Verdict -With @{ OwnerVerified = $null }).Code) 'an owner that cannot be determined is not an alarm'
}

Test-Case 'Stopped is decided before stale, exactly as the command line does' {
    Assert-Equal 3 ([int](Get-Verdict -With @{ State = 'stopped'; Stale = $true }).Code)
    Assert-Equal 3 ([int](Get-Verdict -With @{ State = 'stopped'; Stale = $false }).Code)
    Assert-Equal 3 ([int](Get-Verdict -With @{ State = 'stopped'; Stale = $true; AuthRequired = $true; Errors = 5 }).Code)
    Assert-Equal 6 ([int](Get-Verdict -With @{ State = 'running'; Stale = $true }).Code)
    Assert-Equal 6 ([int](Get-Verdict -With @{ State = 'attention'; Stale = $true; AuthRequired = $true }).Code) 'only staleness is judged in a stale snapshot'
    Assert-Equal 6 ([int](Get-Verdict -With @{ State = 'running'; Stale = $true; SignedIn = $null }).Code)
    Assert-Equal 3 ([int](Get-Verdict -With @{ State = 'running'; Stale = $true; SignedIn = $false }).Code) 'a stale snapshot of a user who is not signed in'
}

Test-Case 'Sign-in required outranks attention, and the cut-over gate applies only when asked for' {
    Assert-Equal 5 ([int](Get-Verdict -With @{ AuthRequired = $true }).Code)
    Assert-Equal 5 ([int](Get-Verdict -With @{ AuthRequired = $true; State = 'attention'; Errors = 3 }).Code)
    Assert-Equal 3 ([int](Get-Verdict -With @{ SessionAvailable = $false }).Code)
    Assert-Equal 4 ([int](Get-Verdict -With @{ SessionAvailable = $false; Conflicts = 1 }).Code)
    Assert-Equal 0 ([int](Get-Verdict -With @{ CutoverReadiness = 'notReady' }).Code)
    Assert-Equal 7 ([int](Get-Verdict -With @{ RequireCutoverReady = $true; CutoverReadiness = 'notReady' }).Code)
    Assert-Equal 0 ([int](Get-Verdict -With @{ RequireCutoverReady = $true; CutoverReadiness = 'ready' }).Code)
    Assert-Equal 4 ([int](Get-Verdict -With @{ RequireCutoverReady = $true; CutoverReadiness = 'notReady'; Errors = 1 }).Code)
}

# ------------------------------------------------------------------------------------------ install and upgrade logic

Test-Case 'Versions are compared on major.minor.build, as Windows Installer compares them' {
    Assert-Equal '0.2.0' ([string](ConvertTo-ProductVersion -Text '0.2'))
    Assert-Equal '0.2.0' ([string](ConvertTo-ProductVersion -Text ' 0.2.0 '))
    Assert-Equal '1.2.3' ([string](ConvertTo-ProductVersion -Text '1.2.3.4'))
    foreach ($text in @('', 'abc', '1', '1.x.0', '-1.0.0')) {
        Assert-True ($null -eq (ConvertTo-ProductVersion -Text $text)) "<$text> was accepted"
    }
}

Test-Case 'A package is installed, upgraded, left alone, replaced or refused according to what is installed' {
    $a = '{11111111-1111-1111-1111-111111111111}'
    $b = '{22222222-2222-2222-2222-222222222222}'
    Assert-Equal 'Install' (Get-InstallAction -InstalledVersion '' -InstalledProductCode '' -PackageVersion '0.1.0' -PackageProductCode $a)
    Assert-Equal 'Upgrade' (Get-InstallAction -InstalledVersion '0.1.0' -InstalledProductCode $a -PackageVersion '0.2.0' -PackageProductCode $b)
    Assert-Equal 'Downgrade' (Get-InstallAction -InstalledVersion '0.3.0' -InstalledProductCode $a -PackageVersion '0.2.0' -PackageProductCode $b)
    Assert-Equal 'None' (Get-InstallAction -InstalledVersion '0.2.0' -InstalledProductCode $a -PackageVersion '0.2.0' -PackageProductCode $a)
    Assert-Equal 'None' (Get-InstallAction -InstalledVersion '0.2.0' -InstalledProductCode $a.ToLowerInvariant() -PackageVersion '0.2.0' -PackageProductCode $a.Trim('{', '}'))
    # The audit finding: the same version built again must replace the installed build, never sit next to it.
    Assert-Equal 'Reinstall' (Get-InstallAction -InstalledVersion '0.2.0' -InstalledProductCode $a -PackageVersion '0.2.0' -PackageProductCode $b)
    Assert-Equal 'Reinstall' (Get-InstallAction -InstalledVersion '0.2.0.7' -InstalledProductCode $a -PackageVersion '0.2.0' -PackageProductCode $b) 'a fourth field is ignored'
    Assert-Equal 'Reinstall' (Get-InstallAction -InstalledVersion '0.2.0' -InstalledProductCode $a -PackageVersion '0.2.0' -PackageProductCode '')
    Assert-Equal 'Upgrade' (Get-InstallAction -InstalledVersion 'unreadable' -InstalledProductCode $a -PackageVersion '0.2.0' -PackageProductCode $b)
    Assert-Equal 'Invalid' (Get-InstallAction -InstalledVersion '0.1.0' -InstalledProductCode $a -PackageVersion 'unreadable' -PackageProductCode $b)
}

Test-Case 'A package is compared with its own registration when it has one, otherwise with the newest product' {
    $a = [pscustomobject]@{ ProductCode = '{AAAAAAAA-AAAA-AAAA-AAAA-AAAAAAAAAAAA}'; DisplayVersion = '0.2.0' }
    $b = [pscustomobject]@{ ProductCode = '{BBBBBBBB-BBBB-BBBB-BBBB-BBBBBBBBBBBB}'; DisplayVersion = '0.2.0' }
    Assert-True ($null -eq (Select-InstalledProduct -Products @() -PackageProductCode $a.ProductCode))
    Assert-Equal $a.ProductCode ([string](Select-InstalledProduct -Products @($a, $b) -PackageProductCode '{cccccccc-cccc-cccc-cccc-cccccccccccc}').ProductCode)
    Assert-Equal $b.ProductCode ([string](Select-InstalledProduct -Products @($a, $b) -PackageProductCode 'bbbbbbbb-bbbb-bbbb-bbbb-bbbbbbbbbbbb').ProductCode)
    Assert-Equal $a.ProductCode ([string](Select-InstalledProduct -Products @($a) -PackageProductCode '').ProductCode)
}

Test-Case 'The installer location and its hash are judged before anything is touched' {
    $hash = 'a' * 64
    Assert-Equal '' (Get-InstallerArgumentProblem -InstallerPath 'C:\Temp\MailBridge.msi' -Sha256 '')
    Assert-Equal '' (Get-InstallerArgumentProblem -InstallerPath '\\server\share\MailBridge.msi' -Sha256 $hash)
    Assert-Equal '' (Get-InstallerArgumentProblem -InstallerPath 'https://downloads.example.invalid/MailBridge.msi' -Sha256 (' ' + $hash.ToUpperInvariant() + ' '))
    Assert-Match 'required' (Get-InstallerArgumentProblem -InstallerPath '' -Sha256 $hash)
    Assert-Match 'required' (Get-InstallerArgumentProblem -InstallerPath '   ' -Sha256 '')
    Assert-Match 'http://' (Get-InstallerArgumentProblem -InstallerPath 'http://downloads.example.invalid/MailBridge.msi' -Sha256 $hash)
    Assert-Match 'http://' (Get-InstallerArgumentProblem -InstallerPath 'HTTP://downloads.example.invalid/MailBridge.msi' -Sha256 $hash)
    Assert-Match '64 hexadecimal' (Get-InstallerArgumentProblem -InstallerPath 'C:\Temp\MailBridge.msi' -Sha256 'abc')
    Assert-Match '64 hexadecimal' (Get-InstallerArgumentProblem -InstallerPath 'C:\Temp\MailBridge.msi' -Sha256 ('g' * 64))
    Assert-Match 'mandatory' (Get-InstallerArgumentProblem -InstallerPath 'https://downloads.example.invalid/MailBridge.msi' -Sha256 '')
    Assert-Match 'mandatory' (Get-InstallerArgumentProblem -InstallerPath 'HTTPS://downloads.example.invalid/MailBridge.msi' -Sha256 '')
}

Test-Case 'An Entra client ID must be a GUID' {
    Assert-True (Test-GuidText -Text '0f1e2d3c-4b5a-6978-8796-a5b4c3d2e1f0')
    Assert-True (Test-GuidText -Text ' 0F1E2D3C-4B5A-6978-8796-A5B4C3D2E1F0 ')
    foreach ($text in @('', 'common', '{0f1e2d3c-4b5a-6978-8796-a5b4c3d2e1f0}', '0f1e2d3c4b5a69788796a5b4c3d2e1f0', '0f1e2d3c-4b5a-6978-8796-a5b4c3d2e1f', '0f1e2d3c-4b5a-6978-8796-a5b4c3d2e1f0; calc')) {
        Assert-False (Test-GuidText -Text $text) "<$text> was accepted"
    }
}

Test-Case 'Windows Installer results map to the documented exit codes, and query strings are never logged' {
    Assert-Equal 0 (ConvertTo-ScriptExitCode -MsiExitCode 0)
    Assert-Equal 3010 (ConvertTo-ScriptExitCode -MsiExitCode 3010)
    Assert-Equal 3010 (ConvertTo-ScriptExitCode -MsiExitCode 1641)
    foreach ($code in @(1, 1602, 1603, 1618, 1638)) { Assert-Equal 1 (ConvertTo-ScriptExitCode -MsiExitCode $code) "msiexec $code" }
    Assert-Equal 'https://downloads.example.invalid/a.msi?<redacted>' (Get-RedactedLocation -Location 'https://downloads.example.invalid/a.msi?sv=1&sig=SECRET')
    Assert-Equal '\\server\share\a.msi' (Get-RedactedLocation -Location '\\server\share\a.msi')
    # The packed form of the product's UpgradeCode, as Windows Installer stores it under UpgradeCodes.
    Assert-Equal '86C377913B974114BBC10DF022AEF605' (ConvertTo-PackedGuid -Guid '{19773C68-79B3-4114-BB1C-D00F22EA6F50}')
    Assert-Equal '19773C6879B34114BB1CD00F22EA6F50' (ConvertTo-PackedGuid -Guid (ConvertTo-PackedGuid -Guid '{19773C68-79B3-4114-BB1C-D00F22EA6F50}')) 'the transformation is its own inverse'
}

# ------------------------------------------------------------------------------------------ detection logic

Test-Case 'Detection reports the newest registered version and compares it with the minimum' {
    Assert-Equal '' (Get-DetectArgumentProblem -MinimumVersion '' -Unknown @())
    Assert-Equal '' (Get-DetectArgumentProblem -MinimumVersion '0.2.0' -Unknown @())
    Assert-Match 'Invalid -MinimumVersion' (Get-DetectArgumentProblem -MinimumVersion 'two' -Unknown @())
    Assert-Match 'Invalid arguments: -Bogus 3' (Get-DetectArgumentProblem -MinimumVersion '' -Unknown @('-Bogus', 3))

    $result = Get-DetectionResult -InstalledVersions @() -MinimumVersion ''
    Assert-Equal 1 ([int]$result.ExitCode)
    Assert-Equal 'NotInstalled' ([string]$result.Text)
    $result = Get-DetectionResult -InstalledVersions @('0.1.0') -MinimumVersion ''
    Assert-Equal 0 ([int]$result.ExitCode)
    Assert-Equal '0.1.0' ([string]$result.Text)
    $result = Get-DetectionResult -InstalledVersions @('0.1.0', '0.10.0', '0.9.0') -MinimumVersion '0.10'
    Assert-Equal 0 ([int]$result.ExitCode) 'versions are compared as numbers and on three fields'
    Assert-Equal '0.10.0' ([string]$result.Text)
    $result = Get-DetectionResult -InstalledVersions @('0.1.0') -MinimumVersion '0.2.0'
    Assert-Equal 1 ([int]$result.ExitCode)
    Assert-Match '^Outdated: installed 0\.1\.0, required at least 0\.2\.0$' ([string]$result.Text)
}

# ------------------------------------------------------------------------------------------ uninstall logic

Test-Case 'User data is removed only with the exact confirmation text' {
    Assert-Equal '' (Get-RemoveDataArgumentProblem -RemoveUserData $false -Confirmation '')
    Assert-Equal '' (Get-RemoveDataArgumentProblem -RemoveUserData $true -Confirmation 'DELETE MIGRATION STATE')
    foreach ($text in @('', 'delete migration state', 'DELETE MIGRATION STATE ', ' DELETE MIGRATION STATE', 'DELETE  MIGRATION STATE', 'yes')) {
        Assert-Match 'requires -ConfirmRemoveUserData' (Get-RemoveDataArgumentProblem -RemoveUserData $true -Confirmation $text) "<$text>"
    }
    Assert-Match 'without -RemoveUserData' (Get-RemoveDataArgumentProblem -RemoveUserData $false -Confirmation 'DELETE MIGRATION STATE')
}

Test-Case 'Only the state directory of a plain profile path on a local drive is ever a candidate for deletion' {
    Assert-Equal 'C:\Users\alice\AppData\Local\SnelsonServer\MailBridge' (Get-ProfileStatePath -ProfilePath 'C:\Users\alice')
    Assert-Equal 'C:\Users\alice\AppData\Local\SnelsonServer\MailBridge' (Get-ProfileStatePath -ProfilePath ' C:\Users\alice\ ')
    Assert-Equal 'D:\Profiles\Jane Doe\AppData\Local\SnelsonServer\MailBridge' (Get-ProfileStatePath -ProfilePath 'D:\Profiles\Jane Doe')
    Assert-Equal 'C:\Users\o''brien.CONTOSO\AppData\Local\SnelsonServer\MailBridge' (Get-ProfileStatePath -ProfilePath 'C:\Users\o''brien.CONTOSO')
    $refused = @(
        '', '   ', 'C:', 'C:\', 'Users\alice', '\Users\alice', '\\server\profiles\alice', '\\?\C:\Users\alice', 'C:Users\alice',
        'C:\Users\..\Windows', 'C:\Users\.\alice', 'C:\Users\\alice', 'C:\Users\alice.', 'C:\Users\alice \AppData', 'C:/Users/alice',
        'C:\Users\al*ce', 'C:\Users\al?ce', 'C:\Users\alice:stream', 'C:\Users\<alice>', 'C:\Users\a|b', '%SystemDrive%\Users\alice'
    )
    foreach ($path in $refused) { Assert-Equal '' (Get-ProfileStatePath -ProfilePath $path) "<$path> was accepted" }
}

Test-Case 'Only the profiles of real user accounts are considered' {
    Assert-True (Test-UserAccountSid -Sid 'S-1-5-21-1004336348-1177238915-682003330-1001')
    Assert-True (Test-UserAccountSid -Sid 'S-1-12-1-1234567890-1234567890-1234567890-1234567890')
    foreach ($sid in @('S-1-5-18', 'S-1-5-19', 'S-1-5-20', 'S-1-5-32-544', 'S-1-5-21-1-2-3-1001.bak', 'S-1-5-21-1-2-3', 'S-1-5-80-1-2-3-4-5', '')) {
        Assert-False (Test-UserAccountSid -Sid $sid) "<$sid> was accepted"
    }
}

Test-Case 'The code that deletes user data compiles' {
    Initialize-SafeDelete
    Assert-True ($null -ne ('SnelsonServer.MailBridge.Deploy.SafeDelete' -as [type]))
    Initialize-SafeDelete    # a second call must not try to define the class again
}

# ---- Windows only: the deletion itself. Junctions need no special privilege.
$script:PathHelper = @'
using System;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace SnelsonServer.MailBridge.DeployTests
{
    public static class RealPath
    {
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern SafeFileHandle CreateFileW(string fileName, uint desiredAccess, uint shareMode, IntPtr securityAttributes, uint creationDisposition, uint flagsAndAttributes, IntPtr templateFile);

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern uint GetFinalPathNameByHandleW(SafeFileHandle file, StringBuilder filePath, uint filePathLength, uint flags);

        // Where a directory really is: long names, no links. "\\?\C:\x" is returned as "C:\x".
        public static string Of(string directory)
        {
            using (SafeFileHandle handle = CreateFileW(directory, 0x80, 7, IntPtr.Zero, 3, 0x02000000, IntPtr.Zero))
            {
                if (handle.IsInvalid) throw new InvalidOperationException("Cannot open " + directory + " (error " + Marshal.GetLastWin32Error() + ").");
                StringBuilder buffer = new StringBuilder(2048);
                uint length = GetFinalPathNameByHandleW(handle, buffer, (uint)buffer.Capacity, 0);
                if (length == 0 || length >= (uint)buffer.Capacity) throw new InvalidOperationException("Cannot resolve " + directory + ".");
                string text = buffer.ToString();
                return text.StartsWith(@"\\?\") ? text.Substring(4) : text;
            }
        }
    }
}
'@

function New-JunctionTestRoot {
    # A new directory whose path is the real one (no short names, no links), as the deletion requires.
    if ($null -eq ('SnelsonServer.MailBridge.DeployTests.RealPath' -as [type])) { Add-Type -TypeDefinition $script:PathHelper -Language CSharp -IgnoreWarnings }
    return [string][SnelsonServer.MailBridge.DeployTests.RealPath]::Of((New-TestDirectory))
}

function New-Junction {
    param([string]$Link, [string]$Target)
    & "$env:SystemRoot\System32\cmd.exe" /c mklink /J "$Link" "$Target" | Out-Null
    if ($LASTEXITCODE -ne 0) { throw "mklink /J failed for $Link" }
}

function New-TestFile {
    param([string]$Path, [string]$Content = 'x')
    [void](New-Item -ItemType Directory -Path (Split-Path -Parent $Path) -Force)
    [System.IO.File]::WriteAllText($Path, $Content)
}

Test-Case 'Removing user data deletes the state directory, removes a junction as a link and leaves its target alone' -WindowsOnly {
    Initialize-SafeDelete
    $root = New-JunctionTestRoot
    try {
        $state = Get-ProfileStatePath -ProfilePath (Join-Path $root 'alice')
        Assert-True ($state.Length -gt 0) "the test directory $root is not a plain local path"
        New-TestFile -Path (Join-Path $state 'state.db')
        New-TestFile -Path (Join-Path $state 'logs\agent-1.log')
        New-TestFile -Path (Join-Path $state 'spool\a\b\message.eml')
        $readOnly = Join-Path $state 'spool\read-only.eml'
        New-TestFile -Path $readOnly
        (Get-Item -LiteralPath $readOnly).IsReadOnly = $true
        $victim = Join-Path $root 'victim'
        New-TestFile -Path (Join-Path $victim 'keep.txt') -Content 'must survive'
        New-TestFile -Path (Join-Path $victim 'deep\keep-too.txt') -Content 'must survive'
        New-Junction -Link (Join-Path $state 'spool\link-to-victim') -Target $victim

        $removed = Remove-UserState -StatePath $state
        # state.db; logs and its file; spool, a, b and the message; the read-only file; the junction; the directory itself.
        Assert-Equal 10 $removed
        Assert-False (Test-Path -LiteralPath $state) 'the state directory is still there'
        Assert-False (Test-Path -LiteralPath (Split-Path -Parent $state)) 'the empty company directory is still there'
        Assert-True (Test-Path -LiteralPath (Split-Path -Parent (Split-Path -Parent $state))) 'AppData\Local itself was removed'
        Assert-Equal 'must survive' ([System.IO.File]::ReadAllText((Join-Path $victim 'keep.txt')))
        Assert-Equal 'must survive' ([System.IO.File]::ReadAllText((Join-Path $victim 'deep\keep-too.txt')))
        Assert-Equal 0 (Remove-UserState -StatePath $state) 'nothing is left to remove'
    }
    finally { Remove-TestDirectory -Path $root }
}

Test-Case 'Removing user data refuses a state directory that is really somewhere else' -WindowsOnly {
    Initialize-SafeDelete
    $root = New-JunctionTestRoot
    try {
        # <profile>\AppData\Local\SnelsonServer is a junction to a directory outside the profile.
        $elsewhere = Join-Path $root 'elsewhere'
        New-TestFile -Path (Join-Path $elsewhere 'MailBridge\precious.txt') -Content 'must survive'
        $local = Join-Path $root 'mallory\AppData\Local'
        [void](New-Item -ItemType Directory -Path $local -Force)
        New-Junction -Link (Join-Path $local 'SnelsonServer') -Target $elsewhere
        $state = Get-ProfileStatePath -ProfilePath (Join-Path $root 'mallory')

        $message = ''
        try { [void](Remove-UserState -StatePath $state) }
        catch {
            $exception = $_.Exception
            while ($null -ne $exception.InnerException) { $exception = $exception.InnerException }
            $message = [string]$exception.Message
        }
        Assert-Match 'Refusing to delete' $message
        Assert-Equal 'must survive' ([System.IO.File]::ReadAllText((Join-Path $elsewhere 'MailBridge\precious.txt')))
        Assert-True (Test-Path -LiteralPath (Join-Path $local 'SnelsonServer')) 'the junction itself was removed'

        # The state directory itself is a junction: it is not what the path says it is, so it is refused too.
        $other = Join-Path $root 'other'
        New-TestFile -Path (Join-Path $other 'precious.txt') -Content 'must survive'
        $company = Join-Path $root 'trudy\AppData\Local\SnelsonServer'
        [void](New-Item -ItemType Directory -Path $company -Force)
        New-Junction -Link (Join-Path $company 'MailBridge') -Target $other
        $removed = Remove-UserState -StatePath (Get-ProfileStatePath -ProfilePath (Join-Path $root 'trudy'))
        Assert-Equal 1 $removed 'a junction in place of the state directory is removed as a link'
        Assert-Equal 'must survive' ([System.IO.File]::ReadAllText((Join-Path $other 'precious.txt')))
    }
    finally { Remove-TestDirectory -Path $root }
}

Test-Case 'The company directory is kept when something else is in it' -WindowsOnly {
    Initialize-SafeDelete
    $root = New-JunctionTestRoot
    try {
        $state = Get-ProfileStatePath -ProfilePath (Join-Path $root 'bob')
        New-TestFile -Path (Join-Path $state 'state.db')
        $neighbour = Join-Path (Split-Path -Parent $state) 'OtherProduct\settings.json'
        New-TestFile -Path $neighbour -Content 'must survive'
        Assert-Equal 2 (Remove-UserState -StatePath $state)
        Assert-False (Test-Path -LiteralPath $state)
        Assert-Equal 'must survive' ([System.IO.File]::ReadAllText($neighbour))
        Assert-Equal 0 (Remove-UserState -StatePath (Get-ProfileStatePath -ProfilePath (Join-Path $root 'nobody'))) 'a profile without state'
    }
    finally { Remove-TestDirectory -Path $root }
}

# ------------------------------------------------------------------------------------------ build script logic

Test-Case 'The build finds the licence texts the list names, and every one of them is in docs\third-party' {
    $names = @(Get-NamedLicenceText -ListText 'see `licences\XstReader-LICENSE.txt`, dotnet-runtime-THIRD-PARTY-NOTICES.txt and SQLite-PUBLIC-DOMAIN.txt; XstReader-LICENSE.txt again; not LICENSE.txt')
    Assert-Equal 'dotnet-runtime-THIRD-PARTY-NOTICES.txt|SQLite-PUBLIC-DOMAIN.txt|XstReader-LICENSE.txt' ($names -join '|')
    Assert-Equal 0 (@(Get-NamedLicenceText -ListText 'nothing here').Count)

    $list = Join-Path $script:RepoRoot 'docs\third-party-licences.md'
    $texts = Join-Path $script:RepoRoot 'docs\third-party'
    $named = @(Get-NamedLicenceText -ListText ([System.IO.File]::ReadAllText($list)))
    Assert-True ($named.Count -ge 10) "only $($named.Count) licence text(s) are named in docs\third-party-licences.md"
    foreach ($name in $named) {
        $path = Join-Path $texts $name
        Assert-True (Test-Path -LiteralPath $path -PathType Leaf) "docs\third-party\$name is named but does not exist"
        Assert-True ((Get-Item -LiteralPath $path).Length -gt 200) "docs\third-party\$name is empty"
    }
    foreach ($file in @(Get-ChildItem -LiteralPath $texts -Filter '*.txt' -File)) {
        Assert-True ($named -contains $file.Name) "docs\third-party\$($file.Name) is shipped but docs\third-party-licences.md does not name it"
    }
}

Test-Case 'The build judges its arguments before it builds anything' {
    Assert-Equal '' (Get-ArgumentProblem -Configuration 'Release' -Version '' -Unknown @())
    Assert-Equal '' (Get-ArgumentProblem -Configuration 'Debug' -Version '1.2.3' -Unknown @())
    Assert-Match 'unknown argument' (Get-ArgumentProblem -Configuration 'Release' -Version '' -Unknown @('-Bogus'))
    Assert-Match 'must not be empty' (Get-ArgumentProblem -Configuration ' ' -Version '' -Unknown @())
    Assert-Match 'not a configuration name' (Get-ArgumentProblem -Configuration 'Release;calc' -Version '' -Unknown @())
    foreach ($version in @('1.2', '1.2.3.4', 'v1.2.3', '1.2.x')) {
        Assert-Match 'major\.minor\.build' (Get-ArgumentProblem -Configuration 'Release' -Version $version -Unknown @()) "<$version>"
    }
}

# ------------------------------------------------------------------------------------------ the scripts themselves

Test-Case 'Invalid arguments end every script with exit code 2' {
    $hash = 'a' * 64
    $cases = @(
        @($detectScript, @('-Bogus')),
        @($detectScript, @('-MinimumVersion', 'two')),
        @($detectScript, @('0.1.0', 'stray')),
        @($installScript, @()),
        @($installScript, @('-InstallerPath', 'http://downloads.example.invalid/a.msi', '-Sha256', $hash)),
        @($installScript, @('-InstallerPath', 'https://downloads.example.invalid/a.msi')),
        @($installScript, @('-InstallerPath', 'C:\Temp\a.msi', '-Sha256', 'abc')),
        @($installScript, @('-InstallerPath', 'C:\Temp\a.msi', '-EntraClientId', 'not-a-guid')),
        @($installScript, @('-InstallerPath', 'C:\Temp\a.msi', '-Bogus', '1')),
        @($upgradeScript, @()),
        @($upgradeScript, @('-InstallerPath', 'http://downloads.example.invalid/a.msi')),
        @($upgradeScript, @('-InstallerPath', 'C:\Temp\a.msi', '-EntraClientId', '0f1e2d3c-4b5a-6978-8796-a5b4c3d2e1f0')),
        @($uninstallScript, @('-RemoveUserData')),
        @($uninstallScript, @('-RemoveUserData', '-ConfirmRemoveUserData', 'delete migration state')),
        @($uninstallScript, @('-ConfirmRemoveUserData', 'DELETE MIGRATION STATE')),
        @($uninstallScript, @('-Force')),
        @($healthScript, @('-Bogus')),
        @($healthScript, @('-StaleMinutes', 'ten')),
        @($healthScript, @('-StaleMinutes', '0')),
        @($healthScript, @('-SummaryOnly', '-JsonOnly')),
        @($buildScript, @('-Bogus')),
        @($buildScript, @('-Version', '1.2')),
        @($buildScript, @('-Configuration', 'Release;calc'))
    )
    $problems = @()
    foreach ($case in $cases) {
        $result = Invoke-KitScript -Path ([string]$case[0]) -Arguments ([string[]]$case[1])
        if ($result.ExitCode -ne 2) {
            $problems += ('{0} {1}: exit {2}: {3}' -f (Split-Path -Leaf ([string]$case[0])), (([string[]]$case[1]) -join ' '), $result.ExitCode, $result.Output)
        }
    }
    Assert-Equal 0 $problems.Count ($problems -join ' || ')
}

function Invoke-HealthScript {
    # Runs the health script against one snapshot written for the current user. Returns ExitCode, Output and Document.
    param([hashtable]$Snapshot, [string]$RawContent, [string[]]$Arguments)
    $directory = New-TestDirectory
    try {
        $domain = [string][Environment]::UserDomainName
        $user = [string][Environment]::UserName
        if ($null -ne $Snapshot) {
            $Snapshot['user'] = ('{0}\{1}' -f $domain, $user)
            $RawContent = ConvertTo-Json -InputObject $Snapshot -Depth 5
        }
        if ($RawContent) {
            $name = (ConvertTo-UserKey -Domain $domain -User $user) + '.json'
            [System.IO.File]::WriteAllText((Join-Path $directory $name), $RawContent)
        }
        $all = @('-HealthDirectory', $directory, '-NoCli', '-JsonOnly')
        if ($null -ne $Arguments) { $all += $Arguments }
        $result = Invoke-KitScript -Path $healthScript -Arguments $all
        $document = $null
        try { $document = $result.Output | ConvertFrom-Json } catch { $document = $null }
        return [pscustomobject]@{ ExitCode = $result.ExitCode; Output = $result.Output; Document = $document }
    }
    finally { Remove-TestDirectory -Path $directory }
}

function New-Snapshot {
    # A healthy snapshot as the agent writes it (deploy\sample-health.json shows the fields).
    param([hashtable]$With, [int]$HeartbeatAgeMinutes = 1)
    $snapshot = @{
        version = '0.1.0'; sessionAvailable = $true; state = 'running'; activeAccounts = 1; activeMappings = 2
        heartbeat = [DateTime]::UtcNow.AddMinutes(-$HeartbeatAgeMinutes).ToString('yyyy-MM-ddTHH:mm:ssZ')
        progress = @{ inScope = 10; done = 10; pending = 0; failed = 0 }
        bytesCopied = 1024; queueDepth = 0; pendingMoves = 0; conflicts = 0; errors = 0
        lastSuccessfulCheck = [DateTime]::UtcNow.AddMinutes(-2).ToString('yyyy-MM-ddTHH:mm:ssZ')
        authRequired = $false; cutoverReadiness = 'notReady'
    }
    if ($null -ne $With) { foreach ($key in $With.Keys) { $snapshot[$key] = $With[$key] } }
    return $snapshot
}

Test-Case 'The health script reports a healthy, running agent as healthy (0)' {
    $run = Invoke-HealthScript -Snapshot (New-Snapshot)
    Assert-Equal 0 $run.ExitCode $run.Output
    Assert-True ($null -ne $run.Document) $run.Output
    Assert-Equal 0 ([int]$run.Document.exitCode)
    Assert-Equal 'OK' ([string]$run.Document.status)
    Assert-Equal 1 ([int]$run.Document.counts.snapshots)
    Assert-Equal 1 ([int]$run.Document.counts.healthy)
    Assert-Equal 'running' ([string]@($run.Document.users)[0].state)
}

Test-Case 'The health script reports state attention as attention needed (4)' {
    $run = Invoke-HealthScript -Snapshot (New-Snapshot -With @{ state = 'attention' })
    Assert-Equal 4 $run.ExitCode $run.Output
    Assert-Equal 'ATTENTION' ([string]$run.Document.status)
    Assert-Equal 1 ([int]$run.Document.counts.attention)
    $run = Invoke-HealthScript -Snapshot (New-Snapshot -With @{ conflicts = 2 })
    Assert-Equal 4 $run.ExitCode $run.Output
}

Test-Case 'The health script reports a stopped agent as not running (3) even when its snapshot is old' {
    $run = Invoke-HealthScript -Snapshot (New-Snapshot -With @{ state = 'stopped' } -HeartbeatAgeMinutes 600)
    Assert-Equal 3 $run.ExitCode $run.Output
    Assert-Equal 'NOT_RUNNING' ([string]$run.Document.status)
    Assert-Equal $true ([bool]@($run.Document.users)[0].stale)
}

Test-Case 'The health script reports an old heartbeat of a running agent as stale (6)' {
    $run = Invoke-HealthScript -Snapshot (New-Snapshot -HeartbeatAgeMinutes 600)
    Assert-True ($null -ne $run.Document) $run.Output
    # Elevated, the script also knows who is signed in: a stale snapshot of a user without a desktop is "not running".
    $expected = 6
    if (@($run.Document.users)[0].signedIn -eq $false) { $expected = 3 }
    Assert-Equal $expected $run.ExitCode $run.Output
    $run = Invoke-HealthScript -Snapshot (New-Snapshot -HeartbeatAgeMinutes 600) -Arguments @('-StaleMinutes', '10080')
    Assert-Equal 0 $run.ExitCode $run.Output
}

Test-Case 'The health script reports sign-in required (5), a missing snapshot (3), an unreadable one (1) and the cut-over gate (7)' {
    $run = Invoke-HealthScript -Snapshot (New-Snapshot -With @{ authRequired = $true; state = 'attention' })
    Assert-Equal 5 $run.ExitCode $run.Output
    $run = Invoke-HealthScript
    Assert-Equal 3 $run.ExitCode $run.Output
    Assert-Equal 0 ([int]$run.Document.counts.snapshots)
    $run = Invoke-HealthScript -RawContent 'this is not JSON {'
    Assert-Equal 1 $run.ExitCode $run.Output
    Assert-Equal 1 ([int]$run.Document.counts.unreadable)
    $run = Invoke-HealthScript -Snapshot (New-Snapshot) -Arguments @('-RequireCutoverReady')
    Assert-Equal 7 $run.ExitCode $run.Output
    $run = Invoke-HealthScript -Snapshot (New-Snapshot -With @{ cutoverReadiness = 'ready' }) -Arguments @('-RequireCutoverReady')
    Assert-Equal 0 $run.ExitCode $run.Output
}

Test-Case 'The health script ends with a one-line summary, and it is the only line with -SummaryOnly' {
    $directory = New-TestDirectory
    try {
        $result = Invoke-KitScript -Path $healthScript -Arguments @('-HealthDirectory', $directory, '-NoCli', '-SummaryOnly')
        Assert-Equal 3 $result.ExitCode $result.Output
        Assert-Match '^MailBridge health: NOT_RUNNING \(exit 3\) \| users=0 ' $result.Output
        Assert-False ($result.Output.Contains("`n")) $result.Output
    }
    finally { Remove-TestDirectory -Path $directory }
}

foreach ($name in $script:RestoreEnvironment.Keys) { [Environment]::SetEnvironmentVariable($name, $null) }

# ------------------------------------------------------------------------------------------ result

Write-Host ''
Write-Host ("{0} passed, {1} failed, {2} skipped (PowerShell {3})" -f $script:Passed, $script:Failed, $script:Skipped, [string]$PSVersionTable.PSVersion)
if ($script:Failed -gt 0) { exit 1 }
exit 0
