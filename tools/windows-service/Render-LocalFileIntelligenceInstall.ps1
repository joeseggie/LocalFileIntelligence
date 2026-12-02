param(
    [string] $OwnerSid,
    [string] $DataDirectory,
    [string] $ExePath,
    [string] $AttemptId
)

foreach ($path in @($ExePath, $DataDirectory)) {
    if ($path.Length -gt 259 -or $path -cnotmatch '\A[A-Za-z]:\\[^<>:"/|?*%\p{Cc}]+\z') {
        throw 'INSTALL_LITERAL_PATH_REQUIRED'
    }

    foreach ($segment in $path.Substring(3).Split('\')) {
        if ($segment.Length -eq 0 -or $segment.EndsWith('.') -or $segment.EndsWith(' ')) {
            throw 'INSTALL_LITERAL_PATH_REQUIRED'
        }
    }
}

if ($OwnerSid -cnotmatch '\AS-1-5-21-(0|[1-9][0-9]{0,9})-(0|[1-9][0-9]{0,9})-(0|[1-9][0-9]{0,9})-([1-9][0-9]{3,9})\z') {
    throw 'INSTALL_OWNER_SID_INVALID'
}

foreach ($component in $OwnerSid.Substring(9).Split('-')) {
    if ([uint64] $component -gt [uint32]::MaxValue) {
        throw 'INSTALL_OWNER_SID_INVALID'
    }
}

if ($AttemptId -cnotmatch '\A[0-9a-f]{8}(-[0-9a-f]{4}){3}-[0-9a-f]{12}\z' -or
    $AttemptId -ceq '00000000-0000-0000-0000-000000000000') {
    throw 'INSTALL_ATTEMPT_INVALID'
}

$image = '"{0}" --service --data-directory "{1}" --owner-sid {2}' -f $ExePath, $DataDirectory, $OwnerSid
[pscustomobject] @{
    PersistentName = 'LocalFileIntelligence'
    ValidationName = "LocalFileIntelligence-Validate-$AttemptId"
    PersistentImagePath = $image
    ValidationImagePath = "$image --validate-installation $AttemptId"
    Operations = @(
        'Verify the owner and service-logon policy'
        'Enroll the explicit Windows credential and authorize any missing logon right'
        'Register and validate a temporary least-privileged service'
        'Stop and remove the temporary registration'
        'Register and observe the persistent worker at demand start'
        'Verify crash recovery configuration and enable Automatic'
    )
}
