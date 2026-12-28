using System.Buffers.Binary;
using System.Numerics;

namespace PdfViewer.Core.Filters;

internal sealed class Jpeg2000Exception(string message) : Exception(message);

/// <summary>Samples of one image component. Signed samples are shifted so that all values are in 0 .. 2^Precision - 1.</summary>
internal sealed class J2kComponent
{
    public int Precision;
    public bool Signed;

    /// <summary>Sub-sampling factors relative to the reference grid.</summary>
    public int StepX, StepY;

    /// <summary>Position and size on the component's own grid.</summary>
    public int X0, Y0, Width, Height;
    public int[] Samples = [];
}

/// <summary>
/// JPEG 2000 codestream decoder (ITU-T T.800 / ISO 15444-1): marker segments (annex A), packets and progression orders
/// (annex B), quantization (annex E) and component transforms (annex G). High-throughput blocks (part 15) are not supported.
/// </summary>
internal sealed class J2kCodestream
{
    private const long MaxSamples = 480_000_000;
    private const long MaxPrecinctsPerResolution = 1 << 24;

    private const int Soc = 0xFF4F, Sot = 0xFF90, Sod = 0xFF93, Eoc = 0xFFD9, Siz = 0xFF51, Cod = 0xFF52, Coc = 0xFF53, Rgn = 0xFF5E;
    private const int Qcd = 0xFF5C, Qcc = 0xFF5D, Poc = 0xFF5F, Ppm = 0xFF60, Ppt = 0xFF61, Sop = 0xFF91, Eph = 0xFF92;

    // ------------------------------------------------------------------ coding parameters

    private sealed class CodingStyle
    {
        public int Levels, BlockWidthLog, BlockHeightLog;
        public J2kBlockStyle BlockStyle;
        public bool Reversible;

        /// <summary>Precinct size exponents per resolution level (PPx in the low, PPy in the high four bits).</summary>
        public byte[] Precincts = [];
    }

    private sealed class Quantization
    {
        public int Style, GuardBits;
        public (int Exponent, int Mantissa)[] Steps = [];
    }

    private readonly record struct ProgressionVolume(int ResolutionStart, int ComponentStart, int LayerEnd, int ResolutionEnd, int ComponentEnd, int Order);

    /// <summary>Parameters of the main header, or of one tile. "Own" entries stem from component specific segments, which take precedence.</summary>
    private sealed class Parameters
    {
        public int Order, Layers;
        public bool MultipleComponentTransform;
        public CodingStyle?[] Coding = [];
        public Quantization?[] Quantization = [];
        public int[] RegionShift = [];
        public bool[] OwnCoding = [], OwnQuantization = [];
        public List<ProgressionVolume> Progressions = [];

        public Parameters CloneForTile() => new()
        {
            Order = Order,
            Layers = Layers,
            MultipleComponentTransform = MultipleComponentTransform,
            Coding = [.. Coding],
            Quantization = [.. Quantization],
            RegionShift = [.. RegionShift],
            OwnCoding = new bool[OwnCoding.Length],
            OwnQuantization = new bool[OwnQuantization.Length],
            Progressions = [.. Progressions],
        };
    }

    private sealed class Tile(int index, Parameters parameters)
    {
        public readonly int Index = index;
        public readonly Parameters Parameters = parameters;
        public readonly List<(int Start, int End)> Parts = [];
        public readonly List<(int Index, byte[] Data)> PackedHeaders = [];
        public readonly MemoryStream MainPackedHeaders = new();
        public bool HasOwnProgressions;
    }

    // ------------------------------------------------------------------ tile structure (annex B)

    private sealed class TileComponent
    {
        public required J2kComponent Component;
        public required CodingStyle Coding;
        public int X0, Y0, X1, Y1;
        public Resolution[] Resolutions = [];

        // One of the two holds the coefficients, later the samples.
        public int[] Integers = [];
        public float[] Floats = [];
        public int Width => X1 - X0;
        public int Height => Y1 - Y0;
    }

    private sealed class Resolution
    {
        public int X0, Y0, X1, Y1;
        public int PrecinctWidthLog, PrecinctHeightLog;
        public int PrecinctsWide, PrecinctsHigh;
        public Band[] Bands = [];
        public Precinct?[] Precincts = [];
    }

    private sealed class Band
    {
        public J2kOrientation Orientation;
        public int X0, Y0, X1, Y1;

        /// <summary>Position of the band in the coefficient buffer of the tile component.</summary>
        public int TargetX, TargetY;
        public int BitPlanes;
        public float StepSize;
    }

    private sealed class Precinct
    {
        public int NextLayer;
        public required PrecinctBand[] Bands;
    }

    private sealed class PrecinctBand
    {
        public required Band Band;
        public required CodeBlock[] Blocks;
        public required TagTree Inclusion, ZeroBitPlanes;
        public int BlocksWide;
    }

    private sealed class CodeBlock
    {
        public int X0, Y0, X1, Y1;
        public bool Included;
        public int ZeroBitPlanes;
        public int LengthBits = 3;
        public readonly List<J2kSegment> Segments = [];
        public readonly List<(int Start, int Length)> Chunks = [];
    }

    /// <summary>Tag tree (B.10.2): hierarchically coded two-dimensional array of non-negative integers.</summary>
    private sealed class TagTree
    {
        private readonly int[] _values, _lowerBounds, _parents;

        public TagTree(int width, int height)
        {
            var sizes = new List<(int Width, int Height)>();
            int count = 0;
            for (int w = width, h = height; ; w = (w + 1) >> 1, h = (h + 1) >> 1)
            {
                sizes.Add((w, h));
                count += w * h;
                if (w * h <= 1) break;
            }
            _values = new int[count];
            _lowerBounds = new int[count];
            _parents = new int[count];
            Array.Fill(_values, int.MaxValue);
            int start = 0;
            for (int level = 0; level < sizes.Count; level++)
            {
                var (w, h) = sizes[level];
                int parentStart = start + w * h;
                for (int i = 0; i < w * h; i++)
                    _parents[start + i] = level + 1 < sizes.Count ? parentStart + i / w / 2 * sizes[level + 1].Width + i % w / 2 : -1;
                start = parentStart;
            }
        }

        /// <summary>Reads as many bits as needed to decide whether the value of the leaf is less than <paramref name="threshold"/>.</summary>
        public bool IsLessThan(PacketBitReader reader, int leaf, int threshold)
        {
            Span<int> path = stackalloc int[32];
            int depth = 0;
            for (int node = leaf; node >= 0; node = _parents[node]) path[depth++] = node;
            int low = 0;
            while (depth > 0)
            {
                int node = path[--depth];
                low = Math.Max(low, _lowerBounds[node]);
                while (low < threshold && low < _values[node])
                {
                    if (reader.ReadBit() != 0) _values[node] = low;
                    else low++;
                }
                _lowerBounds[node] = low;
            }
            return _values[leaf] < threshold;
        }
    }

    /// <summary>The packet data ends early or is damaged. Everything read before stays usable.</summary>
    private sealed class PacketException(string message) : Exception(message);

    /// <summary>Reads packet header bits; a zero bit is stuffed after every 0xFF byte (B.10.1).</summary>
    private sealed class PacketBitReader(byte[] data, int start, int end)
    {
        private int _current, _bits;

        public int Position { get; set; } = start;
        public int End => end;
        public byte[] Data => data;

        public int ReadBit()
        {
            if (_bits == 0)
            {
                if (Position >= end) throw new PacketException("Unexpected end of packet data");
                _bits = _current == 0xFF ? 7 : 8;
                _current = data[Position++];
            }
            _bits--;
            return (_current >> _bits) & 1;
        }

        public int ReadBits(int count)
        {
            if (count > 31) throw new PacketException("Invalid code-block length");
            int value = 0;
            for (int i = 0; i < count; i++) value = (value << 1) | ReadBit();
            return value;
        }

        /// <summary>Skips to the next byte boundary, including a stuffed byte.</summary>
        public void Align()
        {
            if (_current == 0xFF) Position++;
            _current = 0;
            _bits = 0;
        }

        /// <summary>Skips an optional marker segment of the given total size.</summary>
        public void SkipMarker(int marker, int size)
        {
            if (Position + 1 < end && ((data[Position] << 8) | data[Position + 1]) == marker) Position = Math.Min(end, Position + size);
        }
    }

    // ------------------------------------------------------------------ headers (annex A)

    private readonly byte[] _data;
    private readonly int _end;
    private int _x0, _y0, _x1, _y1;
    private int _tileWidth, _tileHeight, _tileX0, _tileY0;
    private int _tilesWide, _tilesHigh;
    private readonly Parameters _main = new();
    private readonly SortedDictionary<int, Tile> _tiles = [];
    private readonly List<(int Index, byte[] Data)> _packedMainHeaders = [];
    private readonly List<Tile> _tilePartOrder = [];

    public J2kComponent[] Components { get; private set; } = [];

    /// <summary>Position and size of the image area on the reference grid.</summary>
    public (int X, int Y, int Width, int Height) Area => (_x0, _y0, _x1 - _x0, _y1 - _y0);

    /// <summary>True if the first three components were coded as luminance / chrominance, i.e. form an RGB image.</summary>
    public bool UsesComponentTransform { get; private set; }

    private J2kCodestream(byte[] data, int start, int end)
    {
        _data = data;
        _end = end;
        ReadHeaders(start);
    }

    public static J2kCodestream Decode(byte[] data, int start, int end)
    {
        var codestream = new J2kCodestream(data, start, end);
        codestream.DecodeTiles();
        return codestream;
    }

    private int ReadUInt16(int pos) => BinaryPrimitives.ReadUInt16BigEndian(_data.AsSpan(pos));

    private int ReadGridValue(int pos)
    {
        uint value = BinaryPrimitives.ReadUInt32BigEndian(_data.AsSpan(pos));
        return value <= int.MaxValue ? (int)value : throw new Jpeg2000Exception("Image size not supported");
    }

    private void ReadHeaders(int pos)
    {
        if (pos + 2 > _end || ReadUInt16(pos) != Soc) throw new Jpeg2000Exception("Missing SOC marker");
        pos += 2;
        Tile? tile = null;
        int tilePartEnd = 0;
        while (pos + 4 <= _end)
        {
            int marker = ReadUInt16(pos);
            if (marker == Eoc) break;
            if (marker == Sod)
            {
                if (tile is null) throw new Jpeg2000Exception("Unexpected SOD marker");
                pos += 2;
                tile.Parts.Add((pos, Math.Max(pos, tilePartEnd)));
                pos = Math.Max(pos, tilePartEnd);
                tile = null;
                continue;
            }
            if (marker is >= 0xFF30 and <= 0xFF3F)
            {
                pos += 2; // reserved markers without parameters
                continue;
            }
            int length = ReadUInt16(pos + 2);
            int body = pos + 4, bodyEnd = pos + 2 + length;
            if (marker < 0xFF00 || length < 2 || bodyEnd > _end)
            {
                // Garbage between tile-parts: use what has been read so far.
                if (_tiles.Count > 0) break;
                throw new Jpeg2000Exception("Invalid marker segment");
            }
            if (marker != Siz && Components.Length == 0) throw new Jpeg2000Exception("Missing SIZ marker");
            var parameters = tile?.Parameters ?? _main;
            switch (marker)
            {
                case Siz:
                    ReadSize(body, bodyEnd);
                    break;
                case Cod:
                    ReadCodingStyle(parameters, body, bodyEnd);
                    break;
                case Coc:
                {
                    int c = ReadComponentIndex(ref body);
                    int precincts = _data[body++] & 1;
                    parameters.Coding[c] = ReadCodingStyleParameters(body, bodyEnd, precincts != 0);
                    parameters.OwnCoding[c] = true;
                    break;
                }
                case Qcd:
                {
                    var quantization = ReadQuantization(body, bodyEnd);
                    for (int c = 0; c < Components.Length; c++)
                        if (!parameters.OwnQuantization[c]) parameters.Quantization[c] = quantization;
                    break;
                }
                case Qcc:
                {
                    int c = ReadComponentIndex(ref body);
                    parameters.Quantization[c] = ReadQuantization(body, bodyEnd);
                    parameters.OwnQuantization[c] = true;
                    break;
                }
                case Rgn:
                {
                    int c = ReadComponentIndex(ref body);
                    if (_data[body] == 0) parameters.RegionShift[c] = _data[body + 1];
                    break;
                }
                case Poc:
                    if (tile is { HasOwnProgressions: false })
                    {
                        // Progression changes of a tile replace the ones of the main header.
                        tile.HasOwnProgressions = true;
                        parameters.Progressions.Clear();
                    }
                    ReadProgressionChanges(parameters, body, bodyEnd);
                    break;
                case Ppm:
                    _packedMainHeaders.Add((_data[body], _data[(body + 1)..bodyEnd]));
                    break;
                case Ppt:
                    tile?.PackedHeaders.Add((tile.Parts.Count << 8 | _data[body], _data[(body + 1)..bodyEnd]));
                    break;
                case Sot:
                {
                    int index = ReadUInt16(body);
                    long partLength = BinaryPrimitives.ReadUInt32BigEndian(_data.AsSpan(body + 2));
                    if (index >= (long)_tilesWide * _tilesHigh) throw new Jpeg2000Exception("Invalid tile index");
                    // A length of 0 means "up to the end of the codestream".
                    tilePartEnd = partLength == 0 ? _end : (int)Math.Min(_end, pos + partLength);
                    if (!_tiles.TryGetValue(index, out tile)) _tiles[index] = tile = new Tile(index, _main.CloneForTile());
                    _tilePartOrder.Add(tile);
                    break;
                }
            }
            pos = bodyEnd;
        }
        if (Components.Length == 0) throw new Jpeg2000Exception("Missing SIZ marker");
    }

    private void ReadSize(int pos, int end)
    {
        if (Components.Length > 0) throw new Jpeg2000Exception("Duplicate SIZ marker");
        _x1 = ReadGridValue(pos + 2);
        _y1 = ReadGridValue(pos + 6);
        _x0 = ReadGridValue(pos + 10);
        _y0 = ReadGridValue(pos + 14);
        // Tiles may be larger than any supported image; the exact size does not matter then.
        _tileWidth = (int)Math.Min(BinaryPrimitives.ReadUInt32BigEndian(_data.AsSpan(pos + 18)), int.MaxValue);
        _tileHeight = (int)Math.Min(BinaryPrimitives.ReadUInt32BigEndian(_data.AsSpan(pos + 22)), int.MaxValue);
        _tileX0 = ReadGridValue(pos + 26);
        _tileY0 = ReadGridValue(pos + 30);
        int count = ReadUInt16(pos + 34);
        pos += 36;
        if (_x1 <= _x0 || _y1 <= _y0 || _tileWidth == 0 || _tileHeight == 0 || _tileX0 > _x0 || _tileY0 > _y0 || count is 0 or > 16384 || pos + 3 * count > end)
            throw new Jpeg2000Exception("Invalid image size");
        _tilesWide = CeilDiv((long)_x1 - _tileX0, _tileWidth);
        _tilesHigh = CeilDiv((long)_y1 - _tileY0, _tileHeight);
        var components = new J2kComponent[count];
        long samples = 0;
        for (int c = 0; c < count; c++, pos += 3)
        {
            int stepX = _data[pos + 1], stepY = _data[pos + 2];
            if (stepX == 0 || stepY == 0) throw new Jpeg2000Exception("Invalid component sub-sampling");
            var component = components[c] = new J2kComponent
            {
                Precision = (_data[pos] & 0x7F) + 1,
                Signed = (_data[pos] & 0x80) != 0,
                StepX = stepX,
                StepY = stepY,
                X0 = CeilDiv(_x0, stepX),
                Y0 = CeilDiv(_y0, stepY),
            };
            component.Width = CeilDiv(_x1, stepX) - component.X0;
            component.Height = CeilDiv(_y1, stepY) - component.Y0;
            samples += (long)component.Width * component.Height;
            if (component.Precision > 30) throw new Jpeg2000Exception("Component precision not supported");
        }
        if (samples > MaxSamples) throw new Jpeg2000Exception("Image too large");
        Components = components;
        _main.Coding = new CodingStyle?[count];
        _main.Quantization = new Quantization?[count];
        _main.RegionShift = new int[count];
        _main.OwnCoding = new bool[count];
        _main.OwnQuantization = new bool[count];
    }

    private int ReadComponentIndex(ref int pos)
    {
        int index = Components.Length < 257 ? _data[pos++] : ReadUInt16(pos);
        if (Components.Length >= 257) pos += 2;
        return index < Components.Length ? index : throw new Jpeg2000Exception("Invalid component index");
    }

    private void ReadCodingStyle(Parameters parameters, int pos, int end)
    {
        int flags = _data[pos];
        parameters.Order = _data[pos + 1];
        parameters.Layers = ReadUInt16(pos + 2);
        parameters.MultipleComponentTransform = _data[pos + 4] != 0;
        var coding = ReadCodingStyleParameters(pos + 5, end, (flags & 1) != 0);
        for (int c = 0; c < Components.Length; c++)
            if (!parameters.OwnCoding[c]) parameters.Coding[c] = coding;
    }

    private CodingStyle ReadCodingStyleParameters(int pos, int end, bool customPrecincts)
    {
        var coding = new CodingStyle
        {
            Levels = _data[pos],
            BlockWidthLog = (_data[pos + 1] & 15) + 2,
            BlockHeightLog = (_data[pos + 2] & 15) + 2,
            BlockStyle = (J2kBlockStyle)_data[pos + 3],
            Reversible = _data[pos + 4] == 1,
        };
        pos += 5;
        if (coding.Levels > 32 || coding.BlockWidthLog > 10 || coding.BlockHeightLog > 10 || coding.BlockWidthLog + coding.BlockHeightLog > 12)
            throw new Jpeg2000Exception("Invalid coding style");
        if ((coding.BlockStyle & J2kBlockStyle.HighThroughput) != 0) throw new Jpeg2000Exception("High-throughput JPEG 2000 is not supported");
        coding.Precincts = new byte[coding.Levels + 1];
        for (int r = 0; r < coding.Precincts.Length; r++)
        {
            if (customPrecincts && pos >= end) throw new Jpeg2000Exception("Invalid coding style");
            int size = coding.Precincts[r] = customPrecincts ? _data[pos++] : (byte)0xFF;
            // Except for the lowest resolution a precinct covers two samples per band sample.
            if (r > 0 && ((size & 15) == 0 || size >> 4 == 0)) throw new Jpeg2000Exception("Invalid precinct size");
        }
        return coding;
    }

    private Quantization ReadQuantization(int pos, int end)
    {
        int flags = _data[pos++];
        var quantization = new Quantization { Style = flags & 0x1F, GuardBits = flags >> 5 };
        var steps = new List<(int, int)>();
        if (quantization.Style == 0)
        {
            for (; pos < end; pos++) steps.Add((_data[pos] >> 3, 0));
        }
        else
        {
            for (; pos + 1 < end; pos += 2) steps.Add((_data[pos] >> 3, ReadUInt16(pos) & 0x7FF));
        }
        if (steps.Count == 0) throw new Jpeg2000Exception("Invalid quantization");
        quantization.Steps = [.. steps];
        return quantization;
    }

    private void ReadProgressionChanges(Parameters parameters, int pos, int end)
    {
        bool wide = Components.Length >= 257;
        int size = wide ? 9 : 7;
        for (; pos + size <= end; pos += size)
        {
            int p = pos;
            int resolutionStart = _data[p++];
            int componentStart = wide ? ReadUInt16(p) : _data[p];
            p += wide ? 2 : 1;
            int layerEnd = ReadUInt16(p);
            int resolutionEnd = _data[p + 2];
            p += 3;
            int componentEnd = wide ? ReadUInt16(p) : _data[p];
            p += wide ? 2 : 1;
            if (componentEnd == 0) componentEnd = wide ? 16384 : 256;
            parameters.Progressions.Add(new ProgressionVolume(resolutionStart, componentStart, layerEnd, resolutionEnd, componentEnd, _data[p]));
        }
    }

    /// <summary>Distributes the packed packet headers of the main header (PPM) to the tiles, one chunk per tile-part.</summary>
    private void DistributePackedHeaders()
    {
        if (_packedMainHeaders.Count == 0) return;
        var all = _packedMainHeaders.OrderBy(p => p.Index).SelectMany(p => p.Data).ToArray();
        int pos = 0;
        foreach (var tile in _tilePartOrder)
        {
            if (pos + 4 > all.Length) return;
            int length = (int)Math.Min(BinaryPrimitives.ReadUInt32BigEndian(all.AsSpan(pos)), (uint)(all.Length - pos - 4));
            tile.MainPackedHeaders.Write(all, pos + 4, length);
            pos += 4 + length;
        }
    }

    // ------------------------------------------------------------------ tiles

    private static int CeilDiv(long a, int b) => (int)((a + b - 1) / b);

    private static int CeilShift(long a, int shift) => shift >= 32 ? (a > 0 ? 1 : 0) : (int)((a + (1L << shift) - 1) >> shift);

    private static int FloorShift(int a, int shift) => shift >= 31 ? 0 : a >> shift;

    private void DecodeTiles()
    {
        DistributePackedHeaders();
        foreach (var component in Components)
        {
            if (_tilesWide * (long)_tilesHigh == 1 && _tiles.Count == 1) break; // allocated when the tile is stored
            component.Samples = new int[component.Width * component.Height];
            // Missing tiles stay black for unsigned and neutral for signed components.
            if (component.Signed) Array.Fill(component.Samples, 1 << (component.Precision - 1));
        }
        foreach (var tile in _tiles.Values) DecodeTile(tile);
    }

    private void DecodeTile(Tile tile)
    {
        var p = tile.Parameters;
        int column = tile.Index % _tilesWide, row = tile.Index / _tilesWide;
        int x0 = (int)Math.Max(_tileX0 + (long)column * _tileWidth, _x0), x1 = (int)Math.Min(_tileX0 + (column + 1L) * _tileWidth, _x1);
        int y0 = (int)Math.Max(_tileY0 + (long)row * _tileHeight, _y0), y1 = (int)Math.Min(_tileY0 + (row + 1L) * _tileHeight, _y1);

        var components = new TileComponent[Components.Length];
        for (int c = 0; c < components.Length; c++) components[c] = CreateTileComponent(p, c, x0, y0, x1, y1);

        var (data, dataStart, dataEnd) = JoinTileParts(tile);
        var body = new PacketBitReader(data, dataStart, dataEnd);
        var header = body;
        if (tile.PackedHeaders.Count > 0 || tile.MainPackedHeaders.Length > 0)
        {
            var packed = tile.PackedHeaders.Count > 0
                ? tile.PackedHeaders.OrderBy(h => h.Index).SelectMany(h => h.Data).ToArray()
                : tile.MainPackedHeaders.ToArray();
            header = new PacketBitReader(packed, 0, packed.Length);
        }
        try
        {
            foreach (var (component, _, precinct, layer) in EnumeratePackets(p, components, x0, y0, x1, y1))
                ReadPacket(components[component].Coding, precinct, layer, header, body);
        }
        catch (PacketException)
        {
            // Truncated or damaged image: the packets read so far give a coarser version of it.
        }

        DecodeBlocks(components, p, data);
        foreach (var component in components)
        {
            foreach (var resolution in component.Resolutions.Skip(1))
            {
                int width = resolution.X1 - resolution.X0, height = resolution.Y1 - resolution.Y0;
                if (width == 0 || height == 0) continue;
                if (component.Coding.Reversible) J2kWavelet.Inverse(component.Integers, component.Width, resolution.X0, resolution.Y0, width, height);
                else J2kWavelet.Inverse(component.Floats, component.Width, resolution.X0, resolution.Y0, width, height);
            }
        }
        if (p.MultipleComponentTransform) InverseComponentTransform(components);
        foreach (var component in components)
        {
            StoreSamples(component);
            component.Integers = [];
            component.Floats = [];
        }
    }

    private (byte[] Data, int Start, int End) JoinTileParts(Tile tile)
    {
        if (tile.Parts.Count == 1) return (_data, tile.Parts[0].Start, tile.Parts[0].End);
        using var joined = new MemoryStream();
        foreach (var (start, end) in tile.Parts) joined.Write(_data, start, end - start);
        return (joined.ToArray(), 0, (int)joined.Length);
    }

    private TileComponent CreateTileComponent(Parameters p, int index, int x0, int y0, int x1, int y1)
    {
        var component = Components[index];
        var coding = p.Coding[index] ?? throw new Jpeg2000Exception("Missing coding style");
        var quantization = p.Quantization[index] ?? throw new Jpeg2000Exception("Missing quantization");
        var tc = new TileComponent
        {
            Component = component,
            Coding = coding,
            X0 = CeilDiv(x0, component.StepX),
            Y0 = CeilDiv(y0, component.StepY),
            X1 = CeilDiv(x1, component.StepX),
            Y1 = CeilDiv(y1, component.StepY),
        };
        if (coding.Reversible) tc.Integers = new int[tc.Width * tc.Height];
        else tc.Floats = new float[tc.Width * tc.Height];
        tc.Resolutions = new Resolution[coding.Levels + 1];
        for (int r = 0; r <= coding.Levels; r++)
        {
            int shift = coding.Levels - r;
            var res = tc.Resolutions[r] = new Resolution
            {
                X0 = CeilShift(tc.X0, shift),
                Y0 = CeilShift(tc.Y0, shift),
                X1 = CeilShift(tc.X1, shift),
                Y1 = CeilShift(tc.Y1, shift),
                PrecinctWidthLog = coding.Precincts[r] & 15,
                PrecinctHeightLog = coding.Precincts[r] >> 4,
            };
            if (res.X1 > res.X0 && res.Y1 > res.Y0)
            {
                res.PrecinctsWide = CeilShift(res.X1, res.PrecinctWidthLog) - FloorShift(res.X0, res.PrecinctWidthLog);
                res.PrecinctsHigh = CeilShift(res.Y1, res.PrecinctHeightLog) - FloorShift(res.Y0, res.PrecinctHeightLog);
            }
            if ((long)res.PrecinctsWide * res.PrecinctsHigh > MaxPrecinctsPerResolution) throw new Jpeg2000Exception("Too many precincts");
            res.Precincts = new Precinct?[res.PrecinctsWide * res.PrecinctsHigh];
            res.Bands = r == 0 ? [CreateBand(J2kOrientation.LL)] : [CreateBand(J2kOrientation.HL), CreateBand(J2kOrientation.LH), CreateBand(J2kOrientation.HH)];

            Band CreateBand(J2kOrientation orientation)
            {
                int level = r == 0 ? coding.Levels : shift + 1;
                int highX = (int)orientation & 1, highY = (int)orientation >> 1;
                int bandIndex = r == 0 ? 0 : 3 * (r - 1) + (int)orientation;
                int exponent, mantissa;
                if (quantization.Style == 1)
                {
                    // Derived: only the step of the LL band is transmitted (equation E-5).
                    (exponent, mantissa) = quantization.Steps[0];
                    exponent = Math.Max(0, exponent - (coding.Levels - level));
                }
                else
                {
                    (exponent, mantissa) = quantization.Steps[Math.Min(bandIndex, quantization.Steps.Length - 1)];
                }
                int BandCoordinate(int value, int high) => level == 0 ? value : CeilShift(value - ((long)high << (level - 1)), level);
                int dynamicRange = component.Precision + highX + highY;
                var lower = r == 0 ? null : tc.Resolutions[r - 1];
                return new Band
                {
                    Orientation = orientation,
                    X0 = BandCoordinate(tc.X0, highX),
                    Y0 = BandCoordinate(tc.Y0, highY),
                    X1 = BandCoordinate(tc.X1, highX),
                    Y1 = BandCoordinate(tc.Y1, highY),
                    TargetX = highX * (lower is null ? 0 : lower.X1 - lower.X0),
                    TargetY = highY * (lower is null ? 0 : lower.Y1 - lower.Y0),
                    BitPlanes = quantization.GuardBits + exponent - 1,
                    StepSize = MathF.ScaleB(1 + mantissa / 2048f, dynamicRange - exponent),
                };
            }
        }
        return tc;
    }

    private static Precinct CreatePrecinct(TileComponent component, int resolutionIndex, int index)
    {
        var resolution = component.Resolutions[resolutionIndex];
        // Precincts and code-blocks are anchored at (0, 0) of the band, which has half the size except at the lowest resolution.
        int half = resolutionIndex == 0 ? 0 : 1;
        int widthLog = resolution.PrecinctWidthLog - half, heightLog = resolution.PrecinctHeightLog - half;
        int column = FloorShift(resolution.X0, resolution.PrecinctWidthLog) + index % resolution.PrecinctsWide;
        int row = FloorShift(resolution.Y0, resolution.PrecinctHeightLog) + index / resolution.PrecinctsWide;
        int blockWidthLog = Math.Min(component.Coding.BlockWidthLog, widthLog), blockHeightLog = Math.Min(component.Coding.BlockHeightLog, heightLog);
        var bands = new PrecinctBand[resolution.Bands.Length];
        for (int b = 0; b < bands.Length; b++)
        {
            var band = resolution.Bands[b];
            int x0 = (int)Math.Max(band.X0, (long)column << widthLog), x1 = (int)Math.Min(band.X1, (column + 1L) << widthLog);
            int y0 = (int)Math.Max(band.Y0, (long)row << heightLog), y1 = (int)Math.Min(band.Y1, (row + 1L) << heightLog);
            int firstColumn = x0 >> blockWidthLog, firstRow = y0 >> blockHeightLog;
            int wide = x1 > x0 && y1 > y0 ? CeilShift(x1, blockWidthLog) - firstColumn : 0;
            int high = wide > 0 ? CeilShift(y1, blockHeightLog) - firstRow : 0;
            var blocks = new CodeBlock[wide * high];
            for (int i = 0; i < blocks.Length; i++)
            {
                int bx = firstColumn + i % wide, by = firstRow + i / wide;
                blocks[i] = new CodeBlock
                {
                    X0 = Math.Max(x0, bx << blockWidthLog),
                    Y0 = Math.Max(y0, by << blockHeightLog),
                    X1 = Math.Min(x1, (bx + 1) << blockWidthLog),
                    Y1 = Math.Min(y1, (by + 1) << blockHeightLog),
                };
            }
            bands[b] = new PrecinctBand { Band = band, Blocks = blocks, BlocksWide = wide, Inclusion = new TagTree(wide, high), ZeroBitPlanes = new TagTree(wide, high) };
        }
        return new Precinct { Bands = bands };
    }

    // ------------------------------------------------------------------ progression orders (B.12)

    private static IEnumerable<(int Component, int Resolution, Precinct Precinct, int Layer)> EnumeratePackets(Parameters p, TileComponent[] components,
        int x0, int y0, int x1, int y1)
    {
        int maxResolutions = components.Max(c => c.Resolutions.Length);
        IEnumerable<ProgressionVolume> volumes = p.Progressions.Count > 0
            ? p.Progressions
            : [new ProgressionVolume(0, 0, p.Layers, maxResolutions, components.Length, p.Order)];
        foreach (var volume in volumes)
        {
            int layers = Math.Min(volume.LayerEnd, p.Layers);
            int resolutionEnd = Math.Min(volume.ResolutionEnd, maxResolutions), componentEnd = Math.Min(volume.ComponentEnd, components.Length);
            var resolutions = Enumerable.Range(volume.ResolutionStart, Math.Max(0, resolutionEnd - volume.ResolutionStart)).ToArray();
            var componentRange = Enumerable.Range(volume.ComponentStart, Math.Max(0, componentEnd - volume.ComponentStart)).ToArray();

            // Packets of a single precinct for all layers that were not part of an earlier progression volume.
            IEnumerable<(int, int, Precinct, int)> AllLayers(int c, int r, int k)
            {
                var precinct = GetPrecinct(c, r, k);
                for (int layer = precinct.NextLayer; layer < layers; layer++) yield return (c, r, precinct, layer);
            }
            IEnumerable<(int, int, Precinct, int)> AllPrecincts(int c, int r, int layer)
            {
                if (r >= components[c].Resolutions.Length) yield break;
                for (int k = 0; k < components[c].Resolutions[r].Precincts.Length; k++)
                {
                    var precinct = GetPrecinct(c, r, k);
                    if (layer >= precinct.NextLayer) yield return (c, r, precinct, layer);
                }
            }
            Precinct GetPrecinct(int c, int r, int k) => components[c].Resolutions[r].Precincts[k] ??= CreatePrecinct(components[c], r, k);

            switch (volume.Order)
            {
                case 0: // layer, resolution, component, position
                    for (int layer = 0; layer < layers; layer++)
                        foreach (int r in resolutions)
                            foreach (int c in componentRange)
                                foreach (var packet in AllPrecincts(c, r, layer)) yield return packet;
                    break;
                case 1: // resolution, layer, component, position
                    foreach (int r in resolutions)
                        for (int layer = 0; layer < layers; layer++)
                            foreach (int c in componentRange)
                                foreach (var packet in AllPrecincts(c, r, layer)) yield return packet;
                    break;
                case 2: // resolution, position, component, layer
                    foreach (int r in resolutions)
                        foreach (var (c, _, k) in EnumeratePositions(components, componentRange, [r], x0, y0, x1, y1))
                            foreach (var packet in AllLayers(c, r, k)) yield return packet;
                    break;
                case 3: // position, component, resolution, layer
                    foreach (var (c, r, k) in EnumeratePositions(components, componentRange, resolutions, x0, y0, x1, y1))
                        foreach (var packet in AllLayers(c, r, k)) yield return packet;
                    break;
                case 4: // component, position, resolution, layer
                    foreach (int component in componentRange)
                        foreach (var (c, r, k) in EnumeratePositions(components, [component], resolutions, x0, y0, x1, y1))
                            foreach (var packet in AllLayers(c, r, k)) yield return packet;
                    break;
                default:
                    throw new Jpeg2000Exception("Invalid progression order");
            }
        }
    }

    /// <summary>
    /// Visits precincts by the position of their top left corner on the reference grid (row by row), then by component and
    /// resolution level.
    /// </summary>
    private static IEnumerable<(int Component, int Resolution, int Precinct)> EnumeratePositions(TileComponent[] components, int[] componentRange,
        int[] resolutions, int x0, int y0, int x1, int y1)
    {
        // Size of the precincts on the reference grid. Only multiples of these sizes (and the tile origin) can match.
        long StepX(int c, int r) => (long)components[c].Component.StepX << (components[c].Resolutions[r].PrecinctWidthLog + components[c].Coding.Levels - r);
        long StepY(int c, int r) => (long)components[c].Component.StepY << (components[c].Resolutions[r].PrecinctHeightLog + components[c].Coding.Levels - r);
        var used = (from c in componentRange
                    from r in resolutions
                    where r < components[c].Resolutions.Length && components[c].Resolutions[r].Precincts.Length > 0
                    select (Component: c, Resolution: r, StepX: StepX(c, r), StepY: StepY(c, r))).ToArray();
        if (used.Length == 0) yield break;
        var stepsX = used.Select(u => u.StepX).Distinct().ToArray();
        var stepsY = used.Select(u => u.StepY).Distinct().ToArray();
        static long Next(long position, long[] steps)
        {
            long next = long.MaxValue;
            foreach (long step in steps) next = Math.Min(next, position - position % step + step);
            return next;
        }

        for (long y = y0; y < y1; y = Next(y, stepsY))
        {
            for (long x = x0; x < x1; x = Next(x, stepsX))
            {
                foreach (var (c, r, stepX, stepY) in used)
                {
                    var tc = components[c];
                    var res = tc.Resolutions[r];
                    int level = tc.Coding.Levels - r;
                    // A precinct that is cut off by the tile edge starts at the tile origin.
                    if (y % stepY != 0 && !(y == y0 && (((long)res.Y0 << level) & ((1L << (res.PrecinctHeightLog + level)) - 1)) != 0)) continue;
                    if (x % stepX != 0 && !(x == x0 && (((long)res.X0 << level) & ((1L << (res.PrecinctWidthLog + level)) - 1)) != 0)) continue;
                    int column = FloorShift(CeilShift(CeilDiv(x, tc.Component.StepX), level), res.PrecinctWidthLog) - FloorShift(res.X0, res.PrecinctWidthLog);
                    int row = FloorShift(CeilShift(CeilDiv(y, tc.Component.StepY), level), res.PrecinctHeightLog) - FloorShift(res.Y0, res.PrecinctHeightLog);
                    if ((uint)column < (uint)res.PrecinctsWide && (uint)row < (uint)res.PrecinctsHigh) yield return (c, r, row * res.PrecinctsWide + column);
                }
            }
        }
    }

    // ------------------------------------------------------------------ packets (B.9, B.10)

    private static void ReadPacket(CodingStyle coding, Precinct precinct, int layer, PacketBitReader header, PacketBitReader body)
    {
        body.SkipMarker(Sop, 6);
        var contributions = new List<(CodeBlock Block, J2kSegment Segment, int Passes, int Length)>();
        if (header.ReadBit() != 0)
        {
            foreach (var band in precinct.Bands)
            {
                for (int i = 0; i < band.Blocks.Length; i++) ReadBlockHeader(coding, band, i, layer, header, contributions);
            }
        }
        header.Align();
        header.SkipMarker(Eph, 2);
        precinct.NextLayer = layer + 1;

        foreach (var (block, segment, passes, length) in contributions)
        {
            if (length > body.End - body.Position) throw new PacketException("Unexpected end of packet data");
            segment.Passes += passes;
            segment.Length += length;
            if (length > 0) block.Chunks.Add((body.Position, length));
            body.Position += length;
        }
    }

    private static void ReadBlockHeader(CodingStyle coding, PrecinctBand band, int index, int layer, PacketBitReader header,
        List<(CodeBlock, J2kSegment, int, int)> contributions)
    {
        var block = band.Blocks[index];
        if (block.Included)
        {
            if (header.ReadBit() == 0) return;
        }
        else
        {
            if (!band.Inclusion.IsLessThan(header, index, layer + 1)) return;
            block.Included = true;
            int threshold = 1;
            while (!band.ZeroBitPlanes.IsLessThan(header, index, threshold))
                if (++threshold > 80) throw new PacketException("Invalid number of zero bit planes");
            block.ZeroBitPlanes = threshold - 1;
        }

        int passes = ReadPassCount(header);
        while (header.ReadBit() != 0) block.LengthBits++;
        // The passes are split at the points where the arithmetic coder was terminated.
        int pending = 0;
        while (passes > 0)
        {
            var segment = block.Segments.Count > 0 ? block.Segments[^1] : null;
            if (segment is null || segment.Passes + pending >= segment.MaxPasses)
            {
                segment = new J2kSegment { MaxPasses = GetMaxPasses(coding.BlockStyle, segment) };
                block.Segments.Add(segment);
                pending = 0;
            }
            int count = Math.Min(passes, segment.MaxPasses - segment.Passes);
            int length = header.ReadBits(block.LengthBits + BitOperations.Log2((uint)count));
            contributions.Add((block, segment, count, length));
            pending = count;
            passes -= count;
        }
    }

    private static int GetMaxPasses(J2kBlockStyle style, J2kSegment? previous)
    {
        if ((style & J2kBlockStyle.TerminateEachPass) != 0) return 1;
        if ((style & J2kBlockStyle.SelectiveBypass) == 0) return int.MaxValue;
        // Bypass: ten arithmetic coded passes, then alternating two raw passes and one arithmetic coded cleanup pass.
        return previous is null ? 10 : previous.MaxPasses is 1 or 10 ? 2 : 1;
    }

    /// <summary>Number of coding passes (table B.4).</summary>
    private static int ReadPassCount(PacketBitReader header)
    {
        if (header.ReadBit() == 0) return 1;
        if (header.ReadBit() == 0) return 2;
        int n = header.ReadBits(2);
        if (n < 3) return 3 + n;
        n = header.ReadBits(5);
        if (n < 31) return 6 + n;
        return 37 + header.ReadBits(7);
    }

    // ------------------------------------------------------------------ coefficients and samples

    private static void DecodeBlocks(TileComponent[] components, Parameters p, byte[] data)
    {
        var work = new List<(TileComponent Component, Band Band, CodeBlock Block, int RegionShift)>();
        for (int c = 0; c < components.Length; c++)
        {
            foreach (var resolution in components[c].Resolutions)
                foreach (var precinct in resolution.Precincts)
                    foreach (var band in precinct?.Bands ?? [])
                        foreach (var block in band.Blocks)
                            if (block.Segments.Exists(s => s.Passes > 0)) work.Add((components[c], band.Band, block, p.RegionShift[c]));
        }
        Parallel.ForEach(work, () => (Decoder: new J2kBlockDecoder(), Buffer: Array.Empty<byte>()), (item, _, state) =>
        {
            var (component, band, block, regionShift) = item;
            int length = block.Chunks.Sum(c => c.Length);
            if (state.Buffer.Length < length) state.Buffer = new byte[length * 2];
            int pos = 0;
            foreach (var (start, count) in block.Chunks)
            {
                data.AsSpan(start, count).CopyTo(state.Buffer.AsSpan(pos));
                pos += count;
            }
            DecodeBlock(component, band, block, regionShift, state.Decoder, state.Buffer);
            return state;
        }, _ => { });
    }

    private static void DecodeBlock(TileComponent component, Band band, CodeBlock block, int regionShift, J2kBlockDecoder decoder, byte[] data)
    {
        int bitPlanes = band.BitPlanes + regionShift - block.ZeroBitPlanes;
        if (bitPlanes is <= 0 or > 30) return; // more planes than 32-bit coefficients can hold only occur in corrupt files
        int width = block.X1 - block.X0, height = block.Y1 - block.Y0;
        decoder.Decode(width, height, band.Orientation, component.Coding.BlockStyle, bitPlanes, data, block.Segments);

        int stride = component.Width;
        float scale = band.StepSize * 0.5f; // the decoder returns one fractional bit
        for (int y = 0; y < height; y++)
        {
            int target = (band.TargetY + block.Y0 - band.Y0 + y) * stride + band.TargetX + block.X0 - band.X0;
            for (int x = 0; x < width; x++, target++)
            {
                int value = decoder.GetValue(x, y);
                if (value == 0) continue;
                // Region of interest (annex H): its coefficients were shifted above all background bit planes.
                if (regionShift is > 0 and < 31 && Math.Abs((long)value) >= 2L << regionShift) value = value < 0 ? -(-value >> regionShift) : value >> regionShift;
                if (component.Coding.Reversible) component.Integers[target] = value / 2;
                else component.Floats[target] = value * scale;
            }
        }
    }

    /// <summary>Converts the first three components back to RGB (annex G).</summary>
    private void InverseComponentTransform(TileComponent[] components)
    {
        if (components.Length < 3) return;
        var (c0, c1, c2) = (components[0], components[1], components[2]);
        if (c0.Width != c1.Width || c0.Width != c2.Width || c0.Height != c1.Height || c0.Height != c2.Height) return;
        if (c0.Coding.Reversible != c1.Coding.Reversible || c0.Coding.Reversible != c2.Coding.Reversible) return;
        UsesComponentTransform = true;
        if (c0.Coding.Reversible)
        {
            int[] a = c0.Integers, b = c1.Integers, c = c2.Integers;
            for (int i = 0; i < a.Length; i++)
            {
                int green = a[i] - ((b[i] + c[i]) >> 2);
                a[i] = c[i] + green;
                c[i] = b[i] + green;
                b[i] = green;
            }
        }
        else
        {
            float[] a = c0.Floats, b = c1.Floats, c = c2.Floats;
            for (int i = 0; i < a.Length; i++)
            {
                float y = a[i], cb = b[i], cr = c[i];
                a[i] = y + 1.402f * cr;
                b[i] = y - 0.344136f * cb - 0.714136f * cr;
                c[i] = y + 1.772f * cb;
            }
        }
    }

    private static void StoreSamples(TileComponent tile)
    {
        var component = tile.Component;
        // The level shift is undone for unsigned components (G.1) and introduced for signed ones, see J2kComponent.
        int offset = 1 << (component.Precision - 1), max = (int)((1L << component.Precision) - 1);
        // A single tile covers the whole component, so its buffer can be reused if it has the right type.
        if (component.Samples.Length == 0) component.Samples = tile.Coding.Reversible ? tile.Integers : new int[tile.Width * tile.Height];
        for (int y = 0; y < tile.Height; y++)
        {
            var target = component.Samples.AsSpan((tile.Y0 - component.Y0 + y) * component.Width + tile.X0 - component.X0, tile.Width);
            if (tile.Coding.Reversible)
            {
                var source = tile.Integers.AsSpan(y * tile.Width, tile.Width);
                for (int x = 0; x < target.Length; x++) target[x] = Math.Clamp(source[x] + offset, 0, max);
            }
            else
            {
                var source = tile.Floats.AsSpan(y * tile.Width, tile.Width);
                for (int x = 0; x < target.Length; x++) target[x] = (int)Math.Clamp(MathF.Floor(source[x] + 0.5f) + offset, 0, max);
            }
        }
    }
}
