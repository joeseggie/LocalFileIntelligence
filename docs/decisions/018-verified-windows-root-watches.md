# ADR-018: Verified Windows root watches

Status: Implemented in LFI-040 ([#26](https://github.com/joeseggie/LocalFileIntelligence/issues/26)).
Extended by [ADR-019](019-bounded-watcher-hints.md).
Extends [ADR-009](009-selected-folders.md) and [ADR-011](011-reconciliation.md).

## Context and decision

Verification must bind to the directory that supplies notifications. Checking a
path and then starting `System.IO.FileSystemWatcher` would reopen that path,
leaving a race with replacement or a reparse point. Instead use
`ReadDirectoryChangesW` on the actual overlapped handle opened relative to the
verified parent chain. Keep existing enrollment and scan share modes. The watch
leaf shares delete and is rechecked for live path, identity, attributes, and
delete-pending state. Release ancestor pins after binding. Use a fresh verified
open to confirm current list access before scheduling and periodically while
healthy.

A single worker coordinator owns up to 32 slots, including drains, and checks
persisted enabled state and storage overlap. LFI-040 delivered only action flags
and failure signals. ADR-019 permits transient normalization inside the worker,
but notification names are never opened, logged, or persisted. On revocation or
interruption, invalidate the old signal generation, request native cancellation,
and wait for completion before reusing the slot. Normal shutdown drains before
releasing the database lease.

Overflow and known attachment or rearm gaps can add a due-now root `reconcile`
request to the existing leased job table. Transactional eligibility and policy
checks do not depend on watcher refresh timing. An enabled `error` root can
receive this typed root-only request without changing general job admission.
The dedupe transaction acknowledges only queued work, retains the loss on a
running match, and rolls back stale-job retirement when admission fails. An
observed policy revision change marks a new coverage gap without reopening the
same verified enrollment.

## Consequences and compatibility

Delete sharing avoids pinning the leaf against ordinary moves and deletes, but
does not guarantee ancestor renames or orderly eject. Revalidation and bounded
retries detect loss cooperatively; a blocked driver may delay stop and cause
`HOST_STOP_TIMEOUT`. The worker retains native resources until completion or
process exit, rather than detaching probes or freeing active buffers. Temporary
SQLite contention, including a root-local storage wait reaching its deadline,
gates arms and writes without immediately interrupting healthy watches. An unsafe
or persistently unavailable snapshot suspends them. A sweep deadline defers the
remaining checks without invalidating previously armed watches.

No schema, migration, configuration, CLI, IPC, or MCP contract changes. The worker
adds redacted JSONL observations and may persist queued work. Repeated notices are
rate-limited, but changed watch transitions and native cancellation failures are
reported immediately. Inventory still comes from verified scans. The serial
startup pass can leave a scan-to-watch gap. ADR-019 covers LFI-041 normalization;
[ADR-021](021-root-reconciliation-dispatch.md) specifies first-arm catch-up, dispatch
and a durable successor for later losses.

## Validation

Use synthetic Windows NTFS fixtures for verified binding, nested notifications,
disable/removal, replacement/deletion, and cooperative stop. Inject overflow,
disconnect and storage faults to test coalescing, isolation, revocation and drain
ownership without flooding a native buffer or touching owner data. Physical
device loss, installed-service identity and shutdown remain separate approved
Windows VM checks. Watcher tests alone do not prove convergence; ADR-021 covers
the foreground synthetic convergence tests.
