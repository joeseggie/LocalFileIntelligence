using System.Buffers;
using System.Text;

namespace LocalFileIntelligence.Application.Extraction;

public enum ExtractionOutcome
{
    Succeeded = 1,
    UnsupportedFormat,
    NoRegisteredAdapter,
    InputLimitAtAdmission,
    JobStale,
    PathTombstoned,
    Stopped,
    CallerCancelled,
    FileChanged,
    PathAbsent,
    RootRecheckRequired,
    LeaseLost,
    StorageUnavailable,
    PathBusy,
    RootUnavailable,
    RootUnverified,
    StorageBusy,
    JobDeadline,
    PathAccessDenied,
    RootAccessDenied,
    PathUnsafe,
    PathInvalidMetadata,
    NativeIoFailed,
    NativeProtocolError,
    HostUnavailable,
    DeadlineExceeded,
    WorkerCrashed,
    InputLimitExceeded,
    OutputLimitExceeded,
    MemoryLimitExceeded,
    InvalidContent,
    ProtectedContent,
    ReadFailed,
    InvalidWorkerReply,
}

public sealed class ExtractionProvenance
{
    internal ExtractionProvenance(ExtractionSourceRevision sourceRevision, ExtractionFormat format,
        string extractorId, string extractorVersion, DateTimeOffset completedAtUtc)
    {
        SourceRevision = sourceRevision;
        Format = format;
        ExtractorId = extractorId;
        ExtractorVersion = extractorVersion;
        CompletedAtUtc = completedAtUtc;
    }

    public ExtractionSourceRevision SourceRevision { get; }
    public ExtractionFormat Format { get; }
    public string ExtractorId { get; }
    public string ExtractorVersion { get; }
    public DateTimeOffset CompletedAtUtc { get; }
}

public abstract class ExtractionResult
{
    private ExtractionResult(ExtractionOutcome outcome) => Outcome = outcome;

    public ExtractionOutcome Outcome { get; }

    public sealed class Success : ExtractionResult
    {
        internal Success(string text, ExtractionProvenance provenance) : base(ExtractionOutcome.Succeeded)
        {
            Text = text;
            Provenance = provenance;
        }

        public string Text { get; }
        public ExtractionProvenance Provenance { get; }
    }

    public sealed class Rejected : ExtractionResult
    {
        internal Rejected(ExtractionOutcome outcome) : base(outcome) { }
    }

    public static Rejected Reject(ExtractionOutcome outcome)
    {
        if (!Enum.IsDefined(outcome)
            || outcome is ExtractionOutcome.Succeeded or ExtractionOutcome.CallerCancelled or ExtractionOutcome.Stopped)
        {
            throw new ArgumentOutOfRangeException(nameof(outcome), "The outcome is not an extractor rejection.");
        }

        return new Rejected(outcome);
    }

    /// <summary>Validates decoded worker text and stamps provenance using only host data.</summary>
    /// <remarks>Extractor ID, version, and completion time must come from the trusted registration and host clock.</remarks>
    public static ExtractionResult FromWorkerText(ExtractionRequest request, string text, string extractorId,
        string extractorVersion, DateTimeOffset completedAt)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(text);
        ValidateToken(extractorId, nameof(extractorId));
        ValidateToken(extractorVersion, nameof(extractorVersion));

        if (text.Length > request.Budget.MaxOutputChars)
        {
            return new Rejected(ExtractionOutcome.OutputLimitExceeded);
        }

        ReadOnlySpan<char> remaining = text.AsSpan();
        while (!remaining.IsEmpty)
        {
            if (remaining[0] == '\0'
                || Rune.DecodeFromUtf16(remaining, out _, out int consumed) != OperationStatus.Done)
            {
                return new Rejected(ExtractionOutcome.InvalidWorkerReply);
            }

            remaining = remaining[consumed..];
        }

        return new Success(text, new ExtractionProvenance(request.SourceRevision, request.Format, extractorId,
            extractorVersion, completedAt.ToUniversalTime()));
    }

    private static void ValidateToken(string token, string parameter)
    {
        ArgumentNullException.ThrowIfNull(token, parameter);
        if (token.Length is < 1 or > 64 || token.Any(c => !char.IsAsciiLetterOrDigit(c) && c is not ('.' or '_' or '+' or '-')))
        {
            throw new ArgumentException("Extractor registration needs a short ASCII token.", parameter);
        }
    }
}
