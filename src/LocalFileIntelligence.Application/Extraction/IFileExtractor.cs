namespace LocalFileIntelligence.Application.Extraction;

public interface IFileExtractor
{
    /// <summary>
    /// Uses the request's verified source at most once in an isolated local worker.
    /// The caller retains the source until this operation, including worker and I/O cleanup, finishes.
    /// </summary>
    /// <remarks>
    /// Only the adapter can pass a verified read-only capability to the worker. Report source drift as
    /// <see cref="ExtractionOutcome.FileChanged"/> and expected operational failures as typed rejections.
    /// No partial or late output is accepted. Caller cancellation takes precedence over the extraction deadline.
    /// Before publishing a success, the caller must use <see cref="ExtractionResult.Success.IsFor"/> to verify
    /// the request binding, including its source revision and format, and apply the existing publication fences.
    /// </remarks>
    /// <exception cref="ArgumentException">The source is not owned by this verified adapter.</exception>
    /// <exception cref="ObjectDisposedException">The source has been disposed.</exception>
    /// <exception cref="InvalidOperationException">The single-use source has already been consumed.</exception>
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
