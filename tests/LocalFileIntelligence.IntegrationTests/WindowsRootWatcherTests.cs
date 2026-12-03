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

    [WindowsFact]
    public async Task RejectedSubmissionFreesExactlyOneOperationWithoutACompletion()
    {
        using InstalledStorageFixture fixture = new();
        using SqliteConnectionFactory storage = await SqliteConnectionFactory.CreateAsync(fixture.Data);
        await SqliteMigrationRunner.ApplyAsync(storage);
        IndexRoot root = await RegisterAsync(fixture.CreateFolder("selected"), storage);
        int completions = 0, releases = 0;
        WindowsRootWatcherFactory watcher = new(new(RejectSubmission: () => 1450,
            BeforeCompletion: () => Interlocked.Increment(ref completions),
            OperationReleased: () => Interlocked.Increment(ref releases)));

        RootWatchArmResult.Rejected rejection = Assert.IsType<RootWatchArmResult.Rejected>(
            watcher.Arm(root, (_, _) => { }, CancellationToken.None));

        Assert.Equal(1450, rejection.Failure.NativeError);
        Assert.Equal(0, completions);
        Assert.Equal(1, releases);
        Directory.Delete(root.Path); // Neither the failed native open nor the overlapped retains the leaf.
    }

    [WindowsFact]
    public async Task SuccessfulNativeReadCompletesOnceAndFreesItsRejectedRearm()
    {
        using InstalledStorageFixture fixture = new();
        using SqliteConnectionFactory storage = await SqliteConnectionFactory.CreateAsync(fixture.Data);
        await SqliteMigrationRunner.ApplyAsync(storage);
        IndexRoot root = await RegisterAsync(fixture.CreateFolder("selected"), storage);
        TaskCompletionSource<RootWatchFailure> failed = new(TaskCreationOptions.RunContinuationsAsynchronously);
        RootWatchSignal delivered = RootWatchSignal.None;
        int submissions = 0, completions = 0, releases = 0;
        WindowsRootWatcherFactory watcher = new(new(
            RejectSubmission: () => Interlocked.Increment(ref submissions) == 1 ? null : 1450,
            BeforeCompletion: () => Interlocked.Increment(ref completions),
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
            await File.WriteAllTextAsync(Path.Combine(root.Path, "synthetic.txt"), "test");
            Assert.Equal(new(RootWatchFailureReason.NativeFailure, 1450), await failed.Task.WaitAsync(Timeout));
        }
        finally
        {
            await subscription.DisposeAsync().AsTask().WaitAsync(Timeout);
        }

        Assert.True(delivered.HasFlag(RootWatchSignal.Created));
        Assert.Equal(2, submissions);
        Assert.Equal(1, completions);
        Assert.Equal(2, releases);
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
