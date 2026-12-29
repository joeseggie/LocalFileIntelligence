using LocalFileIntelligence.Application.Extraction;

namespace LocalFileIntelligence.IntegrationTests;

public sealed class SourceCodeExtensionCatalogTests
{
    [Theory]
    [InlineData(".cs")]
    [InlineData(".CPP")]
    [InlineData(".py")]
    [InlineData(".TS")]
    [InlineData(".ps1")]
    [InlineData(".sql")]
    public void RecognizesExplicitSourceExtensionTokensCaseInsensitively(string extension)
    {
        Assert.True(SourceCodeExtensionCatalog.IsCandidate(extension));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("cs")]
    [InlineData("Makefile")]
    [InlineData("Dockerfile")]
    [InlineData(".d.ts")]
    [InlineData(".cs.txt")]
    [InlineData(".json")]
    [InlineData(".config")]
    [InlineData(".gitignore")]
    [InlineData(@"C:\source.cs")]
    public void RejectsUnknownOrNonExtensionTokens(string? extension)
    {
        Assert.False(SourceCodeExtensionCatalog.IsCandidate(extension));
    }
}
