# ADR-032: Verified local extraction contract

Status: Application contract implemented for LFI-070 (#44). The isolated
worker, format adapters, job admission and settlement are not wired. Windows
isolation and integration validation remain pending.

Infrastructure contains an internal, unregistered bounded text-decoding
primitive for UTF-8/UTF-16 text, JSON validation, and DTD-disabled XML text
extraction. It is not called by the service and does not satisfy LFI-071.
Its decoded text strips only a leading BOM; text, Markdown, CSV, and JSON
otherwise preserve source characters, while XML returns concatenated text and
CDATA nodes without inserted separators.

## LFI-073 PDF parser groundwork

`LocalFileIntelligence.PdfParsing` holds an internal text-layer adapter over
[PdfPig](https://github.com/UglyToad/PdfPig), pinned to exactly `0.1.16`
(Apache-2.0, no further NuGet dependencies on `net10.0`). No production project
references it, so no shipped process contains the parser; an architecture test
keeps it that way until the isolated worker exists. It does not implement
`IFileExtractor`, admission, provenance or settlement, and no PDF is extracted
or indexed by the product.

The adapter parses strictly and reads only each page's text layer. It does not
read annotations, links, forms, scripts, attachments or images, and performs no
OCR, so an image-only page yields no text. Encrypted documents, including those
that open with an empty password, are protected content. Malformed input and
breaches of the input or output ceiling return no partial text. Line endings are
normalized to `\n`.

PdfPig returns partial output for some damaged data and swallows some decoding
errors, and .NET's zlib reader accepts truncated input. The adapter therefore
decodes only unfiltered streams and chains ending in `FlateDecode` (optionally
preceded by `ASCII85Decode` or `ASCIIHexDecode`) that reach the end of the zlib
stream and have usable, directly specified predictor parameters. Indirect decode
parameters cannot be verified inside a filter and are rejected. Any other chain it must decode,
including a lone ASCII filter, `LZWDecode` or `RunLengthDecode`, makes the
document invalid, as does a page with unbalanced text objects. This rejects some
valid PDFs.

**Completeness is not guaranteed.** These checks cover known silent failures.
PdfPig can still ignore other damaged syntax, for example in form XObjects, font
programs that decode but do not parse, or unfiltered data cut between text
objects. Treat extracted text as best effort, and revisit this before publishing
it to an index.

Review and deployment risks:

- **Not safe in process.** Parsing is synchronous; cancellation is observed only
  while reading and between pages. Input and output ceilings do not bound
  decompressed data, memory, recursion or time. A hostile file may hang, exhaust
  memory or overflow the stack, which ends the process. Only the restricted
  worker with its deadline and Job Object limits can contain this.
- **Filesystem access.** The package's font code can enumerate and read installed
  system fonts. The worker's restricted token must allow or deny this
  deliberately, and both outcomes need testing on Windows.
- **Network.** A metadata inspection of the seven `net9.0` assemblies (the assets
  selected for `net10.0`) found no `System.Net` or `System.Diagnostics.Process`
  references and no P/Invoke imports. This is not proof of network denial, which
  the worker host must enforce and test.
- **Licensing.** Distribution must include the Apache-2.0 license and attribution
  notices for PdfPig. Review them, including bundled font metric resources,
  before the parser ships.
- **Maintenance.** PdfPig is pre-1.0. Repeat this review and the synthetic tests
  before changing the pin.

LFI-073's parser crash and hard-timeout criteria remain **open**. They require the
worker described below, which does not exist. Deep-nesting, reference-cycle and
decompression-bomb fixtures are deferred to that worker's tests.

## LFI-074 Office parser groundwork

`LocalFileIntelligence.OfficeParsing` holds an internal DOCX, XLSX and PPTX text
parser built on the .NET `ZipArchive` and `XmlReader`, with no Office automation
and no new package. No production project references it, and an architecture
test keeps it that way until the isolated worker exists. It does not implement
`IFileExtractor`, admission, provenance or settlement, and no Office file is
extracted or indexed by the product.

Text scope:

- DOCX: body, headers, footers, footnotes and endnotes. Comments, deleted and
  moved-from text, and field instructions are excluded.
- XLSX: worksheets in workbook order, with sheet names, tab-separated cells and
  one line per row. Stored and inline values only, never formulas, so a date
  stored as a number appears as its serial number.
- PPTX: slide text in presentation order, without notes or comments.
- Charts, diagrams and embedded objects are not read.
- Where a file offers markup-compatibility alternatives, the first that yields
  text, or a sheet or slide reference, is used. Required namespaces are not
  evaluated.

Parts are read only from inside the archive and nothing is written to disk.
External targets are never followed: one on a part the parser needs makes the
file invalid, and others, such as hyperlinks, are ignored. Macro parts are not
opened. DTDs are prohibited and there is no XML resolver.

Legacy (`.doc`, `.xls`, `.ppt`) and macro-enabled extensions are already
`UnsupportedFormat` at admission. Under a supported extension, legacy binary or
macro-enabled content is invalid content. A package with an encrypted ZIP entry,
or a compound file holding an `EncryptedPackage` stream, is protected content;
the latter is detected by a heuristic scan of directory entries.

The input and output ceilings apply, and no partial text is returned on failure.
The parser also limits the archive to 10,000 central-directory records, total
inflated bytes to four times the input ceiling, XML depth to 256, and
relationships, sheets, slides and shared strings. Each part is read once, and its
recorded length and CRC-32 are verified.
Central-directory records are walked within validated end-record bounds before
opening the archive; ZIP signatures in payloads and comments do not count as
entries. Split archives, ZIP64 records, and ambiguous end records are rejected.
Spreadsheet shared strings and cell values use a separate staging allowance
bounded by the inflated-input ceiling. The output ceiling applies only to
emitted text, after decoding SpreadsheetML escapes, not to unused shared strings
or their encoded representation. Separators from a discarded alternative do not
count. The shared-string table is flattened once for
indexed lookups. This temporarily duplicates the bounded table in memory and
can cause large workbooks to exceed the worker memory ceiling.

Review and remaining risks:

- **Not safe in process.** Parsing is synchronous, and the ceilings do not fully
  bound memory or time inside the ZIP and XML libraries, for example very large
  attribute values or names. Only the restricted worker with its deadline and
  Job Object limits can contain this.
- **Completeness is not guaranteed.** Data cut short with a matching forged
  length and CRC-32 cannot be detected, and overlapping ZIP entries are limited
  only in aggregate. Treat extracted text as best effort.

Worker integration, hard timeout and memory containment, and Windows isolation
checks remain **open**.

## Context and decision

[ADR-010](010-local-processing.md) requires local, isolated extraction without
Office automation, cloud conversion, network access, or active content.
Use an Application port that takes an immutable request bound to one
`IVerifiedExtractionSource`. The caller owns that single-use source until
extraction and cleanup finish. The port carries no path, stream, native handle,
or operation to open one.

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
LFI-071 owns the WindowsService host registration mapping formats to local
adapters and their extractor IDs and versions. A registration or version
change triggers the bounded reconsideration below.

### LFI-072 source-extension groundwork

The Application's internal `SourceCodeExtensionCatalog` is an explicit,
case-insensitive list of source-like extension tokens for future plain-text
adapters. It is not consulted by `ExtractionRequest` or any production
admission path; a match does not make a file eligible for extraction. The
provisional list is `.adb`, `.ads`, `.asm`, `.bash`, `.c`, `.cbl`, `.cc`, `.clj`,
`.cljs`, `.cljc`, `.cob`, `.cpp`, `.cs`, `.cts`, `.cjs`, `.cr`, `.cxx`, `.d`,
`.dart`, `.ex`, `.exs`, `.f`, `.f03`, `.f08`, `.f90`, `.f95`, `.for`, `.fs`,
`.fsi`, `.fsx`, `.go`, `.graphql`, `.gql`, `.h`, `.hh`, `.hpp`, `.hrl`, `.hs`,
`.hxx`, `.java`, `.js`, `.jsx`, `.kt`, `.kts`, `.lhs`, `.lua`, `.m`, `.mm`,
`.mts`, `.nim`, `.php`, `.pl`, `.pm`, `.ps1`, `.psd1`, `.psm1`, `.proto`,
`.py`, `.pyi`, `.pyw`, `.r`, `.rb`, `.rs`, `.s`, `.scala`, `.sc`, `.sh`, `.sql`,
`.sv`, `.svh`, `.swift`, `.t`, `.ts`, `.tsx`, `.v`, `.zig`, and `.zsh`.
The catalog accepts extension tokens, not filenames; extensionless names and
compound suffix strings such as `.d.ts` are not tokens it recognizes. A caller
that supplies only the final token `.ts` receives the `.ts` classification.

This groundwork does not implement extraction, provenance, source admission,
worker registration, persistence, or reconsideration of previously skipped
files. LFI-071 must wire the isolated worker, adapters, and fenced settlement
before source extensions can become eligible. The candidate list is not a
binary or minification detector; the future adapter must define explicit
bounded outcomes for binary, oversized, and invalidly encoded input. No
compilation or execution is performed by this catalog.

The [engineering limits](../technical-specification.md#initial-engineering-limits)
are defaults and ceilings: 16 MiB input, 2,097,152 UTF-16 code units output,
and 10 seconds. Callers may choose smaller positive budgets. The future child
protocol caps the raw UTF-8 text frame at three bytes per allowed UTF-16 unit
(at most 6 MiB, with separately bounded framing), before allocating and strictly
decoding. This is not a reduction of the text limit. Reject invalid Unicode and
embedded NUL without returning partial text. Successful text is untrusted data,
never a command. Its provenance uses the prepared revisions, format, and the
host's clock and registered extractor ID/version, never child-supplied values.
The host must discard any success for which `Success.IsFor(request)` is false,
even if the underlying file and policy are still eligible. This check binds
output to the exact request, including its source revision, format, and budget;
it does not replace the live publication fences.
Do not log extracted text, paths, physical identities, or parser diagnostics.

## Alternatives considered

- A native handle at the Application boundary would not prove it came from the
  verified reader, what rights it grants, or that it matches the request.
- A stream would expose byte access to the caller but would not identify an
  OS object that can be transferred read-only to a restricted child.
- Passing a path would let a parser reopen a different object after metadata
  verification. Untrusted parsers never receive names.
- In-process parsing gives a parser the service's privileges and cannot enforce
  its time or memory budget independently of the service.
- Denying write sharing as hashing can would reduce in-place write races, but
  could block saves for the duration of a parser attempt and would not exclude
  existing writable mappings. Allow read, write, and delete sharing and recheck
  both the opened object and its binding.

## LFI-071 handle and deadline obligations

`WindowsVerifiedPathReader.OpenedFile` retains a verified parent chain, long
leaf name, and `FileSnapshot`, not a content handle. Transfer that state once
to a private Infrastructure extraction capability, invalidating the old owner.
On failed transfer the original owner retains it. Reject foreign, reused or
disposed capabilities with `ArgumentException`, `InvalidOperationException`,
or `ObjectDisposedException`, respectively. Source drift is `FileChanged`.
Expected adapter failures are typed results; they cannot claim preflight,
lease, or Storage outcomes. Surface unexpected implementation faults and let
lease recovery account for the attempt; do not guess at a file failure.

For an admitted request, the capability opens the verified leaf relative to its
verified parent with `ReadData | ReadAttributes | Synchronize` and
`FileNonDirectoryFile | FileOpenReparsePoint | FileOpenNoRecall | SynchronousIoNonAlert`.
Never open by absolute path or follow links; do not widen metadata opens or
reuse the overlapped hash handle. Allow read, write, and delete sharing so
extraction does not block ordinary saves.

Compare the opened snapshot (including native change time) before passing
only the required read rights to the restricted child, and on the same handle
after draining the child. No name or parent, database, or credential handle is
passed. Recheck the root, ancestor/name binding, and live access before
publication; a save, rename, or replacement can invalidate the result. Writes
not detected by the before/after observations can still yield mixed-revision
text that remains indexed until a watcher or verified scan observes the change
and re-extracts it. This is not a filesystem snapshot or a guarantee of
detection. Record the sharing and recovery limits in the [security model](../security.md)
when LFI-071 implements this path. Keep restricted-token and network denial separate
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

Synthetic contract tests cover source admission, Unicode limits, request binding,
provenance, settlement and token compatibility, and the path-free public surface.
They do not exercise a child process. LFI-071 needs synthetic tests of handle
transfer and disposal, concurrent saves and replacement, access and network denial,
process budgets and cancellation, and durable skip/stop/recheck settlement with
the persisted Activity projection. These do not replace separately approved
installed-service or Phase 7 acceptance.
