using System.Text.Json.Serialization;

namespace LocalFileIntelligence.Contracts.V1;

public sealed class OpenSessionRequest
{
    public required string ProfileId { get; init; }
    public required string Capability { get; init; }
}

public sealed class OpenSessionResult
{
    public required Guid SessionId { get; init; }
    public required DeclaredLocality Locality { get; init; }
}

public sealed class OpenControlSessionResult
{
    public required Guid SessionId { get; init; }
}

public enum DeclaredLocality
{
    [JsonStringEnumMemberName("local")] Local,
    [JsonStringEnumMemberName("cloud")] Cloud,
    [JsonStringEnumMemberName("unknown")] Unknown,
}
