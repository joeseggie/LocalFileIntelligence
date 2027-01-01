# Incremental implementation backlog

The authoritative issue definitions are in `backlog.json`: stable LFI IDs, phase,
scope, dependencies, and issue-specific acceptance criteria. GitHub issues use those
IDs in their titles. Numbering is not a dependency; follow each `dependsOn` list.

**Phase 0 is complete.** The persistence layer includes connections, migrations,
root/file/scan/job repositories, and FTS5. LFI-020 adds handle-verified registration
of an explicitly selected Windows directory. The operation persists new roots
disabled; neither configuration parsing nor service startup invokes it. LFI-021
adds bounded, in-process recursive enumeration of enabled, verified roots.
LFI-022 adds guarded, in-process metadata collection for a caller-owned active scan
over one selected root. LFI-023 adds opt-in,
revision-guarded streaming SHA-256. Hash outcomes are separate from metadata gaps.
LFI-024 applies normalized exact and recursive exclusions in all three walk modes.
Rules can be set only by the opt-in repository API; it has no production caller.
LFI-025 adds an in-process runner with durable scan counts, redacted reasons, and
interrupted-run recovery. The collector does not finalize scans. Only verified
exhaustion and matching durable progress for the current run, generation and policy
permit the runner to sweep unseen eligible entries. It never sweeps excluded rows
or reconciles a partial or interrupted scan. First-observation credits share the
metadata transaction, and gap checkpoints are batched without bumping the root's
index revision; query-visible writes retain their existing revision semantics.
Hash outcomes stay per attempt. LFI-030 wires the worker's bounded startup scan and
interrupted-scan/expired-lease recovery into the Generic Host. LFI-034 adds installed
identity and permission checks and a non-indexing preflight. The proposed account
matrix and actual SCM behavior still require approval and VM evidence. LFI-031 adds
[installation and preflight orchestration](windows-service.md); automatic boot,
crash recovery, and independent installed indexing remain unverified release gates.
LFI-032 reports lifecycle,
inventory, stranded or clock-skewed runs, storage overlap, and job status through
service-internal queries only. Future enrollment should reject roots that overlap
storage, or a later crawler policy must supply a verified storage-subtree
exclusion. LFI-033 adds bounded, redacted worker diagnostics and makes loss and
rotation visible without changing scan or health semantics. LFI-093 owns
diagnostic support workflows and export. LFI-040 watches eligible roots after
the startup pass. LFI-041 normalizes and debounces transient watcher hints.
LFI-042 admits and processes bounded durable file rechecks. LFI-043 classifies
failures, persists bounded retry schedules, and exposes terminal failures
service-locally. LFI-044 dispatches complete root reconciliation after attachment,
loss, reconnect and on an interval, coordinated with file rechecks. LFI-045 adds
bounded path retirement, root cache fencing and tombstone retention. Any change
to sweep safety for persistently expected gaps needs a separate ADR. The first
product milestone is a working local index through Phases 1-6, not the engineering
scaffold or an AI demo.

LFI-050 defines the [internal v1 IPC contract](ipc-contracts.md). LFI-051 hosts
bounded local query and control pipes with frame checks, isolated dispatch and
degraded retry. LFI-052 adds the async client and explicit foreground routing.
LFI-053 adds mutual Windows identity checks, endpoint-specific credentials and a
pre-reply authorization fence. LFI-054 implements per-connection version pinning,
peer-loss cancellation and bounded terminal replies. Production credential
provisioning is not wired. The approved disposable-VM checks and Phase 5 gate for
concurrent authorized Desktop/MCP clients remain open.

LFI-061's headless owner dashboard uses indexed active-row reads and does not
traverse terminal history. The rendered dashboard and actual window-close
acceptance checks remain open. Before wiring a query or polling consumer to
the full history read, define bounded retention or a different projection.
Inventory still scales with stored rows; follow up with cached per-root counts
whose invalidation is verified across index/policy revisions and cache
fence/floor transitions. See [index status snapshots](database-design.md#index-status-snapshots).
LFI-064 adds [headless owner activity](decisions/029-owner-activity.md):
bounded committed scan/job pages, recorded failures, retry state and read-only
recovery guidance. Finish rendered paging/retry and verify keyboard/focus,
screen readers, high contrast, DPI and actual window close after #37. Live SCM
startup hints and installed identity require the approved disposable VM; the
current tests use synthetic exit/status observations. Root management holds
`OwnerControlAdmission.Shared.BeginMutation()` across picker, confirmation and
mutation, and uses `WaitForReadAsync` at `ListAsync` in
`RootManagementController.RefreshCoreAsync` for all managed-root lists, including
refresh after an uncertain mutation. Once #37 is available, consider offering
the existing confirmed `reindex_root` action for eligible failed-root rows under
the shared admission policy, not a job-retry endpoint.

LFI-070 defines the path-free [extraction contract](decisions/032-local-extraction-contract.md),
including budgets, provenance, and typed settlement. No extraction runs yet.
LFI-071 owns the worker, verified handle transfer, fenced settlement writer,
and matching Activity classification.
LFI-073 adds a pinned [PDF parser adapter](decisions/032-local-extraction-contract.md#lfi-073-pdf-parser-groundwork)
that no production process references. It stays open: the isolated worker it
must run in was not delivered under LFI-071, so parser crash and hard-timeout
containment, worker integration and Windows isolation checks are outstanding.
LFI-074 adds an [Office parser](decisions/032-local-extraction-contract.md#lfi-074-office-parser-groundwork)
for DOCX, XLSX and PPTX that no production process references. Its parser bounds
are tested with synthetic files; worker integration, hard time and memory
containment and Windows isolation checks are outstanding for the same reason.
LFI-075 implements [authenticated FTS5 content search](decisions/033-grant-scoped-content-search.md)
with scoped rank, plain excerpts, paging and live corpus verification. Eligible
corpora are bounded to 16,384 files and 24 MiB of extracted UTF-8 text; larger
ones fail closed. Only tests seed extracted text. Production results depend on
#45 and its atomic content revision publication; this does not complete the
Phase 7 gate. The former 100,000-file benchmark predates full-corpus live
verification and is not current performance evidence; rerun representative
performance validation before claiming the 500 ms FTS p95 target.
LFI-076 adds authenticated [name and path search](decisions/034-grant-scoped-metadata-search.md)
and a WinUI Search section for both query modes with granted roots, metadata
extension filters, cancellable paging and inert excerpts/source references.
Production extraction (#45) and installed credential provisioning (LFI-083)
remain open; full-text extension filters need a negotiated request change.
Rendered keyboard/focus, Narrator announcements, high contrast, DPI and scrolling
checks for Search remain pending under LFI-060 acceptance.

LFI-062 provides authenticated root controls and a headless Desktop workflow.
The native picker, rendered consent and cleanup copy, accessibility checks and
manual Windows acceptance remain open behind LFI-060. The Phase 6 independence
gate is not established by same-user foreground tests.
LFI-063's headless slice reads grant-scoped, bounded directories and metadata
over authenticated IPC. Rendered explorer acceptance remains open until the
LFI-060 shell is available; installed credential provisioning remains LFI-083.
LFI-066 wires headless owner settings, verified exclusions and root listing.
The rendered settings page, visible validation and scope confirmation, keyboard
and screen-reader interaction, contrast/DPI checks, and XAML architecture guard
remain open until the LFI-060 shell is available.
LFI-084/086 should measure repeat observation writes and revision churn before
relying on Phase 8 pagination stability during no-change reconciliation. LFI-094
should measure no-change scan throughput and repeated-deadline duty cycle on
larger synthetic roots. Track bounded recovery for oversized deletions and
deletes missed during downtime on persistently gapped unfenced roots: old rows
and raw FTS terms can remain until targeted verification, a complete scan or
unregistration.

LFI-084 should assess whether a bounded initial pipe connect can distinguish a
missing service from a saturated query pool. Until then, a concurrent call in
the same MCP process reports busy while the admitted call waits for the endpoint.

LFI-065 implements headless Desktop tray and instance policy. The native icon,
WinUI integration and interactive acceptance checks remain pending on LFI-060.
This does not satisfy the LFI-065 dependency of LFI-086.

LFI-060 adds an unpackaged x64 WinUI status shell using the existing authenticated
dashboard controller. Windows launch and packaging smoke checks and interactive
keyboard, screen-reader, high-contrast and DPI validation remain open. The shell
does not yet render root management, settings, activity or explorer workflows.

LFI-080 adds the standalone [MCP stdio executable](mcp-contracts.md#lifecycle-and-transport)
and pins `2025-11-25`. LFI-081 still owns bounded input and the full disconnect
and cancellation checks. LFI-082 adds the query bridge without wiring it into
stdio. Profile provisioning (LFI-083), tools, resources and prompts (LFI-084),
scoped audit (LFI-085) and real-client interoperability (LFI-086) remain open.

| Phase | Deliverable | LFI issues | Done when |
| --- | --- | --- | --- |
| 0 | Engineering foundation | 001-006 | Clean Windows build, tests, boundaries/ADRs, Copilot instructions, working CI |
| 1 | Persistence | 010-015 | Migrations, constraints, repositories, and FTS5 integration tests |
| 2 | Crawler | 020-025 | Recursive file/directory metadata, SHA-256, exclusions, safe errors/recovery |
| 3 | Windows Service | 030-034 | Least-privileged install/start/recovery and independent indexing |
| 4 | Incremental indexing | 040-045 | Create/modify/rename/delete converge, including after downtime |
| 5 | IPC | 050-054 | Concurrent authorized desktop/MCP clients; no direct DB access |
| 6 | Desktop | 060-066 | WinUI root management, dashboard/explorer/activity/tray/settings |
| 7 | Extraction and search | 070-076 | Local text/source/XML/CSV/PDF/Office extraction and useful FTS excerpts |
| 8 | MCP | 080-086 | Nine tools, resources/prompts, sessions, grants/audit, concurrent clients with UI closed |
| 9 | Release hardening | 090-094 | Clean install/upgrade/recovery/backup and security acceptance |
| 10 | Advanced intelligence | 100-105 | Local chunking/models/vector search, semantic tools, provenance and local agents |

## Working-index acceptance gate

Track this across dependent issues using the
[working-index acceptance runbook](working-index-acceptance.md). Do not close it
just because Phase 0 or LFI-010 passes:

- Install the service under a supported least-privileged account in an isolated VM.
- Launch WinUI, select a synthetic root, and index its files and directories into SQLite.
- Show accurate dashboard counts/status; close the UI and keep indexing.
- Detect changes with the UI closed, restart the service, and recover correctly.
- Verify no cloud service or elevated indexing account is required.

Phase 9 adds clean-machine distribution/upgrade and final release assurance beyond
this first working-index milestone.

## Issue workflow

Read AGENTS and the relevant architecture/ADR/schema; inspect existing code; propose
a small plan. Implement one issue or explicitly approved vertical slice on a feature
branch. Add focused failure/cancellation/privacy tests, build/test/format, review the
diff, and report files changed, validation, and unresolved risks before opening a PR.

Do not install the service, change ACLs, or index personal folders during ordinary
development. Privileged checks use a disposable Windows VM and synthetic data.
Do not ship a phase based solely on schema/unit tests when its gate requires real
process, identity, filesystem, UI, or interoperability evidence.

## Scope controls

Initial MCP is read-only. Chunks/embeddings/vector tables and local semantic features
belong only to Phase 10. Mutating operations require a future approval-workflow ADR;
the reserved table is not an executor. Locality declarations are visible but not proof
that an external agent/model stays local.

Real authorization precedes exposing agent tools.
