namespace LocalFileIntelligence.Core.Configuration;

public sealed record LocalIndexSettings(int IntervalMinutes, Guid Revision)
{
    public const int DefaultInterval = 30;
    public const int MaximumInterval = 120;
    public static LocalIndexSettings Default { get; } = new(DefaultInterval, Guid.Empty);

    public static bool IsValidInterval(int minutes) => minutes is >= DefaultInterval and <= MaximumInterval;
}
