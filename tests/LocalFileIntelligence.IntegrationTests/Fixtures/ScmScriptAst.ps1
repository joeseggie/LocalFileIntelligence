param([string] $Renderer, [string] $Executor)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

function Read-ScriptAst([string] $Path) {
    $tokens = $null
    $errors = $null
    $ast = [Management.Automation.Language.Parser]::ParseFile($Path, [ref] $tokens, [ref] $errors)
    if ($errors.Count -ne 0) { throw ($errors | Out-String) }
    return $ast
}

$render = Read-ScriptAst $Renderer
$pureNodes = @(
    'ArrayExpressionAst', 'ArrayLiteralAst', 'AssignmentStatementAst', 'BinaryExpressionAst', 'CommandExpressionAst',
    'ConstantExpressionAst', 'ConvertExpressionAst', 'ExpandableStringExpressionAst', 'ForEachStatementAst',
    'HashtableAst', 'IfStatementAst', 'InvokeMemberExpressionAst', 'MemberExpressionAst', 'NamedBlockAst',
    'ParamBlockAst', 'ParameterAst', 'ParenExpressionAst', 'PipelineAst', 'ScriptBlockAst', 'StatementBlockAst',
    'StringConstantExpressionAst', 'ThrowStatementAst', 'TypeConstraintAst', 'TypeExpressionAst', 'VariableExpressionAst'
)
$pureVariables = @('OwnerSid', 'DataDirectory', 'ExePath', 'AttemptId', 'path', 'segment', 'component', 'image')
foreach ($node in $render.FindAll({ param($ast) $true }, $true)) {
    if ($node.GetType().Name -notin $pureNodes) { throw "Renderer is not pure: $($node.GetType().Name)" }
    if ($node -is [Management.Automation.Language.VariableExpressionAst] -and
        $node.VariablePath.UserPath -notin $pureVariables) { throw 'Renderer uses external state.' }
    if (($node -is [Management.Automation.Language.TypeExpressionAst] -or
            $node -is [Management.Automation.Language.TypeConstraintAst]) -and
        $node.TypeName.FullName -notin @('string', 'uint64', 'uint32', 'pscustomobject')) { throw 'Unexpected renderer type.' }
    if ($node -is [Management.Automation.Language.MemberExpressionAst]) {
        if ($node.Member -isnot [Management.Automation.Language.StringConstantExpressionAst]) { throw 'Dynamic member.' }
        if ($node -is [Management.Automation.Language.InvokeMemberExpressionAst]) {
            if ($node.Static -or $node.Member.Value -notin @('EndsWith', 'Substring', 'Split')) { throw 'Unexpected renderer call.' }
        }
        elseif ($node.Member.Value -notin @('Length', 'MaxValue')) { throw 'Unexpected renderer member.' }
    }
}

$manage = Read-ScriptAst $Executor
$statements = $manage.EndBlock.Statements
$guard = @($statements | Where-Object { $_ -is [Management.Automation.Language.IfStatementAst] })
$confirmGuard = '-not ($PSBoundParameters.ContainsKey(''Confirm'') -and $PSBoundParameters[''Confirm''])'
if ($guard.Count -ne 3 -or $guard[0].Clauses[0].Item1.Extent.Text -cne '$WhatIfPreference' -or
    $guard[0].Clauses[0].Item2.Statements[-1] -isnot [Management.Automation.Language.ReturnStatementAst] -or
    $guard[1].Clauses[0].Item1.Extent.Text -cne '-not $Apply' -or
    $guard[1].Clauses[0].Item2.Statements[-1] -isnot [Management.Automation.Language.ExitStatementAst] -or
    $guard[2].Clauses[0].Item1.Extent.Text -cne $confirmGuard -or
    $guard[2].Clauses[0].Item2.Statements[-1] -isnot [Management.Automation.Language.ExitStatementAst] -or
    $statements[-4] -ne $guard[0] -or $statements[-3] -ne $guard[1] -or $statements[-2] -ne $guard[2] -or
    $statements[-1] -isnot [Management.Automation.Language.TryStatementAst]) {
    throw 'Preview, apply and consent guards must precede the executor entry point.'
}

function Get-FunctionScope($Node) {
    for ($parent = $Node.Parent; $null -ne $parent; $parent = $parent.Parent) {
        if ($parent -is [Management.Automation.Language.FunctionDefinitionAst]) { return $parent.Name }
    }
    return ''
}

$commands = @{
    '' = @('Set-StrictMode', 'Invoke-ServiceExecutor')
    'Invoke-ServiceExecutor' = @('Invoke-InstallExecutor', 'Assert-ApprovedOperation', 'Invoke-AdminHelper', 'Import-Module',
        'Microsoft.PowerShell.LocalAccounts\Get-LocalUser')
    'Invoke-InstallExecutor' = @('Get-Credential', 'New-Service', 'Invoke-AdminHelper', 'Assert-ApprovedOperation')
}
$enrollmentGate = '$Action -in @(''Install'', ''Start'', ''ForgetRevokedRight'')'
foreach ($call in $manage.FindAll({ param($node) $node -is [Management.Automation.Language.CommandAst] }, $true)) {
    $scope = Get-FunctionScope $call
    $name = $call.GetCommandName()
    if ($null -ne $name -and $commands.ContainsKey($scope) -and $name -in $commands[$scope] -and
        $call.InvocationOperator -eq 'Unknown') {
        if ($name -eq 'Invoke-ServiceExecutor' -and
            -not $statements[-1].Body.Extent.Text.Contains($call.Extent.Text)) { throw 'Executor not gated.' }
        if ($name -eq 'New-Service') {
            $confirm = @($call.CommandElements | Where-Object {
                $_ -is [Management.Automation.Language.CommandParameterAst] -and $_.ParameterName -eq 'Confirm'
            })
            if ($confirm.Count -ne 1 -or $confirm[0].Argument.Extent.Text -cne '$false') {
                throw 'Registration must not prompt again inside the approved scope.'
            }
        }
        if ($name -in @('Import-Module', 'Microsoft.PowerShell.LocalAccounts\Get-LocalUser')) {
            $branch = $call.Parent
            while ($null -ne $branch -and $branch -isnot [Management.Automation.Language.IfStatementAst]) {
                $branch = $branch.Parent
            }
            if ($null -eq $branch -or $branch.Clauses[0].Item1.Extent.Text -cne $enrollmentGate) {
                throw 'Teardown must not depend on resolving an enrolled account.'
            }
        }
        continue
    }

    $target = $call.CommandElements[0].Extent.Text
    if ($call.InvocationOperator -eq 'Ampersand' -and (
            ($scope -eq 'Invoke-AdminHelper' -and $target -ceq '$helper' -and $call.CommandElements[1].Extent.Text -ceq '--apply') -or
            ($scope -in @('', 'Invoke-ServiceExecutor', 'Invoke-InstallExecutor') -and
                $target -ceq '"$PSScriptRoot\Render-LocalFileIntelligenceInstall.ps1"'))) { continue }
    throw 'Native or mutating invocation outside its allowed scope.'
}

foreach ($call in $manage.FindAll({ param($node) $node -is [Management.Automation.Language.InvokeMemberExpressionAst] }, $true)) {
    if ($guard[2].Clauses[0].Item1.Extent.Text.Contains($call.Extent.Text) -and
        $call.Extent.Text -ceq '$PSBoundParameters.ContainsKey(''Confirm'')') { continue }
    if ((Get-FunctionScope $call) -eq '' -and
        ($call.Expression.Extent.Text -cne '[Console]::Error' -or $call.Member.Extent.Text -cne 'WriteLine')) {
        throw 'Method invocation outside the executor.'
    }
}

$screen = @($manage.FindAll({
    param($node)
    $node -is [Management.Automation.Language.BinaryExpressionAst] -and
        $node.Operator -eq 'Imatch' -and $node.Left.Extent.Text -ceq '$variable'
}, $true))
if ($screen.Count -ne 1 -or (Get-FunctionScope $screen[0]) -ne 'Invoke-ServiceExecutor' -or
    $screen[0].Right -isnot [Management.Automation.Language.StringConstantExpressionAst]) {
    throw 'Runtime override screen is missing from the executor.'
}
$pattern = $screen[0].Right.Value
foreach ($key in @('COMPlus_DbgEnableMiniDump', 'complus_DbgMiniDumpName', 'DOTNET_ROLL_FORWARD',
    'DOTNET_ROLL_FORWARD_TO_PRERELEASE', 'DOTNET_DbgMiniDumpName', 'DOTNET_ROOT_ARM64', 'DOTNET_STARTUP_HOOKS',
    'DOTNET_DiagnosticPorts', 'DOTNET_DefaultDiagnosticPortSuspend', 'DOTNET_EnableDiagnostics_IPC',
    'DOTNET_EnableEventPipe', 'DOTNET_EventPipeOutputPath', 'DOTNET_CLI_HOME_EXTRA', 'DOTNET_UNKNOWN',
    'CORECLR_ENABLE_PROFILING', 'COR_PROFILER')) {
    if ($key -notmatch $pattern) { throw "Runtime override not rejected: $key" }
}
foreach ($key in @('PATH', 'DOTNET_CLI_HOME', 'dotnet_cli_telemetry_optout', 'DOTNET_NOLOGO')) {
    if ($key -match $pattern) { throw "Unrelated environment variable rejected: $key" }
}
