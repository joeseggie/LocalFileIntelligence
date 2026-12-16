using System.Text.Json;
using Json.Schema;
using LocalFileIntelligence.Contracts.V1;
using static LocalFileIntelligence.UnitTests.IpcWireFixtures;

namespace LocalFileIntelligence.UnitTests;

public sealed class McpContractTests
{
    public static TheoryData<string, string, bool> InvalidArguments => new()
    {
        { "search_files", """{"query":"notes","limit":101}""", false },
        { "search_files", """{"query":"notes","offset":-1}""", false },
        { "search_files", """{"query":"notes","rootIds":[]}""", false },
        { "search_files", """{"query":"notes","rootIds":[1,1]}""", false },
        { "search_files", """{"query":"notes","extensions":["*.txt"]}""", false },
        { "search_files", """{"query":"notes","extensions":[".txt",".txt"]}""", false },
        { "search_files", """{"query":"notes","expectedIndexRevision":-1}""", false },
        { "search_content", """{"query":"notes","offset":10001}""", false },
        { "get_file_metadata", """{"fileId":"C:\\Synthetic\\notes.txt"}""", false },
        { "read_file", """{"fileId":1,"path":"C:\\Synthetic\\notes.txt"}""", false },
        { "read_file", """{"fileId":1,"maxBytes":65537}""", false },
        { "read_file", """{"fileId":1,"expectedRevision":0}""", false },
        { "list_directory", """{"rootId":1,"relativePath":"..\\Outside"}""", true },
        { "list_directory", """{"rootId":1,"relativePath":"C:\\Synthetic"}""", true },
        { "get_directory_tree", """{"rootId":1,"depth":9}""", false },
        { "find_duplicates", """{"minimumSize":-1}""", false },
        { "list_index_roots", """{"includeAllUsers":true}""", false },
        { "get_index_status", """{"rootPath":"C:\\Synthetic"}""", false },
    };

    public static TheoryData<string, string> BoundaryArguments => new()
    {
        { "search_content", JsonSerializer.Serialize(new { query = string.Concat(Enumerable.Repeat("\U0001F642", 1024)) }) },
        { "search_files", JsonSerializer.Serialize(new { query = "notes", rootIds = Enumerable.Range(1, 32).ToArray() }) },
        { "find_duplicates", """{"minimumSize":0}""" },
        { "search_files", """{"query":"notes","expectedIndexRevision":0}""" },
    };

    [Fact]
    public void PublishedExamplesAndIpcRoundTripsConformToTheSchemas()
    {
        using JsonDocument catalogue = ReadFixture("tools.json");
        using JsonDocument examples = ReadFixture("examples.json");
        JsonElement[] tools = catalogue.RootElement.GetProperty("tools").EnumerateArray().ToArray();
        HashSet<string> exercised = new(StringComparer.Ordinal);

        foreach (JsonElement example in examples.RootElement.GetProperty("examples").EnumerateArray())
        {
            string name = example.GetProperty("tool").GetString() ?? throw new InvalidDataException("Missing tool name.");
            JsonElement tool = Assert.Single(tools, tool => tool.GetProperty("name").GetString() == name);
            JsonSchema input = BuildSchema(tool.GetProperty("inputSchema"));
            JsonSchema output = BuildSchema(tool.GetProperty("outputSchema"));

            JsonElement arguments = example.GetProperty("arguments");
            JsonElement structured = example.GetProperty("structuredContent");
            Assert.True(Evaluate(input, arguments), $"{name} input example is invalid.");
            Assert.True(Evaluate(output, structured), $"{name} output example is invalid.");

            IpcRequest request = Assert.IsType<IpcRequestReadResult.Accepted>(ReadRequest(name, arguments.GetRawText())).Request;
            using JsonDocument encodedRequest = JsonDocument.Parse(WriteRequest(request));
            JsonElement payload = encodedRequest.RootElement.GetProperty("payload");
            Assert.True(Evaluate(input, payload), $"{name} IPC payload is invalid.");
            foreach (JsonProperty argument in arguments.EnumerateObject())
            {
                Assert.True(JsonElement.DeepEquals(argument.Value, payload.GetProperty(argument.Name)));
            }

            if (structured.GetProperty("ok").GetBoolean())
            {
                JsonElement expected = structured.GetProperty("data");
                using JsonDocument encodedResponse = JsonDocument.Parse(
                    RoundTripResponse(name, SuccessBody(name, expected.GetRawText(), minor: CurrentVersion.Minor)));
                JsonElement actual = encodedResponse.RootElement.GetProperty("result");
                Assert.True(JsonElement.DeepEquals(expected, actual), $"{name} changed its wire result.");
                Assert.True(Evaluate(output, JsonSerializer.SerializeToElement(new { ok = true, data = actual })),
                    $"{name} IPC result is invalid.");
            }

            exercised.Add(name);
        }

        foreach (JsonElement tool in tools)
        {
            string name = tool.GetProperty("name").GetString() ?? throw new InvalidDataException("Missing tool name.");
            Assert.Contains(name, exercised);
        }
    }

    [Theory]
    [MemberData(nameof(InvalidArguments))]
    public void RejectsOutOfContractArguments(string name, string json, bool schemaOnly)
    {
        using JsonDocument catalogue = ReadFixture("tools.json");
        using JsonDocument arguments = JsonDocument.Parse(json);
        Assert.False(Evaluate(BuildSchema(Tool(catalogue, name).GetProperty("inputSchema")), arguments.RootElement));
        if (!schemaOnly)
        {
            Assert.Equal(IpcErrorCodes.InvalidRequest, Assert.IsType<IpcRequestReadResult.Rejected>(ReadRequest(name, json)).Error.Code);
        }
    }

    [Theory]
    [MemberData(nameof(BoundaryArguments))]
    public void SchemaAndIpcAcceptTheSameArgumentBoundaries(string name, string json)
    {
        using JsonDocument catalogue = ReadFixture("tools.json");
        using JsonDocument arguments = JsonDocument.Parse(json);
        Assert.True(Evaluate(BuildSchema(Tool(catalogue, name).GetProperty("inputSchema")), arguments.RootElement));
        Assert.IsType<IpcRequestReadResult.Accepted>(ReadRequest(name, json));
    }

    [Fact]
    public void AllToolsAcceptExplicitErrorsButRejectMixedSuccessAndError()
    {
        using JsonDocument catalogue = ReadFixture("tools.json");
        using JsonDocument error = JsonDocument.Parse(
            """
            {"ok":false,"error":{"code":"SERVICE_UNAVAILABLE","message":"Service is not ready.","retryable":true,
             "correlationId":"33333333-3333-4333-8333-333333333333"}}
            """);
        using JsonDocument mixed = JsonDocument.Parse(
            """
            {"ok":false,"data":{},"error":{"code":"SERVICE_UNAVAILABLE","message":"Service is not ready.","retryable":true,
             "correlationId":"33333333-3333-4333-8333-333333333333"}}
            """);

        foreach (JsonElement tool in catalogue.RootElement.GetProperty("tools").EnumerateArray())
        {
            JsonSchema schema = BuildSchema(tool.GetProperty("outputSchema"));
            Assert.True(Evaluate(schema, error.RootElement));
            Assert.False(Evaluate(schema, mixed.RootElement));
        }
    }

    [Fact]
    public void DocumentedFallbackErrorFitsEveryToolSchema()
    {
        using JsonDocument catalogue = ReadFixture("tools.json");
        JsonElement projection = JsonSerializer.SerializeToElement(new
        {
            ok = false,
            error = new
            {
                code = "SERVICE_UNAVAILABLE",
                message = "The local indexing service could not complete the request.",
                retryable = false,
                correlationId = CorrelationId,
            },
        });
        foreach (JsonElement tool in catalogue.RootElement.GetProperty("tools").EnumerateArray())
        {
            Assert.True(Evaluate(BuildSchema(tool.GetProperty("outputSchema")), projection));
        }
    }

    [Theory]
    [InlineData(IpcErrorCodes.InvalidRequest)]
    [InlineData(IpcErrorCodes.UnknownOperation)]
    [InlineData(IpcErrorCodes.ProtocolVersionMismatch)]
    public void IpcOnlyErrorsPreserveCorrelationAndAreNeverRetryable(string code)
    {
        IpcError failure = Assert.IsType<IpcError>(IpcJson.ReadResponse<ReadFileResult>(
            ErrorBody(code, retryable: true), IpcEndpoint.Query, QueryOperations.ReadFile, RequestId).Error);
        Assert.Equal(code, failure.Code);
        Assert.Equal(CorrelationId, failure.CorrelationId);
        Assert.False(failure.Retryable);
    }

    [Fact]
    public void RecentActivityContractRejectsRawFileContent()
    {
        using JsonDocument definition = ReadFixture("recent-activity.schema.json");
        using JsonDocument activity = JsonDocument.Parse(
            """
            {"events":[{"occurredAt":"2026-01-01T00:00:00.000Z","operation":"read_file","outcome":"allowed",
            "errorCode":null,"correlationId":"33333333-3333-4333-8333-333333333333","fileContents":"private"}]}
            """);

        Assert.False(Evaluate(BuildSchema(definition.RootElement), activity.RootElement));
    }

    [Fact]
    public void RecentActivitySerializesUtcMillisecondsAndNonEmptyUuids()
    {
        using JsonDocument definition = ReadFixture("recent-activity.schema.json");
        using JsonDocument wire = JsonDocument.Parse(WriteResult(QueryOperations.GetRecentActivity, Activity(ActivityOutcome.Denied)));
        JsonElement result = wire.RootElement.GetProperty("result");
        JsonElement item = result.GetProperty("events")[0];
        Assert.Equal("2026-01-01T00:00:00.123Z", item.GetProperty("occurredAt").GetString());
        Assert.Equal(CorrelationId, item.GetProperty("correlationId").GetGuid());
        Assert.True(Evaluate(BuildSchema(definition.RootElement), result));
        Assert.NotNull(IpcJson.ReadResponse<GetRecentActivityResult>(
            SuccessBody(QueryOperations.GetRecentActivity, result.GetRawText()),
            IpcEndpoint.Query, QueryOperations.GetRecentActivity, RequestId).Result);
    }

    [Fact]
    public void ClosedIpcStringTokenSetsMatchThePublishedSchemas()
    {
        using JsonDocument catalogue = ReadFixture("tools.json");
        using JsonDocument recentActivity = ReadFixture("recent-activity.schema.json");
        JsonElement Data(string tool) =>
            Tool(catalogue, tool).GetProperty("outputSchema").GetProperty("oneOf")[0].GetProperty("properties").GetProperty("data");

        JsonElement status = Data(QueryOperations.GetIndexStatus);
        AssertTokens<IndexState>(status, "properties.state", "result.state",
            value => WriteResult(QueryOperations.GetIndexStatus, Status(value, DeclaredLocality.Unknown)));
        AssertTokens<DeclaredLocality>(status, "properties.agentLocality.properties.reported", "result.agentLocality.reported",
            value => WriteResult(QueryOperations.GetIndexStatus, Status(IndexState.Idle, value)));
        AssertTokens<RootStatus>(Data(QueryOperations.ListIndexRoots), "properties.roots.items.properties.status", "result.roots.0.status",
            value => WriteResult(QueryOperations.ListIndexRoots, new ListIndexRootsResult
            {
                Roots = [new QueryRoot { RootId = 1, DisplayName = "Synthetic", Enabled = true, Status = value, ContentAllowed = false }],
            }));
        AssertTokens<EntryType>(Data(QueryOperations.GetDirectoryTree), "properties.entries.items.properties.entryType", "result.entries.0.entryType",
            value => WriteResult(QueryOperations.GetDirectoryTree, new GetDirectoryTreeResult
            {
                RootId = 1,
                RelativePath = "",
                Truncated = false,
                Entries = [new TreeEntry { FileId = 1, RelativePath = "synthetic.txt", EntryType = value, Depth = 1 }],
            }));
        AssertTokens<EntryTypeFilter>(Tool(catalogue, QueryOperations.ListDirectory).GetProperty("inputSchema"),
            "properties.entryType", "payload.entryType", value => IpcJson.WriteRequest(new IpcRequest<ListDirectoryRequest>(
                CurrentVersion, RequestId, QueryOperations.ListDirectory, new() { RootId = 1, EntryType = value })));
        AssertTokens<ExtractionState>(Data(QueryOperations.GetFileMetadata), "properties.extractionStatus", "result.extractionStatus",
            value => WriteResult(QueryOperations.GetFileMetadata, new GetFileMetadataResult
            {
                FileId = 1,
                RootId = 1,
                Revision = 1,
                RelativePath = "synthetic.txt",
                Name = "synthetic.txt",
                Extension = ".txt",
                EntryType = EntryType.File,
                SizeBytes = 1,
                CreatedAt = DateTimeOffset.UnixEpoch,
                ModifiedAt = DateTimeOffset.UnixEpoch,
                LastIndexedAt = null,
                Sha256 = null,
                ExtractionStatus = value,
            }));
        AssertTokens<TextEncoding>(Data(QueryOperations.ReadFile), "properties.encoding", "result.encoding",
            value => WriteResult(QueryOperations.ReadFile, new ReadFileResult { FileId = 1, Revision = 1, Text = "", Encoding = value, BytesRead = 0 }));
        AssertTokens<ActivityOutcome>(recentActivity.RootElement, "properties.events.items.properties.outcome", "result.events.0.outcome",
            value => WriteResult(QueryOperations.GetRecentActivity, Activity(value)));
    }

    [Theory]
    [InlineData("""{"fileId":1,"revision":1,"text":"","encoding":0,"bytesRead":0,"untrusted":true}""")]
    [InlineData("""{"fileId":1,"revision":1,"text":"","encoding":"UTF-16BE","bytesRead":0,"untrusted":true}""")]
    [InlineData("""{"fileId":1,"revision":1,"text":"","encoding":"utf-16be","bytesRead":0,"untrusted":false}""")]
    [InlineData("""{"fileId":1,"revision":1,"text":"","encoding":"utf-16be","bytesRead":0}""")]
    public void ReadersRequireExactEnumTokensAndTheUntrustedMarker(string result) =>
        Assert.Equal(IpcErrorCodes.InvalidRequest, Assert.Throws<IpcProtocolException>(() =>
            IpcJson.ReadResponse<ReadFileResult>(SuccessBody(QueryOperations.ReadFile, result),
                IpcEndpoint.Query, QueryOperations.ReadFile, RequestId)).Code);

    [Theory]
    [InlineData("""{"state":"idle","filesIndexed":0,"directoriesIndexed":0,"pendingJobs":0,"indexRevision":0,"processing":"cloud","agentLocality":{"reported":"unknown","assurance":"client_declared"}}""")]
    [InlineData("""{"state":"idle","filesIndexed":0,"directoriesIndexed":0,"pendingJobs":0,"indexRevision":0,"processing":"local","agentLocality":{"reported":"unknown","assurance":null}}""")]
    public void ReadersRejectInvalidStatusMarkers(string result) =>
        Assert.Equal(IpcErrorCodes.InvalidRequest, Assert.Throws<IpcProtocolException>(() =>
            IpcJson.ReadResponse<GetIndexStatusResult>(SuccessBody(QueryOperations.GetIndexStatus, result),
                IpcEndpoint.Query, QueryOperations.GetIndexStatus, RequestId)).Code);

    [Fact]
    public void EscapingTheSecondMcpCopyCanExceedTheBudgetForValidIpcText()
    {
        ReadFileResult text = new()
        {
            FileId = 1,
            Revision = 1,
            Text = new string('\\', 65_536),
            Encoding = TextEncoding.Utf8,
            BytesRead = 65_536,
        };
        byte[] body = WriteResult(QueryOperations.ReadFile, text);
        using JsonDocument wire = JsonDocument.Parse(body);
        byte[] structured = JsonSerializer.SerializeToUtf8Bytes(new { ok = true, data = wire.RootElement.GetProperty("result") });
        byte[] textCopy = JsonSerializer.SerializeToUtf8Bytes(System.Text.Encoding.UTF8.GetString(structured));
        Assert.Equal(text.Text, IpcJson.ReadResponse<ReadFileResult>(
            body, IpcEndpoint.Query, QueryOperations.ReadFile, RequestId).Result?.Text);
        Assert.True(structured.Length + textCopy.Length > IpcLimits.MaxMcpResultCopiesBytes);
    }

    private static GetIndexStatusResult Status(IndexState state, DeclaredLocality locality) => new()
    {
        State = state,
        FilesIndexed = 0,
        DirectoriesIndexed = 0,
        PendingJobs = 0,
        IndexRevision = 0,
        AgentLocality = new AgentLocality { Reported = locality },
    };

    private static GetRecentActivityResult Activity(ActivityOutcome outcome) => new()
    {
        Events =
        [
            new ActivityEvent
            {
                OccurredAt = new DateTimeOffset(2026, 1, 1, 2, 0, 0, 123, TimeSpan.FromHours(2)).AddTicks(4),
                Operation = QueryOperations.ReadFile, Outcome = outcome, ErrorCode = null, CorrelationId = CorrelationId,
            },
        ],
    };

    private static void AssertTokens<T>(JsonElement schema, string schemaPath, string wirePath, Func<T, byte[]> write)
        where T : struct, Enum
    {
        string?[] expected = At(schema, schemaPath).GetProperty("enum").EnumerateArray().Select(value => value.GetString()).ToArray();
        string?[] actual = Enum.GetValues<T>().Select(value =>
        {
            using JsonDocument wire = JsonDocument.Parse(write(value));
            return At(wire.RootElement, wirePath).GetString();
        }).ToArray();
        Assert.Equal(expected.Order(StringComparer.Ordinal), actual.Order(StringComparer.Ordinal));
    }

    private static JsonElement At(JsonElement element, string path)
    {
        foreach (string segment in path.Split('.'))
        {
            element = segment == "0" ? element[0] : element.GetProperty(segment);
        }

        return element;
    }

    private static JsonElement Tool(JsonDocument catalogue, string name) =>
        Assert.Single(catalogue.RootElement.GetProperty("tools").EnumerateArray(),
            tool => tool.GetProperty("name").GetString() == name);

    private static IpcRequestReadResult ReadRequest(string name, string json) =>
        IpcJson.ReadRequest(RequestBody(name, json, minor: CurrentVersion.Minor), IpcEndpoint.Query, hasSession: true, CorrelationId);

    private static byte[] WriteRequest(IpcRequest request) => request switch
    {
        IpcRequest<GetIndexStatusRequest> typed => IpcJson.WriteRequest(typed),
        IpcRequest<ListIndexRootsRequest> typed => IpcJson.WriteRequest(typed),
        IpcRequest<SearchFilesRequest> typed => IpcJson.WriteRequest(typed),
        IpcRequest<SearchContentRequest> typed => IpcJson.WriteRequest(typed),
        IpcRequest<ListDirectoryRequest> typed => IpcJson.WriteRequest(typed),
        IpcRequest<GetFileMetadataRequest> typed => IpcJson.WriteRequest(typed),
        IpcRequest<ReadFileRequest> typed => IpcJson.WriteRequest(typed),
        IpcRequest<GetDirectoryTreeRequest> typed => IpcJson.WriteRequest(typed),
        IpcRequest<FindDuplicatesRequest> typed => IpcJson.WriteRequest(typed),
        _ => throw new InvalidOperationException("No MCP tool request fixture for this type."),
    };

    private static byte[] RoundTripResponse(string operation, byte[] body) => operation switch
    {
        QueryOperations.GetIndexStatus => Reencode<GetIndexStatusResult>(operation, body),
        QueryOperations.ListIndexRoots => Reencode<ListIndexRootsResult>(operation, body),
        QueryOperations.SearchFiles => Reencode<SearchFilesResult>(operation, body),
        QueryOperations.SearchContent => Reencode<SearchContentResult>(operation, body),
        QueryOperations.ListDirectory => Reencode<ListDirectoryResult>(operation, body),
        QueryOperations.GetFileMetadata => Reencode<GetFileMetadataResult>(operation, body),
        QueryOperations.ReadFile => Reencode<ReadFileResult>(operation, body),
        QueryOperations.GetDirectoryTree => Reencode<GetDirectoryTreeResult>(operation, body),
        QueryOperations.FindDuplicates => Reencode<FindDuplicatesResult>(operation, body),
        _ => throw new InvalidOperationException("No MCP tool result fixture for this operation."),
    };

    private static byte[] Reencode<T>(string operation, byte[] body) where T : class =>
        IpcJson.WriteResponse(IpcJson.ReadResponse<T>(body, IpcEndpoint.Query, operation, RequestId),
            IpcEndpoint.Query, operation, CorrelationId);

    private static byte[] WriteResult<T>(string operation, T result) where T : class =>
        IpcJson.WriteResponse(Success(result), IpcEndpoint.Query, operation, CorrelationId);

    private static JsonDocument ReadFixture(string name) =>
        JsonDocument.Parse(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Fixtures", name)));

    private static bool Evaluate(JsonSchema schema, JsonElement value) =>
        schema.Evaluate(value, new EvaluationOptions { RequireFormatValidation = true }).IsValid;

    private static JsonSchema BuildSchema(JsonElement schema)
    {
        return JsonSchema.Build(schema.Clone(), new BuildOptions
        {
            Dialect = Dialect.Draft202012,
            SchemaRegistry = new()
        });
    }
}
