using LocalFileIntelligence.Core.Configuration;

namespace LocalFileIntelligence.UnitTests;

public sealed class IndexEntryPathTests
{
    [Theory]
    [InlineData("Cafe\u0301/notes.Txt", "CAFE\u0301\\NOTES.TXT")]
    [InlineData(@"dir\.cache\one.two", @"DIR\.CACHE\ONE.TWO")]
    public void SpanValidationPreservesNormalizedKeyRules(string path, string expected)
    {
        Assert.True(IndexEntryPath.TryNormalize(path.AsSpan(), out string? relative));
        Assert.Equal(IndexEntryPath.Normalize(path), relative);
        Assert.True(IndexEntryPath.TryNormalizeKey(path.AsSpan(), out string? key));
        Assert.Equal(expected, key);
        Assert.Equal(key, IndexEntryPath.NormalizeKey(path));
    }

    [Theory]
    [InlineData(@"C:entry")]
    [InlineData(@"x\..")]
    [InlineData(@"x\\file")]
    [InlineData("x/")]
    [InlineData("file:stream")]
    [InlineData("x/con .txt")]
    [InlineData("LPT\u00B2.txt")]
    [InlineData("path. ")]
    public void BothCallersRejectUnsupportedPaths(string path)
    {
        Assert.False(IndexEntryPath.TryNormalizeKey(path, out string? key));
        Assert.Null(key);
        Assert.Throws<FormatException>(() => IndexEntryPath.Normalize(path));
    }
}
