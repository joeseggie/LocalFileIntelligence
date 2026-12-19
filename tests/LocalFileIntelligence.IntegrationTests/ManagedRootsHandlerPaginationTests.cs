using LocalFileIntelligence.Application.Persistence;
using LocalFileIntelligence.Contracts.V1;
using LocalFileIntelligence.Core.Configuration;
using LocalFileIntelligence.WindowsService.Ipc;

namespace LocalFileIntelligence.IntegrationTests;

public sealed class ManagedRootsHandlerPaginationTests
{
    private const int PageLimit = 32;

    [Fact]
    public async Task OversizedRootListReplyPaginatesWithoutSkippingOrReorderingRoots()
    {
        const int rootCount = 32;
        string path = @"C:\" + new string('r', 32_764);
        IndexRoot[] roots = Enumerable.Range(1, rootCount)
            .Select(id => new IndexRoot(id, path, path.ToUpperInvariant(), $"Synthetic root {id}", false,
                IndexRootStatus.Pending, "synthetic-volume", $"directory-{id}", 1, 0,
                DateTimeOffset.UnixEpoch, DateTimeOffset.UnixEpoch, null, null))
            .ToArray();
        ManagedRootsHandler handler = new(new RootRepository(roots));
        PipeRequestContext context = new(Guid.NewGuid(), 1, IpcEndpoint.Control, [],
            new IpcCredential(1, IpcCredentialKind.Control, [], 1, true, "synthetic"), IpcVersionPolicy.Default);

        List<long> returnedIds = [];
        long afterRootId = 0;
        int firstPageCount = 0;
        int pages = 0;
        do
        {
            IpcRequest<ListManagedRootsRequest> request = new(IpcProtocolVersion.Current, Guid.NewGuid(),
                ControlOperations.ListManagedRoots, new() { AfterRootId = afterRootId, Limit = PageLimit });
            PipeReply reply = await handler.ReadAsync(context, request, CancellationToken.None);
            ListManagedRootsResult page = Assert.IsType<PipeReply.Result<ListManagedRootsResult>>(reply).Value;
            Assert.NotEmpty(page.Roots);

            if (pages++ == 0)
            {
                firstPageCount = page.Roots.Count;
            }

            returnedIds.AddRange(page.Roots.Select(static root => root.RootId));
            if (page.NextAfterRootId is not long nextAfterRootId)
            {
                break;
            }

            Assert.Equal(page.Roots[^1].RootId, nextAfterRootId);
            Assert.True(nextAfterRootId > afterRootId);
            afterRootId = nextAfterRootId;
        } while (true);

        Assert.InRange(firstPageCount, 1, PageLimit - 1);
        Assert.True(pages > 1);
        Assert.Equal(Enumerable.Range(1, rootCount).Select(static id => (long)id), returnedIds);
    }

    private sealed class RootRepository(IReadOnlyList<IndexRoot> roots) : IIndexRootRepository
    {
        public Task<IReadOnlyList<IndexRoot>> ListAsync(CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return Task.FromResult(roots);
        }

        public Task<IndexRoot> AddAsync(IndexRootRegistration registration, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Task<IndexRoot?> GetByIdAsync(long id, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Task<RootExclusionSnapshot?> GetExclusionsAsync(
            long id, long expectedPolicyRevision, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Task<IndexRoot> ReplaceExclusionsAsync(
            long id,
            long expectedPolicyRevision,
            IReadOnlyList<IndexPathExclusion> exclusions,
            DateTimeOffset updatedAt,
            CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Task<IndexRoot?> UpdateDetailsAsync(
            long id, string displayName, DateTimeOffset updatedAt, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Task<IndexRoot?> UpdateStateAsync(
            long id,
            bool enabled,
            IndexRootStatus status,
            DateTimeOffset updatedAt,
            CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Task<bool> RemoveAsync(long id, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();
    }
}
