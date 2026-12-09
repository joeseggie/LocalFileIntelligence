using System.Diagnostics.CodeAnalysis;
using System.Security;
using System.Text.Json;
using LocalFileIntelligence.Storage;

namespace LocalFileIntelligence.WindowsService.Diagnostics;

internal interface IDiagnosticSlot : IDisposable
{
    long Length { get; }
    int Read(Span<byte> destination, long offset);
    void Write(ReadOnlySpan<byte> record, long offset);
    void SetLength(long length);
}

internal sealed class FileDiagnosticSlot(FileStream stream) : IDiagnosticSlot
{
    public long Length => RandomAccess.GetLength(stream.SafeFileHandle);
    public int Read(Span<byte> destination, long offset) => RandomAccess.Read(stream.SafeFileHandle, destination, offset);
    public void Write(ReadOnlySpan<byte> record, long offset) => RandomAccess.Write(stream.SafeFileHandle, record, offset);
    public void SetLength(long length) => RandomAccess.SetLength(stream.SafeFileHandle, length);
    public void Dispose() => stream.Dispose();
}

internal sealed record WorkerDiagnosticHooks(
    TimeProvider? Clock = null,
    TimeSpan? Budget = null,
    Func<IDiagnosticSlot, IDiagnosticSlot>? DecorateSlot = null,
    Action<WorkerDiagnosticFallback>? CaptureFallback = null);

// The worker finishes and disposes the sink only after both runtime loops drain.
internal sealed class WorkerDiagnostics(
    Func<int, bool, IDiagnosticSlot?> openSlot,
    WorkerDiagnosticFallback fallback,
    TimeProvider clock,
    TimeSpan budget,
    int slotBytes = WorkerDiagnostics.SlotBytes,
    int recordBytes = WorkerDiagnostics.RecordBytes) : IDisposable
{
    internal const int SlotBytes = 1024 * 1024;
    internal const int RecordBytes = 1024;
    internal static readonly TimeSpan DefaultBudget = TimeSpan.FromMilliseconds(250);
    private const long MaximumSegmentSequence = uint.MaxValue;
    private static readonly TimeSpan Cooldown = TimeSpan.FromMinutes(1);
    private readonly Lock _writeGate = new();

    private Slot?[]? _slots;
    private Slot? _active;
    private Slot? _rollback;
    private long _sequence;
    private bool _trimmedOnOpen;
    private DiagnosticLossReason? _disabled;
    private long? _retryFrom;
    private DiagnosticLossReason _retryReason;
    private bool _openBudgetExceeded;
    private long _lost;
    private DiagnosticLossReason _lastLoss;
    private long? _lastNotice;
    private DiagnosticLossReason _lastNotifiedReason;
    private long _lastNotifiedCount;
    private bool _closeReported;
    private bool _disposed;

    internal bool Write(WorkerDiagnosticEvent value)
    {
        long start = clock.GetTimestamp();
        lock (_writeGate)
        {
            return Write(value, start, bypassCooldown: false, out _);
        }
    }

    internal bool Finish(WorkerDiagnosticEvent? failure)
    {
        long start = clock.GetTimestamp();
        bool attemptedAppend = false;
        bool recordedFailure = failure is { } known && Write(known, start, bypassCooldown: true, out attemptedAppend);
        Write(new(DiagnosticCode.Stopping), start, bypassCooldown: !attemptedAppend, out _);
        return recordedFailure;
    }

    private bool Write(WorkerDiagnosticEvent value, long start, bool bypassCooldown, out bool attemptedAppend)
    {
        attemptedAppend = false;
        if (_disposed)
        {
            return Lose(DiagnosticLossReason.Close);
        }

        ReadOnlyMemory<byte> record = value.Encode(fallback.WorkerId, clock.GetUtcNow(), _lost);
        if (record.IsEmpty || record.Length > recordBytes)
        {
            return Lose(record.IsEmpty ? DiagnosticLossReason.InvalidEvent : DiagnosticLossReason.OversizedRecord);
        }

        if (_disabled is { } disabled)
        {
            return Lose(disabled);
        }

        if (!bypassCooldown && _retryFrom is { } retry && clock.GetElapsedTime(retry) < Cooldown)
        {
            return Lose(_retryReason);
        }

        if (Expired(start))
        {
            return Lose(DiagnosticLossReason.Budget);
        }

        attemptedAppend = true;
        try
        {
            if (!TryAppend(record.Span, start))
            {
                return Lose(_disabled ?? DiagnosticLossReason.Budget);
            }
        }
        catch (WorkerDiagnosticSlotException error) when (error.Failure == WorkerDiagnosticSlotFailure.Unsafe)
        {
            _disabled = DiagnosticLossReason.SlotUnsafe;
            return Lose(DiagnosticLossReason.SlotUnsafe);
        }
        catch (Exception error) when (IsIoFailure(error))
        {
            _openBudgetExceeded = false;
            DiagnosticLossReason reason = error is WorkerDiagnosticSlotException { Failure: WorkerDiagnosticSlotFailure.Busy }
                ? DiagnosticLossReason.SlotBusy : DiagnosticLossReason.Io;
            BeginCooldown(reason);
            return Lose(reason);
        }

        _retryFrom = null;
        if (_lastNotifiedCount != 0)
        {
            fallback.WriteLoss(_lastNotifiedReason, _lost, recovered: true);
        }

        _lost = 0;
        _lastNotifiedCount = 0;
        return true;
    }

    private bool TryAppend(ReadOnlySpan<byte> record, long start)
    {
        if (_slots is null && !TryOpen(start))
        {
            if (_openBudgetExceeded)
            {
                BeginCooldown(DiagnosticLossReason.Budget);
            }

            _openBudgetExceeded = true;
            return false;
        }

        _openBudgetExceeded = false;
        if (_rollback is { } damaged)
        {
            if (Expired(start))
            {
                return false;
            }

            try
            {
                damaged.File.SetLength(damaged.Length);
                damaged.Sealed = false;
            }
            catch (Exception error) when (IsIoFailure(error))
            {
                if (_active == damaged)
                {
                    _active = null;
                }

                throw;
            }
            finally
            {
                _rollback = null;
            }
        }

        Slot? target = _active;
        if (target is null || target.Length + record.Length > slotBytes)
        {
            target = Rotate(_slots, start);
        }

        if (target is null || Expired(start))
        {
            return false;
        }

        Commit(target, record);
        return true;
    }

    [MemberNotNullWhen(true, nameof(_slots))]
    private bool TryOpen(long start)
    {
        Slot?[] slots = new Slot?[WorkerStorageOwner.DiagnosticSlotCount];
        try
        {
            for (int index = 0; index < slots.Length; index++)
            {
                if (Expired(start))
                {
                    return false;
                }

                if (openSlot(index, false) is { } existing)
                {
                    slots[index] = new(existing);
                }
            }

            for (int index = 0; index < slots.Length; index++)
            {
                if (Expired(start))
                {
                    return false;
                }

                slots[index] ??= new(openSlot(index, true)
                    ?? throw new IOException("The diagnostic slot could not be created."));
            }

            Slot? newest = null;
            bool trimmed = false;
            HashSet<long> sequences = [];
            foreach (Slot slot in slots.OfType<Slot>())
            {
                if (Expired(start))
                {
                    return false;
                }

                if (!TryInspect(slot, start, out bool clipped))
                {
                    return false;
                }

                trimmed |= clipped;
                if (slot.Sequence > 0 && !sequences.Add(slot.Sequence))
                {
                    slot.Sequence = 0;
                }

                if (slot.Sequence > (newest?.Sequence ?? 0))
                {
                    newest = slot;
                }
            }

            _sequence = newest?.Sequence ?? 0;
            _active = newest is { Sealed: false } && newest.Length <= slotBytes - recordBytes && !trimmed ? newest : null;
            _trimmedOnOpen = trimmed;
            _slots = slots;
            return true;
        }
        finally
        {
            if (_slots is null)
            {
                CloseSlots(slots);
            }
        }
    }

    private bool TryInspect(Slot slot, long start, out bool trimmed)
    {
        trimmed = false;
        slot.Length = slot.File.Length;
        if (slot.Length == 0)
        {
            return true;
        }

        int headerLength = (int)Math.Min(recordBytes, slot.Length);
        byte[] header = new byte[headerLength];
        if (!TryRead(slot, header, 0, start))
        {
            return false;
        }

        int end = header.AsSpan().IndexOf((byte)'\n');
        slot.Sequence = end > 0 ? ReadSequence(header.AsMemory(0, end)) : 0;
        if (slot.Length > slotBytes)
        {
            if (Expired(start))
            {
                return false;
            }

            long length = slot.Sequence > 0 ? slotBytes : 0;
            slot.File.SetLength(length);
            slot.Length = length;
            slot.Sealed = true;
            trimmed = true;
        }
        else if (slot.Sequence > 0)
        {
            int tailLength = (int)Math.Min(2 * recordBytes + 1, slot.Length);
            byte[] tail = new byte[tailLength];
            long offset = slot.Length - tailLength;
            if (!TryRead(slot, tail, offset, start))
            {
                return false;
            }

            slot.Sealed = !HasCompleteTail(tail, offset == 0);
        }

        return true;
    }

    private bool TryRead(Slot slot, Span<byte> destination, long offset, long start)
    {
        while (!destination.IsEmpty)
        {
            if (Expired(start))
            {
                return false;
            }

            int read = slot.File.Read(destination, offset);
            if (read == 0)
            {
                throw new IOException("The diagnostic slot ended before its reported length.");
            }

            destination = destination[read..];
            offset += read;
        }

        return true;
    }

    private static long ReadSequence(ReadOnlyMemory<byte> line)
    {
        try
        {
            using JsonDocument document = JsonDocument.Parse(line);
            JsonElement root = document.RootElement;
            return root.ValueKind == JsonValueKind.Object
                && root.TryGetProperty("code", out JsonElement code) && code.ValueKind == JsonValueKind.String
                && code.ValueEquals(WorkerDiagnosticEvent.SegmentCode)
                && HasVersion(root)
                && root.TryGetProperty("segment", out JsonElement number) && number.ValueKind == JsonValueKind.Number
                && number.TryGetInt64(out long sequence) && sequence is > 0 and <= MaximumSegmentSequence
                ? sequence : 0;
        }
        catch (Exception error) when (error is JsonException or InvalidOperationException)
        {
            // JsonDocument can defer validation of escaped UTF-16 until a property lookup.
            return 0;
        }
    }

    private bool HasCompleteTail(ReadOnlyMemory<byte> tail, bool startsAtZero)
    {
        if (tail.Span[^1] != (byte)'\n')
        {
            return false;
        }

        int delimiter = tail.Span[..^1].LastIndexOf((byte)'\n');
        int begin = delimiter + 1;
        if ((delimiter < 0 && !startsAtZero) || tail.Length - begin > recordBytes)
        {
            return false;
        }

        try
        {
            using JsonDocument document = JsonDocument.Parse(tail[begin..^1]);
            return document.RootElement.ValueKind == JsonValueKind.Object && HasVersion(document.RootElement);
        }
        catch (Exception error) when (error is JsonException or InvalidOperationException)
        {
            return false;
        }
    }

    private static bool HasVersion(JsonElement root) =>
        root.TryGetProperty("v", out JsonElement version) && version.ValueKind == JsonValueKind.Number
        && version.TryGetInt32(out int number) && number == WorkerDiagnosticEvent.Version;

    private Slot? Rotate(Slot?[] slots, long start)
    {
        if (_sequence == MaximumSegmentSequence)
        {
            _disabled = DiagnosticLossReason.SequenceExhausted;
            return null;
        }

        Slot slot = slots.OfType<Slot>().OrderBy(candidate => candidate.Sequence).First();
        long sequence = _sequence + 1;
        DateTimeOffset now = clock.GetUtcNow();
        ReadOnlyMemory<byte> header = new WorkerDiagnosticEvent(DiagnosticCode.Segment, Sequence: sequence)
            .Encode(fallback.WorkerId, now);
        ReadOnlyMemory<byte> marker = _sequence != 0 || slot.Length != 0 || _trimmedOnOpen
            ? new WorkerDiagnosticEvent(DiagnosticCode.Rotated, Sequence: sequence).Encode(fallback.WorkerId, now)
            : default;
        if (header.Length > recordBytes || marker.Length > recordBytes || header.Length + marker.Length + recordBytes > slotBytes)
        {
            _disabled = DiagnosticLossReason.OversizedRecord;
            return null;
        }

        if (Expired(start))
        {
            return null;
        }

        if (slot.Length != 0 || slot.Sealed)
        {
            slot.File.SetLength(0);
            slot.Length = 0;
            slot.Sequence = 0;
            slot.Sealed = false;
        }

        if (Expired(start))
        {
            return null;
        }

        byte[] prefix = new byte[header.Length + marker.Length];
        header.CopyTo(prefix);
        marker.CopyTo(prefix.AsMemory(header.Length));
        Commit(slot, prefix);
        _sequence = sequence;
        _active = slot;
        slot.Sequence = sequence;
        _trimmedOnOpen = false;
        return slot;
    }

    private void Commit(Slot slot, ReadOnlySpan<byte> record)
    {
        try
        {
            slot.File.Write(record, slot.Length);
            slot.Length += record.Length;
        }
        catch (Exception error) when (IsIoFailure(error))
        {
            _rollback = slot;
            slot.Sealed = true;
            throw;
        }
    }

    private bool Lose(DiagnosticLossReason reason)
    {
        if (_lost < long.MaxValue)
        {
            _lost++;
        }

        _lastLoss = reason;
        if (_lastNotice is not { } last || clock.GetElapsedTime(last) >= Cooldown
            || (reason == DiagnosticLossReason.SlotUnsafe && _lastNotifiedReason != reason))
        {
            ReportLoss();
        }

        return false;
    }

    private void ReportLoss()
    {
        fallback.WriteLoss(_lastLoss, _lost);
        _lastNotice = clock.GetTimestamp();
        _lastNotifiedReason = _lastLoss;
        _lastNotifiedCount = _lost;
    }

    private void BeginCooldown(DiagnosticLossReason reason)
    {
        _retryFrom = clock.GetTimestamp();
        _retryReason = reason;
    }

    private bool Expired(long start) => clock.GetElapsedTime(start) >= budget;

    private static bool IsIoFailure(Exception error) => error is IOException or UnauthorizedAccessException or SecurityException;

    private void CloseSlots(Slot?[] slots)
    {
        bool failed = false;
        foreach (Slot? slot in slots)
        {
            try
            {
                slot?.File.Dispose();
            }
            catch (Exception error) when (IsIoFailure(error))
            {
                failed = true;
            }
        }

        if (failed && !_closeReported)
        {
            _closeReported = true;
            fallback.WriteLoss(DiagnosticLossReason.Close, _lost);
        }
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        if (_slots is { } slots)
        {
            _slots = null;
            CloseSlots(slots);
        }

        if (_lost != _lastNotifiedCount)
        {
            ReportLoss();
        }
    }

    private sealed class Slot(IDiagnosticSlot file)
    {
        internal IDiagnosticSlot File { get; } = file;
        internal long Length { get; set; }
        internal long Sequence { get; set; }
        internal bool Sealed { get; set; }
    }
}
