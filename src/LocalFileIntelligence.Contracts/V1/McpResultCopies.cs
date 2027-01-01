using System.Text.Json;

namespace LocalFileIntelligence.Contracts.V1;

internal static class McpResultCopies
{
    private static readonly int SuccessOverhead = CopySize(Prefix(isError: false)) + CopySize(Suffix) + 2;
    private static readonly int ErrorOverhead = CopySize(Prefix(isError: true)) + CopySize(Suffix) + 2;

    internal static ReadOnlySpan<byte> Prefix(bool isError) =>
        isError ? "{\"ok\":false,\"error\":"u8 : "{\"ok\":true,\"data\":"u8;

    internal static ReadOnlySpan<byte> Suffix => "}"u8;

    internal static int EnvelopeSize(ReadOnlySpan<byte> payload, bool isError = false) =>
        (isError ? ErrorOverhead : SuccessOverhead) + CopySize(payload);

    internal static int CopySize(ReadOnlySpan<byte> json) =>
        json.Length + JsonEncodedText.Encode(json).EncodedUtf8Bytes.Length;
}
