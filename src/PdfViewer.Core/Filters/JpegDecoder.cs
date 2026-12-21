using PdfViewer.Core.Objects;

namespace PdfViewer.Core.Filters;

internal sealed class JpegException(string message) : Exception(message);

/// <summary>
/// Baseline + progressive JPEG decoder (DCTDecode). Port of pdf.js core/jpg.js (Apache-2.0), which is
/// derived from the jpgjs project. Returns component-interleaved 8-bit samples.
/// </summary>
internal static class JpegDecoder
{
    /// <summary>Decodes to interleaved components (YCbCr converted to RGB, YCCK to CMYK, as pdf.js does for PDF sources).</summary>
    public static byte[] DecodeComponents(byte[] data, PdfDictionary? parms, PdfDictionary? imageDict, out int width, out int height, out int components)
    {
        int colorTransform = parms?.Get(PdfName.ColorTransform) is PdfNumber ct && ct.IsInteger ? ct.IntValue : -1;
        int start = 0;
        for (int i = 0; i + 1 < data.Length; i++)
        {
            if (data[i] == 0xFF && data[i + 1] == 0xD8)
            {
                start = i;
                break;
            }
        }
        var bytes = start > 0 ? data.AsSpan(start).ToArray() : data;
        var image = new JpegImage(colorTransform);
        image.Parse(bytes);
        width = image.Width;
        height = image.Height;
        components = image.NumComponents;
        return image.GetData(width, height);
    }

    /// <summary>Reads only the frame header (dimensions and component count).</summary>
    public static bool TryReadInfo(byte[] data, out int width, out int height, out int components)
    {
        width = height = components = 0;
        int i = 0;
        while (i + 1 < data.Length && !(data[i] == 0xFF && data[i + 1] == 0xD8)) i++;
        i += 2;
        while (i + 3 < data.Length)
        {
            if (data[i] != 0xFF)
            {
                i++;
                continue;
            }
            int marker = data[i + 1];
            if (marker is 0xC0 or 0xC1 or 0xC2)
            {
                if (i + 9 >= data.Length) return false;
                height = (data[i + 5] << 8) | data[i + 6];
                width = (data[i + 7] << 8) | data[i + 8];
                components = data[i + 9];
                return true;
            }
            if (marker is 0xD8 or 0x01 or (>= 0xD0 and <= 0xD7) or 0xFF)
            {
                i += marker == 0xFF ? 1 : 2;
                continue;
            }
            int len = (data[i + 2] << 8) | data[i + 3];
            i += 2 + len;
        }
        return false;
    }
}

internal sealed class JpegImage(int colorTransform)
{
    private static readonly byte[] ZigZag =
    [
        0, 1, 8, 16, 9, 2, 3, 10, 17, 24, 32, 25, 18, 11, 4, 5, 12, 19, 26, 33, 40, 48, 41, 34, 27, 20, 13, 6, 7, 14, 21, 28,
        35, 42, 49, 56, 57, 50, 43, 36, 29, 22, 15, 23, 30, 37, 44, 51, 58, 59, 52, 45, 38, 31, 39, 46, 53, 60, 61, 54, 47, 55, 62, 63,
    ];

    private const int DctCos1 = 4017, DctSin1 = 799, DctCos3 = 3406, DctSin3 = 2276, DctCos6 = 1567, DctSin6 = 3784;
    private const int DctSqrt2 = 5793, DctSqrt1d2 = 2896;

    private sealed class Huffman
    {
        private readonly int[] _maxCode = new int[18];
        private readonly int[] _valPtr = new int[17];
        private readonly int[] _minCode = new int[17];
        private readonly byte[] _values;

        public Huffman(byte[] counts, byte[] values)
        {
            _values = values;
            int code = 0, k = 0;
            for (int len = 1; len <= 16; len++)
            {
                _valPtr[len] = k;
                _minCode[len] = code;
                code += counts[len - 1];
                k += counts[len - 1];
                _maxCode[len] = counts[len - 1] > 0 ? code - 1 : -1;
                code <<= 1;
            }
            _maxCode[17] = int.MaxValue;
        }

        public int Decode(ScanDecoder reader)
        {
            int code = 0;
            for (int len = 1; len <= 16; len++)
            {
                code = (code << 1) | reader.ReadBit();
                if (code <= _maxCode[len])
                {
                    int idx = _valPtr[len] + code - _minCode[len];
                    if ((uint)idx < (uint)_values.Length) return _values[idx];
                    break;
                }
            }
            throw new JpegException("invalid huffman sequence");
        }
    }

    private sealed class Component
    {
        public int H, V, QuantizationId, Index;
        public ushort[]? QuantizationTable;
        public short[] BlockData = [];
        public int BlocksPerLine, BlocksPerColumn;
        public Huffman? HuffmanDC, HuffmanAC;
        public int Pred;
        public byte[] Output = [];
        public double ScaleX, ScaleY;
    }

    private sealed class Frame
    {
        public bool Progressive;
        public int Precision, ScanLines, SamplesPerLine, MaxH, MaxV, McusPerLine, McusPerColumn;
        public readonly List<Component> Components = [];
        public readonly Dictionary<int, int> ComponentIds = [];
    }

    private sealed class DnlMarkerException(int scanLines) : Exception
    {
        public int ScanLines { get; } = scanLines;
    }

    private sealed class EoiMarkerException : Exception;

    private bool _adobe;
    private int _adobeTransformCode;
    private List<Component> _components = [];

    public int Width { get; private set; }
    public int Height { get; private set; }
    public int NumComponents => _components.Count;

    private static int ReadUint16(byte[] data, int offset) =>
        offset + 1 < data.Length ? (data[offset] << 8) | data[offset + 1] : 0;

    private static void PrepareComponents(Frame frame)
    {
        int mcusPerLine = (int)Math.Ceiling(frame.SamplesPerLine / 8.0 / frame.MaxH);
        int mcusPerColumn = (int)Math.Ceiling(frame.ScanLines / 8.0 / frame.MaxV);
        foreach (var c in frame.Components)
        {
            int blocksPerLine = (int)Math.Ceiling(Math.Ceiling(frame.SamplesPerLine / 8.0) * c.H / frame.MaxH);
            int blocksPerColumn = (int)Math.Ceiling(Math.Ceiling(frame.ScanLines / 8.0) * c.V / frame.MaxV);
            int blocksPerLineForMcu = mcusPerLine * c.H;
            int blocksPerColumnForMcu = mcusPerColumn * c.V;
            long size = 64L * blocksPerColumnForMcu * (blocksPerLineForMcu + 1);
            if (size > 512L * 1024 * 1024) throw new JpegException("JPEG too large");
            c.BlockData = new short[size];
            c.BlocksPerLine = blocksPerLine;
            c.BlocksPerColumn = blocksPerColumn;
        }
        frame.McusPerLine = mcusPerLine;
        frame.McusPerColumn = mcusPerColumn;
    }

    private static (int Marker, int Offset, bool Invalid)? FindNextFileMarker(byte[] data, int currentPos, int startPos)
    {
        int maxPos = data.Length - 1;
        int newPos = startPos < currentPos ? startPos : currentPos;
        if (currentPos >= maxPos) return null;
        int currentMarker = ReadUint16(data, currentPos);
        if (currentMarker >= 0xFFC0 && currentMarker <= 0xFFFE) return (currentMarker, currentPos, false);
        int newMarker = ReadUint16(data, newPos);
        while (!(newMarker >= 0xFFC0 && newMarker <= 0xFFFE))
        {
            if (++newPos >= maxPos) return null;
            newMarker = ReadUint16(data, newPos);
        }
        return (newMarker, newPos, true);
    }

    private static (int Start, int End) ReadDataBlock(byte[] data, int offset)
    {
        int length = ReadUint16(data, offset);
        offset += 2;
        int endOffset = offset + length - 2;
        var marker = FindNextFileMarker(data, endOffset, offset);
        if (marker is { Invalid: true }) endOffset = marker.Value.Offset;
        endOffset = Math.Clamp(endOffset, offset, data.Length);
        return (offset, endOffset);
    }

    public void Parse(byte[] data, int dnlScanLines = 0)
    {
        int offset = 0;
        Frame? frame = null;
        int resetInterval = 0;
        int numSosMarkers = 0;
        var quantizationTables = new ushort[16][];
        var huffmanDC = new Huffman[16];
        var huffmanAC = new Huffman[16];
        _adobe = false;

        int fileMarker = ReadUint16(data, offset);
        offset += 2;
        if (fileMarker != 0xFFD8) throw new JpegException("SOI not found");
        fileMarker = ReadUint16(data, offset);
        offset += 2;

        while (fileMarker != 0xFFD9)
        {
            if (offset > data.Length) break;
            bool stop = false;
            switch (fileMarker)
            {
                case >= 0xFFE0 and <= 0xFFEF:
                case 0xFFFE:
                {
                    var (s, e) = ReadDataBlock(data, offset);
                    offset = e;
                    if (fileMarker == 0xFFEE && e - s >= 12 && data[s] == 0x41 && data[s + 1] == 0x64 && data[s + 2] == 0x6F && data[s + 3] == 0x62 && data[s + 4] == 0x65)
                    {
                        _adobe = true;
                        _adobeTransformCode = data[s + 11];
                    }
                    break;
                }
                case 0xFFDB:
                {
                    int length = ReadUint16(data, offset);
                    offset += 2;
                    int end = length + offset - 2;
                    while (offset < end && offset < data.Length)
                    {
                        int spec = data[offset++];
                        var table = new ushort[64];
                        if (spec >> 4 == 0)
                        {
                            for (int j = 0; j < 64 && offset < data.Length; j++) table[ZigZag[j]] = data[offset++];
                        }
                        else if (spec >> 4 == 1)
                        {
                            for (int j = 0; j < 64; j++)
                            {
                                table[ZigZag[j]] = (ushort)ReadUint16(data, offset);
                                offset += 2;
                            }
                        }
                        else throw new JpegException("DQT - invalid table spec");
                        quantizationTables[spec & 15] = table;
                    }
                    break;
                }
                case 0xFFC0:
                case 0xFFC1:
                case 0xFFC2:
                {
                    if (frame is not null) throw new JpegException("Only single frame JPEGs supported");
                    offset += 2;
                    frame = new Frame { Progressive = fileMarker == 0xFFC2, Precision = data[offset++] };
                    int sofScanLines = ReadUint16(data, offset);
                    offset += 2;
                    frame.ScanLines = dnlScanLines > 0 ? dnlScanLines : sofScanLines;
                    frame.SamplesPerLine = ReadUint16(data, offset);
                    offset += 2;
                    int count = data[offset++];
                    int maxH = 0, maxV = 0;
                    for (int i = 0; i < count; i++)
                    {
                        int id = data[offset];
                        int h = data[offset + 1] >> 4, v = data[offset + 1] & 15;
                        maxH = Math.Max(maxH, h);
                        maxV = Math.Max(maxV, v);
                        frame.Components.Add(new Component { H = Math.Max(1, h), V = Math.Max(1, v), QuantizationId = data[offset + 2] & 15 });
                        frame.ComponentIds[id] = frame.Components.Count - 1;
                        offset += 3;
                    }
                    frame.MaxH = Math.Max(1, maxH);
                    frame.MaxV = Math.Max(1, maxV);
                    if (frame.SamplesPerLine <= 0 || frame.ScanLines <= 0) throw new JpegException("Invalid JPEG dimensions");
                    PrepareComponents(frame);
                    break;
                }
                case 0xFFC4:
                {
                    int length = ReadUint16(data, offset);
                    offset += 2;
                    for (int i = 2; i < length && offset < data.Length;)
                    {
                        int spec = data[offset++];
                        var counts = new byte[16];
                        int sum = 0;
                        for (int j = 0; j < 16; j++, offset++) sum += counts[j] = offset < data.Length ? data[offset] : (byte)0;
                        var values = new byte[sum];
                        for (int j = 0; j < sum; j++, offset++) values[j] = offset < data.Length ? data[offset] : (byte)0;
                        i += 17 + sum;
                        (spec >> 4 == 0 ? huffmanDC : huffmanAC)[spec & 15] = new Huffman(counts, values);
                    }
                    break;
                }
                case 0xFFDD:
                    offset += 2;
                    resetInterval = ReadUint16(data, offset);
                    offset += 2;
                    break;
                case 0xFFDA:
                {
                    if (frame is null) throw new JpegException("SOS before SOF");
                    bool parseDnl = ++numSosMarkers == 1 && dnlScanLines == 0;
                    offset += 2;
                    int selectors = data[offset++];
                    var comps = new List<Component>(selectors);
                    for (int i = 0; i < selectors; i++)
                    {
                        int index = data[offset++];
                        int tableSpec = data[offset++];
                        if (!frame.ComponentIds.TryGetValue(index, out int ci)) continue;
                        var c = frame.Components[ci];
                        c.Index = index;
                        c.HuffmanDC = huffmanDC[tableSpec >> 4];
                        c.HuffmanAC = huffmanAC[tableSpec & 15];
                        comps.Add(c);
                    }
                    int spectralStart = data[offset++], spectralEnd = data[offset++], approx = data[offset++];
                    try
                    {
                        var decoder = new ScanDecoder(data, offset, frame, comps, resetInterval, spectralStart, spectralEnd, approx >> 4, approx & 15, parseDnl);
                        offset += decoder.Decode();
                    }
                    catch (DnlMarkerException ex)
                    {
                        Parse(data, ex.ScanLines);
                        return;
                    }
                    catch (Exception ex) when (ex is EoiMarkerException or JpegException or IndexOutOfRangeException)
                    {
                        stop = true;
                    }
                    break;
                }
                case 0xFFDC:
                    offset += 4;
                    break;
                case 0xFFFF:
                    if (offset < data.Length && data[offset] != 0xFF) offset--;
                    break;
                default:
                {
                    var next = FindNextFileMarker(data, offset - 2, offset - 3);
                    if (next is { Invalid: true })
                    {
                        offset = next.Value.Offset;
                        break;
                    }
                    if (next is null || offset >= data.Length - 1)
                    {
                        stop = true;
                        break;
                    }
                    throw new JpegException("unknown marker " + fileMarker.ToString("X"));
                }
            }
            if (stop) break;
            if (offset + 1 >= data.Length) break;
            fileMarker = ReadUint16(data, offset);
            offset += 2;
        }

        if (frame is null) throw new JpegException("no frame data found");
        Width = frame.SamplesPerLine;
        Height = frame.ScanLines;
        foreach (var c in frame.Components)
        {
            c.QuantizationTable = quantizationTables[c.QuantizationId];
            BuildComponentData(c);
            c.ScaleX = (double)c.H / frame.MaxH;
            c.ScaleY = (double)c.V / frame.MaxV;
        }
        _components = frame.Components;
    }

    private static int BlockOffset(Component c, int row, int col) => 64 * ((c.BlocksPerLine + 1) * row + col);

    private static void BuildComponentData(Component c)
    {
        var p = new short[64];
        var output = new byte[c.BlockData.Length];
        for (int row = 0; row < c.BlocksPerColumn; row++)
            for (int col = 0; col < c.BlocksPerLine; col++)
                QuantizeAndInverse(c, BlockOffset(c, row, col), p, output);
        c.Output = output;
    }

    private static void QuantizeAndInverse(Component component, int off, short[] p, byte[] output)
    {
        var qt = component.QuantizationTable ?? throw new JpegException("missing required Quantization Table");
        var blockData = component.BlockData;
        int v0, v1, v2, v3, v4, v5, v6, v7, t;
        int p0, p1, p2, p3, p4, p5, p6, p7;
        for (int row = 0; row < 64; row += 8)
        {
            p0 = blockData[off + row];
            p1 = blockData[off + row + 1];
            p2 = blockData[off + row + 2];
            p3 = blockData[off + row + 3];
            p4 = blockData[off + row + 4];
            p5 = blockData[off + row + 5];
            p6 = blockData[off + row + 6];
            p7 = blockData[off + row + 7];
            p0 *= qt[row];
            if ((p1 | p2 | p3 | p4 | p5 | p6 | p7) == 0)
            {
                t = (DctSqrt2 * p0 + 512) >> 10;
                short st = (short)t;
                for (int k = 0; k < 8; k++) p[row + k] = st;
                continue;
            }
            p1 *= qt[row + 1];
            p2 *= qt[row + 2];
            p3 *= qt[row + 3];
            p4 *= qt[row + 4];
            p5 *= qt[row + 5];
            p6 *= qt[row + 6];
            p7 *= qt[row + 7];
            v0 = (DctSqrt2 * p0 + 128) >> 8;
            v1 = (DctSqrt2 * p4 + 128) >> 8;
            v2 = p2;
            v3 = p6;
            v4 = (DctSqrt1d2 * (p1 - p7) + 128) >> 8;
            v7 = (DctSqrt1d2 * (p1 + p7) + 128) >> 8;
            v5 = p3 << 4;
            v6 = p5 << 4;
            v0 = (v0 + v1 + 1) >> 1;
            v1 = v0 - v1;
            t = (v2 * DctSin6 + v3 * DctCos6 + 128) >> 8;
            v2 = (v2 * DctCos6 - v3 * DctSin6 + 128) >> 8;
            v3 = t;
            v4 = (v4 + v6 + 1) >> 1;
            v6 = v4 - v6;
            v7 = (v7 + v5 + 1) >> 1;
            v5 = v7 - v5;
            v0 = (v0 + v3 + 1) >> 1;
            v3 = v0 - v3;
            v1 = (v1 + v2 + 1) >> 1;
            v2 = v1 - v2;
            t = (v4 * DctSin3 + v7 * DctCos3 + 2048) >> 12;
            v4 = (v4 * DctCos3 - v7 * DctSin3 + 2048) >> 12;
            v7 = t;
            t = (v5 * DctSin1 + v6 * DctCos1 + 2048) >> 12;
            v5 = (v5 * DctCos1 - v6 * DctSin1 + 2048) >> 12;
            v6 = t;
            p[row] = (short)(v0 + v7);
            p[row + 7] = (short)(v0 - v7);
            p[row + 1] = (short)(v1 + v6);
            p[row + 6] = (short)(v1 - v6);
            p[row + 2] = (short)(v2 + v5);
            p[row + 5] = (short)(v2 - v5);
            p[row + 3] = (short)(v3 + v4);
            p[row + 4] = (short)(v3 - v4);
        }

        for (int col = 0; col < 8; ++col)
        {
            p0 = p[col];
            p1 = p[col + 8];
            p2 = p[col + 16];
            p3 = p[col + 24];
            p4 = p[col + 32];
            p5 = p[col + 40];
            p6 = p[col + 48];
            p7 = p[col + 56];
            if ((p1 | p2 | p3 | p4 | p5 | p6 | p7) == 0)
            {
                t = (DctSqrt2 * p0 + 8192) >> 14;
                t = t < -2040 ? 0 : t >= 2024 ? 255 : (t + 2056) >> 4;
                byte bt = (byte)t;
                for (int k = 0; k < 64; k += 8) output[off + col + k] = bt;
                continue;
            }
            v0 = (DctSqrt2 * p0 + 2048) >> 12;
            v1 = (DctSqrt2 * p4 + 2048) >> 12;
            v2 = p2;
            v3 = p6;
            v4 = (DctSqrt1d2 * (p1 - p7) + 2048) >> 12;
            v7 = (DctSqrt1d2 * (p1 + p7) + 2048) >> 12;
            v5 = p3;
            v6 = p5;
            v0 = ((v0 + v1 + 1) >> 1) + 4112;
            v1 = v0 - v1;
            t = (v2 * DctSin6 + v3 * DctCos6 + 2048) >> 12;
            v2 = (v2 * DctCos6 - v3 * DctSin6 + 2048) >> 12;
            v3 = t;
            v4 = (v4 + v6 + 1) >> 1;
            v6 = v4 - v6;
            v7 = (v7 + v5 + 1) >> 1;
            v5 = v7 - v5;
            v0 = (v0 + v3 + 1) >> 1;
            v3 = v0 - v3;
            v1 = (v1 + v2 + 1) >> 1;
            v2 = v1 - v2;
            t = (v4 * DctSin3 + v7 * DctCos3 + 2048) >> 12;
            v4 = (v4 * DctCos3 - v7 * DctSin3 + 2048) >> 12;
            v7 = t;
            t = (v5 * DctSin1 + v6 * DctCos1 + 2048) >> 12;
            v5 = (v5 * DctCos1 - v6 * DctSin1 + 2048) >> 12;
            v6 = t;
            output[off + col] = Clamp(v0 + v7);
            output[off + col + 56] = Clamp(v0 - v7);
            output[off + col + 8] = Clamp(v1 + v6);
            output[off + col + 48] = Clamp(v1 - v6);
            output[off + col + 16] = Clamp(v2 + v5);
            output[off + col + 40] = Clamp(v2 - v5);
            output[off + col + 24] = Clamp(v3 + v4);
            output[off + col + 32] = Clamp(v3 - v4);
        }
    }

    private static byte Clamp(int v) => v < 16 ? (byte)0 : v >= 4080 ? (byte)255 : (byte)(v >> 4);

    private bool IsColorConversionNeeded
    {
        get
        {
            if (_adobe) return _adobeTransformCode != 0;
            if (_components.Count == 3)
            {
                if (colorTransform == 0) return false;
                if (_components[0].Index == 0x52 && _components[1].Index == 0x47 && _components[2].Index == 0x42) return false;
                return true;
            }
            return colorTransform == 1;
        }
    }

    public byte[] GetData(int width, int height)
    {
        int numComponents = _components.Count;
        if (numComponents > 4) throw new JpegException("Unsupported color mode");
        double scaleX = (double)Width / width, scaleY = (double)Height / height;
        var data = new byte[width * height * numComponents];
        var xScaleBlockOffset = new int[width];
        for (int i = 0; i < numComponents; i++)
        {
            var c = _components[i];
            double csx = c.ScaleX * scaleX, csy = c.ScaleY * scaleY;
            int offset = i;
            var output = c.Output;
            int blocksPerScanline = (c.BlocksPerLine + 1) << 3;
            for (int x = 0; x < width; x++)
            {
                int j = (int)(x * csx);
                xScaleBlockOffset[x] = ((j & ~7) << 3) | (j & 7);
            }
            for (int y = 0; y < height; y++)
            {
                int j = (int)(y * csy);
                int index = blocksPerScanline * (j & ~7) | ((j & 7) << 3);
                for (int x = 0; x < width; x++)
                {
                    int idx = index + xScaleBlockOffset[x];
                    data[offset] = (uint)idx < (uint)output.Length ? output[idx] : (byte)0;
                    offset += numComponents;
                }
            }
        }

        if (numComponents == 3 && IsColorConversionNeeded)
        {
            for (int i = 0; i < data.Length; i += 3)
            {
                double y = data[i], cb = data[i + 1], cr = data[i + 2];
                data[i] = ClampD(y - 179.456 + 1.402 * cr);
                data[i + 1] = ClampD(y + 135.459 - 0.344 * cb - 0.714 * cr);
                data[i + 2] = ClampD(y - 226.816 + 1.772 * cb);
            }
        }
        else if (numComponents == 4 && IsColorConversionNeeded)
        {
            for (int i = 0; i < data.Length; i += 4)
            {
                double y = data[i], cb = data[i + 1], cr = data[i + 2];
                data[i] = ClampD(434.456 - y - 1.402 * cr);
                data[i + 1] = ClampD(119.541 - y + 0.344 * cb + 0.714 * cr);
                data[i + 2] = ClampD(481.816 - y - 1.772 * cb);
            }
        }
        return data;
    }

    private static byte ClampD(double v) => v <= 0 ? (byte)0 : v >= 255 ? (byte)255 : (byte)(v + 0.5);

    /// <summary>Entropy decoding of one scan (pdf.js decodeScan).</summary>
    private sealed class ScanDecoder(byte[] data, int offset, Frame frame, List<Component> components, int resetInterval,
        int spectralStart, int spectralEnd, int successivePrev, int successive, bool parseDnlMarker)
    {
        private readonly int _startOffset = offset;
        private int _offset = offset;
        private int _bitsData, _bitsCount;
        private int _eobrun;
        private int _successiveACState, _successiveACNextValue;
        private int _blockRow;

        public int ReadBit()
        {
            if (_bitsCount > 0)
            {
                _bitsCount--;
                return (_bitsData >> _bitsCount) & 1;
            }
            if (_offset >= data.Length) throw new EoiMarkerException();
            _bitsData = data[_offset++];
            if (_bitsData == 0xFF)
            {
                int nextByte = _offset < data.Length ? data[_offset++] : 0xD9;
                if (nextByte != 0)
                {
                    if (nextByte == 0xDC && parseDnlMarker)
                    {
                        _offset += 2;
                        int scanLines = ReadUint16(data, _offset);
                        _offset += 2;
                        if (scanLines > 0 && scanLines != frame.ScanLines) throw new DnlMarkerException(scanLines);
                    }
                    else if (nextByte == 0xD9)
                    {
                        if (parseDnlMarker)
                        {
                            int maybeScanLines = _blockRow * (frame.Precision == 8 ? 8 : 0);
                            if (maybeScanLines > 0 && Math.Round((double)frame.ScanLines / maybeScanLines) >= 5)
                                throw new DnlMarkerException(maybeScanLines);
                        }
                        throw new EoiMarkerException();
                    }
                    throw new JpegException("unexpected marker " + ((_bitsData << 8) | nextByte).ToString("X"));
                }
            }
            _bitsCount = 7;
            return _bitsData >> 7;
        }

        private int Receive(int length)
        {
            int n = 0;
            while (length-- > 0) n = (n << 1) | ReadBit();
            return n;
        }

        private int ReceiveAndExtend(int length)
        {
            if (length == 1) return ReadBit() == 1 ? 1 : -1;
            int n = Receive(length);
            if (n >= 1 << (length - 1)) return n;
            return n + (-1 << length) + 1;
        }

        private static Huffman Table(Huffman? h) => h ?? throw new JpegException("missing huffman table");

        private void DecodeBaseline(Component c, int blockOffset)
        {
            int t = Table(c.HuffmanDC).Decode(this);
            int diff = t == 0 ? 0 : ReceiveAndExtend(t);
            c.Pred += diff;
            c.BlockData[blockOffset] = (short)c.Pred;
            int k = 1;
            var ac = Table(c.HuffmanAC);
            while (k < 64)
            {
                int rs = ac.Decode(this);
                int s = rs & 15, r = rs >> 4;
                if (s == 0)
                {
                    if (r < 15) break;
                    k += 16;
                    continue;
                }
                k += r;
                if (k > 63) break;
                c.BlockData[blockOffset + ZigZag[k]] = (short)ReceiveAndExtend(s);
                k++;
            }
        }

        private void DecodeDCFirst(Component c, int blockOffset)
        {
            int t = Table(c.HuffmanDC).Decode(this);
            int diff = t == 0 ? 0 : ReceiveAndExtend(t) << successive;
            c.Pred += diff;
            c.BlockData[blockOffset] = (short)c.Pred;
        }

        private void DecodeDCSuccessive(Component c, int blockOffset)
        {
            c.BlockData[blockOffset] |= (short)(ReadBit() << successive);
        }

        private void DecodeACFirst(Component c, int blockOffset)
        {
            if (_eobrun > 0)
            {
                _eobrun--;
                return;
            }
            int k = spectralStart, e = spectralEnd;
            var ac = Table(c.HuffmanAC);
            while (k <= e)
            {
                int rs = ac.Decode(this);
                int s = rs & 15, r = rs >> 4;
                if (s == 0)
                {
                    if (r < 15)
                    {
                        _eobrun = Receive(r) + (1 << r) - 1;
                        break;
                    }
                    k += 16;
                    continue;
                }
                k += r;
                if (k > 63) break;
                c.BlockData[blockOffset + ZigZag[k]] = (short)(ReceiveAndExtend(s) * (1 << successive));
                k++;
            }
        }

        private void DecodeACSuccessive(Component c, int blockOffset)
        {
            int k = spectralStart, e = spectralEnd, r = 0;
            var ac = Table(c.HuffmanAC);
            while (k <= e && k < 64)
            {
                int offsetZ = blockOffset + ZigZag[k];
                int sign = c.BlockData[offsetZ] < 0 ? -1 : 1;
                switch (_successiveACState)
                {
                    case 0:
                    {
                        int rs = ac.Decode(this);
                        int s = rs & 15;
                        r = rs >> 4;
                        if (s == 0)
                        {
                            if (r < 15)
                            {
                                _eobrun = Receive(r) + (1 << r);
                                _successiveACState = 4;
                            }
                            else
                            {
                                r = 16;
                                _successiveACState = 1;
                            }
                        }
                        else
                        {
                            if (s != 1) throw new JpegException("invalid ACn encoding");
                            _successiveACNextValue = ReceiveAndExtend(s);
                            _successiveACState = r != 0 ? 2 : 3;
                        }
                        continue;
                    }
                    case 1:
                    case 2:
                        if (c.BlockData[offsetZ] != 0)
                        {
                            c.BlockData[offsetZ] += (short)(sign * (ReadBit() << successive));
                        }
                        else
                        {
                            r--;
                            if (r == 0) _successiveACState = _successiveACState == 2 ? 3 : 0;
                        }
                        break;
                    case 3:
                        if (c.BlockData[offsetZ] != 0)
                        {
                            c.BlockData[offsetZ] += (short)(sign * (ReadBit() << successive));
                        }
                        else
                        {
                            c.BlockData[offsetZ] = (short)(_successiveACNextValue << successive);
                            _successiveACState = 0;
                        }
                        break;
                    case 4:
                        if (c.BlockData[offsetZ] != 0)
                            c.BlockData[offsetZ] += (short)(sign * (ReadBit() << successive));
                        break;
                }
                k++;
            }
            if (_successiveACState == 4)
            {
                _eobrun--;
                if (_eobrun == 0) _successiveACState = 0;
            }
        }

        private void DecodeFn(Component c, int blockOffset)
        {
            if (frame.Progressive)
            {
                if (spectralStart == 0)
                {
                    if (successivePrev == 0) DecodeDCFirst(c, blockOffset);
                    else DecodeDCSuccessive(c, blockOffset);
                }
                else if (successivePrev == 0) DecodeACFirst(c, blockOffset);
                else DecodeACSuccessive(c, blockOffset);
            }
            else
            {
                DecodeBaseline(c, blockOffset);
            }
        }

        private void DecodeMcu(Component c, int mcu, int row, int col)
        {
            int mcuRow = mcu / frame.McusPerLine;
            int mcuCol = mcu % frame.McusPerLine;
            _blockRow = mcuRow * c.V + row;
            int blockCol = mcuCol * c.H + col;
            int blockOffset = BlockOffset(c, _blockRow, blockCol);
            if (blockOffset + 64 <= c.BlockData.Length) DecodeFn(c, blockOffset);
        }

        private void DecodeBlock(Component c, int mcu)
        {
            _blockRow = mcu / c.BlocksPerLine;
            int blockCol = mcu % c.BlocksPerLine;
            int blockOffset = BlockOffset(c, _blockRow, blockCol);
            if (blockOffset + 64 <= c.BlockData.Length) DecodeFn(c, blockOffset);
        }

        public int Decode()
        {
            int componentsLength = components.Count;
            if (componentsLength == 0) return 0;
            int mcu = 0;
            int mcuExpected = componentsLength == 1
                ? components[0].BlocksPerLine * components[0].BlocksPerColumn
                : frame.McusPerLine * frame.McusPerColumn;
            while (mcu <= mcuExpected)
            {
                int mcuToRead = resetInterval > 0 ? Math.Min(mcuExpected - mcu, resetInterval) : mcuExpected;
                if (mcuToRead > 0)
                {
                    foreach (var c in components) c.Pred = 0;
                    _eobrun = 0;
                    if (componentsLength == 1)
                    {
                        var c = components[0];
                        for (int n = 0; n < mcuToRead; n++)
                        {
                            DecodeBlock(c, mcu);
                            mcu++;
                        }
                    }
                    else
                    {
                        for (int n = 0; n < mcuToRead; n++)
                        {
                            foreach (var c in components)
                                for (int j = 0; j < c.V; j++)
                                    for (int k = 0; k < c.H; k++)
                                        DecodeMcu(c, mcu, j, k);
                            mcu++;
                        }
                    }
                }
                _bitsCount = 0;
                var marker = FindNextFileMarker(data, _offset, _offset);
                if (marker is null) break;
                if (marker.Value.Invalid) _offset = marker.Value.Offset;
                if (marker.Value.Marker >= 0xFFD0 && marker.Value.Marker <= 0xFFD7) _offset += 2;
                else break;
            }
            return _offset - _startOffset;
        }
    }
}
