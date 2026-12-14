# Internal IPC v1.0

LFI-050 supplies the transport-only DTOs and UTF-8 JSON codec in
`LocalFileIntelligence.Contracts.V1`. LFI-051 hosts the transport, LFI-052
supplies the Windows client, and LFI-053 enforces identity and authorization.
The operations below are wire contracts, not wired service capabilities. See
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
Correlated terminal errors get a separate, stop-cancellable 250 ms budget to
write and give the peer time to read before disconnect. An unexpected request
decode failure or a failure to encode a rejection closes only that connection
without a reply. Missing or unencodable handler replies become correlated,
non-retryable `SERVICE_UNAVAILABLE` errors before any original reply bytes are
sent, except that an unencodable reply marked already committed on control closes
without a definitive reply. A handshake timeout closes without a reply; `INDEX_BUSY` and
`CONTROL_TIMEOUT` apply to requests after a session is established. A timed-out
handler or authorization read must settle before its slot accepts again. On
shutdown, the worker disconnects accepted clients without waiting for that work,
then drains it before releasing storage. Broken I/O is handled
when observed; LFI-054 owns best-effort shutdown replies and full live
disconnect behavior.

The server verifies the accepted pipe's client SID before reading the credential
store. SYSTEM may connect under the DACL but cannot open a session. Normal
deployments cannot provision query or control credentials yet and expose no
index data, health or controls. Same-user fixtures inspect the live descriptor
and pool, and exercise guarded authorization. Installed SCM, cross-user, remote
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
client uses the existing v1 operation registry for pre-I/O endpoint and DTO
validation; during review, check that Infrastructure's use of Contracts friend
access stays confined to that helper. A request payload rejected by the encoder
fails locally as `InvalidRequest` with the codec's code, sends no bytes, and
preserves the open session. EOF, even mid-frame, is a disconnect. Invalid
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
ordinary cancellation. After reconnecting, refresh `list_managed_roots`
before acting again. Within an established session, a decoded correlated reply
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
  response carries the server's current version, echoes `requestId`, and has
  exactly one object `result` or `error`. The error's correlation ID must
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
- Verify IDs and major version before interpreting typed data. Once a matching ID
  and a foreign major are established, accept only a correlated
  `PROTOCOL_VERSION_MISMATCH` error with `code`, `message`, `retryable` and
  `correlationId` in the v1 shape. Report `PROTOCOL_VERSION_MISMATCH` locally for
  any other foreign-major reply, including an incomplete error. Writers advertise
  their current version until negotiation exists. Same-major readers accept a
  newer minor using the known subset. A new operation or optional request field
  requires confirmed peer support (LFI-054).
- Use strict, case-sensitive camel-case JSON, with no unknown request fields,
  duplicate keys, invalid Unicode or integer enum tokens. Maximum JSON depth is
  16. Responses can add fields but cannot omit established fields or introduce
  closed-enum values unsupported by the receiver. Null is distinct from an absent
  request member. A required nullable result member must still be present. For
  all of major 1, read and write non-null timestamps only as UTC
  `yyyy-MM-dd'T'HH:mm:ss.fff'Z'`, with exactly three fractional digits and a
  literal uppercase `Z`. Writers convert to UTC and truncate sub-millisecond ticks.
- If an encoded response cannot fit, replace it with a correlated non-retryable
  `SIZE_LIMIT_EXCEEDED` before sending any bytes. Never truncate a frame or JSON
  value. For MCP-facing results budget at most 248 KiB for the combined
  serialized `{ok:true,data:...}` and that same JSON encoded as a text string,
  including escaping. Reserve 8 KiB for wrapper/framing overhead and verify the
  actual full 256 KiB limit in the MCP adapter. Reduce pages/groups when honest
  continuations or truncation flags remain possible. Return `SIZE_LIMIT_EXCEEDED`
  when an atomic value cannot fit; never truncate `read_file` text.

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
`ACCESS_DENIED`. After authentication, other operations outside the endpoint
allowlist get `UNKNOWN_OPERATION`. The codec gates the wire shape using
caller-supplied session state; only the service's independently authenticated
state may supply that value. LFI-083 owns agent provisioning, DPAPI, grant
management and persisted session lifecycle.

Use one in-flight request per connection. Query and control deadlines are each
10 seconds from admission, including queue wait. A query disconnect cancels
work on detection and abandons the response. A query deadline returns retryable
`INDEX_BUSY`; the current shutdown path closes without a reply (LFI-054 owns
best-effort `SERVICE_UNAVAILABLE`).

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

A control deadline or disconnect cancels work before its commit region. Once
a bounded commit starts, let it finish without sending a late success reply.
A connected caller gets non-retryable `CONTROL_TIMEOUT` on deadline; after a
lost reply, show unknown-outcome guidance locally. A committed reply that cannot
be encoded or is withheld by the authorization fence also closes without a
definitive reply, so the client reports an unknown outcome. Refresh
`list_managed_roots` before acting again; do not automatically replay an uncertain
write. There is no cancel message or cancellation reply in v1. The control response reader
treats `SERVICE_UNAVAILABLE` as non-retryable even if the peer marks it retryable.

Never log or destructure DTOs, protocol JSON, paths, query strings, file text or
credentials. Log allowlisted codes and correlation IDs. Do not put credentials
in process arguments or committed examples.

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

No query or polling consumer should use `get_index_status` until job and scan
history reads are bounded as required by the [backlog](backlog.md). Owner totals,
Dashboard and redacted owner activity are later, additive control operations for
LFI-061/LFI-064.

## Owner controls

| Operation | Request | Result |
| --- | --- | --- |
| `list_managed_roots` | `ListManagedRootsRequest`: `afterRootId` (default 0), `limit` (1-32, default 8) | `ListManagedRootsResult`: `roots`, `nextAfterRootId` |
| `enroll_root` | `EnrollRootRequest`: selected path | `ManagedRoot` after successful verification |
| `set_root_enabled` | `SetRootEnabledRequest`: root ID, explicit `enabled` | Committed `ManagedRoot` |
| `set_root_paused` | `SetRootPausedRequest`: root ID, explicit `paused` | Committed `ManagedRoot` |
| `remove_root` | `RootIdRequest` | `RemoveRootResult`: removed root ID after commit |
| `reindex_root` | `RootIdRequest` | `ReindexRootResult`: root ID and `queued` or `coalesced`, not scan completion |

`ManagedRoot` includes `rootId`, recorded `canonicalPath`, `displayName`,
`enabled`, `status`, `policyRevision`, `indexRevision`, and nullable
`lastScanAt`, not physical identifiers. Page in ascending root ID; reduce the
page to fit the frame and return the last emitted ID only if more remain.
Enrollment rejects overlap with the guarded service storage in either direction.
New registrations are disabled/pending; repeating enrollment for the same path
and identity returns the existing registration unchanged. Removal unregisters
from any state and cascades dependent index records; a repeat is `ROOT_NOT_FOUND`.
Disabling gates work and access and clears cached digests/text. An enabled pause
stops work without itself revoking read grants or dropping caches. Disable and
removal provide logical cleanup, not physical erasure, and never delete source
files or the database. Standalone purge, exclusion/display-name edits and client
or grant administration are not v1.0 commands.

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
| Missing or rejected endpoint authorization | `ACCESS_DENIED` | No |
| Confirmed admission pressure before a control write | `INDEX_BUSY` | Yes |
| Service unavailable for a control request | `SERVICE_UNAVAILABLE` | No |
| Deadline elapsed; control outcome unknown | `CONTROL_TIMEOUT` | No |

Handlers must classify failures without matching exception text. Owner-only
codes (`ROOT_PATH_UNSUPPORTED`, `ROOT_STORAGE_OVERLAP`, `ROOT_OVERLAP`,
`ROOT_VERIFICATION_FAILED`, `ROOT_STATE_CONFLICT`, `CONTROL_TIMEOUT`) cannot be
sent on the query endpoint. If received there, the codec substitutes
`SERVICE_UNAVAILABLE` with its standard redacted message, `retryable:false`
and the original correlation ID before returning the error to the query client.

| IPC error received by MCP adapter (LFI-082) | MCP projection |
| --- | --- |
| A common semantic code | Preserve code, retryability and correlation ID with an approved redacted message. |
| `INVALID_REQUEST`, `UNKNOWN_OPERATION`, `PROTOCOL_VERSION_MISMATCH`, or any unknown code | `SERVICE_UNAVAILABLE`, `retryable:false`, preserve correlation ID, message `The local indexing service could not complete the request.` |

Invalid MCP arguments remain SDK protocol errors before an IPC call; this
mapping is for completed IPC failures, not for schema validation.
