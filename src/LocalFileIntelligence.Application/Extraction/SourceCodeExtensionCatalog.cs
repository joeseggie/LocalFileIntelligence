namespace LocalFileIntelligence.Application.Extraction;

internal static class SourceCodeExtensionCatalog
{
    private static readonly HashSet<string> CandidateExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".adb", ".ads", ".asm", ".bash", ".c", ".cbl", ".cc", ".clj", ".cljs", ".cljc",
        ".cob", ".cpp", ".cs", ".cts", ".cjs", ".cr", ".cxx", ".d", ".dart", ".ex",
        ".exs", ".f", ".f03", ".f08", ".f90", ".f95", ".for", ".fs", ".fsi", ".fsx",
        ".go", ".graphql", ".gql", ".h", ".hh", ".hpp", ".hrl", ".hs", ".hxx", ".java",
        ".js", ".jsx", ".kt", ".kts", ".lhs", ".lua", ".m", ".mm", ".mts", ".nim",
        ".php", ".pl", ".pm", ".ps1", ".psd1", ".psm1", ".proto", ".py", ".pyi", ".pyw",
        ".r", ".rb", ".rs", ".s", ".scala", ".sc", ".sh", ".sql", ".sv", ".svh",
        ".swift", ".t", ".ts", ".tsx", ".v", ".zig", ".zsh",
    };

    public static bool IsCandidate(string? extension) =>
        extension is not null && CandidateExtensions.Contains(extension);
}
