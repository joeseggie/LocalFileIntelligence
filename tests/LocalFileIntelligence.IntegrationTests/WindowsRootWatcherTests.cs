using System.Buffers.Binary;
using System.Runtime.Versioning;
using LocalFileIntelligence.Application.Enrollment;
using LocalFileIntelligence.Application.Persistence;
using LocalFileIntelligence.Application.Watching;
using LocalFileIntelligence.Infrastructure.Enrollment;
using LocalFileIntelligence.Infrastructure.Watching;
using LocalFileIntelligence.Storage;
using static LocalFileIntelligence.IntegrationTests.SqliteConnectionFactoryTests;

namespace LocalFileIntelligence.IntegrationTests;

[SupportedOSPlatform("windows")]
public sealed class WindowsRootWatcherTests
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(10);

    [WindowsFact]
    public void NotificationParserAcceptsAlignedChainWithFinalZeroOffset()
    {
        byte[] buffer = new byte[32];
        WriteHeader(buffer, 16, 1, 2);
        WriteHeader(buffer.AsSpan(16), 0, 5, 2);

        Assert.Equal(RootWatchSignal.Created | RootWatchSignal.Renamed,
            WindowsRootWatcherFactory.ParseNotifications(buffer, 32));
    }

    [WindowsTheory]
    [InlineData(0u, 2u, 0u)]           // Native zero-byte completion.
    [InlineData(0u, 2u, 11u)]          // Incomplete header.
    [InlineData(0u, 2u, 13u)]          // Incomplete name.
    [InlineData(0u, 2u, 33u)]          // Transfer beyond the buffer.
    [InlineData(0u, 3u, 15u)]          // Odd UTF-16 byte count.
    [InlineData(0u, uint.MaxValue, 32u)]
    [InlineData(0u, 2u, 32u)]          // Zero offset before remaining records.
    [InlineData(4u, 2u, 32u)]          // Nonprogressing record.
    [InlineData(15u, 2u, 32u)]         // Unaligned offset.
    [InlineData(24u, 2u, 32u)]         // Next header would be outside the transfer.
    [InlineData(uint.MaxValue - 3, 2u, 32u)]
    public void MalformedOrLostNotificationsAreNeverPartiallyDelivered(uint next, uint nameLength, uint transferred)
    {
        byte[] buffer = new byte[32];
        WriteHeader(buffer, next, 1, nameLength);

        Assert.Equal(RootWatchSignal.Loss, WindowsRootWatcherFactory.ParseNotifications(buffer, transferred));
    }

    [WindowsTheory]
    [InlineData(1450)]
    [InlineData(997)]
    public async Task RejectedSubmissionFreesExactlyOneOperationWithoutACompletion(int injectedError)
    {
        using InstalledStorageFixture fixture = new();
        using SqliteConnectionFactory storage = await SqliteConnectionFactory.CreateAsync(fixture.Data);
        await SqliteMigrationRunner.ApplyAsync(storage);
        IndexRoot root = await RegisterAsync(fixture.CreateFolder("selected"), storage);
        int completions = 0, releases = 0;
        WindowsRootWatcherFactory watcher = new(new(RejectSubmission: () => injectedError,
            BeforeCompletion: () => Interlocked.Increment(ref completions),
            OperationReleased: () => Interlocked.Increment(ref releases)));

        RootWatchArmResult.Rejected rejection = Assert.IsType<RootWatchArmResult.Rejected>(
            watcher.Arm(root, (_, _) => { }, CancellationToken.None));

        Assert.Equal(injectedError, rejection.Failure.NativeError);
        Assert.Equal(0, completions);
        Assert.Equal(1, releases);
        Directory.Delete(root.Path); // Neither the failed native open nor the overlapped retains the leaf.
    }

    [WindowsTheory]
    [InlineData(0u)]
    [InlineData(6u)]
    public void UnknownActionInvalidatesOtherwiseValidBatch(uint action)
    {
        byte[] buffer = new byte[32];
        WriteHeader(buffer, 16, 1, 2);
        WriteHeader(buffer.AsSpan(16), 0, action, 2);

        Assert.Equal(RootWatchSignal.Loss, WindowsRootWatcherFactory.ParseNotifications(buffer, 32));
    }

    [WindowsFact]
    public async Task NativeReadAndBufferedRearmEachCompleteOnce()
    {
        using InstalledStorageFixture fixture = new();
        using SqliteConnectionFactory storage = await SqliteConnectionFactory.CreateAsync(fixture.Data);
        await SqliteMigrationRunner.ApplyAsync(storage);
        IndexRoot root = await RegisterAsync(fixture.CreateFolder("selected"), storage);
        TaskCompletionSource firstCompletion = new(TaskCreationOptions.RunContinuationsAsynchronously);
        using ManualResetEventSlim release = new();
        TaskCompletionSource<RootWatchFailure> failed = new(TaskCreationOptions.RunContinuationsAsynchronously);
        RootWatchSignal delivered = RootWatchSignal.None;
        int submissions = 0, completions = 0, releases = 0;
        WindowsRootWatcherFactory watcher = new(new(
            RejectSubmission: () => Interlocked.Increment(ref submissions) <= 2 ? null : 1450,
            BeforeCompletion: () =>
            {
                if (Interlocked.Increment(ref completions) == 1)
                {
                    firstCompletion.TrySetResult();
                    release.Wait(Timeout);
                }
            },
            OperationReleased: () => Interlocked.Increment(ref releases)));
        IRootWatchSubscription subscription = Assert.IsType<RootWatchArmResult.Armed>(
            watcher.Arm(root, (signal, error) =>
            {
                delivered |= signal;
                if (error is not null)
                {
                    failed.TrySetResult(error);
                }
            }, CancellationToken.None)).Subscription;
        try
        {
            string child = Directory.CreateDirectory(Path.Combine(root.Path, "synthetic")).FullName;
            await firstCompletion.Task.WaitAsync(Timeout);
            Directory.Move(child, Path.Combine(root.Path, "renamed"));
            release.Set();
            Assert.Equal(new(RootWatchFailureReason.NativeFailure, 1450), await failed.Task.WaitAsync(Timeout));
        }
        finally
        {
            release.Set();
            await subscription.DisposeAsync().AsTask().WaitAsync(Timeout);
        }

        Assert.True(delivered.HasFlag(RootWatchSignal.Created));
        Assert.True(delivered.HasFlag(RootWatchSignal.Renamed));
        Assert.Equal(3, submissions);
        Assert.Equal(2, completions);
        Assert.Equal(3, releases);
    }

    [WindowsFact]
    public async Task CancelKeepsOperationOwnedUntilLateCompletionAndDoesNotDeliverIt()
    {
        using InstalledStorageFixture fixture = new();
        using SqliteConnectionFactory storage = await SqliteConnectionFactory.CreateAsync(fixture.Data);
        await SqliteMigrationRunner.ApplyAsync(storage);
        IndexRoot root = await RegisterAsync(fixture.CreateFolder("selected"), storage);
        TaskCompletionSource completing = new(TaskCreationOptions.RunContinuationsAsynchronously);
        using ManualResetEventSlim release = new();
        int callbacks = 0, releases = 0;
        WindowsRootWatcherFactory watcher = new(new(BeforeCompletion: () =>
        {
            completing.TrySetResult();
            release.Wait(Timeout);
        }, OperationReleased: () => Interlocked.Increment(ref releases)));
        IRootWatchSubscription subscription = Assert.IsType<RootWatchArmResult.Armed>(
            watcher.Arm(root, (_, _) => Interlocked.Increment(ref callbacks), CancellationToken.None)).Subscription;
        Task drain = subscription.DisposeAsync().AsTask();
        try
        {
            await completing.Task.WaitAsync(Timeout);
            Assert.False(drain.IsCompleted);
            Assert.Equal(0, releases);
        }
        finally
        {
            release.Set();
            await drain.WaitAsync(Timeout);
        }

        await subscription.DisposeAsync();
        Assert.Null(subscription.CancellationFailure);
        Assert.Equal(1, releases);
        Assert.Equal(0, callbacks);
        Directory.Delete(root.Path);
    }

    private static Task<IndexRoot> RegisterAsync(string path, SqliteConnectionFactory storage) =>
        new RootEnrollment(new WindowsRootDirectoryVerifier(), new SqliteIndexRootRepository(storage))
            .RegisterAsync(path);

    private static void WriteHeader(Span<byte> buffer, uint next, uint action, uint nameLength)
    {
        BinaryPrimitives.WriteUInt32LittleEndian(buffer, next);
        BinaryPrimitives.WriteUInt32LittleEndian(buffer[4..], action);
        BinaryPrimitives.WriteUInt32LittleEndian(buffer[8..], nameLength);
    }
}
