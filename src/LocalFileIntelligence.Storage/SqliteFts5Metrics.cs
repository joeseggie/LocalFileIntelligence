using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using LocalFileIntelligence.Application.Search;
using Microsoft.Data.Sqlite;
using SQLitePCL;

namespace LocalFileIntelligence.Storage;

internal static unsafe class SqliteFts5Metrics
{
    internal const int MaximumTextUnits = 2_097_152;
    internal const int MaximumTextBytes = 3 * MaximumTextUnits;
    private static readonly Lazy<NativeExports> Native = new(LoadExports);

    internal static void Register(SqliteConnection connection, CancellationToken token = default)
    {
        sqlite3 db = connection.Handle ?? throw new InvalidOperationException("The search reader is not open.");
        NativeExports native = Native.Value;
        FtsApi* api = null;
        fixed (byte* type = "fts5_api_ptr\0"u8, score = "lfi_bm25\0"u8, excerpt = "lfi_excerpt_range\0"u8)
        {
            int rc = raw.sqlite3_prepare_v2(db, "SELECT fts5(?1)", out sqlite3_stmt statement);
            using (statement)
            {
                if (rc != raw.SQLITE_OK
                    || native.BindPointer(statement.DangerousGetHandle(), 1, &api, type, 0) != raw.SQLITE_OK
                    || raw.sqlite3_step(statement) != raw.SQLITE_ROW
                    || api is null || api->Version < 2 || api->CreateFunction == null
                    || api->CreateFunction(api, score, 0, &Score, 0) != raw.SQLITE_OK
                    || api->CreateFunction(api, excerpt, 0, &Excerpt, 0) != raw.SQLITE_OK)
                {
                    token.ThrowIfCancellationRequested();
                    throw new InvalidDataException("The bundled SQLite FTS5 auxiliary could not be registered.");
                }
            }
        }
    }

    internal static int DecodeTokenCount(ReadOnlySpan<byte> packed)
    {
        if (packed.IsEmpty || packed.Length > 4 || packed[0] == 0x80)
        {
            throw InvalidTokenCount();
        }

        int count = 0;
        for (int i = 0; i < packed.Length; i++)
        {
            byte digit = packed[i];
            count = (count << 7) | (digit & 0x7f);
            if (((digit & 0x80) == 0) != (i == packed.Length - 1))
            {
                throw InvalidTokenCount();
            }
        }

        return count <= MaximumTextUnits ? count : throw InvalidTokenCount();

        static InvalidDataException InvalidTokenCount() => new("An FTS5 token count is invalid.");
    }

    private static NativeExports LoadExports()
    {
        if (!OperatingSystem.IsWindows())
        {
            throw new PlatformNotSupportedException("The search auxiliary requires the Windows SQLite bundle.");
        }

        // The provider returns a pointer to SQLite's own static version string. Resolve
        // exports from that module without loading a second copy or searching for a DLL.
        fixed (byte* version = raw.sqlite3_libversion())
        {
            const uint unchangedRefCountFromAddress = 0x2 | 0x4;
            if (version is null || !GetModuleHandleEx(unchangedRefCountFromAddress, version, out nint module)
                || ((delegate* unmanaged[Cdecl]<byte*>)NativeLibrary.GetExport(module, "sqlite3_libversion"))() != version)
            {
                throw new InvalidDataException("The bundled SQLite module could not be identified.");
            }

            return new NativeExports(module);
        }
    }

    [DllImport("kernel32.dll", EntryPoint = "GetModuleHandleExW", ExactSpelling = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetModuleHandleEx(uint flags, byte* address, out nint module);

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static void Score(ExtensionApi* api, nint fts, nint result, int argc, nint* args)
    {
        NativeExports native = Native.Value;
        try
        {
            int rc = ComputeScore(native, api, fts, result, argc, args, out double score);
            if (rc == raw.SQLITE_OK)
            {
                native.ResultDouble(result, score);
            }
            else
            {
                native.ResultErrorCode(result, rc);
            }
        }
        catch (Exception)
        {
            // An exception crossing the SQLite callback boundary would terminate the worker.
            native.ResultErrorCode(result, raw.SQLITE_ERROR);
        }
    }

    private static int ComputeScore(NativeExports native, ExtensionApi* api, nint fts, nint result, int argc,
        nint* args, out double score)
    {
        score = 0;
        int phrases = argc - 2;
        if (api is null || api->Version < 1 || phrases is < 1 or > ContentSearchQueries.MaximumPhrases
            || api->PhraseCount == null || api->ColumnSize == null || api->PhraseFirst == null || api->PhraseNext == null
            || api->PhraseCount(fts) != phrases)
        {
            return raw.SQLITE_ERROR;
        }

        nint db = native.ContextDbHandle(result);
        if (native.IsInterrupted(db) != 0)
        {
            return raw.SQLITE_INTERRUPT;
        }

        long documents = native.ValueInt64(args[0]);
        double average = native.ValueDouble(args[1]);
        if (documents < 1 || !double.IsFinite(average) || average <= 0)
        {
            return raw.SQLITE_ERROR;
        }

        int size;
        int rc = api->ColumnSize(fts, 0, &size);
        if (rc != raw.SQLITE_OK)
        {
            return rc;
        }

        if (size is < 1 or > MaximumTextUnits)
        {
            return raw.SQLITE_ERROR;
        }

        const double k1 = 1.2, b = 0.75;
        double normalization = k1 * (1 - b + b * size / average);
        for (int i = 0; i < phrases; i++)
        {
            PhraseIterator iter;
            int column, offset;
            rc = api->PhraseFirst(fts, i, &iter, &column, &offset);
            if (rc != raw.SQLITE_OK)
            {
                return rc;
            }

            int frequency = 0;
            for (; column >= 0; api->PhraseNext(fts, &iter, &column, &offset))
            {
                if ((frequency & 255) == 0 && native.IsInterrupted(db) != 0)
                {
                    return raw.SQLITE_INTERRUPT;
                }

                if (column != 0 || (uint)offset >= (uint)size || ++frequency > size)
                {
                    return raw.SQLITE_ERROR;
                }
            }

            long df = native.ValueInt64(args[i + 2]);
            if (df < 1 || df > documents || frequency == 0)
            {
                return raw.SQLITE_ERROR;
            }

            double idf = Math.Log((documents - df + 0.5) / (df + 0.5));
            score += (idf <= 0 ? 1e-6 : idf) * (frequency * (k1 + 1)) / (frequency + normalization);
        }

        score = -score;
        return native.IsInterrupted(db) != 0 ? raw.SQLITE_INTERRUPT : raw.SQLITE_OK;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static void Excerpt(ExtensionApi* api, nint fts, nint result, int argc, nint* args)
    {
        NativeExports native = Native.Value;
        try
        {
            long range = 0;
            int rc = argc == 0 ? FindExcerptRange(native, api, fts, result, out range) : raw.SQLITE_ERROR;
            if (rc == raw.SQLITE_OK)
            {
                native.ResultInt64(result, range);
            }
            else
            {
                native.ResultErrorCode(result, rc);
            }
        }
        catch (Exception)
        {
            native.ResultErrorCode(result, raw.SQLITE_ERROR);
        }
    }

    private static int FindExcerptRange(NativeExports native, ExtensionApi* api, nint fts, nint result, out long range)
    {
        range = 0;
        if (api is null || api->Version < 1 || api->PhraseCount == null || api->PhraseFirst == null || api->PhraseSize == null
            || api->ColumnText == null || api->Tokenize == null)
        {
            return raw.SQLITE_ERROR;
        }

        nint db = native.ContextDbHandle(result);
        int phrases = api->PhraseCount(fts);
        if (phrases is < 1 or > ContentSearchQueries.MaximumPhrases)
        {
            return raw.SQLITE_ERROR;
        }

        int first = MaximumTextUnits, last = -1;
        for (int phrase = 0; phrase < phrases; phrase++)
        {
            if (native.IsInterrupted(db) != 0)
            {
                return raw.SQLITE_INTERRUPT;
            }

            PhraseIterator iter;
            int column, offset;
            int rc = api->PhraseFirst(fts, phrase, &iter, &column, &offset);
            if (rc != raw.SQLITE_OK)
            {
                return rc;
            }

            int size = api->PhraseSize(fts, phrase);
            if (column != 0 || size < 1 || offset < 0 || size > MaximumTextUnits - offset)
            {
                return raw.SQLITE_ERROR;
            }

            int end = offset + size - 1;
            if (offset < first || offset == first && end > last)
            {
                first = offset;
                last = end;
            }
        }

        byte* text;
        int bytes;
        int status = api->ColumnText(fts, 0, &text, &bytes);
        if (status != raw.SQLITE_OK)
        {
            return status;
        }

        if (text is null || bytes is < 1 or > MaximumTextBytes)
        {
            return raw.SQLITE_ERROR;
        }

        // Use the table's tokenizer to map the first phrase's positions to source bytes.
        // The built-in snippet() rescans all occurrences for every candidate window.
        TokenScan scan = new()
        {
            Database = db,
            IsInterrupted = native.IsInterrupted,
            First = first,
            Last = last,
            StartByte = -1,
            EndByte = -1,
        };
        status = api->Tokenize(fts, text, bytes, &scan, &VisitToken);
        if (status is not (raw.SQLITE_OK or raw.SQLITE_DONE))
        {
            return status;
        }

        if (scan.StartByte < 0 || scan.EndByte <= scan.StartByte || scan.EndByte > bytes)
        {
            return raw.SQLITE_ERROR;
        }

        range = ((long)scan.StartByte << 32) | (uint)scan.EndByte;
        return native.IsInterrupted(db) != 0 ? raw.SQLITE_INTERRUPT : raw.SQLITE_OK;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvCdecl)])]
    private static int VisitToken(TokenScan* scan, int flags, byte* token, int bytes, int start, int end)
    {
        if ((flags & 1) != 0) // FTS5_TOKEN_COLOCATED
        {
            return raw.SQLITE_OK;
        }

        int position = scan->Position++;
        if ((position & 255) == 0 && scan->IsInterrupted(scan->Database) != 0)
        {
            return raw.SQLITE_INTERRUPT;
        }

        if (position == scan->First)
        {
            scan->StartByte = start;
        }

        if (position == scan->Last)
        {
            scan->EndByte = end;
            return raw.SQLITE_DONE;
        }

        return raw.SQLITE_OK;
    }

    // Leading members of the public SQLite FTS5 API structures.
    [StructLayout(LayoutKind.Sequential)]
    private struct FtsApi
    {
        internal int Version;
        internal nint CreateTokenizer;
        internal nint FindTokenizer;
        internal delegate* unmanaged[Cdecl]<FtsApi*, byte*, nint,
            delegate* unmanaged[Cdecl]<ExtensionApi*, nint, nint, int, nint*, void>, nint, int> CreateFunction;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ExtensionApi
    {
        internal int Version;
        internal nint UserData, ColumnCount, RowCount, ColumnTotalSize;
        internal delegate* unmanaged[Cdecl]<nint, byte*, int, TokenScan*,
            delegate* unmanaged[Cdecl]<TokenScan*, int, byte*, int, int, int, int>, int> Tokenize;
        internal delegate* unmanaged[Cdecl]<nint, int> PhraseCount;
        internal delegate* unmanaged[Cdecl]<nint, int, int> PhraseSize;
        internal nint InstCount, Inst, Rowid;
        internal delegate* unmanaged[Cdecl]<nint, int, byte**, int*, int> ColumnText;
        internal delegate* unmanaged[Cdecl]<nint, int, int*, int> ColumnSize;
        internal nint QueryPhrase, SetAuxdata, GetAuxdata;
        internal delegate* unmanaged[Cdecl]<nint, int, PhraseIterator*, int*, int*, int> PhraseFirst;
        internal delegate* unmanaged[Cdecl]<nint, PhraseIterator*, int*, int*, void> PhraseNext;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct PhraseIterator
    {
        internal nint A, B;
    }

    private struct TokenScan
    {
        internal nint Database;
        internal delegate* unmanaged[Cdecl]<nint, int> IsInterrupted;
        internal int First, Last, Position, StartByte, EndByte;
    }

    private sealed class NativeExports(nint module)
    {
        internal readonly delegate* unmanaged[Cdecl]<nint, int, void*, byte*, nint, int> BindPointer =
            (delegate* unmanaged[Cdecl]<nint, int, void*, byte*, nint, int>)NativeLibrary.GetExport(module, "sqlite3_bind_pointer");
        internal readonly delegate* unmanaged[Cdecl]<nint, nint> ContextDbHandle =
            (delegate* unmanaged[Cdecl]<nint, nint>)NativeLibrary.GetExport(module, "sqlite3_context_db_handle");
        internal readonly delegate* unmanaged[Cdecl]<nint, int> IsInterrupted =
            (delegate* unmanaged[Cdecl]<nint, int>)NativeLibrary.GetExport(module, "sqlite3_is_interrupted");
        internal readonly delegate* unmanaged[Cdecl]<nint, long> ValueInt64 =
            (delegate* unmanaged[Cdecl]<nint, long>)NativeLibrary.GetExport(module, "sqlite3_value_int64");
        internal readonly delegate* unmanaged[Cdecl]<nint, double> ValueDouble =
            (delegate* unmanaged[Cdecl]<nint, double>)NativeLibrary.GetExport(module, "sqlite3_value_double");
        internal readonly delegate* unmanaged[Cdecl]<nint, int, void> ResultErrorCode =
            (delegate* unmanaged[Cdecl]<nint, int, void>)NativeLibrary.GetExport(module, "sqlite3_result_error_code");
        internal readonly delegate* unmanaged[Cdecl]<nint, double, void> ResultDouble =
            (delegate* unmanaged[Cdecl]<nint, double, void>)NativeLibrary.GetExport(module, "sqlite3_result_double");
        internal readonly delegate* unmanaged[Cdecl]<nint, long, void> ResultInt64 =
            (delegate* unmanaged[Cdecl]<nint, long, void>)NativeLibrary.GetExport(module, "sqlite3_result_int64");
    }
}
