# ADR-021: Dispatch authoritative root reconciliation

Status: LFI-044 (#30). Extends ADR-011, ADR-018, ADR-019 and ADR-020.

## Decision

The startup pass still recovers and scans serially. Rather than opening watches
before startup recovery, the first verified watch arm requests a catch-up
generation: the startup walk does not cover the interval before the arm.
Rearm, overflow, policy changes and inconclusive path work use the same guarded
root marker. Periodic admission is per root, 30 minutes after the last committed
finish, including roots without a watch. There is no catch-up batch for missed
intervals.

Consume the exact queued, path-free `root-reconcile` marker and start a scan
generation in one short transaction. A consumed marker is dispatch history, not
proof of a successful scan. The scan run owns execution; a newer loss can leave
one durable queued successor. Do not hold a long job lease across a walk: a quick
restart can recover the interrupted scan immediately and never waits for a root
lease to expire. Path leases and their recovery are unchanged.

Track each active scan by root and policy revision. A committed root policy change
cancels scans using an older revision; removal cancels all scans for that root.
Startup and reconciliation use the same cancellation source, while service shutdown
remains an independent cancellation. Let the scan runner settle cancellation before
the serial dispatcher proceeds to another root.

Check current eligibility and storage overlap, probe the verified enrollment before
dispatch, and independently verify it and its policy while walking. Enabled `error`
roots admit only root work. Ordinary failed preflights do not change committed root
status. [ADR-022](022-stale-record-retirement.md) adds an exception for proven loss
of the enrolled binding: fence the cache and defer dispatch without sweeping. A
terminal preflight can also degrade in-process health. Only
the existing verified-completion transaction may sweep, with current generation,
policy, durable counts and gap-free exhaustion. Hash coverage is separate. No
source file is changed or deleted.

Use a single dispatcher. Order roots by effective due time and ID; after each
root turn give due file rechecks up to 60 seconds or 32 jobs. Strict alternation
would give paths only one job between full walks; draining the path queue first
could starve roots. Watch admission continues independently. Use cooperative
ten-minute walk and ten-second per-file hash budgets. Shared UTC timestamps are
used for persistence; periodic waiting and execution budgets use monotonic time.
Review boot and runtime recovery holds after 30 seconds, and recover only after
the previous scan owner has drained.

Persist the charged attempts and deadlines for transient retries. Pace terminal
and coverage-only outcomes under the same policy, without discarding later
requests. Verified completion retires earlier settled floors in dispatch order,
including expired floors, so a UTC rollback neither hides a newer failure nor
revives retired pacing. Pacing lookups and retirement seek a partial index
of unretired outcomes for that root and policy rather than scanning job history.
A verified rearm can expedite one attempt only across
a continuously active unavailability floor, not through a denial or a queued retry. The
independent native verification still applies. A missing enrolled folder at
preflight shares the unavailable retry policy; a replaced binding does not.

## Consequences and compatibility

The first-arm catch-up may repeat startup I/O; arming earlier is a possible
follow-up, not a reason to assume coverage now. Persistent gaps, including
unpruned reparse entries and placeholders, prevent sweeping. Neither serial
delivery nor the interval guarantees completion latency. Convergence evidence
applies to roots that finish within budget; LFI-094 tracks no-change throughput
and deadline duty cycle separately. The active queue
remains bounded, but periodic scans alone can add up to about 560,640 job rows
and as many scans a year at 32 roots. Seen-state writes and root revision changes
also occur on unchanged trees. Bound history costs before polling consumers;
evaluate revision churn before relying on Phase 8 pagination.

The worker's schema adds the pacing index in migration 0009 without rewriting
job history. No configuration, CLI, IPC or MCP changes. Runtime outcomes are
redacted local diagnostics, separate from startup stdout. A complete disposition
table and status semantics are in the technical specification and database design.

## Validation

Use synthetic fixed-NTFS foreground tests for converging file and directory
changes after missed hints and downtime, verified reconnect and overflow.
Test cancellation, clock and crash recovery, stale policy, root replacement and
incomplete coverage without sweeping prior rows. Exercise ordering, bounded
retry, pacing, status and redaction with a test clock and migrated SQLite.
These checks do not establish live SCM, identity or physical disconnect behavior.
