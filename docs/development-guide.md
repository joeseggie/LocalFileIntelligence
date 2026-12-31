# Development guide

## Toolchain

Use Windows 11 and a stable .NET 10 SDK. global.json permits .NET 10 stable feature/
patch versions, not previews or .NET 11. Foreground development requires no admin rights, service
installation, WinUI workload, model, database server, or MCP client.

```powershell
dotnet restore LocalFileIntelligence.sln --locked-mode
dotnet build LocalFileIntelligence.sln --configuration Release --no-restore
dotnet test LocalFileIntelligence.sln --configuration Release --no-build
dotnet format LocalFileIntelligence.sln --verify-no-changes --no-restore
dotnet run --project src\LocalFileIntelligence.WindowsService -- --help
```

The integration-test assembly sets its process's default owner to the current user SID
before any test runs, matching the standard service account in ADR-016. Without it, an
elevated shell or CI runner creates Administrators-owned storage files that installed mode
rejects. Production code never changes its token.

Desktop is a library with headless dashboard and tray policies until the LFI-060
WinUI shell is available. McpServer exits with a clear error until Phase 8.
Follow `docs/backlog.json` for scope and dependencies.

## Pending interactive tray checks

The headless LFI-065 tests cover duplicate-launch policy, shutdown, and authenticated
status refresh against a synthetic foreground worker. After the LFI-060 shell
is wired, exercise the native icon in an isolated standard-user Windows 11 x64
session:

- Open from Win+B, the keyboard and mouse; check the status name with Narrator,
  tray overflow, themes, high contrast, and per-monitor DPI.
- Close or minimize and restore the same window. Burst-launch before readiness
  and while hidden; check single-icon recovery after Explorer restart, activation
  during Exit, redirect failure feedback, and refusal of elevated launches. Verify
  that redirected arguments (including `--exit`) cannot do anything other than Open.
- Verify that Exit removes the icon and process, a relaunch restores a fresh
  status read, and session shutdown does not hide to the tray. Test Explorer
  restart and sign-out only in the isolated session.

Close hides when the icon is available; **Exit** ends Desktop without stopping the
worker. Installed owner credentials remain gated by LFI-083. Report native checks
and installed-worker evidence separately from the headless test results; do not
install a service or enable real-folder indexing for this issue.

## Foreground worker

Use the [README smoke command](../README.md#build-and-run) with a new, empty, owner-restricted
directory under LocalAppData. Supply an absolute local path and launch from a directory
that does not contain it (for example, the repository root, not the user profile).
Storage must not be synchronized. Configuration validation does not enroll folders.
The NTFS integration tests exercise authenticated control IPC and seed only
synthetic registrations. There is no enrollment CLI.

The worker migrates, recovers, scans at most one eligible root at a time, and then
watches eligible persisted roots and dispatches one durable file recheck or root scan at a time.
Roots containing or contained by the data directory
are skipped. The pass reports overlaps and future-dated interrupted runs; the worker
rechecks recovery holds every 30 seconds and can resume after clock correction without
a restart. Roots marked offline or access denied
are not watched until their persisted state is eligible. The dispatcher can update
verified file metadata and SHA-256 without running another scan. Coverage gaps
and inconclusive outcomes queue a root marker, as do verified first attachment
and reconnect. The dispatcher also schedules a scan per eligible root from the
last finished scan, even without a watch (default 30 minutes, configurable 30-120).
Startup and path claims
recover expired leases; a runtime root scan owns its generation, not a job lease.

Windows tests use synthetic NTFS roots and exercise actual notifications, filtered
lookup, disable/removal, move/delete, and retry across a foreground restart with
a real conflicting file handle. Repository and processor tests use synthetic
fixtures and an injected clock for contention, attempt exhaustion, cancellation,
and denial pacing under queue pressure. `WorkerHostTests.Reconciliation` cases
compare missed changes and downtime with a fresh synthetic scan and check that
failed, partial, or cancelled attempts preserve unseen rows and FTS. See
[runtime reconciliation](technical-specification.md#runtime-root-reconciliation)
for remaining limitations. Run the opt-in 100,000-file status, reconciliation and
owner revocation measurements with `LFI_RUN_PERFORMANCE=1` in the test process:

```powershell
$env:LFI_RUN_PERFORMANCE = '1'
try {
    dotnet test tests\LocalFileIntelligence.IntegrationTests --configuration Release --no-build --filter 'FullyQualifiedName~MeasureIndexStatusOnSyntheticStore|FullyQualifiedName~MeasureNoChangePeriodicReconciliation|FullyQualifiedName~MeasureRootRevocationOnSyntheticStore' --logger 'console;verbosity=detailed'
} finally {
    Remove-Item Env:\LFI_RUN_PERFORMANCE
}
```

The revocation measurement times the writer through commit for disable and remove,
then verifies activity on another synthetic root. Run the measurements on fixed NTFS.
Do not use personal folders, a physical device disconnect, or a live SCM registration
for routine tests.

Ctrl+C is a cooperative stop (`0`); window close and OS shutdown can cut off managed
cleanup. The worker process-kill test exercises recovery from abrupt exit, not Windows
shutdown or SCM preshutdown behavior. Timeout is `9`; see all
[foreground failure codes](technical-specification.md#worker-host-commands).
For a foreground diagnostics smoke check, read the `worker-diagnostics-*.jsonl` slots
in the disposable data directory while the empty worker idles, stop it cooperatively,
then restart in the same fixture. Match the `WORKER_STARTUP_PASS` correlation against
stdout and look for `WORKER_STOPPING`. See [read sharing and fallback](technical-specification.md#worker-diagnostics).

## Synthetic content search baseline

After a Release build, run the opt-in search baseline on fixed NTFS:

```powershell
$env:LFI_RUN_PERFORMANCE = '1'
try {
    dotnet test tests\LocalFileIntelligence.IntegrationTests --configuration Release --no-build --filter 'FullyQualifiedName~MeasureContentSearchOnSyntheticStore' --logger 'console;verbosity=detailed'
} finally {
    Remove-Item Env:\LFI_RUN_PERFORMANCE
}
```

The migrated disposable store contains 60,000 content-granted, 20,000
metadata-only and 20,000 ungranted rows. Only the sampled page candidates
are backed by generated files; native root/leaf probes are real. The baseline
runs two warm-ups and 20 sequential samples per scenario. Corpus means the
scoped token-length pass, df measures the MATCH document-frequency pass, rank
measures MATCH scoring and ordering, and excerpt measures the bounded SQLite
excerpt-position calls. FTS sums those four phases per request.
Total also includes snapshot setup, text/witness work, live NTFS verification,
release recheck and IPC encoding, but not a pipe round trip. Byte counts are the
encoded IPC body before framing. Ordinary foreground integration tests exercise
authenticated pipes, revocation after preparation and encoding, and cancellation.
Neither test proves installed-service identity or production extraction.

Measured on fixed NTFS, Windows 11 Enterprise Insider build 28120, Ryzen 9 PRO
7940HS (8 cores / 16 threads, 55.7 GiB visible RAM), .NET SDK 10.0.405 and
bundled SQLite 3.53.4. The common term matched 59,996 of 60,000 eligible
documents and all 40,000 documents outside content consent. The selective term
matched two eligible documents. The maximum-size case used two 2,097,152
UTF-16-unit (4 MiB UTF-8) documents, each with 1,048,576 term occurrences; the
text-work cap returned one and deferred the other.

| Review rerun workload | Corpus ms p50/p95 | df ms p50/p95 | Rank ms p50/p95 | Excerpt ms p50/p95 | NTFS ms p50/p95 | FTS ms p50/p95 | Total ms p50/p95 | Max IPC bytes |
| --- | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: |
| Common, offset 0 | 55.7 / 62.5 | 57.7 / 59.7 | 99.1 / 109.4 | 2.0 / 2.2 | 11.8 / 12.8 | 217.8 / 233.9 | 244.1 / 264.4 | 8,203 |
| Selective, offset 0 | 56.3 / 62.7 | 0.3 / 0.3 | 0.4 / 0.6 | 0.2 / 0.2 | 1.5 / 1.9 | 57.1 / 63.6 | 66.8 / 74.1 | 483 |
| Common, offset 9,975 | 54.6 / 57.7 | 57.8 / 60.7 | 98.5 / 102.8 | 2.0 / 2.1 | 10.6 / 11.6 | 213.3 / 220.8 | 238.6 / 247.7 | 8,266 |
| Maximum-size, offset 0 | 54.6 / 60.6 | 2.5 / 2.8 | 9.3 / 9.7 | 4.4 / 5.3 | 0.9 / 1.1 | 71.1 / 76.7 | 103.4 / 109.7 | 1,347 |

Both runs completed all 80 warm requests without `INDEX_BUSY`. The original
common first and deep pages measured 470.6 and 536.5 ms FTS p95, respectively
(535.8 and 597.6 ms total p95). The deep page missed the 500 ms FTS target.
The faster review rerun is not proof of an optimization or a repeatable Phase 7
result; the benchmark does not assert timings. In the rerun, scoring was the
largest common-term cost and the corpus pass still dominated the selective case.
The stock `snippet()` prototype had to be stopped during the dense maximum-size
trial; the excerpt-position pass avoids its quadratic rescans.

## Installed worker validation

LFI-034 supplies the worker side of the
[SCM validation contract](technical-specification.md#installed-worker-validation).
Use the [LFI-031 operator runbook](windows-service.md) for secure service enrollment.
The non-elevated owner provisions an unsynchronized fixed-NTFS LocalAppData
directory with private ACLs. A separate administrator configures the service
without opening the owner's storage or enabling privileges to bypass access.

Stop the persistent worker before validation. Use a separate demand-start,
own-process SCM entry with the same binary, configured owner, storage, and
privileges, no per-service SID, and no restart actions. Subscribe to local ETW
before starting it. Match `InstallationResult` (event ID 4) against the attempt,
time window, and ETW header PID from `QueryServiceStatusEx`. A faulted preflight
can also emit `HostFailure` (event ID 3), keyed by worker ID; it is supplementary,
not the attempt result. Display root findings before accepting a completed
pass-with-warnings. Do not remove or rebind registrations. Wait for
installer-requested STOPPED with status zero
before accepting any pass; enforce a hard wait independently of the worker's
cooperative budget. `HOST_LEASE_BUSY` means release the existing lease and
retry. Clean up the temporary entry, then restart or roll back the persistent
service as appropriate. Do not temporarily change the persistent `ImagePath`
or install LocalSystem as a fallback.

The account matrix in [ADR-016](decisions/016-service-owner-validation.md) requires
owner approval. See the [complete VM matrix](windows-service.md#approved-vm-evidence-to-collect-before-release).
Only in an explicitly approved disposable Windows 11 VM, with synthetic accounts
and fixtures, verify:

- The primary token, LUID/session data, local LSA/SAM queries and LocalAppData
  resolution from a real standard-user service at demand and automatic boot
  start, with the same minimum privileges in both entries.
- Wrong SID, built-in/administrator, linked or Hello-only, and missing/denied
  service-logon failures; correct ACL provisioning and cross-user denial;
  unsafe/write-denied storage and a list-denied root without rebinding or indexing.
- Fast pass and fast rejection ETW/PID matching, cancellation, timeout, SCM
  status and stop ordering, and absence of restart loops on configuration
  failure. Verify held-lease retry, interrupted-service recovery, and reinstall
  with unavailable roots and preserved data.
- For an installed worker drain timeout, check ETW event 3 for
  `HOST_STOP_TIMEOUT`. The drain timeout is not reported through SCM; do not
  expect status `1460` or treat `STOPPED` as proof that storage drained.
- Which known sync-root variables are available under SCM. The owner must
  select a nonsynchronized location; absence of those variables is not proof.

These are release gates, not ordinary CI checks. The integration suite uses
synthetic permissions and a simulated service context; it does not install SCM
entries or establish live account support.

## Approved IPC identity VM checks

The [ADR-023 gate](decisions/023-versioned-ipc-contract.md#validation-and-release-gates)
requires explicitly approved disposable Windows 11 VMs, synthetic accounts and no
real roots. `NamedPipeIdentityVmTests` is skipped in ordinary runs. It creates no
accounts, tasks, service entries or filesystem ACLs. Use a trusted, read-only staged
test build for any elevated runner; do not run checkout code as SYSTEM. Do not seed
credentials outside the disposable test store.

Set `LFI_IPC_VM_FIXTURE_DIR` in each runner to its own dedicated, existing local
fixed-NTFS fixture directory with no reparse components. The `host` directory must
be empty. Set `LFI_IPC_VM_ROLE` to exactly one role per invocation and use the staged
integration test assembly:

```powershell
dotnet vstest $stagedIntegrationTests '--TestCaseFilter:FullyQualifiedName~NamedPipeIdentityVmTests'
```

Start `host` as the synthetic non-elevated standard owner. It verifies both local
endpoints using its trusted process handle, checks both wrong-endpoint capabilities,
and checks that a control operation on query never reaches the control handler.
It writes `ready.txt` with four lines: owner SID, live pair instance GUID, inert
query instance GUID, and host session ID. These are synthetic routing facts, not
credentials. Run the probes within the host's eight-minute budget. Copy the SID to
`LFI_IPC_VM_OWNER_SID` and the live instance to `LFI_IPC_VM_INSTANCE`, except as noted.

| Role | Runner and required evidence |
| --- | --- |
| `unrelated` | A different non-admin local user. Expect native access denied at the live pipe, not timeout. |
| `remote` | On an approved second isolated VM, set `LFI_IPC_VM_SERVER` to the host VM and `LFI_IPC_VM_REMOTE_CONTROL` to the approved inert pipe name (see below). In the same invocation the runner must connect to the control before checking for native access denied on both live endpoints. No IPC handshake is sent. |
| `other-session` | The same owner in another Windows session. Set `LFI_IPC_VM_HOST_SESSION` from line 4. Expect a successful synthetic handshake. |
| `different-process` | A separate runner as the same owner. Set `LFI_IPC_VM_INSTANCE` from line 3 instead. Its trusted process handle does not identify the inert listener. Expect verification failure, zero capability reads, and no frame on the listener. |
| `system` | An already approved SYSTEM runner, last. Expect connection under the DACL but a terminal `ACCESS_DENIED`. The host must observe peer rejection with no additional authorization reads and no bytes on the inert listener. |
| `different-owner` | A separate non-owner synthetic account. Creates only its own inert local endpoint and needs no live pair or instance input. Expect descriptor verification failure, zero capability reads, and no frame. |

For the remote probe, the separately approved inert control must be on the same host
with the same protected owner/SYSTEM descriptor, but allow remote connections. Use
the name `LocalFileIntelligence.ipc-vm-control.<guid>` with 32 hex digits and no
pipe path prefix. Confirm the control's descriptor on the host. Record that the
same authenticated synthetic owner identity was used for both the control and live
attempts. A missing or unreachable control leaves remote rejection unproven; do not
change machine policies to make the probe pass.

On the same VM as the non-elevated owner, also run the focused live SQLite release
cases in `IpcReleaseRechecksLiveSqliteStateWithoutBlockingAnotherClient`. They pause
the reply, change synthetic grants or rotate a credential, and verify no withheld
payload is delivered while an independent client can complete.

With **separate installation approval** only, follow the
[Windows Service runbook](windows-service.md) and run `installed` under the verified
least-privilege owner from interactive and non-interactive sessions. Set the expected
owner SID and fixture directory; the role uses the fixed SCM entry and sends no
credential. `CapabilityUnavailable` after connection proves the native verifier
completed; unavailable SCM evidence is a failed gate, not a reason to elevate or
change permissions.

Record each role's result and the remote control observation separately; a skipped
or inconclusive role does not pass. Do not publish fixture IDs, credentials or raw
logs. Clear the role variables and discard the synthetic VM fixtures afterward.

## Dependencies and network

All package versions live in Directory.Packages.props. Commit per-project lockfiles
and use locked restore in CI. After an intentional manifest/version change, run normal
restore once, inspect the lock diff, and rerun relevant checks.

NuGet.org is the default public source. If this environment cannot establish TLS to
it, the official Microsoft public mirror is an explicit restore alternative:

```powershell
dotnet restore LocalFileIntelligence.sln --locked-mode --source https://pkgs.dev.azure.com/dnceng/public/_packaging/dotnet-public/nuget/v3/index.json
```

The bootstrap used that mirror locally; CI uses the default NuGet.org source. Do not
disable TLS checks, auditing, or machine-wide source policy. Repository NuGet.config
is scoped to this clone. Dependencies/development tools using the network are distinct
from runtime processing, which must stay local.

Pin Windows App SDK/CommunityToolkit.Mvvm in LFI-060 and the official MCP SDK in
LFI-080. Do not add unused runtime dependencies in advance. No machine-wide tool or
workload installation is a side effect of the build.

## Copilot CLI workflow

Start `copilot` inside the clone. Root AGENTS.md supplies repository instructions.
`copilot instruction list` shows discovered sources in CLI builds supporting that
command. Work from a specific LFI issue and read its dependencies and acceptance.

1. Read AGENTS, architecture, relevant ADR/schema, and the issue; inspect existing code.
2. Propose a small implementation plan and create a feature branch.
3. Change only that issue's scope, with focused tests and synthetic fixtures.
4. Build, test, format, and run the issue's real integration/manual checks.
5. Review the diff for architecture/security violations and private data.
6. Report changed files, validation results, and unresolved risks; open a linked PR.
7. Review/merge and close the issue only when acceptance is met.

The bootstrap establishes main directly because the repository was empty. All
subsequent implementation uses PRs. Do not merge, install a service, change ACLs, or
index real folders without explicit authorization.

The .NET CLI is sufficient. Optional template-specific Copilot assistance can be
installed separately; the template specialist was not required for this scaffold:

```text
/plugin marketplace add dotnet/skills
/plugin install dotnet-template-engine@dotnet-agent-skills
```

Restart the CLI after installation and check `/skills`. Plugins are developer aids,
not application/CI dependencies.

## Validation layers

| Suite | Current coverage | Does not prove |
| --- | --- | --- |
| UnitTests | Configuration policy, project boundaries, actual MCP JSON Schemas/examples | Live path containment, MCP transport or agent locality |
| IntegrationTests | In-memory schema/FTS checks; on-disk SQLite connections/migrations; handle-verified enrollment, metadata and SHA-256 on synthetic NTFS trees; foreground indexing, bounded shutdown and crash/lease recovery; diagnostic redaction, rotation and injected I/O failures | Installed-service storage/account access or ETW delivery, cross-user ACL enforcement, real user or cloud-provider folders, removable media, or power-loss durability |
| AcceptanceTests | Safe command arguments, config encoding/size, exit codes/redaction | Installed Windows Service or an interactive WinUI product |

Run a focused suite/filter while developing, then the required checks before a PR:

```powershell
dotnet test tests\LocalFileIntelligence.UnitTests --filter FullyQualifiedName~Configuration --configuration Release
```

Filesystem tests create uniquely named disposable directories and synthetic data.
Do not use home/Downloads/repository parents or actual selected folders. Privileged
identity/service/ACL and clean-install tests are opt-in in disposable Windows VMs.

The working-index milestone needs actual service install, WinUI, folder selection,
SQLite counts, UI-closed change detection, restart recovery, and no-cloud evidence.
Use the [working-index acceptance runbook](working-index-acceptance.md) for the
approved VM procedure and evidence checklist. Phase 0 passing does not complete
that milestone.

## Conventions

Use nullable C#, file-scoped namespaces, .editorconfig and dotnet format. Warnings are
errors. Keep Core/Contracts free of adapters; Desktop/McpServer never reference Storage,
even transitively. Contracts contain DTOs, not business logic or private DB models.

Use parameterized SQL, UTC ISO 8601 timestamps, bounded transactions/queues, cancellation,
and explicit errors. No broad success-shaped fallbacks. Keep contents/queries/paths/
credentials out of logs, prompts, issues and CI artifacts.

Enumeration consumers receive the same per-root correlation ID as the final result.
Metadata consumers return typed outcomes: continue, count a normalized-path conflict
and skip a rejected directory's subtree, or stop on stale scan context. Let unexpected
consumer errors reach the enumerator (`ConsumerFailed`) rather than allowing exhaustion.
Use the correlation ID and stable, redacted reasons in diagnostics, not the discovery
path or raw exception. At the scan-context bookends, expected storage read errors
return `ScanContextReadFailed`; unexpected faults such as SQLite connection setting
mismatches or a disposed repository propagate from `CollectAsync` rather than
being reported as retryable read failures.

`RootScanRunner.RunAsync` runs one explicitly selected root. It collects metadata
by default; a positive per-file hash budget shorter than the root budget opts into
hashing, as with `CollectAndHashAsync`. The collection's
`HashCounts` reports new/current digests, busy files, changes, read failures,
and deferrals. Intentional policy skips do not count as gaps or hash failures.
Hash-only failures do not erase metadata coverage. Do not infer hash completion
from `Enumeration.Exhausted` or `ToTerminalReason()`; use `HashCoverageComplete`.
Neither result authorizes tombstoning by itself. Only the runner can issue
completion evidence, and SQLite checks the bound run and progress at commit.
`GetLatestAsync` returns redacted status and counts. If `RunAsync` throws after
start without a terminal commit, the run stays `running` and an unchanged root
stays `scanning`. Once the scan owner has stopped, use `RecoverInterruptedAsync`
to close the run before starting a new one. The worker calls the typed recovery
variant under exclusive database ownership. A volume failure, stale scan or exclusion policy mismatch stops the
walk. Expected snapshot read failures return `PolicyReadFailed`; expected
scan and per-file eligibility read failures return `ScanContextReadFailed`.
LFI-066 exposes owner-only settings and exclusion edits over IPC 1.2. Configuration,
CLI and startup do not set these values. Synthetic fixed-NTFS tests use seeded
credentials and the live foreground transport; test-only credential composition
must not ship as a production fallback. The headless settings controller does not
automatically reload after an uncertain write or revision conflict. The page must
call `LoadIntervalAsync` or `LoadExclusionsAsync` for the affected state, then
let the owner review the retained draft before saving again; until a successful
reload, the controller blocks another save. Do not replay an uncertain write.
The controller yields the dashboard pipe slot to mutations. In LFI-060,
disable and guard load/save commands and draft inputs while the controller's
`State.Busy` is true, including keyboard shortcuts and repeated activation.
Rendered-page interaction, accessibility/DPI checks and XAML architecture
coverage await LFI-060.

To measure the verified recursive edit at the 50,000-live-row limit, run from
the repository root after a Release build:

```powershell
$env:LFI_RUN_PERFORMANCE = '1'
try {
    dotnet test tests\LocalFileIntelligence.IntegrationTests --configuration Release --no-build --filter 'FullyQualifiedName~MeasureRecursiveExclusionReplacement' --logger 'console;verbosity=detailed'
} finally {
    Remove-Item Env:\LFI_RUN_PERFORMANCE
}
```

Use the synthetic fixture's measurements as evidence, not as a latency SLA.

Copy the empty example to `config/indexing.local.json` for private config experiments;
only lexical validation is implemented. Never commit the local file, DBs, logs, dumps,
weights or personal documents.

Use a new ADR for changes to trust boundaries, service identity, schema strategy,
transport, public contracts, filesystem support, extraction isolation or inference.
Immutable shipped migrations are never edited. Keep docs, schemas, tests and backlog
consistent, and mark planned behavior honestly.
