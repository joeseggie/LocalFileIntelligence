# Security and privacy model

## Assets and boundary

Protect root selections, paths, filenames, metadata, extracted text, vectors, client
grants, and audit data. An embedding is sensitive derived content, not anonymization.

The primary boundary is the Windows owner account. Other unprivileged users and
unauthorized local/network clients must be denied. Administrators, SYSTEM, and
malware already executing as the owner can compromise owner data and are not
isolated by Named Pipes or DPAPI. Do not claim otherwise.

Configuration validation is lexical. It never grants access or configures the worker.

## Threats and required mitigations

| Threat | Required mitigation and release evidence |
| --- | --- |
| Accidental broad indexing | No default roots; no drive roots, ancestors, implicit home expansion, or network mounts; explicit UI consent |
| Traversal or junction escape | Opened-handle canonical/volume checks, reject reparse points and unsupported case-sensitive directories, revalidate on reads; adversarial synthetic tests |
| TOCTOU path/ACL change | Check the actual opened object and current grants/access; bind data to file/policy revisions; discard stale results |
| Cross-user access or spoofed pipe | Owner/SYSTEM-only ACL, remote-client rejection, token-based peer checks, verified server identity, separate query/control capability tests |
| Content disclosure through search | Require content grants for FTS/semantic matching and snippets, not just for explicit text reads |
| Malicious files | No execution/macros/links; isolated extractor, restricted token/handles, network denial, bounded time/memory/text size |
| Prompt injection in a document | Return text as explicitly untrusted data with provenance; never interpret it as control instructions or let it grant permissions |
| Resource exhaustion | Bounded enumeration, persisted queues, cancellation, input/schema limits, page/response limits, extraction budgets |
| Stale or revoked content | Immediate query gating, transactionally delete derived data, recheck consent before returning/committing, reconcile on restart |
| Database/model theft | Owner-restricted non-synchronized data directory, explicit at-rest limitations, verified local model artifacts |
| Logging/CI leakage | Synthetic test data only; redact personal paths, raw queries, contents, credentials, and protocol payloads |

## Identity and service installation

Run a single-owner service under the explicitly enrolled owner account with the
minimum Windows service-logon rights. Never index as LocalSystem or add backup
privileges to bypass file access. A separate administrator operates the
[installer](windows-service.md) from verified, administrator-controlled Program Files.
The non-elevated owner provisions, observes and optionally purges data; the elevated
operator never opens the owner directory or repairs its ACLs.

Credential handling must use the operating system's secure service-enrollment path;
do not store passwords in source, JSON, process arguments, logs, or application DB.
Windows Hello-only and other accounts without supported service logon must fail
installation clearly. Keep foreground execution under the owner as a developer mode,
not a hidden privilege-elevation fallback.

SCM stores the password as an OS-managed LSA secret accessible to administrators
and SYSTEM. Use a unique owner password; rotate by re-enrolling through Windows.
SCM configuration and System event `7045` can expose the owner SID/account,
absolute profile/data path and temporary attempt GUID to local readers with access.
Do not publish that output. Service start/stop, configuration and deletion remain
administrator/SYSTEM-only; delegating control needs a new ADR. `SeServiceLogonRight`
is account-wide, not scoped to this service. A grant needs explicit consent and
protected provenance. Uninstall retains both storage and the grant by default;
uncertain or preexisting rights must not be revoked by this tool.

This model must be verified on the supported account types before Phase 3 is release-ready.
Changing to a broker/impersonation design requires a new ADR and security review.

Foreground admits local/domain and Entra owner SID shapes, excluding well-known
system, service, and built-in non-owner accounts. That is a developer check, not
installed-account verification. Installed mode verifies the primary token, Service
logon session, unlinked local SAM account, and least-privilege policy against
the independently enrolled owner before opening storage. No fallback account,
impersonation for storage or other resource access, or enabling backup/restore
privileges is permitted. The proposed
account matrix in [ADR-016](decisions/016-service-owner-validation.md) remains gated
on approval and live SCM evidence.

## Local IPC admission

Before normal startup opens storage, the worker verifies the primary process
token user used for the pipe descriptor; installed mode also requires it to
match the independently verified owner. The [local query and control pools](ipc-contracts.md#hosted-transport)
use a protected DACL containing only the owner and SYSTEM and reject remote
clients at creation. Only the owner has create-instance access. Each name
must be claimed as the first instance. If a name is occupied or otherwise
unavailable, the worker does not join it or weaken permissions; it keeps
indexing and retries the secured pair.

LFI-053 checks the accepted pipe's client SID using a temporary identification-level
thread token, reverts on the same thread before any resource access, and checks a
separate query or control capability. SYSTEM's DACL entry does not authorize a
session. Clients check the connected pipe's owner, protected DACL, and OS server
identity before loading a capability. The foreground instance UUID only routes a
connection; trusted handle composition is test-only. Neither a SID nor a predictable
name is a credential.

Each request checks the bound credential at admission and before reply release.
Query responses also need a still-authorized declared scope. The 1.1
`get_dashboard_status` and 1.2 `get_owner_activity` reads are wired only on owner
control and subject to both credential checks. The dashboard omits scan UUIDs;
only owner activity can include a validated scan UUID to match a run with a
redacted worker diagnostic. Neither reads raw logs or sends paths, file IDs,
stored text/errors, credentials, or physical identifiers. Unknown legacy job
text cannot become a wire reason without an exact allowlist match.

After an installed connect-unavailable error, the activity client can query
the fixed service name with read-only `SERVICE_QUERY_STATUS` and report a
last-observed category. It neither probes arbitrary services nor authenticates
a pipe by this observation. LFI-062 also wires owner control operations to list,
enroll, enable/disable, remove, and reindex roots.
See [ADR-029](decisions/029-owner-activity.md) and
[ADR-027](decisions/027-owner-root-management.md).
The [directory browse queries](decisions/028-grant-scoped-directory-browse.md)
use admitted root grants, indexed visibility, and fresh bound NTFS handles before
releasing metadata. They do not enumerate live children, read bytes, or disclose
absolute paths, physical identifiers or digests. The
[metadata search query](decisions/034-grant-scoped-metadata-search.md) matches
only indexed names and relative paths and uses the same metadata verifier. The
[content search query](decisions/033-grant-scoped-content-search.md) requires
content consent even for matches without an excerpt. Desktop displays inert text
and relative source references without opening files or addresses. Pause, raw
file reads and other query handlers remain unwired, and normal deployments cannot
provision credentials yet.
LFI-066 also wires local settings and exclusion edits on owner control. Their
writes recheck the bound control credential's ID, endpoint, enabled state,
generation and digest in the same writer transaction as the change. Revocation
after commit withholds the reply; the client reloads rather than replaying the
write. See [ADR-031](decisions/031-owner-settings-and-exclusions.md).
See [ADR-024](decisions/024-ipc-identity-and-authorization.md) for trust limits and
non-disclosing failures. Same-user tests do not prove installed SCM, cross-user,
remote, or lookalike rejection; the [approved VM gate](development-guide.md#approved-ipc-identity-vm-checks)
remains open.

Desktop activation from another process of the same user is untrusted, means only
Open, and grants nothing; see [ADR-030](decisions/030-desktop-tray-lifecycle.md).

## Root consent and revocation

Consent identifies an exact root, its canonical identity, and the current policy.
The LFI-020 application operation is for a trusted owner caller, not an IPC endpoint.
It checks the current Windows identity, resolves a fixed local NTFS volume, and opens
each component relative to its verified parent without backup intent or link following.
All components (up to 256 below the drive root) must be online, non-reparse and
case-insensitive. The final handle requires list access and must resolve to the
selected drive path. Handles remain pinned through the SQLite transaction. New roots
start disabled at policy revision 1; a repeat cannot silently rebind a replaced root.
Registration is a point-in-time check, not authorization for a later read or scan.

LFI-021 reopens only explicitly selected, enabled registrations on fixed local NTFS.
It compares the opened root's canonical path (ignoring case), volume and file ID
with enrollment, then releases the volume and ancestor handles. It opens each
descendant relative to its verified parent, without backup intent or follow/recall,
and checks its type, ID, volume and case-sensitivity before listing. Windows
rejects combining the directory-only open option with no-recall, so a replacement
file may be opened briefly for verification but is never read or traversed. Directory
scan handles share read and write, not delete: held directories cannot be renamed,
moved or deleted. NTFS can also block an ancestor rename while any descendant handle
is open.

Discovery-only walks treat regular-file listings as hints and do not open those
files. LFI-022 metadata collection opens only the listed name relative to its
verified parent with attribute access and synchronization, no link following,
recall, or backup intent. It checks the opened object's type, safety attributes,
volume and ID and reads no file bytes. File handles are closed before persistence;
they provide no rename protection. Directory handles keep the LFI-021 lifetime.
Hard links are observed only by their in-root names; other links are not located
or opened.

Reparse and offline/recall entries are not traversed or emitted. Unless intentionally
pruned by policy, these and normalized-path conflicts count as coverage gaps; safe
siblings still proceed.
On a directory conflict the crawler skips its descendants. A coverage gap prevents
exhaustion. The collector writes metadata only for the active scan and current
root policy. It neither finalizes the scan nor permits deletion.

LFI-023's opt-in hash mode reads only an eligible file's unnamed data stream, using
a read-only handle opened relative to its verified parent. It verifies the actual
file before and after the read. The handle can deny writers and replace-on-save
until the read and final check end; it is closed before waiting for SQLite. The
non-waiting oplock option can still initiate a break, and synchronous native calls
can delay cancellation. Existing writable mappings and attribute-only handles
are not excluded by share mode. Known file-level I/O failures defer or discard
work for that file. Recognized volume failures, including an unrecognized volume
(`STATUS_UNRECOGNIZED_VOLUME` `0xC000014F` or `ERROR_UNRECOGNIZED_VOLUME` `1005`),
stop the walk even if the per-file deadline has elapsed. Other unclassified
errors also stop the walk. No retry follows a link or hydrates a placeholder.

LFI-024 matches rules from a bounded root- and revision-specific snapshot before
opening child objects. After checking depth and whether a listed name can match a
valid rule, recursive matches and exact non-directory matches skip without an
open, even when marked offline or reparse. Exact directory rules exclude only
the directory entry; descendants remain eligible. The walker verifies such a
directory before listing it. An exact-excluded directory link, placeholder or
unsupported case-sensitive directory still leaves a gap. If two verified
traversal-only directories reach the same normalized key in one walk, the second
is not listed and the walk reports a normalized-path conflict. Depth and malformed
names cannot be bypassed by a rule.

Rules match enumerated long names, not 8.3 aliases or physical identities. Other
hard-link names remain eligible. Unicode normalization forms are distinct, and
.NET invariant uppercase may differ from a volume's NTFS case mapping. LFI-066
checks each named component, including the leaf, for a unique long-name match
using the index key on the original verified local fixed-NTFS binding. It does
not guess a Unicode equivalent or use a short alias. An exact directory rule
does not hide that component in the paths of its descendants.

The [owner edit](decisions/031-owner-settings-and-exclusions.md) checks additions
and changes through pinned, verified parent directories, with no content read
or leaf open. An opaque leaf may be pruned by its name record. This metadata-only
exception also applies to a disabled or paused registration so an owner can
pre-exclude names without enabling indexing. No scan or watch is admitted by
verification. An unverified binding or storage overlap rejects additions and
changes. A confirmed pure removal can commit without filesystem access. An
enabled root that later verifies uses only its saved rules, not a failed draft.

Edits advance the root policy revision and invalidate newly excluded index
data in one transaction, independent of later scans. Unmatched files can still
be hashed. Snapshot and eligibility lookup failures fail closed. Before reusing a digest or opening the
hash capability, check the current scan, file revision and exclusion policy;
publication independently checks them transactionally. A rule change can race an
already admitted read, but the stale result cannot be published.

A stored digest is sensitive derived content, not live proof or authorization.
Repeat scans compare the full native NTFS change time before reusing a digest,
so preserving the last-write time alone cannot hide a change to that marker.
This is not a content snapshot: a write after the final verification can precede
publication, and a change that leaves the marker and all other metadata unchanged
can escape detection. Future readers must independently verify live access and
freshness before using a digest.

The walker checks policy before root verification and before reporting eligible-scope
exhaustion, with routine checks no more often than every 250 ms, including during
cooperative consumer waits. An observed revocation stops delivery. Scheduling, a
repository read or a synchronous native call can delay observation and cancellation; polling
is not an instantaneous revoke or a hard I/O timeout. Later commit and query checks
must remain independent of polling.

Once a root leaves `scanning`, the existing run can no longer write file entries,
sweep unseen entries, or update the root on finish, even if the root resumes
between policy reads. Only a new bound generation can return the root to `scanning`.
While its bound scan row is still running, the old run can checkpoint its own gap
counts and close that row with a non-success status and a redacted reason.

LFI-040 binds recursive notifications to the actual verified root handle, with
no link traversal, recall, or backup intent. The leaf shares delete; the watcher
does not pin the ancestor chain after binding. Refresh checks the live handle and
periodically verifies the current name and list access with a new relative open.
LFI-041 delivers notification names only for bounded, in-process lexical checks and
debounce against the current exclusion revision. The guarded database keeps normalized
relative keys only in bounded active recheck slots, including pacing-only reservations
with no pending demand. A terminal failure can reserve its key for 60 to 300 seconds;
an available writer expires the reservation, and eviction or revocation can retire
it earlier. Raw names, stream names, alias-shaped keys and excluded keys are not
persisted as job payloads. The failed job itself retains no key; payload retirement is
logical, not secure erasure. Names and keys stay out of diagnostics, status, IPC and MCP.
No notification authorizes inventory changes or byte reads on its own.

Disable/removal and access drift stop observation on detection, not instantaneously.
Owner root controls signal a post-commit refresh; the enqueue transaction
independently rejects revoked state or stale policy even before a watch drains.
Fresh verification before enqueue is a point-in-time check. An ineligible,
replaced, or disconnected binding is not re-enrolled, and watcher failure does not
purge cached rows or grant access to them. The dispatcher independently
reopens the root and verifies a bounded chain of matching long names, never
traversing reparse points or case-sensitive directories. It checks for revocation
before and during lookup or hashing, drains cancelled I/O, and fences publication
on the current lease, file revision, generation, ancestry and policy. Runtime
root work also probes the enrolled binding before starting a scan. Only the
independently verified, gap-free end under the current generation and policy
permits a sweep. Failed probes, recovery, partial scans, and reconnect notices
cannot purge prior rows or grant access. Neither native verification nor SQLite
checks imply a filesystem snapshot. See
[ADR-018](decisions/018-verified-windows-root-watches.md),
[ADR-019](decisions/019-bounded-watcher-hints.md),
[ADR-020](decisions/020-durable-path-rechecks.md) and
[ADR-021](decisions/021-root-reconciliation-dispatch.md).

Selecting a root does not grant an MCP client access to it. Every client/root pair
gets a separate grant, metadata first; extracted content is an additional opt-in.

Reject unsupported/offline/reparse paths rather than hydrating or following them.
Revalidate live access and content consent at query time; never expose cached
content or digests simply because indexing used to be allowed. Disabling a root
or marking it offline or access denied clears cached digests and extracted content.
Root removal gates queries and cascades dependent records in one transaction.
Revocation is not delayed until the next scan.
The first mutating statement is the cancellation cutoff for owner control
transactions; a timed-out cleanup may still settle. Verify the registration
state over authenticated control before issuing another command. See
[ADR-027](decisions/027-owner-root-management.md).

A non-success scan diagnosis (including `root_access_denied`) does not itself
purge cached rows or authorize their use. Independently proven loss of the
registered directory on its bound fixed NTFS volume immediately fences filtered
reads and file writes at commit, then clears cached data in bounded transactions.
Do not treat an unverified replacement as enrollment. A verified newer scan can
reopen the original binding; retained rows below its visible generation stay
hidden. Partial coverage alone never sweeps unseen entries.

Revocation relies on explicit state and grant guards, service identity checks
(LFI-034), and live access checks at the query boundaries (LFI-063/075). Enforce
the cache fence and generation floor in addition to grant, policy and revision
checks. Neither raw repository lookups nor FTS matches are authorization.

Search live-verifies every eligible corpus file before it can affect matches,
excerpts, BM25 statistics, fixed limits or paging. The leaf probe proves
current read-data access, physical identity and stored NTFS change time on the
same handle without reading bytes or hydrating placeholders. A second SQLite
snapshot checks root policy/fences and every stored content witness before
ranking; IPC rechecks the credential and all affecting root grants after
encoding. Corpus limits fail closed instead of ranking an unverified subset.
These are point-in-time checks, not an atomic constraint over SQLite and NTFS.

The service resolves its FTS5 auxiliary from the already loaded SQLite provider
module, checks the ABI, registers per lease and fails closed on error. It does
not load an extension or a second DLL. Shared posting lists and SQLite/NTFS
contention can still affect latency or deadline outcomes. This is not a
constant-time search. Diagnostics expose stable reasons, counts and correlation
IDs, not queries, paths, excerpts, witnesses or exception details.

Logical deletion does not guarantee physical erasure from SQLite free pages, WAL,
backups, storage snapshots, or an SSD. Provide an explicit purge/checkpoint procedure,
document backup retention, and recommend full-disk encryption. Do not promise secure
erase. A copied index needs the same protection as the original documents.

## Data at rest

SQLite is **not encrypted by default**. V1 relies on Windows ACLs and recommends
BitLocker/device encryption for the host. App-level encryption is not claimed.
DPAPI protects local profile capabilities only, not SQLite text or embeddings.
Full-database encryption requires a reviewed provider, key-recovery policy, and ADR.

Resolve a per-owner, non-roaming data directory, reject synchronized/reparse storage,
and restrict the directory plus DB/WAL/SHM/backup files before writing. Fail closed
if safe ACLs cannot be established. The worker verifies owner-restricted log ACLs
(including inherited rules) before writing, using the existing owner/SYSTEM/Administrators
policy. It disables the file sink on unsafe ACLs or identity instead of changing permissions.
Never rely on `.gitignore` as a security control.

The LFI-010 connection factory currently restricts Windows storage to the current
owner's Local Application Data directory, rejects known sync roots exposed through
standard environment variables, verifies the owner/DACL on the data directory and
existing database sidecars, and pins directory/database identities while the factory
is alive. Installed mode further requires a preprovisioned directory, exact owner
SID, and a DACL on the verified handles allowing only that SID, SYSTEM, and
Administrators. The directory must grant the owner inheritable file read/write
access without an inheritable deny of those rights. Opens verify effective
directory create/cleanup and existing reserved-file read/write access. Preflight
holds the same lease as the normal worker; it verifies reserved names without
enumerating unrelated files and never repairs permissions. It cannot identify
arbitrary sync software, and known sync environment variables may be absent
under SCM. Provisioning needs explicit selection of a nonsynchronized location.

Worker ownership is per database, using an exclusive, verified lock file under the
guarded data directory. It does not isolate a malicious process already running as
the owner. Before scanning or watching, compare storage's pinned canonical volume
path with registered roots at component boundaries. The same directory, ancestors and
descendants are skipped, including storage reached through a short-name alias.

Diagnostic slots are service-owned and size-bounded. Only allowlisted codes, correlation,
numeric details, and finite status values are written; paths, file contents, queries,
credentials, protocol payloads, and exception text are excluded by the event shape.
The owner's local access is not a product channel for Desktop or MCP. Future access
by either process must go through authorized IPC, never a direct filesystem read.

Use cryptographically random client capabilities, store only their hashes in SQLite,
and protect the per-client local credential with owner-scoped DPAPI. Do not put the
secret in an MCP command line or check it into a client example. Owner-level malware
can still read/use those capabilities; client registration is least privilege for
cooperating clients, not hostile same-account sandboxing.

## Local-only operation and agents

The application has no runtime HTTP client, telemetry exporter, automatic updater,
cloud inference, or automatic model download. Installation/dependency restore is a
separate, intentional developer/administrator operation.

MCP sends information to the requesting process. Once a permitted client receives
data, this application cannot control its subsequent use. For strict local-only use,
run both the agent and its model locally and verify their network configuration.
A client-supplied claim that it is local is not enforceable proof. Connecting a
cloud-backed agent changes the end-to-end privacy boundary and is outside strict
local-only mode, even though this application itself makes no network requests.

Copilot CLI is a **development assistant**, not a privileged indexing component.
Do not ask it to inspect personal test folders, production indexes, or real document
contents. Only source code, design documents, and synthetic fixtures belong in
development prompts and CI.

## Reporting

Do not include real paths, credentials, index databases, or document contents in issues.
Use a minimal synthetic reproduction. Keep sensitive reports in an owner-approved
private channel; this private repository is not a guarantee that every collaborator
is authorized to see personal files.
