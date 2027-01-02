using System.Diagnostics;
using System.IO.Pipes;
using System.Reflection.Metadata;
using System.Reflection.Metadata.Ecma335;
using System.Reflection.PortableExecutable;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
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

    [Fact]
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

    [Theory]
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

    [Fact]
    public async Task RejectsProfileArgumentsWithoutEchoingTheirValue()
    {
        Assert.Equal((2, "", "USAGE_ERROR" + Environment.NewLine),
            await RunExecutableAsync(arguments: ["--profile", "synthetic-id"]));
    }

    [Fact]
    public async Task EmptyStdinExitsCleanlyWithoutOutput()
    {
        Assert.Equal((0, "", ""), await RunExecutableAsync());
    }

    [Fact]
    public async Task MalformedMessagesAndCancellationKeepTheSessionUsable()
    {
        Assert.Equal((0, "", ""), await RunExecutableAsync(async peer =>
        {
            await peer.SendRawAsync("{\"jsonrpc\":\"2.0\",\"id\":42,\"method\":\"synthetic\",\"params\":");
            JsonElement error = await peer.ReadAsync();
            Assert.Equal(42, error.GetProperty("id").GetInt32());
            AssertError(error, -32700);
            await peer.SendRawAsync("{invalid synthetic-note-not-for-logs");
            Assert.Equal(PinnedProtocol, (await peer.RequestAsync("initialize", Initialize(PinnedProtocol)))
                .GetProperty("result").GetProperty("protocolVersion").GetString());
            await peer.NotifyInitializedAsync();
            await peer.SendRawAsync("""{"jsonrpc":"2.0","method":"notifications/cancelled","params":{"requestId":99,"reason":"synthetic-note-not-for-logs"}}""");
            AssertEmptyObject((await peer.RequestAsync("ping")).GetProperty("result"));
        }, challengeLogging: true));
    }

    [Fact]
    public async Task OversizedInputFailsClosedWithRedactedDiagnostic()
    {
        Assert.Equal((1, "", "MCP_SESSION_FAILED" + Environment.NewLine), await RunExecutableAsync(
            peer => peer.SendRawAsync(new string('x', BoundedInputStream.MaxLineBytes + 1))));
    }

    [Theory]
    [InlineData(new byte[] { 0xFF, 0xFE })]
    [InlineData(new byte[] { 0xFE, 0xFF })]
    [InlineData(new byte[] { 0x00, 0x00, 0xFE, 0xFF })]
    public async Task InputRejectsUtf16AndUtf32MarksSplitAcrossReads(byte[] mark)
    {
        using CancellationTokenSource disconnect = new();
        await using BoundedInputStream input = new(new MemoryStream(mark), disconnect);
        byte[] buffer = new byte[1];

        await Assert.ThrowsAsync<IOException>(async () =>
        {
            while (await input.ReadAsync(buffer) != 0)
            {
                Assert.Equal(0, buffer[0]);
            }
        });

        Assert.True(input.Rejected);
        Assert.True(disconnect.IsCancellationRequested);
    }

    [Fact]
    public async Task CancellingAnActiveRequestKeepsTheChildSessionUsable()
    {
        Assert.Equal((0, "", ""), await RunTestHostAsync(async (peer, child, token) =>
        {
            await StartBlockingRequestAsync(peer, child, token);
            await peer.SendRawAsync("""{"jsonrpc":"2.0","method":"notifications/cancelled","params":{"requestId":900}}""");
            Assert.Equal(McpTestHost.Cancelled, await child.StandardError.ReadLineAsync(token));
            AssertEmptyObject((await peer.RequestAsync("ping")).GetProperty("result"));
            child.StandardInput.Close();
        }));
    }

    [Fact]
    public async Task OversizedInputCancelsAnActiveRequestAndFails()
    {
        string expectedError = McpTestHost.Cancelled + Environment.NewLine + "MCP_SESSION_FAILED" + Environment.NewLine;
        Assert.Equal((1, "", expectedError), await RunTestHostAsync(async (peer, child, token) =>
        {
            await StartBlockingRequestAsync(peer, child, token);
            await peer.SendRawAsync(new string('x', BoundedInputStream.MaxLineBytes + 1));
        }));
    }

    [Fact]
    public async Task InputLimitCountsBytesAcrossReadsAndResetsAtNewlines()
    {
        using CancellationTokenSource disconnect = new();
        byte[] bytes = Utf8.GetBytes(new string('x', BoundedInputStream.MaxLineBytes) + "\n" +
            new string('y', BoundedInputStream.MaxLineBytes) + "\n");
        await using BoundedInputStream input = new(new MemoryStream(bytes), disconnect);
        byte[] buffer = new byte[777];
        int total = 0;
        int count;
        while ((count = await input.ReadAsync(buffer)) != 0)
        {
            total += count;
        }

        Assert.Equal(bytes.Length, total);
        Assert.True(disconnect.IsCancellationRequested);
    }

    [LinuxFact]
    public Task ConsoleCancellationExitsARealProcessWithInputOpenOnLinux() => AssertConsoleCancellationExitsAsync();

    [WindowsFact]
    public Task ConsoleCancellationExitsARealProcessWithInputOpenOnWindows() => AssertConsoleCancellationExitsAsync();

    private async Task AssertConsoleCancellationExitsAsync() =>
        Assert.Equal((0, "", ""), await RunExecutableAsync(async peer =>
        {
            await peer.RequestAsync("initialize", Initialize(PinnedProtocol));
            await peer.NotifyInitializedAsync();
        }, cancelWithSignal: true));

    [Fact]
    public async Task DisconnectCancelsAnInFlightSdkRequest()
    {
        using CancellationTokenSource deadline = new(TestTimeout);
        using CancellationTokenSource disconnect = new();
        TaskCompletionSource started = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource cancelled = new(TaskCreationOptions.RunContinuationsAsynchronously);
        string pipeName = $"lfi-mcp-test-{Guid.NewGuid():N}";
        await using NamedPipeServerStream serverPipe = new(pipeName, PipeDirection.InOut, 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous);
        await using NamedPipeClientStream client = new(".", pipeName, PipeDirection.InOut, PipeOptions.Asynchronous);
        Task listening = serverPipe.WaitForConnectionAsync(deadline.Token);
        await client.ConnectAsync(deadline.Token);
        await listening;
        await using BoundedInputStream input = new(serverPipe, disconnect);
        await using StreamServerTransport transport = new(input, serverPipe);
#pragma warning disable MCPEXP002
        McpServerOptions options = new()
        {
            ProtocolVersion = PinnedProtocol,
            RequestHandlers =
            [
                new McpServerRequestHandler
                {
                    Method = "lfi/test",
                    Handler = async (_, token) =>
                    {
                        started.TrySetResult();
                        try
                        {
                            await Task.Delay(Timeout.InfiniteTimeSpan, token);
                        }
                        catch (OperationCanceledException) when (token.IsCancellationRequested)
                        {
                            cancelled.TrySetResult();
                            throw;
                        }

                        return (JsonNode?)null;
                    },
                },
            ],
        };
#pragma warning restore MCPEXP002
        await using ModelContextProtocol.Server.McpServer sdk = ModelContextProtocol.Server.McpServer.Create(transport, options);
        Task session = sdk.RunAsync(disconnect.Token);
        StreamWriter writer = new(client, Utf8, leaveOpen: true);
        using StreamReader reader = new(client, Utf8, leaveOpen: true);
        ProtocolPeer peer = new(writer, reader, deadline.Token);
        await peer.RequestAsync("initialize", Initialize(PinnedProtocol));
        await peer.NotifyInitializedAsync();
        await peer.SendRawAsync("""{"jsonrpc":"2.0","id":9,"method":"lfi/test","params":{}}""");
        await started.Task.WaitAsync(deadline.Token);
        await writer.DisposeAsync();
        await client.DisposeAsync();
        await cancelled.Task.WaitAsync(deadline.Token);
        await session.WaitAsync(deadline.Token);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task TransportReadFailureReturnsARedactedError(bool unsupportedRead)
    {
        using StringWriter error = new();
        Exception failure = unsupportedRead ? new NotSupportedException(NoteSentinel) : new IOException(NoteSentinel);
        int exitCode = await McpSessionCommand.RunProcessAsync([], new FaultingInput(failure), Stream.Null,
            error, CancellationToken.None).WaitAsync(TestTimeout);

        Assert.Equal(1, exitCode);
        Assert.Equal("MCP_SESSION_FAILED" + Environment.NewLine, error.ToString());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ReadFailureCancelsAnActiveHandlerAndReturnsFailure(bool synchronousFailure)
    {
        using CancellationTokenSource deadline = new(TestTimeout);
        TaskCompletionSource started = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource cancelled = new(TaskCreationOptions.RunContinuationsAsynchronously);
        string pipeName = $"lfi-mcp-failure-{Guid.NewGuid():N}";
        await using NamedPipeServerStream server = new(pipeName, PipeDirection.InOut, 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous);
        await using NamedPipeClientStream client = new(".", pipeName, PipeDirection.InOut, PipeOptions.Asynchronous);
        Task listening = server.WaitForConnectionAsync(deadline.Token);
        await client.ConnectAsync(deadline.Token);
        await listening;
        using StringWriter error = new();
        await using FailingAfterStartInput input = new(server, started.Task, synchronousFailure);
        Task<int> session = McpSessionCommand.RunProcessAsync([], input, server, error, deadline.Token, options =>
        {
#pragma warning disable MCPEXP002
            options.RequestHandlers =
            [
                new McpServerRequestHandler
                {
                    Method = "lfi/test/failure",
                    Handler = async (_, token) =>
                    {
                        using CancellationTokenRegistration registration = token.Register(() => cancelled.TrySetResult());
                        started.TrySetResult();
                        await cancelled.Task;
                        token.ThrowIfCancellationRequested();
                        return (JsonNode?)null;
                    },
                },
            ];
#pragma warning restore MCPEXP002
        });
        await using StreamWriter writer = new(client, Utf8, leaveOpen: true);
        using StreamReader reader = new(client, Utf8, leaveOpen: true);
        ProtocolPeer peer = new(writer, reader, deadline.Token);
        await peer.RequestAsync("initialize", Initialize(PinnedProtocol));
        await peer.NotifyInitializedAsync();
        await peer.SendRawAsync("""{"jsonrpc":"2.0","id":9,"method":"lfi/test/failure","params":{}}""");
        await started.Task.WaitAsync(deadline.Token);
        // Unblock a read already pending when the handler started.
        await peer.SendRawAsync(" ");
        await cancelled.Task.WaitAsync(deadline.Token);
        Assert.Equal(1, await session.WaitAsync(deadline.Token));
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

        Task<int> session = McpSessionCommand.RunProcessAsync([], server, server, error, stop.Token);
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
            "package:ModelContextProtocol.Core/2.5.0",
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
        Func<ProtocolPeer, Task>? exchange = null, bool challengeLogging = false, bool cancelWithSignal = false,
        params string[] arguments)
    {
        string executable = Artifact(OperatingSystem.IsWindows() ? ".exe" : "");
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

            // The helper owns a real console; only its child's process group receives Ctrl+Break.
            if (cancelWithSignal && OperatingSystem.IsWindows())
            {
                start.FileName = TestHostExecutable();
                start.ArgumentList.Add(McpTestHost.ConsoleChildArgument);
                start.ArgumentList.Add(executable);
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
            int signalProcessId = child.Id;
            try
            {
                if (cancelWithSignal && OperatingSystem.IsWindows())
                {
                    string? marker = await child.StandardError.ReadLineAsync(deadline.Token);
                    Assert.NotNull(marker);
                    Assert.StartsWith(McpTestHost.ConsoleChildStarted, marker, StringComparison.Ordinal);
                    signalProcessId = int.Parse(marker[McpTestHost.ConsoleChildStarted.Length..],
                        System.Globalization.CultureInfo.InvariantCulture);
                }

                Task<string> error = child.StandardError.ReadToEndAsync(deadline.Token);
                if (exchange is not null)
                {
                    await exchange(new ProtocolPeer(child.StandardInput, child.StandardOutput, deadline.Token));
                }

                if (cancelWithSignal)
                {
                    string pid = signalProcessId.ToString(System.Globalization.CultureInfo.InvariantCulture);
                    ProcessStartInfo kill = OperatingSystem.IsWindows()
                        ? new(TestHostExecutable()) { ArgumentList = { McpTestHost.SendBreakArgument, pid } }
                        : new("/bin/kill") { ArgumentList = { "-INT", pid } };
                    using Process signal = Process.Start(kill)
                        ?? throw new InvalidOperationException("Could not send cancellation signal.");
                    await signal.WaitForExitAsync(deadline.Token);
                    Assert.Equal(0, signal.ExitCode);
                }
                else
                {
                    child.StandardInput.Close();
                }

                Task<string> tail = child.StandardOutput.ReadToEndAsync(deadline.Token);
                await child.WaitForExitAsync(deadline.Token);
                return (child.ExitCode, await tail, await error);
            }
            finally
            {
                if (!child.HasExited)
                {
                    child.Kill(entireProcessTree: true);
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

    private static async Task<(int ExitCode, string Stdout, string Stderr)> RunTestHostAsync(
        Func<ProtocolPeer, Process, CancellationToken, Task> exchange)
    {
        ProcessStartInfo start = new(TestHostExecutable())
        {
            UseShellExecute = false,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardInputEncoding = Utf8,
            StandardOutputEncoding = Utf8,
            StandardErrorEncoding = Utf8,
            ArgumentList = { McpTestHost.ServeArgument },
        };
        using CancellationTokenSource deadline = new(TestTimeout);
        using Process child = Process.Start(start) ?? throw new InvalidOperationException("The test host did not launch.");
        try
        {
            await exchange(new ProtocolPeer(child.StandardInput, child.StandardOutput, deadline.Token), child, deadline.Token);
            Task<string> tail = child.StandardOutput.ReadToEndAsync(deadline.Token);
            Task<string> error = child.StandardError.ReadToEndAsync(deadline.Token);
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

    private static async Task StartBlockingRequestAsync(ProtocolPeer peer, Process child, CancellationToken cancellationToken)
    {
        await peer.RequestAsync("initialize", Initialize(PinnedProtocol));
        await peer.NotifyInitializedAsync();
        await peer.SendRawAsync(JsonSerializer.Serialize(new { jsonrpc = "2.0", id = 900, method = McpTestHost.BlockingMethod, @params = new { } }));
        Assert.Equal(McpTestHost.Started, await child.StandardError.ReadLineAsync(cancellationToken));
    }

    private static string TestHostExecutable() => Path.Combine(AppContext.BaseDirectory,
        "LocalFileIntelligence.IntegrationTests" + (OperatingSystem.IsWindows() ? ".exe" : ""));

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

    private sealed class LinuxFactAttribute : FactAttribute
    {
        public LinuxFactAttribute()
        {
            if (!OperatingSystem.IsLinux())
            {
                Skip = "Sends SIGINT, which requires Linux.";
            }
        }
    }

    private sealed class FaultingInput(Exception failure) : MemoryStream
    {
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) =>
            ValueTask.FromException<int>(failure);
    }

    private sealed class FailingAfterStartInput(Stream inner, Task started, bool synchronousFailure) : MemoryStream
    {
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (started.IsCompleted && synchronousFailure)
            {
                throw new IOException(NoteSentinel);
            }

            return ReadCoreAsync(buffer, cancellationToken);
        }

        private async ValueTask<int> ReadCoreAsync(Memory<byte> buffer, CancellationToken cancellationToken)
        {
            int count = await inner.ReadAsync(buffer, cancellationToken);
            if (started.IsCompleted)
            {
                if (synchronousFailure)
                {
                    return count;
                }

                throw new IOException(NoteSentinel);
            }

            return count;
        }
    }

    private sealed class ProtocolPeer(StreamWriter input, StreamReader output, CancellationToken cancellationToken)
    {
        private int _nextId;

        internal async Task<JsonElement> RequestAsync(string method, object? parameters = null)
        {
            int id = ++_nextId;
            await SendAsync(new { jsonrpc = "2.0", id, method, @params = parameters ?? new { } });

            JsonElement response = await ReadAsync();
            Assert.Equal(id, response.GetProperty("id").GetInt32());
            return response;
        }

        internal async Task<JsonElement> ReadAsync()
        {
            string? line = await output.ReadLineAsync(cancellationToken);
            Assert.NotNull(line);
            Assert.DoesNotContain(ClientSentinel, line, StringComparison.Ordinal);
            Assert.DoesNotContain(ClientVersionSentinel, line, StringComparison.Ordinal);
            Assert.DoesNotContain(NoteSentinel, line, StringComparison.Ordinal);
            using JsonDocument response = JsonDocument.Parse(line);
            Assert.Equal("2.0", response.RootElement.GetProperty("jsonrpc").GetString());
            return response.RootElement.Clone();
        }

        internal Task NotifyInitializedAsync() => SendAsync(new { jsonrpc = "2.0", method = "notifications/initialized" });

        internal async Task SendRawAsync(string line)
        {
            await input.WriteLineAsync(line.AsMemory(), cancellationToken);
            await input.FlushAsync(cancellationToken);
        }

        private async Task SendAsync(object message)
        {
            await input.WriteLineAsync(JsonSerializer.Serialize(message, WireJson).AsMemory(), cancellationToken);
            await input.FlushAsync(cancellationToken);
        }
    }
}
