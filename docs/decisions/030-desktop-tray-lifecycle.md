# ADR-030: Desktop tray lifecycle and activation

Status: headless policy implemented in LFI-065 (#42). Native wiring and interactive
acceptance depend on the LFI-060 WinUI shell (#37).

## Decision

Keep one Desktop primary per interactive Windows user and session. A secondary launch
may ask the primary to open its retained window and then exit. Until the primary is ready,
coalesce requests into the initial Open. Same-user activation is untrusted: drop the
payload at the native adapter and emit a parameterless Open. Never parse activation
data or register file or protocol associations. The instance key is not a credential
and grants no service access. Refuse elevated launches before registering a key rather
than relaxing message filtering.

With a working icon, Close hides the window. Minimize also counts as hidden for status
polling. Cancel local reads while hidden rather than reserving a pipe slot or running a
second poller. The tray qualifies degraded, unknown or failed status as the last check;
opening or restoring shows that it is checking until a new outcome arrives. Use static,
product-prefixed text without counts, IDs, timestamps, paths, or raw errors. If the icon
becomes unavailable, keep the window reachable and let Close exit the app.

Exit ends only Desktop. Remove the icon and start canceling reads before releasing the
instance key; wait up to three seconds for the client drain, then finish closing.
Stop processing callbacks once Exit begins. A launch that redirected before key release
may be dropped by the exiting primary; the user may have to launch again. A new primary
can start during the old client's drain, so its first read may contend for the two
control slots. Use the existing transient retry policy, not a cross-process gate.
Continue cleanup after individual adapter failures and surface a redacted Exit result.
Neither confirmation nor explicit Exit during a pending session end hides the window;
the session callback does not wait for the drain.

Retaining the window preserves its native handle and dashboard state without changing
dispatcher shutdown policy. The activation path is a separate decision from ADR-026's
authenticated status operation.

## Compatibility and evidence

This adds no installed worker control, IPC operation, or credential flow.
[ADR-003](003-windows-service.md), [ADR-024](024-ipc-identity-and-authorization.md),
and [ADR-026](026-owner-dashboard-status.md) still govern worker independence and
authenticated status. Headless tests exercise the policy and reconnect through a
synthetic foreground worker. Real AppInstance redirection, native icon recovery,
keyboard/screen-reader behavior, and session shutdown need interactive Windows evidence.
Neither #42 acceptance criterion is closed by the headless slice.
