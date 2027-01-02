# ADR-007: Standard MCP stdio

Status: Accepted baseline; implementation Phase 8.

Use the official C# MCP SDK with standard UTF-8 newline-delimited stdio. Negotiate
protocol versions explicitly. Reserve stdout for MCP, stderr for redacted diagnostics.
Expose the specified tools, resources, and prompts without an HTTP listener or sampling.

Custom Named Pipe MCP transport would reduce interoperability; Named Pipes is only the
internal adapter-to-service transport. Pin and test the SDK's supported protocol
versions and real stdio behavior, not just the JSON Schemas.

## LFI-080 executable

Use the official Core SDK directly, rather than its hosting or web packages, to
keep configuration and logging providers out of the adapter. The
[MCP contract](../mcp-contracts.md#lifecycle-and-transport) records the exact SDK
and wire revisions and the process checks. The `2025-11-25` lifecycle uses a
counter-offer for a mismatched `initialize` version and rejects discovery probes
for the unsupported 2026 revision before a session is established. This is the
first running MCP entry point, so no prior client-visible behavior regresses.
The Phase 8 tool, resource and prompt contracts are unchanged and not served yet.

## LFI-081 input and disconnect handling

Wrap the SDK input stream with a 1 MiB per-line byte limit and cancel the session
on EOF. Oversized lines, and input containing byte `0xFE` or `0xFF` (never valid
UTF-8, but present in the UTF-16/32 byte-order marks the SDK reader would honor),
cancel the session and fail closed with a redacted diagnostic. This adds a
finite transport limit: clients must keep each encoded line within it and wait
for responses before closing stdin. The SDK's newline framing, protocol version,
and Phase 8 tool, resource, and prompt schemas are unchanged. Existing clients
that send larger lines or close stdin while awaiting a response must change their
behavior; no IPC-backed tools are exposed yet.
