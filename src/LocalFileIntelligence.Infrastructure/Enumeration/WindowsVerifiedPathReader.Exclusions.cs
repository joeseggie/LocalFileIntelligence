using LocalFileIntelligence.Application.Enrollment;
using LocalFileIntelligence.Application.Enumeration;
using LocalFileIntelligence.Application.Persistence;
using LocalFileIntelligence.Core.Configuration;
using LocalFileIntelligence.Infrastructure.Enrollment;
using Microsoft.Win32.SafeHandles;

namespace LocalFileIntelligence.Infrastructure.Enumeration;

public sealed partial class WindowsVerifiedPathReader
{
    private const int MaximumExclusionLookups = 1024;
    private static readonly TimeSpan ExclusionLookupBudget = TimeSpan.FromSeconds(5);

    public ExclusionNameVerification Verify(IndexRoot root, IReadOnlyList<PendingExclusionName> names, CancellationToken token)
    {
        using CancellationTokenSource budget = CancellationTokenSource.CreateLinkedTokenSource(token);
        budget.CancelAfter(ExclusionLookupBudget);
        CancellationToken lookup = budget.Token;
        ExclusionPins pins = new();
        bool transferred = false;
        int index = -1;
        try
        {
            DirectoryNode anchor;
            ulong volume;
            try
            {
                WindowsRootDirectoryVerifier.VerifiedDirectory directory = WindowsRootDirectoryVerifier.OpenForExclusions(root, lookup);
                pins.Add(directory);
                anchor = new(directory.Handle);
                volume = directory.Identity.VolumeSerial;
            }
            catch (Exception error) when (WindowsDirectoryErrors.IsVerificationFailure(error))
            {
                lookup.ThrowIfCancellationRequested();
                return new(OwnerPolicyStatus.BindingUnverified);
            }

            List<IndexPathExclusion> verified = [];
            int lookups = 0;
            foreach (PendingExclusionName name in names)
            {
                index = name.Index;
                string[] spellings = name.Rule.RelativePath.Split('\\', RootEnumerationLimits.MaximumDepth + 1);
                if (spellings.Length > RootEnumerationLimits.MaximumDepth)
                {
                    return RuleError(ExclusionNameIssue.Invalid);
                }
                DirectoryNode parent = anchor;
                for (int component = 0; component < spellings.Length; component++)
                {
                    lookup.ThrowIfCancellationRequested();
                    string requested = spellings[component];
                    if (!parent.Names.TryGetValue(requested, out WindowsDirectoryRecord found))
                    {
                        if (++lookups > MaximumExclusionLookups)
                        {
                            return new(OwnerPolicyStatus.Limit);
                        }
                        NamedMatch match;
                        if (parent.Names.Count == 0)
                        {
                            match = FindUnique(parent.Handle, requested, requested.ToUpperInvariant(), lookup, out found);
                        }
                        else
                        {
                            // NTFS retains a handle's first name filter. Reopen relative to the pinned parent.
                            using SafeFileHandle fresh = parent.Parent is { } grandparent && parent.Record is { } record
                                ? OpenChild(grandparent.Handle, record.Name)
                                : WindowsRootDirectoryVerifier.OpenForScan(root, out _, lookup);
                            if (parent.Record is { } expected)
                            {
                                if (CheckDirectory(fresh, expected, volume, lookup) is not null)
                                {
                                    return RuleError(ExclusionNameIssue.Unsafe);
                                }
                            }
                            else
                            {
                                WindowsRootDirectoryVerifier.RecheckForScan(root, fresh, volume, lookup);
                            }
                            match = FindUnique(fresh, requested, requested.ToUpperInvariant(), lookup, out found);
                        }

                        if (match != NamedMatch.Unique)
                        {
                            return RuleError(IndexEntryPath.HasShortAliasComponent(requested) ? ExclusionNameIssue.Alias
                                : match == NamedMatch.Missing ? ExclusionNameIssue.Missing : ExclusionNameIssue.Ambiguous);
                        }
                        parent.Names.Add(requested, found);
                    }

                    spellings[component] = found.Name;
                    if (component == spellings.Length - 1)
                    {
                        continue;
                    }
                    if ((found.Attributes & FileAttributes.Directory) == 0 || IsUnsafe(found.Attributes, found.ReparseTag))
                    {
                        return RuleError(ExclusionNameIssue.Unsafe);
                    }
                    if (!parent.Children.TryGetValue(found.Name, out DirectoryNode? child))
                    {
                        SafeFileHandle opened = OpenChild(parent.Handle, found.Name);
                        pins.Add(opened);
                        if (CheckDirectory(opened, found, volume, lookup) is not null)
                        {
                            return RuleError(ExclusionNameIssue.Unsafe);
                        }
                        child = new(opened, parent, found);
                        parent.Children.Add(found.Name, child);
                    }
                    else if (child.Record?.Id != found.Id)
                    {
                        return RuleError(ExclusionNameIssue.Unsafe);
                    }
                    parent = child;
                }
                verified.Add(new(string.Join('\\', spellings), name.Rule.Recursive));
            }

            lookup.ThrowIfCancellationRequested();
            transferred = true;
            return new(OwnerPolicyStatus.Current, verified, pins);
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested && budget.IsCancellationRequested)
        {
            return new(OwnerPolicyStatus.Limit);
        }
        catch (Exception error) when (IsPathVerificationFailure(error))
        {
            token.ThrowIfCancellationRequested();
            return budget.IsCancellationRequested ? new(OwnerPolicyStatus.Limit) : RuleError(ExclusionNameIssue.Unsafe);
        }
        finally
        {
            if (!transferred)
            {
                pins.Dispose();
            }
        }

        ExclusionNameVerification RuleError(ExclusionNameIssue issue) =>
            new(OwnerPolicyStatus.RuleUnverified, RuleIndex: index, RuleIssue: issue);
    }

    private sealed record DirectoryNode(SafeFileHandle Handle, DirectoryNode? Parent = null, WindowsDirectoryRecord? Record = null)
    {
        internal Dictionary<string, WindowsDirectoryRecord> Names { get; } = new(StringComparer.Ordinal);
        internal Dictionary<string, DirectoryNode> Children { get; } = new(StringComparer.Ordinal);
    }

    private sealed class ExclusionPins : List<IDisposable>, IDisposable
    {
        public void Dispose()
        {
            for (int index = Count - 1; index >= 0; index--)
            {
                this[index].Dispose();
            }
            Clear();
        }
    }
}
