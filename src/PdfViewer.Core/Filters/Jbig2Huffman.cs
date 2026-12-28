namespace PdfViewer.Core.Filters;

internal sealed class Jbig2Exception(string message, Exception? innerException = null) : Exception(message, innerException);

/// <summary>Big-endian bit reader over a slice of a JBIG2 segment.</summary>
internal sealed class Jbig2BitReader(byte[] data, int start, int end)
{
    private int _pos = start, _bit;

    /// <summary>Index of the current byte; only meaningful after <see cref="Align"/>.</summary>
    public int Position => _pos;
    public byte[] Data => data;
    public int End => end;

    public int ReadBit()
    {
        if (_pos >= end) throw new Jbig2Exception("Unexpected end of segment data");
        int bit = (data[_pos] >> (7 - _bit)) & 1;
        if (++_bit == 8)
        {
            _bit = 0;
            _pos++;
        }
        return bit;
    }

    public uint ReadBits(int count)
    {
        uint value = 0;
        for (int i = 0; i < count; i++) value = (value << 1) | (uint)ReadBit();
        return value;
    }

    public void Align()
    {
        if (_bit == 0) return;
        _bit = 0;
        _pos++;
    }

    public void Skip(int bytes)
    {
        if (bytes < 0 || bytes > end - _pos) throw new Jbig2Exception("Invalid data length");
        _pos += bytes;
    }
}

/// <summary>JBIG2 Huffman table (ITU-T T.88, annex B): the standard tables B.1 to B.15 and tables transmitted in the stream.</summary>
internal sealed class Jbig2HuffmanTable
{
    private const int MaxCodeLength = 32;
    private static readonly Jbig2HuffmanTable?[] s_standard = new Jbig2HuffmanTable?[16];

    internal enum LineKind : byte { Normal, Lower, OutOfBand }

    /// <summary>One table line: codes of <paramref name="Length"/> bits followed by <paramref name="ExtraBits"/> offset bits.</summary>
    internal readonly record struct Line(int Low, int Length, int ExtraBits, LineKind Kind = LineKind.Normal);

    // Lines ordered by code (canonical order), plus the first code and first line per code length.
    private readonly Line[] _lines;
    private readonly uint[] _firstCode = new uint[MaxCodeLength + 1];
    private readonly int[] _firstLine = new int[MaxCodeLength + 2];

    public Jbig2HuffmanTable(IReadOnlyList<Line> lines)
    {
        var counts = new int[MaxCodeLength + 2];
        foreach (var line in lines)
        {
            if (line.Length is < 0 or > MaxCodeLength) throw new Jbig2Exception("Invalid Huffman code length");
            if (line.Length > 0) counts[line.Length]++;
        }
        // B.3: codes are assigned by increasing length, in table order within the same length.
        uint code = 0;
        int index = 0;
        for (int length = 1; length <= MaxCodeLength; length++)
        {
            code <<= 1;
            _firstCode[length] = code;
            _firstLine[length] = index;
            code += (uint)counts[length];
            index += counts[length];
        }
        _firstLine[MaxCodeLength + 1] = index;
        _lines = new Line[index];
        var next = (int[])_firstLine.Clone();
        foreach (var line in lines)
            if (line.Length > 0) _lines[next[line.Length]++] = line;
    }

    /// <summary>Decodes one value; returns false for the out-of-band value.</summary>
    public bool Decode(Jbig2BitReader reader, out int value)
    {
        uint code = 0;
        for (int length = 1; length <= MaxCodeLength; length++)
        {
            code = (code << 1) | (uint)reader.ReadBit();
            uint offset = code - _firstCode[length];
            if (code < _firstCode[length] || offset >= (uint)(_firstLine[length + 1] - _firstLine[length])) continue;
            var line = _lines[_firstLine[length] + (int)offset];
            if (line.Kind == LineKind.OutOfBand)
            {
                value = 0;
                return false;
            }
            int extra = (int)reader.ReadBits(line.ExtraBits);
            value = line.Kind == LineKind.Lower ? line.Low - extra : line.Low + extra;
            return true;
        }
        throw new Jbig2Exception("Invalid Huffman code");
    }

    /// <summary>Decodes a value where the out-of-band value is not allowed.</summary>
    public int Decode(Jbig2BitReader reader) =>
        Decode(reader, out int value) ? value : throw new Jbig2Exception("Unexpected out-of-band value");

    /// <summary>Reads a table segment (B.2).</summary>
    public static Jbig2HuffmanTable Parse(byte[] data, int start, int end)
    {
        var reader = new Jbig2BitReader(data, start, end);
        int flags = (int)reader.ReadBits(8);
        bool hasOutOfBand = (flags & 1) != 0;
        int prefixBits = ((flags >> 1) & 7) + 1;
        int rangeBits = ((flags >> 4) & 7) + 1;
        int low = (int)reader.ReadBits(32);
        int high = (int)reader.ReadBits(32);
        var lines = new List<Line>();
        for (long current = low; current < high;)
        {
            int length = (int)reader.ReadBits(prefixBits);
            int extraBits = (int)reader.ReadBits(rangeBits);
            if (extraBits > 32) throw new Jbig2Exception("Invalid Huffman range length");
            lines.Add(new Line((int)current, length, extraBits));
            current += 1L << extraBits;
        }
        lines.Add(new Line(low - 1, (int)reader.ReadBits(prefixBits), 32, LineKind.Lower));
        lines.Add(new Line(high, (int)reader.ReadBits(prefixBits), 32));
        if (hasOutOfBand) lines.Add(new Line(0, (int)reader.ReadBits(prefixBits), 0, LineKind.OutOfBand));
        return new Jbig2HuffmanTable(lines);
    }

    /// <summary>Returns standard table B.<paramref name="number"/> (1 to 15).</summary>
    public static Jbig2HuffmanTable Standard(int number) => s_standard[number] ??= new Jbig2HuffmanTable(GetStandardLines(number));

    internal static Line[] GetStandardLines(int number)
    {
        static Line L(int low, int length, int extraBits) => new(low, length, extraBits);
        static Line Lower(int low, int length) => new(low, length, 32, LineKind.Lower);
        static Line Oob(int length) => new(0, length, 0, LineKind.OutOfBand);
        return number switch
        {
            1 => [L(0, 1, 4), L(16, 2, 8), L(272, 3, 16), L(65808, 3, 32)],
            2 => [L(0, 1, 0), L(1, 2, 0), L(2, 3, 0), L(3, 4, 3), L(11, 5, 6), L(75, 6, 32), Oob(6)],
            3 => [L(-256, 8, 8), L(0, 1, 0), L(1, 2, 0), L(2, 3, 0), L(3, 4, 3), L(11, 5, 6), Lower(-257, 8), L(75, 7, 32), Oob(6)],
            4 => [L(1, 1, 0), L(2, 2, 0), L(3, 3, 0), L(4, 4, 3), L(12, 5, 6), L(76, 5, 32)],
            5 => [L(-255, 7, 8), L(1, 1, 0), L(2, 2, 0), L(3, 3, 0), L(4, 4, 3), L(12, 5, 6), Lower(-256, 7), L(76, 6, 32)],
            6 =>
            [
                L(-2048, 5, 10), L(-1024, 4, 9), L(-512, 4, 8), L(-256, 4, 7), L(-128, 5, 6), L(-64, 5, 5), L(-32, 4, 5), L(0, 2, 7),
                L(128, 3, 7), L(256, 3, 8), L(512, 4, 9), L(1024, 4, 10), Lower(-2049, 6), L(2048, 6, 32),
            ],
            7 =>
            [
                L(-1024, 4, 9), L(-512, 3, 8), L(-256, 4, 7), L(-128, 5, 6), L(-64, 5, 5), L(-32, 4, 5), L(0, 4, 5), L(32, 5, 5),
                L(64, 5, 6), L(128, 4, 7), L(256, 3, 8), L(512, 3, 9), L(1024, 3, 10), Lower(-1025, 5), L(2048, 5, 32),
            ],
            8 =>
            [
                L(-15, 8, 3), L(-7, 9, 1), L(-5, 8, 1), L(-3, 9, 0), L(-2, 7, 0), L(-1, 4, 0), L(0, 2, 1), L(2, 5, 0), L(3, 6, 0),
                L(4, 3, 4), L(20, 6, 1), L(22, 4, 4), L(38, 4, 5), L(70, 5, 6), L(134, 5, 7), L(262, 6, 7), L(390, 7, 8), L(646, 6, 10),
                Lower(-16, 9), L(1670, 9, 32), Oob(2),
            ],
            9 =>
            [
                L(-31, 8, 4), L(-15, 9, 2), L(-11, 8, 2), L(-7, 9, 1), L(-5, 7, 1), L(-3, 4, 1), L(-1, 3, 1), L(1, 3, 1), L(3, 5, 1),
                L(5, 6, 1), L(7, 3, 5), L(39, 6, 2), L(43, 4, 5), L(75, 4, 6), L(139, 5, 7), L(267, 5, 8), L(523, 6, 8), L(779, 7, 9),
                L(1291, 6, 11), Lower(-32, 9), L(3339, 9, 32), Oob(2),
            ],
            10 =>
            [
                L(-21, 7, 4), L(-5, 8, 0), L(-4, 7, 0), L(-3, 5, 0), L(-2, 2, 2), L(2, 5, 0), L(3, 6, 0), L(4, 7, 0), L(5, 8, 0),
                L(6, 2, 6), L(70, 5, 5), L(102, 6, 5), L(134, 6, 6), L(198, 6, 7), L(326, 6, 8), L(582, 6, 9), L(1094, 6, 10),
                L(2118, 7, 11), Lower(-22, 8), L(4166, 8, 32), Oob(2),
            ],
            11 =>
            [
                L(1, 1, 0), L(2, 2, 1), L(4, 4, 0), L(5, 4, 1), L(7, 5, 1), L(9, 5, 2), L(13, 6, 2), L(17, 7, 2), L(21, 7, 3),
                L(29, 7, 4), L(45, 7, 5), L(77, 7, 6), L(141, 7, 32),
            ],
            12 =>
            [
                L(1, 1, 0), L(2, 2, 0), L(3, 3, 1), L(5, 5, 0), L(6, 5, 1), L(8, 6, 1), L(10, 7, 0), L(11, 7, 1), L(13, 7, 2),
                L(17, 7, 3), L(25, 7, 4), L(41, 8, 5), L(73, 8, 32),
            ],
            13 =>
            [
                L(1, 1, 0), L(2, 3, 0), L(3, 4, 0), L(4, 5, 0), L(5, 4, 1), L(7, 3, 3), L(15, 6, 1), L(17, 6, 2), L(21, 6, 3),
                L(29, 6, 4), L(45, 6, 5), L(77, 7, 6), L(141, 7, 32),
            ],
            14 => [L(-2, 3, 0), L(-1, 3, 0), L(0, 1, 0), L(1, 3, 0), L(2, 3, 0)],
            15 =>
            [
                L(-24, 7, 4), L(-8, 6, 2), L(-4, 5, 1), L(-2, 4, 0), L(-1, 3, 0), L(0, 1, 0), L(1, 3, 0), L(2, 4, 0), L(3, 5, 1),
                L(5, 6, 2), L(9, 7, 4), Lower(-25, 7), L(25, 7, 32),
            ],
            _ => throw new ArgumentOutOfRangeException(nameof(number)),
        };
    }
}
