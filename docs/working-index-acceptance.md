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
| 8. Closed-UI incremental updates | Watch/recheck support and #31 / LFI-045 exist; #42, #40, and provisioned credentials are needed for observable installed evidence. |
| 9. Restart without false deletion | #24, #25 and #31 closed; live no-sweep evidence and authorized dashboard/explorer observations are pending. |
| 10. No cloud dependency | Worker processing is local by design; #43 / LFI-066 (settings) and the installed offline proof are pending. |

#37 and #55 / LFI-083 are not listed dependencies of #71 but are prerequisites.
Verify supported owner credentials for each IPC endpoint the installed app uses,
whether from #55 or a separately approved owner provisioner. Do not hand-seed
credentials or roots, bypass IPC validation, or substitute a foreground instance.
#41 / LFI-064 is not required: the owner can read redacted local JSONL diagnostics.

Use the [Windows Service runbook](windows-service.md) for staging, separate
administrator/owner roles, storage ACLs, installation, and data-preserving teardown.
Check the [installed IPC identity prerequisites](development-guide.md#approved-ipc-identity-vm-checks).
Approval must cover installation, private storage provisioning and indexing only
the synthetic fixture; the optional coverage-gap ACL change needs its own approval.
Use a neutral VM name, a synthetic non-elevated local SAM owner (e.g. `lfi-owner`),
native Windows 11 x64, stable .NET 10, and the candidate's Windows App SDK/runtime.
Stage verified prerequisites before detaching all VM NICs at the hypervisor.
Keep the NICs detached through the installed run. Do not disable or bypass
endpoint protection; report a blocked step instead.

## Synthetic fixture

As the non-elevated owner, set `$fixtureParent` to a verified owner-writable,
unsynchronized fixed NTFS directory, not the profile or a drive root. The fixture
and service data directory must not overlap in either direction. Set `$fixtureName`
to `'LFI-Fixture-' + [Guid]::NewGuid().ToString('N')`. The recipe refuses an
existing destination; do not reuse a fixture or apply it to any real data.

```powershell
$parent = Get-Item -LiteralPath $fixtureParent -ErrorAction Stop
if ($parent -isnot [IO.DirectoryInfo] -or $parent.FullName -notmatch '^[A-Za-z]:\\' -or
    $parent.FullName -eq $parent.Root.FullName -or $fixtureName -notmatch '^(LFI-Fixture|scratch)-[a-f0-9]{32}$') {
    throw 'Use an existing local fixture parent and a fresh fixture name.'
}
$volume = [IO.DriveInfo]::new($parent.Root.FullName)
if ($volume.DriveType -ne 'Fixed' -or $volume.DriveFormat -ne 'NTFS') {
    throw 'Fixed NTFS required.'
}
for ($part = $parent; $null -ne $part; $part = $part.Parent) {
    if ($part.Attributes -band [IO.FileAttributes]::ReparsePoint) {
        throw 'Reparse path refused.'
    }
}
$fixture = New-Item -ItemType Directory -Path (Join-Path $parent.FullName $fixtureName) -ErrorAction Stop
foreach ($path in 'selected', 'selected\nested', 'selected\nested\deep', 'selected\empty', 'unselected') {
    New-Item -ItemType Directory -Path (Join-Path $fixture.FullName $path) -ErrorAction Stop | Out-Null
}
$selected = (Get-Item -LiteralPath (Join-Path $fixture.FullName 'selected') -ErrorAction Stop).FullName
if ($PSVersionTable.PSVersion.Major -ge 7 -and -not [IO.Path]::IsPathFullyQualified($selected)) {
    throw 'A fully qualified selected path is required.'
}
foreach ($path in 'selected\keep.txt', 'selected\nested\edit.txt', 'selected\nested\deep\keep-deep.txt',
    'selected\nested\deep\drop.txt', 'unselected\never.txt') {
    [IO.File]::WriteAllBytes((Join-Path $fixture.FullName $path), [byte[]](0x41..0x44))
}
```

Each initial file is 4 bytes. `empty` has no children. Only `selected` is eligible:
4 files and 3 descendant directories (the selected root itself is not counted).
`unselected\never.txt` is a negative control and must stay outside the index.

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
actual token user, privileges and Session 0. Do not change rights to obtain evidence.

The owner matches a fresh `WORKER_STARTED` and `WORKER_STARTUP_PASS` by `worker_id`.
SCM `RUNNING` alone is not readiness. Launch WinUI as the same non-elevated owner
and confirm authenticated access to the installed worker.

### 3-6. Select, index, and verify the baseline

Confirm a fresh authenticated dashboard shows zero registered and enabled roots.
Use LFI-062 to select only `selected`, consent to its exact scope, and explicitly
enable it. Confirm one registered, enabled, and counted root with 4 files and
3 descendant directories. Use the IPC-backed LFI-063 explorer to verify file sizes,
entry types, nested paths and the empty directory. Do not read SQLite from Desktop.

Before measuring changes, verify first-attachment catch-up. Compare fresh scan
generations before and after enablement, or before and after a controlled start:
on a restart the startup scan and first watch catch-up are distinct generations.
The first arm is silent; `ROOT_WATCH_RESUMED` means rearm. If catch-up is
ambiguous, observe it on a controlled restart before the measured trial. Establish
a clean baseline without overflow, suspension recovery or other reconcile triggers.
In two fresh dashboard polls spaced beyond current successor pacing, require
unchanged generation and inventory, phase `idle`, root `ready`/`healthy`,
latest scan `completed` with `verified` coverage and null `runningState`, and
zero running and expired-running jobs. Queued work can include delayed jobs or
nonclaimable reservations; it need not be zero.

Record `evaluatedAt` and receipt UTC of the first fresh poll showing the terminal
generation. The receipt is an upper bound on completion; a previous fresh poll
without that terminal generation supplies a conservative lower bound at its
`evaluatedAt`. `evaluatedAt` precedes the SQLite read. A supported `lastScanAt`
may corroborate a verified finish. `ROOT_RECONCILE_RESULT` is optional everywhere:
it records outcomes, not triggers, and identical routine results may be suppressed.

With WinUI visible, separately stop and start the service. Require an explicit
unavailable state or timestamped stale counts, not fabricated zeros or old counts
shown as live. Record UTC, SCM state, and observable failed-poll classifications.
Credit automatic recovery only when a transient failure recovers in the same UI
process before retry exhaustion without manual refresh. On the reviewed build a
fresh connection during `STOP_PENDING` can report terminal `IdentityUnverified`
because `WindowsPipeIdentity.VerifyServiceEvidence` requires `RUNNING`. Record it
as an [ADR-026](decisions/026-owner-dashboard-status.md) follow-up, not automatic
recovery; use Refresh after verified restart for terminal or exhausted cases.
Use at most three outage trials, including a stop during an active drain if
observable. Do not infer hidden states. Separately add/remove a distinct root-level
test file with the UI open and observe automatic count changes, allowing watch and
IPC time plus the polling cadence. Finish or revert these changes before criterion 8.

### 7-8. Exit Desktop and observe incremental commits

Close the WinUI window and exit the tray if needed. Record the Desktop process
exit and relaunch times and the same SCM PID and `worker_id` before exit, during
the closed window, and after reopen. While Desktop is absent, confirm `added.txt`
does not exist, overwrite `nested\edit.txt` **in place** and create `added.txt`
at the root (this avoids a new entry in an indexed subdirectory):

```powershell
[IO.File]::WriteAllBytes((Join-Path $selected 'nested\edit.txt'), [byte[]](0x41..0x50))
[IO.File]::WriteAllBytes((Join-Path $selected 'added.txt'), [byte[]](0x41..0x48))
```

Record the write UTCs. Require committed 5 files/3 directories and indexed sizes
of 16 bytes for `nested\edit.txt` and 8 for `added.txt`, before relaunch. Use a
candidate-supported, authenticated read-only IPC observer or equivalent timestamped
commit evidence, without launching WinUI or opening SQLite. A path-free aggregate
diagnostic or the first fresh poll after relaunch is not proof of both commits.
Confirm the same entries and counts in WinUI after reopen. Do not restart, reindex,
change settings, or send an owner-control mutation during this trial.

An unchanged generation supports direct path publication. A new generation can
also pass if the updates follow the edits, and timing and observations rule out
startup/first attachment, periodic work, owner actions and overflow/suspension
recovery. Target ten minutes from the baseline finish or its conservative lower
bound, well before periodic reconciliation. Record the mechanism and generations;
`PATH_JOB_RESULT` (`hash_recent`/`hash_verified` or `root_recheck_required`) can
corroborate it but has no path and is rate-limited per root, outcome and disposition.
If possible, wait beyond that five-minute rate limit after an earlier
`root_recheck_required`, without nearing the periodic run. If attribution or the
pre-relaunch commits remain unproven, record `Inconclusive`; retry at most twice
with fresh settled fixtures. A generation advance by itself is not a failure.

### 5 and 9. Verify persistence and restart safety

Before and after restart, the owner records only name, byte length, and
`LastWriteTimeUtc` for `index.db` and, when present, `index.db-wal` in the fixture
data directory (`Get-Item -LiteralPath` for each exact file). Require `index.db`
after readiness. The WAL can be reset or removed on checkpoint/close; file metadata
is corroboration only. The administrator does not inspect owner storage, and
observers do not open or copy the service-owned database.

Use a [no-sweep trial](#no-sweep-trial-variants) before proving true deletion.
If the trial used the separate bulk fixture, return to the original small fixture
and data directory and confirm its 5/3 baseline. With Desktop and the service
stopped and the original ACL restored if changed, the owner removes only
`nested\deep\drop.txt`:

```powershell
Remove-Item -LiteralPath (Join-Path $selected 'nested\deep\drop.txt') -ErrorAction Stop
```

Start the service with Desktop closed and reuse its data directory. After verified
coverage and catch-up, confirm via authorized IPC-backed WinUI that the same enabled
`rootId` and a later generation persist without re-enrollment. Expect 4 files/3
directories; only `drop.txt` is gone. Check the unchanged paths and updated sizes
of `nested\edit.txt` and `added.txt`. A complete scan alone cannot prove that
an incomplete scan did not sweep.

### 10. Run without cloud services

Capture detached NIC configuration and local `Get-NetAdapter` and IPv4/IPv6
`Get-NetRoute` observations at the start and end. Sample `Get-NetTCPConnection`
and `Get-NetUDPEndpoint` filtered to the exact live service and Desktop owning
PIDs. Named Pipe IPC needs no sockets; distinguish an unavailable sample from no
matches, and explain any matches with addresses redacted. These are point-in-time
observations, not a traffic audit. Do not contact a public probe. Verify that LFI-066
settings have no cloud/network dependency or default and complete the installed
scenario without cloud sign-in, a model, or an MCP client.

## No-sweep trial variants

Use at least one variant with direct evidence for criterion 9. Verify the
[candidate's timing defaults](technical-specification.md#runtime-root-reconciliation):
`DashboardRefreshController.Interval` (10 s poll), `BackgroundJobProcessor.QuietPeriod`
(5 s), `RootReconciliationProcessor.Interval` (30 min periodic; refresh 30 s),
and `RootScanRunner.RootBudget` (10 min per root). These are pacing/budgets, not SLAs.
Follow the service runbook for startup deadlines and record a bounded watch/poll
window. A timeout does not justify raising product limits.

- **Partial coverage (preferred, with separate ACL approval).** With service and
  Desktop stopped, the owner verifies the exact synthetic `nested\deep` directory.
  Record its SDDL privately and save its DACL (`icacls.exe $deep /save $aclBackup`,
  new owner-private file outside the selected root). Add only `RD` (list-directory)
  denial for the verified owner SID (`icacls.exe $deep /deny ('*{0}:(RD)' -f $ownerSid)`),
  without inheritance flags or `/T`. Check native results. After `Start`, require
  `coverage_gaps`, incomplete coverage and degraded health, without a drop from the
  counted 5/3 despite unobserved files. Omitted inventory is not evidence of deletion
  or a no-sweep pass. Stop and restore the saved DACL with
  `icacls.exe $nested /restore $aclBackup`, where `$nested` is the exact parent.
  Require the original `(Get-Acl -LiteralPath $deep).Sddl` and list access before
  restarting. Do not change the root binding, descendant ACLs, or storage.
- **Active scan (fallback without ACL approval, or supplemental).** In a separate
  fresh run add `selected\bulk\` with `N` deterministic files; before edits expect
  `4 + N` files and 4 directories. Calibrate `N` for visible progress well within
  the walk budget. After a verified baseline, use normal SCM `Start` with the same
  eligible root to trigger a startup scan. In one trial exit Desktop on a running
  generation and prove it completed while Desktop was absent. In another trial
  stop the service before verified completion and start again without changing files.
  Optional supported reindex only queues work; confirm an actual running scan.
  Distinguish committed cancellation from orphan recovery, corroborated by the
  fresh worker's `WORKER_STARTUP_PASS.recovered_scans`. Require no loss in a fresh
  counted snapshot before the new scan verifies coverage and exact expected paths
  and counts after it completes. Post-completion counts alone or a missed running
  window are inconclusive. This covers interruption, not traversal denial.

## Evidence and teardown

Record candidate SHA, artifact versions/hashes, Windows build and architecture,
SDK/runtimes, account type, network isolation, timing bounds and unresolved risks.
Use one row per criterion (1-10):

| Criterion | Result | UTC | Command or UI action | Expected / observed | Redacted evidence or reason |
| --- | --- | --- | --- | --- | --- |
| 1-10 (one row each) | Pass / Fail / Blocked / Inconclusive / Not run | | | | |

Separate build/CI and fixture dry-run results from installed evidence. Use
placeholders for private command arguments and crop or blur paths, names and
SIDs in screenshots. Keep credentials, raw logs/ETL, ACLs, and database files
inside the VM. Follow the [data-preserving uninstall procedure](windows-service.md#3-manage-diagnose-and-uninstall)
and verify process exit and registration removal before discarding the VM.

Only a maintainer should post the reviewed redacted record or update the tracker.
Use `Refs #71` for preparatory work; leave the checklist open until the approved
run evidences all ten criteria. LFI-094 should reuse this checklist and add the
separate Phase 9 release evidence for packaging, upgrade, backup and security;
this run does not establish those gates or crash/boot/power recovery.
