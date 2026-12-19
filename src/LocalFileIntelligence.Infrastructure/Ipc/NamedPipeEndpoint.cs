using System.ComponentModel;
using System.IO.Pipes;
using System.Runtime.Versioning;
using LocalFileIntelligence.Contracts.V1;

namespace LocalFileIntelligence.Infrastructure.Ipc;

internal enum PipeEvent { Unavailable, Available, RequestFailed }

internal enum PipeReason
{
    FirstInstanceDenied, BindFailed, InstanceLost, FastRetriesExhausted, Recovered,
    InvalidLength, TruncatedFrame, ConnectionFailed, InvalidRequest, PayloadTooLarge, UnknownOperation,
    VersionMismatch, AccessDenied, AuthenticationUnavailable, AuthenticationFailed, PeerRejected, AuthorizationStoreFailed,
    GrantRevoked, CodecFailed, HandlerFailed, InvalidReply,
    HandshakeTimeout, IdleTimeout, RequestDeadline, OwnerActivityUnreadable, RootSettlementBusy, SettingsStorageFailed,
}

internal readonly record struct PipeObservation(PipeEvent Event, PipeReason Reason, IpcEndpoint? Endpoint,
    Guid CorrelationId, int? NativeError = null, bool Transition = false);

internal readonly record struct PipeNames(string Query, string Control)
{
    internal static PipeNames For(string verifiedSid, Guid? instance)
    {
        string prefix = instance is { } suffix
            ? $"LocalFileIntelligence.v1.{verifiedSid}.{suffix:N}"
            : $"LocalFileIntelligence.v1.{verifiedSid}";
        return new($"{prefix}.query", $"{prefix}.control");
    }
}

internal sealed record PipeTransportHooks(
    Action<IpcEndpoint, PipeCreateArguments>? Creating = null,
    Action<PipeNames>? Bound = null,
    Func<IpcEndpoint, CancellationToken, ValueTask>? BeforeAccept = null);

internal delegate Task PipeSessionHandler(
    NamedPipeServerStream stream, IpcEndpoint endpoint, Action disconnect,
    CancellationToken stoppingToken, CancellationToken retiringToken);

[SupportedOSPlatform("windows")]
internal sealed class NamedPipeEndpoint(
    string ownerSid, PipeNames names, PipeServerTiming timing, TimeProvider clock,
    Action<PipeObservation> observe, PipeTransportHooks? hooks = null)
{
    private const int QueryInstances = 4, ControlInstances = 2;
    private const string LocalPrefix = @"\\.\pipe\";

    internal async Task RunAsync(PipeSessionHandler handle, CancellationToken stoppingToken)
    {
        byte[] descriptor = WindowsPipeHandles.SecurityDescriptor(ownerSid);
        int failures = 0;
        while (true)
        {
            stoppingToken.ThrowIfCancellationRequested();
            long? acceptingSince = null;
            PipeObservation failure = await BindAndRunAsync(descriptor, handle, () =>
            {
                acceptingSince = clock.GetTimestamp();
                if (failures != 0)
                {
                    observe(new(PipeEvent.Available, PipeReason.Recovered, null, Guid.NewGuid(), Transition: true));
                }
            }, stoppingToken).ConfigureAwait(false);

            stoppingToken.ThrowIfCancellationRequested();
            // A short-lived rebind must not restart the fast retry schedule.
            if (acceptingSince is { } since && clock.GetElapsedTime(since) >= timing.ThirdRetry)
            {
                failures = 0;
            }

            observe(failure with { Transition = failures == 0 || acceptingSince.HasValue });
            failures = Math.Min(5, failures + 1);
            if (failures == 4)
            {
                observe(new(PipeEvent.Unavailable, PipeReason.FastRetriesExhausted, null, Guid.NewGuid(), Transition: true));
            }

            TimeSpan delay = failures switch
            {
                1 => timing.FirstRetry,
                2 => timing.SecondRetry,
                3 => timing.ThirdRetry,
                _ => timing.SlowProbe,
            };
            await Task.Delay(delay, clock, stoppingToken).ConfigureAwait(false);
        }
    }

    private async Task<PipeObservation> BindAndRunAsync(
        byte[] descriptor, PipeSessionHandler handle, Action onAccepting, CancellationToken stoppingToken)
    {
        List<(IpcEndpoint Endpoint, NamedPipeServerStream Pipe)> instances = new(QueryInstances + ControlInstances);
        IpcEndpoint binding = IpcEndpoint.Query;
        bool first = true;
        try
        {
            try
            {
                Bind(IpcEndpoint.Query, names.Query, QueryInstances);
                Bind(IpcEndpoint.Control, names.Control, ControlInstances);
            }
            catch (Exception error) when (IsPipeFailure(error))
            {
                stoppingToken.ThrowIfCancellationRequested();
                int? code = WindowsPipeHandles.ErrorCode(error);
                PipeReason reason = first && code == WindowsPipeHandles.AccessDenied
                    ? PipeReason.FirstInstanceDenied : PipeReason.BindFailed;
                return new(PipeEvent.Unavailable, reason, binding, Guid.NewGuid(), code);
            }

            stoppingToken.ThrowIfCancellationRequested();
            hooks?.Bound?.Invoke(names);
            using CancellationTokenSource retirement = new();
            using CancellationTokenSource pool = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken, retirement.Token);
            Task<PipeObservation?>[] loops = instances.ConvertAll(slot => RunInstanceAsync(
                slot.Pipe, slot.Endpoint, handle, pool.Token, stoppingToken, retirement.Token)).ToArray();
            PipeObservation?[] outcomes;
            try
            {
                Task firstExit = Task.WhenAny(loops);
                if (!firstExit.IsCompleted && !stoppingToken.IsCancellationRequested)
                {
                    onAccepting();
                }

                await firstExit.ConfigureAwait(false);
            }
            finally
            {
                try
                {
                    if (!stoppingToken.IsCancellationRequested)
                    {
                        await retirement.CancelAsync().ConfigureAwait(false);
                    }
                }
                finally
                {
                    outcomes = await Task.WhenAll(loops).ConfigureAwait(false);
                }
            }

            stoppingToken.ThrowIfCancellationRequested();
            return outcomes.FirstOrDefault(static outcome => outcome.HasValue)
                ?? throw new InvalidOperationException("An IPC instance stopped without an outcome.");
        }
        finally
        {
            foreach ((_, NamedPipeServerStream pipe) in instances)
            {
                pipe.Dispose();
            }
        }

        void Bind(IpcEndpoint endpoint, string name, int count)
        {
            binding = endpoint;
            for (int i = 0; i < count; i++)
            {
                first = i == 0;
                PipeCreateArguments arguments = PipeCreateArguments.For((uint)count, first);
                hooks?.Creating?.Invoke(endpoint, arguments);
                stoppingToken.ThrowIfCancellationRequested();
                instances.Add((endpoint, WindowsPipeHandles.Create(LocalPrefix + name, arguments, descriptor)));
            }
        }
    }

    private async Task<PipeObservation?> RunInstanceAsync(NamedPipeServerStream pipe, IpcEndpoint endpoint,
        PipeSessionHandler handle, CancellationToken token, CancellationToken stoppingToken, CancellationToken retiringToken)
    {
        try
        {
            while (!token.IsCancellationRequested)
            {
                try
                {
                    if (hooks?.BeforeAccept is { } beforeAccept)
                    {
                        await beforeAccept(endpoint, token).ConfigureAwait(false);
                    }

                    try
                    {
                        await pipe.WaitForConnectionAsync(token).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException) when (token.IsCancellationRequested)
                    {
                        // Windows pipe I/O can report cancellation without the supplied token.
                        return null;
                    }
                }
                catch (Exception error) when (IsPipeFailure(error))
                {
                    if (token.IsCancellationRequested)
                    {
                        return null;
                    }

                    int? code = WindowsPipeHandles.ErrorCode(error);
                    if (!WindowsPipeHandles.IsDisconnected(code))
                    {
                        return Lost(endpoint, code);
                    }

                    try
                    {
                        WindowsPipeHandles.ResetUnaccepted(pipe.SafePipeHandle);
                    }
                    catch (Exception resetError) when (IsPipeFailure(resetError))
                    {
                        return token.IsCancellationRequested ? null : Lost(endpoint, WindowsPipeHandles.ErrorCode(resetError));
                    }

                    continue;
                }

                bool disconnected = false;
                PipeObservation? lost = null;
                try
                {
                    if (!token.IsCancellationRequested)
                    {
                        await handle(pipe, endpoint, Disconnect, stoppingToken, retiringToken).ConfigureAwait(false);
                    }
                }
                finally
                {
                    Disconnect();
                }

                if (lost is { } failure)
                {
                    return failure;
                }

                void Disconnect()
                {
                    if (disconnected)
                    {
                        return;
                    }

                    disconnected = true;
                    try
                    {
                        pipe.Disconnect();
                    }
                    catch (Exception error) when (IsPipeFailure(error))
                    {
                        if (!token.IsCancellationRequested)
                        {
                            lost = Lost(endpoint, WindowsPipeHandles.ErrorCode(error));
                        }
                    }
                }
            }
        }
        catch (OperationCanceledException error) when (token.IsCancellationRequested && error.CancellationToken == token)
        {
        }

        return null;
    }

    private static PipeObservation Lost(IpcEndpoint endpoint, int? error) =>
        new(PipeEvent.Unavailable, PipeReason.InstanceLost, endpoint, Guid.NewGuid(), error);

    private static bool IsPipeFailure(Exception error) =>
        error is IOException or UnauthorizedAccessException or InvalidOperationException or Win32Exception;
}
