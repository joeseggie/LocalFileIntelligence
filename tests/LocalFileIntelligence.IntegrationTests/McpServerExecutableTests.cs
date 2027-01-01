using System.Diagnostics;
using System.IO.Pipes;
using System.Reflection.Metadata;
using System.Reflection.Metadata.Ecma335;
using System.Reflection.PortableExecutable;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using LocalFileIntelligence.McpServer;
using ModelContextProtocol.Server;
using Xunit.Abstractions;
using static LocalFileIntelligence.IntegrationTests.SqliteConnectionFactoryTests;

namespace LocalFileIntelligence.IntegrationTests;

public sealed class McpServerExecutableTests(ITestOutputHelper testOutput)
{
    private const string PinnedProtocol = "2025-11-25";
    private const string DiscoveryProtocol = "2026-07-28";
    private const string ClientSentinel = "synthetic-client-not-for-logs";
    private const string ClientVersionSentinel = "synthetic-client-version-not-for-logs";
    private const string NoteSentinel = "synthetic-note-not-for-logs";
    private static readonly Encoding Utf8 = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false);
    private static readonly JsonSerializerOptions WireJson = new() { DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull };
    private static readonly TimeSpan TestTimeout = TimeSpan.FromSeconds(20);

    [WindowsFact]
    public async Task DiscoversOnlyThePinnedProtocolAndNeverLogsClientData()
    {
        Assert.Equal((0, "", ""), await RunExecutableAsync(async peer =>
        {
            AssertUnsupportedVersion(await peer.RequestAsync("server/discover", Tag(DiscoveryProtocol)));
            AssertUnsupportedVersion(await peer.RequestAsync("ping", Tag(DiscoveryProtocol)));
            AssertError(await peer.RequestAsync("server/discover"), -32602);
            AssertError(await peer.RequestAsync("server/discover", Tag(PinnedProtocol)), -32602);

            JsonElement initialized = await peer.RequestAsync("initialize", Initialize(PinnedProtocol));
            JsonElement result = initialized.GetProperty("result");
            Assert.Equal(PinnedProtocol, result.GetProperty("protocolVersion").GetString());
            JsonElement server = result.GetProperty("serverInfo");
            Assert.Equal("local-file-intelligence", server.GetProperty("name").GetString());
            string? version = server.GetProperty("version").GetString();
            Assert.False(string.IsNullOrWhiteSpace(version));
            Assert.DoesNotContain("+", version, StringComparison.Ordinal);
            JsonProperty capability = Assert.Single(result.GetProperty("capabilities").EnumerateObject());
            Assert.Equal("logging", capability.Name);
            AssertEmptyObject(capability.Value);
            Assert.False(result.TryGetProperty("instructions", out _));
            await peer.NotifyInitializedAsync();

            AssertEmptyObject((await peer.RequestAsync("ping", Tag(DiscoveryProtocol))).GetProperty("result"));
            AssertError(await peer.RequestAsync("server/discover", Tag(DiscoveryProtocol)), -32601);
            AssertError(await peer.RequestAsync("server/discover"), -32601);
            AssertEmptyObject((await peer.RequestAsync("logging/setLevel", new { level = "debug" })).GetProperty("result"));
            AssertError(await peer.RequestAsync("lfi/unknown", new { note = NoteSentinel }), -32601);
        }, challengeLogging: true));
    }

    [WindowsTheory]
    [InlineData(DiscoveryProtocol)]
    [InlineData("2025-06-18")]
    [InlineData("2099-01-01")]
    public async Task InitializeCounterOffersOnlyThePinnedVersion(string offeredVersion)
    {
        Assert.Equal((0, "", ""), await RunExecutableAsync(async peer =>
        {
            JsonElement response = await peer.RequestAsync("initialize", Initialize(offeredVersion, DiscoveryProtocol));
            Assert.Equal(PinnedProtocol, response.GetProperty("result").GetProperty("protocolVersion").GetString());
        }));
    }

    [WindowsFact]
    public async Task RejectsProfileArgumentsWithoutEchoingTheirValue()
    {
        Assert.Equal((2, "", "USAGE_ERROR" + Environment.NewLine),
            await RunExecutableAsync(arguments: ["--profile", "synthetic-id"]));
    }

    [WindowsFact]
    public async Task EmptyStdinExitsCleanlyWithoutOutput()
    {
        Assert.Equal((0, "", ""), await RunExecutableAsync());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task TransportReadFailureReturnsARedactedError(bool unsupportedRead)
    {
        using StringWriter error = new();
        Exception failure = unsupportedRead ? new NotSupportedException(NoteSentinel) : new IOException(NoteSentinel);
        int exitCode = await McpSessionCommand.RunProcessAsync([], () => new StreamServerTransport(new FaultingInput(failure), Stream.Null),
            error, CancellationToken.None).WaitAsync(TestTimeout);

        Assert.Equal(1, exitCode);
        Assert.Equal("MCP_SESSION_FAILED" + Environment.NewLine, error.ToString());
    }

    [WindowsFact]
    public async Task CancellingTheInitializedSessionExitsCleanlyWhileInputIsOpen()
    {
        using CancellationTokenSource deadline = new(TestTimeout);
        using CancellationTokenSource stop = new();
        using StringWriter error = new();
        string pipeName = $"lfi-mcp-test-{Guid.NewGuid():N}";
        const PipeOptions pipeOptions = PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly;
        await using NamedPipeServerStream server = new(pipeName, PipeDirection.InOut, 1, PipeTransmissionMode.Byte, pipeOptions);
        await using NamedPipeClientStream client = new(".", pipeName, PipeDirection.InOut, pipeOptions);
        Task listening = server.WaitForConnectionAsync(deadline.Token);
        await client.ConnectAsync(deadline.Token);
        await listening;

        Task<int> session = McpSessionCommand.RunProcessAsync([], () => new StreamServerTransport(server, server), error, stop.Token);
        try
        {
            await using StreamWriter input = new(client, Utf8, leaveOpen: true);
            using StreamReader output = new(client, Utf8, leaveOpen: true);
            ProtocolPeer peer = new(input, output, deadline.Token);
            JsonElement response = await peer.RequestAsync("initialize", Initialize(PinnedProtocol));
            Assert.Equal(PinnedProtocol, response.GetProperty("result").GetProperty("protocolVersion").GetString());
            await peer.NotifyInitializedAsync();
            Assert.False(session.IsCompleted);

            await stop.CancelAsync();
            Assert.Equal(0, await session.WaitAsync(deadline.Token));
            Assert.Empty(error.ToString());
        }
        finally
        {
            await stop.CancelAsync();
        }
    }

    [Fact]
    public void ExecutableDependsOnlyOnTheReviewedStdioAndQueryStack()
    {
        using JsonDocument deps = JsonDocument.Parse(File.ReadAllBytes(Artifact(".deps.json")));
        string[] expectedLibraries =
        [
            "package:Microsoft.Extensions.AI.Abstractions/11.1.0",
            "package:Microsoft.Extensions.DependencyInjection.Abstractions/11.0.1",
            "package:Microsoft.Extensions.Logging.Abstractions/11.0.1",
            "package:ModelContextProtocol.Core/2.5.0",
            "package:System.Diagnostics.DiagnosticSource/11.0.1",
            "project:LocalFileIntelligence.Application",
            "project:LocalFileIntelligence.Contracts",
            "project:LocalFileIntelligence.Core",
            "project:LocalFileIntelligence.Infrastructure",
            "project:LocalFileIntelligence.McpServer",
        ];
        Assert.Equal(expectedLibraries, deps.RootElement.GetProperty("libraries").EnumerateObject().Select(library =>
        {
            string? type = library.Value.GetProperty("type").GetString();
            return $"{type}:{(type == "project" ? library.Name.Split('/')[0] : library.Name)}";
        }).Order(StringComparer.Ordinal));

        using JsonDocument runtime = JsonDocument.Parse(File.ReadAllBytes(Artifact(".runtimeconfig.json")));
        JsonElement options = runtime.RootElement.GetProperty("runtimeOptions");
        Assert.Equal("Microsoft.NETCore.App", options.GetProperty("framework").GetProperty("name").GetString());
        Assert.False(options.TryGetProperty("frameworks", out _));

        using FileStream assembly = File.OpenRead(Artifact(".dll"));
        using PEReader pe = new(assembly);
        MetadataReader metadata = pe.GetMetadataReader();
        Assert.Equal(0, metadata.GetTableRowCount(TableIndex.ModuleRef));
        Assert.Equal(0, metadata.GetTableRowCount(TableIndex.ImplMap));
        Assert.DoesNotContain(metadata.AssemblyReferences, handle =>
        {
            string name = metadata.GetString(metadata.GetAssemblyReference(handle).Name);
            return name == "System.Net" || name.StartsWith("System.Net.", StringComparison.Ordinal);
        });
        Assert.DoesNotContain(metadata.TypeReferences, handle =>
            metadata.GetString(metadata.GetTypeReference(handle).Name) is
                "HttpClientTransport" or "StdioClientTransport" or "McpClient" or "HttpListener" or "Socket" or "Process");
    }

    private async Task<(int ExitCode, string Stdout, string Stderr)> RunExecutableAsync(
        Func<ProtocolPeer, Task>? exchange = null, bool challengeLogging = false, params string[] arguments)
    {
        string executable = Artifact(".exe");
        Assert.True(File.Exists(executable), $"Build the McpServer apphost before running these tests: {executable}");
        DirectoryInfo fixture = Directory.CreateDirectory(Path.Combine(AppContext.BaseDirectory, $"mcp-fixture-{Guid.NewGuid():N}"));
        try
        {
            ProcessStartInfo start = new(executable)
            {
                UseShellExecute = false,
                WorkingDirectory = fixture.FullName,
                RedirectStandardInput = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                StandardInputEncoding = Utf8,
                StandardOutputEncoding = Utf8,
                StandardErrorEncoding = Utf8,
            };
            foreach (string argument in arguments)
            {
                start.ArgumentList.Add(argument);
            }

            using CancellationTokenSource deadline = new(TestTimeout);
            if (challengeLogging)
            {
                start.Environment["Logging__LogLevel__Default"] = "Trace";
                await File.WriteAllTextAsync(Path.Combine(fixture.FullName, "appsettings.json"),
                    """{"Logging":{"LogLevel":{"Default":"Trace"},"Console":{"LogToStandardErrorThreshold":"Trace"}}}""",
                    Utf8, deadline.Token);
            }

            using Process child = Process.Start(start) ?? throw new InvalidOperationException("McpServer did not launch.");
            Task<string> error = child.StandardError.ReadToEndAsync(deadline.Token);
            try
            {
                if (exchange is not null)
                {
                    await exchange(new ProtocolPeer(child.StandardInput, child.StandardOutput, deadline.Token));
                }

                child.StandardInput.Close();
                Task<string> tail = child.StandardOutput.ReadToEndAsync(deadline.Token);
                await child.WaitForExitAsync(deadline.Token);
                return (child.ExitCode, await tail, await error);
            }
            finally
            {
                if (!child.HasExited)
                {
                    child.Kill();
                }

                await child.WaitForExitAsync().WaitAsync(TestTimeout);
            }
        }
        finally
        {
            try
            {
                fixture.Delete(recursive: true);
            }
            catch (Exception failure) when (failure is IOException or UnauthorizedAccessException)
            {
                testOutput.WriteLine($"MCP_FIXTURE_CLEANUP_FAILED ({failure.GetType().Name})");
            }
        }
    }

    private static string Artifact(string extension) =>
        Path.Combine(AppContext.BaseDirectory, "LocalFileIntelligence.McpServer" + extension);

    private static object Initialize(string version, string? taggedVersion = null) => new
    {
        protocolVersion = version,
        capabilities = new { },
        clientInfo = new { name = ClientSentinel, version = ClientVersionSentinel },
        _meta = taggedVersion is null ? null : VersionMetadata(taggedVersion),
    };

    private static object Tag(string version) => new { _meta = VersionMetadata(version) };

    private static Dictionary<string, string> VersionMetadata(string version) =>
        new() { ["io.modelcontextprotocol/protocolVersion"] = version };

    private static void AssertUnsupportedVersion(JsonElement response)
    {
        JsonElement data = AssertError(response, -32022).GetProperty("data");
        Assert.Equal(DiscoveryProtocol, data.GetProperty("requested").GetString());
        Assert.Equal(PinnedProtocol, Assert.Single(data.GetProperty("supported").EnumerateArray()).GetString());
    }

    private static JsonElement AssertError(JsonElement response, int code)
    {
        JsonElement error = response.GetProperty("error");
        Assert.Equal(code, error.GetProperty("code").GetInt32());
        Assert.False(response.TryGetProperty("result", out _));
        return error;
    }

    private static void AssertEmptyObject(JsonElement value) => Assert.Empty(value.EnumerateObject());

    private sealed class FaultingInput(Exception failure) : MemoryStream
    {
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) =>
            ValueTask.FromException<int>(failure);
    }

    private sealed class ProtocolPeer(StreamWriter input, StreamReader output, CancellationToken cancellationToken)
    {
        private int _nextId;

        internal async Task<JsonElement> RequestAsync(string method, object? parameters = null)
        {
            int id = ++_nextId;
            await SendAsync(new { jsonrpc = "2.0", id, method, @params = parameters ?? new { } });

            string? line = await output.ReadLineAsync(cancellationToken);
            Assert.NotNull(line);
            Assert.DoesNotContain(ClientSentinel, line, StringComparison.Ordinal);
            Assert.DoesNotContain(ClientVersionSentinel, line, StringComparison.Ordinal);
            Assert.DoesNotContain(NoteSentinel, line, StringComparison.Ordinal);
            using JsonDocument response = JsonDocument.Parse(line);
            Assert.Equal("2.0", response.RootElement.GetProperty("jsonrpc").GetString());
            Assert.Equal(id, response.RootElement.GetProperty("id").GetInt32());
            return response.RootElement.Clone();
        }

        internal Task NotifyInitializedAsync() => SendAsync(new { jsonrpc = "2.0", method = "notifications/initialized" });

        private async Task SendAsync(object message)
        {
            await input.WriteLineAsync(JsonSerializer.Serialize(message, WireJson).AsMemory(), cancellationToken);
            await input.FlushAsync(cancellationToken);
        }
    }
}
