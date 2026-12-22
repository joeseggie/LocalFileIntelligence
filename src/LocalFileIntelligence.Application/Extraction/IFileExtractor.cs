namespace LocalFileIntelligence.Application.Extraction;

public interface IFileExtractor
{
    /// <summary>
    /// Uses the request's verified source at most once in an isolated local worker.
    /// The caller retains the source until this operation, including worker and I/O cleanup, finishes.
    /// </summary>
    /// <remarks>
    /// The adapter must reject foreign, disposed, reused, or changed sources. Only the adapter
    /// can pass a verified read-only capability to the worker. No partial or late output is accepted.
    /// Caller cancellation takes precedence over the extraction deadline.
    /// </remarks>
    /// <exception cref="OperationCanceledException">The caller cancelled; worker and I/O cleanup has finished.</exception>
    ValueTask<ExtractionResult> ExtractAsync(ExtractionRequest request, CancellationToken cancellationToken);
}

public interface IVerifiedExtractionSource : IDisposable
{
    // The verified filesystem adapter owns creation and consumption; metadata alone grants no access.
    ExtractionSourceObservation Observation { get; }
}

public readonly record struct ExtractionSourceObservation(
    long RootId,
    long PolicyRevision,
    string? VolumeFileIdentity,
    long SizeBytes,
    DateTimeOffset CreatedAtFs,
    DateTimeOffset ModifiedAtFs,
    long? NtfsChangeTimeTicks)
{
    public override string ToString() => nameof(ExtractionSourceObservation);
}
