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
        string extractorId, string extractorVersion, DateTimeOffset completedAt)
    {
        ValidateToken(extractorId, nameof(extractorId));
        ValidateToken(extractorVersion, nameof(extractorVersion));

        SourceRevision = sourceRevision;
        Format = format;
        ExtractorId = extractorId;
        ExtractorVersion = extractorVersion;
        CompletedAtUtc = completedAt.ToUniversalTime();
    }

    public ExtractionSourceRevision SourceRevision { get; }
    public ExtractionFormat Format { get; }
    public string ExtractorId { get; }
    public string ExtractorVersion { get; }
    public DateTimeOffset CompletedAtUtc { get; }

    private static void ValidateToken(string token, string parameter)
    {
        ArgumentNullException.ThrowIfNull(token, parameter);
        if (token.Length is < 1 or > 64 || token.Any(c => !char.IsAsciiLetterOrDigit(c) && c is not ('.' or '_' or '+' or '-')))
        {
            throw new ArgumentException("Extractor registration needs a short ASCII token.", parameter);
        }
    }
}

public abstract class ExtractionResult
{
    private ExtractionResult(ExtractionOutcome outcome) => Outcome = outcome;

    public ExtractionOutcome Outcome { get; }

    public sealed class Success : ExtractionResult
    {
        private readonly ExtractionRequest _request;

        private Success(ExtractionRequest request, string text, ExtractionProvenance provenance) : base(ExtractionOutcome.Succeeded)
        {
            _request = request;
            Text = text;
            Provenance = provenance;
        }

        public string Text { get; }
        public ExtractionProvenance Provenance { get; }

        /// <summary>Checks that this text was validated for the exact prepared request.</summary>
        public bool IsFor(ExtractionRequest request) => ReferenceEquals(_request, request);

        internal static ExtractionResult Create(ExtractionRequest request, string text, string extractorId,
            string extractorVersion, DateTimeOffset completedAt)
        {
            ArgumentNullException.ThrowIfNull(request);
            ArgumentNullException.ThrowIfNull(text);
            ExtractionProvenance provenance = new(request.SourceRevision, request.Format, extractorId, extractorVersion, completedAt);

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

            return new Success(request, text, provenance);
        }
    }

    public sealed class Rejected : ExtractionResult
    {
        internal Rejected(ExtractionOutcome outcome) : base(outcome)
        {
            if (outcome is not (
                ExtractionOutcome.NoRegisteredAdapter or ExtractionOutcome.HostUnavailable
                or ExtractionOutcome.DeadlineExceeded or ExtractionOutcome.WorkerCrashed
                or ExtractionOutcome.InputLimitExceeded or ExtractionOutcome.OutputLimitExceeded or ExtractionOutcome.MemoryLimitExceeded
                or ExtractionOutcome.InvalidContent or ExtractionOutcome.ProtectedContent
                or ExtractionOutcome.ReadFailed or ExtractionOutcome.InvalidWorkerReply
                or ExtractionOutcome.FileChanged or ExtractionOutcome.PathAbsent or ExtractionOutcome.RootRecheckRequired
                or ExtractionOutcome.PathBusy or ExtractionOutcome.RootUnavailable or ExtractionOutcome.RootUnverified
                or ExtractionOutcome.PathAccessDenied or ExtractionOutcome.RootAccessDenied or ExtractionOutcome.PathUnsafe
                or ExtractionOutcome.PathInvalidMetadata or ExtractionOutcome.NativeIoFailed or ExtractionOutcome.NativeProtocolError))
            {
                throw new ArgumentOutOfRangeException(nameof(outcome), "The outcome is not an extractor rejection.");
            }
        }
    }

    /// <summary>Creates a typed adapter rejection, not an admission or settlement outcome.</summary>
    public static Rejected Reject(ExtractionOutcome outcome) => new(outcome);

    /// <summary>Validates decoded worker text and stamps provenance using only host data.</summary>
    /// <remarks>Extractor ID, version, and completion time must come from the trusted registration and host clock.</remarks>
    public static ExtractionResult FromWorkerText(ExtractionRequest request, string text, string extractorId,
        string extractorVersion, DateTimeOffset completedAt) =>
        Success.Create(request, text, extractorId, extractorVersion, completedAt);
}
