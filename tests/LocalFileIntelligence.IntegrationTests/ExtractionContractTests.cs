using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using LocalFileIntelligence.Application.Extraction;
using LocalFileIntelligence.Application.Persistence;
using LocalFileIntelligence.Storage;

namespace LocalFileIntelligence.IntegrationTests;

public sealed class ExtractionContractTests
{
    private static readonly DateTimeOffset Now = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
    private static readonly IndexJob Claim = new(9, 2, 3, IndexJobType.Extract, "synthetic-extract", IndexJobStatus.Running,
        50, 1, Now, Now, 4, 5, "test-owner", Now.AddMinutes(1));
    private static readonly FileEntry Entry = new(3, 2, "sample.txt", "SAMPLE.TXT", "", "sample.txt", ".txt",
        IndexEntryType.File, 16, Now, Now, Now, null, null, FileEntryExtractionStatus.Pending, FileEntryIndexingStatus.Pending,
        false, null, "synthetic-file-id", 4, 1, 123);
    private static readonly ExtractionSourceObservation Observation = new(2, 5, "synthetic-file-id", 16, Now, Now, 123);

    [Theory]
    [InlineData(".TXT", ExtractionFormat.PlainText)]
    [InlineData(".md", ExtractionFormat.Markdown)]
    [InlineData(".json", ExtractionFormat.Json)]
    [InlineData(".xml", ExtractionFormat.Xml)]
    [InlineData(".csv", ExtractionFormat.Csv)]
    [InlineData(".pdf", ExtractionFormat.Pdf)]
    [InlineData(".docx", ExtractionFormat.WordOpenXml)]
    [InlineData(".xlsx", ExtractionFormat.ExcelOpenXml)]
    [InlineData(".pptx", ExtractionFormat.PowerPointOpenXml)]
    [InlineData(".gz", null)]
    [InlineData(".gitignore", null)]
    [InlineData("txt", null)]
    [InlineData("", null)]
    [InlineData(@".\sample.txt", null)]
    [InlineData(".doc", null)]
    [InlineData(".xls", null)]
    [InlineData(".ppt", null)]
    [InlineData(".docm", null)]
    [InlineData(".xlsm", null)]
    [InlineData(".pptm", null)]
    public void ClassifiesOnlyAllowlistedFinalExtensionTokens(string extension, ExtractionFormat? expected)
    {
        using TestSource source = new(Observation);
        ExtractionPreparation preparation = ExtractionRequest.Prepare(
            Claim, Entry with { Extension = extension }, source, ExtractionBudget.Default);

        if (expected is { } format)
        {
            Assert.Equal(format, Assert.IsType<ExtractionPreparation.Ready>(preparation).Request.Format);
        }
        else
        {
            Assert.Equal(ExtractionOutcome.UnsupportedFormat,
                Assert.IsType<ExtractionPreparation.Rejected>(preparation).Outcome);
        }
    }

    [Theory]
    [InlineData("type")]
    [InlineData("state")]
    [InlineData("job id")]
    [InlineData("nonpositive root")]
    [InlineData("missing file")]
    [InlineData("missing file revision")]
    [InlineData("nonpositive file revision")]
    [InlineData("nonpositive policy revision")]
    [InlineData("blank owner")]
    [InlineData("lease")]
    [InlineData("attempt")]
    [InlineData("root")]
    [InlineData("file")]
    public void WrongOrMalformedClaimIsNotASettlementOutcome(string mismatch)
    {
        IndexJob claim = mismatch switch
        {
            "type" => Claim with { JobType = IndexJobType.Hash },
            "state" => Claim with { Status = IndexJobStatus.Queued },
            "job id" => Claim with { Id = 0 },
            "nonpositive root" => Claim with { RootId = 0 },
            "missing file" => Claim with { FileId = null },
            "missing file revision" => Claim with { ExpectedFileRevision = null },
            "nonpositive file revision" => Claim with { ExpectedFileRevision = 0 },
            "nonpositive policy revision" => Claim with { ExpectedPolicyRevision = 0 },
            "blank owner" => Claim with { LeaseOwner = " " },
            "lease" => Claim with { LeaseUntil = null },
            "attempt" => Claim with { Attempts = 0 },
            "root" => Claim with { RootId = Entry.RootId + 1 },
            "file" => Claim with { FileId = Entry.Id + 1 },
            _ => throw new ArgumentOutOfRangeException(nameof(mismatch)),
        };
        FileEntry entry = mismatch == "nonpositive root" ? Entry with { RootId = claim.RootId } : Entry;
        using TestSource source = new(Observation);

        Assert.Throws<ArgumentException>(mismatch is "root" or "file" ? "entry" : "claim",
            () => ExtractionRequest.Prepare(claim, entry, source, ExtractionBudget.Default));
    }

    [Theory]
    [InlineData("revision")]
    [InlineData("policy")]
    [InlineData("source root")]
    [InlineData("directory")]
    [InlineData("tombstone")]
    [InlineData("excluded")]
    [InlineData("inaccessible")]
    [InlineData("entry identity")]
    [InlineData("source identity")]
    [InlineData("entry change time")]
    [InlineData("source change time")]
    public void StaleOrMissingEvidenceCannotBecomeAnUnsupportedSkip(string mismatch)
    {
        FileEntry entry = mismatch switch
        {
            "revision" => Entry with { Revision = Entry.Revision + 1 },
            "directory" => Entry with { EntryType = IndexEntryType.Directory },
            "tombstone" => Entry with { IsDeleted = true },
            "excluded" => Entry with { IndexingStatus = FileEntryIndexingStatus.Excluded },
            "inaccessible" => Entry with { IndexingStatus = FileEntryIndexingStatus.Inaccessible },
            "entry identity" => Entry with { VolumeFileIdentity = null },
            "entry change time" => Entry with { NtfsChangeTimeTicks = null },
            _ => Entry,
        };
        ExtractionSourceObservation observation = mismatch switch
        {
            "policy" => Observation with { PolicyRevision = Observation.PolicyRevision + 1 },
            "source root" => Observation with { RootId = Observation.RootId + 1 },
            "source identity" => Observation with { VolumeFileIdentity = null },
            "source change time" => Observation with { NtfsChangeTimeTicks = null },
            _ => Observation,
        };
        using TestSource source = new(observation);

        ExtractionPreparation result = ExtractionRequest.Prepare(
            Claim, entry with { Extension = ".unknown" }, source, ExtractionBudget.Default);

        Assert.Equal(ExtractionOutcome.JobStale, Assert.IsType<ExtractionPreparation.Rejected>(result).Outcome);
    }

    [Theory]
    [InlineData("identity")]
    [InlineData("length")]
    [InlineData("creation time")]
    [InlineData("write time")]
    [InlineData("native change time")]
    public void ChangedPhysicalObservationRequiresAVerifiedRecheck(string mismatch)
    {
        ExtractionSourceObservation observation = mismatch switch
        {
            "identity" => Observation with { VolumeFileIdentity = "other-synthetic-id" },
            "length" => Observation with { SizeBytes = Observation.SizeBytes + 1 },
            "creation time" => Observation with { CreatedAtFs = Now.AddMilliseconds(1) },
            "write time" => Observation with { ModifiedAtFs = Now.AddMilliseconds(1) },
            "native change time" => Observation with { NtfsChangeTimeTicks = Observation.NtfsChangeTimeTicks + 1 },
            _ => throw new ArgumentOutOfRangeException(nameof(mismatch)),
        };
        using TestSource source = new(observation);

        ExtractionPreparation result = ExtractionRequest.Prepare(
            Claim, Entry with { Extension = ".unknown" }, source, ExtractionBudget.Default);

        Assert.Equal(ExtractionOutcome.FileChanged, Assert.IsType<ExtractionPreparation.Rejected>(result).Outcome);
    }

    [Fact]
    public void GrowthPastTheInputBudgetRequiresARecheckRatherThanASkip()
    {
        ExtractionBudget budget = ExtractionBudget.Default;
        using TestSource source = new(Observation with { SizeBytes = budget.MaxInputBytes + 1L });

        ExtractionPreparation result = ExtractionRequest.Prepare(Claim, Entry, source, budget);

        Assert.Equal(ExtractionOutcome.FileChanged, Assert.IsType<ExtractionPreparation.Rejected>(result).Outcome);
    }

    [Fact]
    public void SuccessUsesPreparedCapabilityAndHostProvenance()
    {
        ExtractionSourceObservation precise = Observation with
        {
            CreatedAtFs = Now.ToOffset(TimeSpan.FromHours(2)).AddTicks(123),
            ModifiedAtFs = Now.AddTicks(456),
        };
        using TestSource source = new(precise);
        ExtractionRequest request = Prepare(source, Entry, ExtractionBudget.Default);

        const string text = "synthetic child text";
        ExtractionResult.Success result = Assert.IsType<ExtractionResult.Success>(ExtractionResult.FromWorkerText(
            request, text, "local.text", "1.2.3-rc+1", Now.ToOffset(TimeSpan.FromHours(2))));

        Assert.Same(source, request.Source);
        Assert.Equal(precise, request.Observation);
        Assert.Equal(text, result.Text);
        Assert.Equal(new ExtractionSourceRevision(2, 3, 4, 5), result.Provenance.SourceRevision);
        Assert.Equal((ExtractionFormat.PlainText, "local.text", "1.2.3-rc+1", Now),
            (result.Provenance.Format, result.Provenance.ExtractorId, result.Provenance.ExtractorVersion,
                result.Provenance.CompletedAtUtc));
        Assert.Equal(TimeSpan.Zero, result.Provenance.CompletedAtUtc.Offset);
        Assert.DoesNotContain(text, result.ToString());
        Assert.DoesNotContain("synthetic-file-id", precise.ToString());
    }

    [Fact]
    public void SuccessIsBoundToOnePreparedRequestEvenWhenAnotherHasTheSameMetadata()
    {
        using TestSource original = new(Observation);
        using TestSource equivalent = new(Observation);
        using TestSource markdown = new(Observation);
        ExtractionRequest request = Prepare(original, Entry, ExtractionBudget.Default);
        ExtractionRequest otherRequest = Prepare(equivalent, Entry, ExtractionBudget.Default);
        ExtractionRequest otherFormat = Prepare(markdown, Entry with { Extension = ".md" }, ExtractionBudget.Default);

        ExtractionResult.Success result = Assert.IsType<ExtractionResult.Success>(FromText(request, "synthetic text"));

        Assert.True(result.IsFor(request));
        Assert.False(result.IsFor(otherRequest));
        Assert.False(result.IsFor(otherFormat));
    }

    [Theory]
    [InlineData(0, 1, 1)]
    [InlineData(16 * 1024 * 1024 + 1, 1, 1)]
    [InlineData(1, -1, 1)]
    [InlineData(1, 2 * 1024 * 1024 + 1, 1)]
    [InlineData(1, 1, 0)]
    [InlineData(1, 1, -1)]
    [InlineData(1, 1, 10_001)]
    public void BudgetRejectsUnboundedOrOverSpecValues(int inputBytes, int outputChars, int milliseconds)
    {
        Assert.Throws<ArgumentOutOfRangeException>(
            () => new ExtractionBudget(inputBytes, outputChars, TimeSpan.FromMilliseconds(milliseconds)));
    }

    [Theory]
    [InlineData(0, true)]
    [InlineData(16 * 1024 * 1024, true)]
    [InlineData(16 * 1024 * 1024 + 1, false)]
    public void InputAdmissionUsesTheVerifiedByteLength(int bytes, bool allowed)
    {
        using TestSource source = new(Observation with { SizeBytes = bytes });
        ExtractionPreparation result = ExtractionRequest.Prepare(
            Claim, Entry with { SizeBytes = bytes }, source, ExtractionBudget.Default);

        if (allowed)
        {
            Assert.IsType<ExtractionPreparation.Ready>(result);
        }
        else
        {
            Assert.Equal(ExtractionOutcome.InputLimitAtAdmission, Assert.IsType<ExtractionPreparation.Rejected>(result).Outcome);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void OutputBudgetCountsUtf16UnitsForBmpAndSupplementaryText(bool supplementary)
    {
        const int exactLimit = 2 * 1024 * 1024;
        using TestSource source = new(Observation);
        ExtractionRequest request = Prepare(source, Entry, ExtractionBudget.Default);
        string text = supplementary
            ? string.Create(exactLimit, '\ud83d', static (span, highSurrogate) =>
            {
                for (int i = 0; i < span.Length; i += 2)
                {
                    span[i] = highSurrogate;
                    span[i + 1] = '\ude00';
                }
            })
            : new string('\u754c', exactLimit);

        Assert.Equal(text, Assert.IsType<ExtractionResult.Success>(FromText(request, text)).Text);
        Assert.Equal(ExtractionOutcome.OutputLimitExceeded,
            Assert.IsType<ExtractionResult.Rejected>(FromText(request, text + "x")).Outcome);
    }

    [Fact]
    public void SmallerBudgetRejectsExtraInputAndOutputButAllowsEmptyText()
    {
        ExtractionBudget budget = new(16, 1, TimeSpan.FromSeconds(1));
        using TestSource source = new(Observation);
        using TestSource oversized = new(Observation with { SizeBytes = 17 });
        ExtractionRequest request = Prepare(source, Entry, budget);

        Assert.Empty(Assert.IsType<ExtractionResult.Success>(FromText(request, "")).Text);
        Assert.IsType<ExtractionResult.Success>(FromText(request, "\u754c"));
        Assert.Equal(ExtractionOutcome.OutputLimitExceeded,
            Assert.IsType<ExtractionResult.Rejected>(FromText(request, "\U0001f600")).Outcome);
        ExtractionPreparation denied = ExtractionRequest.Prepare(Claim, Entry with { SizeBytes = 17 }, oversized, budget);
        Assert.Equal(ExtractionOutcome.InputLimitAtAdmission, Assert.IsType<ExtractionPreparation.Rejected>(denied).Outcome);
    }

    [Theory]
    [InlineData(0, 0x61)]
    [InlineData(0xd800, 0x61)]
    [InlineData(0xdc00, 0x61)]
    [InlineData(0xd800, -1)]
    [InlineData(0xdc00, 0xd800)]
    public void InvalidWorkerTextNeverProducesPartialSuccess(int firstCodeUnit, int secondCodeUnit)
    {
        using TestSource source = new(Observation);
        ExtractionRequest request = Prepare(source, Entry, ExtractionBudget.Default);
        string text = secondCodeUnit < 0
            ? $"prefix{(char)firstCodeUnit}"
            : $"prefix{(char)firstCodeUnit}{(char)secondCodeUnit}";

        ExtractionResult outcome = FromText(request, text);

        Assert.Equal(ExtractionOutcome.InvalidWorkerReply, Assert.IsType<ExtractionResult.Rejected>(outcome).Outcome);
    }

    [Fact]
    public void InvalidRegistrationIsAHostArgumentError()
    {
        using TestSource source = new(Observation);
        ExtractionRequest request = Prepare(source, Entry, ExtractionBudget.Default);
        const string invalidId = "synthetic/invalid-id";

        ArgumentException error = Assert.Throws<ArgumentException>("extractorId",
            () => ExtractionResult.FromWorkerText(request, "text", invalidId, "1", Now));
        Assert.DoesNotContain(invalidId, error.Message);
        Assert.Throws<ArgumentException>("extractorVersion",
            () => ExtractionResult.FromWorkerText(request, "text", "local", new string('v', 65), Now));
    }

    [Theory]
    [InlineData("")]
    [InlineData(" ")]
    [InlineData("a b")]
    [InlineData("ext\u00e9")]
    public void RegistrationTokensMustBeNonemptyAsciiWithoutWhitespace(string token)
    {
        using TestSource source = new(Observation);
        ExtractionRequest request = Prepare(source, Entry, ExtractionBudget.Default);

        Assert.Throws<ArgumentException>("extractorId",
            () => ExtractionResult.FromWorkerText(request, "text", token, "1", Now));
        Assert.Throws<ArgumentException>("extractorVersion",
            () => ExtractionResult.FromWorkerText(request, "text", "local", token, Now));
    }

    [Fact]
    public void AdapterCanReportAnAbsentRegistrationOrAReadTimeLimit()
    {
        Assert.Equal(ExtractionOutcome.NoRegisteredAdapter, ExtractionResult.Reject(ExtractionOutcome.NoRegisteredAdapter).Outcome);
        Assert.Equal(ExtractionOutcome.InputLimitExceeded, ExtractionResult.Reject(ExtractionOutcome.InputLimitExceeded).Outcome);
    }

    [Theory]
    [InlineData(ExtractionOutcome.Succeeded)]
    [InlineData(ExtractionOutcome.UnsupportedFormat)]
    [InlineData(ExtractionOutcome.InputLimitAtAdmission)]
    [InlineData(ExtractionOutcome.JobStale)]
    [InlineData(ExtractionOutcome.PathTombstoned)]
    [InlineData(ExtractionOutcome.Stopped)]
    [InlineData(ExtractionOutcome.CallerCancelled)]
    [InlineData(ExtractionOutcome.LeaseLost)]
    [InlineData(ExtractionOutcome.StorageUnavailable)]
    [InlineData(ExtractionOutcome.StorageBusy)]
    [InlineData(ExtractionOutcome.JobDeadline)]
    [InlineData((ExtractionOutcome)999)]
    public void AdapterCannotReportAdmissionOrSettlementOutcomes(ExtractionOutcome outcome)
    {
        Assert.Throws<ArgumentOutOfRangeException>("outcome", () => ExtractionResult.Reject(outcome));
    }

    [Fact]
    public void OutcomesDistinguishDurableHandoffSkipsRetriesAndFailures()
    {
        (ExtractionOutcome Outcome, ExtractionDisposition FirstDisposition, string? Code, ExtractionFollowUp FollowUp,
            FileEntryExtractionStatus? CompletedStatus)[] cases =
        [
            (ExtractionOutcome.Succeeded, ExtractionDisposition.Completed, null, ExtractionFollowUp.None, FileEntryExtractionStatus.Extracted),
            (ExtractionOutcome.UnsupportedFormat, ExtractionDisposition.Completed, null, ExtractionFollowUp.None, FileEntryExtractionStatus.Unsupported),
            (ExtractionOutcome.NoRegisteredAdapter, ExtractionDisposition.Completed, null, ExtractionFollowUp.None, FileEntryExtractionStatus.Unsupported),
            (ExtractionOutcome.InputLimitAtAdmission, ExtractionDisposition.Completed, null, ExtractionFollowUp.None, FileEntryExtractionStatus.Unsupported),
            (ExtractionOutcome.JobStale, ExtractionDisposition.Cancelled, null, ExtractionFollowUp.None, null),
            (ExtractionOutcome.PathTombstoned, ExtractionDisposition.Cancelled, null, ExtractionFollowUp.None, null),
            (ExtractionOutcome.Stopped, ExtractionDisposition.Cancelled, null, ExtractionFollowUp.RequeueWithoutCharge, null),
            (ExtractionOutcome.CallerCancelled, ExtractionDisposition.Cancelled, null, ExtractionFollowUp.RequeueWithoutCharge, null),
            (ExtractionOutcome.FileChanged, ExtractionDisposition.Completed, null, ExtractionFollowUp.RecheckPathOrRoot, null),
            (ExtractionOutcome.PathAbsent, ExtractionDisposition.Completed, null, ExtractionFollowUp.RecheckPathOrRoot, null),
            (ExtractionOutcome.RootRecheckRequired, ExtractionDisposition.Completed, null, ExtractionFollowUp.RecheckPathOrRoot, null),
            (ExtractionOutcome.LeaseLost, ExtractionDisposition.NotSettled, null, ExtractionFollowUp.None, null),
            (ExtractionOutcome.StorageUnavailable, ExtractionDisposition.NotSettled, null, ExtractionFollowUp.None, null),
            (ExtractionOutcome.PathBusy, ExtractionDisposition.RetryScheduled, "path_busy", ExtractionFollowUp.None, null),
            (ExtractionOutcome.RootUnavailable, ExtractionDisposition.RetryScheduled, "root_unavailable", ExtractionFollowUp.None, null),
            (ExtractionOutcome.RootUnverified, ExtractionDisposition.RetryScheduled, "root_unverified", ExtractionFollowUp.None, null),
            (ExtractionOutcome.StorageBusy, ExtractionDisposition.RetryScheduled, "storage_busy", ExtractionFollowUp.None, null),
            (ExtractionOutcome.JobDeadline, ExtractionDisposition.RetryScheduled, "job_deadline", ExtractionFollowUp.None, null),
            (ExtractionOutcome.PathAccessDenied, ExtractionDisposition.Failed, "path_access_denied", ExtractionFollowUp.None, null),
            (ExtractionOutcome.RootAccessDenied, ExtractionDisposition.Failed, "root_access_denied", ExtractionFollowUp.None, null),
            (ExtractionOutcome.PathUnsafe, ExtractionDisposition.Failed, "path_unsafe", ExtractionFollowUp.None, null),
            (ExtractionOutcome.PathInvalidMetadata, ExtractionDisposition.Failed, "path_invalid_metadata", ExtractionFollowUp.None, null),
            (ExtractionOutcome.NativeIoFailed, ExtractionDisposition.Failed, "native_io_failed", ExtractionFollowUp.None, null),
            (ExtractionOutcome.NativeProtocolError, ExtractionDisposition.Failed, "native_protocol_error", ExtractionFollowUp.None, null),
            (ExtractionOutcome.HostUnavailable, ExtractionDisposition.RetryScheduled, "extract_host_unavailable", ExtractionFollowUp.HoldUntilHostReady, null),
            (ExtractionOutcome.DeadlineExceeded, ExtractionDisposition.RetryScheduled, "extract_deadline", ExtractionFollowUp.None, null),
            (ExtractionOutcome.WorkerCrashed, ExtractionDisposition.RetryScheduled, "extract_worker_crashed", ExtractionFollowUp.None, null),
            (ExtractionOutcome.InputLimitExceeded, ExtractionDisposition.Failed, "extract_input_limit", ExtractionFollowUp.None, null),
            (ExtractionOutcome.OutputLimitExceeded, ExtractionDisposition.Failed, "extract_output_limit", ExtractionFollowUp.None, null),
            (ExtractionOutcome.MemoryLimitExceeded, ExtractionDisposition.Failed, "extract_memory_limit", ExtractionFollowUp.None, null),
            (ExtractionOutcome.InvalidContent, ExtractionDisposition.Failed, "extract_invalid_content", ExtractionFollowUp.None, null),
            (ExtractionOutcome.ProtectedContent, ExtractionDisposition.Failed, "extract_protected_content", ExtractionFollowUp.None, null),
            (ExtractionOutcome.ReadFailed, ExtractionDisposition.Failed, "extract_read_failed", ExtractionFollowUp.None, null),
            (ExtractionOutcome.InvalidWorkerReply, ExtractionDisposition.Failed, "extract_protocol_error", ExtractionFollowUp.None, null),
        ];
        Assert.Equal(Enum.GetValues<ExtractionOutcome>(), cases.Select(test => test.Outcome).Order().ToArray());
        foreach (var test in cases)
        {
            for (int attempt = 1; attempt <= 3; attempt++)
            {
                ExtractionDisposition disposition = attempt == 3 && test.FirstDisposition == ExtractionDisposition.RetryScheduled
                    ? ExtractionDisposition.Failed : test.FirstDisposition;
                TimeSpan? delay = disposition == ExtractionDisposition.RetryScheduled ? TimeSpan.FromSeconds(30 * attempt) : null;
                ExtractionSettlement actual = ExtractionSettlement.For(test.Outcome, attempt);
                Assert.Equal((test.Outcome, disposition, test.Code, test.FollowUp, delay, test.CompletedStatus),
                    (actual.Outcome, actual.Disposition, actual.JobErrorCode, actual.FollowUp, actual.RetryDelay, actual.CompletedFileStatus));
            }
        }

        Assert.Throws<ArgumentOutOfRangeException>(() => ExtractionSettlement.For(ExtractionOutcome.DeadlineExceeded, 0));
        Assert.Throws<ArgumentOutOfRangeException>(() => ExtractionSettlement.For(default, 1));
    }

    [Fact]
    public void FinalAttemptAgreesWithTheDurableJobLimit()
    {
        int finalAttempt = SqliteIndexJobRepository.MaximumAttempts;
        using TestSource source = new(Observation);

        Assert.IsType<ExtractionPreparation.Ready>(ExtractionRequest.Prepare(
            Claim with { Attempts = finalAttempt }, Entry, source, ExtractionBudget.Default));
        Assert.Equal(ExtractionDisposition.Failed, ExtractionSettlement.For(ExtractionOutcome.DeadlineExceeded, finalAttempt).Disposition);

        Assert.Throws<ArgumentException>("claim", () => ExtractionRequest.Prepare(
            Claim with { Attempts = finalAttempt + 1 }, Entry, source, ExtractionBudget.Default));
        Assert.Throws<ArgumentOutOfRangeException>("attemptNumber",
            () => ExtractionSettlement.For(ExtractionOutcome.DeadlineExceeded, finalAttempt + 1));
    }

    [Fact]
    public void JobErrorTokensAreBoundedUniqueAndCollisionFree()
    {
        HashSet<string> pathCodes = Enum.GetValues<PathJobOutcome>().Select(PathJobDiagnostics.Code).ToHashSet(StringComparer.Ordinal);
        IEnumerable<string> rootReasons = Enum.GetValues<ScanTerminalReason>().Where(reason => reason != ScanTerminalReason.Legacy)
            .Select(reason => ScanDiagnostics.Describe(reason).Code)
            .Concat(Enum.GetValues<RootProbeFailure>().Select(reason => new RootMarkerOutcome(RootMarkerDisposition.Failed,
                ProbeFailure: reason).ReasonCode))
            .Concat(Enum.GetValues<RootReconciliationIssue>().Select(reason => new RootMarkerOutcome(RootMarkerDisposition.Failed,
                Issue: reason).ReasonCode));
        HashSet<string> reserved = rootReasons.SelectMany(reason => new[]
            {
                reason, SqliteIndexJobRepository.RootFailurePrefix + reason, "prior:" + SqliteIndexJobRepository.RootFailurePrefix + reason,
            })
            .Concat(pathCodes)
            .Concat([SqliteIndexJobRepository.LeaseExpiredError, SqliteIndexJobRepository.RootLimitedCoverage, SqliteIndexJobRepository.RootSuccess])
            .ToHashSet(StringComparer.Ordinal);
        HashSet<string> seen = new(StringComparer.Ordinal);
        foreach (string code in Enum.GetValues<ExtractionOutcome>()
            .Select(outcome => ExtractionSettlement.For(outcome, 3).JobErrorCode).OfType<string>())
        {
            Assert.InRange(Encoding.UTF8.GetByteCount(code), 1, 64);
            Assert.DoesNotContain('\0', code);
            Assert.True(seen.Add(code), $"Repeated extraction job reason: {code}");
            if (code.StartsWith("extract_", StringComparison.Ordinal))
            {
                Assert.DoesNotContain(code, reserved);
            }
            else
            {
                Assert.Contains(code, pathCodes);
            }
        }
    }

    [Fact]
    public void ExtractionSurfaceExposesOnlyApprovedSignatures()
    {
        Dictionary<Type, string[]> allowed = new()
        {
            [typeof(IFileExtractor)] = ["ExtractAsync(ExtractionRequest,CancellationToken):ValueTask<ExtractionResult>"],
            [typeof(IVerifiedExtractionSource)] = ["Observation:ExtractionSourceObservation"],
            [typeof(ExtractionSourceObservation)] =
            [
                ".ctor(Int64,Int64,String,Int64,DateTimeOffset,DateTimeOffset,Nullable<Int64>)", "ToString():String",
                "RootId:Int64", "PolicyRevision:Int64", "VolumeFileIdentity:String", "SizeBytes:Int64",
                "CreatedAtFs:DateTimeOffset", "ModifiedAtFs:DateTimeOffset", "NtfsChangeTimeTicks:Nullable<Int64>",
            ],
            [typeof(ExtractionSourceRevision)] =
            [
                ".ctor(Int64,Int64,Int64,Int64)", "RootId:Int64", "FileId:Int64", "FileRevision:Int64", "PolicyRevision:Int64",
            ],
            [typeof(ExtractionBudget)] =
            [
                ".ctor(Int32,Int32,TimeSpan)", "static Default:ExtractionBudget", "MaxInputBytes:Int32",
                "MaxOutputChars:Int32", "Timeout:TimeSpan",
            ],
            [typeof(ExtractionFormat)] = [],
            [typeof(ExtractionPreparation)] = [],
            [typeof(ExtractionPreparation.Ready)] = ["Request:ExtractionRequest"],
            [typeof(ExtractionPreparation.Rejected)] = ["Outcome:ExtractionOutcome"],
            [typeof(ExtractionRequest)] =
            [
                "static Prepare(IndexJob,FileEntry,IVerifiedExtractionSource,ExtractionBudget):ExtractionPreparation",
                "Source:IVerifiedExtractionSource", "Observation:ExtractionSourceObservation",
                "SourceRevision:ExtractionSourceRevision", "Format:ExtractionFormat", "Budget:ExtractionBudget",
            ],
            [typeof(ExtractionOutcome)] = [],
            [typeof(ExtractionResult)] =
            [
                "static FromWorkerText(ExtractionRequest,String,String,String,DateTimeOffset):ExtractionResult",
                "static Reject(ExtractionOutcome):Rejected", "Outcome:ExtractionOutcome",
            ],
            [typeof(ExtractionResult.Success)] = ["Text:String", "Provenance:ExtractionProvenance", "IsFor(ExtractionRequest):Boolean"],
            [typeof(ExtractionResult.Rejected)] = [],
            [typeof(ExtractionProvenance)] =
            [
                "SourceRevision:ExtractionSourceRevision", "Format:ExtractionFormat", "ExtractorId:String",
                "ExtractorVersion:String", "CompletedAtUtc:DateTimeOffset",
            ],
            [typeof(ExtractionDisposition)] = [],
            [typeof(ExtractionFollowUp)] = [],
            [typeof(ExtractionSettlement)] =
            [
                "static For(ExtractionOutcome,Int32):ExtractionSettlement",
                "Outcome:ExtractionOutcome", "Disposition:ExtractionDisposition", "JobErrorCode:String",
                "FollowUp:ExtractionFollowUp", "RetryDelay:Nullable<TimeSpan>", "CompletedFileStatus:Nullable<FileEntryExtractionStatus>",
            ],
        };
        Type port = typeof(IFileExtractor);
        Type[] exported = port.Assembly.GetExportedTypes().Where(type => type.Namespace == port.Namespace).ToArray();
        Assert.Equal(allowed.Keys.OrderBy(type => type.FullName, StringComparer.Ordinal),
            exported.OrderBy(type => type.FullName, StringComparer.Ordinal));

        const BindingFlags declaredPublic = BindingFlags.Public | BindingFlags.Instance | BindingFlags.Static | BindingFlags.DeclaredOnly;
        foreach (Type type in exported)
        {
            IEnumerable<string> actual = type.GetMembers(declaredPublic).Where(member => member switch
            {
                Type => false,
                FieldInfo when type.IsEnum => false,
                MethodInfo method => !method.IsDefined(typeof(CompilerGeneratedAttribute), inherit: false)
                    && (!method.IsSpecialName || method.Name.StartsWith("op_", StringComparison.Ordinal)),
                _ => true,
            }).Select(Signature);
            Assert.Equal(allowed[type].Order(StringComparer.Ordinal), actual.Order(StringComparer.Ordinal));
        }
    }

    private static string Signature(MemberInfo member) => member switch
    {
        ConstructorInfo constructor => $".ctor({Parameters(constructor)})",
        MethodInfo method => $"{(method.IsStatic ? "static " : "")}{method.Name}({Parameters(method)}):{TypeName(method.ReturnType)}",
        PropertyInfo property => $"{(property.GetMethod?.IsStatic == true ? "static " : "")}{property.Name}:{TypeName(property.PropertyType)}",
        FieldInfo field => $"field {field.Name}:{TypeName(field.FieldType)}",
        EventInfo @event => $"event {@event.Name}:{TypeName(@event.EventHandlerType!)}",
        _ => throw new InvalidOperationException("Unexpected extraction member."),
    };

    private static string Parameters(MethodBase method) => string.Join(',', method.GetParameters().Select(parameter => TypeName(parameter.ParameterType)));

    private static string TypeName(Type type)
    {
        string[] disallowedNamespaces = ["System.IO", "Microsoft.Win32.SafeHandles", "System.Net", "System.Runtime.InteropServices"];
        Assert.False(type.HasElementType || type == typeof(Uri) || type == typeof(System.Diagnostics.Process)
            || typeof(SafeHandle).IsAssignableFrom(type) || type.IsImport || type.IsCOMObject
            || disallowedNamespaces.Any(ns => type.Namespace == ns || type.Namespace?.StartsWith(ns + ".", StringComparison.Ordinal) == true),
            $"Extraction exposes an unapproved type: {type}.");

        return type.IsGenericType
            ? $"{type.Name[..type.Name.IndexOf('`')]}<{string.Join(',', type.GetGenericArguments().Select(TypeName))}>"
            : type.Name;
    }

    private static ExtractionRequest Prepare(TestSource source, FileEntry entry, ExtractionBudget budget) =>
        Assert.IsType<ExtractionPreparation.Ready>(ExtractionRequest.Prepare(Claim, entry, source, budget)).Request;

    private static ExtractionResult FromText(ExtractionRequest request, string text) =>
        ExtractionResult.FromWorkerText(request, text, "local.text", "1", Now);

    private sealed class TestSource(ExtractionSourceObservation observation) : IVerifiedExtractionSource
    {
        public ExtractionSourceObservation Observation => observation;
        public void Dispose() { }
    }
}
