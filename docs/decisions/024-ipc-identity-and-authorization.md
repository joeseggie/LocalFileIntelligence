# ADR-024: IPC identity and reply authorization

Status: implemented for LFI-053 (#35); approved Windows 11 VM evidence is pending.
Extends [ADR-006](006-named-pipes.md) and [ADR-023](023-versioned-ipc-contract.md).

## Decision

Keep the protected owner/SYSTEM pipe DACL, first-instance guard and native remote
rejection. Neither ACL access nor the pipe name establishes a session. After the first
valid handshake frame, obtain the client's identification-level token from the accepted
pipe and revert immediately on the same thread. Compare `TokenUser` with the verified
worker owner before touching the authorization store. Failure, anonymous and other token
levels, and all other SIDs (including SYSTEM) are denied. Never authorize resource access
by impersonating a caller.

Before loading a capability, the client verifies the expected owner and protected DACL
on the connected handle, then checks its server PID:

| Evidence | Result |
| --- | --- |
| Installed: two matching running own-process SCM observations for the fixed `LocalFileIntelligence` entry match the pipe PID; a minimal process handle is live, or opening it was specifically denied access | Verified |
| Foreground: a live process handle retained by the trusted launcher identifies the connected server | Verified |
| Required observations cannot be read, the service initially is not running as its own process, the foreground pin is missing, or liveness is otherwise unavailable | Verification unavailable |
| Descriptor, PID, or second SCM observation contradicts the expected identity, or the pinned process has exited | Verification failed |

This relies on [ADR-017](017-windows-service-installation-and-recovery.md) staging and
read-only `SERVICE_QUERY_STATUS`, not new ACL permissions, process-token inspection, or
elevation. The access-denied fallback relies on the two SCM observations; it does not
prove absence of every PID-reuse race. The foreground GUID only routes and is not a pin.
The internal foreground composition borrows the trusted handle for the client's lifetime.
Verification failure or missing local credentials closes without sending a handshake.

LFI-082 exposes `NamedPipeClient.CreateInstalledQuery` for trusted local composition.
It fixes the installed query route, requires an expected owner SID and a deferred
capability reader, and invokes the reader with the handshake cancellation token
only after normal server verification. It exposes no verification override,
foreground pin, control credential source or provisioning.

Bind a successful handshake to the row ID, immutable endpoint, digest and credential
generation. Query and control need distinct owner-issued profile IDs and secrets, e.g.
`desktop.query.<id>` and `desktop.control.<id>` (names do not confer rights). Instead of
a separate control-credential table, use tagged `mcp_clients` rows so one uniqueness
constraint prevents digest reuse across endpoints. This requires owner-only provisioning
and rotation, immutable endpoint assignment, no query grants or locality on control
rows (stored as `unknown`), and query-only reads/writes in future agent-registration
code. Existing rows remain query-only. Do not seed credentials, persist sessions, or
ship provisioning here; LFI-083 owns it. The handshake returns only a new session ID
and, for query, the saved client-declared locality. Locality is informational and
changes apply on reconnect without invalidating the credential.

For each established request, read the bound credential and grants in one short snapshot
at admission. A trusted query handler declares its reply's metadata/content dependencies
and disclosure class (explicit root, file, or aggregate). The dispatcher validates the
declaration against admission and a fresh snapshot after encoding, before sending any
reply bytes. Check the credential again even for unscoped control reads or the only
unscoped query handler errors: `INDEX_BUSY`, `SERVICE_UNAVAILABLE`, `ROOT_NOT_FOUND`,
`FILE_NOT_FOUND`, and `PATH_OUTSIDE_ROOT`. `ROOT_DISABLED` needs explicit root scope;
`CONTENT_NOT_AVAILABLE` and `UNSUPPORTED_FILE_TYPE` need file scope. Other errors need
a nonempty scope matching their disclosure; an empty aggregate scope cannot carry a
root-specific or file-specific result or error.

A scoped failure may match an admission denial. Release that failure unchanged only
if the current scope check allows it or has the same denial; otherwise use the current
denial. Changes unrelated to the reply do not deny it. Reads use the shared guarded
connection lifecycle gate: they contend with indexing and health, honor the request
budget, and have no grant cache or unbounded retries. A timed-out read drains before
its slot accepts again; no storage lease spans pipe writes.

Shutdown and deadlines take precedence. On a live request, check the credential before
disclosing scope. Missing grants outrank disabled state; file denial conceals both root
and file; invalidated aggregates return retryable `INDEX_BUSY`. An unreadable required
snapshot or an invalid scope declaration is a non-retryable `SERVICE_UNAVAILABLE`, not
a successful or partially authorized reply. Use fixed errors, retire the connection on
authorization denial, and clear withheld bytes. An already-committed control result
that cannot be encoded or is withheld by the fence closes without a definitive reply;
the client sees unknown outcome (or `CONTROL_TIMEOUT` on deadline). LFI-062
adds the in-transaction credential fence and first-DML cancellation boundary in
[ADR-027](027-owner-root-management.md). Future controls need equivalent authorization.

## Compatibility, limits and evidence

No v1 IPC or MCP shape changes; the admission snapshot, reply scope and commit marker
are internal and provisional. LFI-075, LFI-084, LFI-085 and applicable Desktop work
own explicit-root and file/relative-path resolution, disabled-root listing policy,
content inference, totals/pagination scope, live file access, and policy/index/cache
revision fences. No production query handler is wired. LFI-054 owns negotiation
and complete disconnect behavior. Rechecks observe committed snapshots, not continuous
monitoring, and cannot recall bytes admitted to the write. This is not isolation from
administrator, SYSTEM or hostile owner code, nor an integrity-level/AppContainer policy.

Run the [approved VM matrix](../development-guide.md#approved-ipc-identity-vm-checks)
before claiming cross-user, remote, or lookalike rejection, capability separation, or
revocation without disclosure on deployed Windows identities. Installed verification
requires separately approved staging and SCM installation. Ordinary test results do
not close those gates.
