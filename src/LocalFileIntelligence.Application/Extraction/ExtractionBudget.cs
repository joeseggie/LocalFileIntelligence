namespace LocalFileIntelligence.Application.Extraction;

public sealed class ExtractionBudget
{
    private const int MaximumInputBytes = 16 * 1024 * 1024;
    private const int MaximumOutputChars = 2 * 1024 * 1024;
    private static readonly TimeSpan MaximumTimeout = TimeSpan.FromSeconds(10);

    public static ExtractionBudget Default { get; } = new(MaximumInputBytes, MaximumOutputChars, MaximumTimeout);

    public ExtractionBudget(int maxInputBytes, int maxOutputChars, TimeSpan timeout)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxInputBytes);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(maxInputBytes, MaximumInputBytes);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxOutputChars);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(maxOutputChars, MaximumOutputChars);
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(timeout, TimeSpan.Zero);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(timeout, MaximumTimeout);

        MaxInputBytes = maxInputBytes;
        MaxOutputChars = maxOutputChars;
        Timeout = timeout;
    }

    public int MaxInputBytes { get; }

    /// <summary>The output ceiling in UTF-16 code units, not bytes or Unicode scalars.</summary>
    public int MaxOutputChars { get; }

    public TimeSpan Timeout { get; }
}
