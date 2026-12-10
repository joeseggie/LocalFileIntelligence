# ADR-011: Watchers plus authoritative reconciliation

Status: Accepted baseline; implementation Phase 4.

Treat FileSystemWatcher as lossy hints. Normalize/debounce events into bounded durable
jobs and reconcile at startup, after downtime/overflow/reconnect, and periodically.
Use persisted scan generations and file/policy revisions.

Only successful complete scans sweep unseen records. Partial/inaccessible/offline
scans do not imply deletion. [ADR-022](022-stale-record-retirement.md) permits
bounded retirement of independently verified missing endpoints, not partial sweeps.
Retry finitely, recover leases after crashes, and discard
stale work. USN Journal may be a future optimization, not a correctness dependency.

[ADR-021](021-root-reconciliation-dispatch.md) specifies runtime dispatch, cadence,
retries and recovery without a root job lease.
