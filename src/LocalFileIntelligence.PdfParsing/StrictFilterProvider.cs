using System.IO.Compression;
using UglyToad.PdfPig.Filters;
using UglyToad.PdfPig.Tokens;

namespace LocalFileIntelligence.PdfParsing;

/// <summary>Refuses to decode streams whose complete decoding cannot be verified.</summary>
/// <remarks>
/// PdfPig returns partial output for damaged compressed data. Only chains ending in FlateDecode, optionally
/// preceded by ASCII85Decode or ASCIIHexDecode, are accepted because the end of the zlib stream and its
/// checksum can be verified. PdfPig also swallows some decoding errors, notably for fonts, so callers must
/// check <see cref="Failed"/>. Streams that are never decoded, such as images, do not matter.
/// </remarks>
internal sealed class StrictFilterProvider(CancellationToken cancellationToken) : IFilterProvider
{
    private readonly IFilterProvider inner = DefaultFilterProvider.Instance;

    public bool Failed { get; private set; }

    public IReadOnlyList<IFilter> GetFilters(DictionaryToken dictionary) =>
        Guard(Track(() => inner.GetFilters(dictionary)));

    public IReadOnlyList<IFilter> GetNamedFilters(IReadOnlyList<NameToken> names) =>
        Guard(Track(() => inner.GetNamedFilters(names)));

    public IReadOnlyList<IFilter> GetAllFilters() => inner.GetAllFilters();

    private T Track<T>(Func<T> operation)
    {
        try
        {
            return operation();
        }
        catch
        {
            Failed = true;
            throw;
        }
    }

    private IReadOnlyList<IFilter> Guard(IReadOnlyList<IFilter> filters)
    {
        bool verifiable = filters.Count > 0
            && filters[^1] is FlateFilter
            && filters.SkipLast(1).All(filter => filter is Ascii85Filter or AsciiHexDecodeFilter);

        return [.. filters.Select(filter => new GuardedFilter(this, filter, verifiable))];
    }

    private sealed class GuardedFilter(StrictFilterProvider owner, IFilter filter, bool verifiable) : IFilter
    {
        public bool IsSupported => filter.IsSupported;

        public Memory<byte> Decode(
            Memory<byte> input,
            DictionaryToken streamDictionary,
            IFilterProvider filterProvider,
            int filterIndex) =>
            owner.Track(() =>
            {
                owner.ThrowIfCancellationRequested();
                if (!verifiable)
                {
                    throw new InvalidDataException("The stream filter chain cannot be verified.");
                }

                if (filter is not FlateFilter)
                {
                    return filter.Decode(input, streamDictionary, filterProvider, filterIndex);
                }

                (int predictor, long row) = PredictorParameters(streamDictionary, filterIndex);
                long inflated = owner.InflatedLength(input, predictor >= 10 ? row + 1 : 0);
                long encodedRow = predictor >= 10 ? row + 1 : row;
                long expected = predictor == 1
                    ? inflated
                    : inflated % encodedRow == 0
                        ? inflated / encodedRow * row
                        : throw new InvalidDataException("The predictor data is incomplete or unsupported.");
                Memory<byte> decoded = filter.Decode(input, streamDictionary, filterProvider, filterIndex);

                // PdfPig hands back its input when predictor processing fails.
                return decoded.Length == expected
                    ? decoded
                    : throw new InvalidDataException("The compressed stream was not completely decoded.");
            });
    }

    private void ThrowIfCancellationRequested() => cancellationToken.ThrowIfCancellationRequested();

    // ZLibStream accepts truncated input. It only asks for more than is available when the stream is incomplete.
    private long InflatedLength(Memory<byte> input, long pngRowLength)
    {
        using CompressedInput compressed = new(input);
        using ZLibStream inflater = new(compressed, CompressionMode.Decompress);
        byte[] buffer = new byte[4096];
        long length = 0;
        int read;
        while ((read = inflater.Read(buffer)) != 0)
        {
            ThrowIfCancellationRequested();
            if (pngRowLength != 0)
            {
                long nextTag = (pngRowLength - (length % pngRowLength)) % pngRowLength;
                for (long offset = nextTag; offset < read; offset += pngRowLength)
                {
                    if (buffer[(int)offset] > 4)
                    {
                        throw new InvalidDataException("The PNG predictor row tag is invalid.");
                    }
                }
            }

            length += read;
        }

        Array.Clear(buffer);
        return compressed.ReadPastEnd
            ? throw new InvalidDataException("The compressed stream is incomplete.")
            : length;
    }

    private static (int Predictor, long Row) PredictorParameters(DictionaryToken streamDictionary, int filterIndex)
    {
        if (!streamDictionary.TryGet(NameToken.Dp, out IToken parameters)
            && !streamDictionary.TryGet(NameToken.DecodeParms, out parameters))
        {
            return (1, 0);
        }

        if (parameters is NullToken)
        {
            return (1, 0);
        }

        streamDictionary.TryGet(NameToken.Filter, out IToken filter);
        if (filter is null)
        {
            streamDictionary.TryGet(NameToken.F, out filter);
        }

        if (filter is ArrayToken && parameters is ArrayToken array)
        {
            if (filterIndex >= array.Length || array.Data[filterIndex] is NullToken)
            {
                return (1, 0);
            }

            parameters = array.Data[filterIndex];
        }
        else if (filter is not NameToken || parameters is not DictionaryToken)
        {
            throw new InvalidDataException("The decode parameters cannot be verified.");
        }

        if (parameters is not DictionaryToken dictionary)
        {
            throw new InvalidDataException("The decode parameters cannot be verified.");
        }

        int predictor = Parameter(dictionary, "Predictor", 1, 15);
        if (predictor == 1)
        {
            return (1, 0);
        }

        long bitsPerRow = (long)Parameter(dictionary, "Colors", 1, 32)
            * Parameter(dictionary, "BitsPerComponent", 8, 16)
            * Parameter(dictionary, "Columns", 1, 1 << 20);
        long row = (bitsPerRow + 7) / 8;

        return predictor == 2 || predictor >= 10
            ? (predictor, row)
            : throw new InvalidDataException("The predictor data is incomplete or unsupported.");
    }

    private static int Parameter(DictionaryToken dictionary, string name, int fallback, int maximum)
    {
        if (!dictionary.TryGet(NameToken.Create(name), out IToken token))
        {
            return fallback;
        }

        return token is NumericToken { Int: >= 1 } number && number.Int <= maximum
            ? number.Int
            : throw new InvalidDataException("The decode parameters are invalid.");
    }

    private sealed class CompressedInput(Memory<byte> input) : Stream
    {
        private int position;

        public bool ReadPastEnd { get; private set; }

        public override bool CanRead => true;

        public override bool CanSeek => false;

        public override bool CanWrite => false;

        public override long Length => throw new NotSupportedException();

        public override long Position
        {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }

        public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));

        public override int Read(Span<byte> buffer)
        {
            int count = Math.Min(buffer.Length, input.Length - position);
            input.Span.Slice(position, count).CopyTo(buffer);
            position += count;
            ReadPastEnd |= count == 0 && buffer.Length != 0;
            return count;
        }

        public override void Flush()
        {
        }

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}
