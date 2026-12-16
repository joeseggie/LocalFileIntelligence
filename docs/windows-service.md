# Windows Service operator runbook

LFI-031 adds the installation tooling for the [installed worker](technical-specification.md#installed-worker-validation).
This is not a packaged installer. **Use these procedures only in an explicitly approved
disposable Windows 11 VM, with synthetic accounts, files, and index data.** Live SCM
installation, the account matrix, full boot, and crash recovery are release gates, not
results established by CI. Do not select real folders or use a shared development host.

Installed IPC clients verify the expected descriptor and compare the pipe server
PID against two running own-process observations of the fixed `LocalFileIntelligence`
SCM entry. This requires read-only `SERVICE_QUERY_STATUS` under the owner; do not
grant new SCM permissions or elevate a client if evidence is unavailable. Validate
this separately from foreground identity checks in the [approved IPC VM matrix](development-guide.md#approved-ipc-identity-vm-checks).

## Prerequisites and staging

- Use native x64 or Arm64 Windows 11, an initialized, unredirected local profile, and
  separate owner and elevated administrator accounts. The owner must be an enabled,
  unlinked standard local SAM user with a password (not just a Hello PIN). No LocalSystem,
  linked Microsoft account, domain/Entra account, privileged local groups, or fallback.
- Verify the VM is standalone and unmanaged, including any local tooling that maintains
  user rights. The executor checks workgroup, Entra, MDM, and local machine security-template
  state and refuses uncertain results or a present local security policy template. No one
  check proves the absence of all policy. Do not use the tools to override group or device
  policy. Resolve any denied service-logon right before attempting installation.
- In a clean, native build shell, publish both framework-dependent apphosts using a stable
  .NET 10 SDK. Do not override the RID. Have a trusted build/reviewer provide a SHA-256
  inventory of every artifact, including dependencies and both scripts.

```powershell
dotnet restore LocalFileIntelligence.sln --locked-mode
dotnet publish src\LocalFileIntelligence.WindowsService --configuration Release --no-restore -o .\artifacts\windows-service-smoke
dotnet publish tools\LocalFileIntelligence.ServiceAdmin --configuration Release --no-restore -o .\artifacts\service-admin-smoke
```

In the VM, verify the machine-wide `Microsoft.NETCore.App` 10.x runtime with
`& "$env:ProgramFiles\dotnet\dotnet.exe" --list-runtimes`. Verify the PE machine of
that `dotnet.exe` and both published apphosts is native (`0x8664` for x64, `0xaa64`
for Arm64); use a trusted PE inspector or `dumpbin /headers`. Do not rely on emulation.
Use a new, administrator-controlled `%ProgramFiles%\LocalFileIntelligence` directory
for the contents of both publish outputs and the two scripts from `tools\windows-service`.
Verify the directory, ancestors, and staged files have no reparse points, the owner
has read/execute only, and only administrators/SYSTEM can modify any component. Verify
the exact staged inventory and SHA-256 values with `Get-FileHash -Algorithm SHA256`
against the independently trusted inventory. **ACL and hash verification are manual
preconditions before launching any staged code.** The helper checks its staging
location, reparse ancestors, and the worker apphost architecture; it does not verify
the staged inventory, signatures, or permissions. Do not run any elevated code from
a checkout, smoke output, or user-writable directory. Use a fresh native Windows
PowerShell 5.1 session (`-NoProfile`), the machine-wide runtime, and no startup-hook,
runtime path, roll-forward, profiler, or diagnostics overrides. The executor refuses
`COMPlus_*`, `CORECLR_*`, `COR_*`, and `DOTNET_*` environment variables except
`DOTNET_CLI_HOME`, `DOTNET_CLI_TELEMETRY_OPTOUT`, and `DOTNET_NOLOGO`. Do not change
machine execution policy.

## 1. Provision storage as the owner

Sign in as the non-elevated owner first. Confirm the location is unsynchronized
(including sync clients not represented in environment variables). Use a dedicated
new empty directory below this account's `LocalAppData` on fixed local NTFS.
Reject reparse components and unsafe existing storage; do not make an elevated
administrator inspect or repair it. The preflight will check ownership, ACLs,
storage files, and real access using the actual service token.

Example for a new synthetic VM fixture, in the owner's session:

```powershell
$ErrorActionPreference = 'Stop'
$ownerSid = [Security.Principal.WindowsIdentity]::GetCurrent().User
$principal = [Security.Principal.WindowsPrincipal] [Security.Principal.WindowsIdentity]::GetCurrent()
if ($principal.IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)) { throw 'Use the non-elevated owner.' }
$base = Get-Item -LiteralPath $env:LOCALAPPDATA -Force
$volume = [IO.DriveInfo]::new($base.Root.FullName)
if ($volume.DriveType -ne 'Fixed' -or $volume.DriveFormat -ne 'NTFS') { throw 'Fixed NTFS required.' }
for ($part = $base; $null -ne $part; $part = $part.Parent) {
    if ($part.Attributes -band [IO.FileAttributes]::ReparsePoint) { throw 'Reparse path refused.' }
}
$data = Join-Path $base.FullName 'Local File Intelligence Data'
New-Item -Path $data -ItemType Directory -ErrorAction Stop | Out-Null   # No -Force: refuse an existing path.
$acl = [Security.AccessControl.DirectorySecurity]::new()
$acl.SetOwner($ownerSid)
$acl.SetAccessRuleProtection($true, $false)
$inherit = [Security.AccessControl.InheritanceFlags]'ContainerInherit, ObjectInherit'
$ownerRights = [Security.AccessControl.FileSystemRights]'Modify, Synchronize'
$acl.AddAccessRule([Security.AccessControl.FileSystemAccessRule]::new($ownerSid, $ownerRights, $inherit, 'None', 'Allow'))
foreach ($sid in @('S-1-5-18', 'S-1-5-32-544')) {
    $identity = [Security.Principal.SecurityIdentifier]::new($sid)
    $acl.AddAccessRule([Security.AccessControl.FileSystemAccessRule]::new($identity, 'FullControl', $inherit, 'None', 'Allow'))
}
Set-Acl -LiteralPath $data -AclObject $acl
```

Check privately that the exact owner SID and only the owner/SYSTEM/Administrators
have inheritable allow entries and there is no deny of owner read/write/synchronize.
Give the exact local username, SID and literal data path directly to the administrator.
Keep paths out of transcripts. On data-preserving reinstall, reuse only the same
owner's existing guarded directory, with all workers stopped; do not rebind roots.

## 2. Render, enroll, and validate

The standalone renderer and the executor's `-WhatIf`, including `-Apply -WhatIf`,
only format explicit input. No credentials, account lookup, ETW, SCM, or writes.
Use synthetic values for a preview; it displays both full arguments and paths.

```powershell
$ps51 = "$env:SystemRoot\System32\WindowsPowerShell\v1.0\powershell.exe"
$stage = Join-Path ([Environment]::GetFolderPath('ProgramFiles')) LocalFileIntelligence
$manage = Join-Path $stage 'Manage-LocalFileIntelligence.ps1'
& $ps51 -NoProfile -ExecutionPolicy Bypass -File $manage -Apply -WhatIf `
    -OwnerSid 'S-1-5-21-111-222-333-1001' -DataDirectory 'C:\Fixture Owner\Local Data' `
    -ExePath 'C:\Program Files\LocalFileIntelligence\LocalFileIntelligence.WindowsService.exe' `
    -AttemptId '12345678-9abc-4def-8012-3456789abcde'
```

Expected persistent and temporary ImagePaths:

```text
"<exe>" --service --data-directory "<dir>" --owner-sid <SID>
"<exe>" --service --data-directory "<dir>" --owner-sid <SID> --validate-installation <attempt-guid>
```

Use the reviewed, staged scripts from a **different elevated administrator** account.
Where VM policy permits, `-ExecutionPolicy Bypass` below applies only to the new
process using those verified files. Do not bypass managed policy. For all actual
operations leave `-ExePath` unset. Set `$name`, `$sid`, and `$data` in the
administrator session to the private values supplied by the owner. Stop any foreground
worker and run one operation at a time; don't operate on the registrations in Services
MMC concurrently. Requests without both `-Apply` and `-Confirm` refuse execution.
A declined operation does not proceed; the already approved registration does not
prompt a second time.

```powershell
& $ps51 -NoProfile -ExecutionPolicy Bypass -File $manage -Action Install -Apply `
    -ConfirmStandalone -OwnerName $name -OwnerSid $sid -DataDirectory $data -StartupSeconds 120 -Confirm
```

`Get-Credential` is pinned to `COMPUTERNAME\name`. Do not edit the username or supply a
password anywhere else. Choose a unique password for the enrolled owner. Only `New-Service`
receives the Windows credential; this does not prove that the password works. If no
applicable allow right exists, rerun with **`-GrantServiceLogon` only if authorized**.
The installer refuses deny rights and records only newly granted direct
`SeServiceLogonRight` entries. Consent to the temporary probe and cleanup together:
there must be no confirmation prompt during the worker's result hold.

The executor refuses an existing persistent or same-attempt registration. It creates
the probe disabled, verifies an own-process image, owner, default admin-only control
rights, `SeChangeNotifyPrivilege` only and SID type `NONE`, then sets demand start
without recovery actions. From a live ETW listener it accepts only a corroborated
event 4 from the SCM process instance for this attempt and time window. After receiving
it, it requests stop immediately, independently verifies `STOPPED`, status and process
exit, checks for ETW loss and confirms the temporary entry is gone. Passing requires
SCM status zero; the worker's cooperative budget is 30 seconds and the result hold is
15 seconds. The helper bounds the result wait and subsequent stop wait independently.
Warnings require explicit acceptance and never remove, enroll, enable or rebind roots.

If setup fails for a verified probe, the helper tries to restore Disabled without
requesting stop. After a start attempt, rollback disables the probe and removes
it only after verifying process exit and closing its trace. If stop already failed,
the helper does not repeat it within the same probe call. The executor checks any
retained registration with exact-attempt cleanup.

The new persistent entry is first started at demand, with the same verified settings
and no recovery. Arrange for the owner to check their own diagnostics promptly (for
example, a separate local interactive session). Use two minutes for empty fixtures;
choose `-StartupSeconds` for migration plus up to ten minutes per eligible root and an
operator margin, with a six-hour maximum. At `INSTALL_WAIT_OWNER_STARTUP_PASS`, have
the owner confirm a fresh `WORKER_STARTUP_PASS` in their private
`worker-diagnostics-0.jsonl` through `worker-diagnostics-3.jsonl`, from the startup
after `not_before_utc`. Match its `worker_id` with that startup's `WORKER_STARTED`;
do not accept a prior pass, a stopped worker, or `RUNNING` in lieu of the JSONL result.
The administrator does not open those files. Press **Y** only on owner confirmation;
otherwise press **N**. If the same process is still running, the helper verifies
crash-only recovery and switches to Automatic.

Recovery resets its count after 86400 seconds without failure. SCM restarts after
10 seconds and after 30 seconds, then repeats the explicit `NONE` action. There is
no recovery command, reboot action, or non-crash recovery flag. A managed error
that reports `STOPPED` is not a reason to retry automatically.

## 3. Manage, diagnose, and uninstall

```powershell
& $ps51 -NoProfile -ExecutionPolicy Bypass -File $manage -Action Stop -Apply `
    -OwnerName $name -OwnerSid $sid -DataDirectory $data -Confirm
& $ps51 -NoProfile -ExecutionPolicy Bypass -File $manage -Action Start -Apply `
    -OwnerName $name -OwnerSid $sid -DataDirectory $data -Confirm
& $ps51 -NoProfile -ExecutionPolicy Bypass -File $manage -Action Uninstall -Apply `
    -OwnerName $name -OwnerSid $sid -DataDirectory $data -Confirm
```

Start reports SCM state, not readiness. Use the same owner/path from installation.
If needed, inspect `sc.exe qc LocalFileIntelligence`, `qprivs`, `qsidtype`, `sdshow`,
`qfailure`, and `qfailureflag`; do not parse their localized text as a gate or publish
output containing config paths or identities. Before uninstall record the verified
data path privately. Uninstall disables the exact registration, stops it, confirms
the process exited independently of SCM, then unregisters it. It does not kill a
process, delete owner data, or revoke account rights. Rotate a password using
data-preserving uninstall/reinstall with fresh validation, not a plaintext `sc.exe`
credential or direct registry edit.

If the owner was renamed or deleted, `Stop`, `Uninstall`, and `CleanupProbe` do not
look up the live account. Use the exact local username in the verified SCM configuration
(`SERVICE_START_NAME` without the machine prefix), the enrolled SID, and the original
data path. For a probe also specify its exact attempt GUID. The helper still requires
the exact registered account text, full ImagePath, own-process type, and safe SCM DACL.
If any of these are uncertain, stop and review the registration rather than editing
it to force a match. This path does not start a worker, change an account, revoke
rights, or remove data.

The helper removes debug, backup, restore, and take-ownership privileges from its
own process token before operating. It uses a synchronize-only process handle or,
on access denied, queries the SCM PID's creation time through local CIM. It does
not enable privileges to get a handle. If SCM is already stopped and the PID was
not captured, the fallback checks for a matching worker executable for the enrolled
SID in Session 0 and fails closed if it cannot verify the snapshot.

| Result | Operator response |
| --- | --- |
| `1069` or pre-dispatch `1067` | No worker pass. Correlate System events `7000`/`7038` with this service and time. `1326` indicates credential rejection: check and re-enroll in a new run. `1385` indicates missing/denied or reverted logon rights: investigate policy. Report codes only, not event text. |
| Verified `HOST_LEASE_BUSY` / `170` | Do not remove the lock file. Confirm the known holder has exited and actually released storage. `-RetryAfterLeaseRelease` enables one explicitly confirmed retry, with a fresh registration and GUID. No retry for an uncorroborated result or a credential failure. |
| Missing/malformed/mismatched ETW, loss, `1223`, or `1460` | No pass. Cancel/fail and clean only the verified attempt. `1460` is a timeout, not proof of process exit. Event 3 `HOST_STOP_TIMEOUT` is worker exit `9` and is not SCM `1460` or proof of a clean drain. |
| Deterministic first-start `5`, `13`, `50` | Disable, then remove the failed registration only after verified exit. Do not undo migrations or other storage changes. |
| Other first-start error, missing fresh pass, or uncertainty | Keep the entry disabled if this can be verified; no retry or auto-start. Resolve the cause and uninstall before reinstalling. If cleanup is unconfirmed, inspect the exact persistent registration. |
| `INSTALL_OWNER_WORKER_EXIT_UNVERIFIED` | SCM is stopped, but a Session 0 worker for this owner remains and its relationship to the registration is unknown. Identify and stop only the exact holder before retrying. Do not force deletion or purge. |
| `1072` on removal | Marked for deletion is not absent. Close remaining handles (for example Services MMC), confirm `1060` before reinstalling. Do not delete registry service keys. |

Treat Ctrl+C during the probe like any abrupt interruption: Windows PowerShell
may skip the cleanup helper. Confirm the original executor and helper have exited,
then use `CleanupProbe` with the reported attempt GUID, the original owner and data
arguments, and the same trusted binaries. The command refuses an unverified
registration, process, or trace and never searches by prefix. If the registration
is absent but a trace remains, the helper will not stop an unverified trace: isolate
the VM for administrator review. After Ctrl+C during first start, inspect the exact
persistent registration. If it remains, use `Uninstall` before retrying. Do not
assume cancellation completed stop, disabled Automatic, or removed the entry.

```powershell
& $ps51 -NoProfile -ExecutionPolicy Bypass -File $manage -Action CleanupProbe -Apply `
    -OwnerName $name -OwnerSid $sid -DataDirectory $data -AttemptId $attempt -Confirm
```

A direct logon grant is retained by default, including on failure. Only a separate
administrator action may revoke it in Windows Local Security Policy. First verify
the protected `HKLM\SOFTWARE\LocalFileIntelligence\Installation` record (SID, right,
UTC and grant-attempt GUID), no remaining dependent service or other use, and that
policy permits removal. Never remove a preexisting, group, or unproven grant. An
interrupted grant without provenance requires review; do not guess. After independently
verifying revocation, discard just that protected record with:

```powershell
& $ps51 -NoProfile -ExecutionPolicy Bypass -File $manage -Action ForgetRevokedRight -Apply `
    -OwnerName $name -OwnerSid $sid -DataDirectory $data -AttemptId $grantAttempt -Confirm
```

## 4. Optional offline purge by the owner

This is **not part of uninstall**. Confirm the persistent and validation entries are
gone and no foreground or other process holds the verified storage. Do not start
another worker or change directory contents during purge. In the non-elevated owner's
session, check the exact recorded directory and each ancestor are non-reparse and
still below the owner's `LocalAppData` on fixed NTFS. Require the exact typed phrase
`PURGE LFI DATA`. Inspect and remove only literal, individually verified non-reparse
regular files with these reserved names:

- `index.db`, `index.db-wal`, `index.db-shm`, `index.db-journal`, `index.db.worker.lock`
- `worker-diagnostics-0.jsonl`, `worker-diagnostics-1.jsonl`, `worker-diagnostics-2.jsonl`,
  `worker-diagnostics-3.jsonl`
- Individually selected `index.db.pre-upgrade-<from>-to-<to>-<guidN>.bak` files, where
  the two versions are integers and `guidN` is exactly 32 hexadecimal characters.

```powershell
if ((Read-Host 'Type PURGE LFI DATA to confirm removal') -cne 'PURGE LFI DATA') { throw 'Purge declined.' }
```

After checking all selected files, use `Remove-Item -LiteralPath $file` separately
for each. Refuse uncertain objects, directories, or links. No wildcard deletion,
recursion, or changes to indexed roots. Leave unrelated files and remove the data
directory only if empty, using `[IO.Directory]::Delete($data, $false)`. This is not
secure erase and does not remove copies or backups elsewhere.

## Approved VM evidence to collect before release

- Exercise real dry run, missing apply or confirmation, and declined operations. Verify
  preview does not prompt and missing switches or preview change no state. A decline
  must not change state within its scope; separately approved changes can remain. Verify
  staged architecture/hashes, spaced ImagePaths, semantic service DACL, and actual
  owner token, Session 0 and minimum privileges at probe, demand and boot start.
- Exercise fast result and fast rejection, ETW PID/time/attempt mismatch and loss,
  Ctrl+C during both probe and first start, deadline, persistent rollback and exact
  stale cleanup. Verify confirmed process exit including a real synchronize-only
  access denial (`INSTALL_PROCESS_CIM_FALLBACK`); record absence of the removed
  privileges in the helper even if inherited from the parent. Verify busy-lease retry
  and right provenance versus a preexisting grant.
- Reject wrong SID/RID, admin/group, Microsoft-linked/Hello-only accounts, missing
  profile, managed or denied policy, wrong/rotated passwords, unsafe ACLs and cross-user
  access. Test teardown with a renamed or deleted owner and verify that an unrelated
  worker does not block the exit check. Test unavailable/replaced/denied roots and
  data-preserving reinstall without rebinding. Record which known sync-root variables
  SCM exposes; absence is not proof.
- Prove Automatic on a full Windows **Restart**, without owner sign-in. Show fresh
  startup and an independently indexed synthetic registration with Desktop/MCP closed.
  Force a process crash: verify at most two restarts before reset, and none on a
  managed failure. Test first-start rollback, drain timeout, restart during a scan,
  Fast Startup shutdown/power-on, and sleep/resume separately. Resume is not a boot;
  power transitions can cut off orderly stop. Verify lease and scan recovery without
  an unsafe sweep on the next actual startup.
- Verify redaction, exact unregistration, retained data and rights on ordinary
  uninstall, then individually verified owner-only purge. Keep only redacted
  evidence from synthetic fixtures; do not export ETL, database files or raw logs.
