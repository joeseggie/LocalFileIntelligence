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
if ($guard.Count -ne 2 -or $guard[0].Clauses[0].Item1.Extent.Text -cne '$WhatIfPreference' -or
    $guard[0].Clauses[0].Item2.Statements[-1] -isnot [Management.Automation.Language.ReturnStatementAst] -or
    $guard[1].Clauses[0].Item1.Extent.Text -cne '-not $Apply' -or
    $guard[1].Clauses[0].Item2.Statements[-1] -isnot [Management.Automation.Language.ExitStatementAst] -or
    $statements[-3] -ne $guard[0] -or $statements[-2] -ne $guard[1] -or
    $statements[-1] -isnot [Management.Automation.Language.TryStatementAst]) {
    throw 'Preview and apply guards must precede the executor entry point.'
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
foreach ($call in $manage.FindAll({ param($node) $node -is [Management.Automation.Language.CommandAst] }, $true)) {
    $scope = Get-FunctionScope $call
    $name = $call.GetCommandName()
    if ($null -ne $name -and $commands.ContainsKey($scope) -and $name -in $commands[$scope] -and
        $call.InvocationOperator -eq 'Unknown') {
        if ($name -eq 'Invoke-ServiceExecutor' -and
            -not $statements[-1].Body.Extent.Text.Contains($call.Extent.Text)) { throw 'Executor not gated.' }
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
    if ((Get-FunctionScope $call) -eq '' -and
        ($call.Expression.Extent.Text -cne '[Console]::Error' -or $call.Member.Extent.Text -cne 'WriteLine')) {
        throw 'Method invocation outside the executor.'
    }
}
