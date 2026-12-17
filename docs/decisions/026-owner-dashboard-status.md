# ADR-026: Authenticated owner dashboard status

Status: implemented for the headless LFI-061 slice (#38). Extends
[ADR-023](023-versioned-ipc-contract.md), [ADR-024](024-ipc-identity-and-authorization.md)
and [ADR-025](025-ipc-negotiation-and-request-lifecycle.md).

## Decision

Serve `get_dashboard_status` only on authenticated owner control at IPC 1.1.
The existing credential checks at admission and reply release both apply. The
dashboard reports counts and health across registered roots, including roots
with omitted inventory. It sends root IDs, not names, paths, physical identifiers,
stored errors, or scan correlations. Query clients cannot use it, and query
`get_index_status` remains unwired. A future query status operation must compute
grant-scoped results rather than reuse the owner totals.

Return either a committed snapshot or a phase with an explicit unavailability
reason. Starting, migrating and recovering report `not_ready` without storage
work. A ready worker can report `busy`, `deadline` or `unreadable` without counts.
A benign stop returns `stopping` if a reply is still admissible; otherwise
the existing control transport closes without a substitute reply. Both are
transient for the dashboard. Fatal/stopped and existing service, handler and
authorization-store failures use redacted, non-retryable `SERVICE_UNAVAILABLE`
when a reply is permitted. Phase describes the worker's startup lifecycle,
not whether a runtime scan is active or whether watches cover every path.

The worker reads inventory, each root's latest scan, and active rows in one
guarded read-only SQLite snapshot. Migration 0013 adds the partial running-scan
index; active jobs use `jobs_ready`. At most 32 running scans and 1,024 rows of
each active job status are counted. The indexed queries read at most one extra
row to detect overflow, then reject the whole snapshot. Revisit the job bound
when adding producers. The in-process full health read retains terminal history
validation and lifetime job counts. The dashboard does not read old terminal
history, but inventory still scales with stored entries and can exhaust the
same three-second cooperative budget. Do not return false zero or partial counts
when a read fails. Cache keyed by `index_revision`, `policy_revision`,
`visible_generation_floor`, and `cache_state` is follow-up work; verify invalidation
for every inventory-affecting transition before adding it.

## Compatibility and client behavior

Keep the major-1 envelope, both handshakes, and the terminal-outcome latch
unchanged. Existing operations still negotiate at 1.0; only the dashboard needs
1.1. Public `IpcJson.WriteRequest` and `WriteResponse` now require 1.1 rather than
explicit 1.0, and public `WriteRejection` emits 1.1. Negotiated internal writers
still write at the selected pin, including 1.0.

The dashboard and `list_managed_roots` are read-only; any new control operation
defaults to mutation outcome protection. `CONTROL_TIMEOUT` retains its existing
non-retryable wire meaning. The dashboard reader treats it, a local deadline, and
a lost connection as transient *read* failures, not uncertain writes. It does
not retry or replay any mutation and does not fall back to another endpoint.

The Desktop headless controller opens and verifies a fresh connection per poll
and closes it before waiting. It does not keep a control slot, overlap attempts,
or send a worker command on hide/close. Use the normal 10-second cadence after a
valid snapshot or authenticated `not_ready`; retry other transient failures after
10, 20 and 30 seconds, then pause. Label any retained snapshot stale at its
original evaluation time. Clear counts for terminal failures and require manual
Refresh or reopen. Visibility resume resets transient polling and its retry
budget. A reader that throws `InvalidOperationException` or cancels without a
canceled attempt reports a terminal client-state error without exception details. Bind lifecycle
calls and notifications to the same serialized UI dispatcher. Notifications
check the current state when dequeued and invoke subscribers outside the
controller lock. If the dispatcher rejects work, the client-state error is
available in controller state, but it cannot be delivered through that dispatcher.

[ADR-029](029-owner-activity.md) adds a shared read slot and separate mutation
reservation. A timer poll skips contention without recording an attempt or
consuming a retry, and schedules the next poll one base interval later. First
load and Refresh instead wait up to two seconds for the slot, cancellably. If
it stays busy, show a local retry notice without recording a service attempt.
If the dashboard has just become visible again after transient failures,
schedule the next poll one base interval later even when that read is busy.

## Evidence and limits

Synthetic Windows tests exercise the real authenticated foreground dispatcher,
committed progress, release-time revocation, redaction, and continued indexing
after a headless client cancels and disconnects. The production dashboard reader
targets only the installed endpoint for the current Windows user. It fails
closed until supported owner-control credentials are provisioned (LFI-083).
The WinUI dashboard, labels from managed roots, and window/visibility wiring
remain follow-up work on #37's shell. Extend the Desktop namespace guard to XAML
namespace mappings when markup is added. No installed-service, cross-user or
actual window interaction is established by these tests.
