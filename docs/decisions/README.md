# Architecture Decision Records

The owner's proposed baseline is captured as ADR-001 through ADR-015. These decisions
guide incremental implementation; accepting a design does not mean its runtime
requirements have been implemented or verified.

| ID | Decision |
| --- | --- |
| [ADR-001](001-winui-3.md) | WinUI 3 for native Windows UI |
| [ADR-002](002-dotnet-10.md) | Stable .NET 10 and C# (version superseded by ADR-035) |
| [ADR-003](003-windows-service.md) | Least-privileged independent Windows Service |
| [ADR-004](004-sqlite.md) | SQLite persistence and SQL migrations |
| [ADR-005](005-fts5.md) | External-content FTS5 for initial full-text search |
| [ADR-006](006-named-pipes.md) | Authenticated local Named Pipes |
| [ADR-007](007-mcp-stdio.md) | Standard MCP stdio transport |
| [ADR-008](008-per-agent-process.md) | Independent MCP process per agent |
| [ADR-009](009-selected-folders.md) | Explicit selected-folder indexing |
| [ADR-010](010-local-processing.md) | Local-only indexing and extraction |
| [ADR-011](011-reconciliation.md) | Watcher hints plus reconciliation |
| [ADR-012](012-sha256.md) | SHA-256 content hashing |
| [ADR-013](013-read-only-mcp.md) | Read-only MCP first release |
| [ADR-014](014-communitytoolkit-mvvm.md) | CommunityToolkit.Mvvm |
| [ADR-015](015-defer-semantics.md) | Defer chunks, embeddings, and vector search |
| [ADR-016](016-service-owner-validation.md) | Validate the enrolled owner in the installed worker |
| [ADR-017](017-windows-service-installation-and-recovery.md) | Gate least-privileged service installation and crash recovery |
| [ADR-018](018-verified-windows-root-watches.md) | Bind Windows notifications to verified roots and queue reconciliation on loss |
| [ADR-019](019-bounded-watcher-hints.md) | Normalize and debounce transient hints into guarded root reconciliation |
| [ADR-020](020-durable-path-rechecks.md) | Dispatch bounded durable file rechecks with fenced publication and recovery |
| [ADR-021](021-root-reconciliation-dispatch.md) | Dispatch authoritative root reconciliation without long-lived root job leases |
| [ADR-022](022-stale-record-retirement.md) | Retire proved-absent paths and remove stale cache data |
| [ADR-023](023-versioned-ipc-contract.md) | Define the internal v1 IPC contract and compatibility policy |
| [ADR-024](024-ipc-identity-and-authorization.md) | Verify named-pipe peers, separate capabilities, and recheck authorization before replies |
| [ADR-025](025-ipc-negotiation-and-request-lifecycle.md) | Pin the negotiated IPC version and bound request termination |
| [ADR-026](026-owner-dashboard-status.md) | Serve bounded dashboard status only over authenticated owner control |
| [ADR-027](027-owner-root-management.md) | Verify roots and settle owner-control writes in the worker |
| [ADR-028](028-grant-scoped-directory-browse.md) | Browse indexed directory metadata through verified, grant-scoped query IPC |
| [ADR-029](029-owner-activity.md) | Serve bounded redacted owner activity without exposing raw diagnostics |
| [ADR-030](030-desktop-tray-lifecycle.md) | Keep Desktop tray lifecycle and activation independent of indexing |
| [ADR-031](031-owner-settings-and-exclusions.md) | Save bounded local settings and verified exclusions through authenticated owner control |
| [ADR-032](032-local-extraction-contract.md) | Bind local extraction to verified sources, revision fences, and typed settlement |
| [ADR-033](033-grant-scoped-content-search.md) | Rank and release FTS5 pages within the caller's current content grants |
| [ADR-034](034-grant-scoped-metadata-search.md) | Search and page live-verified names and paths within current metadata grants |
| [ADR-035](035-dotnet-11.md) | Target stable .NET 11 without an SDK pin |

New decisions should describe context, alternatives, consequences, compatibility,
and required validation. Never overwrite a shipped migration or silently widen a
security boundary under an existing ADR.
