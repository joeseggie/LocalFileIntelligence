[CmdletBinding(SupportsShouldProcess = $true)]
param(
    [ValidateSet('Install', 'Start', 'Stop', 'Uninstall', 'CleanupProbe', 'ForgetRevokedRight')]
    [string] $Action = 'Install',
    [switch] $Apply,
    [switch] $ConfirmStandalone,
    [switch] $GrantServiceLogon,
    [switch] $RetryAfterLeaseRelease,
    [string] $OwnerName,
    [string] $OwnerSid,
    [string] $DataDirectory,
    [string] $ExePath,
    [string] $AttemptId,
    [ValidateRange(30, 21600)] [int] $StartupSeconds = 120
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
$script:helperStatus = 0

function Invoke-AdminHelper {
    param([string] $Operation, [int[]] $Allowed = @(0), [string[]] $Extra = @())

    & $helper --apply $Operation $OwnerName $OwnerSid $DataDirectory $id @Extra
    $script:helperStatus = $LASTEXITCODE
    if ($script:helperStatus -notin $Allowed) {
        throw 'INSTALL_ADMIN_HELPER_FAILED'
    }
}

function Assert-ApprovedOperation {
    param([string] $Target, [string] $Operation)
    if (-not $PSCmdlet.ShouldProcess($Target, $Operation)) {
        throw 'INSTALL_OPERATION_DECLINED'
    }
}

function Invoke-InstallExecutor {
    if (-not $ConfirmStandalone) {
        throw 'INSTALL_CONFIRM_UNMANAGED_STANDALONE_REQUIRED'
    }

    Invoke-AdminHelper 'check-absent'
    Invoke-AdminHelper 'check-account' -Allowed @(0, 10)
    $needsRight = $script:helperStatus -eq 10
    if ($needsRight -and -not $GrantServiceLogon) {
        throw 'INSTALL_EXPLICIT_SERVICE_LOGON_GRANT_REQUIRED'
    }

    $credential = Get-Credential -UserName $account -Message 'Enter the selected local owner password for SCM.'
    $failed = $false
    try {
        if ($null -eq $credential -or $credential.UserName -ine $account -or $credential.Password.Length -eq 0) {
            throw 'INSTALL_CREDENTIAL_CANCELLED_OR_INVALID'
        }

        $pinnedCredential = [Management.Automation.PSCredential]::new($account, $credential.Password)
        if ($needsRight) {
            Assert-ApprovedOperation 'selected local owner' 'Grant only SeServiceLogonRight and record provenance'
            Invoke-AdminHelper 'grant-right'
            Invoke-AdminHelper 'check-account'
        }

        $probeResult = 1
        for ($try = 0; $try -lt 2; $try++) {
            if ($try -eq 1) {
                $id = [Guid]::NewGuid().ToString('D')
                $layout = & "$PSScriptRoot\Render-LocalFileIntelligenceInstall.ps1" -OwnerSid $OwnerSid `
                    -DataDirectory $DataDirectory -ExePath $worker -AttemptId $id
                Invoke-AdminHelper 'check-absent'
            }

            [Console]::WriteLine("INSTALL_PROBE_ATTEMPT attempt=$id")
            Assert-ApprovedOperation $layout.ValidationName 'Create, validate, stop and remove the temporary service'
            $created = $false
            $removed = $false
            $probeFailed = $false
            try {
                Invoke-AdminHelper 'check-account'
                $registration = New-Service -Name $layout.ValidationName -BinaryPathName $layout.ValidationImagePath `
                    -Credential $pinnedCredential -StartupType Disabled -Confirm:$false
                if ($null -eq $registration) {
                    throw 'INSTALL_REGISTRATION_UNCONFIRMED'
                }

                $created = $true
                $registration.Dispose()
                Invoke-AdminHelper 'probe' -Allowed @(0, 11, 170)
                $probeResult = $script:helperStatus
                $removed = $true
            }
            catch {
                $probeFailed = $true
                throw
            }
            finally {
                if ($created -and -not $removed) {
                    try {
                        Invoke-AdminHelper 'cleanup-probe'
                    }
                    catch {
                        [Console]::Error.WriteLine("INSTALL_PROBE_CLEANUP_UNCONFIRMED attempt=$id")
                        if (-not $probeFailed) {
                            throw
                        }
                    }
                }
            }

            if ($probeResult -ne 170) {
                break
            }

            if ($try -ne 0 -or -not $RetryAfterLeaseRelease -or
                -not $PSCmdlet.ShouldContinue('The lease was busy. Confirm the known worker has exited and released storage.',
                    'Retry validation once under the same owner?')) {
                throw 'INSTALL_LEASE_BUSY'
            }
        }

        if ($probeResult -eq 11 -and -not $PSCmdlet.ShouldContinue(
                'Review the redacted root findings above. No registrations will be enabled or rebound.',
                'Accept these warnings and proceed?')) {
            throw 'INSTALL_ROOT_WARNINGS_NOT_ACCEPTED'
        }

        Assert-ApprovedOperation $layout.PersistentName 'Create the disabled persistent registration'
        Assert-ApprovedOperation $layout.PersistentName 'Observe demand startup and enable Automatic only on confirmation'
        Invoke-AdminHelper 'check-absent'
        Invoke-AdminHelper 'check-account'
        try {
            $registration = New-Service -Name $layout.PersistentName -BinaryPathName $layout.PersistentImagePath `
                -Credential $pinnedCredential -StartupType Disabled -Confirm:$false
            if ($null -eq $registration) {
                throw 'INSTALL_REGISTRATION_UNCONFIRMED'
            }

            $registration.Dispose()
            Invoke-AdminHelper 'first-start' -Extra @($StartupSeconds.ToString([Globalization.CultureInfo]::InvariantCulture))
        }
        catch {
            [Console]::Error.WriteLine("INSTALL_FIRST_START_INCOMPLETE attempt=$id. If the exact persistent registration remains, follow the runbook to uninstall it before retrying.")
            throw
        }
    }
    catch {
        $failed = $true
        throw
    }
    finally {
        if ($null -ne $credential) {
            $credential.Password.Dispose()
        }

        if ($needsRight) {
            try {
                Invoke-AdminHelper 'report-right'
            }
            catch {
                [Console]::Error.WriteLine('INSTALL_RIGHT_STATE_UNCONFIRMED')
                if (-not $failed) {
                    throw
                }
            }
        }
    }
}

function Invoke-ServiceExecutor {
    $operator = [Security.Principal.WindowsIdentity]::GetCurrent()
    if (-not [Environment]::Is64BitProcess -or $PSVersionTable.PSVersion.Major -ne 5 -or
        $operator.IsSystem -or -not ([Security.Principal.WindowsPrincipal] $operator).IsInRole(
            [Security.Principal.WindowsBuiltInRole]::Administrator)) {
        throw 'INSTALL_NATIVE_ELEVATED_POWERSHELL_REQUIRED'
    }

    $staging = [IO.Path]::Combine([Environment]::GetFolderPath('ProgramFiles'), 'LocalFileIntelligence')
    if ($PSScriptRoot -ine $staging -or $ExePath.Length -ne 0) {
        throw 'INSTALL_TRUSTED_STAGING_REQUIRED'
    }

    foreach ($variable in [Environment]::GetEnvironmentVariables().Keys) {
        if ($variable -match '\A(?:DOTNET_ROOT.*|DOTNET_STARTUP_HOOKS|DOTNET_ADDITIONAL_DEPS|DOTNET_SHARED_STORE|DOTNET_HOST_PATH|DOTNET_Dbg.*|DOTNET_ROLL_FORWARD.*|COMPlus_.*|CORECLR_.*|COR_.*)\z') {
            throw 'INSTALL_RUNTIME_OVERRIDES_UNSUPPORTED'
        }
    }

    $helper = [IO.Path]::Combine($staging, 'LocalFileIntelligence.ServiceAdmin.exe')
    $worker = [IO.Path]::Combine($staging, 'LocalFileIntelligence.WindowsService.exe')
    if ($OwnerName.Length -eq 0 -or $OwnerName -match '[\\/"@*?\[\]\x00-\x1f]') {
        throw 'INSTALL_EXACT_LOCAL_ACCOUNT_REQUIRED'
    }

    if ($Action -in @('CleanupProbe', 'ForgetRevokedRight') -and $AttemptId.Length -eq 0) {
        throw 'INSTALL_EXACT_ATTEMPT_REQUIRED'
    }

    $id = $AttemptId
    if ($id.Length -eq 0) {
        $id = [Guid]::NewGuid().ToString('D')
    }

    $layout = & "$PSScriptRoot\Render-LocalFileIntelligenceInstall.ps1" -OwnerSid $OwnerSid `
        -DataDirectory $DataDirectory -ExePath $worker -AttemptId $id
    if ($operator.User.Value -ceq $OwnerSid) {
        throw 'INSTALL_OWNER_MISMATCH'
    }

    if ($Action -in @('Install', 'Start', 'ForgetRevokedRight')) {
        $module = [IO.Path]::Combine([Environment]::SystemDirectory,
            'WindowsPowerShell\v1.0\Modules\Microsoft.PowerShell.LocalAccounts\Microsoft.PowerShell.LocalAccounts.psd1')
        Import-Module -Name $module
        $local = Microsoft.PowerShell.LocalAccounts\Get-LocalUser -Name $OwnerName
        if ($local.Name -ine $OwnerName -or $local.SID.Value -cne $OwnerSid -or
            ($Action -in @('Install', 'Start') -and ($local.PrincipalSource -ne 'Local' -or -not $local.Enabled))) {
            throw 'INSTALL_OWNER_UNSUPPORTED'
        }

        $account = '{0}\{1}' -f [Environment]::MachineName, $local.Name
        $translated = [Security.Principal.NTAccount]::new($account).Translate([Security.Principal.SecurityIdentifier])
        if ($translated.Value -cne $OwnerSid) {
            throw 'INSTALL_OWNER_MISMATCH'
        }
    }

    switch ($Action) {
        'Install' { Invoke-InstallExecutor }
        'Start' {
            Invoke-AdminHelper 'check-account'
            Assert-ApprovedOperation $layout.PersistentName 'Start the enrolled service'
            Invoke-AdminHelper 'start'
        }
        'Stop' {
            Assert-ApprovedOperation $layout.PersistentName 'Stop the enrolled service'
            Invoke-AdminHelper 'stop'
        }
        'Uninstall' {
            Assert-ApprovedOperation $layout.PersistentName 'Disable, stop and unregister; preserve data'
            Invoke-AdminHelper 'uninstall'
            Invoke-AdminHelper 'report-right'
        }
        'CleanupProbe' {
            Assert-ApprovedOperation $layout.ValidationName 'Verify and clean the exact stale probe and trace session'
            Invoke-AdminHelper 'cleanup-probe'
        }
        'ForgetRevokedRight' {
            Assert-ApprovedOperation 'recorded owner logon right' 'Remove provenance only after a separately verified revocation'
            Invoke-AdminHelper 'forget-revoked-right'
        }
    }
}

if ($WhatIfPreference) {
    if ($Action -eq 'Install') {
        & "$PSScriptRoot\Render-LocalFileIntelligenceInstall.ps1" -OwnerSid $OwnerSid `
            -DataDirectory $DataDirectory -ExePath $ExePath -AttemptId $AttemptId
    }
    else {
        "Preview: $Action (requires explicit -Apply and -Confirm; no host checks performed)."
    }

    return
}

if (-not $Apply) {
    [Console]::Error.WriteLine('INSTALL_APPLY_REQUIRED')
    exit 2
}

if (-not ($PSBoundParameters.ContainsKey('Confirm') -and $PSBoundParameters['Confirm'])) {
    [Console]::Error.WriteLine('INSTALL_CONFIRM_REQUIRED')
    exit 2
}

try {
    Invoke-ServiceExecutor
}
catch {
    $code = $_.Exception.Message
    if ($code -cnotmatch '\AINSTALL_[A-Z_]{1,64}\z') {
        $code = 'INSTALL_OPERATION_INCOMPLETE'
    }

    [Console]::Error.WriteLine("$code`: Review redacted tool status and follow the runbook.")
    exit 1
}
