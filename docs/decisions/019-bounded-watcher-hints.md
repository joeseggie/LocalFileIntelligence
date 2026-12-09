# ADR-019: Bounded watcher hints and root reconciliation

Status: Implemented in LFI-041 ([#27](https://github.com/joeseggie/LocalFileIntelligence/issues/27)).
Extends [ADR-018](018-verified-windows-root-watches.md) and [ADR-011](011-reconciliation.md).
Extended by [ADR-020](020-durable-path-rechecks.md) for targeted durable file work.

## Context and decision

Keep the recursive notification read on the verified root handle. The adapter
copies one structurally valid completion before rearming the native buffer and
delivers its records in order. Raw names cross the adapter boundary only for
synchronous in-process normalization. No child is opened, no notification
authorizes access or deletion, and neither names nor keys go to diagnostics,
storage, IPC, or MCP. Enrollment and native cancellation/drain are unchanged.

Require current exclusion rules before attaching a watch or accepting ordinary
hints. A policy change discards pending keys, marks a coverage gap, and reloads
the rules without reopening an otherwise healthy watch. A first attachment
delayed by policy admission also marks a gap on recovery. Unknown or stale
rules are not empty rules. Each attachment owns a distinct inbox, closed before
the watch drains so late notifications cannot join a newer attachment. A
successful arm without an inherited gap clears the pre-arm storage retry
budget, even when a new hint arrived during the arm.

Validate Windows root-relative paths and match exclusions before charging the
pending-work budget. Recursively excluded endpoints do not contribute work.
Exact exclusions drop `Changed`, but create/delete/rename can affect descendants
and request a root recheck. An attribute-only change to an exact-excluded
directory may omit descendant notifications; LFI-044 reconciliation covers that
limitation. Treat a short-alias-shaped component (`~` followed by a digit in
an 8.3-shaped name) as ambiguous only within the shortest matching recursive
prefix or the exact match, not in descendants of the excluded prefix. No alias
is resolved.
A supported, unambiguous final-component named stream can only recheck its
validated base path as a change; the stream is never opened or indexed. A
stream on a one-character root entry is rejected because the spelling (for
example `a:Zone.Identifier`) can mean a drive-relative path. Driver delivery
of stream records under the current filters is not assumed.

Normalize each eligible endpoint as a hint to recheck the entry or its subtree,
not as evidence of its last observed state. Old/new names are coalesced by key
within a window; retaining paired halves across reads would not improve the
root-level schedule. A dirty bit alone would lose the observable normalized
endpoint set. Each slot is limited to 32 keys and 32,768 UTF-16 units. Ordinary
hints are due after 500 ms of quiet or two seconds after the first hint,
whichever comes first. Hints that arrive after a batch is due but before
capture can join it without further delay. A coverage gap clears the pending
keys and is due without debounce, subject to normal admission and pacing.
Native overflow is still coverage loss even if excluded-subtree churn fills
the native buffer. Managed saturation is a separate, rate-limited
informational event. The worker still counts malformed names, without
allocating keys, while a gap or missing policy prevents admission.
An emitted notice includes extra occurrences from its own batch and
previously suppressed repeats in `suppressed_count`.

## Consequences and compatibility

The worker consumes the sorted recheck batch in memory and persists only the
existing root-level `reconcile` request after live binding, permission, and
transactional policy checks. This is an interim departure from ADR-011's
durable normalized work: the existing job schema cannot address a new or
removed name by path. A single save or an exact-excluded log rotation can
mean a whole-root scan once dispatch exists. A busy root can repeat admission,
a fresh probe, and a deduplicated write every five seconds after success.
Do not skip a flush based on a previous acknowledgment: the dispatcher can
consume the row in between. See [ADR-021](021-root-reconciliation-dispatch.md).

Targeted durable path jobs belong with LFI-042 and require a separate ADR and
migration review. `ReadDirectoryChangesExW` attribute data could improve
file/directory classification later, but would not authorize descendant reads.
Shutdown discards unsent hints, including those delayed by pacing or retry;
startup and LFI-044 reconciliation remain necessary for convergence. This
slice does not dispatch jobs, change inventory, or alter the database schema,
CLI, IPC, or MCP contracts.

## Validation

Use synthetic completions and a monotonic test clock for ordering, exclusions,
capacity, policy changes, debounce cancellation, and guarded scheduling.
Use disposable fixed-NTFS fixtures for real notifications, native rearm/drain,
and root job persistence without inventory changes. Inject native loss without
an ordinary change to verify that loss itself queues a request. No installed
service or real-folder validation is implied.
