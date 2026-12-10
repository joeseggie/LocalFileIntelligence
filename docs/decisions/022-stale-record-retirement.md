# ADR-022: Verified stale-record retirement

Status: LFI-045 ([#31](https://github.com/joeseggie/LocalFileIntelligence/issues/31)).
Amends [ADR-011](011-reconciliation.md), [ADR-020](020-durable-path-rechecks.md),
and [ADR-021](021-root-reconciliation-dispatch.md).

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

Unregistration remains an atomic database cascade. Physical loss instead requires
typed proof of a missing or replaced directory on the matching, present fixed NTFS
volume. Verify it at runtime preflight or after a matching walk failure. Generic
unavailability, denial, unsafe ancestry, and legacy diagnoses are not proof.
Commit against the current registration, policy, generation, and marker or run.
This changes status to `error` and persists a cache fence without sweeping or
advancing the last successful scan. If the fence update fails, the scan finish
rolls back; a terminal write retry must preserve the binding-loss proof. A
replacement is never adopted.

The committed `pending` fence hides inventory, rejects file/content work, and
cancels path slots. Root markers retain their retry history and wait for the drain.
Clearing an entire root in the fence transaction would hold the writer for an
unbounded amount of FTS work; hiding alone would leave cached content indefinitely.
Instead the dispatcher advances bounded, restartable database-only batches, including
on disabled roots. It rotates pending roots, giving ordinary dispatch a turn
between batches without an idle wait after a successful batch. The drain retains
metadata and exclusions, advances affected revisions, and clears cached digests,
extracted text, and FTS terms. Pause and disable do not clear the fence.
Unregistration does not wait for maintenance.

Once `invalidated`, the original binding can reopen on a newer, reverified
generation. Accept complete coverage or a native end with only expected gaps
and revalidated binding, policy, context, and durable progress. The latter is
still incomplete, does not mark verified coverage, and never sweeps. Atomically
set the visible generation floor so unobserved older rows stay hidden; later
verified observations can restore them by ID. Failures, degrading gaps, and
cancelled or interrupted attempts do not reopen the root. This is a gate for new
reads, not a shared NTFS/SQLite snapshot. Future serving code must also check live
access, grants, and revisions.

Retain tombstones for seven days, then let the dispatcher prune in bounded
database-only batches. File-bound jobs share the 256-row budget with tombstones;
drain job history before deleting a tombstone to avoid an unbounded cascade.
No purge job or source-file mutation is needed.
Logical invalidation is not secure erasure; WAL and backup policy is LFI-092.

## Compatibility and validation

Migrations 0010 and 0011 upgrade 0009 without rewriting prior migrations or the
checksum ledger. Existing roots start with cache state `current` and floor zero;
legacy errors must be re-probed. Read-only installation validation still accepts
known, checksummed schema prefixes without migrating them. There are no CLI, IPC
or MCP changes. Verify
SQLite triggers and actual FTS matches, stale leases and rollback, batch restart,
and foreground synthetic deletion, rename, and binding loss on fixed NTFS.
Schema checks alone cannot establish native proof or live access controls.
