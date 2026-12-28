using System.Buffers.Binary;

namespace PdfViewer.Core.Filters;

/// <summary>
/// JBIG2 decoder (ITU-T T.88 / ISO 14492) for JBIG2Decode streams. Implements all coding procedures: generic, refinement,
/// symbol/text and pattern/halftone regions, each with arithmetic, Huffman and MMR coding as far as the format allows it.
/// This part handles segments and the page; the region decoding procedures are in Jbig2Decoder.Regions.cs.
/// </summary>
internal sealed partial class Jbig2Decoder
{
    private const long MaxPagePixels = 120_000_000;
    private const int MaxDimension = 1 << 24;
    private const long MaxTotalPixels = 1_000_000_000;
    private const uint UnknownLength = 0xFFFFFFFF;
    private static readonly byte[] FileSignature = [0x97, 0x4A, 0x42, 0x32, 0x0D, 0x0A, 0x1A, 0x0A];

    private sealed class Segment
    {
        public uint Number;
        public int Type;
        public uint Page;
        public uint[] References = [];
        public byte[] Data = [];
        public int Start, End;

        // Decoded content that later segments can refer to.
        public Jbig2Bitmap? Bitmap;
        public Jbig2Bitmap[]? Symbols;
        public Jbig2Bitmap[]? Patterns;
        public Jbig2HuffmanTable? Table;
        public byte[]? GenericContexts, RefinementContexts;
    }

    private readonly record struct RegionInfo(int Width, int Height, int X, int Y, Jbig2Operator Operator);

    private readonly Dictionary<uint, Segment> _segments = [];
    private readonly int _fallbackWidth, _fallbackHeight;
    private Jbig2Bitmap? _page;
    private byte _defaultPixel;
    private bool _heightUnknown, _hasContent;
    private int _knownHeight;

    /// <summary>Limits the work and memory that damaged data can cause, see <see cref="Charge"/>.</summary>
    private long _pixelBudget = MaxTotalPixels;

    private Jbig2Decoder(int width, int height)
    {
        _fallbackWidth = width;
        _fallbackHeight = height;
        // Regular pages need a small multiple of their size: the page, its regions, and symbols or patterns.
        if (width > 0 && height > 0) _pixelBudget = Math.Min(MaxTotalPixels, 64_000_000 + 16L * width * height);
    }

    /// <summary>
    /// Decodes an embedded JBIG2 stream to rows of 1-bit samples (0 = black) of the given size, as JBIG2Decode does.
    /// </summary>
    public static byte[] Decode(byte[] data, byte[]? globals, int width, int height)
    {
        CheckSize(width, height);
        return DecodePage(data, globals, page: null, width, height).ToPackedSamples(width, height);
    }

    /// <summary>
    /// Decodes one page (the first one if <paramref name="page"/> is null) of an embedded stream or a standalone file.
    /// The size is only used for streams without a page information segment.
    /// </summary>
    internal static Jbig2Bitmap DecodePage(byte[] data, byte[]? globals, uint? page = null, int width = 0, int height = 0)
    {
        var decoder = new Jbig2Decoder(width, height);
        if (globals is not null)
        {
            foreach (var segment in ReadSegments(globals)) decoder.TryProcess(segment);
        }
        Jbig2Exception? error = null;
        foreach (var segment in ReadSegments(data))
        {
            if (page is not null && segment.Page != 0 && segment.Page != page) continue;
            const int pageInformation = 48, endOfPage = 49, endOfFile = 51;
            if (decoder._page is not null && segment.Type is pageInformation or endOfPage or endOfFile) break;
            error ??= decoder.TryProcess(segment);
        }
        // An empty page is only plausible if there was nothing to draw.
        if (error is not null && !decoder._hasContent) throw error;
        return decoder.FinishPage() ?? throw new Jbig2Exception("JBIG2 stream contains no page");
    }

    // ------------------------------------------------------------------ segment headers (7.2)

    private static List<Segment> ReadSegments(byte[] data)
    {
        var segments = new List<Segment>();
        int pos = 0;
        bool randomAccess = false;
        // Embedded streams must not have a file header, but some producers include it anyway.
        if (data.AsSpan().StartsWith(FileSignature) && data.Length > 9)
        {
            int flags = data[8];
            randomAccess = (flags & 1) == 0;
            pos = (flags & 2) == 0 ? 13 : 9;
        }
        while (pos < data.Length && TryReadHeader(data, ref pos, out var segment, out uint length))
        {
            segments.Add(segment);
            if (randomAccess)
            {
                segment.Start = (int)Math.Min(length, int.MaxValue); // resolved below
                if (segment.Type == 51) break;
            }
            else
            {
                SetData(segment, data, ref pos, length);
            }
        }
        if (randomAccess)
        {
            foreach (var segment in segments) SetData(segment, data, ref pos, (uint)segment.Start);
        }
        return segments;
    }

    private static void SetData(Segment segment, byte[] data, ref int pos, uint length)
    {
        segment.Data = data;
        segment.Start = pos;
        if (length == UnknownLength) length = (uint)FindEndOfGenericRegion(data, pos);
        segment.End = (int)Math.Min(data.Length, pos + (long)length);
        pos = segment.End;
    }

    private static bool TryReadHeader(byte[] data, ref int pos, out Segment segment, out uint length)
    {
        segment = new Segment();
        length = 0;
        try
        {
            segment.Number = ReadUInt32(data, ref pos);
            int flags = data[pos++];
            segment.Type = flags & 0x3F;
            uint referenceCount = (uint)(data[pos] >> 5);
            if (referenceCount == 7)
            {
                referenceCount = ReadUInt32(data, ref pos) & 0x1FFFFFFF;
                pos = checked(pos + (int)((referenceCount + 8) >> 3));
            }
            else
            {
                pos++;
            }
            int numberSize = segment.Number <= 256 ? 1 : segment.Number <= 65536 ? 2 : 4;
            if ((long)referenceCount * numberSize > data.Length - pos) return false;
            segment.References = new uint[referenceCount];
            for (int i = 0; i < segment.References.Length; i++)
            {
                uint number = 0;
                for (int k = 0; k < numberSize; k++) number = (number << 8) | data[pos++];
                segment.References[i] = number;
            }
            segment.Page = (flags & 0x40) != 0 ? ReadUInt32(data, ref pos) : data[pos++];
            length = ReadUInt32(data, ref pos);
            return true;
        }
        catch (Exception ex) when (ex is IndexOutOfRangeException or ArgumentOutOfRangeException or OverflowException)
        {
            return false; // truncated header: ignore the rest of the stream
        }
    }

    /// <summary>
    /// Length of an immediate generic region whose data length was not known when its header was written (7.2.7): the data
    /// ends with a two byte marker that depends on the coding, followed by the actual number of rows.
    /// </summary>
    private static int FindEndOfGenericRegion(byte[] data, int start)
    {
        const int regionInfoSize = 17;
        int flagsPos = start + regionInfoSize;
        if (flagsPos >= data.Length) return data.Length - start;
        bool mmr = (data[flagsPos] & 1) != 0;
        ReadOnlySpan<byte> marker = mmr ? [0x00, 0x00] : [0xFF, 0xAC];
        int index = data.AsSpan(flagsPos + 1).IndexOf(marker);
        return index < 0 ? data.Length - start : Math.Min(data.Length - start, regionInfoSize + 1 + index + 2 + 4);
    }

    private static uint ReadUInt32(byte[] data, ref int pos)
    {
        uint value = BinaryPrimitives.ReadUInt32BigEndian(data.AsSpan(pos));
        pos += 4;
        return value;
    }

    private static int ReadInt32(byte[] data, ref int pos) => (int)ReadUInt32(data, ref pos);

    private static int ReadUInt16(byte[] data, ref int pos)
    {
        int value = BinaryPrimitives.ReadUInt16BigEndian(data.AsSpan(pos));
        pos += 2;
        return value;
    }

    private static sbyte[] ReadAdaptivePixels(byte[] data, ref int pos, int count)
    {
        var pixels = new sbyte[count * 2];
        for (int i = 0; i < pixels.Length; i++) pixels[i] = (sbyte)data[pos++];
        return pixels;
    }

    // ------------------------------------------------------------------ segment dispatch (7.4)

    /// <summary>Processes a segment. A damaged segment is skipped so that the rest of the page stays visible.</summary>
    private Jbig2Exception? TryProcess(Segment segment)
    {
        try
        {
            Process(segment);
            return null;
        }
        catch (Jbig2Exception ex)
        {
            return ex;
        }
        catch (Exception ex) when (ex is IndexOutOfRangeException or ArgumentException or OverflowException or InvalidOperationException)
        {
            return new Jbig2Exception("Damaged JBIG2 segment", ex);
        }
    }

    private void Process(Segment segment)
    {
        switch (segment.Type)
        {
            case 0:
                DecodeSymbolDictionary(segment);
                break;
            case 4 or 6 or 7:
                Place(segment, 4, ReadRegionInfo(segment, out int textPos), info => DecodeTextRegion(segment, info, textPos));
                break;
            case 16:
                DecodePatternDictionary(segment);
                break;
            case 20 or 22 or 23:
                Place(segment, 20, ReadRegionInfo(segment, out int halftonePos), info => DecodeHalftoneRegion(segment, info, halftonePos));
                break;
            case 36 or 38 or 39:
                Place(segment, 36, ReadRegionInfo(segment, out int genericPos), info => DecodeGenericRegion(segment, info, genericPos));
                break;
            case 40 or 42 or 43:
                Place(segment, 40, ReadRegionInfo(segment, out int refinementPos), info => DecodeRefinementRegion(segment, info, refinementPos));
                break;
            case 48:
                ReadPageInformation(segment);
                break;
            case 50:
                int pos = segment.Start;
                EnsureHeight((int)Math.Min(ReadUInt32(segment.Data, ref pos), int.MaxValue - 1) + 1);
                break;
            case 53:
                segment.Table = Jbig2HuffmanTable.Parse(segment.Data, segment.Start, segment.End);
                break;
        }
        // Everything else (profiles, extensions, ...) does not influence the page content.
        _segments[segment.Number] = segment;
    }

    /// <summary>Decodes a region and either stores it for later reference (intermediate region) or draws it onto the page.</summary>
    private void Place(Segment segment, int intermediateType, RegionInfo info, Func<RegionInfo, Jbig2Bitmap> decode)
    {
        if (segment.Type == intermediateType)
        {
            segment.Bitmap = decode(info);
            return;
        }
        if (_page is null) CreatePage(_fallbackWidth, _fallbackHeight, 0);
        EnsureHeight((int)Math.Min((long)info.Y + info.Height, int.MaxValue));
        _page!.Compose(decode(info), info.X, info.Y, info.Operator);
        _hasContent = true;
    }

    private static RegionInfo ReadRegionInfo(Segment segment, out int pos)
    {
        pos = segment.Start;
        int width = ReadInt32(segment.Data, ref pos), height = ReadInt32(segment.Data, ref pos);
        int x = ReadInt32(segment.Data, ref pos), y = ReadInt32(segment.Data, ref pos);
        int op = segment.Data[pos++] & 7;
        if (pos > segment.End) throw new Jbig2Exception("Truncated region segment");
        return new RegionInfo(width, height, x, y, (Jbig2Operator)Math.Min(op, 4));
    }

    private IEnumerable<Segment> ReferredSegments(Segment segment)
    {
        foreach (uint number in segment.References)
            if (_segments.TryGetValue(number, out var referred)) yield return referred;
    }

    private static void CheckSize(int width, int height)
    {
        if (width is < 0 or > MaxDimension || height is < 0 or > MaxDimension || (long)width * height > MaxPagePixels) throw new Jbig2Exception("Invalid bitmap size");
    }

    private Jbig2Bitmap CreateBitmap(int width, int height)
    {
        CheckSize(width, height);
        Charge((long)width * height);
        return new Jbig2Bitmap(width, height);
    }

    /// <summary>Accounts for pixels that are decoded or drawn.</summary>
    private void Charge(long pixels)
    {
        _pixelBudget -= pixels;
        if (_pixelBudget < 0) throw new Jbig2Exception("JBIG2 stream is too complex");
    }

    // ------------------------------------------------------------------ page (7.4.8)

    private void ReadPageInformation(Segment segment)
    {
        int pos = segment.Start;
        int width = ReadInt32(segment.Data, ref pos);
        uint height = ReadUInt32(segment.Data, ref pos);
        pos += 8; // resolution
        int flags = segment.Data[pos++];
        int striping = ReadUInt16(segment.Data, ref pos);
        byte defaultPixel = (byte)((flags >> 2) & 1);
        if (height == 0xFFFFFFFF)
        {
            // The height results from the stripes; the page grows with them.
            CreatePage(width, striping & 0x7FFF, defaultPixel);
            _heightUnknown = true;
        }
        else
        {
            CreatePage(width, (int)Math.Min(height, int.MaxValue), defaultPixel);
        }
    }

    private void CreatePage(int width, int height, byte defaultPixel)
    {
        var page = CreateBitmap(width, height);
        if (defaultPixel != 0) page.Data.AsSpan().Fill(1);
        _page = page;
        _defaultPixel = defaultPixel;
    }

    private void EnsureHeight(int height)
    {
        if (!_heightUnknown || _page is null) return;
        _knownHeight = Math.Max(_knownHeight, height);
        if (height <= _page.Height) return;
        ResizePage(Math.Max(height, (int)Math.Min(_page.Height * 2L, MaxPagePixels / Math.Max(1, _page.Width))));
    }

    private void ResizePage(int height)
    {
        var old = _page!;
        CreatePage(old.Width, height, _defaultPixel);
        _page!.Compose(old, 0, 0, Jbig2Operator.Replace);
    }

    private Jbig2Bitmap? FinishPage()
    {
        if (_page is not null && _heightUnknown && _knownHeight > 0 && _knownHeight != _page.Height) ResizePage(_knownHeight);
        return _page;
    }
}
