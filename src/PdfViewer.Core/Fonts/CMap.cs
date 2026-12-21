using System.Collections.Concurrent;
using System.Text;
using PdfViewer.Core.Objects;
using PdfViewer.Core.Parsing;

namespace PdfViewer.Core.Fonts;

/// <summary>
/// Character map: splits byte strings into codes using codespace ranges and maps codes to CIDs and/or Unicode
/// (embedded CMaps, ToUnicode CMaps and the predefined Adobe CMaps bundled from pdf.js).
/// </summary>
internal sealed class CMap
{
    private static readonly ConcurrentDictionary<string, CMap?> s_predefined = new(StringComparer.Ordinal);

    private readonly List<(int Low, int High)>[] _codespaces = [[], [], [], []];
    private readonly Dictionary<int, int> _cids = [];
    private readonly Dictionary<int, string> _unicode = [];
    private bool _identity;

    public string Name { get; private set; } = "";
    public bool IsVertical { get; private set; }
    public bool IsIdentity => _identity;
    public bool HasCodespaces => _codespaces.Any(c => c.Count > 0);
    public int UnicodeCount => _unicode.Count;

    public static CMap CreateIdentity(bool vertical)
    {
        var map = new CMap { Name = vertical ? "Identity-V" : "Identity-H", IsVertical = vertical, _identity = true };
        map.AddCodespace(2, 0, 0xFFFF);
        return map;
    }

    private void AddCodespace(int bytes, int low, int high)
    {
        if (bytes is >= 1 and <= 4) _codespaces[bytes - 1].Add((low, high));
    }

    /// <summary>Reads the next character code (pdf.js CMap.readCharCode).</summary>
    public (int Code, int Length) ReadCharCode(ReadOnlySpan<byte> bytes, int offset)
    {
        if (!HasCodespaces)
            return offset + 1 < bytes.Length ? ((bytes[offset] << 8) | bytes[offset + 1], 2) : (bytes[offset], 1);
        int c = 0;
        for (int n = 0; n < 4; n++)
        {
            if (offset + n >= bytes.Length) break;
            c = (c << 8) | bytes[offset + n];
            foreach (var (low, high) in _codespaces[n])
                if (c >= low && c <= high) return (c, n + 1);
        }
        // No matching codespace: consume the shortest defined length (avoid desynchronizing multi-byte strings).
        for (int n = 0; n < 4; n++)
        {
            if (_codespaces[n].Count == 0) continue;
            int len = Math.Min(n + 1, bytes.Length - offset);
            int code = 0;
            for (int k = 0; k < len; k++) code = (code << 8) | bytes[offset + k];
            return (code, len);
        }
        return (bytes[offset], 1);
    }

    /// <summary>Maps a character code to a CID (identity when unmapped in identity CMaps).</summary>
    public int ToCid(int code)
    {
        if (_identity) return code;
        return _cids.TryGetValue(code, out var cid) ? cid : 0;
    }

    public bool TryGetCid(int code, out int cid)
    {
        if (_identity)
        {
            cid = code;
            return true;
        }
        return _cids.TryGetValue(code, out cid);
    }

    public string? ToUnicode(int code) => _unicode.TryGetValue(code, out var s) ? s : null;

    public IEnumerable<KeyValuePair<int, int>> CidMappings => _cids;

    // ------------------------------------------------------------------ embedded CMap parsing

    public static CMap? Parse(PdfObject? obj, bool forUnicode)
    {
        try
        {
            switch (obj)
            {
                case PdfName name:
                    return GetPredefined(name.Value);
                case PdfStream stream:
                    var map = new CMap();
                    map.ParseText(stream.GetData(), forUnicode);
                    if (stream.Dictionary.Get(PdfName.UseCMap) is { } use && Parse(use, forUnicode) is { } parent) map.Inherit(parent);
                    if (stream.Dictionary.GetInt(PdfName.WMode) == 1) map.IsVertical = true;
                    return map;
                default:
                    return null;
            }
        }
        catch (Exception ex) when (ex is PdfFormatException or IndexOutOfRangeException or ArgumentOutOfRangeException or InvalidDataException)
        {
            return null;
        }
    }

    private void Inherit(CMap parent)
    {
        for (int n = 0; n < 4; n++)
            foreach (var r in parent._codespaces[n])
                if (!_codespaces[n].Contains(r)) _codespaces[n].Add(r);
        foreach (var (k, v) in parent._cids) _cids.TryAdd(k, v);
        foreach (var (k, v) in parent._unicode) _unicode.TryAdd(k, v);
        if (parent._identity && _cids.Count == 0) _identity = true;
        IsVertical |= parent.IsVertical;
    }

    private static int ToInt(byte[] bytes)
    {
        int v = 0;
        foreach (var b in bytes) v = (v << 8) | b;
        return v;
    }

    private static string DecodeUtf16(byte[] bytes)
    {
        if (bytes.Length == 1) return ((char)bytes[0]).ToString();
        if (bytes.Length % 2 == 1) bytes = [0, .. bytes];
        return Encoding.BigEndianUnicode.GetString(bytes);
    }

    private void ParseText(byte[] data, bool forUnicode)
    {
        var lexer = new Lexer(data);
        var operands = new List<PdfObject>();
        PdfName? lastName = null;
        while (true)
        {
            PdfObject token;
            try
            {
                token = lexer.GetObject();
            }
            catch (PdfFormatException)
            {
                continue;
            }
            if (ReferenceEquals(token, PdfKeyword.Eof)) break;
            if (token is not PdfKeyword kw)
            {
                if (token is PdfName n)
                {
                    if (lastName?.Value == "CMapName") Name = n.Value;
                    lastName = n;
                }
                else if (token is PdfNumber num && lastName?.Value == "WMode")
                {
                    IsVertical = num.IntValue == 1;
                }
                operands.Add(token);
                continue;
            }
            switch (kw.Value)
            {
                case "begincodespacerange":
                    ReadPairs(lexer, "endcodespacerange", (a, b) => AddCodespace(a.Length, ToInt(a), ToInt(b)));
                    break;
                case "begincidrange":
                    ReadRanges(lexer, "endcidrange", (lo, hi, dst) =>
                    {
                        if (dst is PdfNumber start && hi - lo <= 0x10000)
                            for (int c = lo; c <= hi; c++) _cids[c] = start.IntValue + (c - lo);
                    });
                    break;
                case "begincidchar":
                    ReadChars(lexer, "endcidchar", (code, dst) =>
                    {
                        if (dst is PdfNumber cid) _cids[code] = cid.IntValue;
                    });
                    break;
                case "beginbfchar":
                    ReadChars(lexer, "endbfchar", (code, dst) =>
                    {
                        switch (dst)
                        {
                            case PdfString s:
                                _unicode[code] = DecodeUtf16(s.Bytes);
                                break;
                            case PdfName n when GlyphList.GetText(n.Value) is { } text:
                                _unicode[code] = text;
                                break;
                            case PdfNumber cid when !forUnicode:
                                _cids[code] = cid.IntValue;
                                break;
                        }
                    });
                    break;
                case "beginbfrange":
                    ReadRanges(lexer, "endbfrange", (lo, hi, dst) =>
                    {
                        if (hi - lo > 0x10000) return;
                        switch (dst)
                        {
                            case PdfString s when s.Bytes.Length > 0:
                            {
                                var bytes = (byte[])s.Bytes.Clone();
                                for (int c = lo; c <= hi; c++)
                                {
                                    _unicode[c] = DecodeUtf16(bytes);
                                    // Increment the last byte, carrying into the previous one (pdf.js mapBfRange).
                                    int last = bytes.Length - 1;
                                    if (++bytes[last] == 0 && last > 0) bytes[last - 1]++;
                                }
                                break;
                            }
                            case PdfArray arr:
                                for (int c = lo, i = 0; c <= hi && i < arr.Count; c++, i++)
                                    if (arr[i] is PdfString str) _unicode[c] = DecodeUtf16(str.Bytes);
                                break;
                        }
                    });
                    break;
                case "usecmap":
                    if (operands.Count > 0 && operands[^1] is PdfName useName && GetPredefined(useName.Value) is { } parent) Inherit(parent);
                    break;
            }
            operands.Clear();
        }
    }

    private static void ReadPairs(Lexer lexer, string end, Action<byte[], byte[]> onPair)
    {
        while (true)
        {
            var a = lexer.GetObject();
            if (a is PdfKeyword k && (k.Value == end || ReferenceEquals(k, PdfKeyword.Eof))) return;
            var b = lexer.GetObject();
            if (a is PdfString sa && b is PdfString sb) onPair(sa.Bytes, sb.Bytes);
        }
    }

    private static void ReadRanges(Lexer lexer, string end, Action<int, int, PdfObject> onRange)
    {
        var parser = new Parser(lexer);
        while (true)
        {
            var a = parser.GetObject();
            if (a is PdfKeyword k && (k.Value == end || ReferenceEquals(k, PdfKeyword.Eof))) return;
            var b = parser.GetObject();
            var dst = parser.GetObject();
            if (a is PdfString sa && b is PdfString sb) onRange(ToInt(sa.Bytes), ToInt(sb.Bytes), dst);
        }
    }

    private static void ReadChars(Lexer lexer, string end, Action<int, PdfObject> onChar)
    {
        var parser = new Parser(lexer);
        while (true)
        {
            var a = parser.GetObject();
            if (a is PdfKeyword k && (k.Value == end || ReferenceEquals(k, PdfKeyword.Eof))) return;
            var dst = parser.GetObject();
            if (a is PdfString sa) onChar(ToInt(sa.Bytes), dst);
        }
    }

    // ------------------------------------------------------------------ predefined (binary) CMaps

    public static CMap? GetPredefined(string name)
    {
        if (name is "Identity-H" or "Identity-V") return CreateIdentity(name == "Identity-V");
        return s_predefined.GetOrAdd(name, LoadPredefined);
    }

    private static CMap? LoadPredefined(string name)
    {
        using var stream = typeof(CMap).Assembly.GetManifestResourceStream("PdfViewer.Core.CMaps." + name);
        if (stream is null) return null;
        using var ms = new MemoryStream();
        stream.CopyTo(ms);
        var map = new CMap { Name = name };
        try
        {
            var useCMap = map.ReadBinary(ms.ToArray());
            if (useCMap is not null && GetPredefined(useCMap) is { } parent) map.Inherit(parent);
        }
        catch (Exception ex) when (ex is IndexOutOfRangeException or InvalidDataException)
        {
            return null;
        }
        return map;
    }

    private sealed class BinaryReader(byte[] data)
    {
        public int Pos;
        private readonly byte[] _tmp = new byte[19];

        public int ReadByte() => Pos < data.Length ? data[Pos++] : -1;

        public int ReadNumber()
        {
            int n = 0;
            bool last;
            do
            {
                int b = ReadByte();
                if (b < 0) throw new InvalidDataException("unexpected EOF in bcmap");
                last = (b & 0x80) == 0;
                n = (n << 7) | (b & 0x7F);
            } while (!last);
            return n;
        }

        public int ReadSigned()
        {
            int n = ReadNumber();
            return (n & 1) != 0 ? ~(n >>> 1) : n >>> 1;
        }

        public void ReadHex(byte[] num, int size)
        {
            Array.Copy(data, Pos, num, 0, size + 1);
            Pos += size + 1;
        }

        public void ReadHexNumber(byte[] num, int size)
        {
            int sp = 0;
            bool last;
            do
            {
                int b = ReadByte();
                if (b < 0) throw new InvalidDataException("unexpected EOF in bcmap");
                last = (b & 0x80) == 0;
                _tmp[sp++] = (byte)(b & 0x7F);
            } while (!last);
            int i = size, buffer = 0, bufferSize = 0;
            while (i >= 0)
            {
                while (bufferSize < 8 && sp > 0)
                {
                    buffer |= _tmp[--sp] << bufferSize;
                    bufferSize += 7;
                }
                num[i] = (byte)(buffer & 255);
                i--;
                buffer >>= 8;
                bufferSize -= 8;
            }
        }

        public void ReadHexSigned(byte[] num, int size)
        {
            ReadHexNumber(num, size);
            int sign = (num[size] & 1) != 0 ? 255 : 0;
            int c = 0;
            for (int i = 0; i <= size; i++)
            {
                c = ((c & 1) << 8) | num[i];
                num[i] = (byte)((c >> 1) ^ sign);
            }
        }

        public string ReadString()
        {
            int len = ReadNumber();
            var sb = new StringBuilder(len);
            for (int i = 0; i < len; i++) sb.Append((char)ReadNumber());
            return sb.ToString();
        }
    }

    private static int HexToInt(byte[] a, int size)
    {
        int n = 0;
        for (int i = 0; i <= size; i++) n = (n << 8) | a[i];
        return n;
    }

    private static void AddHex(byte[] a, byte[] b, int size)
    {
        int c = 0;
        for (int i = size; i >= 0; i--)
        {
            c += a[i] + b[i];
            a[i] = (byte)(c & 255);
            c >>= 8;
        }
    }

    private static void IncHex(byte[] a, int size)
    {
        int c = 1;
        for (int i = size; i >= 0 && c > 0; i--)
        {
            c += a[i];
            a[i] = (byte)(c & 255);
            c >>= 8;
        }
    }

    private string HexToUnicode(byte[] a, int size) => DecodeUtf16(a.AsSpan(0, size + 1).ToArray());

    /// <summary>Reads a pdf.js binary CMap (port of BinaryCMapReader.process). Returns the usecmap name.</summary>
    private string? ReadBinary(byte[] data)
    {
        var stream = new BinaryReader(data);
        int header = stream.ReadByte();
        IsVertical = (header & 1) != 0;
        string? useCMap = null;
        var start = new byte[16];
        var end = new byte[16];
        var chr = new byte[16];
        var charCode = new byte[16];
        var tmp = new byte[16];
        int b;
        while ((b = stream.ReadByte()) >= 0)
        {
            int type = b >> 5;
            if (type == 7)
            {
                switch (b & 0x1F)
                {
                    case 0:
                        stream.ReadString();
                        break;
                    case 1:
                        useCMap = stream.ReadString();
                        break;
                }
                continue;
            }
            bool sequence = (b & 0x10) != 0;
            int dataSize = b & 15;
            if (dataSize + 1 > 16) throw new InvalidDataException("bcmap: invalid dataSize");
            const int ucs2DataSize = 1;
            int subitems = stream.ReadNumber();
            int code;
            switch (type)
            {
                case 0:
                    stream.ReadHex(start, dataSize);
                    stream.ReadHexNumber(end, dataSize);
                    AddHex(end, start, dataSize);
                    AddCodespace(dataSize + 1, HexToInt(start, dataSize), HexToInt(end, dataSize));
                    for (int i = 1; i < subitems; i++)
                    {
                        IncHex(end, dataSize);
                        stream.ReadHexNumber(start, dataSize);
                        AddHex(start, end, dataSize);
                        stream.ReadHexNumber(end, dataSize);
                        AddHex(end, start, dataSize);
                        AddCodespace(dataSize + 1, HexToInt(start, dataSize), HexToInt(end, dataSize));
                    }
                    break;
                case 1:
                    stream.ReadHex(start, dataSize);
                    stream.ReadHexNumber(end, dataSize);
                    AddHex(end, start, dataSize);
                    stream.ReadNumber();
                    for (int i = 1; i < subitems; i++)
                    {
                        IncHex(end, dataSize);
                        stream.ReadHexNumber(start, dataSize);
                        AddHex(start, end, dataSize);
                        stream.ReadHexNumber(end, dataSize);
                        AddHex(end, start, dataSize);
                        stream.ReadNumber();
                    }
                    break;
                case 2:
                    stream.ReadHex(chr, dataSize);
                    code = stream.ReadNumber();
                    _cids[HexToInt(chr, dataSize)] = code;
                    for (int i = 1; i < subitems; i++)
                    {
                        IncHex(chr, dataSize);
                        if (!sequence)
                        {
                            stream.ReadHexNumber(tmp, dataSize);
                            AddHex(chr, tmp, dataSize);
                        }
                        code = stream.ReadSigned() + (code + 1);
                        _cids[HexToInt(chr, dataSize)] = code;
                    }
                    break;
                case 3:
                    stream.ReadHex(start, dataSize);
                    stream.ReadHexNumber(end, dataSize);
                    AddHex(end, start, dataSize);
                    code = stream.ReadNumber();
                    MapCidRange(HexToInt(start, dataSize), HexToInt(end, dataSize), code);
                    for (int i = 1; i < subitems; i++)
                    {
                        IncHex(end, dataSize);
                        if (!sequence)
                        {
                            stream.ReadHexNumber(start, dataSize);
                            AddHex(start, end, dataSize);
                        }
                        else
                        {
                            Array.Copy(end, start, start.Length);
                        }
                        stream.ReadHexNumber(end, dataSize);
                        AddHex(end, start, dataSize);
                        code = stream.ReadNumber();
                        MapCidRange(HexToInt(start, dataSize), HexToInt(end, dataSize), code);
                    }
                    break;
                case 4:
                    stream.ReadHex(chr, ucs2DataSize);
                    stream.ReadHex(charCode, dataSize);
                    _unicode[HexToInt(chr, ucs2DataSize)] = HexToUnicode(charCode, dataSize);
                    for (int i = 1; i < subitems; i++)
                    {
                        IncHex(chr, ucs2DataSize);
                        if (!sequence)
                        {
                            stream.ReadHexNumber(tmp, ucs2DataSize);
                            AddHex(chr, tmp, ucs2DataSize);
                        }
                        IncHex(charCode, dataSize);
                        stream.ReadHexSigned(tmp, dataSize);
                        AddHex(charCode, tmp, dataSize);
                        _unicode[HexToInt(chr, ucs2DataSize)] = HexToUnicode(charCode, dataSize);
                    }
                    break;
                case 5:
                    stream.ReadHex(start, ucs2DataSize);
                    stream.ReadHexNumber(end, ucs2DataSize);
                    AddHex(end, start, ucs2DataSize);
                    stream.ReadHex(charCode, dataSize);
                    MapBfRange(HexToInt(start, ucs2DataSize), HexToInt(end, ucs2DataSize), charCode, dataSize);
                    for (int i = 1; i < subitems; i++)
                    {
                        IncHex(end, ucs2DataSize);
                        if (!sequence)
                        {
                            stream.ReadHexNumber(start, ucs2DataSize);
                            AddHex(start, end, ucs2DataSize);
                        }
                        else
                        {
                            Array.Copy(end, start, start.Length);
                        }
                        stream.ReadHexNumber(end, ucs2DataSize);
                        AddHex(end, start, ucs2DataSize);
                        stream.ReadHex(charCode, dataSize);
                        MapBfRange(HexToInt(start, ucs2DataSize), HexToInt(end, ucs2DataSize), charCode, dataSize);
                    }
                    break;
                default:
                    throw new InvalidDataException("bcmap: unknown type " + type);
            }
        }
        return useCMap;
    }

    private void MapCidRange(int low, int high, int dstLow)
    {
        if (high - low > 0x10000) return;
        for (int c = low; c <= high; c++) _cids[c] = dstLow++;
    }

    private void MapBfRange(int low, int high, byte[] dst, int size)
    {
        if (high - low > 0x10000) return;
        var bytes = dst.AsSpan(0, size + 1).ToArray();
        for (int c = low; c <= high; c++)
        {
            _unicode[c] = DecodeUtf16(bytes);
            int last = bytes.Length - 1;
            if (++bytes[last] == 0 && last > 0) bytes[last - 1]++;
        }
    }
}
