# Internal IPC v1.2

LFI-050 supplies the transport-only DTOs and UTF-8 JSON codec in
`LocalFileIntelligence.Contracts.V1`. LFI-051 hosts the transport, LFI-052
supplies the Windows client, LFI-053 enforces identity and authorization, and
LFI-054 completes version negotiation and request lifecycle handling.
LFI-061 wires the read-only owner dashboard, and LFI-064 wires paged owner activity.
LFI-062 wires the v1.0 owner list, enroll, enable/disable, remove and reindex
operations. LFI-063 adds four [directory-browse query operations](#directory-browse).
LFI-066 wires local settings and exclusion edits. LFI-075 wires
[content search](#content-search) and LFI-076 wires [metadata search](#metadata-search).
Pause, raw file reads and other query handlers remain unwired. See
[ADR-034](decisions/034-grant-scoped-metadata-search.md),
[ADR-033](decisions/033-grant-scoped-content-search.md),
[ADR-029](decisions/029-owner-activity.md),
[ADR-028](decisions/028-grant-scoped-directory-browse.md),
[ADR-027](decisions/027-owner-root-management.md),
[ADR-031](decisions/031-owner-settings-and-exclusions.md),
[ADR-026](decisions/026-owner-dashboard-status.md),
[ADR-025](decisions/025-ipc-negotiation-and-request-lifecycle.md),
[ADR-024](decisions/024-ipc-identity-and-authorization.md),
[ADR-023](decisions/023-versioned-ipc-contract.md), and
[ADR-006](decisions/006-named-pipes.md). This is not an MCP transport.

## Hosted transport

The normal worker binds both pools after migration and before the startup pass.
The installed names are `\\.\pipe\LocalFileIntelligence.v1.<owner-sid>.query`
and `\\.\pipe\LocalFileIntelligence.v1.<owner-sid>.control`. Foreground inserts
an instance UUID (32 lowercase hex digits) before the endpoint suffix.

Each instance is duplex, overlapped, byte-mode and non-inheritable, with native
`PIPE_REJECT_REMOTE_CLIENTS`. The verified primary-token user SID owns the
descriptor. The protected DACL grants `ReadWrite | Synchronize` to that SID
and SYSTEM, and `CreateNewInstance` only to the owner. The first instance of
each name must be created with `FILE_FLAG_FIRST_PIPE_INSTANCE`; the server never
joins an existing name. Client verification must compare the expected descriptor
owner explicitly and authenticate the OS server before sending a secret. Do
not rely on the name or `CurrentUserOnly` as authentication.

There are four query and two control instances and no application accept queue.
Each instance serves one connection and one serial request at a time. Clean
disconnects reuse the instance. A bind failure or unrecoverable instance drains
and retires the pair; indexing continues. Retry after 1, 5 and 30 seconds, then
probe every five minutes with one attempt at a time. Short-lived rebinds do not
replenish the fast retries; a pair that stays up for at least 30 seconds does.
Transport recovery does not imply authorization or index readiness.

The handshake has 10 seconds from accept. After authentication, each next
frame may wait up to 30 seconds for its first byte. Both endpoints use a
10-second budget from the first byte through the normal response, no later than
the handshake deadline before a session exists. Partial reads never renew a
budget. A rejected frame closes the connection without reading another frame.
While authentication, authorization or dispatch is pending, the dispatcher
probes the connected pipe every 50 ms without consuming bytes. Detected peer
loss cancels that work without a reply. Unread pipelined bytes can mask a close;
the original deadline still bounds the connection. See
[request outcomes](#request-outcomes) for deadlines, retirement and shutdown.

The server verifies the accepted pipe's client SID before reading the credential
store. SYSTEM may connect under the DACL but cannot open a session. Normal
deployments cannot provision query or control credentials yet, so the dashboard
reader fails closed. Same-user fixtures inspect the live descriptor and pool
and exercise guarded authorization and the live dashboard. Installed SCM, cross-user, remote
and lookalike checks still need [approved Windows VM evidence](development-guide.md#approved-ipc-identity-vm-checks).

### Client transport and foreground routing

`LocalFileIntelligence.Infrastructure.Ipc.NamedPipeClient` targets `.` only
with a fixed expected owner SID and either the query or the control endpoint.
For foreground use, launch the worker with
`--foreground --data-directory <absolute-path> --ipc-instance <guid>`, then pass
the same GUID and expected owner SID to the client. The flag takes a nonempty,
canonical lowercase `D` UUID and defaults to the worker UUID when omitted.
Generate a fresh GUID per run. It is a non-secret routing value, not a credential,
an identity check, or a readiness signal. Foreground credential exchange additionally
needs a trusted live process handle; only the internal test composition supplies one.
The client does not probe other names
or fall back to the installed endpoint. A name collision leaves the secured bind
retry and indexing behavior unchanged.

`NamedPipeClient.CreateInstalledQuery` creates an unconnected client for the fixed
installed query endpoint. Trusted composition supplies the expected owner SID and
a capability reader, not a preloaded secret or an MCP argument. The client invokes
the reader only during a verified handshake, with that handshake's cancellation
token. Provisioning and storage of credentials remain in LFI-083.

Connect has a 10-second budget; on Windows the BCL polls on a thread-pool
thread, not the caller's thread. Absent and occupied pools both report local
endpoint unavailability on expiry; OS access denial is distinct. A successful
connect proves only reachability. The client handshake budget begins on
connect completion and includes any caller delay; it closes an unused,
unverified connection after 10 seconds. An earlier server closure reports a
disconnect, not an inferred server timeout. Before obtaining or encoding a
capability, the client requires the expected owner and protected DACL on that
handle plus a matching OS process identity. Installed verification uses the fixed
running own-process SCM entry; foreground verification uses the trusted handle.
`ServerVerificationUnavailable` means required evidence could not be obtained;
`ServerVerificationFailed` means verification contradicted the expected identity
or otherwise failed. Both close without sending a handshake. There is no
production capability source yet; missing or invalid local credentials give
`CapabilityUnavailable` after verification, without a wire code. A decoded handshake success opens
a session only if promoted before caller cancellation, disconnect, or handshake
expiry. If one of these wins, the client returns a local failure rather than a
success for a closed session. Correlated handshake denials are preserved.

An open session permits one async request at a time, with no client queue.
The 10-second local budget covers admission through reply decoding, even if it
expires before the server's correlated timeout or terminal-write grace. The
client uses the v1 operation registry for pre-I/O endpoint, DTO and negotiated
minor checks. An operation unavailable at the pin fails locally as
`InvalidOperation`. A request payload rejected by the encoder fails locally as
`InvalidRequest` with the codec's code. Neither sends bytes or retires the
open session. EOF, even mid-frame, is a disconnect. Invalid
lengths or invalid replies are protocol errors. Disconnect, cancellation,
deadline, protocol failure, or any correlated error reply retires the connection.
Disconnect/disposal cancels and drains local I/O without waiting for the peer.
An explicit reconnect waits asynchronously for pending idle cleanup (for example,
after handshake expiry), opens a fresh handle, and requires a new handshake.
Nothing is replayed.

If the body write for a mutating control may have reached the server and no
trustworthy reply arrives, the client reports `OutcomeUnknown`. For caller
cancellation it uses `IpcControlCanceledException`, preserving the caller's
token. Before the body write, or for a read-only request, cancellation stays
ordinary cancellation. After reconnecting, read the affected settings, exclusion
policy or managed root before acting again. Within an established session, a decoded correlated reply
survives late cancellation, disconnect, or expiry, but the connection is not
reused in that case. The client clears its encoded request and response buffers
after use. The codec clears its intermediate request payload and encoding
buffers, including backing arrays replaced during growth. Managed strings and
serializer-internal copies cannot be reliably erased. Never log them.

## Envelopes and byte budgets

The four-byte little-endian prefix is the JSON body length. The entire frame,
including the prefix, is at most 1 MiB; reject out-of-range lengths before
allocating. A request's `payload` JSON value is at most 64 KiB, excluding the
other envelope fields. Count UTF-8 bytes after escaping, not characters.

```json
{"protocolVersion":{"major":1,"minor":0},"requestId":"10000000-0000-4000-8000-000000000001","operation":"search_files","payload":{"query":"synthetic"}}
```

```json
{"protocolVersion":{"major":1,"minor":0},"requestId":"10000000-0000-4000-8000-000000000001","operation":"search_files","result":{"entries":[],"nextOffset":null,"indexRevision":0,"partial":false,"untrusted":true}}
```

```json
{"protocolVersion":{"major":1,"minor":0},"requestId":"10000000-0000-4000-8000-000000000001","error":{"code":"ACCESS_DENIED","message":"Access is denied.","retryable":false,"correlationId":"20000000-0000-4000-8000-000000000002"}}
```

- Request, session, and correlation IDs are non-empty UUIDs in `D` form. A
  response carries the [effective version](#version-negotiation), echoes
  `requestId`, and has exactly one object `result` or `error`. The error's correlation ID must
  match the separate UUID the service generated for that request. Use
  `WriteRejection` for a rejected request with a known ID. If the frame cannot
  be parsed and correlated safely, close without replying. With an
  unambiguous ID, a bad payload shape returns `INVALID_REQUEST`; oversized
  payloads return `SIZE_LIMIT_EXCEEDED`.
- Successful replies also echo the original `operation` exactly. LFI-051/052
  retain the operation with the in-flight `requestId`; the codec checks the
  endpoint and result type against that operation and the reader verifies the
  echo. A missing or mismatched echo in a success is `INVALID_REQUEST`. Error
  replies do not require an operation, so rejected requests can still be answered.
- Use strict, case-sensitive camel-case JSON, with no unknown request fields,
  duplicate keys, invalid Unicode or integer enum tokens. Maximum JSON depth is
  16. Responses can add fields but cannot omit established fields or introduce
  closed-enum values unsupported by the receiver. Null is distinct from an absent
  request member. A required nullable result member must still be present. For
  all of major 1, read and write non-null timestamps only as UTC
  `yyyy-MM-dd'T'HH:mm:ss.fff'Z'`, with exactly three fractional digits and a
  literal uppercase `Z`. Writers convert to UTC and truncate sub-millisecond ticks.
- If an encoded response cannot fit, replace it with a correlated non-retryable
  `SIZE_LIMIT_EXCEEDED` before sending any bytes, except that a control result
  marked committed closes without a substitute. Never truncate a frame or JSON
  value. For MCP-facing results budget at most 248 KiB for the combined
  serialized `{ok:true,data:...}` and that same JSON encoded as a text string,
  including escaping. Reserve 8 KiB for wrapper/framing overhead and verify the
  actual full 256 KiB limit in the MCP adapter. Reduce pages/groups when honest
  continuations or truncation flags remain possible. Return `SIZE_LIMIT_EXCEEDED`
  when an atomic value cannot fit; never truncate `read_file` text.

## Version negotiation

The client offers its maximum `{major,minor}` in the first handshake envelope.
For the same major, the server selects the lesser of the offered and supported
minor and uses it on every pre-session reply, including denials. For a foreign
major or an invalid/missing version with a safely parsed request ID, a rejection
uses the server maximum. A foreign major is rejected before binding the payload
or reading credentials. Across majors the client accepts only a correlated
`PROTOCOL_VERSION_MISMATCH` error containing the v1 `code`, `message`, `retryable`
and `correlationId` fields; other foreign-major replies fail locally.

The client promotes only a live, correlated handshake success with the correct
operation, matching major and a minor at or below its offer. The offer's upper
bound is a success check, not a reason to discard a correlated handshake denial.
Once open, both peers use the exact selected version for every request and
reply, including rejections and size fallbacks. A valid but different version
fails with `PROTOCOL_VERSION_MISMATCH` before strict envelope and payload
binding, authentication or dispatch. There is no renegotiation.

Both production peers advertise 1.2. The major-1 envelope and both handshake
shapes are fixed. Base operations still work at a 1.0 pin; `get_dashboard_status`
requires minor 1, and `get_owner_activity` plus the four local settings and
exclusion operations require minor 2. Add operations or optional request fields
after handshake only with explicit minimum-minor support; the server rejects operations below their
minimum with `UNKNOWN_OPERATION` before binding. Emit only semantics, enum
values and error codes supported at the pin. Additional response fields are safe
only if an older reader can ignore them without a change in meaning. Breaking
changes need a new major. Public `IpcJson` readers do not negotiate or pin a session
and can read the known subset of a newer same-major frame. The public request
decoder rejects operations below their introducing minor, including
`get_dashboard_status` on a 1.0 frame. Public request/response writers now require
`Current` (1.2); public rejection writing emits 1.2.
Negotiated internal writers still emit their selected version, including 1.0 and 1.1.

## Sessions and deadlines

The first request is `open_session` on query or `open_control_session` on
control. Both take `OpenSessionRequest`: a `profileId` of 1-64 ASCII letters,
digits, `.`, `_` or `-` and a `capability` of 43 canonical unpadded base64url
characters (32 random bytes). Query returns `OpenSessionResult` with a
server-assigned `sessionId` and saved, client-declared `locality` (`local`,
`cloud` or `unknown`). Locality is informational and fixed at handshake for that
session; edits apply on reconnect. Control returns `OpenControlSessionResult`
with only the server-assigned `sessionId`. Bind at most one principal per
connection; the ID is not a bearer credential. Reconnect starts a new session.

Before sending the secret, verify the identity of the OS pipe server on the
connected handle. The server verifies the Windows peer and rejects remote peers.
Verify the endpoint-specific capability as well as the owner SID; neither a
predictable pipe name nor a profile ID suffices. Desktop control uses a distinct
owner-approved control capability; Desktop browse uses a query registration with
explicit owner-approved scope. A query capability never admits control. Unknown
profile, incorrect secret, disabled client, wrong capability scope, pre-session
operations and attempts to reopen a bound session get the same non-retryable
`ACCESS_DENIED` at a valid session version. After authentication, other operations
outside the endpoint allowlist get `UNKNOWN_OPERATION`. The codec checks the
wire shape against caller-supplied session state; that state must come from the
service's independent authentication. LFI-083 owns agent provisioning, DPAPI,
grant management and persisted session lifecycle.

For established requests, revalidate the active credential at admission and
again after encoding the reply, before writing bytes. Query handlers declare
which roots contributed metadata or content to the reply. Only these
non-disclosing handler errors may omit scope: `INDEX_BUSY`, `SERVICE_UNAVAILABLE`,
`ROOT_NOT_FOUND`, `FILE_NOT_FOUND`, and `PATH_OUTSIDE_ROOT`. `ROOT_DISABLED`
requires an explicit root scope; `CONTENT_NOT_AVAILABLE` and
`UNSUPPORTED_FILE_TYPE` require a file scope. Other handler errors (including
`ACCESS_DENIED` and `SIZE_LIMIT_EXCEEDED`) require a nonempty scope matching what
they disclose: explicit root, file, or all contributing aggregate roots. Codec
rejections of incoming requests are not handler errors. An empty aggregate scope
must never carry a root-specific or file-specific result or error.

A scoped failure may reflect the denial in the admission snapshot, such as a
still-granted disabled root. At release, preserve that failure only when the
fresh scope check allows the reply or yields the same code. Otherwise use the
fresh denial: missing grants get `ROOT_NOT_FOUND` for an explicit root or
`FILE_NOT_FOUND` for a file, and invalidated aggregates get retryable `INDEX_BUSY`.
A still-granted explicit root can report `ROOT_DISABLED`, or `ACCESS_DENIED` on
content downgrade, only when that scope can be disclosed. Unrelated grant changes
do not invalidate a reply. Deadline and shutdown win over authorization failures;
otherwise a revoked binding gets `ACCESS_DENIED` before evaluating scope.
Failed store reads or invalid scope declarations get non-retryable
`SERVICE_UNAVAILABLE`. Fence rejections close the connection without sending
the original reply. These snapshots do not replace later object-level and
filesystem checks, and bytes already admitted to the write cannot be recalled.

Never log or destructure DTOs, protocol JSON, paths, query strings, file text or
credentials. Log allowlisted codes and correlation IDs. Do not put credentials
in process arguments or committed examples.

### Request outcomes

| Observed cause before writing | Established query | Established control |
| --- | --- | --- |
| Host stop or unexpected indexing-loop exit | Best-effort correlated `SERVICE_UNAVAILABLE`, `retryable:true`; any retry needs a new connection | Close without a substitute; a possibly issued mutation has unknown outcome |
| Request deadline | Correlated `INDEX_BUSY`, `retryable:true` | Correlated `CONTROL_TIMEOUT`, `retryable:false`; refresh state before acting |
| Pipe-pair retirement/rebind or peer loss | Close without a new reply | Close without a new reply; a possibly issued mutation has unknown outcome |
| Handshake or authenticated idle timeout | Close without a reply | Close without a reply |

Latch one outcome: known peer loss first, service-wide stop (even if the pair is
also retiring at selection), pair-only retirement, request deadline, then the
prepared reply. A later stop does not convert an already selected retirement.
Terminal errors require a live peer, an unambiguous request ID and no original
reply write started. They share a single separate 250 ms write/read-grace budget
that ends on expiry, detected peer loss or write failure. Stop does not extend
that grace or append a second reply; pair-only retirement can interrupt it.
Unexpected request decode or rejection-encoding failure closes without a reply.
Missing or unencodable handler replies become correlated non-retryable
`SERVICE_UNAVAILABLE`, except that an unencodable committed control reply closes
without a substitute. Disconnect affected clients without waiting for pending
work, but drain it before the slot accepts again or the worker releases storage.

A control deadline or disconnect cancels work before the last check immediately
before the first mutating SQL statement. After that check, let DML, triggers,
cascades and commit/rollback settle without request cancellation. Commit entry
is tracked separately: a commit failure or an unencodable or withheld reply
after commit entry closes without a definitive substitute. The deadline bounds
reply wait, not settlement. `list_managed_roots` and `get_dashboard_status` are read-only
and have ordinary `Disconnected` on stop; only a possibly issued mutation has
an unknown outcome without a trustworthy reply. The dashboard reader treats
`CONTROL_TIMEOUT` as a transient read failure without changing the wire error.
Refresh every `list_managed_roots` page from cursor zero before acting again;
do not replay an uncertain write.
The service registers decoded root-control requests before authorization work
and holds that settlement barrier through handler completion. This orders only
requests already consumed and decoded by the service; a list cannot establish
the outcome of a mutation frame on another connection that has not yet been
observed. `get_local_settings` and `get_root_exclusions` are also read-only and
have ordinary `Disconnected` on stop. For reads, `CONTROL_TIMEOUT` is transient;
after an uncertain settings or exclusion write, reload the affected state
instead of replaying it.
There is no cancel message or cancellation reply in v1. The control response
reader treats `SERVICE_UNAVAILABLE` as non-retryable even if the peer marks it
retryable.

## Query operations

| Operation | Request | Result |
| --- | --- | --- |
| `get_index_status` | `GetIndexStatusRequest` | `GetIndexStatusResult` |
| `list_index_roots` | `ListIndexRootsRequest` | `ListIndexRootsResult` |
| `search_files` | `SearchFilesRequest` | `SearchFilesResult` |
| `search_content` | `SearchContentRequest` | `SearchContentResult` |
| `list_directory` | `ListDirectoryRequest` | `ListDirectoryResult` |
| `get_file_metadata` | `GetFileMetadataRequest` | `GetFileMetadataResult` |
| `read_file` | `ReadFileRequest` | `ReadFileResult` |
| `get_directory_tree` | `GetDirectoryTreeRequest` | `GetDirectoryTreeResult` |
| `find_duplicates` | `FindDuplicatesRequest` | `FindDuplicatesResult` |
| `get_recent_activity` | `GetRecentActivityRequest` | `GetRecentActivityResult` |

These are the [MCP tool and resource payloads](mcp-contracts.md) without the MCP
wrapper. Status and roots resources reuse the corresponding query DTOs. Recent
activity is a resource, not a tenth tool. Writers emit only current-client
redacted events for known non-handshake query operations. Operation labels
match `[a-z][a-z0-9_]{0,63}`. To allow new query operations in a later minor,
readers accept unfamiliar labels of that shape but still reject known control
and handshake operations. These labels are data, not operation invocations.
Prompts have no pipe operation.

Indexed IDs are positive 64-bit integers, not capabilities. Omitted `rootIds`
means currently granted roots, not all registered roots; `null` or `[]` is
invalid. An explicitly requested unauthorized root fails the entire request.
The codec checks type, size, counts and required values; the adapter checks
Windows relative-path syntax (including traversal, device names, and alternate
streams), verifies actual handles and enforces grant, state, revision and
live access checks in the service before querying and releasing results.
Never serialize the owner `IServiceHealthQueries` projection or disclose
absolute paths/identities on this endpoint. Content matches, excerpts, raw text,
digests and duplicate groups require content consent.

`get_index_status` remains unwired. Any future query projection must be
grant-scoped and bound its history reads as required by the [backlog](backlog.md).

### Directory browse

At IPC 1.0 and later in major 1, the authenticated query endpoint serves enabled granted roots
with `list_index_roots` (`includeDisabled=false`), `list_directory`,
`get_directory_tree`, and `get_file_metadata`. The last three expose verified,
root-relative metadata only. Digests are always null in this slice. No unused
operation falls back to owner controls, the filesystem, or the database from
Desktop.

Use `""` to browse the root and a normalized relative path for a subdirectory.
Directory pages use offsets, a maximum of 100 results and optional literal
extension filters. A supplied `expectedIndexRevision` must match the initial
read; otherwise the operation returns retryable `INDEX_BUSY`. Without that field
the offset is best effort. A page may be `partial` when a candidate was no
longer accessible or visible. Trees are breadth first and `truncated` when
limits or omissions make the result incomplete. Missing, offline and ungranted
objects do not appear as successful empty folders. See
[ADR-028](decisions/028-grant-scoped-directory-browse.md) for precise limits,
failure scopes and the headless client's refresh behavior.

### Metadata search

The authenticated `search_files` operation runs at IPC 1.0 and later in major 1.
It accepts `query`, optional `rootIds`, `extensions`, and `expectedIndexRevision`,
`limit` (1-100, default 25), and `offset` (0-10,000, default 0). It searches the
indexed filename and relative path, not content. Split on whitespace or NUL,
normalize `/` to `\`, and match every distinct term (up to 32) as a literal
substring of the invariant uppercase path key. There is no Unicode normalization,
accent folding, sharp-S expansion, or wildcard interpretation. An ancestor-name
term can match descendants. Dotted extensions match files only, ignoring case.

Omitting roots selects enabled metadata grants; known unavailable enabled
registrations are omitted with `partial`. Explicit unavailable or unauthorized
roots fail the request. No metadata scope returns an empty page at revision 0
after the optional revision check. Results have `untrusted: true`, use indexed
root-relative spelling, and include source IDs and entry revisions. Pages sort by
normalized path and entry ID. `nextOffset` counts consumed candidates, including
an unavailable consumed entry (which also sets `partial`), not a candidate
deferred by a response/work bound. Zero emitted rows can still have a continuation.
The server verifies root and path chains and rechecks current grants before release.
Clients can pass `expectedIndexRevision` with unchanged criteria to reject
revision drift; otherwise continuation is best effort. See
[ADR-034](decisions/034-grant-scoped-metadata-search.md) for fences, limits, and
failure scopes. Older workers without the handler return `SERVICE_UNAVAILABLE`.

### Content search

At IPC 1.0 and later in major 1, authenticated `search_content` accepts
`query`, optional `rootIds` and `expectedIndexRevision`, `limit` (1–100,
default 25) and `offset` (0–10,000, default 0). It searches literal quoted
chunks under SQLite's `unicode61` tokenizer, not expression syntax, prefixes
or field filters. At most 32 distinct chunks and 4,224 UTF-8 bytes of escaped
expression are admitted after authorization. Omitted roots mean enabled roots
with current content consent; explicit roots must all be content-authorized.
No content scope returns an empty result at revision 0, not a text match.

Matches carry a root-relative path, file/revision IDs, a plain excerpt of up
to 512 Unicode scalars, and a scoped BM25 `rank` (lower is better, then file ID).
The page has `untrusted: true`. All eligible files are live-verified before
they can affect BM25 statistics, ranking, paging, or response metadata.
`partial` indicates authorized omissions such as an unavailable implicit root
or any eligible file that could not be verified, whether or not it matched the
query. `nextOffset` advances only through live-verified ranked slots, not
omitted or deferred candidates, and is null on exhaustion. Eligible corpora
larger than 16,384 files or 24 MiB of extracted UTF-8 text fail with
`SIZE_LIMIT_EXCEEDED`. The service also enforces bounded page text work and the
248 KiB allowance for escaped structured and duplicate-text result copies.

Reuse unchanged explicit roots, query and the returned `indexRevision` as
`expectedIndexRevision` for consistent traversal. Mismatch or contention
returns retryable `INDEX_BUSY`. The revision sums selected authorized root
revisions, including authorized unavailable ones; equal-sum implicit grant
changes are not detected across pages, and offsets without a revision are
best effort. See [ADR-033](decisions/033-grant-scoped-content-search.md) for
failure ordering and release checks. Production extraction and raw file reads
are separate from this operation.

## Owner controls

| Operation | Request | Result |
| --- | --- | --- |
| `get_dashboard_status` (minor 1) | `GetDashboardStatusRequest`: `{}` | `GetDashboardStatusResult`: [phase and snapshot or typed reason](#dashboard-status) |
| `get_owner_activity` (minor 2) | `GetOwnerActivityRequest`: view, filter, exclusive cursor, limit | `GetOwnerActivityResult`: [page or typed reason](#owner-activity) |
| `list_managed_roots` | `ListManagedRootsRequest`: `afterRootId` (default 0), `limit` (1-32, default 8) | `ListManagedRootsResult`: `roots`, `nextAfterRootId` |
| `get_local_settings` (minor 2) | `GetLocalSettingsRequest`: `{}` | `LocalSettingsSnapshot`: `intervalMinutes`, `revision` |
| `update_local_settings` (minor 2) | `UpdateLocalSettingsRequest`: `intervalMinutes` and `expectedRevision`, or only `resetMalformed:true` | Saved `LocalSettingsSnapshot` |
| `get_root_exclusions` (minor 2) | `RootIdRequest`: `rootId` only | `RootExclusionsSnapshot`: `rootId`, `policyRevision`, `rules` |
| `replace_root_exclusions` (minor 2) | `ReplaceRootExclusionsRequest`: `rootId`, `expectedPolicyRevision`, `rules`, optional `confirmScopeExpansion` | `ReplaceRootExclusionsResult`: `snapshot`, `reconciliation` |
| `enroll_root` | `EnrollRootRequest`: selected path | `ManagedRoot` after successful verification |
| `set_root_enabled` | `SetRootEnabledRequest`: root ID, explicit `enabled` | Committed `ManagedRoot` |
| `set_root_paused` | `SetRootPausedRequest`: root ID, explicit `paused` | Committed `ManagedRoot` |
| `remove_root` | `RootIdRequest` | `RemoveRootResult`: removed root ID after commit |
| `reindex_root` | `RootIdRequest` | `ReindexRootResult`: root ID and `queued` or `coalesced`, not scan completion |

`ManagedRoot` includes `rootId`, recorded `canonicalPath`, `displayName`,
`enabled`, `status`, `policyRevision`, `indexRevision`, and nullable
`lastScanAt`, not physical identifiers. Include disabled registrations. Page in
ascending root ID; reduce the page to fit the negotiated reply frame and return
the last emitted ID only if more remain.
Enrollment rejects overlap with the guarded service storage in either direction.
New registrations are disabled/pending; repeating enrollment for the same path
and identity returns the existing registration unchanged. Removal unregisters
from any state and cascades dependent index records; a repeat is `ROOT_NOT_FOUND`.
Disabling gates work and access and clears cached digests/text. An enabled pause
stops work without itself revoking read grants or dropping caches. Disable and
removal provide logical cleanup, not physical erasure, and never delete source
files or the database. Standalone purge, display-name edits and client or grant
administration are not v1 commands.

| Current state | Enable | Disable | Pause | Resume | Reindex |
| --- | --- | --- | --- | --- | --- |
| Off, `paused` | On, `paused` | Unchanged | `ROOT_DISABLED` | `ROOT_DISABLED` | `ROOT_DISABLED` |
| Off, other | On, `pending` | Unchanged | `ROOT_DISABLED` | `ROOT_DISABLED` | `ROOT_DISABLED` |
| On, `pending`, `scanning`, `ready`, `error` | Unchanged | Off, `pending` | On, `paused` | Unchanged | Queue/coalesce reconciliation |
| On, `paused` | Unchanged | Off, `paused` | Unchanged | On, `pending` | `ROOT_STATE_CONFLICT` |
| On, `offline` or `access_denied` | Unchanged | Off, `pending` | `ROOT_STATE_CONFLICT` | `ROOT_STATE_CONFLICT` | `ROOT_STATE_CONFLICT` |

Verify the original binding and reject service-storage overlap before a state
change that enables or resumes work or admits reindex. Unchanged state does not
attest live access; disabling or removing does not require opening the folder.
No control directly sets `scanning`. A reindex during a scan can queue one
successor; `error` roots admit only guarded root reconciliation (ADR-021).
Reindex does not expedite the existing policy retry interval (up to 30 minutes
after limited coverage or terminal failure); other work can delay dispatch.

During startup recovery, root operations return retryable `INDEX_BUSY`. After
recovery a list waits for admitted root mutations to settle or returns busy.
Each page is its own bounded snapshot; pagination is not a snapshot across
sessions. Credential and policy checks for a mutation run in the serialized
writer transaction. Expired settle/writer admission waits before DML return
retryable `INDEX_BUSY` while the request is live. See ADR-027 for the complete
verification error mapping and cleanup limits.

#### Local settings and exclusions

The local reconciliation interval is 30-120 whole minutes. No saved row means
30 minutes at the zero GUID revision. Writes compare the expected revision even
when the interval is unchanged; effective writes return a fresh revision.
`resetMalformed:true` explicitly resets a still-malformed, identifiable v1 setting
to 30 minutes. It cannot reset a missing, valid, unsupported or unreadable format.

An exclusions read returns the registered root's rules and policy revision from
one snapshot. A replacement submits the complete list of `{relativePath, recursive}`
rules; both rule fields are required. The server verifies added or changed names,
returns saved long-name spellings and preserves the spelling of unmodified rules.
Read, changed and unchanged snapshots order rules by ordinal normalized path key;
verification errors still refer to the submitted rule order.
Removing any rule or changing recursive to exact requires `confirmScopeExpansion:true`,
even if another rule still covers the path. Empty `rules` clears the policy only
with confirmation if it was nonempty. The request size cap also applies to the
canonical replacement. Work is capped at 50,000 live row transitions per edit.

The result reports `unchanged`, `queued` or `deferred`. `queued` means a marker was
durably admitted, not that scanning or publication has finished. `deferred`
means the rules were saved for an ineligible root without admitting a marker.
After an uncertain save, re-read the affected state on a new authenticated
connection rather than replaying the edit. After a revision conflict, reload
the affected settings or policy and review the draft before saving again.
Settings do not enable a root or change its grants.

## Dashboard status

The request takes no root selector. The authenticated owner sees up to 32 roots
in ascending ID order. The response requires `phase`, `snapshot`, and
`snapshotUnavailable`; exactly one of the last two is null.

| Phase | Snapshot or `snapshotUnavailable` |
| --- | --- |
| `starting`, `migrating`, `recovering` | `not_ready` |
| `indexing`, `idle` | Committed `snapshot`, or `busy`, `deadline`, `unreadable` |
| `stopping` | `stopping` if a benign stop reply can still be sent |

If host stop wins transport selection, control closes without a substitute reply.
Both benign stop outcomes are transient for this read. Fatal/stopped and existing
service or authorization-store failures use redacted `SERVICE_UNAVAILABLE` when
a reply is admissible. Missing counts are not zero counts.

A snapshot contains `evaluatedAt` (UTC), `health` (`healthy`, `degraded` or `unknown`),
`totals` and `roots`. Totals include `registeredRoots`, `enabledRoots`, `countedRoots`,
`inventory` (`files`, `directories`) and `jobs` (`queued`, `running`, `expiredRunning`).
Each root includes `rootId`, `enabled`, `status`, `health`, `jobs`, and nullable
`inventory`, `inventoryOmission`, and `latestScan`. Inventory counts only eligible
stored files and descendant directories; omitted roots contribute no inventory,
not zero per-root counts. Omissions distinguish disabled, offline, access-denied,
error and cache-fenced roots. Jobs include queued reservations/delays and persisted
running leases, not just runnable or executing work. The latest scan provides
`generation`, `status`, `coverage`, nullable `runningState`, and committed
`filesDiscovered`, `filesProcessed`, and `filesFailed`; no percentage is implied.
All counts are nonnegative 64-bit integers. Root IDs are not credentials. The
reply omits paths, names, contents, stored errors, and internal correlations.

### Owner activity

This read-only operation requires a 1.2 owner-control session. It does not start
or retry jobs and is not the MCP recent-activity resource. The request requires
`view` (`scans` or `jobs`) and `filter` (`all` or `recorded_failures`).
`beforeId` is a nonnegative integer (default 0, newest); a positive ID excludes
that ID and everything newer. `limit` is 1-50 (default 25). IDs are not credentials.

The result echoes `view` and `filter`; exactly one of `page` or `unavailable` is
non-null. Availability values are `not_ready`, `stopping`, `busy`, `deadline`,
and `unreadable`. Transport stop or loss can still close the connection without a
reply. A page contains UTC `evaluatedAt`, nullable `nextBeforeId`, and a `scans`
or `jobs` array (the other is null). Rows descend strictly by positive `id`.
For `all`, a continuation equals the last ID of a full page. `recorded_failures`
examines at most four times the limit plus a lookahead and continues from the
last examined ID, which can be older than every displayed row. A short or empty
page with a continuation is not the end of history.

An `unreadable` result contains no page or continuation. If an examined row
is malformed, repeating that page will not help while the row is still
examined, and normal Older navigation cannot advance past it until storage
is repaired. LFI-093 owns the diagnostic support workflow; this operation
does not skip or repair rows.

Each row has `id`, `rootId`, `kind`, and a typed `reason`. Scans include `status`,
`startedAt`, nullable `completedAt`, three progress counts (`filesDiscovered`,
`filesProcessed`, `filesFailed`), nullable `correlationId`, `verifiedEnd`, and
`clockSkew`. Jobs have `state`, `attempts`, `createdAt`, nullable `completedAt`,
and a nullable `nextRetryAt` only for persisted `retry_waiting` or `retry_due`.
No paths, file identifiers, names, lease owners, raw diagnostic text, or
contents are part of the projection. Permission, root and volume availability,
churn, item use, service/storage, expected coverage, indexing, extraction and
unknown evidence use fixed types; see [ADR-029](decisions/029-owner-activity.md)
for the history and policy rules. Use the dashboard for current index health.

The installed client may supplement a connect-unavailable outcome with a
last-reported schema/migration or data access/ownership startup hint from SCM.
Those are local client outcomes, not an IPC operation or evidence of pipe identity.

## Stable errors

Use the common [MCP semantic codes](mcp-contracts.md#success-and-errors) plus
IPC-only `INVALID_REQUEST`, `UNKNOWN_OPERATION`, `PROTOCOL_VERSION_MISMATCH`
and the owner-only codes below. Wire writers emit only known codes and fixed
messages, not raw system details. An unknown code is a generic, non-retryable
failure to the reader; do not log the unknown token or peer message.

| Classified control failure | Code | Retryable |
| --- | --- | --- |
| Unsupported syntax, drive/root type, filesystem, reparse point or placeholder | `ROOT_PATH_UNSUPPORTED` | No |
| Verified root overlaps guarded service storage | `ROOT_STORAGE_OVERLAP` | No |
| Overlap with another root or conflicting registered identity | `ROOT_OVERLAP` | No |
| New registration at the 32-root cap | `SIZE_LIMIT_EXCEEDED` | No |
| Service cannot open or verify the folder, or the binding is lost | `ROOT_VERIFICATION_FAILED` | No |
| Registration does not exist | `ROOT_NOT_FOUND` | No |
| Disabled root for pause, resume or reindex | `ROOT_DISABLED` | No |
| Ineligible enabled state | `ROOT_STATE_CONFLICT` | No |
| Stale local settings or exclusion policy revision | `SETTINGS_REVISION_CONFLICT` / `EXCLUSION_POLICY_CONFLICT` | No |
| Malformed v1 setting, unsupported setting format, or malformed saved exclusion policy | `SETTINGS_INVALID` / `SETTINGS_VERSION_UNSUPPORTED` / `EXCLUSION_POLICY_INVALID` | No |
| A rule fails path or long-name verification | `EXCLUSION_PATH_UNVERIFIED` | No |
| Scope confirmation missing, or reset fields mixed with an interval update | `INVALID_REQUEST` | No |
| Exclusion edit exceeds a rule, encoded, verification or transition bound | `SIZE_LIMIT_EXCEEDED` | No |
| Missing or rejected endpoint authorization | `ACCESS_DENIED` | No |
| Confirmed admission pressure before a control write | `INDEX_BUSY` | Yes |
| Classified service failure while serving a control request (not shutdown) | `SERVICE_UNAVAILABLE` | No |
| Deadline elapsed; a possibly issued mutation's outcome is unknown | `CONTROL_TIMEOUT` | No |

Handlers must classify failures without matching exception text. Owner-only
codes (`ROOT_PATH_UNSUPPORTED`, `ROOT_STORAGE_OVERLAP`, `ROOT_OVERLAP`,
`ROOT_VERIFICATION_FAILED`, `ROOT_STATE_CONFLICT`, `CONTROL_TIMEOUT`, the
settings/policy codes above and `EXCLUSION_PATH_UNVERIFIED`) cannot be
sent on the query endpoint. If a well-formed owner-only error without rule
detail is received there, the codec substitutes `SERVICE_UNAVAILABLE` with its
standard redacted message, `retryable:false` and the original correlation ID.
Rule detail on a query response instead makes the response invalid; it is not
substituted. `EXCLUSION_PATH_UNVERIFIED` also requires rule detail, so omitting
it makes that response invalid.
Only a correlated IPC 1.2+ `replace_root_exclusions` error may include
`exclusionRule: {index, reason}` for `EXCLUSION_PATH_UNVERIFIED`. The index is
the zero-based input row (0-255). The fixed reason is `invalid`, `alias`, `missing`,
`ambiguous` or `unsafe`. No names, paths, or native messages are echoed. The
codec rejects this detail on other operations, old pins and the query endpoint.

| IPC error received by MCP adapter (LFI-082) | MCP projection |
| --- | --- |
| A common semantic code | Preserve code, retryability and correlation ID with an approved redacted message. |
| `INVALID_REQUEST`, `UNKNOWN_OPERATION`, `PROTOCOL_VERSION_MISMATCH`, or any unknown code | `SERVICE_UNAVAILABLE`, `retryable:false`, preserve correlation ID, message `The local indexing service could not complete the request.` |

### MCP query bridge

The LFI-082 bridge is not wired into the executable. It accepts typed inputs
for the six dispatched query operations: metadata and content search, root and
directory listing, directory trees, and file metadata. Its factory supplies a
fresh, unconnected query client per call; the bridge owns its disposal. The
bridge does not supply credentials, start a service, or fall back to an owner
operation, SQLite, or the filesystem. The client verifies the server before
asking for a capability.

The bridge preflights DTOs through the v1 encoder with no pipe or credential
access. Invalid DTO values return a distinct invalid-arguments outcome. The
future SDK tool layer binds raw MCP arguments and emits protocol errors rather
than tool results for invalid input. A schema-valid request can exceed the
encoded 64 KiB IPC payload limit (for example after escaping a long relative
path). That is a size failure, not invalid arguments or an unavailable service.

One nonblocking admission slot per adapter process covers the call through
disposal. This prevents one process from occupying all four service query
slots and avoids queuing requests locally. A second valid call is busy even if
the service has spare slots or the admitted call is still connecting to an
absent endpoint. A missing endpoint can consume the full connect budget and
can look like a full service pool. Each admitted call connects, opens
a verified session, and sends at most one query. A single ten-second adapter
deadline includes preflight, connect, handshake, query, and result preparation.
Caller cancellation takes precedence and is not a tool error. If the deadline
also expires, classified non-retryable client setup and transport exceptions
retain their error mapping. Failures are not replayed.

| Local adapter outcome | MCP projection |
| --- | --- |
| Encoded request or result exceeds its budget, including post-connect `InvalidRequest` with `SIZE_LIMIT_EXCEEDED` | `SIZE_LIMIT_EXCEEDED`, non-retryable |
| Connect unavailable or adapter deadline before connect; peer disconnect or truncated reply | `SERVICE_UNAVAILABLE`, retryable |
| Admission full, adapter deadline after connect, or local handshake/request deadline | `INDEX_BUSY`, retryable |
| Protocol error, including negotiated version mismatch; other client-state or request error | `SERVICE_UNAVAILABLE`, non-retryable, with the generic message above |
| Windows API failure creating the query client, other than `ERROR_ACCESS_DENIED` | `SERVICE_UNAVAILABLE`, non-retryable |
| Security or access-denied exception (including Windows `ERROR_ACCESS_DENIED`) creating the query client; missing usable capability or Windows pipe access denial | `ACCESS_DENIED`, non-retryable |
| Server identity verification failed or is unavailable | `SERVICE_UNAVAILABLE`, non-retryable |

Local failures get a new correlation ID. Client setup and server identity failures
retain the fixed local diagnostics `CLIENT_SETUP_FAILED`,
`SERVER_VERIFICATION_FAILED` or `SERVER_VERIFICATION_UNAVAILABLE`; these codes
are not serialized in the tool response. `PROTOCOL_VERSION_MISMATCH` in a
correlated `IpcResponse.Error` is a returned wire error; a rejected selection
or established reply with a different version throws `IpcClientException`
with `Kind = ProtocolError` and `ProtocolCode = PROTOCOL_VERSION_MISMATCH`.
Only the correlated wire error keeps the service ID. The adapter deadline
normally expires before the later transport deadlines; a correlated
`INDEX_BUSY` received within budget still keeps the service ID.

The bridge produces compact structured JSON and an identical JSON text copy
without a second DTO serialization. The actual local copies must fit 248 KiB
including the escaped text string. It shares the service paging calculation,
but .NET encoder versions can differ in Unicode escapes. If a service-accepted
page does not fit locally, reject it with `SIZE_LIMIT_EXCEEDED` rather than
truncating entries or inventing a continuation. SDK wiring must check the
entire serialized response against the 256 KiB cap. Foreground fixtures do
not establish stdio interoperability, installed authorization, or the
multi-client release gate.
