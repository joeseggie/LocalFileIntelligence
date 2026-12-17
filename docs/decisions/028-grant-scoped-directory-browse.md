# ADR-028: Grant-scoped directory browse

Status: implemented for the headless LFI-063 slice (part of #40). Extends
[ADR-023](023-versioned-ipc-contract.md), [ADR-024](024-ipc-identity-and-authorization.md)
and [ADR-025](025-ipc-negotiation-and-request-lifecycle.md). Builds on the
live bindings and visibility fences in [ADR-020](020-durable-path-rechecks.md)
and [ADR-022](022-stale-record-retirement.md).

## Decision

Wire `list_index_roots` (`includeDisabled=false`), `list_directory`,
`get_directory_tree`, and `get_file_metadata` on authenticated query only, at
IPC 1.0 and later in major 1. The picker intersects enabled grants at admission with
enabled registrations at the read and uses admitted content permission. It
reports stored status even for offline roots. It does not open directories.
The six other query operations and `includeDisabled=true` stay unwired.

Application resolves grants, eligible roots and indexed paths or IDs, applies
exclusions and the generation floor to visible entries, and owns paging, tree
traversal, and freshness. A directory matched by an exact exclusion may appear
in a verified path only as a traversal-only component; it is never returned as
entry metadata or a tree node. This also applies when that directory has no
stored row. An explicit browse base may name that exact rule path to reach its
eligible children; a missing or unverifiable base is `FILE_NOT_FOUND`. This
validates the caller-supplied path but does not return the excluded directory's
metadata. Recursive exclusions and other missing ancestors cannot be traversed.
A browsable registration is enabled,
outside storage, not cache-fenced, and pending, scanning, ready or paused.
`""` means the root; other paths are validated and matched by the index's
normalized key. Reject invalid syntax after the admission grant and disabled
checks but before reading the index. Replies use indexed canonical spelling and
root-relative paths. Do not disclose a stored digest even with content consent.

The service proves the stored binding and walks fresh parent-relative handles
under its own identity. Each lookup uses a single exact name filter on a fresh
parent handle; the reported long name and type must match. Visible entries and
stored traversal-only components must also match their stored file ID. A
traversal-only component with no usable row identity is permitted only for an
exactly excluded directory: its normalized long-name match must be unique, its
opened handle must retain the queried identity, and it must pass the same
directory, volume, reparse, and case-sensitivity checks. The visible descendant
still requires its stored identity. Directories require list/traverse access
and files require read-attributes.
Reject reparse, offline or recall attributes, delete-pending objects,
case-sensitive directories, alias-only matches, and missing identities. A
literal long name containing `~` is valid. Do not list the live children as a
fallback, read file bytes, schedule reconciliation, or retire entries on a miss.
A stale or inaccessible descendant is omitted, with its tree branch if any.
Reject a probe result that claims success without verifying the full chain, or
that claims a missing component outside that chain.

No SQLite snapshot spans native work or pipe I/O. After native handles close,
read the root binding, eligibility, policy and generation floor again. Recheck
the bounded set of visible base/descendant IDs for the same path, type and
non-null identity; require the same entry revision for metadata. Exact-excluded
traversal components must still match the exact rule; a stored component must
retain its row and identity, and a component that had no row must remain absent.
If a descendant is no longer visible, omit it and mark the reply incomplete.
Withhold on a lost base, an invalidated root, or an unreadable fence. Keep the
existing credential and reply-scope check after encoding. These are point-in-time
checks, not an atomic SQLite/filesystem snapshot or a way to recall a released reply.

## Limits and failure scopes

Page in `path_key` order using bounded seeks on `entries_by_parent_path_key`.
For list pages, apply type/extension/exclusion/generation filters and the
matching-candidate offset in the indexed query, so preceding rows are not
decoded into application objects on each page. A separate bounded raw-window
summary preserves the 16,384-candidate ceiling and below-floor busy result;
offsets still count every matching row, including entries later found
unavailable during native verification.
Use v1's 25 default and 100 maximum page sizes and 10,000 maximum offset.
Extensions are case-insensitive literals and match only files. Offsets count
matching candidates, including unavailable rows that were consumed, but exclude
a candidate deferred by size fitting. An advancing page may end at 10,000;
a fitting and exhausted page at 10,000 is legal. `expectedIndexRevision` is a
strict check at the first page snapshot only. Do not compare the root's
`index_revision` again: even a seen-only write can advance it.

Trees omit the base and walk breadth first in full UTF-8 `path_key` order at
each level (depth 1-8, count 1-1,000). Check for eligible lookahead at depth and
count boundaries. Hidden children alone do not set `truncated`. Work and byte
limits can return a rechecked prefix, and unavailable descendants make the
result incomplete. Bound raw candidates to 16,384 and native work to 1,000
entry probes plus the base and 16,384 path components. Buffer at most 262,144
UTF-16 path code units and bound the combined structured and escaped copies of
the result to 248 KiB. Fit a prefix, never shorten a path. The eventual MCP
adapter must also enforce its full wrapped-response limit.

| Condition | Result | Reply scope |
| --- | --- | --- |
| Root picker | Only admitted disclosures; release-time grant loss, disable, or content downgrade makes the reply `INDEX_BUSY` | Aggregate over precisely the disclosed IDs and content bits |
| Ungranted root, invalid relative syntax | `ROOT_NOT_FOUND`, `PATH_OUTSIDE_ROOT` | None |
| Admitted disabled root | `ROOT_DISABLED` | Root |
| Explicit root offline, denied, cache-fenced or unverified | `SERVICE_UNAVAILABLE` | Root |
| Missing, hidden or unverified base | `FILE_NOT_FOUND` | Root |
| Unknown, ungranted, disabled, hidden or unverified entry ID | `FILE_NOT_FOUND` | File if an admitted enabled root was resolved; otherwise none |
| Strict revision mismatch, transient policy/floor change, store contention or work deadline | Retryable `INDEX_BUSY`; a tree can keep a verified prefix | Root or File when known; otherwise none |
| Stable filter/exclusion scan hits the raw cap; no legal page continuation or atomic result fits | Non-retryable `SIZE_LIMIT_EXCEEDED` | Root or File |
| Native path-component cap is exhausted | Non-retryable `SIZE_LIMIT_EXCEEDED`; a tree can keep a rechecked, truncated prefix | Root or File |
| Non-contention store read or row decode fails | Non-retryable `SERVICE_UNAVAILABLE` with redacted `handler_failed` diagnostics | None |
| Unwired operation or unsupported picker variant | Non-retryable `SERVICE_UNAVAILABLE` | None |

If below-floor rows that would otherwise match contribute to raw-cap
exhaustion, report `INDEX_BUSY`, not a stable size limit. Neither kind of
exhaustion proves an empty directory. Use `partial` for a page that omits an
otherwise eligible descendant. An empty complete reply may mean indexing has
not yet reached that directory when the root is pending or scanning.

Native work shares two process-wide permits, with no waiting queue. A handler
uses up to five seconds of the ten-second query deadline, and stops tree probes
earlier to leave time for freshness checks. Saturation is retryable; root
summaries bypass native permits. A synchronous Windows call can outlive
cancellation or stop. The probe keeps its handles and permit until it returns;
it has no SQLite or pipe access, and its late result is discarded. Observe
abandoned faults with redacted diagnostics while active. This bounds concurrent
abandonment, not the duration of a blocked filesystem call.

## Compatibility and client behavior

No migration, DTO or protocol version change. No new grants, owner controls, or
changes to the Phase 8 MCP surface. Do not use the owner dashboard to retrieve
query roots or compute browse results. Serving bare SQLite inventory would leak
stale names and lose access checks; having Desktop enumerate would bypass service
authorization. A release-time root-wide revision fence would reject unrelated
index writes and does not replace the per-entry checks.

Desktop uses a typed Infrastructure reader; its public constructor targets the
installed query endpoint only. Trusted foreground composition stays internal to
the test fixture. The headless explorer uses best-effort offsets, which can repeat
or omit rows as the index changes. It exposes the revision change and a refresh from zero
without clearing a page merely because indexing continued. It cancels and drains
each client before running the latest action, discards late results, and consults
root status at most once after an empty or ambiguous reply. It distinguishes
unprovisioned, offline, busy and disconnected states and does not fall back to
local I/O or replay requests automatically. The explorer normalizes extension
selections to lowercase, distinct literals and sends no extension filter for an
empty selection. Invalid or excess filters leave the current projection intact
and report a local filter error without a request. Switching between page and
tree discards the other projection, so Continue in a tree does nothing. An
unexpected non-fatal read fault reports a local client error and does not stall
later actions.

## Evidence and remaining work

Use synthetic foreground pipe and indexed filesystem fixtures for grant races,
native verification, deadlines, paging, redaction and headless interactions.
Rendered WinUI, accessibility and lifecycle checks remain on #37's shell.
Installed provisioning remains LFI-083. This slice is not evidence of installed
service identity, privileged ACL behavior, or a completed Phase 6 gate.
