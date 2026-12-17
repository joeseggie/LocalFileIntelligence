using LocalFileIntelligence.Core.Configuration;

namespace LocalFileIntelligence.Application.Persistence;

public enum LocalSettingsStatus { Current, Malformed, Unsupported, Busy, Unavailable, Conflict, Denied }

public readonly record struct LocalSettingsRead(LocalSettingsStatus Status, LocalIndexSettings? Settings = null);

public readonly record struct LocalSettingsWrite(LocalSettingsRead State, bool Committed = false);

public interface ILocalSettingsReader
{
    Task<LocalSettingsRead> ReadAsync(CancellationToken cancellationToken);
}

public interface ILocalSettingsRepository : ILocalSettingsReader
{
    Task<LocalSettingsWrite> SaveAsync(int? intervalMinutes, Guid? expectedRevision, bool resetMalformed,
        IpcCredential credential, DateTimeOffset now, CancellationToken cancellationToken);
}
