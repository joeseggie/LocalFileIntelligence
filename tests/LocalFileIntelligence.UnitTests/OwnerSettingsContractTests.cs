using System.Text;
using LocalFileIntelligence.Contracts.V1;
using static LocalFileIntelligence.UnitTests.IpcWireFixtures;

namespace LocalFileIntelligence.UnitTests;

public sealed class OwnerSettingsContractTests
{
    private static readonly Guid Correlation = Guid.NewGuid();

    [Theory]
    [InlineData(ControlOperations.GetLocalSettings, "{}", true)]
    [InlineData(ControlOperations.UpdateLocalSettings, """{"intervalMinutes":120,"expectedRevision":"00000000-0000-0000-0000-000000000000"}""", false)]
    [InlineData(ControlOperations.GetRootExclusions, """{"rootId":1}""", true)]
    [InlineData(ControlOperations.ReplaceRootExclusions, """{"rootId":1,"expectedPolicyRevision":1,"rules":[]}""", false)]
    public void SettingsOperationsRequireOwnerControlAndMinorTwo(string operation, string payload, bool readOnly)
    {
        Assert.IsType<IpcRequestReadResult.Accepted>(Read(operation, payload));
        Assert.Equal(readOnly, IpcOperation.Find(operation)?.IsReadOnly);
        Assert.Equal(IpcErrorCodes.UnknownOperation, Assert.IsType<IpcRequestReadResult.Rejected>(
            Read(operation, payload, minor: 1)).Error.Code);
        Assert.Equal(IpcErrorCodes.UnknownOperation, Assert.IsType<IpcRequestReadResult.Rejected>(
            Read(operation, payload, endpoint: IpcEndpoint.Query)).Error.Code);
    }

    [Fact]
    public void PublicDecoderEnforcesTheDashboardsIntroducingMinor()
    {
        Assert.Equal(IpcErrorCodes.UnknownOperation, Assert.IsType<IpcRequestReadResult.Rejected>(
            Read(ControlOperations.GetDashboardStatus, "{}", minor: 0)).Error.Code);
        Assert.IsType<IpcRequestReadResult.Accepted>(Read(ControlOperations.GetDashboardStatus, "{}", minor: 1));
    }

    [Theory]
    [InlineData(ControlOperations.GetLocalSettings, """{"rootId":1}""")]
    [InlineData(ControlOperations.UpdateLocalSettings, """{"intervalMinutes":29,"expectedRevision":"00000000-0000-0000-0000-000000000000"}""")]
    [InlineData(ControlOperations.UpdateLocalSettings, """{"intervalMinutes":121,"expectedRevision":"00000000-0000-0000-0000-000000000000"}""")]
    [InlineData(ControlOperations.UpdateLocalSettings, """{"intervalMinutes":31}""")]
    [InlineData(ControlOperations.UpdateLocalSettings, """{"resetMalformed":false}""")]
    [InlineData(ControlOperations.UpdateLocalSettings, """{"resetMalformed":true,"intervalMinutes":null}""")]
    [InlineData(ControlOperations.GetRootExclusions, """{"rootId":1,"expectedPolicyRevision":1}""")]
    [InlineData(ControlOperations.ReplaceRootExclusions, """{"rootId":1,"expectedPolicyRevision":1,"rules":[{"relativePath":"Folder"}]}""")]
    [InlineData(ControlOperations.ReplaceRootExclusions, """{"rootId":1,"expectedPolicyRevision":0,"rules":[]}""")]
    public void InvalidEditShapesAreRejectedBeforeDispatch(string operation, string payload) =>
        Assert.Equal(IpcErrorCodes.InvalidRequest, Assert.IsType<IpcRequestReadResult.Rejected>(Read(operation, payload)).Error.Code);

    [Theory]
    [InlineData(IpcErrorCodes.ExclusionPathUnverified, null, ExclusionRuleFailure.Missing)]
    [InlineData(IpcErrorCodes.ServiceUnavailable, 0, ExclusionRuleFailure.Missing)]
    [InlineData(IpcErrorCodes.ExclusionPathUnverified, -1, ExclusionRuleFailure.Missing)]
    [InlineData(IpcErrorCodes.ExclusionPathUnverified, 256, ExclusionRuleFailure.Missing)]
    [InlineData(IpcErrorCodes.ExclusionPathUnverified, 0, (ExclusionRuleFailure)99)]
    public void InvalidRuleDetailsAreArgumentErrorsForTheWriter(string code, int? index, ExclusionRuleFailure reason)
    {
        ExclusionRuleError? detail = index is int row ? new() { Index = row, Reason = reason } : null;
        var error = Assert.Throws<ArgumentException>(() => IpcError.Create(code, Correlation, false, detail));
        Assert.Equal("exclusionRule", error.ParamName);
    }

    [Theory]
    [InlineData(0, "missing", true)]
    [InlineData(255, "alias", true)]
    [InlineData(-1, "invalid", false)]
    [InlineData(256, "unsafe", false)]
    [InlineData(3, "a synthetic path", false)]
    public void RuleFailureHasOnlyBoundedTypedDetail(int index, string reason, bool valid)
    {
        Guid id = Guid.NewGuid();
        const string operation = ControlOperations.ReplaceRootExclusions;
        byte[] error = Body(2);
        if (valid)
        {
            IpcError decoded = Assert.IsType<IpcError>(IpcJson.ReadResponse<ReplaceRootExclusionsResult>(
                error, IpcEndpoint.Control, operation, id).Error);
            Assert.Equal(index, decoded.ExclusionRule?.Index);
            Assert.DoesNotContain("private synthetic detail", decoded.Message);
            Assert.Equal(Correlation, decoded.CorrelationId);
        }
        else
        {
            Assert.Throws<IpcProtocolException>(() => IpcJson.ReadResponse<ReplaceRootExclusionsResult>(error, IpcEndpoint.Control, operation, id));
        }

        Assert.Throws<IpcProtocolException>(() => IpcJson.ReadResponse<ReplaceRootExclusionsResult>(Body(1), IpcEndpoint.Control, operation, id));
        Assert.Throws<IpcProtocolException>(() => IpcJson.ReadResponse<LocalSettingsSnapshot>(error, IpcEndpoint.Control, ControlOperations.GetLocalSettings, id));
        Assert.Throws<IpcProtocolException>(() => IpcJson.ReadResponse<ListIndexRootsResult>(error, IpcEndpoint.Query, QueryOperations.ListIndexRoots, id));

        byte[] Body(int minor) => Encoding.UTF8.GetBytes($$"""
            {"protocolVersion":{"major":1,"minor":{{minor}}},"requestId":"{{id:D}}",
             "error":{"code":"EXCLUSION_PATH_UNVERIFIED","message":"private synthetic detail",
             "retryable":false,"correlationId":"{{Correlation:D}}","exclusionRule":{"index":{{index}},"reason":"{{reason}}" }
             }
            }
            """);
    }

    private static IpcRequestReadResult Read(string operation, string payload, int minor = 2,
        IpcEndpoint endpoint = IpcEndpoint.Control) =>
        IpcJson.ReadRequest(RequestBody(operation, payload, minor: minor), endpoint, hasSession: true, Correlation);
}
