using System.Text;
using System.Text.Json;
using LocalFileIntelligence.Contracts.V1;
using static LocalFileIntelligence.UnitTests.IpcWireFixtures;

namespace LocalFileIntelligence.UnitTests;

public sealed class IpcContractTests
{
    private const string DashboardOperation = ControlOperations.GetDashboardStatus;
    private const string OwnerActivityOperation = ControlOperations.GetOwnerActivity;
    private const string OwnerActivityResultJson = """
        {"view":"jobs","filter":"all","unavailable":null,"page":{
          "evaluatedAt":"2026-01-01T00:00:00.000Z","nextBeforeId":8,"scans":null,
          "jobs":[{"id":8,"rootId":2,"kind":"reconcile","state":"retry_due","attempts":2,
                   "createdAt":"2026-01-01T00:00:00.000Z","completedAt":null,
                   "nextRetryAt":"2026-01-01T00:00:00.000Z","reason":"item_in_use"}]}}
        """;
    private const string DashboardResultJson =
        """
        {"phase":"idle","snapshotUnavailable":null,"snapshot":{
          "evaluatedAt":"2026-01-01T00:00:00.000Z","health":"degraded",
          "totals":{"registeredRoots":2,"enabledRoots":1,"countedRoots":1,
                    "inventory":{"files":5,"directories":2},"jobs":{"queued":0,"running":2,"expiredRunning":1}},
          "roots":[{"rootId":1,"enabled":true,"status":"scanning","health":"degraded",
                    "inventory":{"files":5,"directories":2},"inventoryOmission":null,
                    "jobs":{"queued":0,"running":2,"expiredRunning":1},
                    "latestScan":{"generation":4,"status":"running","coverage":"in_progress","runningState":"active",
                                  "filesDiscovered":4,"filesProcessed":3,"filesFailed":1}},
                   {"rootId":2,"enabled":false,"status":"paused","health":"unknown","inventory":null,
                    "inventoryOmission":"disabled","jobs":{"queued":0,"running":0,"expiredRunning":0},"latestScan":null}]
        }}
        """;

    [Fact]
    public void DashboardRoundTripsOnlyTheRedactedProjection()
    {
        Assert.Equal(new IpcProtocolVersion(1, 2), CurrentVersion);
        Assert.IsType<GetDashboardStatusRequest>(RoundTripRequest(DashboardOperation, new GetDashboardStatusRequest()));
        byte[] body = SuccessBody(DashboardOperation, DashboardResultJson, minor: 1);
        var parsed = IpcJson.ReadResponse<GetDashboardStatusResult>(body, IpcEndpoint.Control, DashboardOperation, RequestId);
        Assert.Equal(new IpcProtocolVersion(1, 1), parsed.ProtocolVersion);
        var result = Assert.IsType<GetDashboardStatusResult>(parsed.Result);
        Assert.Equal(DashboardHealth.Degraded, result.Snapshot?.Health);
        using JsonDocument expected = JsonDocument.Parse(DashboardResultJson);
        using JsonDocument encoded = JsonDocument.Parse(IpcJson.WriteResponse(Success(result), IpcEndpoint.Control, DashboardOperation, CorrelationId));
        Assert.True(JsonElement.DeepEquals(expected.RootElement, encoded.RootElement.GetProperty("result")));
    }

    [Theory]
    [InlineData(0, "{}", IpcErrorCodes.UnknownOperation)]
    [InlineData(1, """{"rootId":1}""", IpcErrorCodes.InvalidRequest)]
    public void DashboardRequiresMinorOneAndRejectsSelectionFields(int minor, string payload, string code)
    {
        var decoded = IpcJson.ReadRequest(RequestBody(DashboardOperation, payload, minor: minor),
            IpcEndpoint.Control, new IpcProtocolVersion(1, minor), CorrelationId, IpcVersionPolicy.Default);
        Assert.Equal(code, Assert.IsType<IpcRequestReadResult.Rejected>(decoded.Outcome).Error.Code);
    }

    [Theory]
    [InlineData("""{"phase":"recovering","snapshot":null,"snapshotUnavailable":"not_ready"}""", true)]
    [InlineData("""{"phase":"stopping","snapshot":null,"snapshotUnavailable":"stopping"}""", true)]
    [InlineData("""{"phase":"indexing","snapshot":null,"snapshotUnavailable":"deadline"}""", true)]
    [InlineData("""{"phase":"stopping","snapshot":null,"snapshotUnavailable":"busy"}""", false)]
    [InlineData("""{"phase":"idle","snapshot":null,"snapshotUnavailable":"not_ready"}""", false)]
    [InlineData("""{"phase":"starting","snapshot":null,"snapshotUnavailable":null}""", false)]
    [InlineData("""{"phase":"starting","snapshotUnavailable":"not_ready"}""", false)]
    public void DashboardRequiresAnExplicitPhaseAppropriateBranch(string json, bool valid)
    {
        byte[] body = SuccessBody(DashboardOperation, json, minor: 1);
        if (valid)
        {
            var result = Assert.IsType<GetDashboardStatusResult>(IpcJson.ReadResponse<GetDashboardStatusResult>(
                body, IpcEndpoint.Control, DashboardOperation, RequestId).Result);
            Assert.NotNull(result.SnapshotUnavailable);
            Assert.Null(result.Snapshot);
        }
        else
        {
            AssertReadError<GetDashboardStatusResult>(body, IpcErrorCodes.InvalidRequest, DashboardOperation, IpcEndpoint.Control);
        }
    }

    [Theory]
    [InlineData("\"snapshotUnavailable\":null", "\"snapshotUnavailable\":\"busy\"")]
    [InlineData("\"phase\":\"idle\"", "\"phase\":\"starting\"")]
    [InlineData("\"countedRoots\":1", "\"countedRoots\":2")]
    [InlineData("\"registeredRoots\":2", "\"registeredRoots\":1")]
    [InlineData("\"enabledRoots\":1", "\"enabledRoots\":0")]
    [InlineData("\"inventory\":null", "\"inventory\":{\"files\":1,\"directories\":0}")]
    [InlineData("\"running\":2", "\"running\":0")]
    [InlineData("\"rootId\":2", "\"rootId\":1")]
    [InlineData("\"runningState\":\"active\"", "\"runningState\":null")]
    [InlineData("2026-01-01T00:00:00.000Z", "2026-01-01T01:00:00.000+01:00")]
    public void DashboardRejectsInconsistentSnapshots(string from, string to)
    {
        string json = DashboardResultJson.Replace(from, to, StringComparison.Ordinal);
        AssertReadError<GetDashboardStatusResult>(SuccessBody(DashboardOperation, json, minor: 1),
            IpcErrorCodes.InvalidRequest, DashboardOperation, IpcEndpoint.Control);
    }

    [Fact]
    public void DashboardRejectsOverflowingRootSumsWithoutThrowingAnOverflowException()
    {
        string json = DashboardResultJson.Replace("\"running\":2", "\"running\":9223372036854775807", StringComparison.Ordinal)
            .Replace("\"running\":0", "\"running\":1", StringComparison.Ordinal);
        AssertReadError<GetDashboardStatusResult>(SuccessBody(DashboardOperation, json, minor: 1),
            IpcErrorCodes.InvalidRequest, DashboardOperation, IpcEndpoint.Control);
    }

    [Fact]
    public void OnlyOwnerReadsOptIntoReadOnlyControlSemantics()
    {
        string[] readOnly = typeof(ControlOperations).GetFields()
            .Select(field => Assert.IsType<string>(field.GetRawConstantValue()))
            .Where(name => Assert.IsType<IpcOperation>(IpcOperation.Find(name)).IsReadOnly)
            .Order(StringComparer.Ordinal).ToArray();
        Assert.Equal(new[] { DashboardOperation, ControlOperations.GetLocalSettings, ControlOperations.GetOwnerActivity,
            ControlOperations.GetRootExclusions, ControlOperations.ListManagedRoots }, readOnly);
    }

    [Theory]
    [InlineData("""{"view":"scans","filter":"all"}""", 25, 0)]
    [InlineData("""{"view":"jobs","filter":"recorded_failures","beforeId":9223372036854775807,"limit":50}""", 50, long.MaxValue)]
    [InlineData("""{"view":"jobs","filter":"all","limit":51}""", 0, 0)]
    [InlineData("""{"view":"jobs","filter":"all","limit":0}""", 0, 0)]
    [InlineData("""{"view":"jobs","filter":"all","beforeId":-1}""", 0, 0)]
    [InlineData("""{"view":"jobs","filter":"all","beforeId":"8"}""", 0, 0)]
    [InlineData("""{"view":"jobs","filter":"failures"}""", 0, 0)]
    [InlineData("""{"view":"jobs"}""", 0, 0)]
    [InlineData("""{"view":"jobs","filter":"all","rootId":1}""", 0, 0)]
    public void OwnerActivityRequestRequiresATypedSelectionAndBoundedPage(string json, int limit, long cursor)
    {
        byte[] body = RequestBody(OwnerActivityOperation, json, minor: 2);
        if (limit == 0)
        {
            Reject(body, IpcErrorCodes.InvalidRequest, IpcEndpoint.Control);
        }
        else
        {
            GetOwnerActivityRequest request = Accept<GetOwnerActivityRequest>(body, IpcEndpoint.Control).Payload;
            Assert.Equal((limit, cursor), (request.Limit, request.BeforeId));
        }
    }

    [Fact]
    public void OwnerActivityRoundTripsThePersistedRetryAndContinuation()
    {
        var response = IpcJson.ReadResponse<GetOwnerActivityResult>(SuccessBody(OwnerActivityOperation, OwnerActivityResultJson, minor: 2),
            IpcEndpoint.Control, OwnerActivityOperation, RequestId);
        GetOwnerActivityResult result = Assert.IsType<GetOwnerActivityResult>(response.Result);
        OwnerActivityPage page = Assert.IsType<OwnerActivityPage>(result.Page);
        OwnerJobActivity job = Assert.Single(Assert.IsAssignableFrom<IReadOnlyList<OwnerJobActivity>>(page.Jobs));
        Assert.Equal(OwnerJobState.RetryDue, job.State);
        Assert.Equal(job.NextRetryAt, page.EvaluatedAt);
        Assert.Equal(8, page.NextBeforeId);
        Assert.True(IpcPayloadValidation.MatchesOwnerActivityRequest(new()
        {
            View = OwnerActivityView.Jobs,
            Filter = OwnerActivityFilter.All,
            Limit = 1,
            BeforeId = 9,
        }, result));
        using JsonDocument expected = JsonDocument.Parse(OwnerActivityResultJson);
        using JsonDocument encoded = JsonDocument.Parse(IpcJson.WriteResponse(response, IpcEndpoint.Control, OwnerActivityOperation, CorrelationId));
        Assert.True(JsonElement.DeepEquals(expected.RootElement, encoded.RootElement.GetProperty("result")));
    }

    [Theory]
    [InlineData("\"nextBeforeId\":8", "\"nextBeforeId\":9")]
    [InlineData("\"id\":8", "\"id\":0")]
    [InlineData("\"scans\":null", "\"scans\":[]")]
    [InlineData("\"unavailable\":null", "\"unavailable\":\"busy\"")]
    [InlineData("\"filter\":\"all\"", "\"filter\":\"recorded_failures\"")]
    [InlineData("\"reason\":\"item_in_use\"", "\"reason\":\"synthetic_detail\"")]
    [InlineData("\"attempts\":2", "\"attempts\":0")]
    [InlineData("\"state\":\"retry_due\"", "\"state\":\"retry_waiting\"")]
    [InlineData("2026-01-01T00:00:00.000Z", "2026-01-01T01:00:00.000+01:00")]
    public void OwnerActivityRejectsInconsistentAndUnrecognizedResults(string from, string to)
    {
        string json = OwnerActivityResultJson.Replace(from, to, StringComparison.Ordinal);
        AssertReadError<GetOwnerActivityResult>(SuccessBody(OwnerActivityOperation, json, minor: 2),
            IpcErrorCodes.InvalidRequest, OwnerActivityOperation, IpcEndpoint.Control);
    }

    [Fact]
    public void OwnerActivityRejectsOversizeOrUnorderedPages()
    {
        const string page = """
            {"view":"jobs","filter":"all","unavailable":null,"page":{
              "evaluatedAt":"2026-01-01T00:00:00.000Z","nextBeforeId":null,"scans":null,"jobs":[
            """;
        const string row = """
            {"id":8,"rootId":2,"kind":"extract","state":"failed","attempts":1,
             "createdAt":"2026-01-01T00:00:00.000Z","completedAt":null,"nextRetryAt":null,"reason":"extraction"}
            """;
        string oversize = string.Join(',', Enumerable.Range(1, 51).Reverse().Select(
            id => row.Replace("\"id\":8", FormattableString.Invariant($"\"id\":{id}"), StringComparison.Ordinal)));
        foreach (string rows in new[] { $"{row},{row}", oversize })
        {
            AssertReadError<GetOwnerActivityResult>(SuccessBody(OwnerActivityOperation, page + rows + "]}}", minor: 2),
                IpcErrorCodes.InvalidRequest, OwnerActivityOperation, IpcEndpoint.Control);
        }
    }

    [Theory]
    [InlineData(IpcEndpoint.Query, QueryOperations.OpenSession)]
    [InlineData(IpcEndpoint.Control, ControlOperations.OpenSession)]
    public void SessionHandshakeIsRequiredAndDoesNotPrintCredentials(IpcEndpoint endpoint, string operation)
    {
        string capability = Convert.ToBase64String(Enumerable.Range(0, 32).Select(static n => (byte)n).ToArray())
            .TrimEnd('=').Replace('+', '-').Replace('/', '_');
        OpenSessionRequest payload = new() { ProfileId = "synthetic.profile", Capability = capability };
        IpcRequest<OpenSessionRequest> request = new(CurrentVersion, RequestId, operation, payload);
        byte[] body = IpcJson.WriteRequest(request);
        IpcRequest<OpenSessionRequest> parsed = Accept<OpenSessionRequest>(body, endpoint, hasSession: false);

        Assert.Equal(payload.ProfileId, parsed.Payload.ProfileId);
        Assert.Equal(capability, parsed.Payload.Capability);
        Assert.DoesNotContain(capability, parsed.ToString(), StringComparison.Ordinal);
        Assert.DoesNotContain(capability, parsed.Payload.ToString(), StringComparison.Ordinal);
        byte[] ordinary = endpoint == IpcEndpoint.Query
            ? RequestBody(QueryOperations.GetIndexStatus, "{}")
            : RequestBody(ControlOperations.ListManagedRoots, "{}");
        IpcError denied = Reject(ordinary, IpcErrorCodes.AccessDenied, endpoint, hasSession: false).Error;
        IpcError reopen = Reject(body, IpcErrorCodes.AccessDenied, endpoint).Error;
        Assert.Equal(denied.Message, reopen.Message);
        Assert.False(denied.Retryable);
        Assert.Equal(CorrelationId, denied.CorrelationId);

        if (endpoint == IpcEndpoint.Query)
        {
            OpenSessionResult result = ReadSuccess(Success(new OpenSessionResult
            {
                SessionId = SessionId,
                Locality = DeclaredLocality.Cloud,
            }), operation, endpoint);
            Assert.Equal(SessionId, result.SessionId);
            Assert.Equal(DeclaredLocality.Cloud, result.Locality);
        }
        else
        {
            OpenControlSessionResult result = ReadSuccess(
                Success(new OpenControlSessionResult { SessionId = SessionId }), operation, endpoint);
            Assert.Equal(SessionId, result.SessionId);
        }
    }

    [Theory]
    [InlineData("invalid profile", "A", 43)]
    [InlineData("synthetic", "A", 42)]
    [InlineData("synthetic", "+", 43)]
    [InlineData("synthetic", "B", 43)]
    public void RejectsMalformedHandshake(string profile, string symbol, int length)
    {
        string capability = string.Concat(Enumerable.Repeat(symbol, length));
        byte[] body = RequestBody(QueryOperations.OpenSession, $$"""{"profileId":"{{profile}}","capability":"{{capability}}"}""");
        IpcError error = Reject(body, IpcErrorCodes.InvalidRequest, hasSession: false).Error;
        Assert.DoesNotContain(capability, error.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(64, true)]
    [InlineData(65, false)]
    public void ProfileIdLengthIsBounded(int length, bool valid)
    {
        string profile = new('p', length);
        string capability = new('A', 43);
        byte[] body = RequestBody(QueryOperations.OpenSession, $$"""{"profileId":"{{profile}}","capability":"{{capability}}"}""");
        if (valid)
        {
            Assert.Equal(profile, Accept<OpenSessionRequest>(body, hasSession: false).Payload.ProfileId);
        }
        else
        {
            Reject(body, IpcErrorCodes.InvalidRequest, hasSession: false);
        }
    }

    [Theory]
    [InlineData(IpcEndpoint.Query, ControlOperations.ListManagedRoots)]
    [InlineData(IpcEndpoint.Query, ControlOperations.GetDashboardStatus)]
    [InlineData(IpcEndpoint.Query, ControlOperations.OpenSession)]
    [InlineData(IpcEndpoint.Control, QueryOperations.GetIndexStatus)]
    [InlineData(IpcEndpoint.Control, QueryOperations.OpenSession)]
    [InlineData(IpcEndpoint.Query, "cancel_request")]
    [InlineData(IpcEndpoint.Control, "cancel_request")]
    [InlineData(IpcEndpoint.Query, "Get_Index_Status")]
    [InlineData(IpcEndpoint.Control, "purge_root_index")]
    public void EndpointsDoNotRecognizeEachOthersOrDeferredOperations(IpcEndpoint endpoint, string operation) =>
        Reject(RequestBody(operation, "{}"), IpcErrorCodes.UnknownOperation, endpoint);

    [Fact]
    public void OwnerCommandsAndAcknowledgementsRoundTripWithoutLoggingSensitiveValues()
    {
        ManagedRoot paused = Root(7, @"C:\LfiSyntheticRoot", RootStatus.Paused, enabled: true);
        DateTimeOffset lastScanAt = new(2026, 1, 1, 2, 0, 0, 123, TimeSpan.FromHours(2));
        ManagedRoot pending = Root(7, @"C:\LfiSyntheticRoot", RootStatus.Pending, enabled: true, lastScanAt: lastScanAt);
        const string query = "syntheticQueryMarker";
        const string text = "syntheticTextMarker";

        EnrollRootRequest enrollment = new() { SelectedPath = paused.CanonicalPath };
        Assert.Equal(enrollment.SelectedPath, RoundTripRequest(ControlOperations.EnrollRoot, enrollment).SelectedPath);
        Assert.False(RoundTripRequest(ControlOperations.SetRootEnabled,
            new SetRootEnabledRequest { RootId = 7, Enabled = false }).Enabled);
        Assert.False(RoundTripRequest(ControlOperations.SetRootPaused,
            new SetRootPausedRequest { RootId = 7, Paused = false }).Paused);
        Assert.Equal(7, RoundTripRequest(ControlOperations.RemoveRoot, new RootIdRequest { RootId = 7 }).RootId);
        Assert.Equal(7, RoundTripRequest(ControlOperations.ReindexRoot, new RootIdRequest { RootId = 7 }).RootId);
        Assert.Equal(7, RoundTripRequest(ControlOperations.ListManagedRoots,
            new ListManagedRootsRequest { AfterRootId = 7, Limit = 1 }).AfterRootId);
        ListManagedRootsResult page = ReadSuccess(Success(new ListManagedRootsResult
        {
            Roots = [paused],
            NextAfterRootId = 7,
        }), ControlOperations.ListManagedRoots, IpcEndpoint.Control);
        Assert.Equal(7, page.NextAfterRootId);
        Assert.Equal(RootStatus.Paused, Assert.Single(page.Roots).Status);
        ManagedRoot resumed = ReadSuccess(Success(pending), ControlOperations.SetRootPaused, IpcEndpoint.Control);
        Assert.Equal(RootStatus.Pending, resumed.Status);
        Assert.Equal(lastScanAt, resumed.LastScanAt);
        Assert.Equal(7, ReadSuccess(Success(new RemoveRootResult { RootId = 7 }), ControlOperations.RemoveRoot, IpcEndpoint.Control).RootId);
        IpcRequest<SearchFilesRequest> queryRequest = new(CurrentVersion, RequestId, QueryOperations.SearchFiles, new() { Query = query });
        IpcResponse<ReadFileResult> readResponse = Success(new ReadFileResult
        {
            FileId = 1,
            Revision = 1,
            Text = text,
            Encoding = TextEncoding.Utf8,
            BytesRead = text.Length,
        });
        Assert.DoesNotContain(enrollment.SelectedPath, enrollment.ToString(), StringComparison.Ordinal);
        Assert.DoesNotContain(paused.CanonicalPath, paused.ToString(), StringComparison.Ordinal);
        Assert.DoesNotContain(query, queryRequest.ToString(), StringComparison.Ordinal);
        Assert.DoesNotContain(query, queryRequest.Payload.ToString(), StringComparison.Ordinal);
        Assert.DoesNotContain(text, readResponse.ToString(), StringComparison.Ordinal);
        Assert.DoesNotContain(text, readResponse.Result!.ToString(), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("2026-01-01T00:00:00.1234Z")]
    [InlineData("2026-01-01T00:00:00Z")]
    [InlineData("2026-01-01T00:00:00.123+00:00")]
    [InlineData("2026-01-01T00:00:00.123z")]
    public void ManagedRootTimestampsRequireUtcMilliseconds(string timestamp)
    {
        byte[] body = SuccessBody(ControlOperations.EnrollRoot,
            $$"""
            {"rootId":1,"canonicalPath":"C:\\LfiSyntheticRoot","displayName":"Synthetic","enabled":false,
             "status":"pending","policyRevision":1,"indexRevision":0,"lastScanAt":"{{timestamp}}"}
            """);
        AssertReadError<ManagedRoot>(body, IpcErrorCodes.InvalidRequest, ControlOperations.EnrollRoot, IpcEndpoint.Control);
    }

    [Theory]
    [InlineData(ReindexDisposition.Queued, "queued")]
    [InlineData(ReindexDisposition.Coalesced, "coalesced")]
    public void ReindexAcknowledgementsUseTheDocumentedWireTokens(ReindexDisposition disposition, string token)
    {
        byte[] body = IpcJson.WriteResponse(Success(new ReindexRootResult { RootId = 7, Disposition = disposition }),
            IpcEndpoint.Control, ControlOperations.ReindexRoot, CorrelationId);
        using JsonDocument document = JsonDocument.Parse(body);
        Assert.Equal(token, document.RootElement.GetProperty("result").GetProperty("disposition").GetString());
        Assert.Equal(disposition, IpcJson.ReadResponse<ReindexRootResult>(
            body, IpcEndpoint.Control, ControlOperations.ReindexRoot, RequestId).Result?.Disposition);
    }

    [Fact]
    public void ReindexSuccessCannotConfirmRemoval()
    {
        IpcResponse<ReindexRootResult> response = Success(new ReindexRootResult { RootId = 7, Disposition = ReindexDisposition.Queued });
        Assert.Equal(IpcErrorCodes.InvalidRequest, Assert.Throws<IpcProtocolException>(() =>
            IpcJson.WriteResponse(response, IpcEndpoint.Control, ControlOperations.RemoveRoot, CorrelationId)).Code);

        byte[] body = IpcJson.WriteResponse(response, IpcEndpoint.Control, ControlOperations.ReindexRoot, CorrelationId);
        AssertReadError<ReindexRootResult>(body, IpcErrorCodes.InvalidRequest, ControlOperations.RemoveRoot, IpcEndpoint.Control);
        AssertReadError<RemoveRootResult>(body, IpcErrorCodes.InvalidRequest, ControlOperations.RemoveRoot, IpcEndpoint.Control);
    }

    [Theory]
    [InlineData(1, true)]
    [InlineData(32, true)]
    [InlineData(0, false)]
    [InlineData(33, false)]
    public void ManagedRootPageLimitsAreBounded(int limit, bool valid)
    {
        byte[] body = RequestBody(ControlOperations.ListManagedRoots, $$"""{"limit":{{limit}}}""");
        if (valid)
        {
            Assert.Equal(limit, Accept<ListManagedRootsRequest>(body, IpcEndpoint.Control).Payload.Limit);
        }
        else
        {
            Reject(body, IpcErrorCodes.InvalidRequest, IpcEndpoint.Control);
        }
    }

    [Theory]
    [InlineData(new long[] { 2, 1 }, null)]
    [InlineData(new long[] { 1, 1 }, null)]
    [InlineData(new long[] { 1, 2 }, 1L)]
    [InlineData(new long[] { }, 1L)]
    public void ManagedRootPagesRequireOrderedUniqueIdsAndAValidCursor(long[] rootIds, long? cursor)
    {
        IpcResponse<ListManagedRootsResult> response = Success(new ListManagedRootsResult
        {
            Roots = rootIds.Select(id => Root(id, @"C:\LfiSyntheticRoot")).ToArray(),
            NextAfterRootId = cursor,
        });
        Assert.Equal(IpcErrorCodes.InvalidRequest, Assert.Throws<IpcProtocolException>(() =>
            IpcJson.WriteResponse(response, IpcEndpoint.Control, ControlOperations.ListManagedRoots, CorrelationId)).Code);
    }

    [Fact]
    public void OwnerPathsCannotBeWrittenOrReadAsQueryResults()
    {
        IpcResponse<ManagedRoot> response = Success(Root(1, @"C:\LfiSyntheticRoot"));
        Assert.Equal(IpcErrorCodes.InvalidRequest, Assert.Throws<IpcProtocolException>(() =>
            IpcJson.WriteResponse(response, IpcEndpoint.Query, ControlOperations.EnrollRoot, CorrelationId)).Code);
        byte[] body = IpcJson.WriteResponse(response, IpcEndpoint.Control, ControlOperations.EnrollRoot, CorrelationId);
        AssertReadError<ManagedRoot>(body, IpcErrorCodes.InvalidRequest, ControlOperations.EnrollRoot);
    }

    [Theory]
    [InlineData(IpcEndpoint.Control, IpcErrorCodes.RootPathUnsupported, false)]
    [InlineData(IpcEndpoint.Control, IpcErrorCodes.RootStorageOverlap, false)]
    [InlineData(IpcEndpoint.Control, IpcErrorCodes.RootOverlap, false)]
    [InlineData(IpcEndpoint.Control, IpcErrorCodes.SizeLimitExceeded, false)]
    [InlineData(IpcEndpoint.Control, IpcErrorCodes.RootVerificationFailed, false)]
    [InlineData(IpcEndpoint.Control, IpcErrorCodes.RootNotFound, false)]
    [InlineData(IpcEndpoint.Control, IpcErrorCodes.RootDisabled, false)]
    [InlineData(IpcEndpoint.Control, IpcErrorCodes.RootStateConflict, false)]
    [InlineData(IpcEndpoint.Control, IpcErrorCodes.AccessDenied, false)]
    [InlineData(IpcEndpoint.Control, IpcErrorCodes.IndexBusy, true)]
    [InlineData(IpcEndpoint.Control, IpcErrorCodes.ServiceUnavailable, false)]
    [InlineData(IpcEndpoint.Control, IpcErrorCodes.ControlTimeout, false)]
    [InlineData(IpcEndpoint.Query, IpcErrorCodes.IndexBusy, true)]
    [InlineData(IpcEndpoint.Query, IpcErrorCodes.ServiceUnavailable, true)]
    [InlineData(IpcEndpoint.Query, IpcErrorCodes.AccessDenied, false)]
    [InlineData(IpcEndpoint.Query, IpcErrorCodes.RootDisabled, false)]
    [InlineData(IpcEndpoint.Query, IpcErrorCodes.RootNotFound, false)]
    [InlineData(IpcEndpoint.Query, IpcErrorCodes.FileNotFound, false)]
    public void StableErrorsRoundTripWithoutSystemDetails(IpcEndpoint endpoint, string code, bool retryable)
    {
        IpcError error = IpcError.Create(code, CorrelationId, retryable);
        IpcError outcome = endpoint == IpcEndpoint.Query
            ? RoundTrip<ReadFileResult>(QueryOperations.ReadFile)
            : RoundTrip<ManagedRoot>(ControlOperations.EnrollRoot);
        Assert.Equal(code, outcome.Code);
        Assert.Equal(retryable, outcome.Retryable);
        Assert.Equal(CorrelationId, outcome.CorrelationId);
        Assert.Equal(error.Message, outcome.Message);
        if (code == IpcErrorCodes.ControlTimeout)
        {
            Assert.Contains("outcome is unknown", outcome.Message, StringComparison.Ordinal);
        }

        IpcError RoundTrip<T>(string operation) where T : class
        {
            byte[] body = IpcJson.WriteResponse(IpcResponse<T>.Failure(CurrentVersion, RequestId, error),
                endpoint, operation, CorrelationId);
            IpcResponse<T> parsed = IpcJson.ReadResponse<T>(body, endpoint, operation, RequestId);
            Assert.Null(parsed.Result);
            Assert.Equal(RequestId, parsed.RequestId);
            return Assert.IsType<IpcError>(parsed.Error);
        }
    }

    [Theory]
    [InlineData(IpcErrorCodes.RootPathUnsupported)]
    [InlineData(IpcErrorCodes.RootStorageOverlap)]
    [InlineData(IpcErrorCodes.RootOverlap)]
    [InlineData(IpcErrorCodes.RootVerificationFailed)]
    [InlineData(IpcErrorCodes.RootStateConflict)]
    [InlineData(IpcErrorCodes.ControlTimeout)]
    [InlineData(IpcErrorCodes.SettingsRevisionConflict)]
    [InlineData(IpcErrorCodes.SettingsInvalid)]
    [InlineData(IpcErrorCodes.SettingsVersionUnsupported)]
    [InlineData(IpcErrorCodes.ExclusionPolicyConflict)]
    [InlineData(IpcErrorCodes.ExclusionPolicyInvalid)]
    public void OwnerOnlyErrorsAreNotExposedToQueryClients(string code)
    {
        IpcResponse<ReadFileResult> response = IpcResponse<ReadFileResult>.Failure(
            CurrentVersion, RequestId, IpcError.Create(code, CorrelationId));
        Assert.Equal(IpcErrorCodes.InvalidRequest, Assert.Throws<IpcProtocolException>(() =>
            IpcJson.WriteResponse(response, IpcEndpoint.Query, QueryOperations.ReadFile, CorrelationId)).Code);

        byte[] body = ErrorBody(code, retryable: true);
        IpcError error = Assert.IsType<IpcError>(IpcJson.ReadResponse<ReadFileResult>(
            body, IpcEndpoint.Query, QueryOperations.ReadFile, RequestId).Error);
        Assert.Equal(IpcErrorCodes.ServiceUnavailable, error.Code);
        Assert.Equal("The local indexing service is unavailable.", error.Message);
        Assert.Equal(CorrelationId, error.CorrelationId);
        Assert.False(error.Retryable);
    }

    [Fact]
    public void QueryClientRejectsOwnerOnlyExclusionErrorDetails()
    {
        IpcError error = IpcError.Create(IpcErrorCodes.ExclusionPathUnverified, CorrelationId, retryable: false,
            new ExclusionRuleError { Index = 0, Reason = ExclusionRuleFailure.Missing });
        IpcResponse<ReadFileResult> response = IpcResponse<ReadFileResult>.Failure(CurrentVersion, RequestId, error);
        Assert.Equal(IpcErrorCodes.InvalidRequest, Assert.Throws<IpcProtocolException>(() =>
            IpcJson.WriteResponse(response, IpcEndpoint.Query, QueryOperations.ReadFile, CorrelationId)).Code);

        byte[] body = Encoding.UTF8.GetBytes($$"""
            {"protocolVersion":{"major":1,"minor":2},"requestId":"{{RequestId:D}}",
             "error":{"code":"EXCLUSION_PATH_UNVERIFIED","message":"untrusted detail",
             "retryable":false,"correlationId":"{{CorrelationId:D}}",
             "exclusionRule":{"index":0,"reason":"missing"} } }
            """);
        AssertReadError<ReadFileResult>(body, IpcErrorCodes.InvalidRequest, QueryOperations.ReadFile);
    }

    [Fact]
    public void ControlServiceUnavailableDoesNotInviteReplay()
    {
        IpcError error = IpcError.Create(IpcErrorCodes.ServiceUnavailable, CorrelationId, retryable: true);
        IpcResponse<ManagedRoot> response = IpcResponse<ManagedRoot>.Failure(CurrentVersion, RequestId, error);
        Assert.Equal(IpcErrorCodes.InvalidRequest, Assert.Throws<IpcProtocolException>(() =>
            IpcJson.WriteResponse(response, IpcEndpoint.Control, ControlOperations.EnrollRoot, CorrelationId)).Code);

        byte[] body = ErrorBody(IpcErrorCodes.ServiceUnavailable, retryable: true);
        IpcError control = Assert.IsType<IpcError>(IpcJson.ReadResponse<ManagedRoot>(
            body, IpcEndpoint.Control, ControlOperations.EnrollRoot, RequestId).Error);
        Assert.Equal(error.Code, control.Code);
        Assert.Equal(CorrelationId, control.CorrelationId);
        Assert.False(control.Retryable);
        Assert.True(Assert.IsType<IpcError>(
            IpcJson.ReadResponse<ReadFileResult>(body, IpcEndpoint.Query, QueryOperations.ReadFile, RequestId).Error).Retryable);
    }

    [Theory]
    [InlineData(1, 0)]
    [InlineData(2, 0)]
    public void RequestWriterRequiresTheClientsCurrentVersion(int major, int minor)
    {
        IpcRequest<ListIndexRootsRequest> request = new(new(major, minor), RequestId, QueryOperations.ListIndexRoots, new());
        Assert.Equal(IpcErrorCodes.InvalidRequest, Assert.Throws<IpcProtocolException>(() => IpcJson.WriteRequest(request)).Code);
    }

    [Theory]
    [InlineData(1, 0)]
    [InlineData(1, 1)]
    [InlineData(2, 0)]
    public void ResponseWriterRequiresTheServersCurrentVersion(int major, int minor)
    {
        IpcResponse<ListIndexRootsResult> response = IpcResponse<ListIndexRootsResult>.Success(
            new(major, minor), RequestId, new() { Roots = [] });
        Assert.Equal(IpcErrorCodes.InvalidRequest, Assert.Throws<IpcProtocolException>(() =>
            IpcJson.WriteResponse(response, IpcEndpoint.Query, QueryOperations.ListIndexRoots, CorrelationId)).Code);
    }

    [Fact]
    public void ResponseWriterRejectsAnErrorWithADifferentCorrelationId()
    {
        IpcResponse<ReadFileResult> response = IpcResponse<ReadFileResult>.Failure(
            CurrentVersion, RequestId, IpcError.Create(IpcErrorCodes.FileNotFound, SessionId));
        Assert.Equal(IpcErrorCodes.InvalidRequest, Assert.Throws<IpcProtocolException>(() =>
            IpcJson.WriteResponse(response, IpcEndpoint.Query, QueryOperations.ReadFile, CorrelationId)).Code);
    }

    [Fact]
    public void NewMajorIsRejectedBeforeBindingAndOnlyTheCorrelatedMismatchErrorCrossesMajors()
    {
        IpcRequestReadResult.Rejected rejection = Reject(RequestBody(QueryOperations.ReadFile, "[]", major: 2),
            IpcErrorCodes.ProtocolVersionMismatch);
        Assert.Equal(RequestId, rejection.RequestId);
        byte[] rejectionBody = IpcJson.WriteRejection(rejection, IpcEndpoint.Query, CorrelationId);
        IpcResponse<ReadFileResult> current = IpcJson.ReadResponse<ReadFileResult>(
            rejectionBody, IpcEndpoint.Query, QueryOperations.ReadFile, RequestId);
        Assert.Equal(CurrentVersion, current.ProtocolVersion);
        IpcError error = Assert.IsType<IpcError>(current.Error);
        Assert.Equal(IpcErrorCodes.ProtocolVersionMismatch, error.Code);
        Assert.Equal(CorrelationId, error.CorrelationId);

        byte[] response = ErrorBody(IpcErrorCodes.ProtocolVersionMismatch, major: 2);
        IpcResponse<ReadFileResult> reply = IpcJson.ReadResponse<ReadFileResult>(
            response, IpcEndpoint.Query, QueryOperations.ReadFile, RequestId);
        Assert.Equal(new IpcProtocolVersion(2, 0), reply.ProtocolVersion);
        Assert.Equal(IpcErrorCodes.ProtocolVersionMismatch, Assert.IsType<IpcError>(reply.Error).Code);
        AssertReadError<GetIndexStatusResult>(SuccessBody(QueryOperations.GetIndexStatus, "{}", major: 2),
            IpcErrorCodes.ProtocolVersionMismatch, QueryOperations.GetIndexStatus);
        AssertReadError<ReadFileResult>(ErrorBody(IpcErrorCodes.AccessDenied, major: 2),
            IpcErrorCodes.ProtocolVersionMismatch, QueryOperations.ReadFile);
        Assert.Equal(IpcErrorCodes.InvalidRequest, Assert.Throws<IpcProtocolException>(() =>
            IpcJson.ReadResponse<ReadFileResult>(response, IpcEndpoint.Query, QueryOperations.ReadFile, SessionId)).Code);
    }

    [Theory]
    [InlineData(1, IpcErrorCodes.InvalidRequest)]
    [InlineData(2, IpcErrorCodes.ProtocolVersionMismatch)]
    public void IncompleteErrorDoesNotHideAForeignMajor(int major, string expectedCode)
    {
        byte[] body = Encoding.UTF8.GetBytes(
            $$$"""
            {"protocolVersion":{"major":{{{major}}},"minor":0},"requestId":"{{{RequestId:D}}}",
             "error":{"code":"PROTOCOL_VERSION_MISMATCH","message":"Unsupported version.","correlationId":"{{{CorrelationId:D}}}"}}
            """);
        AssertReadError<ReadFileResult>(body, expectedCode, QueryOperations.ReadFile);
    }

    [Fact]
    public void HigherMinorCanUseTheKnownRequestSubsetAndAddResponseFields()
    {
        IpcRequest<SearchFilesRequest> parsed = Accept<SearchFilesRequest>(
            RequestBody(QueryOperations.SearchFiles, """{"query":"synthetic"}""", minor: 3));
        Assert.Equal(new IpcProtocolVersion(1, 3), parsed.ProtocolVersion);
        Assert.Null(parsed.Payload.RootIds);
        Assert.Equal(25, parsed.Payload.Limit);
        Assert.Equal(0, parsed.Payload.Offset);
        Reject(RequestBody(QueryOperations.SearchFiles, """{"query":"synthetic","newFilter":1}""", minor: 3),
            IpcErrorCodes.InvalidRequest);

        byte[] response = SuccessBody(QueryOperations.ListIndexRoots, """{"roots":[],"additional":4}""",
            minor: 3, addition: ""","extra":true""");
        Assert.Empty(Assert.IsType<ListIndexRootsResult>(
            IpcJson.ReadResponse<ListIndexRootsResult>(response, IpcEndpoint.Query, QueryOperations.ListIndexRoots, RequestId).Result).Roots);
    }

    [Fact]
    public void NewMinorActivityLabelsCanBeReadButNotWrittenByThisVersion()
    {
        const string operation = "search_by_tag";
        GetRecentActivityResult result = Assert.IsType<GetRecentActivityResult>(
            IpcJson.ReadResponse<GetRecentActivityResult>(
                ActivityBody(operation), IpcEndpoint.Query, QueryOperations.GetRecentActivity, RequestId).Result);
        Assert.Equal(operation, Assert.Single(result.Events).Operation);
        Assert.Equal(IpcErrorCodes.InvalidRequest, Assert.Throws<IpcProtocolException>(() =>
            IpcJson.WriteResponse(Success(result), IpcEndpoint.Query, QueryOperations.GetRecentActivity, CorrelationId)).Code);
    }

    [Theory]
    [InlineData("")]
    [InlineData(@"C:\LfiSyntheticRoot")]
    [InlineData(QueryOperations.OpenSession)]
    [InlineData(ControlOperations.ListManagedRoots)]
    public void ActivityDoesNotAcceptMalformedOrNonQueryLabels(string operation) =>
        AssertReadError<GetRecentActivityResult>(ActivityBody(operation), IpcErrorCodes.InvalidRequest, QueryOperations.GetRecentActivity);

    [Fact]
    public void UnknownErrorIsReadAsAGenericNonRetryableFailureButCannotBeSent()
    {
        byte[] body = ErrorBody("FUTURE_FAILURE", retryable: true, minor: CurrentVersion.Minor);
        IpcResponse<ReadFileResult> reply = IpcJson.ReadResponse<ReadFileResult>(body, IpcEndpoint.Query, QueryOperations.ReadFile, RequestId);
        IpcError error = Assert.IsType<IpcError>(reply.Error);
        Assert.Equal("FUTURE_FAILURE", error.Code);
        Assert.Equal("The local indexing service could not complete the request.", error.Message);
        Assert.False(error.Retryable);
        Assert.Equal(CorrelationId, error.CorrelationId);
        Assert.Equal(IpcErrorCodes.InvalidRequest, Assert.Throws<IpcProtocolException>(() =>
            IpcJson.WriteResponse(reply, IpcEndpoint.Query, QueryOperations.ReadFile, CorrelationId)).Code);
    }

    [Theory]
    [InlineData("{}")]
    [InlineData("""{"requestId":"invalid"}""")]
    [InlineData("""{"requestId":"00000000-0000-0000-0000-000000000000"}""")]
    [InlineData("""{"requestId":"10000000-0000-4000-8000-000000000001","requestId":"40000000-0000-4000-8000-000000000004"}""")]
    [InlineData("""{"requestId":"10000000-0000-4000-8000-000000000001","operation":""")]
    public void UncorrelatableRequestsCannotBeWrittenAsRejectionReplies(string json)
    {
        IpcRequestReadResult.Rejected rejection = Reject(Encoding.UTF8.GetBytes(json), IpcErrorCodes.InvalidRequest);
        Assert.Null(rejection.RequestId);
        Assert.Equal(IpcErrorCodes.InvalidRequest, Assert.Throws<IpcProtocolException>(() =>
            IpcJson.WriteRejection(rejection, IpcEndpoint.Query, CorrelationId)).Code);
    }

    [Fact]
    public void RequestWriterRejectsMismatchedTypesAndInvalidPayloads()
    {
        IpcRequest<GetFileMetadataRequest> mismatched = new(CurrentVersion, RequestId, QueryOperations.ReadFile, new() { FileId = 1 });
        Assert.Equal(IpcErrorCodes.UnknownOperation, Assert.Throws<IpcProtocolException>(() => IpcJson.WriteRequest(mismatched)).Code);
        IpcRequest<SearchFilesRequest> invalid = new(CurrentVersion, RequestId, QueryOperations.SearchFiles, new()
        {
            Query = "synthetic",
            Limit = 101,
        });
        Assert.Equal(IpcErrorCodes.InvalidRequest, Assert.Throws<IpcProtocolException>(() => IpcJson.WriteRequest(invalid)).Code);
    }

    [Theory]
    [InlineData(QueryOperations.SearchFiles, "[]", IpcEndpoint.Query)]
    [InlineData(QueryOperations.SearchFiles, """{"Query":"synthetic"}""", IpcEndpoint.Query)]
    [InlineData(QueryOperations.SearchFiles, """{"query":"synthetic","rootIds":null}""", IpcEndpoint.Query)]
    [InlineData(QueryOperations.SearchFiles, """{"query":"synthetic","rootIds":[]}""", IpcEndpoint.Query)]
    [InlineData(QueryOperations.SearchFiles, """{"query":"synthetic","rootIds":[null]}""", IpcEndpoint.Query)]
    [InlineData(QueryOperations.SearchFiles, """{"query":"synthetic","extensions":[null]}""", IpcEndpoint.Query)]
    [InlineData(QueryOperations.SearchFiles, """{"query":"    "}""", IpcEndpoint.Query)]
    [InlineData(QueryOperations.SearchFiles, """{"query":"\uD800"}""", IpcEndpoint.Query)]
    [InlineData(QueryOperations.ReadFile, """{"fileId":1,"path":"C:\\LfiSyntheticRoot"}""", IpcEndpoint.Query)]
    [InlineData(QueryOperations.ListDirectory, """{"rootId":1,"entryType":0}""", IpcEndpoint.Query)]
    [InlineData(QueryOperations.ListDirectory, """{"rootId":1,"entryType":"Directory"}""", IpcEndpoint.Query)]
    [InlineData(QueryOperations.ListDirectory, """{"rootId":1,"entryType":"unknown"}""", IpcEndpoint.Query)]
    [InlineData(ControlOperations.SetRootEnabled, """{"rootId":1}""", IpcEndpoint.Control)]
    [InlineData(ControlOperations.SetRootPaused, """{"rootId":1,"paused":null}""", IpcEndpoint.Control)]
    public void InvalidPayloadsGiveRedactedErrors(string operation, string payload, IpcEndpoint endpoint)
    {
        IpcRequestReadResult.Rejected rejection = Reject(RequestBody(operation, payload), IpcErrorCodes.InvalidRequest, endpoint);
        Assert.Equal(RequestId, rejection.RequestId);
        Assert.Equal("The IPC message is invalid.", rejection.Error.Message);
    }

    [Fact]
    public void RejectsDuplicateFieldsAndInvalidUtf8WithoutReadingThePayload()
    {
        byte[] duplicate = RequestBody(ControlOperations.SetRootEnabled, """{"rootId":1,"enabled":true,"en\u0061bled":false}""");
        Assert.Null(Reject(duplicate, IpcErrorCodes.InvalidRequest, IpcEndpoint.Control).RequestId);
        byte[] invalidUtf8 = RequestBody(QueryOperations.SearchFiles, """{"query":"SYNTHETIC"}""");
        invalidUtf8[invalidUtf8.AsSpan().IndexOf("SYNTHETIC"u8)] = 0xff;
        Assert.Null(Reject(invalidUtf8, IpcErrorCodes.InvalidRequest).RequestId);
        Reject(RequestBody(QueryOperations.SearchFiles, """{"query":"synthetic","\uD800":1}"""), IpcErrorCodes.InvalidRequest);
    }

    [Theory]
    [InlineData("""{"protocolVersion":{"major":1,"minor":0},"requestId":"10000000-0000-4000-8000-000000000001"}""")]
    [InlineData("""{"protocolVersion":{"major":1,"minor":0},"requestId":"10000000-0000-4000-8000-000000000001","operation":"list_index_roots","result":null}""")]
    [InlineData("""{"protocolVersion":{"major":1,"minor":0},"requestId":"10000000-0000-4000-8000-000000000001","result":{"roots":[]},"error":null}""")]
    [InlineData("""{"protocolVersion":{"major":1,"minor":0},"requestId":"10000000-0000-4000-8000-000000000001","error":{"code":"INDEX_BUSY","message":"Busy.","retryable":true}}""")]
    [InlineData("""{"protocolVersion":{"major":1,"minor":0},"requestId":"10000000-0000-4000-8000-000000000001","result":{"roots":[]}}""")]
    [InlineData("""{"protocolVersion":{"major":1,"minor":0},"requestId":"10000000-0000-4000-8000-000000000001","operation":"list_index_roots","result":{"roots":[null]}}""")]
    public void ResponseRequiresExactlyOneCompleteOutcome(string json) =>
        AssertReadError<ListIndexRootsResult>(Encoding.UTF8.GetBytes(json), IpcErrorCodes.InvalidRequest, QueryOperations.ListIndexRoots);

    [Fact]
    public void EvenAdditiveResponseFieldsAreSubjectToTheJsonDepthLimit()
    {
        byte[] BodyWithNestedArrays(int levels) => SuccessBody(QueryOperations.ListIndexRoots, """{"roots":[]}""",
            addition: $""","extra":{new string('[', levels)}0{new string(']', levels)}""");

        Assert.NotNull(IpcJson.ReadResponse<ListIndexRootsResult>(
            BodyWithNestedArrays(15), IpcEndpoint.Query, QueryOperations.ListIndexRoots, RequestId).Result);
        AssertReadError<ListIndexRootsResult>(BodyWithNestedArrays(16), IpcErrorCodes.InvalidRequest, QueryOperations.ListIndexRoots);
    }

    [Fact]
    public void ReadersRejectBodiesThatCannotFitInAFrame()
    {
        byte[] body = new byte[IpcLimits.MaxBodyBytes + 1];
        Assert.Null(Reject(body, IpcErrorCodes.SizeLimitExceeded).RequestId);
        AssertReadError<ListIndexRootsResult>(body, IpcErrorCodes.SizeLimitExceeded, QueryOperations.ListIndexRoots);
    }

    [Fact]
    public void RequestBudgetCountsEncodedPayloadNotEnvelopeOrCharacters()
    {
        byte[] empty = IpcJson.WriteRequest(new IpcRequest<GetDirectoryTreeRequest>(
            CurrentVersion, RequestId, QueryOperations.GetDirectoryTree, new() { RootId = 1 }));
        using JsonDocument document = JsonDocument.Parse(empty);
        int remaining = IpcLimits.MaxRequestPayloadBytes - document.RootElement.GetProperty("payload").GetRawText().Length;
        string path = new string('\u4e00', remaining / 3) + new string('x', remaining % 3);
        IpcRequest<GetDirectoryTreeRequest> RequestWith(string value) =>
            new(CurrentVersion, RequestId, QueryOperations.GetDirectoryTree, new() { RootId = 1, RelativePath = value });

        byte[] atLimit = IpcJson.WriteRequest(RequestWith(path));
        Assert.True(atLimit.Length > IpcLimits.MaxRequestPayloadBytes);
        Assert.Equal(path, Accept<GetDirectoryTreeRequest>(atLimit).Payload.RelativePath);
        Assert.Equal(IpcErrorCodes.SizeLimitExceeded, Assert.Throws<IpcProtocolException>(() =>
            IpcJson.WriteRequest(RequestWith(path + "x"))).Code);

        string json = Encoding.UTF8.GetString(atLimit);
        byte[] overLimit = Encoding.UTF8.GetBytes(json.Insert(json.LastIndexOf('}', json.Length - 2), " "));
        Assert.Equal(RequestId, Reject(overLimit, IpcErrorCodes.SizeLimitExceeded).RequestId);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    public void OversizeEncodedResponseIsReplacedOnlyWhenFallbackIsAllowed(int minor)
    {
        IpcProtocolVersion version = new(1, minor);
        IpcVersionPolicy policy = new(new(1, 2));
        const int rowCount = 32;
        static ListManagedRootsResult Page(int pathCharacters) => new()
        {
            Roots = Enumerable.Range(1, rowCount).Select(id =>
                Root(id, @"C:\" + new string('x', pathCharacters / rowCount + (id <= pathCharacters % rowCount ? 1 : 0))))
                .ToArray(),
            NextAfterRootId = null,
        };
        IpcResponse<ListManagedRootsResult> Response(int characters) =>
            IpcResponse<ListManagedRootsResult>.Success(version, RequestId, Page(characters));
        byte[] Build(IpcResponse<ListManagedRootsResult> response) => version == CurrentVersion
            ? IpcJson.WriteResponse(response, IpcEndpoint.Control, ControlOperations.ListManagedRoots, CorrelationId)
            : IpcJson.WriteResponse(response, IpcEndpoint.Control, ControlOperations.ListManagedRoots, CorrelationId, policy);

        int remaining = IpcLimits.MaxBodyBytes - Build(Response(0)).Length;
        byte[] atLimit = Build(Response(remaining));
        Assert.Equal(IpcLimits.MaxFrameBytes, atLimit.Length + IpcLimits.FramePrefixBytes);
        Assert.Null(IpcJson.ReadResponse<ListManagedRootsResult>(
            atLimit, IpcEndpoint.Control, ControlOperations.ListManagedRoots, RequestId).Error);
        IpcResponse<ListManagedRootsResult> oversized = Response(remaining + 1);
        IpcResponse<ListManagedRootsResult> replacement =
            IpcJson.ReadResponse<ListManagedRootsResult>(Build(oversized), IpcEndpoint.Control, ControlOperations.ListManagedRoots, RequestId);
        Assert.Equal(version, replacement.ProtocolVersion);
        Assert.Null(replacement.Result);
        IpcError error = Assert.IsType<IpcError>(replacement.Error);
        Assert.Equal(IpcErrorCodes.SizeLimitExceeded, error.Code);
        Assert.Equal(CorrelationId, error.CorrelationId);
        Assert.False(error.Retryable);
        IpcProtocolException withoutFallback = Assert.Throws<IpcProtocolException>(() => IpcJson.WriteResponse(
            oversized, IpcEndpoint.Control, ControlOperations.ListManagedRoots, CorrelationId, policy, allowSizeFallback: false));
        Assert.Equal(IpcErrorCodes.SizeLimitExceeded, withoutFallback.Code);
    }

    [Fact]
    public void PinnedRequestRejectsVersionDriftBeforeBindingAnUnknownPayloadField()
    {
        IpcProtocolVersion future = CurrentVersion with { Minor = CurrentVersion.Minor + 1 };
        var decoded = IpcJson.ReadRequest(RequestBody(QueryOperations.SearchFiles, """{"query":"synthetic","future":true}""", minor: future.Minor),
            IpcEndpoint.Query, CurrentVersion, CorrelationId, new(future));
        Assert.Equal(future, decoded.OfferedVersion);
        var rejected = Assert.IsType<IpcRequestReadResult.Rejected>(decoded.Outcome);
        Assert.Equal(RequestId, rejected.RequestId);
        Assert.Equal(IpcErrorCodes.ProtocolVersionMismatch, rejected.Error.Code);
    }

    [Fact]
    public void NegotiatedPinRejectsNewerMinorBeforeBindingAnUnknownPayloadField()
    {
        IpcProtocolVersion current = CurrentVersion;
        var decoded = IpcJson.ReadRequest(RequestBody(QueryOperations.SearchFiles, """{"query":"synthetic","future":true}""",
                minor: current.Minor),
            IpcEndpoint.Query, new(current.Major, current.Minor - 1), CorrelationId, new(current));
        Assert.Equal(current, decoded.OfferedVersion);
        var rejected = Assert.IsType<IpcRequestReadResult.Rejected>(decoded.Outcome);
        Assert.Equal(RequestId, rejected.RequestId);
        Assert.Equal(IpcErrorCodes.ProtocolVersionMismatch, rejected.Error.Code);
    }

    [Theory]
    [InlineData(IpcEndpoint.Query, QueryOperations.OpenSession, false)]
    [InlineData(IpcEndpoint.Control, ControlOperations.OpenSession, false)]
    [InlineData(IpcEndpoint.Query, QueryOperations.OpenSession, true)]
    [InlineData(IpcEndpoint.Control, ControlOperations.OpenSession, true)]
    public void NegotiationDoesNotPermitExtraHandshakeMembers(IpcEndpoint endpoint, string operation, bool envelope)
    {
        string capability = Convert.ToBase64String(new byte[32]).TrimEnd('=');
        string body = Encoding.UTF8.GetString(RequestBody(operation,
            $$"""{"profileId":"synthetic","capability":"{{capability}}"}""", minor: 2));
        body = body.Insert(body.Length - (envelope ? 1 : 2), ""","future":true""");
        var decoded = IpcJson.ReadRequest(Encoding.UTF8.GetBytes(body), endpoint, pinned: null, CorrelationId, new(new(1, 2)));
        Assert.Equal(IpcErrorCodes.InvalidRequest, Assert.IsType<IpcRequestReadResult.Rejected>(decoded.Outcome).Error.Code);
    }

    private static ManagedRoot Root(long id, string path,
        RootStatus status = RootStatus.Pending, bool enabled = false, DateTimeOffset? lastScanAt = null) => new()
        {
            RootId = id,
            CanonicalPath = path,
            DisplayName = "Synthetic",
            Enabled = enabled,
            Status = status,
            PolicyRevision = 1,
            IndexRevision = 0,
            LastScanAt = lastScanAt,
        };

    private static T RoundTripRequest<T>(string operation, T payload) where T : class =>
        Accept<T>(IpcJson.WriteRequest(new IpcRequest<T>(CurrentVersion, RequestId, operation, payload)), IpcEndpoint.Control).Payload;

    private static T ReadSuccess<T>(IpcResponse<T> response, string operation, IpcEndpoint endpoint) where T : class =>
        Assert.IsType<T>(IpcJson.ReadResponse<T>(
            IpcJson.WriteResponse(response, endpoint, operation, CorrelationId), endpoint, operation, RequestId).Result);

    private static void AssertReadError<T>(byte[] body, string code, string operation, IpcEndpoint endpoint = IpcEndpoint.Query)
        where T : class =>
        Assert.Equal(code, Assert.Throws<IpcProtocolException>(() => IpcJson.ReadResponse<T>(body, endpoint, operation, RequestId)).Code);

    private static byte[] ActivityBody(string operation) => SuccessBody(QueryOperations.GetRecentActivity,
        $$"""{"events":[{"occurredAt":"2026-01-01T00:00:00.000Z","operation":{{JsonSerializer.Serialize(operation)}},"outcome":"allowed","errorCode":null,"correlationId":"{{CorrelationId:D}}"}]}""",
        minor: CurrentVersion.Minor + 1);

    private static IpcRequestReadResult.Rejected Reject(byte[] body, string code,
        IpcEndpoint endpoint = IpcEndpoint.Query, bool hasSession = true)
    {
        IpcRequestReadResult.Rejected rejected = Assert.IsType<IpcRequestReadResult.Rejected>(
            IpcJson.ReadRequest(body, endpoint, hasSession, CorrelationId));
        Assert.Equal(code, rejected.Error.Code);
        return rejected;
    }
}

internal static class IpcWireFixtures
{
    internal static readonly Guid RequestId = new("10000000-0000-4000-8000-000000000001");
    internal static readonly Guid CorrelationId = new("20000000-0000-4000-8000-000000000002");
    internal static readonly Guid SessionId = new("30000000-0000-4000-8000-000000000003");
    internal static readonly IpcProtocolVersion CurrentVersion = IpcProtocolVersion.Current;

    internal static IpcResponse<T> Success<T>(T result) where T : class =>
        IpcResponse<T>.Success(CurrentVersion, RequestId, result);

    internal static IpcRequest<T> Accept<T>(byte[] body, IpcEndpoint endpoint = IpcEndpoint.Query, bool hasSession = true)
        where T : class =>
        Assert.IsType<IpcRequest<T>>(Assert.IsType<IpcRequestReadResult.Accepted>(
            IpcJson.ReadRequest(body, endpoint, hasSession, CorrelationId)).Request);

    internal static byte[] RequestBody(string operation, string payload, int major = 1, int minor = 0) =>
        Encoding.UTF8.GetBytes($$"""{"protocolVersion":{"major":{{major}},"minor":{{minor}}},"requestId":"{{RequestId:D}}","operation":"{{operation}}","payload":{{payload}}}""");

    internal static byte[] SuccessBody(string operation, string result, int major = 1, int minor = 0, string addition = "") =>
        Encoding.UTF8.GetBytes($$"""{"protocolVersion":{"major":{{major}},"minor":{{minor}}},"requestId":"{{RequestId:D}}","operation":"{{operation}}","result":{{result}}{{addition}}}""");

    internal static byte[] ErrorBody(string code, int major = 1, bool retryable = false, int minor = 0) =>
        Encoding.UTF8.GetBytes($$$"""{"protocolVersion":{"major":{{{major}}},"minor":{{{minor}}}},"requestId":"{{{RequestId:D}}}","error":{"code":"{{{code}}}","message":"Untrusted peer detail.","retryable":{{{(retryable ? "true" : "false")}}},"correlationId":"{{{CorrelationId:D}}}"}}""");
}
