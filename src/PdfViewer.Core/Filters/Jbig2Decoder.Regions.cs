using System.Numerics;

namespace PdfViewer.Core.Filters;

internal sealed partial class Jbig2Decoder
{
    /// <summary>Contexts of the arithmetic integer decoding procedures (annex A).</summary>
    private sealed class IntegerContexts(int symbolCodeLength)
    {
        private static byte[] New() => new byte[512];

        public readonly byte[] DeltaT = New(), FirstS = New(), DeltaS = New(), CurrentT = New(), RefinementFlag = New();
        public readonly byte[] RefinementWidth = New(), RefinementHeight = New(), RefinementX = New(), RefinementY = New();
        public readonly byte[] DeltaHeight = New(), DeltaWidth = New(), ExportRun = New(), AggregateCount = New();
        public readonly byte[] SymbolId = new byte[1 << symbolCodeLength];
        public readonly int SymbolCodeLength = symbolCodeLength;
    }

    // ------------------------------------------------------------------ integers (annex A)

    /// <summary>Decodes an integer (A.2); returns false for the out-of-band value.</summary>
    private static bool DecodeInteger(MqDecoder mq, byte[] contexts, out int value)
    {
        if (mq.IsExhausted) throw new Jbig2Exception("Unexpected end of arithmetic coded data");
        int prev = 1;
        int Bit()
        {
            int bit = mq.DecodeBit(ref contexts[prev]);
            prev = prev < 256 ? (prev << 1) | bit : ((((prev << 1) | bit) & 511) | 256);
            return bit;
        }

        int sign = Bit();
        var (bits, offset) =
            Bit() == 0 ? (2, 0) :
            Bit() == 0 ? (4, 4) :
            Bit() == 0 ? (6, 20) :
            Bit() == 0 ? (8, 84) :
            Bit() == 0 ? (12, 340) : (32, 4436);
        int magnitude = 0;
        for (int i = 0; i < bits; i++) magnitude = (magnitude << 1) | Bit();
        magnitude += offset;
        value = sign == 0 ? magnitude : -magnitude;
        return sign == 0 || magnitude != 0;
    }

    private static int DecodeInteger(MqDecoder mq, byte[] contexts) =>
        DecodeInteger(mq, contexts, out int value) ? value : throw new Jbig2Exception("Unexpected out-of-band value");

    /// <summary>Decodes a symbol ID (A.3).</summary>
    private static int DecodeSymbolId(MqDecoder mq, IntegerContexts contexts)
    {
        if (mq.IsExhausted) throw new Jbig2Exception("Unexpected end of arithmetic coded data");
        int prev = 1;
        for (int i = 0; i < contexts.SymbolCodeLength; i++) prev = (prev << 1) | mq.DecodeBit(ref contexts.SymbolId[prev]);
        return prev - (1 << contexts.SymbolCodeLength);
    }

    /// <summary>Number of bits needed to tell <paramref name="count"/> values apart: ceil(log2(count)).</summary>
    private static int CodeLength(long count) => count <= 1 ? 0 : 64 - BitOperations.LeadingZeroCount((ulong)(count - 1));

    // ------------------------------------------------------------------ generic regions (6.2)

    /// <summary>
    /// Describes a generic region template: the context consists of the pixels of the rows y-2, y-1 and y (Bits2, Bits1,
    /// Bits0 pixels, the upper rows ending Right2 / Right1 pixels right of the current one) from high to low order.
    /// Adaptive pixels are part of these runs as long as they are at their nominal position.
    /// </summary>
    private sealed record GenericTemplate(int Bits2, int Right2, int Bits1, int Right1, int Bits0, int[] AdaptiveBits, sbyte[] Nominal, int TypicalContext)
    {
        public int ContextSize => 1 << (Bits2 + Bits1 + Bits0);
    }

    private static readonly GenericTemplate[] GenericTemplates =
    [
        new(5, 2, 7, 3, 4, [4, 10, 11, 15], [3, -1, -3, -1, 2, -2, -2, -2], 0x9B25),
        new(4, 2, 6, 3, 3, [3], [3, -1], 0x0795),
        new(3, 1, 5, 2, 2, [2], [2, -1], 0x00E5),
        new(0, -1, 6, 2, 4, [4], [2, -1], 0x0195),
    ];

    private static Jbig2Bitmap DecodeGenericBitmap(Jbig2Bitmap bitmap, MqDecoder mq, byte[] contexts, int templateIndex, bool typicalPrediction,
        sbyte[] adaptive, Jbig2Bitmap? skip = null)
    {
        var template = GenericTemplates[templateIndex];
        int width = bitmap.Width;
        var data = bitmap.Data;
        int right2 = template.Right2, right1 = template.Right1;
        int shift1 = template.Bits0, shift2 = template.Bits0 + template.Bits1;
        int mask2 = (1 << template.Bits2) - 1, mask1 = (1 << template.Bits1) - 1, mask0 = (1 << template.Bits0) - 1;

        // Only adaptive pixels away from their nominal position need separate lookups.
        var moved = new List<(int Bit, int X, int Y)>();
        int fixedMask = -1;
        for (int i = 0; i < template.AdaptiveBits.Length; i++)
        {
            if (adaptive[2 * i] == template.Nominal[2 * i] && adaptive[2 * i + 1] == template.Nominal[2 * i + 1]) continue;
            moved.Add((template.AdaptiveBits[i], adaptive[2 * i], adaptive[2 * i + 1]));
            fixedMask &= ~(1 << template.AdaptiveBits[i]);
        }
        var movedPixels = moved.ToArray();

        // The rows above, padded so that the look-ahead needs no bounds checks.
        var above2 = new byte[width + 5];
        var above1 = new byte[width + 5];
        bool typical = false;
        for (int y = 0; y < bitmap.Height; y++)
        {
            var row = data.AsSpan(y * width, width);
            if (typicalPrediction)
            {
                typical ^= mq.DecodeBit(ref contexts[template.TypicalContext]) != 0;
                if (typical)
                {
                    above1.AsSpan(0, width).CopyTo(row);
                    above1.CopyTo(above2, 0);
                    continue;
                }
            }
            int line2 = 0, line1 = 0, line0 = 0;
            for (int i = 0; i <= right2; i++) line2 = (line2 << 1) | above2[i];
            for (int i = 0; i <= right1; i++) line1 = (line1 << 1) | above1[i];
            for (int x = 0; x < row.Length; x++)
            {
                int bit = 0;
                if (skip is null || skip.Data[y * width + x] == 0)
                {
                    int context = ((line2 & mask2) << shift2) | ((line1 & mask1) << shift1) | (line0 & mask0);
                    if (movedPixels.Length > 0)
                    {
                        context &= fixedMask;
                        foreach (var (position, dx, dy) in movedPixels) context |= bitmap.GetPixel(x + dx, y + dy) << position;
                    }
                    bit = mq.DecodeBit(ref contexts[context]);
                    row[x] = (byte)bit;
                }
                line2 = (line2 << 1) | above2[x + right2 + 1];
                line1 = (line1 << 1) | above1[x + right1 + 1];
                line0 = (line0 << 1) | bit;
            }
            (above2, above1) = (above1, above2);
            row.CopyTo(above1);
        }
        return bitmap;
    }

    private Jbig2Bitmap DecodeGenericRegion(Segment segment, RegionInfo info, int pos)
    {
        var data = segment.Data;
        int flags = data[pos++];
        int template = (flags >> 1) & 3;
        if ((flags & 1) != 0)
        {
            var mmrBitmap = CreateBitmap(info.Width, info.Height);
            CcittFaxDecoder.DecodeMmr(data, pos, segment.End, info.Width, info.Height, mmrBitmap.Data);
            return mmrBitmap;
        }
        if ((flags & 0x10) != 0) throw new Jbig2Exception("Extended reference templates are not supported");
        var adaptive = ReadAdaptivePixels(data, ref pos, template == 0 ? 4 : 1);
        return DecodeGenericBitmap(CreateBitmap(info.Width, info.Height), new MqDecoder(data, pos, segment.End),
            new byte[GenericTemplates[template].ContextSize], template, (flags & 8) != 0, adaptive);
    }

    // ------------------------------------------------------------------ generic refinement regions (6.3)

    private static readonly sbyte[] NominalRefinementPixels = [-1, -1, -1, -1];

    private const int RefinementContextSize = 1 << 13;

    /// <summary>Decodes <paramref name="bitmap"/> as a refinement of <paramref name="reference"/> shifted by (dx, dy).</summary>
    private static Jbig2Bitmap DecodeRefinementBitmap(Jbig2Bitmap bitmap, MqDecoder mq, byte[] contexts, int template, Jbig2Bitmap reference,
        int dx, int dy, bool typicalPrediction, sbyte[] adaptive)
    {
        bool typical = false;
        for (int y = 0; y < bitmap.Height; y++)
        {
            if (typicalPrediction) typical ^= mq.DecodeBit(ref contexts[template == 0 ? 0x100 : 0x80]) != 0;
            var row = bitmap.Row(y);
            int ry = y - dy;
            for (int x = 0; x < row.Length; x++)
            {
                int rx = x - dx;
                // The 3x3 neighborhood in the reference bitmap, top left pixel in bit 8.
                int near = (reference.GetPixel(rx - 1, ry - 1) << 8) | (reference.GetPixel(rx, ry - 1) << 7) | (reference.GetPixel(rx + 1, ry - 1) << 6) |
                           (reference.GetPixel(rx - 1, ry) << 5) | (reference.GetPixel(rx, ry) << 4) | (reference.GetPixel(rx + 1, ry) << 3) |
                           (reference.GetPixel(rx - 1, ry + 1) << 2) | (reference.GetPixel(rx, ry + 1) << 1) | reference.GetPixel(rx + 1, ry + 1);
                if (typical && near is 0 or 0x1FF)
                {
                    row[x] = (byte)(near & 1);
                    continue;
                }
                int context = bitmap.GetPixel(x - 1, y) | (bitmap.GetPixel(x + 1, y - 1) << 1) | (bitmap.GetPixel(x, y - 1) << 2);
                if (template == 0)
                {
                    // Everything but the top left pixel, which is replaced by an adaptive one.
                    context |= (bitmap.GetPixel(x + adaptive[0], y + adaptive[1]) << 3) | ((near & 0xFF) << 4) |
                               (reference.GetPixel(rx + adaptive[2], ry + adaptive[3]) << 12);
                }
                else
                {
                    context |= (bitmap.GetPixel(x - 1, y - 1) << 3) | ((near & 3) << 4) | (((near >> 3) & 7) << 6) | (((near >> 7) & 1) << 9);
                }
                row[x] = (byte)mq.DecodeBit(ref contexts[context]);
            }
        }
        return bitmap;
    }

    private Jbig2Bitmap DecodeRefinementRegion(Segment segment, RegionInfo info, int pos)
    {
        var data = segment.Data;
        int flags = data[pos++];
        int template = flags & 1;
        var adaptive = template == 0 ? ReadAdaptivePixels(data, ref pos, 2) : NominalRefinementPixels;
        var reference = ReferredSegments(segment).FirstOrDefault(s => s.Bitmap is not null)?.Bitmap;
        if (reference is null)
        {
            // Without a referred region the page content at the location of the region is refined.
            if (_page is null) throw new Jbig2Exception("Missing reference bitmap");
            CheckSize(info.Width, info.Height);
            reference = _page.Extract(info.X, info.Y, info.Width, info.Height);
        }
        return DecodeRefinementBitmap(CreateBitmap(info.Width, info.Height), new MqDecoder(data, pos, segment.End),
            new byte[RefinementContextSize], template, reference, 0, 0, (flags & 2) != 0, adaptive);
    }

    // ------------------------------------------------------------------ text regions (6.4)

    private sealed class HuffmanTextTables
    {
        public required Jbig2HuffmanTable FirstS, DeltaS, DeltaT, RefinementWidth, RefinementHeight, RefinementX, RefinementY, RefinementSize;

        /// <summary>Symbol ID codes; null for plain binary codes of <see cref="SymbolCodeLength"/> bits.</summary>
        public Jbig2HuffmanTable? SymbolId;
        public int SymbolCodeLength;
    }

    private sealed class TextRegionParameters
    {
        /// <summary>True for the text regions that build aggregate symbols inside of a symbol dictionary.</summary>
        public bool IsAggregate;
        public bool Refinement, Transposed;
        public int LogStripSize;
        public bool CornerIsRight, CornerIsBottom;
        public Jbig2Operator Operator;
        public int DeltaSOffset;
        public int RefinementTemplate;
        public sbyte[] RefinementPixels = NominalRefinementPixels;
        public required byte[] RefinementContexts;
        public uint InstanceCount;
        public required IReadOnlyList<Jbig2Bitmap> Symbols;

        // Exactly one of the two sources is set.
        public (MqDecoder Decoder, IntegerContexts Contexts)? Arithmetic;
        public (Jbig2BitReader Reader, HuffmanTextTables Tables)? Huffman;
    }

    private Jbig2Bitmap DecodeTextBitmap(Jbig2Bitmap bitmap, TextRegionParameters p)
    {
        var (mq, contexts) = p.Arithmetic ?? default;
        var (reader, tables) = p.Huffman ?? default;
        bool huffman = p.Huffman is not null;

        int stripSize = 1 << p.LogStripSize;
        long stripT = -(long)stripSize * (huffman ? tables.DeltaT.Decode(reader) : DecodeInteger(mq, contexts.DeltaT));
        long firstS = 0;
        uint count = 0;
        while (count < p.InstanceCount)
        {
            stripT += (long)stripSize * (huffman ? tables.DeltaT.Decode(reader) : DecodeInteger(mq, contexts.DeltaT));
            firstS += huffman ? tables.FirstS.Decode(reader) : DecodeInteger(mq, contexts.FirstS);
            long currentS = firstS;
            while (true)
            {
                count++;
                int currentT = stripSize == 1 ? 0 : huffman ? (int)reader.ReadBits(p.LogStripSize) : DecodeInteger(mq, contexts.CurrentT);
                long t = stripT + currentT;
                int id = !huffman ? DecodeSymbolId(mq, contexts) : tables.SymbolId?.Decode(reader) ?? (int)reader.ReadBits(tables.SymbolCodeLength);
                if (id >= p.Symbols.Count) throw new Jbig2Exception("Invalid symbol ID");
                var symbol = p.Symbols[id];
                if (p.Refinement && (huffman ? reader.ReadBit() : DecodeInteger(mq, contexts.RefinementFlag)) != 0)
                    symbol = DecodeRefinedInstance(symbol, p);

                // Position of the instance (6.4.5, steps 3c vi to x): S runs along the text, T across the lines.
                int advance = (p.Transposed ? symbol.Height : symbol.Width) - 1;
                bool advanceBefore = p.Transposed ? p.CornerIsBottom : p.CornerIsRight;
                if (advanceBefore) currentS += advance;
                long x = p.Transposed ? t : currentS, y = p.Transposed ? currentS : t;
                if (p.CornerIsRight) x -= symbol.Width - 1;
                if (p.CornerIsBottom) y -= symbol.Height - 1;
                Charge((long)symbol.Width * symbol.Height);
                bitmap.Compose(symbol, x, y, p.Operator);
                if (!advanceBefore) currentS += advance;

                // The last strip ends with an out-of-band value as well, but that only matters if other data follows.
                if (count >= p.InstanceCount && !p.IsAggregate) return bitmap;
                bool more = huffman ? tables.DeltaS.Decode(reader, out int deltaS) : DecodeInteger(mq, contexts.DeltaS, out deltaS);
                if (!more) break;
                if (count >= p.InstanceCount) throw new Jbig2Exception("Too many symbol instances");
                currentS += deltaS + p.DeltaSOffset;
            }
        }
        return bitmap;
    }

    /// <summary>Decodes a symbol instance bitmap that refines a dictionary symbol (6.4.11).</summary>
    private Jbig2Bitmap DecodeRefinedInstance(Jbig2Bitmap symbol, TextRegionParameters p)
    {
        int dw, dh, dx, dy;
        if (p.Huffman is var (reader, tables))
        {
            dw = tables.RefinementWidth.Decode(reader);
            dh = tables.RefinementHeight.Decode(reader);
            dx = tables.RefinementX.Decode(reader);
            dy = tables.RefinementY.Decode(reader);
            int size = tables.RefinementSize.Decode(reader);
            var refined = CreateBitmap(checked(symbol.Width + dw), checked(symbol.Height + dh));
            return DecodeRefinementInHuffmanData(refined, reader, size, p.RefinementContexts, p.RefinementTemplate, symbol,
                (dw >> 1) + dx, (dh >> 1) + dy, p.RefinementPixels);
        }
        var (mq, contexts) = p.Arithmetic!.Value;
        dw = DecodeInteger(mq, contexts.RefinementWidth);
        dh = DecodeInteger(mq, contexts.RefinementHeight);
        dx = DecodeInteger(mq, contexts.RefinementX);
        dy = DecodeInteger(mq, contexts.RefinementY);
        return DecodeRefinementBitmap(CreateBitmap(checked(symbol.Width + dw), checked(symbol.Height + dh)), mq, p.RefinementContexts, p.RefinementTemplate,
            symbol, (dw >> 1) + dx, (dh >> 1) + dy, false, p.RefinementPixels);
    }

    /// <summary>Decodes arithmetic coded refinement data of the given size between Huffman codes. The contexts are kept across calls.</summary>
    private static Jbig2Bitmap DecodeRefinementInHuffmanData(Jbig2Bitmap bitmap, Jbig2BitReader reader, int size, byte[] contexts, int template,
        Jbig2Bitmap reference, int dx, int dy, sbyte[] adaptive)
    {
        reader.Align();
        int start = reader.Position;
        reader.Skip(size);
        return DecodeRefinementBitmap(bitmap, new MqDecoder(reader.Data, start, start + size), contexts, template, reference, dx, dy, false, adaptive);
    }

    private Jbig2Bitmap DecodeTextRegion(Segment segment, RegionInfo info, int pos)
    {
        var data = segment.Data;
        int flags = ReadUInt16(data, ref pos);
        bool huffman = (flags & 1) != 0, refinement = (flags & 2) != 0;
        int huffmanFlags = huffman ? ReadUInt16(data, ref pos) : 0;
        int corner = (flags >> 4) & 3; // bottom left, top left, bottom right, top right
        int template = (flags >> 15) & 1;
        var refinementPixels = refinement && template == 0 ? ReadAdaptivePixels(data, ref pos, 2) : NominalRefinementPixels;
        uint instances = ReadUInt32(data, ref pos);
        var symbols = ReferredSegments(segment).SelectMany(s => s.Symbols ?? []).ToArray();
        var parameters = new TextRegionParameters
        {
            Refinement = refinement,
            Transposed = (flags & 0x40) != 0,
            LogStripSize = (flags >> 2) & 3,
            CornerIsRight = corner >= 2,
            CornerIsBottom = (corner & 1) == 0,
            Operator = (Jbig2Operator)((flags >> 7) & 3),
            DeltaSOffset = ((flags >> 10) & 0x1F) << 27 >> 27,
            RefinementTemplate = template,
            RefinementPixels = refinementPixels,
            RefinementContexts = new byte[RefinementContextSize],
            InstanceCount = instances,
            Symbols = symbols,
        };
        if (huffman)
        {
            var custom = new CustomTables(ReferredSegments(segment));
            var tables = new HuffmanTextTables
            {
                FirstS = custom.Select(huffmanFlags & 3, 6, 7),
                DeltaS = custom.Select((huffmanFlags >> 2) & 3, 8, 9, 10),
                DeltaT = custom.Select((huffmanFlags >> 4) & 3, 11, 12, 13),
                RefinementWidth = custom.Select((huffmanFlags >> 6) & 3, 14, 15),
                RefinementHeight = custom.Select((huffmanFlags >> 8) & 3, 14, 15),
                RefinementX = custom.Select((huffmanFlags >> 10) & 3, 14, 15),
                RefinementY = custom.Select((huffmanFlags >> 12) & 3, 14, 15),
                RefinementSize = custom.Select(((huffmanFlags >> 14) & 1) * 3, 1),
            };
            var reader = new Jbig2BitReader(data, pos, segment.End);
            tables.SymbolId = ReadSymbolIdTable(reader, symbols.Length);
            parameters.Huffman = (reader, tables);
        }
        else
        {
            parameters.Arithmetic = (new MqDecoder(data, pos, segment.End), new IntegerContexts(CodeLength(symbols.Length)));
        }
        var bitmap = CreateBitmap(info.Width, info.Height);
        if ((flags & 0x200) != 0) bitmap.Data.AsSpan().Fill(1);
        return DecodeTextBitmap(bitmap, parameters);
    }

    /// <summary>Reads the run-length coded code lengths of the symbol IDs (7.4.3.1.7).</summary>
    private static Jbig2HuffmanTable ReadSymbolIdTable(Jbig2BitReader reader, int symbolCount)
    {
        var runCodes = new Jbig2HuffmanTable.Line[35];
        for (int i = 0; i < runCodes.Length; i++) runCodes[i] = new Jbig2HuffmanTable.Line(i, (int)reader.ReadBits(4), 0);
        var runCodeTable = new Jbig2HuffmanTable(runCodes);
        var lines = new Jbig2HuffmanTable.Line[symbolCount];
        for (int i = 0; i < symbolCount;)
        {
            int code = runCodeTable.Decode(reader);
            if (code < 32)
            {
                lines[i] = new Jbig2HuffmanTable.Line(i, code, 0);
                i++;
                continue;
            }
            int length = 0, repeat;
            if (code == 32)
            {
                if (i == 0) throw new Jbig2Exception("Invalid symbol ID code lengths");
                length = lines[i - 1].Length;
                repeat = (int)reader.ReadBits(2) + 3;
            }
            else
            {
                repeat = code == 33 ? (int)reader.ReadBits(3) + 3 : (int)reader.ReadBits(7) + 11;
            }
            for (int end = Math.Min(symbolCount, i + repeat); i < end; i++) lines[i] = new Jbig2HuffmanTable.Line(i, length, 0);
        }
        reader.Align();
        return new Jbig2HuffmanTable(lines);
    }

    /// <summary>Resolves Huffman table selections; user supplied tables are used in the order in which they are referred to.</summary>
    private sealed class CustomTables(IEnumerable<Segment> referred)
    {
        private readonly Queue<Jbig2HuffmanTable> _tables = new(referred.Where(s => s.Table is not null).Select(s => s.Table!));

        /// <summary>Selection 3 means "user supplied", smaller values select one of the given standard tables.</summary>
        public Jbig2HuffmanTable Select(int selection, params ReadOnlySpan<int> standard)
        {
            if (selection < standard.Length) return Jbig2HuffmanTable.Standard(standard[selection]);
            return selection == 3 && _tables.TryDequeue(out var table) ? table : throw new Jbig2Exception("Missing Huffman table");
        }
    }

    // ------------------------------------------------------------------ symbol dictionaries (6.5, 7.4.2)

    private void DecodeSymbolDictionary(Segment segment)
    {
        var data = segment.Data;
        int pos = segment.Start;
        int flags = ReadUInt16(data, ref pos);
        bool huffman = (flags & 1) != 0, aggregate = (flags & 2) != 0;
        int template = (flags >> 10) & 3, refinementTemplate = (flags >> 12) & 1;
        var adaptive = huffman ? [] : ReadAdaptivePixels(data, ref pos, template == 0 ? 4 : 1);
        var refinementPixels = aggregate && refinementTemplate == 0 ? ReadAdaptivePixels(data, ref pos, 2) : NominalRefinementPixels;
        uint exportedCount = ReadUInt32(data, ref pos), newCount = ReadUInt32(data, ref pos);

        // Input symbols followed by the new ones, the numbering used by symbol IDs and export flags.
        var symbols = ReferredSegments(segment).SelectMany(s => s.Symbols ?? []).ToList();
        int inputCount = symbols.Count;
        long totalCount = inputCount + (long)newCount;
        int codeLength = CodeLength(totalCount);
        if (huffman) codeLength = Math.Max(1, codeLength);
        if (codeLength > 24) throw new Jbig2Exception("Too many symbols");

        var genericContexts = new byte[GenericTemplates[template].ContextSize];
        var refinementContexts = new byte[RefinementContextSize];
        if ((flags & 0x100) != 0 && ReferredSegments(segment).LastOrDefault(s => s.GenericContexts is not null) is { } previous)
        {
            // Continue with the statistics retained by the last referred dictionary.
            if (previous.GenericContexts!.Length == genericContexts.Length) previous.GenericContexts.CopyTo(genericContexts, 0);
            previous.RefinementContexts!.CopyTo(refinementContexts, 0);
        }

        var mq = huffman ? null : new MqDecoder(data, pos, segment.End);
        var contexts = new IntegerContexts(codeLength);
        var reader = new Jbig2BitReader(data, pos, segment.End);
        var custom = new CustomTables(ReferredSegments(segment));
        var heightTable = huffman ? custom.Select((flags >> 2) & 3, 4, 5) : null;
        var widthTable = huffman ? custom.Select((flags >> 4) & 3, 2, 3) : null;
        var sizeTable = huffman ? custom.Select(((flags >> 6) & 1) * 3, 1) : null;
        var aggregateTable = huffman ? custom.Select(((flags >> 7) & 1) * 3, 1) : null;

        var aggregateText = !aggregate ? null : new TextRegionParameters
        {
            // Table 17: parameters of the text regions that build aggregate symbols.
            IsAggregate = true,
            Refinement = true,
            Operator = Jbig2Operator.Or,
            RefinementTemplate = refinementTemplate,
            RefinementPixels = refinementPixels,
            RefinementContexts = refinementContexts,
            Symbols = symbols,
            Arithmetic = huffman ? null : (mq!, contexts),
            Huffman = !huffman ? null : (reader, new HuffmanTextTables
            {
                FirstS = Jbig2HuffmanTable.Standard(6),
                DeltaS = Jbig2HuffmanTable.Standard(8),
                DeltaT = Jbig2HuffmanTable.Standard(11),
                RefinementWidth = Jbig2HuffmanTable.Standard(15),
                RefinementHeight = Jbig2HuffmanTable.Standard(15),
                RefinementX = Jbig2HuffmanTable.Standard(15),
                RefinementY = Jbig2HuffmanTable.Standard(15),
                RefinementSize = Jbig2HuffmanTable.Standard(1),
                SymbolCodeLength = codeLength,
            }),
        };

        int height = 0;
        while (symbols.Count < totalCount)
        {
            // One height class: symbols of the same height with increasing width.
            height = checked(height + (huffman ? heightTable!.Decode(reader) : DecodeInteger(mq!, contexts.DeltaHeight)));
            int width = 0, totalWidth = 0;
            var classWidths = new List<int>();
            while (huffman ? widthTable!.Decode(reader, out int deltaWidth) : DecodeInteger(mq!, contexts.DeltaWidth, out deltaWidth))
            {
                if (symbols.Count + classWidths.Count >= totalCount) throw new Jbig2Exception("Too many symbols in dictionary");
                width = checked(width + deltaWidth);
                if (width < 0 || height < 0) throw new Jbig2Exception("Invalid symbol size");
                if (aggregateText is not null)
                {
                    symbols.Add(DecodeAggregateSymbol(CreateBitmap(width, height), aggregateText, aggregateTable));
                }
                else if (huffman)
                {
                    totalWidth = checked(totalWidth + width);
                    classWidths.Add(width);
                }
                else
                {
                    symbols.Add(DecodeGenericBitmap(CreateBitmap(width, height), mq!, genericContexts, template, false, adaptive));
                }
            }
            if (classWidths.Count > 0)
            {
                // Huffman coded dictionaries store one collective bitmap per height class.
                var collective = ReadCollectiveBitmap(CreateBitmap(totalWidth, height), reader, sizeTable!.Decode(reader));
                int x = 0;
                foreach (int symbolWidth in classWidths)
                {
                    symbols.Add(collective.Extract(x, 0, symbolWidth, height));
                    x += symbolWidth;
                }
            }
        }

        // Export flags (6.5.10): alternating runs of symbols that are not exported / exported.
        var exported = new List<Jbig2Bitmap>();
        var exportTable = Jbig2HuffmanTable.Standard(1);
        bool export = false;
        for (int i = 0, zeroRuns = 0; i < symbols.Count; export = !export)
        {
            int run = huffman ? exportTable.Decode(reader) : DecodeInteger(mq!, contexts.ExportRun);
            if (run < 0 || run > symbols.Count - i || (run == 0 && ++zeroRuns > 4)) throw new Jbig2Exception("Invalid export flags");
            if (export) exported.AddRange(symbols.GetRange(i, run));
            i += run;
        }
        if (exported.Count != exportedCount) throw new Jbig2Exception("Invalid number of exported symbols");
        segment.Symbols = [.. exported];
        if ((flags & 0x200) != 0)
        {
            segment.GenericContexts = genericContexts;
            segment.RefinementContexts = refinementContexts;
        }
    }

    /// <summary>Decodes a symbol that refines or combines other symbols (6.5.8.2).</summary>
    private Jbig2Bitmap DecodeAggregateSymbol(Jbig2Bitmap bitmap, TextRegionParameters p, Jbig2HuffmanTable? countTable)
    {
        int instances = p.Huffman is { } h ? countTable!.Decode(h.Reader) : DecodeInteger(p.Arithmetic!.Value.Decoder, p.Arithmetic.Value.Contexts.AggregateCount);
        if (instances != 1)
        {
            p.InstanceCount = (uint)Math.Max(0, instances);
            return DecodeTextBitmap(bitmap, p);
        }
        int id, dx, dy;
        if (p.Huffman is var (reader, tables))
        {
            id = (int)reader.ReadBits(tables.SymbolCodeLength);
            dx = tables.RefinementX.Decode(reader);
            dy = tables.RefinementY.Decode(reader);
            int size = tables.RefinementSize.Decode(reader);
            if (id >= p.Symbols.Count) throw new Jbig2Exception("Invalid symbol ID");
            return DecodeRefinementInHuffmanData(bitmap, reader, size, p.RefinementContexts, p.RefinementTemplate, p.Symbols[id], dx, dy, p.RefinementPixels);
        }
        var (mq, contexts) = p.Arithmetic!.Value;
        id = DecodeSymbolId(mq, contexts);
        dx = DecodeInteger(mq, contexts.RefinementX);
        dy = DecodeInteger(mq, contexts.RefinementY);
        if (id >= p.Symbols.Count) throw new Jbig2Exception("Invalid symbol ID");
        return DecodeRefinementBitmap(bitmap, mq, p.RefinementContexts, p.RefinementTemplate, p.Symbols[id], dx, dy, false, p.RefinementPixels);
    }

    /// <summary>Reads the bitmap of a height class: MMR coded, or uncompressed if <paramref name="size"/> is 0 (6.5.9).</summary>
    private static Jbig2Bitmap ReadCollectiveBitmap(Jbig2Bitmap bitmap, Jbig2BitReader reader, int size)
    {
        reader.Align();
        int start = reader.Position;
        if (size != 0)
        {
            reader.Skip(size);
            CcittFaxDecoder.DecodeMmr(reader.Data, start, start + size, bitmap.Width, bitmap.Height, bitmap.Data);
            return bitmap;
        }
        for (int y = 0; y < bitmap.Height; y++)
        {
            var row = bitmap.Row(y);
            for (int x = 0; x < row.Length; x++) row[x] = (byte)reader.ReadBit();
            reader.Align();
        }
        return bitmap;
    }

    // ------------------------------------------------------------------ pattern dictionaries and halftone regions (6.6, 6.7)

    private void DecodePatternDictionary(Segment segment)
    {
        var data = segment.Data;
        int pos = segment.Start;
        int flags = data[pos++];
        int width = data[pos++], height = data[pos++];
        uint largestGray = ReadUInt32(data, ref pos);
        int template = (flags >> 1) & 3;
        if (width == 0 || height == 0 || largestGray > 0xFFFF) throw new Jbig2Exception("Invalid pattern dictionary");
        int count = (int)largestGray + 1;
        var collective = CreateBitmap(checked(count * width), height);
        if ((flags & 1) != 0)
        {
            CcittFaxDecoder.DecodeMmr(data, pos, segment.End, collective.Width, height, collective.Data);
        }
        else
        {
            sbyte[] adaptive = [(sbyte)-width, 0, -3, -1, 2, -2, -2, -2];
            DecodeGenericBitmap(collective, new MqDecoder(data, pos, segment.End), new byte[GenericTemplates[template].ContextSize], template, false, adaptive);
        }
        var patterns = new Jbig2Bitmap[count];
        for (int i = 0; i < count; i++) patterns[i] = collective.Extract(i * width, 0, width, height);
        segment.Patterns = patterns;
    }

    private Jbig2Bitmap DecodeHalftoneRegion(Segment segment, RegionInfo info, int pos)
    {
        var data = segment.Data;
        int flags = data[pos++];
        bool mmr = (flags & 1) != 0;
        int template = (flags >> 1) & 3;
        var op = (Jbig2Operator)Math.Min((flags >> 4) & 7, 4);
        int gridWidth = ReadInt32(data, ref pos), gridHeight = ReadInt32(data, ref pos);
        int gridX = ReadInt32(data, ref pos), gridY = ReadInt32(data, ref pos);
        int vectorX = ReadUInt16(data, ref pos), vectorY = ReadUInt16(data, ref pos);
        var patterns = ReferredSegments(segment).FirstOrDefault(s => s.Patterns is not null)?.Patterns ?? throw new Jbig2Exception("Missing pattern dictionary");
        int patternWidth = patterns[0].Width, patternHeight = patterns[0].Height;

        var bitmap = CreateBitmap(info.Width, info.Height);
        if ((flags & 0x80) != 0) bitmap.Data.AsSpan().Fill(1);
        (long X, long Y) Position(int column, int row) =>
            ((gridX + (long)row * vectorY + (long)column * vectorX) >> 8, (gridY + (long)row * vectorX - (long)column * vectorY) >> 8);

        Jbig2Bitmap? skip = null;
        if ((flags & 8) != 0)
        {
            // Grid cells whose pattern lies completely outside of the region are not coded.
            skip = CreateBitmap(gridWidth, gridHeight);
            for (int row = 0; row < gridHeight; row++)
            {
                for (int column = 0; column < gridWidth; column++)
                {
                    var (x, y) = Position(column, row);
                    if (x + patternWidth <= 0 || x >= info.Width || y + patternHeight <= 0 || y >= info.Height) skip.Data[row * gridWidth + column] = 1;
                }
            }
        }

        // Gray-scale image (annex C.5): Gray coded bit planes, most significant plane first.
        CheckSize(gridWidth, gridHeight);
        Charge((long)gridWidth * gridHeight);
        var gray = new int[gridWidth * gridHeight];
        var mq = mmr ? null : new MqDecoder(data, pos, segment.End);
        var contexts = new byte[GenericTemplates[template].ContextSize];
        sbyte[] adaptive = [(sbyte)(template <= 1 ? 3 : 2), -1, -3, -1, 2, -2, -2, -2];
        for (int plane = CodeLength(patterns.Length) - 1; plane >= 0; plane--)
        {
            var bits = CreateBitmap(gridWidth, gridHeight);
            if (mmr) pos += CcittFaxDecoder.DecodeMmr(data, pos, segment.End, gridWidth, gridHeight, bits.Data);
            else DecodeGenericBitmap(bits, mq!, contexts, template, false, adaptive, skip);
            for (int i = 0; i < gray.Length; i++) gray[i] = (gray[i] << 1) | (bits.Data[i] ^ (gray[i] & 1));
        }

        for (int row = 0; row < gridHeight; row++)
        {
            for (int column = 0; column < gridWidth; column++)
            {
                var (x, y) = Position(column, row);
                if (x + patternWidth <= 0 || x >= info.Width || y + patternHeight <= 0 || y >= info.Height) continue;
                Charge(patternWidth * patternHeight);
                bitmap.Compose(patterns[Math.Min(gray[row * gridWidth + column], patterns.Length - 1)], x, y, op);
            }
        }
        return bitmap;
    }
}
