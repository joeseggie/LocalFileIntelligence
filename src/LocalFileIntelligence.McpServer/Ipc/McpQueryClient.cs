using System.ComponentModel;
using System.Runtime.Versioning;
using System.Security;
using LocalFileIntelligence.Contracts.V1;
using LocalFileIntelligence.Infrastructure.Ipc;

namespace LocalFileIntelligence.McpServer.Ipc;

[SupportedOSPlatform("windows")]
internal sealed class McpQueryClient(Func<NamedPipeClient> createQueryClient, TimeProvider? clock = null, TimeSpan? budget = null)
{
    private const int Win32ErrorAccessDenied = 5;
    private const int MaxConcurrentQueriesPerProcess = 1;
    private static readonly SemaphoreSlim Admission = new(MaxConcurrentQueriesPerProcess, MaxConcurrentQueriesPerProcess);

    internal async Task<McpQueryOutcome> QueryAsync<TRequest, TResult>(
        string operation, TRequest request, CancellationToken cancellationToken)
        where TRequest : class where TResult : class
    {
        cancellationToken.ThrowIfCancellationRequested();
        using CancellationTokenSource deadline = new(budget ?? TimeSpan.FromSeconds(IpcLimits.QueryDeadlineSeconds),
            clock ?? TimeProvider.System);
        using CancellationTokenSource linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, deadline.Token);
        CancellationToken token = linked.Token;
        bool admitted = false, connected = false;
        try
        {
            if (operation is not (QueryOperations.SearchFiles or QueryOperations.SearchContent or QueryOperations.ListIndexRoots
                or QueryOperations.ListDirectory or QueryOperations.GetDirectoryTree or QueryOperations.GetFileMetadata))
            {
                throw new ArgumentException("The adapter does not support this query operation.", nameof(operation));
            }

            token.ThrowIfCancellationRequested();
            try
            {
                McpQueryWire.Preflight<TRequest, TResult>(operation, request);
            }
            catch (IpcProtocolException failure) when (failure.Code is IpcErrorCodes.InvalidRequest or IpcErrorCodes.SizeLimitExceeded)
            {
                return Finish(failure.Code == IpcErrorCodes.InvalidRequest
                    ? new McpQueryOutcome.InvalidArguments() : McpQueryResults.LocalError(IpcErrorCodes.SizeLimitExceeded));
            }

            token.ThrowIfCancellationRequested();
            admitted = Admission.Wait(0);
            if (!admitted)
            {
                return Finish(McpQueryResults.LocalError(IpcErrorCodes.IndexBusy, retryable: true));
            }

            token.ThrowIfCancellationRequested();
            // The factory transfers ownership of a fresh, unconnected query client on each call.
            NamedPipeClient client;
            try
            {
                client = createQueryClient();
            }
            catch (Exception failure) when (failure is Win32Exception or SecurityException or UnauthorizedAccessException)
            {
                cancellationToken.ThrowIfCancellationRequested();
                string code = failure is Win32Exception { NativeErrorCode: not Win32ErrorAccessDenied }
                    ? IpcErrorCodes.ServiceUnavailable : IpcErrorCodes.AccessDenied;
                return McpQueryResults.LocalError(code, diagnosticCode: "CLIENT_SETUP_FAILED");
            }

            McpQueryOutcome.Completed outcome;
            await using (client.ConfigureAwait(false))
            {
                McpQueryWire.RequireQueryClient(client);
                await client.ConnectAsync(token).ConfigureAwait(false);
                connected = true;
                IpcResponse<OpenSessionResult> session = await client.OpenQuerySessionAsync(token).ConfigureAwait(false);
                token.ThrowIfCancellationRequested();
                if (session.Error is { } denied)
                {
                    outcome = McpQueryResults.WireError(denied);
                }
                else
                {
                    IpcResponse<TResult> reply = await client.SendAsync<TRequest, TResult>(operation, request, token).ConfigureAwait(false);
                    token.ThrowIfCancellationRequested();
                    outcome = reply.Error is { } error ? McpQueryResults.WireError(error)
                        : McpQueryResults.Success(reply.Result ?? throw new InvalidOperationException("The query reply has no result."));
                }
            }

            return Finish(outcome);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested || deadline.IsCancellationRequested)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return Expired();
        }
        catch (IpcClientException failure)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return deadline.IsCancellationRequested && failure.Kind is (IpcClientFailureKind.ConnectUnavailable
                or IpcClientFailureKind.Disconnected or IpcClientFailureKind.HandshakeDeadline or IpcClientFailureKind.RequestDeadline)
                ? Expired() : McpQueryResults.ClientError(failure);
        }
        finally
        {
            if (admitted)
            {
                Admission.Release();
            }
        }

        McpQueryOutcome Finish(McpQueryOutcome outcome)
        {
            token.ThrowIfCancellationRequested();
            return outcome;
        }

        McpQueryOutcome.Completed Expired() => McpQueryResults.LocalError(
            connected ? IpcErrorCodes.IndexBusy : IpcErrorCodes.ServiceUnavailable, retryable: true);
    }
}
