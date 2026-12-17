using LocalFileIntelligence.Core.Configuration;

namespace LocalFileIntelligence.Infrastructure.Ipc;

public static class LocalSettingsEdits
{
    public static bool IsValidInterval(int minutes) => LocalIndexSettings.IsValidInterval(minutes);
}
