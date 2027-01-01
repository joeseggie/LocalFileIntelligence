# Architecture

Status: proposed implementation baseline supplied by the owner. Phase 0 establishes
the structure and executable design contracts; later phases implement runtime behavior.

## Components and project dependencies

| Project | Responsibility | Allowed dependencies |
| --- | --- | --- |
| `Core` | Domain models, value objects, business rules | BCL only |
| `Application` | Use cases, commands, queries, interfaces | Core |
| `Contracts` | Versioned IPC DTOs, envelopes, stable error codes | BCL only |
| `Storage` | SQLite connections, SQL migrations, repositories, FTS5 | Application, Core |
| `Infrastructure` | Filesystem, hashing, extraction, and Named Pipe implementations | Application, Core, Contracts |
| `PdfParsing` | Untrusted PDF parsing, reserved for the isolated extraction worker (ADR-032); not yet referenced by any process | Application |
| `Indexer` | Crawling orchestration, changes, reconciliation, scheduling | Application, Core |
| `WindowsService` | Generic Host, composition root, pipe server, lifecycle | Application, Contracts, Storage, Infrastructure, Indexer |
| `Desktop` | WinUI 3, CommunityToolkit.Mvvm, tray, owner workflows | Contracts, Infrastructure's IPC namespace |
| `McpServer` | Official-SDK standalone stdio adapter | Contracts, Infrastructure's query IPC client |

All project names carry the `LocalFileIntelligence.` prefix. Current project references
are deliberately narrower until an implementation needs an adapter.
**Desktop and McpServer must never reference Storage, including transitively, or open
SQLite directly.** Keep IPC clients separate from filesystem implementations by
namespace/interface; presentation code must not use the filesystem adapter.

Core owns the immutable configuration model and lexical selection policy. WindowsService
preserves syntax-only validation and composes the Generic Host, storage and worker
lifecycle. Indexer's startup pass coordinates recovery and scans on Application repositories.
Desktop includes a WinUI executable in Phase 6. LFI-080 starts a standalone stdio
McpServer using the official Core SDK 2.5.0, pinned to MCP `2025-11-25`. It serves
the handshake without tools, resources, prompts, profiles or service IPC. LFI-082
adds an authenticated query bridge that is not wired into the executable.

## Process model

In the target deployment, each agent launches its own `McpServer` stdio process. The desktop and all MCP
processes use the same versioned IPC contract to reach one WindowsService instance.
The service alone opens SQLite and performs indexing. Indexing continues with no UI
or MCP processes running.

LFI-030 acquires exclusive ownership of an explicit database, applies migrations, and
runs one startup pass before idling. Shutdown stops admission and releases storage
only after active work unwinds. There is no enrollment, durable dispatch or IPC
listener in this slice. Installed service lifecycle and recovery remain unverified.

LFI-032 adds the in-process Application port `IServiceHealthQueries`. The host
tracks lifecycle and separate startup/runtime observations; Storage projects committed counts,
scans, and jobs from one read-only SQLite snapshot. The port provides an owner
view, not an authorization check. LFI-061 serves a separate compact, redacted
projection on authenticated owner control only. Future query/MCP handlers must
scope status, counts, and revisions to authorized roots, not forward either
owner projection. Shutdown closes admission, cancels and drains both shared
reads, then releases the database and ownership handle.

LFI-033 writes typed, redacted operational events from the WindowsService host to
bounded local JSONL slots. It opens only reserved names under the guarded data directory,
holds the verified handles under the worker's existing lease, and uses an independent
redacted fallback if the sink fails. The files are not a health or authorization store.
Desktop and MCP must not open them; a future consumer needs an authorized IPC operation.

The service is bound to one explicitly enrolled Windows owner account. It does not run
as LocalSystem or interact with the desktop from Session 0. LFI-034 verifies the
installed process's token and service logon against the enrolled SID before opening
storage. Normal installed startup and one-shot preflight use the same private
storage guard and lease. Preflight reads the persisted root set and verifies live
access without authorizing or starting a scan. LFI-031 adds separate
[operator tooling](windows-service.md) for SCM registration and recovery. The tooling
does not reference the product runtime or access its storage. The installed contract
must still be verified on an approved Windows VM. Foreground developer execution
is allowed, but privilege escalation is never a fallback.

The security boundary is the Windows owner, not a claim to isolate malicious code
already running as that owner. See `security.md` and ADR-003/016.

## Pipeline and consistency

1. An owner action selects a root and exclusions. The service validates the opened
   directory's canonical identity, local volume, access, and policy, then persists it.
2. The crawler streams directories/files into a bounded queue. Metadata and scan
   progress are upserted in short transactions, using normalized root-relative keys.
3. SHA-256 is calculated over authorized file bytes with cancellation. A before/after
   identity/size/time check and file/policy revision guard reject changed files.
4. Supported content is extracted locally, in an isolated bounded process, then
   committed to `file_contents` only if the revision and consent are still current.
5. FTS5 insert/update/delete triggers maintain the external-content index.
6. After the startup pass, Windows notifications on verified root handles supply
   lossy hints. The watcher filters and debounces them before guarded admission.
   A single dispatcher leases durable file rechecks, resolves each file by
   verified parent-relative handles, and publishes only under current lease,
   policy, file revision, and scan generation. Coverage gaps can queue
   deduplicated root reconciliation. The same dispatcher atomically consumes a
   root marker and starts its scan; no job lease is held across the walk. The
   watch keeps admitting work independently, including a durable successor for
   loss during the scan. Periodic admission does not require a watch.

Watchers are hints, never the source of truth. Only a verified complete scan may
sweep unseen entries. A confirmed NTFS name miss can retire a known path or small
subtree atomically, removing its cached content and FTS terms. Proven loss of the
enrolled directory binding instead fences the root and drains derived data in
bounded batches. A verified rescan of the original binding can reopen only rows
seen at or after its generation. Inaccessible subtrees, offline volumes, cancellation,
and partial coverage are not evidence of deletion. Tombstone retention only deletes
database rows. Directory metadata is indexed as well as files, for later bounded
directory tools.

See [ADR-018](decisions/018-verified-windows-root-watches.md) for watcher admission
and handle ownership, [ADR-019](decisions/019-bounded-watcher-hints.md) for hint
normalization, [ADR-020](decisions/020-durable-path-rechecks.md) for file rechecks,
[ADR-021](decisions/021-root-reconciliation-dispatch.md) for root dispatch,
cadence and recovery, and [ADR-022](decisions/022-stale-record-retirement.md) for
retirement and cache fencing.

## Identity, consent, and query boundary

Selected roots do not automatically grant an agent access. Query credentials have
per-root metadata/content grants resolved by the service. LFI-053 checks those at
admission and before releasing a declared reply scope. LFI-063 uses those grants
for [indexed directory browse](decisions/028-grant-scoped-directory-browse.md).
Application resolves and rechecks indexed visibility in short SQLite snapshots;
Infrastructure verifies the indexed names through native handles between reads.
LFI-075 uses the same boundary for [content search](decisions/033-grant-scoped-content-search.md).
The service live-verifies every eligible file before ranking over revision-current
extracted text from authorized roots, then rechecks grants, policy, visibility and
stored content before release. It fails closed when the bounded corpus limit is
exceeded. LFI-071 still owns production extraction and settlement; only test
fixtures currently seed text.

Content search, excerpts, raw supported-text reads, hashes, and duplicate groups require
content consent because even matching without an excerpt can disclose source content.
File reads use indexed IDs; directory tools accept only validated paths relative to an
approved root. No MCP call accepts an arbitrary absolute path or changes scope.

Disabled/revoked/inaccessible roots and files are gated immediately, including during
in-flight work. Root removal cancels work and cascades through content and FTS.
Metadata, counts, resource events, and status are scoped to the caller.

## Named Pipe protocol

Named Pipes is internal IPC, not a custom MCP transport. Separate query and control
endpoints; a query client cannot enroll roots, grant consent, pause, purge, or reindex.
LFI-050 defines the [v1 IPC wire contract](ipc-contracts.md) under
[ADR-023](decisions/023-versioned-ipc-contract.md). LFI-051 starts both local endpoint
pools after migration and before startup recovery and scanning. The worker drains
them before closing diagnostics or releasing storage. A bind or instance failure
retires the pair and triggers bounded retries without stopping indexing.

- The server uses a protected owner/SYSTEM-only DACL, the verified primary-token
  user as descriptor owner, and native remote-client rejection. First-instance
  guards prevent joining an occupied pipe. A SID in the name is not authentication.
- [ADR-024](decisions/024-ipc-identity-and-authorization.md) verifies the connected
  Windows peer and server and adds separate query and control credentials. Only the
  service reads their digests and grants from SQLite; the client must verify the server
  before loading a capability. Provisioning and DPAPI are deferred. The
  read-only [owner dashboard](decisions/026-owner-dashboard-status.md),
  [owner activity](decisions/029-owner-activity.md), and
  [owner root controls](decisions/027-owner-root-management.md) are wired, as
  are the four [directory-browse operations](ipc-contracts.md#directory-browse),
  [metadata search](ipc-contracts.md#metadata-search),
  [content search](ipc-contracts.md#content-search), and
  [local settings and exclusions](decisions/031-owner-settings-and-exclusions.md).
  Pause, raw file reads, and other query handlers remain unwired.
- Frame: 4-byte little-endian length followed by UTF-8 JSON. Check length before
  allocation; maximum 1 MiB/frame and 64 KiB/request payload.
- Request envelope: `protocolVersion`, `requestId` (UUID), `operation`, `payload`.
  Responses match the ID and echo the operation on success, or carry a stable
  error. [ADR-025](decisions/025-ipc-negotiation-and-request-lifecycle.md) pins the
  same-major handshake selection in both directions and rejects version drift.
  IPC 1.1 adds `get_dashboard_status`; IPC 1.2 adds `get_owner_activity` and
  local settings and exclusion edits without changing earlier pins and wire payloads.
- Four query slots and two control slots, one in-flight request per connection,
  no application accept queue. Both use a 10-second request deadline and reuse
  healthy handles across disconnects. See [runtime behavior](ipc-contracts.md#hosted-transport).
- Control commands originate in owner-approved desktop workflows, never in model tools.

LFI-052 provides a Windows-only async Infrastructure client with a fixed endpoint,
bounded deadlines and explicit reconnect, plus opt-in foreground instance routing.
Installed verification checks the handle's descriptor and read-only SCM identity;
foreground verification also needs a trusted live process handle and is test-only.
The headless Desktop dashboard, activity, and root-management controllers use
short-lived connections to the installed control endpoint. Dashboard and activity
reads share a read slot; owner mutations reserve separately. They cancel local
work on hide or close without sending a service command. Activity reads redacted
history separately from live dashboard status and can provide a narrow
last-reported SCM startup hint after an installed connection fails. LFI-060 adds
a status shell using the dashboard controller. LFI-076 adds an authenticated
Search section for indexed names, paths and text, and pauses dashboard polling
while Search is selected. Other rendered workflows and installed Windows
validation remain pending. Deployed access depends on LFI-083.
LFI-065 adds [headless tray and instance policy](decisions/030-desktop-tray-lifecycle.md)
on top of the dashboard controller. Status reads pause while hidden; Exit drains only the
Desktop client. Native activation, tray registration and interactive checks remain
unwired until the LFI-060 shell is available.

LFI-054 cancels work on detected peer loss, bounds terminal replies and drains
pending work before slot reuse or storage disposal. Phase 5 still needs
[approved Windows VM evidence](development-guide.md#approved-ipc-identity-vm-checks)
and concurrent authorized Desktop/MCP clients. Same-user pipe tests do not establish
those properties.

LFI-082 prepares typed, read-only MCP queries over this same client. The bridge
validates encoded requests before connecting and bounds accepted calls with one
process-wide slot and no wait queue. It is not wired into stdio and does not
provision credentials or enable more service handlers. See the
[adapter lifecycle and error mapping](ipc-contracts.md#mcp-query-bridge).

## Storage and extraction

The service owns a non-roaming, non-synchronized, owner-restricted data directory.
Resolve it explicitly at enrollment; never rely on Session 0 environment defaults,
the current directory, or a path in a client request.

Use SQLite WAL, foreign keys on every connection, bounded busy timeouts/readers, one
serialized writer, checksummed transactional SQL migrations, and SQLite backup API.
Times are fixed-format UTC ISO 8601. See `database-design.md`.

Text/source, PDF, and Office extraction are Phase 7 issues. Pin reviewed parser versions;
never use Office automation, macros, network links, or cloud converters. Run parsers in
a restricted child with explicit read-only handles, no network, cancellation, and Job
Object time/memory limits. A Job Object alone is not a filesystem/network sandbox.
LFI-070 defines the Application boundary and settlement policy in
[ADR-032](decisions/032-local-extraction-contract.md); it does not run extraction.

## Agent integration and future work

Phase 8 implements nine read-only MCP tools, three resources, and three prompt
templates using standard stdio. Clients share the service's index, not separate scans.
Report the client's declared locality visibly; do not present it as verified inference
locality. Strict end-to-end local AI requires a local agent and model.

Phase 10 adds chunks, local embeddings/vector indexing, semantic tools, summaries, and
related-file discovery. None is part of the initial DB schema. Future mutation requires
request -> pending approval -> explicit owner approval -> execution, with a new ADR;
the reserved `pending_operations` table has no initial executor.

## References

- [WinUI 3](https://learn.microsoft.com/en-us/windows/apps/winui/winui3/)
- [.NET Windows Service hosting](https://learn.microsoft.com/en-us/dotnet/core/extensions/windows-service)
- [MCP stdio](https://modelcontextprotocol.io/specification/2025-11-25/basic/transports)
- [SQLite WAL](https://sqlite.org/wal.html)
