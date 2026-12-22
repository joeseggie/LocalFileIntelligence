# ADR-032: Verified local extraction contract

Status: Application contract implemented for LFI-070 (#44). The isolated
worker, format adapters, job admission and settlement are not wired.

## Context and decision

[ADR-010](010-local-processing.md) requires local, isolated extraction without
Office automation, cloud conversion, network access, or active content.
Use an Application port that takes an immutable request bound to one
`IVerifiedExtractionSource`. The caller owns that single-use source until
extraction and cleanup finish. The port carries no path, stream, native handle,
or operation to open one. A raw OS handle at the Application boundary would
not prove provenance, access rights, or that its bytes match the request.

Admission binds a running extract claim, the corresponding file entry, and the
verified observation before selecting a format or accepting a size. An unrelated
or malformed claim is a caller error, not a reason to cancel another job.
Revisions, root policy, eligibility, physical identity, byte length, stored UTC
timestamps (millisecond precision), and the native NTFS change time must match.
Absent native evidence fails closed. Matching observations are not authorization.
The final extension token classifies `.txt`, `.md`, `.json`, `.xml`, `.csv`,
`.pdf`, `.docx`, `.xlsx`, and `.pptx` as candidates, case insensitively. Legacy
Office (`.doc`, `.xls`, `.ppt`) and macro-enabled variants (`.docm`, `.xlsm`,
`.pptm`) are unsupported; source extensions are LFI-072. A candidate with no
registered adapter is a skip, not a worker outage.

The [engineering limits](../technical-specification.md#initial-engineering-limits)
are defaults and ceilings: 16 MiB input, 2,097,152 UTF-16 code units output,
and 10 seconds. Callers may choose smaller positive budgets. The future child
protocol caps the raw UTF-8 text frame at three bytes per allowed UTF-16 unit
(at most 6 MiB, with separately bounded framing), before allocating and strictly
decoding. This is not a reduction of the text limit. Reject invalid Unicode and
embedded NUL without returning partial text. Successful text is untrusted data,
never a command. Its provenance uses the prepared revisions, format, and the
host's clock and registered extractor ID/version, never child-supplied values.
Do not log extracted text, paths, physical identities, or parser diagnostics.

## LFI-071 handle and deadline obligations

`WindowsVerifiedPathReader.OpenedFile` retains a verified parent chain, long
leaf name, and `FileSnapshot`, not a content handle. Transfer that state once
to a private Infrastructure extraction capability, invalidating the old owner.
On failed transfer the original owner retains it. Reject foreign, reused or
disposed capabilities. For an admitted request, the capability opens the
verified leaf relative to its verified parent, with `ReadData | ReadAttributes
| Synchronize` and `FileNonDirectoryFile | FileOpenReparsePoint | FileOpenNoRecall
| SynchronousIoNonAlert`. Never open by absolute path or follow links; do not
widen metadata opens or reuse the overlapped hash handle. Allow read, write,
and delete sharing so extraction does not block ordinary saves.

Compare the opened snapshot (including native change time) before passing
only the required read rights to the restricted child, and on the same handle
after draining the child. No name or parent, database, or credential handle is
passed. Recheck the root, ancestor/name binding, and live access before
publication; a save, rename or replacement can invalidate the result. This
is not a filesystem snapshot. Keep restricted-token and network denial separate
from Job Object limits; the fixed worker memory ceiling is 256 MiB. A confirmed
memory-limit breach is `extract_memory_limit`, not a generic crash.

Use one extraction worker and an extract-only claim with a 60-second lease.
Start the child only when its budget and cleanup/settlement margin fit before
lease expiry. `job_deadline` covers enclosing verification and settlement;
`extract_deadline` covers child startup through the validated response. On
caller cancellation, propagate cancellation after drain rather than report a
timeout. Both deadlines reject late or partial output; do not assume hard
timeouts for native filesystem calls.

## Settlement and compatibility

The contract proposes an outcome, not a committed transition.
Following [ADR-020](020-durable-path-rechecks.md), the LFI-071 writer fences every
transition on lease owner/attempt/expiry and current file revision, policy,
consent/exclusions, and cache/visibility. At success it writes the entry statuses
and matching `file_contents` row in one transaction. Follow-ups are durable:

- Stale and already retired work may cancel without a successor. After a
  fault-free stop or cooperative cancellation, cancel and reinsert still-current
  demand atomically with the previous due time/retry reason and without charging
  the interrupted attempt. Do not revive revoked work. An unsettled or faulted
  stop leaves lease recovery to charge the attempt.
- Changes, unresolved bindings, and absence of a still-indexed file need a paced
  path recheck, or a queued root marker if path work cannot be admitted. Require
  durable same-policy demand before completing the extract job; otherwise leave
  it unsettled for lease recovery. The extractor does not retire entries.
- Unsupported formats, missing registrations, and known oversize input complete
  as expected skips and write `unsupported` for the current entry revision.
  Keep the typed distinctions out of job errors. Gate readmission on that
  status under the same revision and effective extraction policy. New metadata
  resets extraction status; LFI-071 must also reconsider matching unsupported
  entries durably and in bounded batches on a raised input budget or a new
  format, adapter, or version, including across restart.
- Reuse existing verification/storage reason codes. Retry transient busy,
  unavailable or unverified roots, enclosing job deadlines, child deadlines,
  and crashes with 30- and 60-second delays; the third attempt is final.
  On host startup/isolation failure, retry the discovering attempt and hold
  only extraction admission until a bounded readiness probe succeeds.
  Permanent access/read/protocol failures, malformed/protected input, and
  limits hit during extraction fail without retry. A lost lease or denied
  storage guard cannot settle.

Ship the exact typed writer allowlist and Activity classifier together in
LFI-071. Per [ADR-029](029-owner-activity.md), `extract_host_unavailable`
projects as `ServiceOrStorage`, other known extraction tokens as `Extraction`,
and reused verification/storage tokens keep their narrower categories, for
retries and failures as applicable. Keep the existing fallback for legacy failed
extract rows. Do not use `file_entries.last_error`, logs, or new wire tokens.
No IPC/MCP, schema, package, or current worker behavior changes with LFI-070.

## Evidence and remaining work

Synthetic contract tests cover source admission, Unicode limits and provenance,
settlement and token compatibility, and the path-free public surface. They do
not exercise a child process. LFI-071 needs synthetic tests of handle transfer
and disposal, concurrent saves and replacement, access and network denial,
process budgets and cancellation, and durable skip/stop/recheck settlement with
the persisted Activity projection. These do not replace separately approved
installed-service or Phase 7 acceptance.
