# ADR-017: Windows Service installation and recovery

Status: Tooling implemented in LFI-031 ([#25](https://github.com/joeseggie/LocalFileIntelligence/issues/25));
approved Windows 11 VM evidence is required before release.
Extends [ADR-003](003-windows-service.md) and consumes [ADR-016](016-service-owner-validation.md).

## Decision

- Separate a pure preview from execution. The standard local SAM owner provisions
  private fixed-NTFS LocalAppData storage without elevation. A different administrator
  executes only reviewed, hash-verified native apphosts and scripts in protected Program
  Files. Hash and ACL verification are manual preconditions before staged code runs,
  not checks the executable makes on itself. The installer does not open the owner
  directory or repair ACLs. The helper removes and verifies the absence of debug,
  backup, restore, and take-ownership privileges in its token before operating.
  The executor rejects inherited .NET runtime overrides, allowing only the
  documented CLI-only exceptions. Exclude managed or redirected environments.
- Enroll the exact local credential through Windows, and use only the selected SID.
  Refuse a denial or unresolved account/policy check. Add the account-wide service logon
  right only with explicit authorization and protected provenance. Never infer that
  an existing right belongs to this installer; preserve it on uninstall by default.
- Validate a distinct own-process demand-start registration with no recovery. Attach to
  the pinned local ETW provider before start; decode only the fixed event layout, bind
  to the SCM process instance and attempt, check for loss, and confirm explicit stop,
  SCM status and process exit before accepting. A bounded local listener needs no ETL
  export or runtime manifest discovery. Remove only the verified temporary registration
  and its trace, never a service selected by name prefix. On failure, disable the probe
  and require both confirmed process exit and trace closure before deleting it.
- Create the persistent service disabled, observe one demand-start run with recovery
  off, and wait for owner confirmation of fresh readiness. Configure and read back
  ordinary Automatic and crash-only recovery: two restarts (10 then 30 seconds),
  then none until the one-day failure counter resets. No delayed auto, recovery
  command, reboot, or managed-error retry. Verify default service control permissions
  and only `SeChangeNotifyPrivilege`, without a per-service SID or ACL delegation.
- Disable before uninstall and verify actual process exit and deletion. Keep storage
  and any right unless separately and explicitly removed by the authorized owner
  or administrator respectively. Stop and teardown verify the exact SCM account
  text and ImagePath, including the enrolled SID, rather than requiring the account
  to still resolve in SAM. This does not change the live-account checks for start or
  installation. Uninstall cannot roll back on-disk migrations.

## Alternatives and consequences

Services MMC is useful for inspection but can silently grant a logon right; it cannot
prove provenance or the ETW/stop handshake. `sc.exe` output is localized and its
credential arguments can be exposed. A scoped executor uses a Windows credential,
native configuration read-back, and explicit consent. Delayed auto isn't needed for
this worker; non-crash recovery cannot discriminate between a transient event and a
deterministic access/schema failure. Neither wider privileges nor an alternate account
is a valid way to recover.

This is operator tooling, not a product runtime dependency. It changes no worker CLI,
ETW schema, local IPC, data model, foreground workflow, or Desktop/MCP permissions. SCM
stores the service credential as an OS secret and its command line may disclose the
profile path and SID to local users with read access; it does not carry the password.
Keeping the default read access does not delegate start, stop, or configuration.

Run the [operator and VM checks](../windows-service.md) for real account credentials,
token and ACL enforcement, ETW ABI and timing, full boot, crash recovery, power
transitions, and safe removal. CI parses scripts but does not execute the installer,
exercise live policy, or prove installation on any account type.
