namespace LocalFileIntelligence.Contracts.V1;

public static class IpcLimits
{
    public const int FramePrefixBytes = 4;
    public const int MaxFrameBytes = 1024 * 1024;
    public const int MaxBodyBytes = MaxFrameBytes - FramePrefixBytes;
    public const int MaxRequestPayloadBytes = 64 * 1024;
    public const int MaxMcpResultCopiesBytes = 248 * 1024;
    public const int MaxMcpResponseBytes = 256 * 1024;
    public const int QueryDeadlineSeconds = 10;
    public const int ControlDeadlineSeconds = 10;
    public const int MaxOwnerActivityRows = 50;

    internal const int MaxJsonDepth = 16;
}
