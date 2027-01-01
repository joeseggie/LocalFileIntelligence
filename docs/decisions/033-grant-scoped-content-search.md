# ADR-033: Grant-scoped content search

Status: implemented for LFI-075 (#49). Extends
[ADR-005](005-fts5.md), [ADR-023](023-versioned-ipc-contract.md),
[ADR-024](024-ipc-identity-and-authorization.md), and
[ADR-028](028-grant-scoped-directory-browse.md). Text publication remains subject
to [ADR-032](032-local-extraction-contract.md).

## Context

The v1 query endpoint defines `search_content`. A match, score, excerpt, or change
to continuation can reveal content even without a raw read. SQLite's `bm25()`
uses the persisted index's global statistics, including metadata-only and
ungranted roots. Filtering its ranked results would not enforce content consent.
Creating a per-request scratch FTS index would read and duplicate the authorized
corpus, which does not fit the interactive search budget.

## Decision

Use the existing wire operation at IPC 1.0 and later in major 1, with no wire,
dependency, tokenizer, or schema change. Application owns authorization, paging
and freshness. The service-owned SQLite adapter owns MATCH and ranking; the
Windows adapter proves live access. Desktop and MCP acquire no new data path.

1. In one short read snapshot intersect admission and current grants for the
   bound credential. Omitted roots select enabled content grants; explicitly
   requested roots must all pass. Check disabled before content denial, but
   conceal unknown or ungranted roots first. Omit known unavailable roots only
   for implicit scope and mark `partial`. The initial revision is the checked
   sum over all selected authorized roots, including authorized unavailable ones.
2. Split the input on whitespace/NUL, deduplicate exact chunks, double quotes,
   quote each chunk, and join with spaces (FTS5 implicit AND). Parameters carry
   all user values, scopes and statistics. Operators, prefixes and field filters
   are not supported. The bundled tokenizer may drop punctuation-only phrases
   and equate case/diacritic variants; distinct spellings remain distinct scoring
   phrases. Check the 32-chunk/4,224-byte expression limit after authorization.
3. In the initial snapshot, collect every eligible file in the authorized roots,
   above the visibility floor, outside exclusions, and at its current extraction
   revision. Bound the inventory to 16,384 files and its extracted UTF-8 text to
   24 MiB; exceeding either bound returns `SIZE_LIMIT_EXCEEDED` without ranking.
   Capture a digest and extraction witness for every inventory row under this
   snapshot. The snapshot performs no native filesystem probes.
4. After closing the initial reader, prove every contributing root binding and
   every inventory file's exact path chain using the shared two-slot native
   verifier. The leaf opens with read-data/attributes and read/write/delete
   sharing, rejects reparse/recall, and checks file ID, size, timestamps and
   NTFS change time without reading bytes. Unverified files are omitted before
   any scoring or paging and set `partial`, independent of whether they match
   the query. A probe or component budget exhaustion withholds the whole page.
5. In a separate short read snapshot, recheck grants, root binding/eligibility,
   policy, cache and floor, then every verified entry's path and revision and
   every extracted-text witness. Files that changed are omitted before ranking
   and set `partial`. Only the remaining live-verified file IDs may contribute
   to document frequencies, corpus statistics, MATCH, ranking, excerpts or
   continuation. Read one validated token-count varint per document from
   `file_contents_fts_docsize` under this snapshot. This is a read-only exception
   for the locked FTS5 configuration, not a general shadow-table API. BM25
   statistics use relational row metadata; the separate bounded witness pass
   reads text only to hash and verify the corpus before ranking.
6. Compute SQLite-style BM25 from those scoped statistics and per-hit FTS5
   token and occurrence counts. Iterate phrase positions without materializing
   an array of every occurrence. Lower (more negative) ranks are better; equal
   ranks sort by ascending file ID. Retain at most the offset, page limit and
   one lookahead (10,101 ranked IDs). For page candidates only, locate the first
   matched phrase and map its token positions to byte offsets with the table's
   tokenizer. Use a contiguous source slice of at most 512 Unicode scalars;
   never add or interpret marker text. Do not call stock `snippet()`, which
   rescans all occurrences per candidate window and did not return within the
   dense maximum-size trial. Each text-work phase is capped at 24 MiB, including
   full-text, tokenizer and digest passes. Fit the actual escaped structured and
   duplicate-text copies within 248 KiB. No extracted text, query, path, or
   witness goes to diagnostics. Ignore ordinary root-wide index-revision churn
   within a request. The dispatcher rechecks the credential and content grants
   after encoding for **every** contributing or counted root, even if it supplies
   only statistics or affects paging.

### Paging and failures

Use `limit` 1–100 (default 25) and `offset` 0–10,000 (default 0).
`expectedIndexRevision` is compared in the ranking snapshot. Continue with
unchanged explicit roots, terms and revision for consistent traversal. The
revision sum is not a grant fingerprint: equal-sum implicit scope changes can
go undetected between requests. Omitting the revision makes offsets best
effort. `nextOffset` consumes only live-verified ranked slots, never a candidate
deferred for bytes or deterministic work limits. An empty `partial` page can
advance only when a live-verified hit was checked before a deferred hit.
If more candidates remain and no slot was consumed or the next offset exceeds
10,000, return `SIZE_LIMIT_EXCEEDED` rather than skip a hit.

| Condition | Result and scope |
| --- | --- |
| Unknown/ungranted explicit root | `ROOT_NOT_FOUND`, unscoped |
| Disabled explicit root | `ROOT_DISABLED`, that root's metadata scope |
| Explicit root lacks content consent | `ACCESS_DENIED`, that root's content scope |
| Known unavailable explicit root or lost contributing binding | `SERVICE_UNAVAILABLE`, one explicit root or the aggregate |
| No content scope | Empty aggregate at revision 0 after the revision check; no MATCH |
| Revision, grant, policy or visibility fence changed; budget/permit/reader contention | Retryable `INDEX_BUSY`, no data |
| Query shape, corpus file/text-work, atomic item, or advancing-offset limit | `SIZE_LIMIT_EXCEEDED`, affected content scope |
| Native API, index integrity, or other store fault | Redacted `SERVICE_UNAVAILABLE`, no fallback score or page |

Two concurrent searches may each hold at most one reader, and release it before
filesystem probes or pipe I/O. The default work deadline is five seconds within
the ten-second pipe deadline. Cancellation interrupts the lease's SQLite handle,
checks VM progress and native occurrence iteration, and drains statements before
disposing the lease. A stalled native probe retains its own permit until it exits;
probe saturation or deadline withholds the whole page.

### Native compatibility

Use the documented FTS5 auxiliary ABI via the already loaded Windows `e_sqlite3`
module identified by the SQLitePCLRaw provider's native version-string address.
Verify that module's export returns the same address; never load another
SQLite DLL or an extension. Retrieve `fts5_api` through `fts5_api_ptr` and
register both static cdecl auxiliaries once on the unpooled snapshot connection,
before the first scoring or excerpt query. Pass statistics as bound SQL
parameters; no managed request object crosses the ABI.
Version, export and registration failures fail closed. Repeat the score,
excerpt-range, docsize-layout, cancellation and reopen checks after a provider
or tokenizer upgrade. Neither callback errors nor store exceptions expose
native error text.

## Consequences

Result data, scores and paging caps ignore unauthorized inventory; shared posting
lists, SQLite and NTFS contention still affect timing and can cause deadlines.
The rank describes the bounded, live-verified indexed corpus snapshot. Corpora
larger than the file or text-work bounds fail closed rather than rank an
unverified subset. The historical 100,000-file benchmark predates this
verification requirement and is not a current search performance claim.
SQLite, NTFS and the final IPC grant checks are point-in-time fences, not one
atomic transaction. Compatible opens can still trigger on-access scanning.
The [synthetic baseline](../development-guide.md#synthetic-content-search-baseline)
originally measured 536.5 ms FTS p95 for a common deep page, above the 500 ms
target. A faster rerun does not establish repeatability for Phase 7. Use the
separate corpus, document-frequency and score timings to investigate; do not
add a CI timing assertion. Before caching scoped counts or using writer-maintained
totals, prove that grant, index and policy changes and cache/visibility-floor
transitions cannot make out-of-scope rows count. Foreground fixtures prove neither
installed identity nor real extraction: #45 owns the extraction/settlement writer
and the same-transaction index-revision bump. Phase 7 and production credential
provisioning remain open.
