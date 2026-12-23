using LocalFileIntelligence.Application.Persistence;

namespace LocalFileIntelligence.Application.Extraction;

public enum ExtractionFormat
{
    PlainText = 1,
    Markdown,
    Json,
    Xml,
    Csv,
    Pdf,
    WordOpenXml,
    ExcelOpenXml,
    PowerPointOpenXml,
}

public readonly record struct ExtractionSourceRevision(long RootId, long FileId, long FileRevision, long PolicyRevision);

public abstract class ExtractionPreparation
{
    private ExtractionPreparation() { }

    public sealed class Ready : ExtractionPreparation
    {
        internal Ready(ExtractionRequest request) => Request = request;

        public ExtractionRequest Request { get; }
    }

    public sealed class Rejected : ExtractionPreparation
    {
        internal Rejected(ExtractionOutcome outcome) => Outcome = outcome;

        public ExtractionOutcome Outcome { get; }
    }
}

public sealed class ExtractionRequest
{
    private static readonly Dictionary<string, ExtractionFormat> Formats = new(StringComparer.OrdinalIgnoreCase)
    {
        [".txt"] = ExtractionFormat.PlainText,
        [".md"] = ExtractionFormat.Markdown,
        [".json"] = ExtractionFormat.Json,
        [".xml"] = ExtractionFormat.Xml,
        [".csv"] = ExtractionFormat.Csv,
        [".pdf"] = ExtractionFormat.Pdf,
        [".docx"] = ExtractionFormat.WordOpenXml,
        [".xlsx"] = ExtractionFormat.ExcelOpenXml,
        [".pptx"] = ExtractionFormat.PowerPointOpenXml,
    };

    private ExtractionRequest(IVerifiedExtractionSource source, ExtractionSourceObservation observation,
        ExtractionSourceRevision sourceRevision, ExtractionFormat format, ExtractionBudget budget)
    {
        Source = source;
        Observation = observation;
        SourceRevision = sourceRevision;
        Format = format;
        Budget = budget;
    }

    public IVerifiedExtractionSource Source { get; }
    public ExtractionSourceObservation Observation { get; }
    public ExtractionSourceRevision SourceRevision { get; }
    public ExtractionFormat Format { get; }
    public ExtractionBudget Budget { get; }

    public static ExtractionPreparation Prepare(
        IndexJob claim, FileEntry entry, IVerifiedExtractionSource source, ExtractionBudget budget)
    {
        ArgumentNullException.ThrowIfNull(claim);
        ArgumentNullException.ThrowIfNull(entry);
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(budget);

        if (claim.JobType != IndexJobType.Extract || claim.Status != IndexJobStatus.Running
            || claim.Id <= 0 || claim.RootId <= 0 || claim.FileId is not > 0
            || claim.ExpectedFileRevision is not > 0 || claim.ExpectedPolicyRevision <= 0
            || claim.Attempts is < 1 or > ExtractionSettlement.MaximumAttempts
            || string.IsNullOrWhiteSpace(claim.LeaseOwner) || claim.LeaseUntil is null)
        {
            throw new ArgumentException("Extraction requires an owned, running file extraction claim.", nameof(claim));
        }

        if (entry.RootId != claim.RootId || entry.Id != claim.FileId)
        {
            throw new ArgumentException("The entry does not belong to the extraction claim.", nameof(entry));
        }

        if (entry.Revision != claim.ExpectedFileRevision || entry.EntryType != IndexEntryType.File || entry.IsDeleted
            || entry.IndexingStatus is not (FileEntryIndexingStatus.Pending or FileEntryIndexingStatus.Indexed
                or FileEntryIndexingStatus.Failed)
            || entry.SizeBytes < 0 || string.IsNullOrWhiteSpace(entry.VolumeFileIdentity) || entry.NtfsChangeTimeTicks is not >= 0)
        {
            return new ExtractionPreparation.Rejected(ExtractionOutcome.JobStale);
        }

        ExtractionSourceObservation observation = source.Observation;
        if (observation.RootId != claim.RootId || observation.PolicyRevision != claim.ExpectedPolicyRevision
            || observation.SizeBytes < 0 || string.IsNullOrWhiteSpace(observation.VolumeFileIdentity)
            || observation.NtfsChangeTimeTicks is not >= 0)
        {
            return new ExtractionPreparation.Rejected(ExtractionOutcome.JobStale);
        }

        if (!string.Equals(observation.VolumeFileIdentity, entry.VolumeFileIdentity, StringComparison.Ordinal)
            || observation.SizeBytes != entry.SizeBytes || observation.NtfsChangeTimeTicks != entry.NtfsChangeTimeTicks
            || UtcTimestamp.Format(observation.CreatedAtFs) != UtcTimestamp.Format(entry.CreatedAtFs)
            || UtcTimestamp.Format(observation.ModifiedAtFs) != UtcTimestamp.Format(entry.ModifiedAtFs))
        {
            return new ExtractionPreparation.Rejected(ExtractionOutcome.FileChanged);
        }

        if (string.IsNullOrEmpty(entry.Extension) || !Formats.TryGetValue(entry.Extension, out ExtractionFormat format))
        {
            return new ExtractionPreparation.Rejected(ExtractionOutcome.UnsupportedFormat);
        }

        if (observation.SizeBytes > budget.MaxInputBytes)
        {
            return new ExtractionPreparation.Rejected(ExtractionOutcome.InputLimitAtAdmission);
        }

        ExtractionSourceRevision revision = new(claim.RootId, claim.FileId.Value, claim.ExpectedFileRevision.Value,
            claim.ExpectedPolicyRevision);
        return new ExtractionPreparation.Ready(new ExtractionRequest(source, observation, revision, format, budget));
    }
}
