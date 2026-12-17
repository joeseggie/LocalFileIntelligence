# ADR-027: Verified owner root management

Status: implemented for the headless LFI-062 slice (part of #39). Extends
[ADR-009](009-selected-folders.md), [ADR-021](021-root-reconciliation-dispatch.md),
[ADR-024](024-ipc-identity-and-authorization.md), [ADR-025](025-ipc-negotiation-and-request-lifecycle.md),
and [ADR-026](026-owner-dashboard-status.md).

## Context and decision

The worker owns authorization, directory verification, registrations and the
queue. On authenticated owner control IPC, wire the existing v1.0 list, enroll,
enable/disable, remove and reindex operations. Keep the 1.1 dashboard separate;
pause and production query handlers remain unwired. Desktop does not open the
database, enumerate roots or perform its own authorization.

Enroll verifies fixed local NTFS through pinned directory/ancestor handles,
without following reparse points or recalling placeholders. It rejects overlap
with guarded storage by physical volume path. It registers disabled/pending;
an identical repeat preserves consent and uses no extra slot. Enabling or
reindexing reopens the original binding. Disable and remove do not open it.

| Condition | Stable error |
| --- | --- |
| Unsupported syntax, volume/filesystem, reparse or case-sensitive component, offline/recall placeholder, or non-directory enrollment | `ROOT_PATH_UNSUPPORTED` |
| Missing/inaccessible folder or volume, unverified canonical path, or changed registered identity | `ROOT_VERIFICATION_FAILED` |
| Overlap with guarded storage in either direction | `ROOT_STORAGE_OVERLAP` |
| Overlapping registration, physical alias, or same-path identity conflict | `ROOT_OVERLAP` |
| New registration at the 32-root limit | `SIZE_LIMIT_EXCEEDED` |
| Missing ID; disabled reindex; stale or ineligible reindex/state change | `ROOT_NOT_FOUND`; `ROOT_DISABLED`; `ROOT_STATE_CONFLICT` |
| Denied or revoked credential; owner context or unexpected service/store failure | `ACCESS_DENIED`; `SERVICE_UNAVAILABLE` |
| Startup recovery or known prewrite contention | Retryable `INDEX_BUSY` |

Use the same bounded settle gate for owner mutations and list snapshots, acquired
before authorization reads, verification or a writer lease. The dispatcher
registers each authenticated control frame with the gate when its first byte is
read, before consuming the rest of the frame. Once decoded, root requests retain
their position through authorization, handler settlement and reply preparation;
non-root requests release their reservation before authorization. A request that
cannot enter within its admission budget gets retryable `INDEX_BUSY`; cancellation
removes a waiting request, and only an acquired lease is released. The gate does
not include queries, the dashboard or indexing. Its order is the service-side
registration order of control frames, not send order: it cannot establish ordering
for a frame that has not yet started a server-side read. A successful list therefore
settles registered earlier frames but is not proof about an unobserved request.

Recheck the bound control credential and current root data in the same immediate
writer transaction. Enter only if at least 1.5 seconds remain in the request.
For `BEGIN IMMEDIATE`, disable SQLite's native busy wait and use the provider's
one-second retry timeout. Restore both settings after entry; background writers
are unchanged. This bounds contention retries, not the wall-clock time of
synchronous I/O.

The last request-cancellation check is before the first mutating DML. Once that
statement is admitted, let DML, triggers, readback and transaction settlement
drain without request cancellation. Separately latch commit entry so commit
errors, post-commit faults and release denial cannot produce a definitive failure
for a possibly committed write. The transport retains its timeout/stop/peer-loss
precedence and leases the slot and storage through drain.

Enable/disable preserves pause and otherwise returns to pending when enablement
changes. Unchanged enablement is a no-op. Enable to pending queues a reconciliation
marker atomically. Reindex queues or coalesces one marker, including one successor
during an active scan; it does not expedite the current policy's retry pacing or
report a start/completion time. Disable fences publication and read eligibility at
commit, retains metadata, cancels scans using the prior policy revision and cancels
jobs, and clears hashes, text and FTS. Remove cancels active scans for the root and
atomically cascades registrations, cached index records, jobs, runs, exclusions
and grants. Signal watch and dispatcher refresh after commit; in-flight native
work may take longer to drain. Keep health observations only for registered IDs.

## Alternatives and consequences

Do not treat config parsing as consent, introduce a preview API for unregistered
folders, or let the Desktop delete cache rows. Keeping cleanup atomic avoids a
new cache fence or migration for owner revocation. A large cleanup can occupy a
writer and one control slot after the deadline and delay indexing or shutdown.
This is logical cleanup and does not erase source files, SQLite free pages, WAL,
backups, snapshots or SSD copies.

Desktop uses short-lived verified sessions, explicit registration and separate
canonical-path consent to enable. Uncertain actions are never replayed; another
write requires a complete fresh paged list. Pages are settled independently and
cannot prove whether a reindex ran. Both Desktop controllers share an admission
gate in their composition so polling yields to owner mutations.

## Compatibility and evidence

No schema, v1 DTO, or MCP changes. Existing query fences see disabled state or
removed grants at release; they do not detect a disable/re-enable cycle. Policy,
index and cache revision fencing belongs with LFI-075/084/085. Validate with
synthetic Windows folders, foreground IPC, transaction and controller checks.
In one opt-in foreground run, disabling and removing each held the writer for
about two seconds (1,972 ms and 1,958 ms). Each store had 100,000 cached entries,
1.9 MB of synthetic text, and 17,500 rows each of job and scan history. Both
operations completed and another root received watch events and ran a scan
afterward. This measures settlement on one fixture, not a latency bound or
proof that another root can write during cleanup.

The WinUI picker, confirmations, accessibility, and actual window lifecycle
depend on #37. Installed owner credential provisioning and cross-user checks
remain open.
