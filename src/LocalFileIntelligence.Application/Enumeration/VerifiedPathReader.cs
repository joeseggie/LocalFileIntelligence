using LocalFileIntelligence.Application.Persistence;

namespace LocalFileIntelligence.Application.Enumeration;

public sealed record VerifiedPathAncestor(string PathKey, string VolumeFileIdentity);

public sealed record VerifiedPathObservation(VerifiedRootMetadata File, IReadOnlyList<VerifiedPathAncestor> Ancestors);

public abstract record VerifiedPathLookup
{
    private VerifiedPathLookup() { }

    public sealed record Opened(IVerifiedPathFile File) : VerifiedPathLookup;
    public sealed record Rejected(PathJobOutcome Outcome) : VerifiedPathLookup;
}

public readonly record struct VerifiedPathHash(PathJobOutcome Outcome, string? Digest = null);

public interface IVerifiedPathFile : IDisposable
{
    VerifiedPathObservation Observation { get; }
    ValueTask<VerifiedPathHash> HashAsync(CancellationToken token);
    PathJobOutcome? Recheck(CancellationToken token);
}

public interface IVerifiedPathReader
{
    VerifiedPathLookup Open(IndexRoot root, RootExclusionSnapshot exclusions, string pathKey, CancellationToken token);
    PathJobOutcome? ProbeRoot(IndexRoot root, CancellationToken token);
}
