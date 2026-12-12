# ADR-023: Versioned internal IPC contract

Status: LFI-050 (#32). Extends ADR-006 and preserves the boundary in ADR-013.

## Context and decision

Desktop and MCP will share one service without opening its database or trusting
the owner's SID alone. Establish the v1.0 wire contract before either pipe
implementation has callers. [The IPC specification](../ipc-contracts.md) defines
the envelopes, operations, authentication prerequisites, limits and failure codes.
This issue ships only BCL DTOs and a JSON codec, not listeners, authentication,
credential provisioning, dispatch, or changes to the public MCP schemas.

Use a numeric `{major,minor}` object rather than a dotted string: neither parsing
nor compatibility depends on formatting or culture. A correlated, minimal
version-mismatch error is the only object read across majors. Once the header
identifies an incompatible major, even an unreadable error reports version
mismatch. A successful response echoes the requested operation as well as the
ID so an acknowledgement cannot bind as a different operation's result. Keep
requests strict to avoid silently discarding intent; readers accept additive
response fields without changing the meanings of known fields or relaxing
required fields, exact enum tokens or branch checks. All major-1 readers require
UTC timestamps with exactly three fractional digits and an uppercase `Z`;
other precisions and offsets are not minor-version extensions.
Adding a request field or operation requires negotiated support before sending
it. Do not send new enum values to readers that cannot understand them. Use
stable error strings rather than a closed wire enum: older clients treat an
unknown code as a generic non-retryable failure. Recent-activity operation names
are also open labels on read, so adding a query operation does not require
filtering otherwise eligible activity by peer minor. Writers still emit only
known, non-handshake query names. Breaking changes require a new major. LFI-054
owns minor negotiation and live compatibility checks.

Require a handshake from the first major. Verify the OS server identity before
sending the capability on that connection rather than adding a second
challenge protocol. SID and endpoint capability checks are both required;
the same SID does not distinguish an agent from Desktop. No handler can serve
data or controls until these checks exist. Bind one session to a connection
and close the connection on cancellation rather than multiplexing a second
cancellation message. A lost control reply does not show whether it committed.

Start with root enrollment, listing, enable/disable, pause/resume, removal and
reindex admission, not a full owner administration surface. Separate owner
control credentials and paths from query grants. Defer exclusion edits
(LFI-066), client and grant administration (LFI-083), and standalone purge until
their workflows exist. Disable/removal perform logical cleanup, not secure
erasure. Owner dashboard and activity projections belong to negotiated owner
operations in LFI-061 and LFI-064, not the query endpoint.

## Consequences

Server and client share the 1 MiB frame, 64 KiB request payload and 10-second
query/control deadlines. Encoded byte budgets can exclude inputs or results
that fit character or item bounds. Page within the budget where the result
permits it; report a size error rather than emitting truncated JSON or
misleading continuation. MCP's 256 KiB cap includes a second, escaped copy
of the result; budget for both copies and confirm the exact cap in the adapter.
Never use DTOs, credentials or raw JSON as diagnostics.

## Validation and release gates

Synthetic tests verify serialization, version and correlation checks, endpoint
allowlists, redacted errors, bounds and alignment with normative MCP schemas.
LFI-051/052 cover bounded framing, fail-closed dispatch, explicit reconnect and
cancellable client transport on same-user Windows fixtures. LFI-053 needs approved
disposable Windows VM evidence of cross-user, remote and spoofed-server rejection,
separate control and query capabilities, and revocation without data disclosure.
LFI-054 needs live deadlines,
disconnect cancellation, minor negotiation and independently correlated concurrent
clients. Schema or codec tests do not stand in for those checks. No endpoints
or new owner status consumers run in LFI-050; bound scan and job history reads
before enabling any IPC status poller.
