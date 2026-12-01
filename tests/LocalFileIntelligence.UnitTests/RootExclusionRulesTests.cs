using LocalFileIntelligence.Core.Configuration;

namespace LocalFileIntelligence.UnitTests;

public sealed class RootExclusionRulesTests
{
    [Fact]
    public void NormalizesSeparatorsAndKeepsRecursiveAncestorPrecedence()
    {
        RootExclusionRules rules = new([new("Cache/Temp", true), new(@"Cache\Temp\file.txt", false), new("notes", false)]);

        Assert.Equal(@"Cache\Temp", rules.Rules[0].RelativePath);
        Assert.Equal(ExclusionMatch.Recursive, rules.MatchKey(IndexEntryPath.NormalizeKey(@"CACHE\TEMP\FILE.TXT")));
        Assert.Equal(ExclusionMatch.None, rules.MatchKey(IndexEntryPath.NormalizeKey(@"cache\temp-old\file.txt")));
        Assert.Equal(ExclusionMatch.Exact, rules.MatchOwnKey(IndexEntryPath.NormalizeKey("NOTES")));
        Assert.Equal(ExclusionMatch.None, rules.MatchKey(IndexEntryPath.NormalizeKey(@"notes\file.txt")));
    }

    [Theory]
    [InlineData("")]
    [InlineData(@"..\escape")]
    [InlineData(@"C:\absolute")]
    [InlineData(@"\\?\C:\device")]
    [InlineData("file:stream")]
    public void RejectsUnsupportedRulePaths(string path) =>
        Assert.Throws<FormatException>(() => new RootExclusionRules([new(path, false)]));

    [Fact]
    public void RejectsDuplicateKeysAcrossRuleKinds() =>
        Assert.Throws<FormatException>(() => new RootExclusionRules([new("Caf\u00E9/Temp", true), new("CAF\u00C9\\TEMP", false)]));

    [Fact]
    public void EnforcesCountAndAggregateLimits()
    {
        IndexPathExclusion[] tooMany = Enumerable.Range(0, RootExclusionRules.MaximumCount + 1)
            .Select(i => new IndexPathExclusion($"entry-{i}", false))
            .ToArray();
        _ = new RootExclusionRules(tooMany[..^1]);
        Assert.Throws<FormatException>(() => new RootExclusionRules(tooMany));

        string prefix = string.Join('\\', Enumerable.Repeat(new string('a', 255), 63).Append(new string('a', 254)));
        IndexPathExclusion[] atLimit = [new(prefix + "\\0", true), new(prefix + "\\1", false)];
        _ = new RootExclusionRules(atLimit);
        Assert.Throws<FormatException>(() => new RootExclusionRules([.. atLimit, new("z", false)]));
    }
}
