using System.Collections.Concurrent;
using PdfViewer.Core.Fonts.Data;
using PdfViewer.Core.Graphics;

namespace PdfViewer.Core.Fonts;

/// <summary>Compact Font Format parser with a Type 2 charstring interpreter (after pdf.js cff_parser.js / font_renderer.js).</summary>
internal sealed class CffFont : IFontProgram
{
    private readonly byte[] _data;
    private readonly byte[][] _charStrings;
    private readonly byte[][] _globalSubrs;
    private readonly byte[][] _localSubrs;
    private readonly int[] _fdSelect = [];
    private readonly (byte[][] Subrs, double DefaultWidth, double NominalWidth)[] _fdPrivates = [];
    private readonly ConcurrentDictionary<int, PdfPath?> _glyphCache = new();
    private readonly ConcurrentDictionary<int, double> _widthCache = new();
    private readonly string[] _strings;
    private readonly int[] _charset;
    private readonly double _defaultWidthX, _nominalWidthX;
    private Dictionary<string, int>? _nameToGid;
    private Dictionary<int, int>? _cidToGid;

    private CffFont(byte[] data)
    {
        _data = data;
        int hdrSize = data[2];
        int pos = hdrSize;
        var names = ReadIndex(ref pos);
        var topDicts = ReadIndex(ref pos);
        var stringIndex = ReadIndex(ref pos);
        _globalSubrs = ReadIndex(ref pos);
        _strings = stringIndex.Select(s => System.Text.Encoding.Latin1.GetString(s)).ToArray();
        FontName = names.Length > 0 ? System.Text.Encoding.Latin1.GetString(names[0]) : null;
        if (topDicts.Length == 0) throw new InvalidDataException("CFF: no top dict");

        var top = ParseDict(topDicts[0]);
        IsCidFont = top.ContainsKey(1230); // ROS
        if (top.TryGetValue(1207, out var fm) && fm.Length >= 6) // FontMatrix (12 7)
            FontMatrix = new Matrix(fm[0], fm[1], fm[2], fm[3], fm[4], fm[5]);
        else
            FontMatrix = new Matrix(0.001, 0, 0, 0.001, 0, 0);

        int charStringsOffset = top.TryGetValue(17, out var cso) && cso.Length > 0 ? (int)cso[0] : -1;
        if (charStringsOffset <= 0 || charStringsOffset >= data.Length) throw new InvalidDataException("CFF: no CharStrings");
        int csPos = charStringsOffset;
        _charStrings = ReadIndex(ref csPos);
        GlyphCount = _charStrings.Length;

        (_localSubrs, _defaultWidthX, _nominalWidthX) = ReadPrivate(top);

        if (IsCidFont && top.TryGetValue(1236, out var fdArrayOff) && fdArrayOff.Length > 0) // FDArray (12 36)
        {
            int fdPos = (int)fdArrayOff[0];
            var fdDicts = ReadIndex(ref fdPos);
            _fdPrivates = new (byte[][], double, double)[fdDicts.Length];
            for (int i = 0; i < fdDicts.Length; i++) _fdPrivates[i] = ReadPrivate(ParseDict(fdDicts[i]));
            if (top.TryGetValue(1237, out var fdSelOff) && fdSelOff.Length > 0) // FDSelect (12 37)
                _fdSelect = ReadFdSelect((int)fdSelOff[0]);
        }

        int charsetOffset = top.TryGetValue(15, out var cs) && cs.Length > 0 ? (int)cs[0] : 0;
        _charset = ReadCharset(charsetOffset);

        int encodingOffset = top.TryGetValue(16, out var enc) && enc.Length > 0 ? (int)enc[0] : 0;
        if (!IsCidFont) BuiltInEncoding = ReadEncoding(encodingOffset);
    }

    public static CffFont? TryParse(byte[] data)
    {
        if (data.Length < 4 || data[0] != 1) return null;
        try
        {
            return new CffFont(data);
        }
        catch (Exception ex) when (ex is IndexOutOfRangeException or ArgumentOutOfRangeException or InvalidDataException)
        {
            return null;
        }
    }

    public string? FontName { get; }
    public bool IsCidFont { get; }
    public int GlyphCount { get; }
    public Matrix FontMatrix { get; }

    /// <summary>Built-in encoding (code → glyph id) for name-keyed fonts.</summary>
    public Dictionary<int, int>? BuiltInEncoding { get; }

    // ------------------------------------------------------------------ structure parsing

    private byte[][] ReadIndex(ref int pos)
    {
        int count = (_data[pos] << 8) | _data[pos + 1];
        pos += 2;
        if (count == 0) return [];
        int offSize = _data[pos++];
        if (offSize is < 1 or > 4) throw new InvalidDataException("CFF: bad offSize");
        var offsets = new int[count + 1];
        for (int i = 0; i <= count; i++)
        {
            int v = 0;
            for (int k = 0; k < offSize; k++) v = (v << 8) | _data[pos++];
            offsets[i] = v;
        }
        int dataStart = pos - 1;
        var result = new byte[count][];
        for (int i = 0; i < count; i++)
        {
            int s = dataStart + offsets[i], e = dataStart + offsets[i + 1];
            s = Math.Clamp(s, 0, _data.Length);
            e = Math.Clamp(e, s, _data.Length);
            result[i] = _data.AsSpan(s, e - s).ToArray();
        }
        pos = Math.Min(_data.Length, dataStart + offsets[count]);
        return result;
    }

    /// <summary>Parses a DICT; two-byte operators are keyed as 1200 + second byte.</summary>
    private static Dictionary<int, double[]> ParseDict(byte[] dict)
    {
        var result = new Dictionary<int, double[]>();
        var operands = new List<double>();
        int i = 0;
        while (i < dict.Length)
        {
            int b0 = dict[i++];
            if (b0 <= 21)
            {
                int key = b0;
                if (b0 == 12 && i < dict.Length) key = 1200 + dict[i++];
                result[key] = [.. operands];
                operands.Clear();
            }
            else if (b0 == 28)
            {
                operands.Add((short)((dict[i] << 8) | dict[i + 1]));
                i += 2;
            }
            else if (b0 == 29)
            {
                operands.Add((dict[i] << 24) | (dict[i + 1] << 16) | (dict[i + 2] << 8) | dict[i + 3]);
                i += 4;
            }
            else if (b0 == 30)
            {
                var sb = new System.Text.StringBuilder();
                bool done = false;
                while (!done && i < dict.Length)
                {
                    int b = dict[i++];
                    foreach (int nibble in new[] { b >> 4, b & 15 })
                    {
                        if (nibble == 15)
                        {
                            done = true;
                            break;
                        }
                        sb.Append(nibble switch { 10 => ".", 11 => "E", 12 => "E-", 14 => "-", 13 => "", _ => nibble.ToString() });
                    }
                }
                operands.Add(double.TryParse(sb.ToString(), System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var v) ? v : 0);
            }
            else if (b0 >= 32 && b0 <= 246) operands.Add(b0 - 139);
            else if (b0 >= 247 && b0 <= 250) operands.Add((b0 - 247) * 256 + dict[i++] + 108);
            else if (b0 >= 251 && b0 <= 254) operands.Add(-(b0 - 251) * 256 - dict[i++] - 108);
        }
        return result;
    }

    private (byte[][] Subrs, double DefaultWidth, double NominalWidth) ReadPrivate(Dictionary<int, double[]> dict)
    {
        if (!dict.TryGetValue(18, out var priv) || priv.Length < 2) return ([], 0, 0);
        int size = (int)priv[0], offset = (int)priv[1];
        if (offset <= 0 || size <= 0 || offset + size > _data.Length) return ([], 0, 0);
        var pd = ParseDict(_data.AsSpan(offset, size).ToArray());
        byte[][] subrs = [];
        if (pd.TryGetValue(19, out var subrsOff) && subrsOff.Length > 0)
        {
            int sp = offset + (int)subrsOff[0];
            if (sp > 0 && sp < _data.Length) subrs = ReadIndex(ref sp);
        }
        double defaultWidth = pd.TryGetValue(20, out var dw) && dw.Length > 0 ? dw[0] : 0;
        double nominalWidth = pd.TryGetValue(21, out var nw) && nw.Length > 0 ? nw[0] : 0;
        return (subrs, defaultWidth, nominalWidth);
    }

    private int[] ReadFdSelect(int offset)
    {
        var result = new int[GlyphCount];
        int format = _data[offset];
        if (format == 0)
        {
            for (int i = 0; i < GlyphCount; i++) result[i] = _data[offset + 1 + i];
        }
        else if (format == 3)
        {
            int nRanges = (_data[offset + 1] << 8) | _data[offset + 2];
            int p = offset + 3;
            for (int r = 0; r < nRanges; r++)
            {
                int first = (_data[p] << 8) | _data[p + 1];
                int fd = _data[p + 2];
                int next = (_data[p + 3] << 8) | _data[p + 4];
                for (int g = first; g < next && g < GlyphCount; g++) result[g] = fd;
                p += 3;
            }
        }
        return result;
    }

    /// <summary>Glyph id → SID (or CID for CID fonts).</summary>
    private int[] ReadCharset(int offset)
    {
        var result = new int[GlyphCount];
        if (offset is 0 or 1 or 2 && !IsCidFont)
        {
            // Predefined charsets: ISOAdobe (0), Expert (1), ExpertSubset (2) — store names via negative markers.
            var names = offset switch { 1 => FontNameTables.ExpertCharset, 2 => FontNameTables.ExpertSubsetCharset, _ => FontNameTables.IsoAdobeCharset };
            for (int i = 0; i < GlyphCount; i++) result[i] = i < names.Length ? -(i + 1) : 0;
            _predefinedCharset = names;
            return result;
        }
        if (offset <= 2)
        {
            for (int i = 0; i < GlyphCount; i++) result[i] = i;
            return result;
        }
        int format = _data[offset];
        int p = offset + 1, gid = 1;
        switch (format)
        {
            case 0:
                while (gid < GlyphCount) result[gid++] = (_data[p++] << 8) | _data[p++];
                break;
            case 1:
            case 2:
                while (gid < GlyphCount && p < _data.Length)
                {
                    int first = (_data[p] << 8) | _data[p + 1];
                    p += 2;
                    int nLeft = format == 1 ? _data[p++] : (_data[p++] << 8) | _data[p++];
                    for (int k = 0; k <= nLeft && gid < GlyphCount; k++) result[gid++] = first + k;
                }
                break;
        }
        return result;
    }

    private string[]? _predefinedCharset;

    private Dictionary<int, int> ReadEncoding(int offset)
    {
        var map = new Dictionary<int, int>();
        if (offset is 0 or 1)
        {
            var names = offset == 0 ? EncodingTables.StandardEncoding : EncodingTables.ExpertEncoding;
            for (int code = 0; code < 256; code++)
            {
                if (names[code].Length == 0) continue;
                int gid = GetGlyphIdByName(names[code]);
                if (gid > 0) map[code] = gid;
            }
            return map;
        }
        int format = _data[offset];
        int p = offset + 1;
        switch (format & 0x7F)
        {
            case 0:
            {
                int nCodes = _data[p++];
                for (int i = 1; i <= nCodes; i++) map.TryAdd(_data[p++], i);
                break;
            }
            case 1:
            {
                int nRanges = _data[p++];
                int gid = 1;
                for (int r = 0; r < nRanges; r++)
                {
                    int first = _data[p++], nLeft = _data[p++];
                    for (int k = 0; k <= nLeft; k++) map.TryAdd(first + k, gid++);
                }
                break;
            }
        }
        if ((format & 0x80) != 0)
        {
            int nSups = _data[p++];
            for (int i = 0; i < nSups; i++)
            {
                int code = _data[p++];
                int sid = (_data[p++] << 8) | _data[p++];
                int gid = Array.IndexOf(_charset, sid);
                if (gid >= 0) map[code] = gid;
            }
        }
        return map;
    }

    public string GetString(int sid)
    {
        if (sid < 0) return "";
        if (sid < FontNameTables.CffStandardStrings.Length) return FontNameTables.CffStandardStrings[sid];
        int idx = sid - FontNameTables.CffStandardStrings.Length;
        return idx < _strings.Length ? _strings[idx] : "";
    }

    /// <summary>Glyph name for name-keyed fonts.</summary>
    public string GetGlyphName(int gid)
    {
        if ((uint)gid >= (uint)_charset.Length) return "";
        int sid = _charset[gid];
        if (sid < 0 && _predefinedCharset is not null) return -sid - 1 < _predefinedCharset.Length ? _predefinedCharset[-sid - 1] : "";
        return gid == 0 ? ".notdef" : GetString(sid);
    }

    public int GetGlyphIdByName(string name)
    {
        if (IsCidFont) return -1;
        _nameToGid ??= BuildNameMap();
        return _nameToGid.TryGetValue(name, out var gid) ? gid : -1;
    }

    private Dictionary<string, int> BuildNameMap()
    {
        var map = new Dictionary<string, int>(StringComparer.Ordinal);
        for (int gid = 0; gid < GlyphCount; gid++) map.TryAdd(GetGlyphName(gid), gid);
        return map;
    }

    /// <summary>CID → glyph id for CID-keyed fonts (identity for name-keyed fonts).</summary>
    public int GetGlyphIdForCid(int cid)
    {
        if (!IsCidFont) return cid < GlyphCount ? cid : 0;
        if (_cidToGid is null)
        {
            var map = new Dictionary<int, int>();
            for (int gid = 0; gid < _charset.Length; gid++) map.TryAdd(_charset[gid], gid);
            _cidToGid = map;
        }
        return _cidToGid.TryGetValue(cid, out var g) ? g : 0;
    }

    public IEnumerable<int> Cids => IsCidFont ? _charset : [];

    // ------------------------------------------------------------------ charstrings

    private static int Bias(int count) => count < 1240 ? 107 : count < 33900 ? 1131 : 32768;

    private (byte[][] Subrs, double DefaultWidth, double NominalWidth) PrivateFor(int gid)
    {
        if (IsCidFont && _fdPrivates.Length > 0)
        {
            int fd = (uint)gid < (uint)_fdSelect.Length ? _fdSelect[gid] : 0;
            if ((uint)fd < (uint)_fdPrivates.Length) return _fdPrivates[fd];
        }
        return (_localSubrs, _defaultWidthX, _nominalWidthX);
    }

    public PdfPath? GetGlyphPath(int glyphId)
    {
        if ((uint)glyphId >= (uint)GlyphCount) return null;
        return _glyphCache.GetOrAdd(glyphId, gid =>
        {
            var path = new PdfPath();
            var interp = new Type2Interpreter(this, path);
            try
            {
                interp.Run(gid, 0, 0, 0);
            }
            catch (Exception ex) when (ex is IndexOutOfRangeException or InvalidOperationException or ArgumentOutOfRangeException)
            {
            }
            _widthCache.TryAdd(gid, interp.Width);
            return path;
        });
    }

    public double GetAdvanceWidth(int glyphId)
    {
        if ((uint)glyphId >= (uint)GlyphCount) return -1;
        if (_widthCache.TryGetValue(glyphId, out var w)) return w;
        GetGlyphPath(glyphId);
        return _widthCache.TryGetValue(glyphId, out w) ? w : -1;
    }

    private sealed class Type2Interpreter(CffFont font, PdfPath path)
    {
        private readonly double[] _stack = new double[513];
        private int _sp;
        private double _x, _y;
        private int _stems;
        private bool _widthParsed;
        private readonly double[] _transient = new double[32];

        public double Width { get; private set; }

        private double Shift()
        {
            double v = _stack[0];
            Array.Copy(_stack, 1, _stack, 0, _sp - 1);
            _sp--;
            return v;
        }

        private double Pop() => _sp > 0 ? _stack[--_sp] : 0;

        private void Push(double v)
        {
            if (_sp < _stack.Length) _stack[_sp++] = v;
        }

        private void ParseWidth(int expectedArgs, int gid)
        {
            if (_widthParsed) return;
            _widthParsed = true;
            var priv = font.PrivateFor(gid);
            Width = _sp > expectedArgs ? priv.NominalWidth + _stack[0] : priv.DefaultWidth;
        }

        public void Run(int gid, double offsetX, double offsetY, int depth)
        {
            _x = offsetX;
            _y = offsetY;
            Parse(font._charStrings[gid], gid, depth);
        }

        private void MoveTo(double x, double y)
        {
            path.ClosePath();
            path.MoveTo(x, y);
        }

        private void Parse(byte[] code, int gid, int depth)
        {
            if (depth > 10) return;
            int i = 0;
            while (i < code.Length)
            {
                bool stackClean = false;
                int v = code[i++];
                double xa, xb, ya, yb, y1, y2, y3;
                switch (v)
                {
                    case 1: // hstem
                    case 3: // vstem
                    case 18: // hstemhm
                    case 23: // vstemhm
                        ParseWidth(_sp & ~1, gid);
                        _stems += _sp >> 1;
                        stackClean = true;
                        break;
                    case 4: // vmoveto
                        ParseWidth(1, gid);
                        _y += Pop();
                        MoveTo(_x, _y);
                        stackClean = true;
                        break;
                    case 5: // rlineto
                        while (_sp >= 2)
                        {
                            _x += Shift();
                            _y += Shift();
                            path.LineTo(_x, _y);
                        }
                        stackClean = true;
                        break;
                    case 6: // hlineto
                    case 7: // vlineto
                    {
                        bool horizontal = v == 6;
                        while (_sp > 0)
                        {
                            if (horizontal) _x += Shift();
                            else _y += Shift();
                            path.LineTo(_x, _y);
                            horizontal = !horizontal;
                        }
                        stackClean = true;
                        break;
                    }
                    case 8: // rrcurveto
                        while (_sp >= 6)
                        {
                            xa = _x + Shift(); ya = _y + Shift();
                            xb = xa + Shift(); yb = ya + Shift();
                            _x = xb + Shift(); _y = yb + Shift();
                            path.CurveTo(xa, ya, xb, yb, _x, _y);
                        }
                        stackClean = true;
                        break;
                    case 10: // callsubr
                    {
                        var subrs = font.PrivateFor(gid).Subrs;
                        int n = (int)Pop() + Bias(subrs.Length);
                        if ((uint)n < (uint)subrs.Length) Parse(subrs[n], gid, depth + 1);
                        break;
                    }
                    case 11: // return
                        return;
                    case 12:
                    {
                        v = i < code.Length ? code[i++] : 0;
                        switch (v)
                        {
                            case 34: // hflex
                                xa = _x + Shift(); xb = xa + Shift(); y1 = _y + Shift(); _x = xb + Shift();
                                path.CurveTo(xa, _y, xb, y1, _x, y1);
                                xa = _x + Shift(); xb = xa + Shift(); _x = xb + Shift();
                                path.CurveTo(xa, y1, xb, _y, _x, _y);
                                break;
                            case 35: // flex
                                xa = _x + Shift(); ya = _y + Shift(); xb = xa + Shift(); yb = ya + Shift(); _x = xb + Shift(); _y = yb + Shift();
                                path.CurveTo(xa, ya, xb, yb, _x, _y);
                                xa = _x + Shift(); ya = _y + Shift(); xb = xa + Shift(); yb = ya + Shift(); _x = xb + Shift(); _y = yb + Shift();
                                path.CurveTo(xa, ya, xb, yb, _x, _y);
                                Pop();
                                break;
                            case 36: // hflex1
                                xa = _x + Shift(); y1 = _y + Shift(); xb = xa + Shift(); y2 = y1 + Shift(); _x = xb + Shift();
                                path.CurveTo(xa, y1, xb, y2, _x, y2);
                                xa = _x + Shift(); xb = xa + Shift(); y3 = y2 + Shift(); _x = xb + Shift();
                                path.CurveTo(xa, y2, xb, y3, _x, _y);
                                break;
                            case 37: // flex1
                            {
                                double x0 = _x, y0 = _y;
                                xa = _x + Shift(); ya = _y + Shift(); xb = xa + Shift(); yb = ya + Shift(); _x = xb + Shift(); _y = yb + Shift();
                                path.CurveTo(xa, ya, xb, yb, _x, _y);
                                xa = _x + Shift(); ya = _y + Shift(); xb = xa + Shift(); yb = ya + Shift();
                                _x = xb;
                                _y = yb;
                                if (Math.Abs(_x - x0) > Math.Abs(_y - y0)) _x += Shift();
                                else _y += Shift();
                                path.CurveTo(xa, ya, xb, yb, _x, _y);
                                break;
                            }
                            // Arithmetic / storage operators (rarely used).
                            case 3: { double b = Pop(), a = Pop(); Push(a != 0 && b != 0 ? 1 : 0); break; }
                            case 4: { double b = Pop(), a = Pop(); Push(a != 0 || b != 0 ? 1 : 0); break; }
                            case 5: Push(Pop() == 0 ? 1 : 0); break;
                            case 9: Push(Math.Abs(Pop())); break;
                            case 10: { double b = Pop(), a = Pop(); Push(a + b); break; }
                            case 11: { double b = Pop(), a = Pop(); Push(a - b); break; }
                            case 12: { double b = Pop(), a = Pop(); Push(b == 0 ? 0 : a / b); break; }
                            case 14: Push(-Pop()); break;
                            case 15: { double b = Pop(), a = Pop(); Push(a == b ? 1 : 0); break; }
                            case 18: Pop(); break;
                            case 20: { int idx = (int)Pop(); double val = Pop(); if ((uint)idx < (uint)_transient.Length) _transient[idx] = val; break; }
                            case 21: { int idx = (int)Pop(); Push((uint)idx < (uint)_transient.Length ? _transient[idx] : 0); break; }
                            case 22: { double v2 = Pop(), v1 = Pop(), s2 = Pop(), s1 = Pop(); Push(v1 <= v2 ? s1 : s2); break; }
                            case 23: Push(0.5); break;
                            case 24: { double b = Pop(), a = Pop(); Push(a * b); break; }
                            case 26: Push(Math.Sqrt(Math.Max(0, Pop()))); break;
                            case 27: { double a = Pop(); Push(a); Push(a); break; }
                            case 28: { double b = Pop(), a = Pop(); Push(b); Push(a); break; }
                            case 29: { int idx = (int)Pop(); Push(idx >= 0 && idx < _sp ? _stack[_sp - 1 - idx] : 0); break; }
                            case 30:
                            {
                                int j = (int)Pop(), n = (int)Pop();
                                if (n > 0 && n <= _sp)
                                {
                                    j = ((j % n) + n) % n;
                                    var seg = _stack.AsSpan(_sp - n, n).ToArray();
                                    for (int k = 0; k < n; k++) _stack[_sp - n + (k + j) % n] = seg[k];
                                }
                                break;
                            }
                            default:
                                stackClean = true;
                                break;
                        }
                        if (v is 34 or 35 or 36 or 37) stackClean = true;
                        break;
                    }
                    case 14: // endchar
                        ParseWidth(_sp >= 4 ? 4 : 0, gid);
                        if (_sp >= 4)
                        {
                            // seac-like accented character composition.
                            int achar = (int)Pop(), bchar = (int)Pop();
                            double ady = Pop(), adx = Pop();
                            int baseGid = font.GetGlyphIdByName(Data.EncodingTables.StandardEncoding[Math.Clamp(bchar, 0, 255)]);
                            int accentGid = font.GetGlyphIdByName(Data.EncodingTables.StandardEncoding[Math.Clamp(achar, 0, 255)]);
                            if (baseGid > 0)
                            {
                                var sub = new Type2Interpreter(font, path) { _widthParsed = true };
                                sub.Run(baseGid, 0, 0, depth + 1);
                            }
                            if (accentGid > 0)
                            {
                                var sub = new Type2Interpreter(font, path) { _widthParsed = true };
                                sub.Run(accentGid, adx, ady, depth + 1);
                            }
                        }
                        path.ClosePath();
                        return;
                    case 19: // hintmask
                    case 20: // cntrmask
                        ParseWidth(_sp & ~1, gid);
                        _stems += _sp >> 1;
                        i += (_stems + 7) >> 3;
                        stackClean = true;
                        break;
                    case 21: // rmoveto
                        ParseWidth(2, gid);
                        _y += Pop();
                        _x += Pop();
                        MoveTo(_x, _y);
                        stackClean = true;
                        break;
                    case 22: // hmoveto
                        ParseWidth(1, gid);
                        _x += Pop();
                        MoveTo(_x, _y);
                        stackClean = true;
                        break;
                    case 24: // rcurveline
                        while (_sp > 2)
                        {
                            xa = _x + Shift(); ya = _y + Shift(); xb = xa + Shift(); yb = ya + Shift(); _x = xb + Shift(); _y = yb + Shift();
                            path.CurveTo(xa, ya, xb, yb, _x, _y);
                        }
                        _x += Shift();
                        _y += Shift();
                        path.LineTo(_x, _y);
                        stackClean = true;
                        break;
                    case 25: // rlinecurve
                        while (_sp > 6)
                        {
                            _x += Shift();
                            _y += Shift();
                            path.LineTo(_x, _y);
                        }
                        xa = _x + Shift(); ya = _y + Shift(); xb = xa + Shift(); yb = ya + Shift(); _x = xb + Shift(); _y = yb + Shift();
                        path.CurveTo(xa, ya, xb, yb, _x, _y);
                        stackClean = true;
                        break;
                    case 26: // vvcurveto
                        if (_sp % 2 != 0) _x += Shift();
                        while (_sp >= 4)
                        {
                            xa = _x; ya = _y + Shift(); xb = xa + Shift(); yb = ya + Shift(); _x = xb; _y = yb + Shift();
                            path.CurveTo(xa, ya, xb, yb, _x, _y);
                        }
                        stackClean = true;
                        break;
                    case 27: // hhcurveto
                        if (_sp % 2 != 0) _y += Shift();
                        while (_sp >= 4)
                        {
                            xa = _x + Shift(); ya = _y; xb = xa + Shift(); yb = ya + Shift(); _x = xb + Shift(); _y = yb;
                            path.CurveTo(xa, ya, xb, yb, _x, _y);
                        }
                        stackClean = true;
                        break;
                    case 28: // shortint
                        if (i + 1 < code.Length) Push((short)((code[i] << 8) | code[i + 1]));
                        i += 2;
                        break;
                    case 29: // callgsubr
                    {
                        var gsubrs = font._globalSubrs;
                        int n = (int)Pop() + Bias(gsubrs.Length);
                        if ((uint)n < (uint)gsubrs.Length) Parse(gsubrs[n], gid, depth + 1);
                        break;
                    }
                    case 30: // vhcurveto
                    case 31: // hvcurveto
                    {
                        bool vertical = v == 30;
                        while (_sp >= 4)
                        {
                            if (vertical)
                            {
                                xa = _x; ya = _y + Shift(); xb = xa + Shift(); yb = ya + Shift(); _x = xb + Shift();
                                _y = yb + (_sp == 1 ? Shift() : 0);
                            }
                            else
                            {
                                xa = _x + Shift(); ya = _y; xb = xa + Shift(); yb = ya + Shift(); _y = yb + Shift();
                                _x = xb + (_sp == 1 ? Shift() : 0);
                            }
                            path.CurveTo(xa, ya, xb, yb, _x, _y);
                            vertical = !vertical;
                        }
                        stackClean = true;
                        break;
                    }
                    default:
                        if (v < 32) break; // reserved operator: ignore
                        if (v < 247) Push(v - 139);
                        else if (v < 251) Push((v - 247) * 256 + code[i++] + 108);
                        else if (v < 255) Push(-(v - 251) * 256 - code[i++] - 108);
                        else
                        {
                            Push(((code[i] << 24) | (code[i + 1] << 16) | (code[i + 2] << 8) | code[i + 3]) / 65536.0);
                            i += 4;
                        }
                        break;
                }
                if (stackClean) _sp = 0;
            }
        }
    }
}
