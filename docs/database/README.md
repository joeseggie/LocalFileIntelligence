# Database schema snapshot

`schema.sql` is the executable snapshot of migrations 0001-0014 and the
runner-created ledger table, without ledger rows. Integration tests compare
normalized SQL for each object against the migrated database, including the ledger.
See [database-design.md](../database-design.md) for the data dictionary, invariants,
transaction rules, and future schema boundaries.

Storage migration `0001_initial_schema.sql` defines file contents, external-content
FTS5, and the eligibility guards on **both insert and update**. Migration
`0003_offline_content_invalidation.sql` extends root invalidation to offline roots
and purges their existing cached content on upgrade. Migration
`0004_fts_content_consistency.sql` rejects duplicate content inserts, changes to
content file IDs (including via rowid aliases), and in-place root reassignment of
file entries. `0005_root_digest_invalidation.sql` clears cached digests for disabled,
offline or access-denied roots, including any such digests from before the upgrade.
`0006_ntfs_change_time.sql` records the native file revision marker and clears
pre-upgrade digests because they cannot be matched to that marker.
`0007_scan_progress.sql` adds the scan policy/correlation binding, verified-end
marker, terminal reason, and bounded per-reason gap counts. It preserves legacy scan
history and leaves any running rows for explicit recovery by the next owner.
`0008_path_recheck_jobs.sql` adds private, active path recheck payloads, per-root
key uniqueness and automatic payload retirement. It preserves legacy jobs and
their leases and does not backfill path payloads.
`0009_root_reconciliation_pacing.sql` adds a partial index for unretired root
pacing outcomes without rewriting job rows.
`0010_tombstone_retention.sql` indexes tombstone age and file-bound job cascades.
`0011_root_cache_fence.sql` adds the cache fence, visible generation floor, and
partial cache-drain index. It extends both content-write guards to enforce the
fence and floor. Existing registrations remain current at floor zero.
`0012_ipc_authorization.sql` binds saved capabilities to a query or control
endpoint and adds credential generations. `0013_dashboard_status_indexes.sql`
adds a partial index for running scans without rewriting history.
`0014_owner_activity_indexes.sql` adds ordered partial indexes for incomplete/
failed scan candidates and failed job candidates without rewriting history.
None of the migrations starts indexing.
