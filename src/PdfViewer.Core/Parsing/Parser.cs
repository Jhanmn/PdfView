using PdfViewer.Core.Objects;
using PdfViewer.Core.Security;

namespace PdfViewer.Core.Parsing;

/// <summary>Builds PDF objects from lexer tokens (port of pdf.js core/parser.js Parser).</summary>
internal sealed class Parser
{
    private readonly Lexer _lexer;
    private readonly IPdfObjectResolver? _resolver;
    private readonly bool _allowStreams;
    private readonly bool _recoveryMode;
    private PdfObject? _buf1;
    private PdfObject? _buf2;

    public Parser(Lexer lexer, IPdfObjectResolver? resolver = null, bool allowStreams = false, bool recoveryMode = false)
    {
        _lexer = lexer;
        _resolver = resolver;
        _allowStreams = allowStreams;
        _recoveryMode = recoveryMode;
        Refill();
    }

    public Lexer Lexer => _lexer;
    internal PdfObject? Buffer1 => _buf1;
    internal PdfObject? Buffer2 => _buf2;

    private void Refill()
    {
        _buf1 = _lexer.GetObject();
        _buf2 = _lexer.GetObject();
    }

    private void Shift()
    {
        if (ReferenceEquals(_buf2, PdfKeyword.ID))
        {
            _buf1 = _buf2;
            _buf2 = null;
        }
        else
        {
            _buf1 = _buf2;
            _buf2 = _lexer.GetObject();
        }
    }

    private bool TryShift()
    {
        try
        {
            Shift();
            return true;
        }
        catch (PdfFormatException)
        {
            return false;
        }
    }

    public PdfObject GetObject(CipherTransform? cipher = null)
    {
        var buf1 = _buf1!;
        Shift();
        if (buf1 is PdfKeyword kw)
        {
            if (ReferenceEquals(kw, PdfKeyword.BI)) return MakeInlineImage();
            if (ReferenceEquals(kw, PdfKeyword.ArrayStart))
            {
                var items = new List<PdfObject>();
                while (!ReferenceEquals(_buf1, PdfKeyword.ArrayEnd) && !ReferenceEquals(_buf1, PdfKeyword.Eof))
                    items.Add(GetObject(cipher));
                if (ReferenceEquals(_buf1, PdfKeyword.Eof))
                {
                    if (_recoveryMode) return new PdfArray(items, _resolver);
                    throw new PdfFormatException("End of file inside array.");
                }
                Shift();
                return new PdfArray(items, _resolver);
            }
            if (ReferenceEquals(kw, PdfKeyword.DictStart))
            {
                var dict = new PdfDictionary(_resolver);
                while (!ReferenceEquals(_buf1, PdfKeyword.DictEnd) && !ReferenceEquals(_buf1, PdfKeyword.Eof))
                {
                    if (_buf1 is not PdfName key)
                    {
                        Shift();
                        continue;
                    }
                    Shift();
                    if (ReferenceEquals(_buf1, PdfKeyword.Eof)) break;
                    dict.Set(key, GetObject(cipher));
                }
                if (ReferenceEquals(_buf1, PdfKeyword.Eof))
                {
                    if (_recoveryMode) return dict;
                    throw new PdfFormatException("End of file inside dictionary.");
                }
                if (ReferenceEquals(_buf2, PdfKeyword.Stream))
                    return _allowStreams ? MakeStream(dict, cipher) : dict;
                Shift();
                return dict;
            }
            return buf1;
        }

        if (buf1 is PdfNumber n && n.IsInteger)
        {
            if (_buf1 is PdfNumber gen && gen.IsInteger && ReferenceEquals(_buf2, PdfKeyword.R))
            {
                var reference = new PdfReference(n.IntValue, gen.IntValue);
                Shift();
                Shift();
                return reference;
            }
            return buf1;
        }

        if (buf1 is PdfString s && cipher is not null)
            return new PdfString(cipher.DecryptString(s.Bytes), s.IsHex);

        return buf1;
    }

    private PdfStream MakeStream(PdfDictionary dict, CipherTransform? cipher)
    {
        var lexer = _lexer;
        lexer.SkipToNextLine();
        int startPos = lexer.CurrentPosition;
        if (lexer.CurrentChar < 0) startPos = lexer.End;

        int length = dict.Get(PdfName.Length) is PdfNumber ln && ln.IsInteger && ln.Value >= 0 ? ln.IntValue : 0;
        bool ok = false;
        if ((long)startPos + length <= lexer.End)
        {
            lexer.Seek(startPos + length);
            if (TryShift() && ReferenceEquals(_buf2, PdfKeyword.EndStream))
            {
                Shift();
                ok = true;
            }
        }
        if (!ok)
        {
            length = FindStreamLength(startPos);
            if (length < 0)
            {
                if (!_recoveryMode) throw new PdfFormatException("Missing endstream command.");
                length = lexer.End - startPos;
                lexer.Seek(lexer.End);
                _buf1 = PdfKeyword.Eof;
                _buf2 = PdfKeyword.Eof;
            }
            else
            {
                lexer.Seek(startPos + length);
                Shift();
                Shift();
            }
        }
        Shift();

        var data = new ReadOnlyMemory<byte>(lexer.Data, startPos, Math.Max(0, Math.Min(length, lexer.End - startPos)));
        Func<byte[], byte[]>? decryptor = cipher is null ? null : cipher.DecryptStream;
        return new PdfStream(dict, data, decryptor);
    }

    /// <summary>Scans for "endstream" (tolerating common misspellings) starting at <paramref name="startPos"/>.</summary>
    private int FindStreamLength(int startPos)
    {
        var data = _lexer.Data;
        int end = _lexer.End;
        ReadOnlySpan<byte> endBytes = "end"u8;
        for (int pos = startPos; pos + 9 <= end; pos++)
        {
            if (data[pos] != endBytes[0] || data[pos + 1] != endBytes[1] || data[pos + 2] != endBytes[2]) continue;
            var rest = data.AsSpan(pos + 3, Math.Min(7, end - pos - 3));
            if (rest.StartsWith("stream"u8) || rest.StartsWith("steam"u8) || rest.StartsWith("strea"u8) && rest.Length > 5 && Lexer.IsWhiteSpace(rest[5]))
                return pos - startPos;
        }
        return -1;
    }

    private PdfStream MakeInlineImage()
    {
        var dict = new PdfDictionary(_resolver);
        while (!ReferenceEquals(_buf1, PdfKeyword.ID) && !ReferenceEquals(_buf1, PdfKeyword.Eof))
        {
            if (_buf1 is not PdfName key) throw new PdfFormatException("Dictionary key must be a name object");
            Shift();
            if (ReferenceEquals(_buf1, PdfKeyword.Eof)) break;
            dict.Set(key, GetObject());
        }

        string? filterName = dict.Get(PdfName.Filter, PdfName.F) switch
        {
            PdfName fn => fn.Value,
            PdfArray fa when fa.Count > 0 && fa[0] is PdfName f0 => f0.Value,
            _ => null,
        };

        var lexer = _lexer;
        var data = lexer.Data;
        int startPos = Math.Min(lexer.StreamPosition, lexer.End);
        int length = filterName switch
        {
            "DCT" or "DCTDecode" => FindDctEnd(startPos),
            "A85" or "ASCII85Decode" => FindAscii85End(startPos),
            "AHx" or "ASCIIHexDecode" => FindAsciiHexEnd(startPos),
            null => FindRawImageEnd(dict, startPos),
            _ => -1,
        };
        if (length < 0) length = FindDefaultEnd(startPos);

        // Position the lexer right after the "EI" keyword.
        int eiPos = FindEI(startPos + length);
        int resume = eiPos >= 0 ? eiPos + 2 : Math.Min(startPos + length, lexer.End);
        lexer.Seek(resume);
        _buf1 = PdfKeyword.EI;
        _buf2 = lexer.GetObject();
        return new PdfStream(dict, new ReadOnlyMemory<byte>(data, startPos, Math.Max(0, Math.Min(length, lexer.End - startPos))));
    }

    private int FindEI(int from)
    {
        var data = _lexer.Data;
        int end = _lexer.End;
        for (int i = from; i + 1 < end && i < from + 512; i++)
        {
            if (data[i] == (byte)'E' && data[i + 1] == (byte)'I' && (i + 2 >= end || Lexer.CharClass[data[i + 2]] != 0))
                return i;
        }
        return -1;
    }

    /// <summary>For unfiltered images the exact data size is known from the dictionary.</summary>
    private int FindRawImageEnd(PdfDictionary dict, int startPos)
    {
        int w = dict.Get(PdfName.Width, PdfName.W).AsInt();
        int h = dict.Get(PdfName.Height, PdfName.H).AsInt();
        bool isMask = dict.Get(PdfName.ImageMask, PdfName.IM) is PdfBoolean { Value: true };
        int bpc = isMask ? 1 : dict.Get(PdfName.BitsPerComponent, PdfName.BPC).AsInt(8);
        int comps = isMask ? 1 : (dict.Get(PdfName.ColorSpace, PdfName.CS) switch
        {
            PdfName { Value: "DeviceRGB" or "RGB" or "CalRGB" } => 3,
            PdfName { Value: "DeviceCMYK" or "CMYK" } => 4,
            PdfName { Value: "DeviceGray" or "G" or "CalGray" } => 1,
            PdfArray { Count: > 0 } arr when arr[0] is PdfName { Value: "I" or "Indexed" } => 1,
            null => 1,
            _ => -1,
        });
        if (w <= 0 || h <= 0 || bpc <= 0 || comps <= 0) return -1;
        long size = (long)((w * comps * bpc + 7) / 8) * h;
        if (startPos + size > _lexer.End) return -1;
        int p = (int)(startPos + size);
        var data = _lexer.Data;
        while (p < _lexer.End && Lexer.IsWhiteSpace(data[p])) p++;
        return p + 1 < _lexer.End && data[p] == (byte)'E' && data[p + 1] == (byte)'I' ? (int)size : -1;
    }

    private int FindDctEnd(int startPos)
    {
        var data = _lexer.Data;
        int end = _lexer.End;
        int p = startPos;
        while (p < end)
        {
            if (data[p++] != 0xFF || p >= end) continue;
            int marker = data[p++];
            switch (marker)
            {
                case 0x00:
                    break;
                case 0xFF:
                    p--;
                    break;
                case 0xD9:
                    return p - startPos;
                case >= 0xC0 and <= 0xCF when marker != 0xC8:
                case >= 0xDA and <= 0xEF:
                case 0xFE:
                    if (p + 1 >= end) return -1;
                    int markerLength = (data[p] << 8) | data[p + 1];
                    p += markerLength > 2 ? markerLength : 0;
                    break;
            }
        }
        return -1;
    }

    private int FindAscii85End(int startPos)
    {
        var data = _lexer.Data;
        int end = _lexer.End;
        for (int p = startPos; p < end; p++)
        {
            if (data[p] != (byte)'~') continue;
            int q = p + 1;
            while (q < end && Lexer.IsWhiteSpace(data[q])) q++;
            if (q < end && data[q] == (byte)'>') return q + 1 - startPos;
        }
        return -1;
    }

    private int FindAsciiHexEnd(int startPos)
    {
        int idx = Array.IndexOf(_lexer.Data, (byte)'>', startPos, _lexer.End - startPos);
        return idx < 0 ? -1 : idx + 1 - startPos;
    }

    /// <summary>Heuristic search for "EI" followed by valid content operators (pdf.js findDefaultInlineStreamEnd).</summary>
    private int FindDefaultEnd(int startPos)
    {
        var data = _lexer.Data;
        int end = _lexer.End;
        int lastCandidate = -1;
        for (int p = startPos; p + 2 < end; p++)
        {
            if (data[p] != (byte)'E' || data[p + 1] != (byte)'I') continue;
            int after = data[p + 2];
            if (after != 0x20 && after != 0x0A && after != 0x0D) continue;
            lastCandidate = p;
            if (LooksLikeContent(p + 3))
            {
                int len = p - startPos;
                if (len > 0 && Lexer.IsWhiteSpace(data[p - 1])) len--;
                return len;
            }
        }
        if (lastCandidate >= 0) return lastCandidate - startPos;
        return end - startPos;
    }

    private bool LooksLikeContent(int pos)
    {
        var data = _lexer.Data;
        int end = Math.Min(_lexer.End, pos + 15);
        for (int i = pos; i < end; i++)
        {
            byte ch = data[i];
            if (ch == 0 && i + 1 < end && data[i + 1] != 0) continue;
            if (ch != 0x0A && ch != 0x0D && (ch < 0x20 || ch > 0x7F)) return false;
        }
        try
        {
            var tmp = new Lexer(data, pos, Math.Min(_lexer.End, pos + 75), ContentOperators.Known);
            int numArgs = 0;
            while (true)
            {
                var obj = tmp.GetObject();
                if (ReferenceEquals(obj, PdfKeyword.Eof)) return true;
                if (obj is PdfKeyword k)
                {
                    if (!ContentOperators.ArgCounts.TryGetValue(k.Value, out var info)) return false;
                    return info.Variable ? numArgs <= info.Count : numArgs == info.Count;
                }
                numArgs++;
            }
        }
        catch (PdfFormatException)
        {
            return false;
        }
    }
}

/// <summary>Content stream operator table (names and operand counts, as in pdf.js OPS map).</summary>
internal static class ContentOperators
{
    public static readonly Dictionary<string, (int Count, bool Variable)> ArgCounts = new(StringComparer.Ordinal)
    {
        ["w"] = (1, false), ["J"] = (1, false), ["j"] = (1, false), ["M"] = (1, false), ["d"] = (2, false), ["ri"] = (1, false),
        ["i"] = (1, false), ["gs"] = (1, false), ["q"] = (0, false), ["Q"] = (0, false), ["cm"] = (6, false), ["m"] = (2, false),
        ["l"] = (2, false), ["c"] = (6, false), ["v"] = (4, false), ["y"] = (4, false), ["h"] = (0, false), ["re"] = (4, false),
        ["S"] = (0, false), ["s"] = (0, false), ["f"] = (0, false), ["F"] = (0, false), ["f*"] = (0, false), ["B"] = (0, false),
        ["B*"] = (0, false), ["b"] = (0, false), ["b*"] = (0, false), ["n"] = (0, false), ["W"] = (0, false), ["W*"] = (0, false),
        ["BT"] = (0, false), ["ET"] = (0, false), ["Tc"] = (1, false), ["Tw"] = (1, false), ["Tz"] = (1, false), ["TL"] = (1, false),
        ["Tf"] = (2, false), ["Tr"] = (1, false), ["Ts"] = (1, false), ["Td"] = (2, false), ["TD"] = (2, false), ["Tm"] = (6, false),
        ["T*"] = (0, false), ["Tj"] = (1, false), ["TJ"] = (1, false), ["'"] = (1, false), ["\""] = (3, false), ["d0"] = (2, false),
        ["d1"] = (6, false), ["CS"] = (1, false), ["cs"] = (1, false), ["SC"] = (4, true), ["SCN"] = (33, true), ["sc"] = (4, true),
        ["scn"] = (33, true), ["G"] = (1, false), ["g"] = (1, false), ["RG"] = (3, false), ["rg"] = (3, false), ["K"] = (4, false),
        ["k"] = (4, false), ["sh"] = (1, false), ["BI"] = (0, false), ["ID"] = (0, false), ["EI"] = (1, false), ["Do"] = (1, false),
        ["MP"] = (1, false), ["DP"] = (2, false), ["BMC"] = (1, false), ["BDC"] = (2, false), ["EMC"] = (0, false), ["BX"] = (0, false),
        ["EX"] = (0, false), ["BM"] = (0, false), ["BD"] = (0, false), ["true"] = (0, false), ["fa"] = (0, false), ["fal"] = (0, false),
        ["fals"] = (0, false), ["false"] = (0, false), ["nu"] = (0, false), ["nul"] = (0, false), ["null"] = (0, false),
    };

    public static readonly HashSet<string> Known = new(ArgCounts.Keys, StringComparer.Ordinal);
}
