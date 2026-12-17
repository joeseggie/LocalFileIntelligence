using System.Text;
using LocalFileIntelligence.Application.Enrollment;
using LocalFileIntelligence.Application.Persistence;
using LocalFileIntelligence.Contracts.V1;
using LocalFileIntelligence.Core.Configuration;
using LocalFileIntelligence.WindowsService.Ipc;

namespace LocalFileIntelligence.IntegrationTests;

public sealed class OwnerExclusionErrorMappingTests
{
    [Theory]
    [InlineData(ExclusionNameIssue.Invalid, ExclusionRuleFailure.Invalid, "invalid")]
    [InlineData(ExclusionNameIssue.Alias, ExclusionRuleFailure.Alias, "alias")]
    [InlineData(ExclusionNameIssue.Missing, ExclusionRuleFailure.Missing, "missing")]
    [InlineData(ExclusionNameIssue.Ambiguous, ExclusionRuleFailure.Ambiguous, "ambiguous")]
    [InlineData(ExclusionNameIssue.Unsafe, ExclusionRuleFailure.Unsafe, "unsafe")]
    public async Task VerificationFailuresMapToRedactedWireDetails(
        ExclusionNameIssue issue, ExclusionRuleFailure expected, string wireReason)
    {
        const string privateName = "synthetic-private-rule-name.txt";
        Repository repository = new();
        Verifier verifier = new(issue);
        OwnerSettingsHandler handler = CreateHandler(repository, verifier);
        IpcRequest<ReplaceRootExclusionsRequest> request = Request(
            [new() { RelativePath = "first.txt", Recursive = false }, new() { RelativePath = privateName, Recursive = false }]);

        var failure = Assert.IsType<PipeReply.Failure>(await handler.HandleAsync(Context(), request, default));
        Assert.Equal(IpcErrorCodes.ExclusionPathUnverified, failure.Code);
        Assert.Equal(1, failure.Rule?.Index);
        Assert.Equal(expected, failure.Rule?.Reason);
        Assert.False(failure.Retryable);
        Assert.False(failure.Committed);
        Assert.False(repository.Replaced);

        Guid correlation = Guid.NewGuid();
        byte[] body = failure.Encode(IpcEndpoint.Control, request, correlation, IpcProtocolVersion.Current, IpcVersionPolicy.Default);
        string json = Encoding.UTF8.GetString(body);
        Assert.DoesNotContain(privateName, json);
        Assert.Contains($"\"reason\":\"{wireReason}\"", json);
        IpcError decoded = Assert.IsType<IpcError>(IpcJson.ReadResponse<ReplaceRootExclusionsResult>(
            body, IpcEndpoint.Control, ControlOperations.ReplaceRootExclusions, request.RequestId).Error);
        Assert.Equal(IpcErrorCodes.ExclusionPathUnverified, decoded.Code);
        Assert.Equal("An exclusion rule could not be verified.", decoded.Message);
        Assert.Equal(correlation, decoded.CorrelationId);
        Assert.False(decoded.Retryable);
        Assert.Equal(1, decoded.ExclusionRule?.Index);
        Assert.Equal(expected, decoded.ExclusionRule?.Reason);
    }

    [Fact]
    public async Task InvalidLexicalRuleMapsToItsInputRowWithoutVerificationOrWrite()
    {
        Repository repository = new();
        Verifier verifier = new(ExclusionNameIssue.Missing);
        OwnerSettingsHandler handler = CreateHandler(repository, verifier);
        IpcRequest<ReplaceRootExclusionsRequest> request = Request(
            [new() { RelativePath = "valid.txt", Recursive = false }, new() { RelativePath = @"..\synthetic-private.txt", Recursive = false }]);

        var failure = Assert.IsType<PipeReply.Failure>(await handler.HandleAsync(Context(), request, default));
        Assert.Equal(IpcErrorCodes.ExclusionPathUnverified, failure.Code);
        Assert.Equal(1, failure.Rule?.Index);
        Assert.Equal(ExclusionRuleFailure.Invalid, failure.Rule?.Reason);
        Assert.False(failure.Retryable);
        Assert.False(failure.Committed);
        Assert.False(verifier.Called);
        Assert.False(repository.Replaced);
        byte[] body = failure.Encode(IpcEndpoint.Control, request, Guid.NewGuid(), IpcProtocolVersion.Current, IpcVersionPolicy.Default);
        Assert.DoesNotContain("synthetic-private.txt", Encoding.UTF8.GetString(body));
    }

    private static OwnerSettingsHandler CreateHandler(Repository repository, Verifier verifier)
    {
        OwnerExclusionEditor editor = new(repository, verifier, _ => false, TimeProvider.System);
        return new(null!, repository, editor, TimeProvider.System, _ => throw new InvalidOperationException("Unexpected wake."));
    }

    private static IpcRequest<ReplaceRootExclusionsRequest> Request(IReadOnlyList<ExclusionRule> rules) =>
        new(IpcProtocolVersion.Current, Guid.NewGuid(), ControlOperations.ReplaceRootExclusions,
            new() { RootId = 1, ExpectedPolicyRevision = 1, Rules = rules });

    private static PipeRequestContext Context()
    {
        IpcCredential credential = new(1, IpcCredentialKind.Control, [], 1, true, "local");
        return new(Guid.NewGuid(), credential.Id, IpcEndpoint.Control, [], credential, IpcVersionPolicy.Default);
    }

    private sealed class Verifier(ExclusionNameIssue issue) : IExclusionNameVerifier
    {
        public bool Called { get; private set; }

        public ExclusionNameVerification Verify(IndexRoot root, IReadOnlyList<PendingExclusionName> names, CancellationToken token)
        {
            Called = true;
            Assert.Equal(2, names.Count);
            return new(OwnerPolicyStatus.RuleUnverified, RuleIndex: names[1].Index, RuleIssue: issue);
        }
    }

    private sealed class Repository : IOwnerExclusionRepository
    {
        public bool Replaced { get; private set; }

        public Task<OwnerPolicyRead> ReadOwnerPolicyAsync(long rootId, CancellationToken token)
        {
            IndexRoot root = new(1, @"C:\synthetic", @"C:\SYNTHETIC", "synthetic", false, IndexRootStatus.Pending,
                "volume", "directory", 1, 0, DateTimeOffset.UnixEpoch, DateTimeOffset.UnixEpoch, null, null);
            return Task.FromResult(new OwnerPolicyRead(OwnerPolicyStatus.Current, root, new RootExclusionRules([])));
        }

        public Task<OwnerPolicyWrite> ReplaceOwnerPolicyAsync(IndexRoot expected, RootExclusionRules rules, bool confirmExpansion,
            IpcCredential credential, DateTimeOffset now, Func<IndexRoot, bool> overlapsStorage, CancellationToken token)
        {
            Replaced = true;
            throw new InvalidOperationException("Unexpected policy write.");
        }
    }
}
