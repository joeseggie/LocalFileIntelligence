using LocalFileIntelligence.Application.Persistence;

namespace LocalFileIntelligence.Application.Enumeration;

public sealed record VerifiedPathAncestor(string PathKey, string VolumeFileIdentity);

public sealed record VerifiedPathObservation(VerifiedRootMetadata File, IReadOnlyList<VerifiedPathAncestor> Ancestors);

public sealed record IndexedPathEndpoint(string RelativePath, IndexEntryType EntryType, bool IsDeleted);

public sealed record VerifiedPathAbsence(
    long RootId, long PolicyRevision, string PathKey, string MissingRelativePath,
    IReadOnlyList<VerifiedPathAncestor> Ancestors);

public abstract record VerifiedPathLookup
{
    private VerifiedPathLookup() { }

    public sealed record Opened(IVerifiedPathFile File) : VerifiedPathLookup;
    public sealed record Absent(VerifiedPathAbsence Evidence) : VerifiedPathLookup;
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
    VerifiedPathLookup Open(IndexRoot root, RootExclusionSnapshot exclusions, string pathKey, CancellationToken token,
        IndexedPathEndpoint? indexed = null);
    VerifiedRootProbe ProbeRoot(IndexRoot root, CancellationToken token);
}
