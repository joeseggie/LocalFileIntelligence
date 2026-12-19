using System.Buffers;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Unicode;

namespace LocalFileIntelligence.Contracts.V1;

public static class IpcJson
{
    private static readonly UTF8Encoding StrictUtf8 = new(false, true);
    private static readonly JavaScriptEncoder Encoder = JavaScriptEncoder.Create(UnicodeRanges.All);
    private static readonly JsonSerializerOptions RequestOptions = CreateOptions();
    private static readonly JsonSerializerOptions ResponseOptions = new(RequestOptions)
    {
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Skip,
    };

    public static IpcRequestReadResult ReadRequest(
        ReadOnlyMemory<byte> body, IpcEndpoint endpoint, bool hasSession, Guid correlationId) =>
        ReadRequestCore(body, endpoint, hasSession, correlationId, policy: null, pinned: null).Outcome;

    internal static IpcDecodedRequest ReadRequest(ReadOnlyMemory<byte> body, IpcEndpoint endpoint,
        IpcProtocolVersion? pinned, Guid correlationId, IpcVersionPolicy policy) =>
        ReadRequestCore(body, endpoint, pinned.HasValue, correlationId, policy, pinned);

    private static IpcDecodedRequest ReadRequestCore(ReadOnlyMemory<byte> body, IpcEndpoint endpoint,
        bool hasSession, Guid correlationId, IpcVersionPolicy? policy, IpcProtocolVersion? pinned)
    {
        ValidateEndpoint(endpoint);
        RequireCorrelationId(correlationId);
        Guid? requestId = null;
        IpcProtocolVersion? offered = null;
        IpcDecodedRequest Reject(string code) =>
            new(new IpcRequestReadResult.Rejected(requestId, IpcError.Create(code, correlationId)), offered);

        if (body.Length > IpcLimits.MaxBodyBytes)
        {
            return Reject(IpcErrorCodes.SizeLimitExceeded);
        }

        try
        {
            using JsonDocument document = Parse(body);
            JsonElement root = document.RootElement;
            if (!TryReadId(root, out Guid id))
            {
                return Reject(IpcErrorCodes.InvalidRequest);
            }

            requestId = id;
            if (!TryReadVersion(root, out IpcProtocolVersion version, out JsonElement versionJson))
            {
                return Reject(IpcErrorCodes.InvalidRequest);
            }

            offered = version;
            if (version.Major != (policy?.Maximum.Major ?? IpcProtocolVersion.Current.Major)
                || (pinned.HasValue && version != pinned.Value))
            {
                return Reject(IpcErrorCodes.ProtocolVersionMismatch);
            }

            if (HasUnexpectedMembers(versionJson, "major", "minor")
                || HasUnexpectedMembers(root, "protocolVersion", "requestId", "operation", "payload")
                || !root.TryGetProperty("operation", out JsonElement operationJson)
                || operationJson.ValueKind != JsonValueKind.String
                || !root.TryGetProperty("payload", out JsonElement payload) || payload.ValueKind != JsonValueKind.Object)
            {
                return Reject(IpcErrorCodes.InvalidRequest);
            }

            string operation = ReadString(operationJson);
            if (!IpcPayloadValidation.Text(operation, 1, 64))
            {
                return Reject(IpcErrorCodes.InvalidRequest);
            }

            if (JsonMarshal.GetRawUtf8Value(payload).Length > IpcLimits.MaxRequestPayloadBytes)
            {
                return Reject(IpcErrorCodes.SizeLimitExceeded);
            }

            bool opensSession = operation == (endpoint == IpcEndpoint.Query ? QueryOperations.OpenSession : ControlOperations.OpenSession);
            if (opensSession == hasSession)
            {
                return Reject(IpcErrorCodes.AccessDenied);
            }

            IpcOperation? definition = IpcOperation.Find(operation);
            if (definition is null || definition.Endpoint != endpoint
                || (policy is not null ? !policy.SupportsOperation(operation, definition, pinned ?? policy.SelectReplyVersion(version))
                    : version.Minor < definition.MinimumMinor))
            {
                return Reject(IpcErrorCodes.UnknownOperation);
            }

            ValidateStrings(payload);
            return new(new IpcRequestReadResult.Accepted(definition.Bind(version, id, operation, payload)), version);
        }
        catch (JsonException)
        {
            return Reject(IpcErrorCodes.InvalidRequest);
        }
    }

    public static byte[] WriteRequest<TPayload>(IpcRequest<TPayload> request) where TPayload : class =>
        WriteRequest(request, policy: null);

    internal static byte[] WriteRequest<TPayload>(IpcRequest<TPayload> request, IpcVersionPolicy? policy) where TPayload : class
    {
        ArgumentNullException.ThrowIfNull(request);
        ValidateWriteHeader(request.ProtocolVersion, request.RequestId, policy);
        if (IpcOperation.Find(request.Operation)?.RequestType != typeof(TPayload))
        {
            throw new IpcProtocolException(IpcErrorCodes.UnknownOperation);
        }

        if (!IpcPayloadValidation.IsRequest(request.Payload))
        {
            throw new IpcProtocolException(IpcErrorCodes.InvalidRequest);
        }

        byte[] payload = Encode(writer => JsonSerializer.Serialize(writer, request.Payload, RequestOptions),
            IpcLimits.MaxRequestPayloadBytes);
        try
        {
            return Encode(writer =>
            {
                StartEnvelope(writer, request.ProtocolVersion, request.RequestId);
                writer.WriteString("operation", request.Operation);
                writer.WritePropertyName("payload");
                writer.WriteRawValue(payload, skipInputValidation: true);
                writer.WriteEndObject();
            }, IpcLimits.MaxBodyBytes);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(payload);
        }
    }

    public static IpcResponse<TResult> ReadResponse<TResult>(
        ReadOnlyMemory<byte> body, IpcEndpoint endpoint, string expectedOperation, Guid expectedRequestId) where TResult : class =>
        ReadResponse<TResult>(body, endpoint, expectedOperation, expectedRequestId, policy: null, pinned: null);

    internal static IpcResponse<TResult> ReadResponse<TResult>(ReadOnlyMemory<byte> body, IpcEndpoint endpoint,
        string expectedOperation, Guid expectedRequestId, IpcVersionPolicy? policy, IpcProtocolVersion? pinned) where TResult : class
    {
        ValidateEndpoint(endpoint);
        ValidateResponseOperation<TResult>(endpoint, expectedOperation);
        if (expectedRequestId == Guid.Empty)
        {
            throw new ArgumentException("The expected request ID must not be empty.", nameof(expectedRequestId));
        }

        if (body.Length > IpcLimits.MaxBodyBytes)
        {
            throw new IpcProtocolException(IpcErrorCodes.SizeLimitExceeded);
        }

        bool versionMismatch = false;
        try
        {
            using JsonDocument document = Parse(body);
            JsonElement root = document.RootElement;
            if (!TryReadId(root, out Guid id) || id != expectedRequestId
                || !TryReadVersion(root, out IpcProtocolVersion version, out _))
            {
                throw new JsonException();
            }

            versionMismatch = version.Major != (policy?.Maximum.Major ?? IpcProtocolVersion.Current.Major);
            if (pinned is { } expected && version != expected)
            {
                throw new IpcProtocolException(IpcErrorCodes.ProtocolVersionMismatch);
            }

            bool hasResult = root.TryGetProperty("result", out JsonElement result);
            bool hasError = root.TryGetProperty("error", out JsonElement error);
            if (hasResult == hasError || (versionMismatch && (!hasError || !IsVersionMismatchError(error))))
            {
                throw new JsonException();
            }

            if (hasResult && policy is not null && !policy.Supports(version))
            {
                throw new IpcProtocolException(IpcErrorCodes.ProtocolVersionMismatch);
            }

            ValidateStrings(versionMismatch ? error : root);
            if (hasError)
            {
                IpcError ipcError = Bind<IpcError>(error, ResponseOptions);
                if (ipcError.ExclusionRule is not null && !AllowsRuleError(endpoint, expectedOperation, version))
                {
                    throw new JsonException();
                }

                if (endpoint == IpcEndpoint.Query && IpcErrorCodes.IsControlOnly(ipcError.Code))
                {
                    ipcError = IpcError.Create(IpcErrorCodes.ServiceUnavailable, ipcError.CorrelationId);
                }
                else if (ipcError.Retryable && !IpcErrorCodes.CanRetry(ipcError.Code, endpoint))
                {
                    ipcError = IpcError.Create(ipcError.Code, ipcError.CorrelationId);
                }

                return IpcResponse<TResult>.Failure(version, id, ipcError);
            }

            if (!root.TryGetProperty("operation", out JsonElement operation) || operation.ValueKind != JsonValueKind.String
                || !operation.ValueEquals(expectedOperation))
            {
                throw new JsonException();
            }

            TResult value = Bind<TResult>(result, ResponseOptions);
            if (!IpcPayloadValidation.IsResult(value, writing: false) || !IpcPayloadValidation.HasResultMarkers(value, result))
            {
                throw new JsonException();
            }

            return IpcResponse<TResult>.Success(version, id, value);
        }
        catch (JsonException)
        {
            throw new IpcProtocolException(versionMismatch ? IpcErrorCodes.ProtocolVersionMismatch : IpcErrorCodes.InvalidRequest);
        }
    }

    public static byte[] WriteResponse<TResult>(
        IpcResponse<TResult> response, IpcEndpoint endpoint, string operation, Guid correlationId) where TResult : class =>
        WriteResponse(response, endpoint, operation, correlationId, policy: null);

    internal static byte[] SerializeResult<T>(T value) => JsonSerializer.SerializeToUtf8Bytes(value, ResponseOptions);

    internal static byte[] WriteResponse<TResult>(IpcResponse<TResult> response, IpcEndpoint endpoint, string operation,
        Guid correlationId, IpcVersionPolicy? policy, bool allowSizeFallback = true) where TResult : class
    {
        ArgumentNullException.ThrowIfNull(response);
        ValidateEndpoint(endpoint);
        ValidateResponseOperation<TResult>(endpoint, operation);
        RequireCorrelationId(correlationId);
        ValidateWriteHeader(response.ProtocolVersion, response.RequestId, policy);

        if (response.Error is { } error)
        {
            return EncodeError(response.ProtocolVersion, response.RequestId, error, endpoint, correlationId, operation);
        }

        if (!IpcPayloadValidation.IsResult(response.Result, writing: true))
        {
            throw new IpcProtocolException(IpcErrorCodes.InvalidRequest);
        }

        try
        {
            return Encode(writer =>
            {
                StartEnvelope(writer, response.ProtocolVersion, response.RequestId);
                writer.WriteString("operation", operation);
                writer.WritePropertyName("result");
                JsonSerializer.Serialize(writer, response.Result, ResponseOptions);
                writer.WriteEndObject();
            }, IpcLimits.MaxBodyBytes);
        }
        catch (IpcProtocolException failure) when (allowSizeFallback && failure.Code == IpcErrorCodes.SizeLimitExceeded)
        {
            return EncodeError(response.ProtocolVersion, response.RequestId, IpcError.Create(IpcErrorCodes.SizeLimitExceeded, correlationId),
                endpoint, correlationId);
        }
    }

    public static byte[] WriteRejection(IpcRequestReadResult.Rejected rejection, IpcEndpoint endpoint, Guid correlationId) =>
        WriteRejection(rejection, endpoint, correlationId, IpcProtocolVersion.Current, policy: null);

    internal static byte[] WriteRejection(IpcRequestReadResult.Rejected rejection, IpcEndpoint endpoint, Guid correlationId,
        IpcProtocolVersion version, IpcVersionPolicy? policy)
    {
        ArgumentNullException.ThrowIfNull(rejection);
        ValidateEndpoint(endpoint);
        RequireCorrelationId(correlationId);
        if (rejection.RequestId is not { } id)
        {
            throw new IpcProtocolException(IpcErrorCodes.InvalidRequest);
        }

        ValidateWriteHeader(version, id, policy);
        return EncodeError(version, id, rejection.Error, endpoint, correlationId);
    }

    internal static T BindRequest<T>(JsonElement payload) where T : class
    {
        // No v1 request field accepts explicit null, even when it can be omitted.
        if (payload.EnumerateObject().Any(static property => property.Value.ValueKind == JsonValueKind.Null))
        {
            throw new JsonException();
        }

        T value = Bind<T>(payload, RequestOptions);
        return IpcPayloadValidation.IsRequest(value) ? value : throw new JsonException();
    }

    private static T Bind<T>(JsonElement json, JsonSerializerOptions options) where T : class =>
        json.ValueKind == JsonValueKind.Object ? json.Deserialize<T>(options) ?? throw new JsonException() : throw new JsonException();

    private static bool IsVersionMismatchError(JsonElement error) =>
        error.ValueKind == JsonValueKind.Object && error.TryGetProperty("code", out JsonElement code)
        && code.ValueKind == JsonValueKind.String && ReadString(code) == IpcErrorCodes.ProtocolVersionMismatch;

    private static JsonDocument Parse(ReadOnlyMemory<byte> body)
    {
        try
        {
            _ = StrictUtf8.GetCharCount(body.Span);
            return JsonDocument.Parse(body, new JsonDocumentOptions
            {
                AllowDuplicateProperties = false,
                MaxDepth = IpcLimits.MaxJsonDepth,
            });
        }
        catch (DecoderFallbackException)
        {
            throw new JsonException();
        }
        catch (InvalidOperationException)
        {
            // Duplicate-name checking unescapes property names during parsing.
            throw new JsonException();
        }
    }

    private static bool TryReadId(JsonElement root, out Guid id)
    {
        id = default;
        return root.ValueKind == JsonValueKind.Object
            && root.TryGetProperty("requestId", out JsonElement json) && json.ValueKind == JsonValueKind.String
            && ReadString(json) is { Length: 36 } text && Guid.TryParseExact(text, "D", out id) && id != Guid.Empty;
    }

    private static bool TryReadVersion(JsonElement root, out IpcProtocolVersion version, out JsonElement json)
    {
        version = default;
        if (!root.TryGetProperty("protocolVersion", out json) || json.ValueKind != JsonValueKind.Object
            || !json.TryGetProperty("major", out JsonElement major) || major.ValueKind != JsonValueKind.Number
            || !json.TryGetProperty("minor", out JsonElement minor) || minor.ValueKind != JsonValueKind.Number
            || !major.TryGetInt32(out int majorNumber) || !minor.TryGetInt32(out int minorNumber))
        {
            return false;
        }

        version = new(majorNumber, minorNumber);
        return version.IsValid;
    }

    private static bool HasUnexpectedMembers(JsonElement json, params string[] names) =>
        json.EnumerateObject().Any(property => !names.Contains(ReadName(property), StringComparer.Ordinal));

    private static void ValidateStrings(JsonElement json)
    {
        switch (json.ValueKind)
        {
            case JsonValueKind.Object:
                foreach (JsonProperty property in json.EnumerateObject())
                {
                    _ = ReadName(property);
                    ValidateStrings(property.Value);
                }
                break;
            case JsonValueKind.Array:
                foreach (JsonElement item in json.EnumerateArray())
                {
                    ValidateStrings(item);
                }
                break;
            case JsonValueKind.String:
                _ = ReadString(json);
                break;
        }
    }

    private static string ReadName(JsonProperty property)
    {
        try
        {
            return property.Name;
        }
        catch (InvalidOperationException)
        {
            throw new JsonException();
        }
    }

    private static string ReadString(JsonElement json)
    {
        try
        {
            return json.GetString() ?? throw new JsonException();
        }
        catch (InvalidOperationException)
        {
            throw new JsonException();
        }
    }

    private static void StartEnvelope(Utf8JsonWriter writer, IpcProtocolVersion version, Guid id)
    {
        writer.WriteStartObject();
        writer.WritePropertyName("protocolVersion");
        JsonSerializer.Serialize(writer, version, RequestOptions);
        writer.WriteString("requestId", id);
    }

    internal static byte[] WriteOperationError(IpcProtocolVersion version, Guid id, IpcError error, IpcEndpoint endpoint,
        string operation, Guid correlationId, IpcVersionPolicy policy)
    {
        ValidateWriteHeader(version, id, policy);
        return EncodeError(version, id, error, endpoint, correlationId, operation);
    }

    private static bool AllowsRuleError(IpcEndpoint endpoint, string? operation, IpcProtocolVersion version) =>
        version.Major == IpcProtocolVersion.Current.Major && version.Minor >= ControlOperations.SettingsMinimumMinor
        && endpoint == IpcEndpoint.Control && operation == ControlOperations.ReplaceRootExclusions;

    private static byte[] EncodeError(IpcProtocolVersion version, Guid id, IpcError error, IpcEndpoint endpoint, Guid correlationId,
        string? operation = null)
    {
        ArgumentNullException.ThrowIfNull(error);
        if (error.CorrelationId != correlationId || IpcErrorCodes.KnownMessage(error.Code) is null
            || (endpoint == IpcEndpoint.Query && IpcErrorCodes.IsControlOnly(error.Code))
            || (error.Retryable && !IpcErrorCodes.CanRetry(error.Code, endpoint))
            || (error.ExclusionRule is not null && !AllowsRuleError(endpoint, operation, version)))
        {
            throw new IpcProtocolException(IpcErrorCodes.InvalidRequest);
        }

        return Encode(writer =>
        {
            StartEnvelope(writer, version, id);
            writer.WritePropertyName("error");
            JsonSerializer.Serialize(writer, error, ResponseOptions);
            writer.WriteEndObject();
        }, IpcLimits.MaxBodyBytes);
    }

    private static byte[] Encode(Action<Utf8JsonWriter> write, int limit)
    {
        using BoundedJsonBuffer buffer = new(limit);
        using Utf8JsonWriter writer = new(buffer, new JsonWriterOptions { Encoder = Encoder, MaxDepth = IpcLimits.MaxJsonDepth });
        try
        {
            write(writer);
            writer.Flush();
            return buffer.ToArray();
        }
        catch (JsonException)
        {
            throw new IpcProtocolException(IpcErrorCodes.InvalidRequest);
        }
    }

    private static JsonSerializerOptions CreateOptions()
    {
        JsonSerializerOptions options = new(JsonSerializerOptions.Strict)
        {
            PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
            MaxDepth = IpcLimits.MaxJsonDepth,
            Encoder = Encoder,
        };
        options.Converters.Add(new IpcTimestampConverter());
        options.Converters.Add(new IpcEnumConverterFactory());
        return options;
    }

    private static void ValidateWriteHeader(IpcProtocolVersion version, Guid id, IpcVersionPolicy? policy)
    {
        if (id == Guid.Empty || !(policy?.Supports(version) ?? version == IpcProtocolVersion.Current))
        {
            throw new IpcProtocolException(IpcErrorCodes.InvalidRequest);
        }
    }

    private static void ValidateResponseOperation<TResult>(IpcEndpoint endpoint, string operation)
    {
        if (IpcOperation.Find(operation) is not { } definition
            || definition.Endpoint != endpoint || definition.ResultType != typeof(TResult))
        {
            throw new IpcProtocolException(IpcErrorCodes.InvalidRequest);
        }
    }

    private static void ValidateEndpoint(IpcEndpoint endpoint)
    {
        if (!Enum.IsDefined(endpoint))
        {
            throw new ArgumentOutOfRangeException(nameof(endpoint));
        }
    }

    private static void RequireCorrelationId(Guid correlationId)
    {
        if (correlationId == Guid.Empty)
        {
            throw new ArgumentException("A correlation ID must not be empty.", nameof(correlationId));
        }
    }

    private sealed class BoundedJsonBuffer(int limit) : IBufferWriter<byte>, IDisposable
    {
        private byte[] _buffer = [];
        private int _written;

        public void Advance(int count)
        {
            ArgumentOutOfRangeException.ThrowIfNegative(count);
            if (count > limit - _written)
            {
                throw new IpcProtocolException(IpcErrorCodes.SizeLimitExceeded);
            }

            if (count > _buffer.Length - _written)
            {
                throw new InvalidOperationException("Cannot advance past the end of the JSON buffer.");
            }

            _written += count;
        }

        public Memory<byte> GetMemory(int sizeHint = 0)
        {
            ArgumentOutOfRangeException.ThrowIfNegative(sizeHint);
            // Writer growth hints include worst-case escaping and need not equal bytes actually committed.
            if (sizeHint > 4 * IpcLimits.MaxBodyBytes)
            {
                throw new IpcProtocolException(IpcErrorCodes.SizeLimitExceeded);
            }

            sizeHint = Math.Max(sizeHint, 1);
            if (sizeHint > _buffer.Length - _written)
            {
                byte[] grown = new byte[Math.Max(256, _buffer.Length + Math.Max(sizeHint, _buffer.Length))];
                _buffer.AsSpan(0, _written).CopyTo(grown);
                CryptographicOperations.ZeroMemory(_buffer);
                _buffer = grown;
            }

            return _buffer.AsMemory(_written);
        }

        public Span<byte> GetSpan(int sizeHint = 0) => GetMemory(sizeHint).Span;
        public byte[] ToArray() => _buffer.AsSpan(0, _written).ToArray();
        public void Dispose() => CryptographicOperations.ZeroMemory(_buffer);
    }
}
