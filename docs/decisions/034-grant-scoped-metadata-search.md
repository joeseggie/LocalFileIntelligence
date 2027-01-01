# ADR-034: Grant-scoped metadata search

Status: implemented for the service-side LFI-076 slice (#51). Extends
[ADR-023](023-versioned-ipc-contract.md) and [ADR-024](024-ipc-identity-and-authorization.md).
Supersedes [ADR-028](028-grant-scoped-directory-browse.md)'s unwired statement
for `search_files` only. Full-text search and ranking remain governed by
[ADR-033](033-grant-scoped-content-search.md).

## Decision

Enable the existing `search_files` operation on authenticated query IPC 1.0
and later in major 1. No new minor, fields, schema, permissions, or MCP tools.
An older worker that recognizes the request but has no handler returns
non-retryable `SERVICE_UNAVAILABLE`. It does not fall back to owner controls,
directory enumeration, or another data source.

In a short read snapshot intersect the admission and current metadata grants.
An explicit request fails as a whole: conceal unknown or ungranted roots first
(`ROOT_NOT_FOUND`), then deny admitted disabled roots (`ROOT_DISABLED`), then
known unavailable roots (`SERVICE_UNAVAILABLE`). Implicit scope selects enabled
grants only. Disabled roots are omitted silently. Known unavailable enabled
roots contribute to the revision and set `partial` but do not supply candidates.
Check `expectedIndexRevision`, if supplied, against the checked sum of selected
root revisions in this snapshot. Mismatch is retryable `INDEX_BUSY`; zero scope
returns a complete, exhausted page at revision 0 after that check.

Split on whitespace and NUL, convert `/` to `\`, and apply the invariant casing
used by `path_key`. Require all distinct normalized terms, in any order, as
literal substrings of the full root-relative path (including the filename).
Terms can match in ancestor directory names, `%` and `_` are literal, and
there is no FTS, wildcard, Unicode normalization, diacritic folding or
sharp-S-to-`SS` expansion. Zero effective terms never match all rows. Reject
over 32 distinct terms after scope and revision checks. Dotted extension
filters are case-insensitive, deduplicate after folding, and exclude directories.
Metadata matching depends on no content, digests, file bytes, or content grants.

Filter tombstones, excluded rows, exact/recursive exclusions and each root's
visibility floor before the candidate window. Take a bounded ordered page in
`(path_key, id)` order with an indexed lookahead. Offsets count matching
candidates, including a consumed unavailable candidate, but not a deferred
candidate. Do not verify skipped candidates or the unconsumed lookahead.
Verify selected usable roots even for no-hit pages and open each candidate's
whole indexed chain through the shared metadata-only Windows verifier. Retain
ADR-028's traversal-only treatment of exactly excluded ancestors. No SQLite
snapshot spans native verification or pipe I/O.

In a fresh snapshot recheck relevant grants, root binding, eligibility,
policy and floor. For every published row reread and compare the full indexed
chain and leaf revision; do not reject ordinary unrelated index revision churn.
A lost contributing root/invalidated scope withholds the page. Omit an
unavailable consumed candidate and set `partial`, even when no row is emitted.
The flag and continuation can reveal that an indexed candidate in an enabled
metadata-authorized root was omitted (including because an ancestor row was
missing or no longer visible), not the candidate's name, path, or identity.
Recursive exclusions and directly excluded candidates are filtered before
offsets and do not cause that signal. The dispatcher's post-encode check covers
every root that affects the result, revision, or paging, using metadata scope only.

## Limits and client behavior

- v1 defaults to 25 results, supports up to 100, and caps offsets at 10,000.
  Fit a prefix within the work and 248 KiB encoded-copy budgets. Resume at the
  first deferred candidate. A fully consumed and exhausted page at 10,000 is
  legal. A non-advancing continuation or atomic result that cannot fit returns
  `SIZE_LIMIT_EXCEEDED`, not false exhaustion.
- Per request: up to 100 candidate and 32 root-binding probes, 16,384 native
  path components, and 262,144 retained UTF-16 path code units for prepared
  chains. A parameterized substring scan has no row-count ceiling; interrupt
  SQLite and check VM progress under the worker budget (normally five seconds
  inside ten-second IPC). The two native verification permits remain shared
  with browse and content. Busy readers, native/admission contention, and work
  deadlines are retryable `INDEX_BUSY`.
- One admitted metadata search, without a wait queue, holds at most one
  reader lease at a time. Together with up to two content searches this can
  use three of four reader leases for search snapshots; other operations can
  queue behind one another. No lease is reserved. Revisit the conservative
  Phase 7 admission limit only with Phase 8 concurrency evidence.
- Desktop uses best-effort offsets and points out changed revisions. It can
  restart from zero or retry a busy request explicitly. Editing criteria clears
  the previous page and its continuation even while a root refresh completes.
  Closing the client cancels its pipe; a replacement can see Busy until the old
  handler drains.
  The revision is not a grant fingerprint or a guarantee of a stable result
  set across pages. Non-Desktop clients can pin `expectedIndexRevision`.
- Diagnostics are redacted operational data only. Do not log query, filter
  values, paths, names, excerpts, credentials or native error text.

Synthetic snapshots and foreground NTFS/pipe tests cover pagination, policy,
unavailable roots and their revision contribution, revocation, contention,
cancellation, and metadata-only grants. They do not establish installed
credential provisioning, the Phase 7 extraction gate, or the documented
100,000-file latency target.
