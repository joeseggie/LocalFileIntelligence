# Database schema snapshot

`schema.sql` is the executable Phase 1 snapshot of migrations 0001-0004 and the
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
file entries. None of the migrations starts indexing.
