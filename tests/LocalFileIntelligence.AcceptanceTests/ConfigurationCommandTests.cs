using System.Text;
using LocalFileIntelligence.WindowsService;

namespace LocalFileIntelligence.AcceptanceTests;

public sealed class ConfigurationCommandTests
{
    [Fact]
    public async Task ValidConfigurationChecksSyntaxWithoutRequiringSelectedFoldersToExist()
    {
        using ConfigurationFile file = new(
            """{"schemaVersion":1,"selectedFolders":["Z:\\Synthetic\\NotEnrolled"]}""");
        using StringWriter output = new();
        using StringWriter error = new();

        int exitCode = await ConfigurationCommand.RunAsync(["--validate-config", file.Path], output, error);

        Assert.Equal(0, exitCode);
        Assert.Contains("Selected folders: 1. No indexing was performed.", output.ToString());
        Assert.Empty(error.ToString());
    }

    [Theory]
    [InlineData("{", "CONFIG_JSON_ERROR")]
    [InlineData("""{"schemaVersion":2,"selectedFolders":[]}""", "CONFIG_POLICY_ERROR")]
    [InlineData("""{"schemaVersion":1,"selectedFolders":["private-synthetic-value"]}""", "CONFIG_POLICY_ERROR")]
    public async Task InvalidConfigurationReturnsAnExplicitRedactedError(string json, string code)
    {
        using ConfigurationFile file = new(json);
        using StringWriter output = new();
        using StringWriter error = new();

        int exitCode = await ConfigurationCommand.RunAsync(["--validate-config", file.Path], output, error);

        Assert.Equal(2, exitCode);
        Assert.Contains(code, error.ToString());
        Assert.DoesNotContain("private-synthetic-value", error.ToString());
        Assert.DoesNotContain(file.Path, error.ToString());
        Assert.Empty(output.ToString());
    }

    [Fact]
    public async Task MissingConfigurationIsAnIoFailureNotAnEmptySelection()
    {
        string missingPath = System.IO.Path.Combine(System.IO.Path.GetTempPath(), $"lfi-missing-{Guid.NewGuid():N}.json");
        using StringWriter output = new();
        using StringWriter error = new();

        int exitCode = await ConfigurationCommand.RunAsync(["--validate-config", missingPath], output, error);

        Assert.Equal(3, exitCode);
        Assert.Contains("CONFIG_IO_ERROR", error.ToString());
        Assert.DoesNotContain(missingPath, error.ToString());
        Assert.Empty(output.ToString());
    }

    [Fact]
    public async Task OversizedConfigurationIsRejectedBeforeParsing()
    {
        using ConfigurationFile file = new(new string(' ', 65537));
        using StringWriter output = new();
        using StringWriter error = new();

        int exitCode = await ConfigurationCommand.RunAsync(["--validate-config", file.Path], output, error);

        Assert.Equal(2, exitCode);
        Assert.Contains("CONFIG_TOO_LARGE", error.ToString());
    }

    [Fact]
    public async Task AcceptsAnExplicitUtf8Bom()
    {
        using ConfigurationFile file = new("""{"schemaVersion":1,"selectedFolders":[]}""", emitBom: true);
        using StringWriter output = new();
        using StringWriter error = new();

        int exitCode = await ConfigurationCommand.RunAsync(["--validate-config", file.Path], output, error);

        Assert.Equal(0, exitCode);
        Assert.Empty(error.ToString());
    }

    [Fact]
    public async Task RejectsInvalidUtf8InsideAPathWithoutCrashing()
    {
        using ConfigurationFile file = new("{}");
        byte[] json = Encoding.UTF8.GetBytes(
            """{"schemaVersion":1,"selectedFolders":["C:\\Synthetic\\badX"]}""");
        json[Array.IndexOf(json, (byte)'X')] = 0xFF;
        File.WriteAllBytes(file.Path, json);
        using StringWriter output = new();
        using StringWriter error = new();

        int exitCode = await ConfigurationCommand.RunAsync(["--validate-config", file.Path], output, error);

        Assert.Equal(2, exitCode);
        Assert.Empty(output.ToString());
    }

    [Theory]
    [InlineData("""{"schemaVersion":1,"selectedFolders":["C:\\Synthetic\\\uD800"]}""")]
    [InlineData("""{"schemaVersion":1,"selectedFolders":[],"\uD800":true}""")]
    public async Task RejectsInvalidUnicodeEscapesWithoutCrashing(string json)
    {
        using ConfigurationFile file = new(json);
        using StringWriter output = new();
        using StringWriter error = new();

        int exitCode = await ConfigurationCommand.RunAsync(["--validate-config", file.Path], output, error);

        Assert.Equal(2, exitCode);
        Assert.NotEmpty(error.ToString());
        Assert.Empty(output.ToString());
    }

    [Theory]
    [InlineData("--scan")]
    [InlineData("--install-service")]
    [InlineData("--validate-config")]
    [InlineData("--foreground")]
    public async Task UnsupportedOrIncompleteCommandsCannotStartIndexing(string argument)
    {
        using StringWriter output = new();
        using StringWriter error = new();

        int exitCode = await ConfigurationCommand.RunAsync([argument], output, error);

        Assert.Equal(2, exitCode);
        Assert.Contains("USAGE_ERROR", error.ToString());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task HelpAndNoArgumentsDescribeWorkerModesWithoutStartingThem(bool explicitHelp)
    {
        using StringWriter output = new();
        using StringWriter error = new();

        Assert.Equal(0, await ConfigurationCommand.RunAsync(explicitHelp ? ["--help"] : [], output, error));
        Assert.Contains("--foreground --data-directory", output.ToString());
        Assert.Contains("[--ipc-instance <guid>]", output.ToString());
        Assert.Contains("--owner-sid <SID>", output.ToString());
        Assert.Contains("--validate-installation <attempt-guid>", output.ToString());
        Assert.Contains("No mode installs a service", output.ToString());
        Assert.Empty(error.ToString());
    }

    [Theory]
    [InlineData("missing")]
    [InlineData("empty")]
    [InlineData("uppercase")]
    [InlineData("braced")]
    [InlineData("repeated")]
    [InlineData("wrong-order")]
    [InlineData("extra")]
    public async Task InvalidForegroundInstanceArgumentsDoNotOpenStorage(string scenario)
    {
        string data = Path.Combine(Path.GetTempPath(), $"lfi-not-created-{Guid.NewGuid():N}");
        const string id = "abcdef00-0001-0002-0003-000000000004";
        string[] prefix = ["--foreground", "--data-directory", data, "--ipc-instance"];
        string[] arguments = scenario switch
        {
            "missing" => prefix,
            "empty" => [.. prefix, Guid.Empty.ToString("D")],
            "uppercase" => [.. prefix, id.ToUpperInvariant()],
            "braced" => [.. prefix, "{" + id + "}"],
            "repeated" => [.. prefix, id, "--ipc-instance", id],
            "wrong-order" => ["--foreground", "--ipc-instance", id, "--data-directory", data],
            "extra" => [.. prefix, id, "extra"],
            _ => throw new ArgumentOutOfRangeException(nameof(scenario)),
        };
        using StringWriter output = new();
        using StringWriter error = new();

        Assert.Equal(2, await ConfigurationCommand.RunAsync(arguments, output, error));
        Assert.Contains("USAGE_ERROR", error.ToString());
        Assert.DoesNotContain(data, error.ToString());
        Assert.Empty(output.ToString());
        Assert.False(Directory.Exists(data));
    }

    [Theory]
    [InlineData("--foreground", "--validate-config", "USAGE_ERROR")]
    [InlineData("--service", "--data-directory", "HOST_MODE_INVALID")]
    public async Task RejectedWorkerModeDoesNotCreateStorage(string mode, string option, string code)
    {
        string directory = Path.Combine(Path.GetTempPath(), $"lfi-not-created-{Guid.NewGuid():N}");
        using StringWriter output = new();
        using StringWriter error = new();

        Assert.Equal(2, await ConfigurationCommand.RunAsync([mode, option, directory], output, error));
        Assert.Contains(mode == "--service" && !OperatingSystem.IsWindows() ? "HOST_PLATFORM_UNSUPPORTED" : code,
            error.ToString());
        Assert.DoesNotContain(directory, error.ToString());
        Assert.Empty(output.ToString());
        Assert.False(Directory.Exists(directory));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ServiceArgumentsRequireScmBeforeParsing(bool complete)
    {
        using StringWriter output = new();
        using StringWriter error = new();
        string[] args = complete
            ? ["--service", "--data-directory", @"C:\Synthetic", "--owner-sid", "S-1-5-21-1-2-3-1001",
                "--validate-installation", Guid.NewGuid().ToString("D")]
            : ["--service"];

        Assert.Equal(2, await ConfigurationCommand.RunAsync(args, output, error));
        Assert.Contains(OperatingSystem.IsWindows() ? "HOST_MODE_INVALID" : "HOST_PLATFORM_UNSUPPORTED", error.ToString());
        Assert.Empty(output.ToString());
    }

    private sealed class ConfigurationFile : IDisposable
    {
        private readonly string directory = System.IO.Path.Combine(
            System.IO.Path.GetTempPath(), $"lfi-config-test-{Guid.NewGuid():N}");

        public ConfigurationFile(string json, bool emitBom = false)
        {
            Directory.CreateDirectory(directory);
            Path = System.IO.Path.Combine(directory, "config.json");
            File.WriteAllText(Path, json, new UTF8Encoding(emitBom));
        }

        public string Path { get; }

        public void Dispose()
        {
            File.Delete(Path);
            Directory.Delete(directory);
        }
    }
}
