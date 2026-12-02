# ADR-016: Validate the enrolled owner in the installed worker

Status: Implemented in LFI-034 ([#24](https://github.com/joeseggie/LocalFileIntelligence/issues/24));
proposed account support requires owner approval and approved Windows 11 VM evidence.
Extends [ADR-003](003-windows-service.md) and [ADR-009](009-selected-folders.md).

## Decision

Pin the independently enrolled owner SID in administrator-controlled SCM
configuration. The worker must read its primary process token and prove an exact
SID match, a Service logon for that SID, and an unlinked local SAM account. Bind
the logon session's account domain to the local machine's account-domain SID
and name. Use local `NetUserGetInfo(23)` for the SID match; level 24 is only
for the Internet-linked flag because it does not define the SID for an unlinked
account. Do not query remote account authorities or fall back on lookup failure.

The proposed support matrix is a standard, password-backed local owner with
service-logon rights and a usable local profile. Reject built-in and privileged
accounts, privileged group membership (including deny-only), domain/Entra and
Microsoft-account-linked identities, and unverifiable facts. Windows Hello alone
is not a service credential. If SCM cannot start the process, the installer must
report a redacted start failure rather than relying on a worker result. Neither
the process's elevation flag nor its integrity level proves a privileged identity.

Allow only `SeChangeNotifyPrivilege`, `SeIncreaseWorkingSetPrivilege`,
`SeShutdownPrivilege`, `SeTimeZonePrivilege`, `SeUndockPrivilege`,
`SeImpersonatePrivilege` and `SeCreateGlobalPrivilege` in the token. Reject all
other privileges, even disabled ones. The validation path does not impersonate
or enable privileges. `SeImpersonatePrivilege` is tolerated in default service
tokens, but it raises privilege-escalation risk if the process is compromised.
LFI-031 must validate `SERVICE_CONFIG_REQUIRED_PRIVILEGES_INFO` with only
`SeChangeNotifyPrivilege` for both temporary and permanent entries, with no
per-service SID. Remove `SeImpersonatePrivilege` and `SeCreateGlobalPrivilege`
from the allowlist once the stripped token works in the approved VM; any need
for broader privileges must be reviewed before adoption.

Require preprovisioned, unsynchronized storage below the verified owner's
Windows LocalAppData on fixed local NTFS. Before access, pin the storage and
validate its exact SID ownership, private inheritable access, and real access
rights under the service token. The worker does not create the directory or
repair ACLs. No configuration file or installer token substitutes for the
running token or live filesystem handles.

Recheck installed database storage on each connection open. After startup a
failed check denies the affected scan or status read without stopping the
worker or changing SCM status. This avoids restart loops for a permission
change while still refusing unsafe opens. It is not continuous ACL monitoring
and does not revoke already-open handles.

Use a separate, demand-start SCM entry for the one-shot validation, not a
change to the persistent service or a normal indexing run. It holds the worker
lease while reading a bounded snapshot of root registrations. It does not
migrate, enroll, enumerate, or start indexing. SQLite may update its own
bookkeeping or recover an existing journal; it must not create an index.
Root findings are warnings, not grants; the regular worker still checks
eligibility, storage overlap, and live access when it scans.

## Consequences and compatibility

The SCM command now requires `--owner-sid`. No installer, plaintext credentials,
new IPC, or changes to the foreground or configuration-validation contracts
are introduced. The [ETW/SCM result contract](../technical-specification.md#installed-worker-validation)
requires process binding as well as an attempt ID; an exit code alone is not
proof of completion. The check is point-in-time, not proof of descendant
access, full database integrity, permission after an ACL change, or recovery
after a real Windows shutdown.

Accepting elevated or cloud-linked identities would extend this boundary past
the verified least-privilege model; an installer-only check could not prove the
identity or access that the worker actually receives. Any filtered-token or
broker design needs another ADR and live authorization evidence.

The proposed matrix and LFI-031 installer handoff remain gated on the
[disposable VM checks](../development-guide.md#installed-worker-validation).
The consumer of the installed contract is specified by
[ADR-017](017-windows-service-installation-and-recovery.md).
Synthetic tests neither establish real service-logon support nor authorize
service installation.
