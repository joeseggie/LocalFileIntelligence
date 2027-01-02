# ADR-031: Owner settings and verified exclusions

Status: LFI-066 (#43). Extends ADR-024 through ADR-027; supersedes ADR-023's
exclusion-edit deferral and ADR-021's fixed periodic interval.

## Decision

Allow only authenticated owner control to read and save the local reconciliation
interval and per-root exclusions. The interval defaults to 30 minutes and accepts
30-120 whole minutes. Store a versioned, revision-checked JSON value in the service's
existing `settings` table. Contention or an unavailable read retains the last
valid cadence, if any. Without one, or when the value is malformed or unsupported,
use a degraded 120-minute cadence without claiming a valid saved setting. A
settings change preserves a root's existing UTC and elapsed-time anchors if no
scan has finished. A confirmed reset repairs only a known malformed v1 setting,
never an unknown or newer schema. Retry floors and already queued work do not change.

| Registered binding | Add/change a rule | Pure removal/clear |
| --- | --- | --- |
| Verified, not overlapping service storage | Verify named components only, even before first enable or while paused. Do not change root state. | No filesystem access; require explicit expansion confirmation. |
| Offline, denied, replaced, unsafe or overlapping storage | Reject; do not rebind. | No filesystem access; require explicit expansion confirmation. No marker for known ineligible/overlapping roots. |
| Missing root or stale write revision | Reject. | Reject. |

This narrow disabled-root exception allows an explicit owner to verify metadata
for specified names before enabling; it permits no enumeration of unrelated
names, content reads, hydration or watch/scan admission by the verifier. Require
unique on-disk long-name matches through the leaf, using the index's invariant
key, without guessing aliases or Unicode equivalence. An opaque leaf can be
excluded using only its name record. Save and return the verified spelling.
If another named query needs a fresh root handle, apply the same binding and
delete-pending checks; a failure is reported for the root, not for a rule.
An enabled root that is temporarily unverified can resume under its *saved*
rules; no failed draft protects a name. Keep a root disabled before editing
when separate root controls are available and that protection is needed.

Perform named verification before acquiring the writer and keep verification
pins through commit. Native named lookups occupy the handler's thread during
their five-second cooperative budget; at most two control slots can do this
concurrently. No extra thread or queue is used, and cancellation cannot interrupt
an in-progress native call. Recheck the bound control credential, registration
and revision in the writer transaction. Removal or recursive-to-exact edits
need explicit confirmation checked against current rules. Commit the new policy,
revision, marks, digest/text/FTS invalidation, stale path-job cancellation and
eligible reconciliation marker together. Cancellation before commit rolls back;
let an entered commit settle. Mark actual writes as committed before reply
processing; a lost reply requires reloading affected state, not replay.
The client also requires a settings save reply that matches the requested value
and revision rules before adopting it. Storage faults return redacted
`SERVICE_UNAVAILABLE` and use the correlated `settings_storage_failed` diagnostic
when the settings reply is released.

Effective policy edits create fresh demand (prior-policy floors do not transfer).
Paused or disabled roots can catch up when eligible: a terminal scan under an
older policy makes the next turn immediately due, including after re-enable.
Keep existing eligibility, verified preflight, pacing and sweep guards and
coalesce pending first-attachment demand with pending policy work.

## Compatibility, limits and evidence

IPC 1.2 adds four owner operations; existing 1.0/1.1 wire shapes, negotiated
pins and query operations remain unchanged. The public non-negotiated request
decoder now enforces each operation's introducing minor, including minor 1 for
`get_dashboard_status`. Public writers require/emit `Current`; negotiated writers
use their selected minor.
An optional fixed reason and bounded input-rule index is carried only by the
new exclusion write's rule failure. Saved snapshots use ordinal normalized-key
order regardless of whether the result is a read, an edit or a no-op. The MCP
schemas and SQLite schema do not change. Desktop uses only IPC. The LFI-060 page
must disable and guard load/save commands and draft inputs while
`SettingsController.State.Busy` is true; overlapping controller calls are
rejected rather than queued. The rendered page, accessibility checks and XAML
boundary guard depend on LFI-060. Production credential provisioning remains
deferred.

Rules retain their existing count and path limits plus the encoded request
budget. Named lookups have a cooperative time/work cap. Bound one atomic edit
to 50,000 live rows that actually change exclusion status. Skip candidate ranges
that are recursively excluded by both the old and new policies. For larger
edits, use smaller independent changes only if they preserve the intended
policy; single oversized changes are not supported. This does not guarantee
latency under contention, with many unchanged rows in a changed range, or for
large stored text.

The opt-in Release fixture used fixed NTFS and 50,003 synthetic indexed rows
with short stored text. `EXPLAIN QUERY PLAN` used the `(root_id, path_key)` index
for both owner transition point and subtree queries. One run took 1,240.1 ms
to verify and add a recursive exclusion affecting 50,000 rows, 654.1 ms for
confirmed removal resetting those rows, and 1,244.6 ms for the separate
50,001-row unseen sweep. The cap-plus-one tests verify that rejected edits
leave rules, rows and queue unchanged. These measurements and same-user
foreground pipe tests do not prove installed identity enforcement or rendered
WinUI interaction.

The foreground mutation-fencing tests advance the server's test clock after
authorization reaches the selected checkpoint, then expire the terminal-reply
grace only after the client reads `CONTROL_TIMEOUT`. This keeps deadline and
before/after-commit assertions independent of runner scheduling without changing
the production best-effort reply window.
