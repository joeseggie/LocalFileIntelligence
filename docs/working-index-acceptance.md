# Working-index acceptance runbook

**Not yet executable: blocked.** [The milestone (#71)](https://github.com/joeseggie/LocalFileIntelligence/issues/71)
requires an approved, isolated Windows 11 VM run with the installed service and
WinUI. This procedure is not a pass. A green build or foreground/headless test
does not close the tracker or satisfy any installed acceptance criterion.

## Prerequisites

The issue states below are the review snapshot for source commit `9c6afb2`.
Before scheduling the VM, recheck the issues and confirm the workflows, read-only
evidence sources, and credentials on one candidate SHA. A closed issue is not
evidence that its workflow runs in the installed build.

| Criterion | Candidate requirement and status at review |
| --- | --- |
| 1. Least-privileged install | #24 / LFI-034 and #25 / LFI-031 closed; guards and operator tooling exist, live SCM evidence pending. |
| 2. Launch WinUI | #37 / LFI-060 open; Desktop is still a library. |
| 3. Explicit folder selection | #39 / LFI-062 open; verified enrollment exists in-process, not as an installed owner workflow. |
| 4. Recursive indexing | The worker can scan selected roots; #39 and #40 / LFI-063 (open) are needed to enable the fixture and observe indexed entries via IPC. |
| 5. SQLite persistence | Service storage exists; #40 and supported credentials are needed to verify stored metadata through Desktop. |
| 6. Dashboard counts and state | #36 / LFI-054 and #38 / LFI-061 closed; authenticated IPC 1.1 and headless polling exist, rendered UI and deployed credentials do not. |
| 7. Close Desktop independently | #42 / LFI-065 open; exercise real window and tray exit when available. |
| 8. Closed-UI incremental updates | Watch/recheck support and #31 / LFI-045 exist. Requires #42, #40, provisioned credentials and a supported evidence source proving both revisions committed before Desktop relaunch. Without that source, mark this criterion `Blocked`. |
| 9. Restart without false deletion | #24, #25 and #31 closed; live no-sweep evidence and authorized dashboard/explorer observations are pending. |
| 10. No cloud dependency | Worker processing is local by design; #43 / LFI-066 (settings) and the installed offline proof are pending. |

#37 and #55 / LFI-083 are not listed dependencies of #71 but are prerequisites.
Verify supported owner credentials for each IPC endpoint the installed app uses,
whether from #55 or a separately approved owner provisioner. Do not hand-seed
credentials or roots, bypass IPC validation, or substitute a foreground instance.
#41 / LFI-064 is not required: the owner can read redacted local JSONL diagnostics.

Use the [Windows Service runbook](windows-service.md) for staging, separate
administrator/owner roles, storage ACLs and installation. Throughout this run,
the separate elevated administrator performs
[Stop, Start and Uninstall](windows-service.md#3-manage-diagnose-and-uninstall)
using the staged `Manage-LocalFileIntelligence.ps1` with `-Apply -Confirm`, the
original owner and data path, and no concurrent Services MMC operation. The
non-elevated owner observes the service and operates Desktop and the fixture.
`Start` reports SCM state, not readiness. For every start that is allowed to
complete, the owner matches fresh `WORKER_STARTED` and `WORKER_STARTUP_PASS`
records for the new `worker_id` before accepting the instance as ready.
Check the [installed IPC identity prerequisites](development-guide.md#approved-ipc-identity-vm-checks).
Approval must cover installation, private storage provisioning and indexing only
the synthetic fixture; the optional coverage-gap ACL change needs its own approval.
For every VM used, choose a neutral name and a synthetic, unlinked standard
(non-administrator) local SAM owner with a password and no privileged local
groups, as required by the service runbook. Use native Windows 11 x64, stable
.NET 10, and the candidate's Windows App SDK/runtime. Stage verified prerequisites
before detaching every VM's NICs at the hypervisor. Keep them detached through
the installed run. Do not disable or bypass endpoint protection; report a
blocked step instead.

## Synthetic fixture

Recipe dry run at review: **Not run**; endpoint protection blocked execution.
Complete the [recipe dry run](#recipe-dry-run) in an approved scratch environment
before scheduling the installed run.

As the non-elevated owner, set `$fixtureParent` to a verified owner-writable,
unsynchronized fixed NTFS directory. Do not use the profile or drive root itself;
a dedicated, unsynchronized subdirectory of the profile is acceptable. Set `$data`
to the owner-provisioned service data directory used at installation. Use verified
absolute paths without aliases; the lexical overlap guard below does not replace
the service's handle checks. Keep the fixture and service data directory disjoint.
Use a new, private synthetic fixture with no other writers; never apply the
recipe to existing or real data.

Use a dedicated owner PowerShell session. Run each fenced PowerShell block as a
whole, including its outer braces; do not paste individual statements. Blocks
starting with `. {` retain their definitions and variables in that session. If a
block fails, stop and check the fixture before proceeding. Load these helpers:

```powershell
. {
    $ErrorActionPreference = 'Stop'
    Set-StrictMode -Version Latest

    function Get-LocalFixtureDirectory([string]$Path) {
        if ($Path -notmatch '^[A-Za-z]:\\') {
            throw 'Use a drive-qualified filesystem path.'
        }
        $item = Get-Item -LiteralPath $Path -Force -ErrorAction Stop
        if ($item -isnot [IO.DirectoryInfo]) {
            throw 'Expected an existing directory.'
        }
        $volume = [IO.DriveInfo]::new($item.Root.FullName)
        if ($volume.DriveType -ne 'Fixed' -or $volume.DriveFormat -ne 'NTFS') {
            throw 'Fixed NTFS required.'
        }
        for ($part = $item; $null -ne $part; $part = $part.Parent) {
            if ($part.Attributes -band [IO.FileAttributes]::ReparsePoint) {
                throw 'Reparse path refused.'
            }
        }
        $item
    }

    function Test-FixtureOverlap([string]$Left, [string]$Right) {
        $Left = $Left.Replace('/', '\').TrimEnd('\') + '\'
        $Right = $Right.Replace('/', '\').TrimEnd('\') + '\'
        $Left.StartsWith($Right, [StringComparison]::OrdinalIgnoreCase) -or
            $Right.StartsWith($Left, [StringComparison]::OrdinalIgnoreCase)
    }

    function Assert-FixtureFile([string]$Path, [byte[]]$ExpectedBytes) {
        $file = Get-Item -LiteralPath $Path -Force -ErrorAction Stop
        if ($file -isnot [IO.FileInfo] -or
            ($file.Attributes -band [IO.FileAttributes]::ReparsePoint) -or
            $file.Length -ne $ExpectedBytes.Length) {
            throw 'Expected a regular fixture file of the recorded length.'
        }
        if ([Convert]::ToBase64String([IO.File]::ReadAllBytes($file.FullName)) -cne
            [Convert]::ToBase64String($ExpectedBytes)) {
            throw 'Fixture bytes do not match.'
        }
    }

    function New-FixtureFile([string]$Path, [byte[]]$Bytes) {
        if (Test-Path -LiteralPath $Path -ErrorAction Stop) {
            throw 'Fixture target already exists.'
        }
        $file = [IO.File]::Open($Path, [IO.FileMode]::CreateNew, [IO.FileAccess]::Write)
        try {
            $file.Write($Bytes, 0, $Bytes.Length)
        } finally {
            $file.Dispose()
        }
    }
}
```

Create the fixture once:

```powershell
. {
    $ErrorActionPreference = 'Stop'
    Set-StrictMode -Version Latest
    $fixture = $selected = $nested = $deep = $null

    $parent = Get-LocalFixtureDirectory $fixtureParent
    $parentPath = $parent.FullName.TrimEnd('\')
    $profilePath = [Environment]::GetFolderPath('UserProfile').TrimEnd('\')
    if ($null -eq $parent.Parent -or
        [string]::Equals($parentPath, $profilePath, [StringComparison]::OrdinalIgnoreCase)) {
        throw 'Choose a dedicated fixture parent, not the drive or profile root.'
    }
    $serviceData = (Get-LocalFixtureDirectory $data).FullName
    $fixturePath = Join-Path $parent.FullName ('LFI-Fixture-' + [Guid]::NewGuid().ToString('N'))
    if (Test-FixtureOverlap $fixturePath $serviceData) {
        throw 'The fixture and service data directory must not overlap.'
    }
    $fixture = New-Item -ItemType Directory -Path $fixturePath -ErrorAction Stop
    foreach ($path in 'selected', 'selected\nested', 'selected\nested\deep', 'selected\empty', 'unselected') {
        New-Item -ItemType Directory -Path (Join-Path $fixture.FullName $path) -ErrorAction Stop | Out-Null
    }
    foreach ($path in 'selected\keep.txt', 'selected\nested\edit.txt', 'selected\nested\deep\keep-deep.txt',
        'selected\nested\deep\drop.txt', 'unselected\never.txt') {
        New-FixtureFile (Join-Path $fixture.FullName $path) ([byte[]](0x41..0x44))
    }
    $selected = (Get-LocalFixtureDirectory (Join-Path $fixture.FullName 'selected')).FullName
}
```

Each initial file is 4 bytes. `empty` has no children. Only `selected` is eligible:
4 files and 3 descendant directories (the selected root itself is not counted).
`unselected\never.txt` is a negative control and must stay outside the index.

### Resume or switch sessions

Privately record the VM, `$selected`, `$data` and, after enrollment, the `rootId`.
Before editing, deleting or changing ACLs, verify that record matches the intended
VM and installed root. In a new owner shell load only the helper block (do not
recreate the fixture). Set `$recordedSelected` and `$data` from the record, then
resolve the directories again rather than trusting old shell variables:

```powershell
. {
    $ErrorActionPreference = 'Stop'
    Set-StrictMode -Version Latest
    $selected = $nested = $deep = $null

    $root = Get-LocalFixtureDirectory $recordedSelected
    $serviceData = (Get-LocalFixtureDirectory $data).FullName
    if ($root.Name -cne 'selected' -or $null -eq $root.Parent -or
        $root.Parent.Name -cnotmatch '^LFI-Fixture-[a-f0-9]{32}$' -or
        (Test-FixtureOverlap $root.Parent.FullName $serviceData)) {
        throw 'The original synthetic fixture is required.'
    }
    $nestedDirectory = Get-LocalFixtureDirectory (Join-Path $root.FullName 'nested')
    $deepDirectory = Get-LocalFixtureDirectory (Join-Path $nestedDirectory.FullName 'deep')
    $selected = $root.FullName
    $nested = $nestedDirectory.FullName
    $deep = $deepDirectory.FullName
}
```

### Recipe dry run

In an approved synthetic owner session, create a new, uniquely named scratch
parent and an empty `mock-data` child. Use them as `$fixtureParent` and `$data`,
respectively, and record their exact paths.
Verify that the creation block refuses the synthetic owner's profile root with
and without a trailing `\` before using the scratch parent. Do not install the
service, enroll a root, or change ACLs. Run the recipe and session checks. Check
the fixture's exact paths, types and 4-byte starting files, including the sibling
negative control. Use `Get-Item -LiteralPath` for each expected item and the
file assertion above to verify sizes and bytes. Check that the generated tree has
no reparse points before recursively counting the selected subtree:

```powershell
& {
    $ErrorActionPreference = 'Stop'
    Set-StrictMode -Version Latest
    $files = (Get-ChildItem -LiteralPath $selected -Force -Recurse -File | Measure-Object).Count
    $dirs = (Get-ChildItem -LiteralPath $selected -Force -Recurse -Directory | Measure-Object).Count
    '{0}/{1}' -f $files, $dirs
}
```

Expect 4/3 initially, 5/3 after the [attempt 1 writes](#7-8-exit-desktop-and-observe-incremental-commits),
and 4/3 after [removing `drop.txt`](#5-and-9-verify-persistence-and-restart-safety).
Run those guarded filesystem blocks on the scratch fixture only, skipping the
installed steps. Verify 16 bytes for `nested\edit.txt`, 8 for `added.txt`, and
that only `drop.txt` disappeared in the final transition.

To clean up, re-resolve the recorded scratch parent and its two exact children
with `Get-LocalFixtureDirectory`. Verify the `LFI-Fixture-<32 hex>` name, the
expected reparse-free fixture tree, and the empty `mock-data` child. Remove only
the resolved fixture with `Remove-Item -LiteralPath <fixture> -Recurse -ErrorAction Stop`.
Remove the empty mock directory and then the empty scratch parent by their
literal paths without `-Recurse`. Confirm those exact paths are absent with
`Test-Path -LiteralPath`; stop on any mismatch.

## Acceptance checklist

### 1-2. Install and launch

Install with the confirmed operator procedure. The executor's corroborated ETW
event 4 pass covers the temporary probe; do not capture or export ETL. For the
**persistent** service, use the [live SCM checks](windows-service.md#approved-vm-evidence-to-collect-before-release)
at demand start and verify the live instance again after `Start`. Capture demand
start before the executor switches to Automatic. Correlate the verified image and
SCM PID with `StartName` matching the synthetic owner (not LocalSystem, LocalService
or NetworkService), own-process type, SID type `NONE` and `SeChangeNotifyPrivilege`
as the only required privilege. Use read-only SCM observations (e.g.
`Get-CimInstance Win32_Service -Filter "Name='LocalFileIntelligence'"`, `sc.exe qc`,
`qsidtype`, `qprivs`) and approved read-only observation of the running process's
actual token user, groups, privileges and Session 0. Require no Administrators
(`S-1-5-32-544`) or other privileged local group in the token, even as deny-only,
per `ServiceIdentityValidator`. Record the redacted check result, not a token dump.
Do not change rights to obtain evidence.

After the owner confirms the startup records, launch WinUI as the same
non-elevated owner and confirm authenticated access to the installed worker.

### 3-6. Select, index, and verify the baseline

Confirm a fresh authenticated dashboard shows zero registered and enabled roots.
Use LFI-062 to select only `selected`, consent to its exact scope, and explicitly
enable it. Confirm one registered, enabled and counted root with 4 files and
3 descendant directories. Use the IPC-backed LFI-063 explorer to verify file sizes,
entry types, nested paths and the empty directory. Do not read SQLite from Desktop.

#### Settled baseline

Verify first-attachment catch-up before measuring changes. Compare fresh scan
generations before and after enablement, or before and after a controlled start:
on a restart the startup scan and first watch catch-up are distinct generations.
The first arm is silent; `ROOT_WATCH_RESUMED` means rearm. If catch-up is
ambiguous, observe it on a controlled restart before the measured trial. Establish
a clean baseline without overflow, suspension recovery or other reconcile triggers.
In two fresh dashboard polls spaced beyond current successor pacing (30 seconds),
require unchanged generation and inventory, phase `idle`, root `ready`/`healthy`,
latest scan `completed` with `verified` coverage and null `runningState`, and
zero running and expired-running jobs. Queued work can include delayed jobs or
nonclaimable reservations; it need not be zero.

Record `evaluatedAt` and receipt UTC of the first fresh poll showing the terminal
generation. The receipt is an upper bound on completion; a previous fresh poll
without that terminal generation supplies a conservative lower bound at its
`evaluatedAt`. `evaluatedAt` precedes the SQLite read. A supported `lastScanAt`
may corroborate a verified finish. `ROOT_RECONCILE_RESULT` is optional everywhere:
it records outcomes, not triggers, and identical routine results may be suppressed.

With WinUI visible, have the administrator
[Stop and Start the service](windows-service.md#3-manage-diagnose-and-uninstall).
Require an explicit unavailable state or timestamped stale counts, not fabricated
zeros or old counts shown as live. Record UTC, SCM state, and observable
failed-poll classifications.
Credit automatic recovery only when a transient failure recovers in the same UI
process before retry exhaustion without manual refresh. On the reviewed build a
fresh connection during `STOP_PENDING` can report terminal `IdentityUnverified`
because `WindowsPipeIdentity.VerifyServiceEvidence` requires `RUNNING`. Record it
as an [ADR-026](decisions/026-owner-dashboard-status.md) follow-up, not automatic
recovery; use Refresh after verified restart for terminal or exhausted cases.
Use at most three outage trials, including a stop during an active drain if
observable. Do not infer hidden states.

Run the add/remove trial only when WinUI is visible and fresh polls confirm the
same healthy root at 4 files/3 directories. If needed, use Refresh to recover a
paused or terminal dashboard **before** the trial; confirm it is polling again.
[Re-resolve the fixture](#resume-or-switch-sessions) and create the new root-level
`transient.txt`:

```powershell
& {
    $ErrorActionPreference = 'Stop'
    Set-StrictMode -Version Latest
    New-FixtureFile (Join-Path $selected 'transient.txt') ([byte[]](0x41..0x44))
    [DateTimeOffset]::UtcNow.ToString('o')
}
```

Wait for an automatic fresh poll showing 5 files/3 directories, then re-resolve
the fixture and remove the verified 4-byte file:

```powershell
& {
    $ErrorActionPreference = 'Stop'
    Set-StrictMode -Version Latest
    $path = Join-Path $selected 'transient.txt'
    Assert-FixtureFile $path ([byte[]](0x41..0x44))
    Remove-Item -LiteralPath $path -ErrorAction Stop
    [DateTimeOffset]::UtcNow.ToString('o')
}
```

Expect an automatic return to 4 files/3 directories. Record the UTC of each
filesystem action and observed count change. Allow watch and IPC time plus the
polling cadence; do not use manual Refresh to obtain either count change.

After the **last Start** and removal of the temporary file, confirm the owner has
matched the new worker's startup records and inventory is back to 4 files/3
directories. Reapply the [settled baseline](#settled-baseline) checks: require the
last start's catch-up and two fresh, stable polls beyond successor pacing.
Record the latest verified terminal generation, its `evaluatedAt` and receipt
bounds, and the current SCM PID and `worker_id`. If neither the finish time nor
its lower bound is available, repeat the baseline before timing the trial.
Criterion 8 uses only this re-established baseline for identity, generation
and timing comparisons.

### 7-8. Exit Desktop and observe incremental commits

Re-resolve the small fixture using [the session checks](#resume-or-switch-sessions).
Set `$attempt` to the integer `1` for the first trial. This block selects that
attempt's filename and byte sequences. Record the attempt number, name and
lengths with the evidence. In a new shell, set `$attempt` from the record and
rerun only this definition to restore `$trial`, not the writes.

```powershell
. {
    $ErrorActionPreference = 'Stop'
    Set-StrictMode -Version Latest
    $trial = $null
    if ($attempt -isnot [int] -or $attempt -lt 1 -or $attempt -gt 3) {
        throw 'Use an attempt number from 1 to 3.'
    }
    $trials = @(
        @{ Added = 'added.txt';   EditBytes = [byte[]](0x41..0x50); AddedBytes = [byte[]](0x41..0x48) }
        @{ Added = 'added-2.txt'; EditBytes = [byte[]](0x51..0x5C); AddedBytes = [byte[]](0x69..0x6E) }
        @{ Added = 'added-3.txt'; EditBytes = [byte[]](0x61..0x74); AddedBytes = [byte[]](0x71..0x77) }
    )
    $trial = $trials[$attempt - 1]
}
```

Close the WinUI window and exit the tray if needed. Record Desktop process exit
and relaunch UTC using the VM clock, and the same SCM PID and `worker_id` before
exit, during the closed window, and after reopen. While Desktop is absent, verify
the original 4-byte `nested\edit.txt` and absent add target. Overwrite the edit
target **in place** and create the new file at the root, not in an indexed
subdirectory:

```powershell
& {
    $ErrorActionPreference = 'Stop'
    Set-StrictMode -Version Latest
    $editPath = Join-Path $nested 'edit.txt'
    $addedPath = Join-Path $selected $trial.Added
    Assert-FixtureFile $editPath ([byte[]](0x41..0x44))
    if (Test-Path -LiteralPath $addedPath -ErrorAction Stop) {
        throw 'The add target must not exist.'
    }
    [IO.File]::WriteAllBytes($editPath, $trial.EditBytes)
    'Edit UTC: {0:o}' -f [DateTimeOffset]::UtcNow
    New-FixtureFile $addedPath $trial.AddedBytes
    'Add UTC: {0:o}' -f [DateTimeOffset]::UtcNow
}
```

Record write UTCs. Require committed 5 files/3 directories and both new indexed
sizes for the recorded attempt (16 bytes for `nested\edit.txt` and 8 for
`added.txt` on attempt 1) before relaunch. Use one evidence source verified on
the candidate before the trial:

- An approved read-only IPC observer takes timestamped committed dashboard and
  indexed-entry reads in the closed window, using supported installed
  authentication and scope for each operation. It does not launch WinUI.
- LFI-063 shows a verified service commit timestamp for each current indexed
  revision after reopen. Each timestamp must be after the corresponding write
  and before the recorded relaunch UTC. The candidate must demonstrate that
  the value is populated for metadata updates and bound to that revision;
  neither filesystem timestamps nor an unpopulated `lastIndexedAt` qualify.

If neither source is supported, leave criterion 8 `Blocked` rather than
improvising a client or opening SQLite. A path-free aggregate diagnostic or the
first fresh poll after relaunch is not proof of both commits. Confirm the entries
and counts in WinUI after reopen. Do not restart, reindex, change settings, or
send an owner-control mutation during the measured window.

An unchanged generation supports direct path publication. A new generation can
also pass if the updates follow the edits, and timing and observations rule out
startup/first attachment, periodic work, owner actions and overflow/suspension
recovery. Complete the edits and obtain evidence of both pre-relaunch commits
within ten minutes after the re-established baseline finish (use its conservative
lower bound if needed), well before the latest verified finish plus
`RootReconciliationProcessor.Interval`. Record the mechanism and generations;
`PATH_JOB_RESULT` (`hash_recent`/`hash_verified` or `root_recheck_required`) can
corroborate it but has no path and is rate-limited per root, outcome and disposition.
An earlier matching result in the same worker, including the add/remove trial,
can suppress it for five minutes. Two edits sharing the same outcome/disposition
can yield just one notice; restarting the worker resets the limiter. If practical,
leave that margin before edits without overrunning the measured window; never
restart for diagnostics within the trial. A generation advance alone is not
a failure.

#### Retry an inconclusive trial

If both writes completed but the evidence is inconclusive, allow up to two
retries on the same enrolled root. With WinUI open and healthy, first confirm
the previous attempt's 5/3 inventory and both indexed sizes. Re-resolve the
fixture and, with that attempt's `$trial` still selected, verify and reset only
its two files:

```powershell
& {
    $ErrorActionPreference = 'Stop'
    Set-StrictMode -Version Latest
    $editPath = Join-Path $nested 'edit.txt'
    $addedPath = Join-Path $selected $trial.Added
    Assert-FixtureFile $editPath $trial.EditBytes
    Assert-FixtureFile $addedPath $trial.AddedBytes
    [IO.File]::WriteAllBytes($editPath, [byte[]](0x41..0x44))
    Remove-Item -LiteralPath $addedPath -ErrorAction Stop
}
```

Verify the committed return to 4/3, a 4-byte `nested\edit.txt`, and the old
add target absent from the index. Outside the trial, use the administrator's
[Stop and Start procedure](windows-service.md#3-manage-diagnose-and-uninstall)
and repeat the [settled baseline](#settled-baseline) checks with fresh worker,
generation and finish bounds. With a healthy dashboard, select the next attempt
number and repeat the closed-Desktop trial with its distinct bytes and filename.
Do not enroll a second root. Carry the final verified 5/3 inventory, added name
and both updated sizes into criterion 9; a verified post-relaunch inventory
can support criterion 9 even if criterion 8 remains `Inconclusive`.

### 5 and 9. Verify persistence and restart safety

Before and after restart, the owner records only name, byte length, and
`LastWriteTimeUtc` for `index.db` and, when present, `index.db-wal` in the
service data directory (`$data`) used at installation. Use `Get-Item -LiteralPath`
for each exact file. Require `index.db` after readiness. The WAL can be reset or
removed on checkpoint/close; file metadata is corroboration only. The administrator
does not inspect owner storage, and observers do not open or copy the database.

Use a [no-sweep trial](#no-sweep-trial-variants) before proving true deletion.
After the partial-coverage trial, verify the restored DACL and list access as
specified in that variant before the administrator
[Starts the service](windows-service.md#3-manage-diagnose-and-uninstall).
After the bulk trial, return to the original VM and its original installation;
start it if stopped. For any start, match its fresh startup records. In WinUI,
require a [settled baseline](#settled-baseline) with the same enabled `rootId`,
verified coverage, healthy state and 5 files/3 directories. Confirm the recorded
added filename and updated sizes from the closed-Desktop trial.

Exit Desktop and have the administrator
[Stop the service](windows-service.md#3-manage-diagnose-and-uninstall); skip the
redundant Stop only if the service has already been verified stopped after the
healthy baseline. With the worker gone, re-resolve the small fixture and use the
recorded `$trial` for the verified 5/3 inventory. The owner removes only the
original 4-byte `nested\deep\drop.txt`:

```powershell
& {
    $ErrorActionPreference = 'Stop'
    Set-StrictMode -Version Latest
    $dropPath = Join-Path $deep 'drop.txt'
    Assert-FixtureFile $dropPath ([byte[]](0x41..0x44))
    Assert-FixtureFile (Join-Path $nested 'edit.txt') $trial.EditBytes
    Assert-FixtureFile (Join-Path $selected $trial.Added) $trial.AddedBytes
    Remove-Item -LiteralPath $dropPath -ErrorAction Stop
}
```

The administrator [Starts the service](windows-service.md#3-manage-diagnose-and-uninstall)
with Desktop closed and the original data directory. After the owner confirms
the fresh startup records, verify coverage and catch-up. In authorized IPC-backed
WinUI, confirm the same enabled `rootId` and a later generation without
re-enrollment. Expect 4 files/3 directories; only `drop.txt` is gone. Check the
unchanged paths and the two updated sizes for the recorded attempt. A complete
scan alone cannot prove that an incomplete scan did not sweep.

### 10. Run without cloud services

For each VM used, capture detached NIC configuration and local `Get-NetAdapter`
and IPv4/IPv6 `Get-NetRoute` observations at the start and end. Sample
`Get-NetTCPConnection` and `Get-NetUDPEndpoint` filtered to the exact live service
and Desktop owning PIDs. Named Pipe IPC needs no sockets; distinguish an
unavailable sample from no matches, and explain any matches with addresses
redacted. These are point-in-time observations, not a traffic audit. Do not
contact a public probe. Verify that LFI-066 settings have no cloud/network
dependency or default and complete the installed scenario without cloud sign-in,
a model, or an MCP client.

## No-sweep trial variants

Use at least one variant with direct evidence for criterion 9. Verify the
[candidate's timing defaults](technical-specification.md#runtime-root-reconciliation):
`DashboardRefreshController.Interval` (10 s poll), `BackgroundJobProcessor.QuietPeriod`
(5 s), `RootReconciliationProcessor.Interval` (30 min periodic; refresh 30 s),
and `RootScanRunner.RootBudget` (10 min per root). These are pacing/budgets, not SLAs.
Follow the service runbook for startup deadlines and record a bounded watch/poll
window. A timeout does not justify raising product limits.

- **Partial coverage (preferred, with separate ACL approval).** Close Desktop
  and have the administrator [Stop the service](windows-service.md#3-manage-diagnose-and-uninstall).
  In the non-elevated owner session, re-resolve `$selected`, `$nested` and `$deep`.
  Derive `$ownerSid = [Security.Principal.WindowsIdentity]::GetCurrent().User.Value`
  and verify it matches the enrolled SID. Set `$aclBackup` to a new file under a
  verified owner-private directory outside both `$selected` and `$data`; require
  `Test-Path -LiteralPath $aclBackup -ErrorAction Stop` to be false. Record the
  original SDDL privately and save the DACL (`icacls.exe $deep /save $aclBackup`).
  Add only `RD` (list-directory) denial for that SID
  (`icacls.exe $deep /deny ('*{0}:(RD)' -f $ownerSid)`), without inheritance flags
  or `/T`. Check native results. Have the administrator
  [Start the service](windows-service.md#3-manage-diagnose-and-uninstall).
  With the fresh startup records confirmed, require `coverage_gaps`, incomplete
  coverage and degraded health without a drop from the counted 5/3 despite
  unobserved files. Omitted inventory is not evidence of deletion or a no-sweep
  pass. Have the administrator [Stop it](windows-service.md#3-manage-diagnose-and-uninstall)
  before the owner restores the saved DACL with
  `icacls.exe $nested /restore $aclBackup`, where `$nested` is the exact parent.
  Require the original `(Get-Acl -LiteralPath $deep).Sddl` and list access. Leave
  the worker stopped until the healthy-baseline restart in criterion 9. Do not
  change the root binding, descendant ACLs, or storage.
- **Active scan (fallback without ACL approval, or supplemental).** Use a
  separate approved disposable VM with its own registration, service data
  directory and fresh fixture. Do not add a second root to the small-fixture
  store or change its installed `-DataDirectory`. Choose and record a positive
  integer `$N` calibrated for visible progress well within the walk budget.
  After resolving that VM's fixture, and before enrollment, generate the bulk
  subtree as the owner:

  ```powershell
  & {
      $ErrorActionPreference = 'Stop'
      Set-StrictMode -Version Latest
      if ($N -isnot [int] -or $N -lt 1) { throw 'Set a positive integer file count.' }
      $bulk = New-Item -ItemType Directory -Path (Join-Path $selected 'bulk') -ErrorAction Stop
      for ($i = 0; $i -lt $N; $i++) {
          New-FixtureFile (Join-Path $bulk.FullName ('f{0:D5}.txt' -f ($i + 1))) ([byte[]](0x41..0x44))
      }
  }
  ```

  Verify `4 + N` files and 4 descendant directories in the settled baseline.
  Use the administrator's [Stop and Start procedure](windows-service.md#3-manage-diagnose-and-uninstall)
  to trigger scans on the same eligible root. In one trial, exit Desktop on an
  observed running generation. The dashboard omits the scan correlation ID. To
  match a startup `SCAN_COMPLETED`, observe the same generation still running
  via fresh authorized IPC with `evaluatedAt` after Desktop exit. The snapshot
  receipt UTC must be before that worker's `WORKER_STARTUP_PASS` `utc` to
  distinguish startup from runtime reconciliation. Require the completion record
  to have the `worker_id` matched to the live SCM PID, `root_id` matching `rootId`,
  the same `pass_id` as the startup pass, and `utc` after the running snapshot's
  `evaluatedAt` but before relaunch. This bounds the finish; the log alone
  supplies only an upper bound. Equivalent candidate-proven, generation-bound
  commit evidence inside the closed window also qualifies. If the finish cannot
  be matched and bounded, record this trial as `Inconclusive`.

  In another trial have the administrator stop the service while a scan is
  running, before verified completion, then start again without changing source
  files.
  Optional supported reindex only queues work; confirm an actual running scan.

  Capture in-flight observations before readiness; an intentionally interrupted
  start need not produce a startup pass. Confirm the fresh startup records after
  the recovery start. Distinguish committed cancellation from orphan recovery
  (use `WORKER_STARTUP_PASS.recovered_scans` for the latter). Require no loss in
  a fresh counted snapshot before the new scan verifies coverage and exact
  paths/counts after it completes. Post-completion counts alone or a missed
  running window are inconclusive. This covers interruption, not traversal denial.

## Evidence and teardown

For every VM used, record candidate SHA, artifact versions/hashes, Windows build
and architecture, SDK/runtimes, account type, network isolation, timing bounds
and unresolved risks. Use one row per criterion (1-10); label any separate bulk
VM evidence in the criterion 9 row:

| Criterion | Result | UTC | Command or UI action | Expected / observed | Redacted evidence or reason |
| --- | --- | --- | --- | --- | --- |
| 1-10 (one row each) | Pass / Fail / Blocked / Inconclusive / Not run | | | | |

Separate build/CI and fixture dry-run results from installed evidence. Use
placeholders for private command arguments and crop or blur paths, names and
SIDs in screenshots. Keep credentials, raw logs/ETL, ACLs, and database files
inside their VM. On each VM, follow the
[data-preserving uninstall procedure](windows-service.md#3-manage-diagnose-and-uninstall)
and verify process exit and registration removal before discarding it.

Only a maintainer should post the reviewed redacted record or update the tracker.
Use `Refs #71` for preparatory work; leave the checklist open until the approved
run evidences all ten criteria. LFI-094 should reuse this checklist and add the
separate Phase 9 release evidence for packaging, upgrade, backup and security;
this run does not establish those gates or crash/boot/power recovery.
