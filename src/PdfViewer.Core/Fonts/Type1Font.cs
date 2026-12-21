using System.Collections.Concurrent;
using System.Globalization;
using System.Text;
using PdfViewer.Core.Fonts.Data;
using PdfViewer.Core.Graphics;

namespace PdfViewer.Core.Fonts;

/// <summary>Type 1 font program (PFA/PFB) with a charstring interpreter (parsing after pdf.js type1_parser.js).</summary>
internal sealed class Type1Font : IFontProgram
{
    private const int EexecKey = 55665, CharStringKey = 4330;

    private readonly Dictionary<string, byte[]> _charStrings = new(StringComparer.Ordinal);
    private readonly List<string> _glyphOrder = [];
    private readonly Dictionary<int, byte[]> _subrs = [];
    private readonly ConcurrentDictionary<string, (PdfPath Path, double Width)> _cache = new(StringComparer.Ordinal);

    private Type1Font() { }

    public Matrix FontMatrix { get; private set; } = new(0.001, 0, 0, 0.001, 0, 0);
    public string[]? BuiltInEncoding { get; private set; }
    public string? FontName { get; private set; }
    public int GlyphCount => _glyphOrder.Count;

    public static Type1Font? TryParse(byte[] data, int length1 = 0, int length2 = 0)
    {
        try
        {
            var font = new Type1Font();
            var (header, encrypted) = SplitSegments(data, length1, length2);
            if (header.Length == 0) return null;
            font.ParseHeader(header);
            if (encrypted.Length > 0)
            {
                var decrypted = DecryptEexec(encrypted);
                font.ParsePrivate(decrypted);
            }
            return font._charStrings.Count > 0 ? font : null;
        }
        catch (Exception ex) when (ex is IndexOutOfRangeException or ArgumentOutOfRangeException or FormatException)
        {
            return null;
        }
    }

    private static (byte[] Header, byte[] Encrypted) SplitSegments(byte[] data, int length1, int length2)
    {
        if (data.Length > 6 && data[0] == 0x80 && data[1] == 0x01)
        {
            // PFB: concatenate ASCII segments into the header (first) and binary segments into the eexec part.
            var header = new MemoryStream();
            var binary = new MemoryStream();
            int p = 0;
            bool seenBinary = false;
            while (p + 6 <= data.Length && data[p] == 0x80)
            {
                int type = data[p + 1];
                if (type == 3) break;
                int len = data[p + 2] | (data[p + 3] << 8) | (data[p + 4] << 16) | (data[p + 5] << 24);
                p += 6;
                len = Math.Min(len, data.Length - p);
                if (type == 1 && !seenBinary) header.Write(data, p, len);
                else if (type == 2)
                {
                    seenBinary = true;
                    binary.Write(data, p, len);
                }
                p += len;
            }
            return (header.ToArray(), binary.ToArray());
        }

        var span = data.AsSpan();
        int eexec = span.IndexOf("eexec"u8);
        if (eexec < 0) return (data, []);
        int start = eexec + 5;
        while (start < data.Length && (data[start] is 0x0D or 0x0A or 0x20 or 0x09)) start++;
        int end = length2 > 0 && start + length2 <= data.Length ? start + length2 : data.Length;
        return (data.AsSpan(0, start).ToArray(), data.AsSpan(start, end - start).ToArray());
    }

    private static bool IsHex(byte b) => b is >= (byte)'0' and <= (byte)'9' or >= (byte)'a' and <= (byte)'f' or >= (byte)'A' and <= (byte)'F';

    private static byte[] DecryptEexec(byte[] data)
    {
        bool isHex = data.Length >= 8;
        for (int i = 0; i < Math.Min(8, data.Length) && isHex; i++)
            if (!IsHex(data[i]) && !(i == 0 && Parsing.Lexer.IsWhiteSpace(data[i]))) isHex = false;
        if (isHex)
        {
            var bin = new List<byte>(data.Length / 2);
            int hi = -1;
            foreach (var b in data)
            {
                if (!IsHex(b)) continue;
                int v = b <= '9' ? b - '0' : (b | 0x20) - 'a' + 10;
                if (hi < 0) hi = v;
                else
                {
                    bin.Add((byte)((hi << 4) | v));
                    hi = -1;
                }
            }
            data = [.. bin];
        }
        return Decrypt(data, EexecKey, 4);
    }

    private static byte[] Decrypt(ReadOnlySpan<byte> data, int key, int discard)
    {
        if (discard < 0) return data.ToArray();
        int r = key;
        var output = new byte[Math.Max(0, data.Length - discard)];
        for (int i = 0; i < data.Length; i++)
        {
            int c = data[i];
            int plain = c ^ (r >> 8);
            r = ((c + r) * 52845 + 22719) & 0xFFFF;
            if (i >= discard) output[i - discard] = (byte)plain;
        }
        return output;
    }

    // ------------------------------------------------------------------ tokenizer

    private sealed class Tokenizer(byte[] data)
    {
        public int Pos;

        private static bool IsSpecial(byte c) => c is (byte)'/' or (byte)'[' or (byte)']' or (byte)'{' or (byte)'}' or (byte)'(' or (byte)')';

        public string? Next()
        {
            while (Pos < data.Length)
            {
                byte c = data[Pos];
                if (c == '%')
                {
                    while (Pos < data.Length && data[Pos] != '\n' && data[Pos] != '\r') Pos++;
                }
                else if (Parsing.Lexer.IsWhiteSpace(c)) Pos++;
                else break;
            }
            if (Pos >= data.Length) return null;
            if (IsSpecial(data[Pos])) return ((char)data[Pos++]).ToString();
            int start = Pos;
            while (Pos < data.Length && !Parsing.Lexer.IsWhiteSpace(data[Pos]) && !IsSpecial(data[Pos])) Pos++;
            return Encoding.Latin1.GetString(data, start, Pos - start);
        }

        public int NextInt() => int.TryParse(Next(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var v) ? v : 0;

        public byte[] ReadBinary(int length)
        {
            // A single space separates RD/-| from the binary data.
            Pos++;
            length = Math.Max(0, Math.Min(length, data.Length - Pos));
            var bytes = data.AsSpan(Pos, length).ToArray();
            Pos += length;
            return bytes;
        }

        public List<double> ReadNumberArray()
        {
            var list = new List<double>();
            var open = Next();
            if (open is not ("[" or "{")) return list;
            while (true)
            {
                var t = Next();
                if (t is null or "]" or "}") break;
                if (double.TryParse(t, NumberStyles.Float, CultureInfo.InvariantCulture, out var v)) list.Add(v);
            }
            return list;
        }
    }

    private void ParseHeader(byte[] header)
    {
        var tok = new Tokenizer(header);
        string? t;
        while ((t = tok.Next()) is not null)
        {
            if (t != "/") continue;
            switch (tok.Next())
            {
                case "FontMatrix":
                    var m = tok.ReadNumberArray();
                    if (m.Count == 6) FontMatrix = new Matrix(m[0], m[1], m[2], m[3], m[4], m[5]);
                    break;
                case "FontName":
                    if (tok.Next() == "/") FontName = tok.Next();
                    break;
                case "Encoding":
                    var arg = tok.Next();
                    if (arg is null) break;
                    if (!int.TryParse(arg, out int size))
                    {
                        BuiltInEncoding = arg == "StandardEncoding" ? EncodingTables.StandardEncoding : null;
                        break;
                    }
                    var enc = new string[256];
                    Array.Fill(enc, "");
                    for (int j = 0; j < size; j++)
                    {
                        t = tok.Next();
                        while (t is not null and not "dup" and not "def" and not "readonly") t = tok.Next();
                        if (t is null or "def" or "readonly") break;
                        int index = tok.NextInt();
                        if (tok.Next() != "/") continue;
                        var glyph = tok.Next() ?? "";
                        if ((uint)index < 256) enc[index] = glyph;
                        tok.Next(); // put
                    }
                    BuiltInEncoding = enc;
                    break;
            }
        }
    }

    private void ParsePrivate(byte[] data)
    {
        var tok = new Tokenizer(data);
        int lenIV = 4;
        string? t;
        while ((t = tok.Next()) is not null)
        {
            if (t != "/") continue;
            switch (tok.Next())
            {
                case "lenIV":
                    lenIV = tok.NextInt();
                    break;
                case "Subrs":
                {
                    tok.NextInt(); // count
                    tok.Next(); // array
                    while (tok.Next() == "dup")
                    {
                        int index = tok.NextInt();
                        int length = tok.NextInt();
                        tok.Next(); // RD or -|
                        var encoded = tok.ReadBinary(length);
                        _subrs[index] = Decrypt(encoded, CharStringKey, lenIV);
                        var after = tok.Next(); // NP / noaccess put
                        if (after == "noaccess") tok.Next();
                    }
                    break;
                }
                case "CharStrings":
                {
                    tok.Next(); // count
                    tok.Next(); // dict
                    tok.Next(); // dup
                    tok.Next(); // begin
                    while (true)
                    {
                        t = tok.Next();
                        if (t is null or "end") break;
                        if (t != "/") continue;
                        var glyph = tok.Next() ?? "";
                        int length = tok.NextInt();
                        tok.Next(); // RD or -|
                        var encoded = tok.ReadBinary(length);
                        if (!_charStrings.ContainsKey(glyph)) _glyphOrder.Add(glyph);
                        _charStrings[glyph] = Decrypt(encoded, CharStringKey, lenIV);
                        int save = tok.Pos;
                        var after = tok.Next(); // ND / noaccess def
                        if (after == "noaccess") tok.Next();
                        else if (after == "/") tok.Pos = save;
                    }
                    break;
                }
            }
        }
    }

    // ------------------------------------------------------------------ outlines

    public int GetGlyphIdByName(string name)
    {
        if (!_charStrings.ContainsKey(name)) return -1;
        return _glyphOrder.IndexOf(name);
    }

    public bool HasGlyph(string name) => _charStrings.ContainsKey(name);

    public string? GetGlyphName(int glyphId) => (uint)glyphId < (uint)_glyphOrder.Count ? _glyphOrder[glyphId] : null;

    public PdfPath? GetGlyphPath(int glyphId) => GetGlyphName(glyphId) is { } name ? GetGlyphPath(name) : null;

    public double GetAdvanceWidth(int glyphId) => GetGlyphName(glyphId) is { } name ? GetAdvanceWidth(name) : -1;

    public PdfPath? GetGlyphPath(string name) => Compile(name)?.Path;

    public double GetAdvanceWidth(string name) => Compile(name)?.Width ?? -1;

    private (PdfPath Path, double Width)? Compile(string name)
    {
        if (!_charStrings.ContainsKey(name)) return null;
        return _cache.GetOrAdd(name, n =>
        {
            var path = new PdfPath();
            var interp = new Type1Interpreter(this, path);
            try
            {
                interp.Run(n, 0, 0, 0);
            }
            catch (Exception ex) when (ex is IndexOutOfRangeException or InvalidOperationException or ArgumentOutOfRangeException)
            {
            }
            return (path, interp.Width);
        });
    }

    private sealed class Type1Interpreter(Type1Font font, PdfPath path)
    {
        private readonly double[] _stack = new double[64];
        private int _sp;
        private readonly Stack<double> _psStack = new();
        private double _x, _y, _sbx, _offsetX, _offsetY;
        private bool _flexing;
        private readonly List<(double X, double Y)> _flexPoints = [];

        public double Width { get; private set; }

        private void Push(double v)
        {
            if (_sp < _stack.Length) _stack[_sp++] = v;
        }

        private double Pop() => _sp > 0 ? _stack[--_sp] : 0;
        private double Arg(int i) => i < _sp ? _stack[i] : 0;

        public void Run(string glyph, double offsetX, double offsetY, int depth)
        {
            _offsetX = offsetX;
            _offsetY = offsetY;
            if (font._charStrings.TryGetValue(glyph, out var code)) Execute(code, depth);
        }

        private void MoveTo(double x, double y)
        {
            path.ClosePath();
            path.MoveTo(x + _offsetX, y + _offsetY);
        }

        private void LineTo(double x, double y) => path.LineTo(x + _offsetX, y + _offsetY);

        private void CurveTo(double x1, double y1, double x2, double y2, double x3, double y3) =>
            path.CurveTo(x1 + _offsetX, y1 + _offsetY, x2 + _offsetX, y2 + _offsetY, x3 + _offsetX, y3 + _offsetY);

        private bool Execute(byte[] code, int depth)
        {
            if (depth > 10) return true;
            int i = 0;
            while (i < code.Length)
            {
                int v = code[i++];
                if (v >= 32)
                {
                    if (v <= 246) Push(v - 139);
                    else if (v <= 250) Push((v - 247) * 256 + code[i++] + 108);
                    else if (v <= 254) Push(-(v - 251) * 256 - code[i++] - 108);
                    else
                    {
                        Push((code[i] << 24) | (code[i + 1] << 16) | (code[i + 2] << 8) | code[i + 3]);
                        i += 4;
                    }
                    continue;
                }
                switch (v)
                {
                    case 1: // hstem
                    case 3: // vstem
                        _sp = 0;
                        break;
                    case 4: // vmoveto
                        _y += Arg(0);
                        RMove();
                        _sp = 0;
                        break;
                    case 5: // rlineto
                        _x += Arg(0);
                        _y += Arg(1);
                        LineTo(_x, _y);
                        _sp = 0;
                        break;
                    case 6: // hlineto
                        _x += Arg(0);
                        LineTo(_x, _y);
                        _sp = 0;
                        break;
                    case 7: // vlineto
                        _y += Arg(0);
                        LineTo(_x, _y);
                        _sp = 0;
                        break;
                    case 8: // rrcurveto
                    {
                        double x1 = _x + Arg(0), y1 = _y + Arg(1), x2 = x1 + Arg(2), y2 = y1 + Arg(3);
                        _x = x2 + Arg(4);
                        _y = y2 + Arg(5);
                        CurveTo(x1, y1, x2, y2, _x, _y);
                        _sp = 0;
                        break;
                    }
                    case 9: // closepath
                        path.ClosePath();
                        _sp = 0;
                        break;
                    case 10: // callsubr
                    {
                        int n = (int)Pop();
                        if (font._subrs.TryGetValue(n, out var subr) && !Execute(subr, depth + 1)) return false;
                        break;
                    }
                    case 11: // return
                        return true;
                    case 13: // hsbw
                        _sbx = Arg(0);
                        Width = Arg(1);
                        _x = _sbx;
                        _y = 0;
                        _sp = 0;
                        break;
                    case 14: // endchar
                        path.ClosePath();
                        _sp = 0;
                        return false;
                    case 21: // rmoveto
                        _x += Arg(0);
                        _y += Arg(1);
                        RMove();
                        _sp = 0;
                        break;
                    case 22: // hmoveto
                        _x += Arg(0);
                        RMove();
                        _sp = 0;
                        break;
                    case 30: // vhcurveto
                    {
                        double x1 = _x, y1 = _y + Arg(0), x2 = x1 + Arg(1), y2 = y1 + Arg(2);
                        _x = x2 + Arg(3);
                        _y = y2;
                        CurveTo(x1, y1, x2, y2, _x, _y);
                        _sp = 0;
                        break;
                    }
                    case 31: // hvcurveto
                    {
                        double x1 = _x + Arg(0), y1 = _y, x2 = x1 + Arg(1), y2 = y1 + Arg(2);
                        _x = x2;
                        _y = y2 + Arg(3);
                        CurveTo(x1, y1, x2, y2, _x, _y);
                        _sp = 0;
                        break;
                    }
                    case 12:
                    {
                        int v2 = i < code.Length ? code[i++] : 0;
                        switch (v2)
                        {
                            case 0: // dotsection
                            case 1: // vstem3
                            case 2: // hstem3
                                _sp = 0;
                                break;
                            case 6: // seac
                            {
                                double asb = Arg(0), adx = Arg(1), ady = Arg(2);
                                int bchar = (int)Arg(3), achar = (int)Arg(4);
                                _sp = 0;
                                var baseName = EncodingTables.StandardEncoding[Math.Clamp(bchar, 0, 255)];
                                var accentName = EncodingTables.StandardEncoding[Math.Clamp(achar, 0, 255)];
                                new Type1Interpreter(font, path).Run(baseName, _offsetX, _offsetY, depth + 1);
                                new Type1Interpreter(font, path).Run(accentName, _offsetX + _sbx + adx - asb, _offsetY + ady, depth + 1);
                                return false;
                            }
                            case 7: // sbw
                                _sbx = Arg(0);
                                Width = Arg(2);
                                _x = _sbx;
                                _y = Arg(1);
                                _sp = 0;
                                break;
                            case 12: // div
                            {
                                double b = Pop(), a = Pop();
                                Push(b == 0 ? 0 : a / b);
                                break;
                            }
                            case 16: // callothersubr
                            {
                                int othersubr = (int)Pop();
                                int n = (int)Pop();
                                var args = new double[Math.Max(0, Math.Min(n, _sp))];
                                for (int k = args.Length - 1; k >= 0; k--) args[k] = Pop();
                                CallOtherSubr(othersubr, args);
                                break;
                            }
                            case 17: // pop
                                Push(_psStack.Count > 0 ? _psStack.Pop() : 0);
                                break;
                            case 33: // setcurrentpoint
                                _x = Arg(0);
                                _y = Arg(1);
                                _sp = 0;
                                break;
                            default:
                                _sp = 0;
                                break;
                        }
                        break;
                    }
                    default:
                        _sp = 0;
                        break;
                }
            }
            return true;
        }

        private void RMove()
        {
            if (_flexing) _flexPoints.Add((_x, _y));
            else MoveTo(_x, _y);
        }

        private void CallOtherSubr(int othersubr, double[] args)
        {
            _psStack.Clear();
            switch (othersubr)
            {
                case 0: // end flex
                    if (_flexPoints.Count >= 7)
                    {
                        var p = _flexPoints;
                        CurveTo(p[1].X, p[1].Y, p[2].X, p[2].Y, p[3].X, p[3].Y);
                        CurveTo(p[4].X, p[4].Y, p[5].X, p[5].Y, p[6].X, p[6].Y);
                    }
                    _flexing = false;
                    _flexPoints.Clear();
                    if (args.Length >= 3)
                    {
                        _psStack.Push(args[2]);
                        _psStack.Push(args[1]);
                    }
                    break;
                case 1: // start flex
                    _flexing = true;
                    _flexPoints.Clear();
                    break;
                case 2: // add flex point (recorded by the preceding rmoveto)
                    break;
                default:
                    for (int k = args.Length - 1; k >= 0; k--) _psStack.Push(args[k]);
                    break;
            }
        }
    }
}
