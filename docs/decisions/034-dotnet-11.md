# ADR-034: .NET 11 without an SDK pin

Status: Accepted. Supersedes the runtime version and SDK selection in
[ADR-002](002-dotnet-10.md).

## Context

`global.json` restricted builds to .NET 10 SDKs. Without it, a .NET 11 SDK compiles
the `net10.0` projects, but tests and hosts cannot start on a machine that has only
the .NET 11 runtime.

## Decision

Remove `global.json` and target `net11.0` in every project. Use stable SDKs only;
CI installs `11.0.x`. Remove the direct `System.Text.Json` reference because the
.NET 11 shared framework supplies it and restore rejects the redundant reference.

## Alternatives

- Keep `net10.0` and only remove the pin: requires installing the .NET 10 runtime too.
- Pin .NET 11 in `global.json`: selects SDKs predictably, but keeps a pin.

## Consequences and compatibility

- The SDK is the newest installed one. Nothing in the repository blocks a preview or
  a later major version; contributors must check `dotnet --version`.
- Framework-dependent deployments need the .NET 11 runtime on the target machine.
- IPC, MCP, configuration, and database contracts do not change.
- Measurements recorded in other documents on .NET 10 have not been repeated.

## Validation

Locked restore, build, tests, and formatting on Windows CI. Installed-service and
WinUI interaction checks are not covered by CI.
