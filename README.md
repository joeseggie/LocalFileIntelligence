# Local File Intelligence

Local-first Windows file indexing and AI-agent intelligence, targeting **Windows 11,
.NET 11, WinUI 3, SQLite + FTS5, a Windows Service, and multiple MCP-compatible agents**.
Only explicitly selected folders are indexed; application processing stays local.

## Current state: persistence, root registration, and a foreground indexing worker

The engineering foundation contains the nine source projects, three test projects,
central package management, CI, agent instructions, architecture decisions, an executable initial
database design, MCP contracts, and the LFI implementation backlog. LFI-010 adds a
Storage-owned SQLite connection factory with one serialized writer, bounded read-only
readers, cancellable leases, and verified connection settings. On Windows, it validates
the data location and owner-restricted access, and pins storage identities while the
factory is alive.

**The working-index milestone is not complete.** LFI-012 adds a Storage root repository
that persists roots as disabled until an explicit state update; it does not verify
physical folders or enroll roots. LFI-013 adds root-scoped file-entry upsert, rename, tombstone, and direct-child
lookup operations over the initial schema. LFI-014 adds Application contracts and
Storage repositories for scan runs and leased index jobs, with migration-backed tests
for recovery, atomic transitions, and FTS cleanup on successful reconciliation.
LFI-015 adds FTS5 consistency guards and verifies them against the embedded migrations.
LFI-020 adds `RootEnrollment.RegisterAsync` for explicitly selected folders on fixed
local NTFS. It verifies the opened directory and its ancestors, then persists its
canonical path and physical identity. New registrations are disabled; configuration
parsing never registers a folder. LFI-021 adds an opt-in, in-process enumerator for
explicitly selected, enabled roots. It streams handle-verified directory discoveries
and file hints one at a time; discovery alone does not write to the index. A walk
with non-pruned reparse entries (including junctions, symlinks, and cloud
placeholders) can discover safe siblings but cannot report exhaustion. LFI-022
adds a metadata collector, now used by the worker. It records
handle-verified descendant metadata with a guarded scan-generation upsert, without
reading file contents, finalizing scans, or tombstoning entries. LFI-023 adds an opt-in
`CollectAndHashAsync` mode for the same verified roots.
It streams SHA-256 for file revisions missing a digest, reports hash completion
separately from metadata coverage, and discards results when the file changes
during the read or the scan or revision is stale at commit. LFI-024 applies per-root
exact and recursive exclusions in discovery, metadata collection, and hashing.
Rules can be set only through the opt-in repository API, which has no production
caller. Rule edits invalidate excluded digests and extracted content immediately.
LFI-025 adds an opt-in runner for one selected root. It persists observation counts
and redacted reasons, and sweeps unseen eligible entries only after verified
exhaustion of the current run under the current policy. Interrupted runs can be
recovered without sweeping.

LFI-030 adds a Generic Host that migrates one service-owned database, recovers
interrupted scans and expired job leases, and runs a serial startup pass for metadata
and SHA-256 without Desktop or MCP. It scans only previously enrolled, enabled,
eligible roots; roots overlapping its data directory in either direction are skipped.
It does not enroll or enable folders. No service is installed.
SCM exit status, stop ordering, and recovery remain unverified.

LFI-032 adds service-internal queries for readiness and redacted per-root inventory,
scan, and job status. Readiness is independent of index degradation. The queries
do not change worker commands or stdout; the full history projection is in-process only.

LFI-033 adds [bounded, redacted JSONL diagnostics](docs/technical-specification.md#worker-diagnostics)
under the guarded worker data directory. Foreground stdout and exit codes are unchanged;
sink failures are reported separately on stderr. The SCM fallback requires an active local
ETW session; installed service behavior remains unverified.

LFI-034 gates installed startup on the actual service logon, enrolled owner SID,
and private storage. A separate [SCM validation mode](docs/technical-specification.md#installed-worker-validation)
reports selected-root access warnings without scanning. LFI-031 adds the
[Windows Service runbook and operator tooling](docs/windows-service.md) for controlled
installation, startup, recovery and data-preserving uninstall. No service is installed
by the build or tests; the account matrix and live SCM behavior still require approval
and disposable Windows VM verification.

LFI-040 [watches eligible roots](docs/technical-specification.md#selected-root-watching)
through verified Windows directory handles after the serial startup pass. Disable,
removal, or loss of the verified binding suspends the watch. LFI-041 validates and
debounces hints in memory. LFI-042 dispatches bounded, durable file rechecks:
verified changes under inventoried parents can update metadata and SHA-256.
LFI-043 retries transient sharing and storage contention with persisted backoff
and a three-attempt limit. Permanent denials fail without automatic retry;
redacted diagnostics distinguish scheduled retries from terminal failures.
Files that consistently exceed the ten-second hash budget can remain unhashed.
LFI-044 [reconciles selected roots](docs/technical-specification.md#runtime-root-reconciliation)
after the first verified watch attachment, reconnect, overflow, inconclusive
lookups, and periodically per eligible root after its last finished scan
(30 minutes by default, configurable from 30 to 120).
LFI-045 retires known missing paths after independent NTFS verification, with a
bounded transaction for small subtrees. Only a verified, gap-free scan can sweep
unseen entries; missed hints and oversized deletions can leave rows behind when
coverage stays incomplete. Proven loss of an enrolled folder immediately gates
inventory and drains cached digests, text, and FTS in bounded batches. A verified
rescan of the original binding restores only observed inventory. Tombstones age
out after seven days in bounded database-only batches. The worker does not delete
source files. Watch attachment at the 32-root limit can still take roughly five hours.

LFI-050 defines the [internal v1 IPC contract](docs/ipc-contracts.md): JSON envelopes,
session handshakes, query/control DTOs and stable errors. LFI-051 hosts separate,
bounded local query and control pipes before the startup pass. If either pipe
cannot bind safely, indexing continues while the worker retries. LFI-052 adds
the async v1 client and [explicit foreground routing](docs/ipc-contracts.md#client-transport-and-foreground-routing).
LFI-053 verifies Windows pipe identities, separates query and control credentials,
and rechecks credentials and reply grants before sending results. LFI-054 pins the
negotiated version per connection and handles peer loss, deadlines and worker stop
without replaying uncertain controls. Synthetic Windows pipe tests exercise concurrent
authenticated clients. Credentials cannot yet be provisioned in normal deployments,
and [approved VM evidence](docs/development-guide.md#approved-ipc-identity-vm-checks)
is still pending. LFI-061 adds an authenticated, read-only
[owner dashboard operation](docs/ipc-contracts.md#dashboard-status) at IPC 1.1,
and LFI-064 adds [owner activity](docs/ipc-contracts.md#owner-activity) at IPC 1.2.
The headless controllers report live counts and committed progress separately
from paged scan/job history, recorded failures and retry state. Startup hints
are last-reported SCM categories, not diagnoses; extraction failures are
fixture-only. LFI-062 adds authenticated [owner root controls](docs/ipc-contracts.md#owner-controls)
for listing, verified disabled-by-default registration, enable/disable, removal,
and reindex admission. Disable and removal revoke work and indexed access at
commit without changing source files. The headless LFI-063 slice adds
[grant-scoped directory browse](docs/ipc-contracts.md#directory-browse): enabled
root summaries, paged indexed children, bounded trees and entry metadata. The
worker verifies names and identities without reading file contents. LFI-066 adds
[local settings and verified exclusions](docs/ipc-contracts.md#local-settings-and-exclusions)
at IPC 1.2. Exclusion edits require confirmation before expanding index scope and
atomically invalidate newly excluded index data. Pause remains unwired.
LFI-065 adds a headless
[Desktop tray policy](docs/decisions/030-desktop-tray-lifecycle.md) for Open,
hide, redacted status, UI-only Exit, and duplicate launches. Synthetic foreground
tests exercise continued indexing and reconnect after hide and Exit. The LFI-060
Desktop shell presents a basic IPC-backed service status and refresh action. Its
Windows launch, packaging and accessibility/DPI checks remain pending. Other
workflow pages except Search, the native picker and tray activation remain unwired. Installed
clients fail closed without supported credential provisioning.

LFI-070 defines the [local extractor contract](docs/decisions/032-local-extraction-contract.md).
A pinned PDF parser adapter and a bounded DOCX/XLSX/PPTX parser are present for
testing but are not part of any running process. No extraction runs yet.

LFI-075 serves [indexed content search](docs/ipc-contracts.md#content-search)
over authenticated query IPC, with literal FTS5 matching, grant-scoped rank,
plain excerpts and revision-aware paging after live verification of the bounded
corpus. Oversized corpora fail closed. LFI-076 adds [indexed name and path
search](docs/ipc-contracts.md#metadata-search) and a Desktop Search section for both
modes, with granted root filters, metadata extension filters, cancellable paging
and plain-text excerpts and source references. Full-text extension filtering and
raw file reads are not wired. Only synthetic tests seed extracted text today;
production results require #45, and installed credentials still require LFI-083.
Headless tests cover cancellation and result states; authenticated foreground
tests cover grant-scoped search. The synthetic WinUI smoke predates the current
Enter handling and page-status text. Rendered keyboard/focus, Narrator announcements,
high contrast, DPI, and wrapping and scrolling of long paths remain pending under
LFI-060 acceptance. This does not complete Phase 7.

LFI-080 adds a [standalone stdio handshake](docs/mcp-contracts.md#lifecycle-and-transport)
using the official MCP C# Core SDK 2.5.0. LFI-081 bounds input lines and cancels
active requests on disconnect. It negotiates only `2025-11-25`.
There are no tools, resources, prompts, profiles or index access yet.

The partial LFI-082 [query bridge](docs/ipc-contracts.md#mcp-query-bridge) maps
authenticated Named Pipe replies to bounded, redacted MCP v1 results. Synthetic
foreground tests exercise grant-scoped metadata search and cancellation without
Desktop. The bridge is not wired into the stdio executable.

## Build and run

Use Windows 11 and a stable .NET 11 SDK. No `global.json` pins the SDK, so the newest
installed one is used, including a preview. The solution includes the Windows-only WinUI XAML
compiler. No service installation is needed for the foreground worker or tests.

```powershell
git clone https://github.com/joeseggie/LocalFileIntelligence.git
Set-Location LocalFileIntelligence
dotnet restore LocalFileIntelligence.sln --locked-mode
dotnet build LocalFileIntelligence.sln --configuration Release --no-restore
dotnet test LocalFileIntelligence.sln --configuration Release --no-build
dotnet format LocalFileIntelligence.sln --verify-no-changes --no-restore
dotnet run --project src\LocalFileIntelligence.WindowsService -- --validate-config config\indexing.example.json
```

The example selects **zero folders**. The validator reads only the configuration
file named on the command line, not the folders it contains. Path checks are lexical,
not proof of filesystem access or authorization. Private experiments belong in
`config\indexing.local.json`, which is ignored by Git.

For an empty foreground smoke run, start from the repository root and use a new
disposable directory under the current owner's LocalAppData:

```powershell
$data = Join-Path $env:LOCALAPPDATA ("lfi-smoke-" + [Guid]::NewGuid().ToString("N"))
dotnet run --project src\LocalFileIntelligence.WindowsService --configuration Release --no-build -- --foreground --data-directory $data
```

An empty database migrates and idles; no folders are selected automatically. Ctrl+C
returns `0` on cooperative stop. Usage/input failures return `2` or `3`; worker
failure codes `4`-`9` are listed in the [CLI specification](docs/technical-specification.md#worker-host-commands).

## Design and implementation

| Document | Purpose |
| --- | --- |
| [Technical specification](docs/technical-specification.md) | User-supplied baseline, scope, limits, and working-index acceptance criteria |
| [Architecture](docs/architecture.md) | Components, project references, identity, IPC, and pipeline |
| [Architecture decisions](docs/decisions/README.md) | Platform, storage, IPC, and Desktop decisions |
| [Database design](docs/database-design.md) | Initial tables, ISO 8601 timestamps, FTS5, and migration rules |
| [IPC contracts](docs/ipc-contracts.md) | Internal v1 wire protocol, session handshakes, operations, and errors |
| [MCP contracts](docs/mcp-contracts.md) | Nine read-only tools, three resources, three prompts, and privacy boundaries |
| [Security](docs/security.md) | Least privilege, path/ACL checks, consent, storage, and agent locality |
| [Backlog](docs/backlog.md) | Phases 0-10 and LFI-001 through LFI-105 |
| [Development guide](docs/development-guide.md) | Build, tests, Copilot CLI, and issue-to-PR workflow |
| [Windows Service runbook](docs/windows-service.md) | Gated SCM installation, lifecycle operations, and VM release checks |
| [Working-index acceptance runbook](docs/working-index-acceptance.md) | Prerequisites, approved VM procedure, and evidence checklist for the first milestone |

The initial bootstrap establishes `main`. Subsequent work follows **issue -> small
plan -> feature branch -> implementation -> tests -> review -> PR -> merge**.
Do not generate the entire application in one pass.

The first product milestone is a working local index through the service and desktop,
not an AI demo; its install, identity, UI and change-detection criteria remain open.

```powershell
gh issue list --repo joeseggie/LocalFileIntelligence --state open
copilot
```

## Privacy

Local indexing is not the same as local model inference. An MCP client can forward
approved results to a cloud model. **End-to-end local AI requires local agent runtimes
and models**; client locality will be visible but a client's declaration is not proof.
No cloud extraction/indexing/embedding service is part of the application.

Development restores and Copilot CLI can use the network. Use only source code and
synthetic fixtures in development prompts and CI, never personal documents or indexes.
The repository is private. No software license has been selected.
