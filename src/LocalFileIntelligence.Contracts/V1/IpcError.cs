using System.Text.Json;
using System.Text.Json.Serialization;

namespace LocalFileIntelligence.Contracts.V1;

public static class IpcErrorCodes
{
    public const string RootNotFound = "ROOT_NOT_FOUND";
    public const string RootDisabled = "ROOT_DISABLED";
    public const string FileNotFound = "FILE_NOT_FOUND";
    public const string PathOutsideRoot = "PATH_OUTSIDE_ROOT";
    public const string ContentNotAvailable = "CONTENT_NOT_AVAILABLE";
    public const string UnsupportedFileType = "UNSUPPORTED_FILE_TYPE";
    public const string SizeLimitExceeded = "SIZE_LIMIT_EXCEEDED";
    public const string IndexBusy = "INDEX_BUSY";
    public const string ServiceUnavailable = "SERVICE_UNAVAILABLE";
    public const string AccessDenied = "ACCESS_DENIED";

    public const string InvalidRequest = "INVALID_REQUEST";
    public const string UnknownOperation = "UNKNOWN_OPERATION";
    public const string ProtocolVersionMismatch = "PROTOCOL_VERSION_MISMATCH";

    public const string RootPathUnsupported = "ROOT_PATH_UNSUPPORTED";
    public const string RootStorageOverlap = "ROOT_STORAGE_OVERLAP";
    public const string RootOverlap = "ROOT_OVERLAP";
    public const string RootVerificationFailed = "ROOT_VERIFICATION_FAILED";
    public const string RootStateConflict = "ROOT_STATE_CONFLICT";
    public const string ControlTimeout = "CONTROL_TIMEOUT";
    public const string SettingsRevisionConflict = "SETTINGS_REVISION_CONFLICT";
    public const string SettingsInvalid = "SETTINGS_INVALID";
    public const string SettingsVersionUnsupported = "SETTINGS_VERSION_UNSUPPORTED";
    public const string ExclusionPolicyConflict = "EXCLUSION_POLICY_CONFLICT";
    public const string ExclusionPolicyInvalid = "EXCLUSION_POLICY_INVALID";
    public const string ExclusionPathUnverified = "EXCLUSION_PATH_UNVERIFIED";

    internal const string GenericMessage = "The local indexing service could not complete the request.";

    internal static string? KnownMessage(string code) => code switch
    {
        RootNotFound => "The requested root is unavailable.",
        RootDisabled => "The requested root is disabled.",
        FileNotFound => "The requested file is unavailable.",
        PathOutsideRoot => "The requested relative path is invalid or outside the root.",
        ContentNotAvailable => "Current content is unavailable. Refresh the file metadata.",
        UnsupportedFileType => "The file type or encoding is unsupported.",
        SizeLimitExceeded => "The request or result exceeds a size limit. Narrow the request.",
        IndexBusy => "The index is busy or has changed. Retry within the deadline or restart paging.",
        ServiceUnavailable => "The local indexing service is unavailable.",
        AccessDenied => "Access is denied.",
        InvalidRequest => "The IPC message is invalid.",
        UnknownOperation => "The IPC operation is not supported on this endpoint.",
        ProtocolVersionMismatch => "The IPC protocol version is not supported for this connection.",
        RootPathUnsupported => "The selected root is not supported.",
        RootStorageOverlap => "The selected root overlaps the service data directory.",
        RootOverlap => "The selected root conflicts with an existing registration.",
        RootVerificationFailed => "The service could not verify the selected root.",
        RootStateConflict => "The root is not in an eligible state for this operation.",
        ControlTimeout => "The control deadline elapsed. The outcome is unknown; reload the affected state before trying again.",
        SettingsRevisionConflict => "Local settings changed. Reload them before saving.",
        SettingsInvalid => "The saved local settings are malformed.",
        SettingsVersionUnsupported => "This service cannot read the saved local settings format.",
        ExclusionPolicyConflict => "The exclusion policy changed. Reload it before saving.",
        ExclusionPolicyInvalid => "The saved exclusion policy is malformed. No rules were changed.",
        ExclusionPathUnverified => "An exclusion rule could not be verified.",
        _ => null,
    };

    internal static bool IsControlOnly(string code) =>
        code is RootPathUnsupported or RootStorageOverlap or RootOverlap or RootVerificationFailed or RootStateConflict or ControlTimeout
            or SettingsRevisionConflict or SettingsInvalid or SettingsVersionUnsupported or ExclusionPolicyConflict
            or ExclusionPolicyInvalid or ExclusionPathUnverified;

    internal static bool CanRetry(string code, IpcEndpoint? endpoint = null) =>
        code == IndexBusy || (code == ServiceUnavailable && endpoint != IpcEndpoint.Control);
}

public sealed class IpcError
{
    [JsonConstructor]
    internal IpcError(string code, string message, bool retryable, Guid correlationId, ExclusionRuleError? exclusionRule = null)
    {
        if (!IpcPayloadValidation.IsErrorCode(code) || !IpcPayloadValidation.Text(message, 1, 512)
            || correlationId == Guid.Empty || !ValidExclusionDetail(code, exclusionRule))
        {
            throw new JsonException();
        }

        Code = code;
        Message = IpcErrorCodes.KnownMessage(code) ?? IpcErrorCodes.GenericMessage;
        Retryable = retryable && IpcErrorCodes.CanRetry(code);
        CorrelationId = correlationId;
        ExclusionRule = exclusionRule;
    }

    public string Code { get; }
    public string Message { get; }
    public bool Retryable { get; }
    public Guid CorrelationId { get; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public ExclusionRuleError? ExclusionRule { get; }

    public static IpcError Create(string code, Guid correlationId, bool retryable = false) =>
        Create(code, correlationId, retryable, exclusionRule: null);

    internal static IpcError Create(string code, Guid correlationId, bool retryable, ExclusionRuleError? exclusionRule)
    {
        string message = IpcErrorCodes.KnownMessage(code)
            ?? throw new ArgumentException("Only a known IPC error code can be sent.", nameof(code));
        if (correlationId == Guid.Empty)
        {
            throw new ArgumentException("An IPC error requires a non-empty correlation ID.", nameof(correlationId));
        }

        if (retryable && !IpcErrorCodes.CanRetry(code))
        {
            throw new ArgumentException("This IPC error cannot be retried.", nameof(retryable));
        }

        if (!ValidExclusionDetail(code, exclusionRule))
        {
            throw new ArgumentException("Exclusion verification errors require a valid rule index and reason; other errors cannot carry rule detail.",
                nameof(exclusionRule));
        }

        return new(code, message, retryable, correlationId, exclusionRule);
    }

    private static bool ValidExclusionDetail(string code, ExclusionRuleError? exclusionRule) =>
        code == IpcErrorCodes.ExclusionPathUnverified
            ? exclusionRule is { Index: >= 0 and < 256 } && Enum.IsDefined(exclusionRule.Reason)
            : exclusionRule is null;
}

public sealed class IpcProtocolException : Exception
{
    internal IpcProtocolException(string code) : base(IpcErrorCodes.KnownMessage(code))
    {
        Code = code;
    }

    public string Code { get; }
}
