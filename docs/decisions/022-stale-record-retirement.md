# ADR-022: Verified stale-record retirement

Status: LFI-045 ([#31](https://github.com/joeseggie/LocalFileIntelligence/issues/31)).
Amends [ADR-011](011-reconciliation.md) and [ADR-020](020-durable-path-rechecks.md).

## Decision

A watcher event schedules work; it does not prove anything about the filesystem.
For a known missing endpoint, require a clean named-query miss on the verified
NTFS parent, confirmed with the stored long spelling on a fresh handle. Reverify
the registration and ancestor bindings. Ambiguous names, failed opens after a
match, unsafe entries and access or I/O failures do not prove absence.

Commit retirement with the current lease, policy, generation, entry revision and
ancestor identities. A directory retirement checks at most 129 descendant keys
before filtering; if more than 128 exist or eligible cached text exceeds
4,194,304 UTF-16 units, make no changes and request reconciliation. Never retire
excluded rows. A verified duplicate of a retained tombstone changes no inventory.
For a first missing ancestor, require a matching directory tombstone above the
key, verified ancestors above that tombstone, and no remaining live rows at or
below the key. Unseen keys and inconclusive lookups still need a root marker.
Treat both rename endpoints independently; never transfer content or a digest
to the destination. Revision and tombstone triggers remove text and FTS terms
in the retirement transaction.

Only a verified complete scan can sweep unseen rows. A marker-only design would
retain even small, provably missing paths during recurring coverage gaps.
File-only retirement would not address recursive delete/rename; multi-batch
retirement under one old proof could race recreation and expose mixed subtree
state. Oversized or missed deletes on a persistently gapped root remain a
convergence limitation (LFI-094).

Retain tombstones for seven days, then let the dispatcher prune in bounded
database-only batches. No purge job or source-file mutation is needed.
Logical invalidation is not secure erasure; WAL and backup policy is LFI-092.

## Compatibility and validation

Migrations are additive and preserve the existing checksum ledger. There are
no CLI, IPC or MCP changes. Verify SQLite triggers and actual FTS matches,
stale leases and rollback, and foreground synthetic deletion and rename on
fixed NTFS; schema checks alone cannot establish the native proof.
