# ADR-025: IPC negotiation and request lifecycle

Status: implemented for LFI-054 (#36). Extends [ADR-023](023-versioned-ipc-contract.md)
and [ADR-024](024-ipc-identity-and-authorization.md).

## Decision

Use the existing handshake to negotiate. The client offers its maximum; the server
selects the lesser minor for the shared major. Reject a foreign major without
dispatching or reading credentials. Use the same-major selection on pre-session
denials and the server maximum when there is no valid same-major offer. Only a
correlated handshake success promotes the client and binds the version. Afterward
require the exact pin on every request and reply before binding typed data; never
renegotiate. Authentication and grant fences do not depend on the minor.

Separate service-wide stop, pool-pair retirement, deadline and peer-loss signals.
During pending authorization or handler work, probe the overlapped pipe with a
zero-length `PeekNamedPipe` every 50 ms. This leaves possible pipelined data untouched.
If unread bytes mask closure, the existing request deadline remains the backstop.
Cancel and join the probe before terminal I/O, disconnect or instance reuse.

| Selected cause | Established query | Established control |
| --- | --- | --- |
| Host stop or unexpected indexing-loop exit | Best-effort correlated, retryable `SERVICE_UNAVAILABLE` | Close without a substitute; a possibly issued mutation has unknown outcome |
| Request deadline | Correlated, retryable `INDEX_BUSY` | Correlated, non-retryable `CONTROL_TIMEOUT` |
| Pair retirement/rebind or detected peer loss | Close without a new reply | Close without a new reply; a possibly issued mutation has unknown outcome |
| Handshake or authenticated idle timeout | Close without a reply | Close without a reply |

Before writing, latch known peer loss, service-wide stop, pair-only retirement,
deadline or the prepared reply, in that order. Stop wins over retirement only
if both are observed by selection. A terminal reply needs a live peer and a known
request ID. It has one 250 ms write/read-grace window; retirement can interrupt it,
and later stop cannot renew it or append a second frame. Close before draining
outstanding work, but retain the slot until the work settles and drain before
disposing storage. Future mutating handlers must fence authorization and
cancellation before their first mutating statement, then let the transaction
settle (see [ADR-027](027-owner-root-management.md)). A lost
reply is not proof that the mutation did not commit. Reconnect explicitly; do
not replay.

## Alternatives and compatibility

An extra version round trip would change the v1.0 handshake. Treating every
same-major frame as compatible after opening would permit version drift. Keep
major-1 envelope and handshake shapes fixed; gate new operations and request
fields by the selected minor. This decision originally shipped at 1.0; see
[ADR-026](026-owner-dashboard-status.md) and [ADR-029](029-owner-activity.md)
for the additive owner reads at 1.1 and 1.2. Public codec signatures and rejection DTO
shape stay unchanged; live transport uses internal version-aware overloads.
Contracts shares those overloads and the immutable version policy with
Infrastructure, WindowsService and the two test assemblies through friend
grants. This avoids a public transport API or forwarding facade. The public MCP
schemas and Desktop/MCP dependency boundaries do not change.

A consuming read cannot detect shutdown without interfering with one-request
ordering. `IsConnected` is not live peer evidence. Use one non-consuming native
probe, and keep the deadline in place rather than adding another native liveness
mechanism. The existing four query and two control slots, no accept queue, one
in-flight request per connection, 1 MiB frame and 64 KiB payload bounds remain.
Log stable reasons, native codes and service correlation IDs, not wire data.

## Evidence and limits

Codec tests cover strict parsing and compatibility. Synthetic live Windows pipes
cover negotiation at different fixture minors, reply isolation with equal request
IDs, peer close and partial frames, deadlines, worker stop, retirement and
drain-before-reuse. Duplex Named Pipes do not expose a socket-style send shutdown;
truncated frames, peer close during work and write backpressure are the applicable
cases. A terminal reply is best effort and does not guarantee delivery.

The hosted foreground tests exercise two authenticated clients and real
server-handle verification with synthetic credentials. They do not establish that
deployed Desktop/MCP processes can connect or that deployed cross-user, remote and
lookalike attempts are rejected. The [approved disposable Windows VM checks](../development-guide.md#approved-ipc-identity-vm-checks)
and Phase 5 integration gate remain open; no service installation, credential
provisioning or production handlers are added.
