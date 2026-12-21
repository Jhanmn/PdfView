using System.Collections.Concurrent;
using System.Text;
using PdfViewer.Core.Fonts.Data;
using PdfViewer.Core.Graphics;
using PdfViewer.Core.Objects;

namespace PdfViewer.Core.Fonts;

/// <summary>Supplies font files for fonts that are not embedded in the PDF (implemented by the UI layer).</summary>
public interface ISystemFontProvider
{
    /// <summary>Returns the raw font file (TrueType/OpenType/TTC) for an installed family, or null.</summary>
    byte[]? GetFontData(string familyName, bool bold, bool italic);
}

/// <summary>Global font substitution settings.</summary>
public static class PdfFontSubstitution
{
    private static readonly ConcurrentDictionary<(string, bool, bool), TrueTypeFont?> s_systemFonts = new();

    /// <summary>Provider for installed system fonts. When null only the bundled standard fonts are used.</summary>
    public static ISystemFontProvider? SystemFontProvider { get; set; }

    internal static TrueTypeFont? GetSystemFont(string family, bool bold, bool italic)
    {
        var provider = SystemFontProvider;
        if (provider is null || string.IsNullOrWhiteSpace(family)) return null;
        return s_systemFonts.GetOrAdd((family, bold, italic), key =>
        {
            try
            {
                var data = provider.GetFontData(key.Item1, key.Item2, key.Item3);
                return data is null ? null : TrueTypeFont.TryParse(data);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                return null;
            }
        });
    }
}

[Flags]
internal enum FontFlags
{
    FixedPitch = 1, Serif = 2, Symbolic = 4, Script = 8, Nonsymbolic = 32, Italic = 64, AllCap = 65536, SmallCap = 131072, ForceBold = 262144,
}

/// <summary>Per-document cache of loaded fonts.</summary>
internal sealed class FontCache(PdfDocument document)
{
    private readonly ConcurrentDictionary<object, PdfFont> _fonts = new();
    public ImageCache Images { get; } = new(192L * 1024 * 1024);

    public PdfFont Get(PdfDictionary dict)
    {
        object key = (object?)dict.ObjectId ?? dict;
        return _fonts.GetOrAdd(key, _ => PdfFont.Create(dict, document));
    }

    public void Clear()
    {
        _fonts.Clear();
        Images.Clear();
    }
}

/// <summary>A PDF font resource (ISO 32000-1, 9.5-9.7).</summary>
internal abstract class PdfFont
{
    public string BaseFont { get; protected set; } = "";
    public bool IsVertical { get; protected set; }

    /// <summary>Ascent / descent in text space units (font size 1).</summary>
    public double Ascent { get; protected set; } = 0.8;
    public double Descent { get; protected set; } = -0.2;

    public abstract (int Code, int Length) ReadCode(ReadOnlySpan<byte> bytes, int offset);

    /// <summary>Horizontal displacement in text space units.</summary>
    public abstract double GetWidth(int code);

    /// <summary>Vertical displacement w1y and position vector (vx, vy) in text space units (vertical writing).</summary>
    public virtual (double W1Y, double VX, double VY) GetVerticalMetrics(int code) => (-1, GetWidth(code) / 2, 0.88);

    /// <summary>Glyph outline in text space units, or null for invisible glyphs.</summary>
    public abstract PdfPath? GetGlyph(int code);

    public abstract string GetUnicode(int code);

    public virtual bool IsWordSpace(int code, int length) => length == 1 && code == 32;

    public static PdfFont Create(PdfDictionary dict, PdfDocument document)
    {
        try
        {
            return dict.GetName(PdfName.Subtype)?.Value switch
            {
                "Type0" => new Type0Font(dict),
                "Type3" => new Type3Font(dict),
                _ => new SimpleFont(dict),
            };
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return new SimpleFont(new PdfDictionary());
        }
    }

    // ------------------------------------------------------------------ shared helpers

    protected static (IFontProgram? Program, bool Embedded) LoadEmbeddedProgram(PdfDictionary? descriptor)
    {
        if (descriptor is null) return (null, false);
        PdfStream? file = descriptor.GetStream(PdfName.FontFile) ?? descriptor.GetStream(PdfName.FontFile2) ?? descriptor.GetStream(PdfName.FontFile3);
        if (file is null) return (null, false);
        byte[] data;
        try
        {
            data = file.GetData();
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return (null, false);
        }
        if (data.Length < 4) return (null, false);
        var program = SniffAndParse(data, file.Dictionary);
        return (program, program is not null);
    }

    /// <summary>Detects the real font format from the data (pdf.js getFontFileType) and parses it.</summary>
    protected static IFontProgram? SniffAndParse(byte[] data, PdfDictionary fileDict)
    {
        uint tag = (uint)((data[0] << 24) | (data[1] << 16) | (data[2] << 8) | data[3]);
        bool isSfnt = tag is 0x00010000 or 0x74727565 or 0x4F54544F or 0x74746366 or 0x74797031;
        bool isType1 = (data[0] == 0x80 && data[1] == 0x01) || data.AsSpan().StartsWith("%!PS"u8) || data.AsSpan().StartsWith("%!FontType"u8);
        bool isCff = data[0] == 1 && data[1] == 0 && data[2] >= 4 && data[2] <= 16;
        if (isSfnt) return TrueTypeFont.TryParse(data);
        if (isCff) return CffFont.TryParse(data);
        if (isType1) return Type1Font.TryParse(data, fileDict.GetInt(PdfName.Length1), fileDict.GetInt(PdfName.Length2));
        return (IFontProgram?)TrueTypeFont.TryParse(data) ?? (IFontProgram?)CffFont.TryParse(data) ?? Type1Font.TryParse(data, fileDict.GetInt(PdfName.Length1), fileDict.GetInt(PdfName.Length2));
    }

    protected static (bool Bold, bool Italic) DetectStyle(string name, PdfDictionary? descriptor, int flags)
    {
        var lower = name.ToLowerInvariant();
        bool bold = (flags & (int)FontFlags.ForceBold) != 0 || (descriptor?.GetNumber(PdfName.Get("FontWeight")) ?? 0) >= 600 ||
                    lower.Contains("bold") || lower.Contains("black") || lower.Contains("heavy") || lower.Contains("semibold") || lower.Contains("demi");
        bool italic = (flags & (int)FontFlags.Italic) != 0 || Math.Abs(descriptor?.GetNumber(PdfName.ItalicAngle) ?? 0) > 0.1 ||
                      lower.Contains("italic") || lower.Contains("oblique");
        return (bold, italic);
    }

    /// <summary>Candidate system family names for a PDF font name ("Arial-BoldMT" → "Arial").</summary>
    protected static IEnumerable<string> FamilyCandidates(string baseFont)
    {
        var name = StandardFonts.NormalizeName(baseFont);
        var family = name.Split('-', ',')[0];
        foreach (var suffix in new[] { "PSMT", "MT", "PS" })
            if (family.EndsWith(suffix, StringComparison.Ordinal) && family.Length > suffix.Length) family = family[..^suffix.Length];
        foreach (var style in new[] { "BoldItalic", "Bold", "Italic", "Regular", "Oblique" })
            if (family.EndsWith(style, StringComparison.Ordinal) && family.Length > style.Length) family = family[..^style.Length];
        yield return family;
        var spaced = new StringBuilder();
        for (int i = 0; i < family.Length; i++)
        {
            if (i > 0 && char.IsUpper(family[i]) && char.IsLower(family[i - 1])) spaced.Append(' ');
            spaced.Append(family[i]);
        }
        if (spaced.ToString() != family) yield return spaced.ToString();
    }

    protected static void ReadAscentDescent(PdfDictionary? descriptor, string? standardName, Action<double, double> set)
    {
        double ascent = descriptor?.GetNumber(PdfName.Ascent) ?? 0, descent = descriptor?.GetNumber(PdfName.Descent) ?? 0;
        if (ascent == 0 && descriptor?.GetArray(PdfName.FontBBox) is { Count: 4 } bbox)
        {
            ascent = bbox.GetNumber(3);
            descent = bbox.GetNumber(1);
        }
        if (ascent == 0 && standardName is not null && StandardFonts.GetBasicMetrics(standardName) is { } m)
        {
            ascent = m.Ascent;
            descent = m.Descent;
        }
        if (ascent <= 0 || ascent > 3000) ascent = 800;
        if (descent > 0) descent = -descent;
        if (descent == 0 || descent < -3000) descent = -200;
        set(ascent / 1000, descent / 1000);
    }

    protected static PdfPath? Scale(PdfPath? path, Matrix m)
    {
        if (path is null) return null;
        if (path.IsEmpty) return path;
        return path.Transform(m);
    }
}

/// <summary>Type1, MMType1 and TrueType fonts (single byte encodings).</summary>
internal sealed class SimpleFont : PdfFont
{
    private readonly double[] _widths = new double[256];
    private readonly string?[] _glyphNames = new string?[256];
    private readonly PdfPath?[] _glyphs = new PdfPath?[256];
    private readonly bool[] _glyphLoaded = new bool[256];
    private readonly string?[] _unicode = new string?[256];
    private readonly IFontProgram? _program;
    private readonly bool _embedded;
    private readonly bool _symbolic;
    private readonly int[]? _codeToGid;
    private readonly Dictionary<int, string> _differences = [];
    private readonly string? _baseEncodingName;
    private readonly CMap? _toUnicode;
    private readonly string? _standardName;
    private readonly bool _isDingbats;
    private readonly object _sync = new();

    public SimpleFont(PdfDictionary dict)
    {
        BaseFont = dict.GetName(PdfName.BaseFont)?.Value ?? dict.GetName(PdfName.Name)?.Value ?? "";
        var subtype = dict.GetName(PdfName.Subtype)?.Value ?? "Type1";
        var descriptor = dict.GetDictionary(PdfName.FontDescriptor);
        int flags = descriptor?.GetInt(PdfName.Flags) ?? 0;
        var normalized = StandardFonts.NormalizeName(BaseFont);
        _standardName = StandardFonts.GetStandardName(BaseFont);
        bool symbolsName = StandardFonts.IsSymbolsFont(normalized) || _standardName is "Symbol" or "ZapfDingbats";
        _isDingbats = _standardName == "ZapfDingbats" || normalized.Contains("Dingbats", StringComparison.OrdinalIgnoreCase);
        if (descriptor is null && symbolsName) flags |= (int)FontFlags.Symbolic;
        _symbolic = (flags & (int)FontFlags.Symbolic) != 0 && (flags & (int)FontFlags.Nonsymbolic) == 0;

        (_program, _embedded) = LoadEmbeddedProgram(descriptor);
        var (bold, italic) = DetectStyle(normalized, descriptor, flags);

        // ---- encoding (pdf.js extractDataStructures)
        switch (dict.Get(PdfName.Encoding))
        {
            case PdfName encName:
                _baseEncodingName = encName.Value;
                break;
            case PdfDictionary encDict:
                _baseEncodingName = encDict.GetName(PdfName.BaseEncoding)?.Value;
                if (encDict.GetArray(PdfName.Differences) is { } diffs)
                {
                    int code = 0;
                    for (int i = 0; i < diffs.Count; i++)
                    {
                        if (diffs[i] is PdfNumber n) code = n.IntValue;
                        else if (diffs[i] is PdfName gn && code is >= 0 and < 256) _differences[code++] = gn.Value;
                    }
                }
                break;
        }
        if (_baseEncodingName is not ("MacRomanEncoding" or "MacExpertEncoding" or "WinAnsiEncoding")) _baseEncodingName = null;
        if (_baseEncodingName is not null && !_embedded && symbolsName) _baseEncodingName = null;
        bool hasEncoding = _baseEncodingName is not null || _differences.Count > 0;

        string[] defaultEncoding;
        if (_baseEncodingName is not null) defaultEncoding = Encodings.Get(_baseEncodingName)!;
        else
        {
            defaultEncoding = EncodingTables.StandardEncoding;
            if (subtype == "TrueType" && (flags & (int)FontFlags.Nonsymbolic) == 0) defaultEncoding = EncodingTables.WinAnsiEncoding;
            if ((flags & (int)FontFlags.Symbolic) != 0 || symbolsName)
            {
                defaultEncoding = EncodingTables.MacRomanEncoding;
                if (!_embedded)
                {
                    if (normalized.Contains("Symbol", StringComparison.OrdinalIgnoreCase)) defaultEncoding = EncodingTables.SymbolSetEncoding;
                    else if (_isDingbats) defaultEncoding = EncodingTables.ZapfDingbatsEncoding;
                }
            }
        }
        string[]? builtIn = _program switch
        {
            Type1Font t1 => t1.BuiltInEncoding,
            _ => null,
        };
        for (int code = 0; code < 256; code++)
        {
            string? name;
            if (_differences.TryGetValue(code, out var dn)) name = dn;
            else if (_baseEncodingName is not null) name = defaultEncoding[code];
            else if (_embedded && builtIn is not null && _program is Type1Font t1)
            {
                // pdf.js type1FontGlyphMapping: built-in encoding for symbolic fonts, StandardEncoding otherwise.
                var preferred = _symbolic ? builtIn[code] : EncodingTables.StandardEncoding[code];
                name = !string.IsNullOrEmpty(preferred) && t1.HasGlyph(preferred) ? preferred
                    : !string.IsNullOrEmpty(builtIn[code]) ? builtIn[code] : preferred;
            }
            else name = defaultEncoding[code];
            _glyphNames[code] = string.IsNullOrEmpty(name) ? null : name;
        }

        // ---- substitute font for non-embedded fonts
        if (!_embedded)
        {
            TrueTypeFont? system = null;
            if (_standardName is null)
            {
                foreach (var family in FamilyCandidates(BaseFont))
                    if ((system = PdfFontSubstitution.GetSystemFont(family, bold, italic)) is not null) break;
            }
            _program = system ?? StandardFonts.GetProgram(StandardFonts.ChooseSubstitute(BaseFont, flags, bold, italic));
        }

        if (_program is TrueTypeFont tt && (tt.HasGlyf || tt.Cff is not null))
            _codeToGid = BuildTrueTypeMapping(tt, hasEncoding, subtype);

        // ---- widths
        int firstChar = dict.GetInt(PdfName.FirstChar);
        double missingWidth = descriptor?.GetNumber(PdfName.MissingWidth) ?? 0;
        var widthsArray = dict.GetArray(PdfName.Widths);
        var substituteStd = _standardName ?? (!_embedded ? StandardFonts.ChooseSubstitute(BaseFont, flags, bold, italic) : null);
        for (int code = 0; code < 256; code++)
        {
            double w = -1;
            if (widthsArray is not null)
            {
                int idx = code - firstChar;
                w = idx >= 0 && idx < widthsArray.Count && widthsArray[idx] is PdfNumber n ? n.Value : missingWidth;
            }
            else if (_standardName is not null)
            {
                w = StandardFonts.GetWidth(_standardName, _glyphNames[code]) ?? missingWidth;
            }
            if (w < 0)
            {
                double adv = ProgramAdvance(code);
                w = adv >= 0 ? adv : substituteStd is not null ? StandardFonts.GetWidth(substituteStd, _glyphNames[code]) ?? missingWidth : missingWidth;
            }
            _widths[code] = w / 1000.0;
        }

        _toUnicode = dict.Get(PdfName.ToUnicode) is { } tu ? CMap.Parse(tu, forUnicode: true) : null;
        ReadAscentDescent(descriptor, _standardName ?? substituteStd, (a, d) => { Ascent = a; Descent = d; });
    }

    /// <summary>Advance width from the font program in 1/1000 text space units, or -1.</summary>
    private double ProgramAdvance(int code)
    {
        if (_program is null) return -1;
        int gid = GlyphId(code);
        if (gid < 0) return -1;
        double adv = _program.GetAdvanceWidth(gid);
        if (adv < 0) return -1;
        return _program.FontMatrix.A * adv * 1000;
    }

    private int[] BuildTrueTypeMapping(TrueTypeFont tt, bool hasEncoding, string subtype)
    {
        var map = new int[256];
        Array.Fill(map, -1);
        var cmap = tt.SelectCmap(_symbolic, hasEncoding && _embedded || !_embedded);
        var baseEncoding = _baseEncodingName is "MacRomanEncoding" or "WinAnsiEncoding" ? Encodings.Get(_baseEncodingName) : null;
        bool forcePost = false;
        if (cmap is { } c)
        {
            if (((hasEncoding && !_symbolic) || !_embedded) && ((c.Platform == 3 && c.Encoding == 1) || (c.Platform == 1 && c.Encoding == 0)))
            {
                for (int code = 0; code < 256; code++)
                {
                    string? name = _differences.TryGetValue(code, out var d) ? d
                        : baseEncoding is not null && baseEncoding[code].Length > 0 ? baseEncoding[code]
                        : !_embedded ? _glyphNames[code] : EncodingTables.StandardEncoding[code];
                    if (string.IsNullOrEmpty(name)) continue;
                    int key = c.Platform == 3 ? GlyphList.GetUnicode(name, _isDingbats) : Array.IndexOf(EncodingTables.MacRomanEncoding, name);
                    if (key < 0 && _toUnicode?.ToUnicode(code) is { Length: > 0 } u) key = char.ConvertToUtf32(u, 0);
                    if (key >= 0 && c.Map.TryGetValue(key, out var gid)) map[code] = gid;
                }
            }
            else if (c.Platform == 0)
            {
                foreach (var (code, gid) in c.Map) if (code is >= 0 and < 256) map[code] = gid;
                forcePost = true;
            }
            else if (c.Platform == 3 && c.Encoding == 0)
            {
                foreach (var (code, gid) in c.Map)
                {
                    int cc = code is >= 0xF000 and <= 0xF0FF ? code & 0xFF : code;
                    if (cc is >= 0 and < 256 && map[cc] < 0) map[cc] = gid;
                }
            }
            else
            {
                foreach (var (code, gid) in c.Map) if (code is >= 0 and < 256) map[code] = gid;
            }
        }
        // Glyph names from the post table for encodings with differences.
        if (baseEncoding is not null || _differences.Count > 0 || !_embedded)
        {
            for (int code = 0; code < 256; code++)
            {
                if (!forcePost && map[code] >= 0) continue;
                string? name = _differences.TryGetValue(code, out var d) ? d : baseEncoding?[code] ?? (!_embedded ? _glyphNames[code] : null);
                if (string.IsNullOrEmpty(name)) continue;
                int gid = tt.GetGlyphIdByName(name);
                if (gid > 0) map[code] = gid;
            }
        }
        // No usable cmap: glyph id = code (common for subset fonts without cmap).
        if (cmap is null && _embedded)
            for (int code = 0; code < 256; code++)
                if (map[code] < 0 && code < tt.GlyphCount) map[code] = code;
        return map;
    }

    private int GlyphId(int code)
    {
        if ((uint)code > 255) return -1;
        switch (_program)
        {
            case TrueTypeFont when _codeToGid is not null:
                return _codeToGid[code];
            case Type1Font t1:
            {
                var name = _glyphNames[code];
                return name is null ? -1 : t1.GetGlyphIdByName(name);
            }
            case CffFont cff when !_embedded:
            {
                var name = _glyphNames[code];
                if (name is null) return -1;
                int g = cff.GetGlyphIdByName(name);
                return g >= 0 ? g : RecoverGlyph(cff, name);
            }
            case CffFont cff:
            {
                if (_differences.TryGetValue(code, out var dn) || (_baseEncodingName is not null && (dn = Encodings.Get(_baseEncodingName)![code]).Length > 0))
                {
                    int g = cff.GetGlyphIdByName(dn);
                    return g >= 0 ? g : RecoverGlyph(cff, dn);
                }
                if (_symbolic && cff.BuiltInEncoding is { } enc && enc.TryGetValue(code, out var bg)) return bg;
                var std = EncodingTables.StandardEncoding[code];
                int gid = std.Length > 0 ? cff.GetGlyphIdByName(std) : -1;
                if (gid < 0 && cff.BuiltInEncoding is { } enc2 && enc2.TryGetValue(code, out var bg2)) gid = bg2;
                return gid;
            }
            default:
                return -1;
        }
    }

    private static int RecoverGlyph(IFontProgram program, string name)
    {
        int cp = GlyphList.GetUnicode(name);
        if (cp >= 0 && GlyphList.GetName(cp) is { } std && std != name) return program.GetGlyphIdByName(std);
        return -1;
    }

    public override (int Code, int Length) ReadCode(ReadOnlySpan<byte> bytes, int offset) => (bytes[offset], 1);

    public override double GetWidth(int code) => (uint)code < 256 ? _widths[code] : 0;

    public override PdfPath? GetGlyph(int code)
    {
        if ((uint)code > 255) return null;
        if (_glyphLoaded[code]) return _glyphs[code];
        lock (_sync)
        {
            if (_glyphLoaded[code]) return _glyphs[code];
            PdfPath? path = null;
            try
            {
                path = LoadGlyph(code);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
            }
            _glyphs[code] = path;
            _glyphLoaded[code] = true;
            return path;
        }
    }

    private PdfPath? LoadGlyph(int code)
    {
        if (_program is null) return null;
        PdfPath? raw = null;
        double advance = -1;
        if (_program is Type1Font t1)
        {
            var name = _glyphNames[code];
            if (name is not null && !t1.HasGlyph(name) && GlyphList.GetUnicode(name) is var cp && cp >= 0 && GlyphList.GetName(cp) is { } alt) name = alt;
            if (name is null || !t1.HasGlyph(name)) return null;
            raw = t1.GetGlyphPath(name);
            advance = t1.GetAdvanceWidth(name);
        }
        else
        {
            int gid = GlyphId(code);
            if (gid <= 0 && !(_program is TrueTypeFont && gid == 0 && _embedded)) return null;
            raw = _program.GetGlyphPath(gid);
            advance = _program.GetAdvanceWidth(gid);
        }
        if (raw is null) return null;
        var m = _program.FontMatrix;
        if (!_embedded && advance > 0 && _widths[code] > 0)
        {
            // Substituted font: squeeze wider glyphs, center narrower ones (pdf.js "remeasure").
            double natural = advance * m.A;
            double target = _widths[code];
            if (target < natural * 0.98) m *= Matrix.Scaling(target / natural, 1);
            else if (target > natural * 1.02) m *= Matrix.Translation((target - natural) / 2, 0);
        }
        return Scale(raw, m);
    }

    public override string GetUnicode(int code)
    {
        if ((uint)code > 255) return "";
        var cached = _unicode[code];
        if (cached is not null) return cached;
        string? text = _toUnicode?.ToUnicode(code);
        if (string.IsNullOrEmpty(text))
        {
            var name = _glyphNames[code];
            if (_program is CffFont cffProgram && _embedded && !_differences.ContainsKey(code) && GlyphId(code) is > 0 and var cffGid)
                name = cffProgram.GetGlyphName(cffGid) is { Length: > 0 } cffName ? cffName : name;
            text = GlyphList.GetText(name, _isDingbats);
            if (text is null && name is not null && name.Length >= 2 && (name[0] is 'g' or 'G' or 'c' or 'C' or 'a') &&
                int.TryParse(name.AsSpan(name[0] == 'c' && name.StartsWith("cid") ? 3 : 1), out var num) && num is > 31 and < 0xFFFF)
                text = ((char)num).ToString();
            if (text is null && _program is TrueTypeFont tt && _codeToGid is not null && _codeToGid[code] > 0)
            {
                var unicodeMap = tt.GetUnicodeCmap();
                if (unicodeMap is not null)
                    foreach (var (cp, gid) in unicodeMap)
                        if (gid == _codeToGid[code]) { text = char.ConvertFromUtf32(cp); break; }
            }
            text ??= code is >= 32 and not 127 ? ((char)code).ToString() : "";
        }
        if (text.Length == 1 && text[0] is >= '\uF000' and <= '\uF0FF') text = ((char)(text[0] & 0xFF)).ToString();
        _unicode[code] = text;
        return text;
    }
}

/// <summary>Composite (CID-keyed) fonts.</summary>
internal sealed class Type0Font : PdfFont
{
    private readonly CMap _encoding;
    private readonly CMap? _toUnicode;
    private readonly CMap? _cidToUnicode;
    private readonly IFontProgram? _program;
    private readonly bool _embedded;
    private readonly bool _isType2;
    private readonly int[]? _cidToGid;
    private readonly Dictionary<int, double> _widths = [];
    private readonly double _defaultWidth = 1;
    private readonly Dictionary<int, (double W1Y, double VX, double VY)> _vmetrics = [];
    private readonly (double VY, double W1Y) _defaultVMetrics = (0.88, -1);
    private readonly ConcurrentDictionary<int, PdfPath?> _glyphs = new();
    private readonly ConcurrentDictionary<int, string> _unicode = new();
    private readonly bool _useStandardGlyphMap;
    private readonly Lazy<Dictionary<int, int>?> _reverseUnicode;

    public Type0Font(PdfDictionary dict)
    {
        BaseFont = dict.GetName(PdfName.BaseFont)?.Value ?? "";
        _encoding = CMap.Parse(dict.Get(PdfName.Encoding), forUnicode: false) ?? CMap.CreateIdentity(false);
        IsVertical = _encoding.IsVertical;
        _toUnicode = dict.Get(PdfName.ToUnicode) is { } tu ? CMap.Parse(tu, forUnicode: true) : null;

        var descendant = dict.GetArray(PdfName.DescendantFonts) is { Count: > 0 } df ? df[0] as PdfDictionary : null;
        descendant ??= new PdfDictionary();
        _isType2 = descendant.GetName(PdfName.Subtype)?.Value == "CIDFontType2";
        var descriptor = descendant.GetDictionary(PdfName.FontDescriptor);
        int flags = descriptor?.GetInt(PdfName.Flags) ?? 0;
        (_program, _embedded) = LoadEmbeddedProgram(descriptor);

        var info = descendant.GetDictionary(PdfName.CIDSystemInfo);
        var registry = info?.Get(PdfName.Registry) is PdfString r ? r.ToLatin1() : "";
        var ordering = info?.Get(PdfName.Ordering) is PdfString o ? o.ToLatin1() : "";
        if (registry == "Adobe" && ordering is "Japan1" or "GB1" or "CNS1" or "Korea1" or "KR")
            _cidToUnicode = CMap.GetPredefined($"Adobe-{(ordering == "KR" ? "Korea1" : ordering)}-UCS2");

        switch (descendant.Get(PdfName.CIDToGIDMap))
        {
            case PdfStream map:
            {
                var bytes = map.GetData();
                _cidToGid = new int[bytes.Length / 2];
                for (int i = 0; i < _cidToGid.Length; i++) _cidToGid[i] = (bytes[2 * i] << 8) | bytes[2 * i + 1];
                break;
            }
        }

        _defaultWidth = descendant.GetNumber(PdfName.DW, 1000) / 1000;
        if (descendant.GetArray(PdfName.W) is { } w) ParseWidths(w);
        if (descendant.GetArray(PdfName.DW2) is { Count: 2 } dw2) _defaultVMetrics = (dw2.GetNumber(0) / 1000, dw2.GetNumber(1) / 1000);
        if (descendant.GetArray(PdfName.W2) is { } w2) ParseVerticalWidths(w2);

        var normalized = StandardFonts.NormalizeName(BaseFont);
        var (bold, italic) = DetectStyle(normalized, descriptor, flags);
        if (!_embedded)
        {
            TrueTypeFont? system = null;
            foreach (var family in FamilyCandidates(descendant.GetName(PdfName.BaseFont)?.Value ?? BaseFont))
                if ((system = PdfFontSubstitution.GetSystemFont(family, bold, italic)) is not null) break;
            if (system is null)
            {
                var cjk = ordering switch
                {
                    "Japan1" => new[] { "Yu Gothic", "MS Gothic", "Meiryo", "Hiragino Sans", "Noto Sans CJK JP", "Noto Sans JP" },
                    "GB1" => new[] { "Microsoft YaHei", "SimSun", "PingFang SC", "Noto Sans CJK SC", "Noto Sans SC" },
                    "CNS1" => new[] { "Microsoft JhengHei", "MingLiU", "PingFang TC", "Noto Sans CJK TC", "Noto Sans TC" },
                    "Korea1" or "KR" => new[] { "Malgun Gothic", "Gulim", "Apple SD Gothic Neo", "Noto Sans CJK KR", "Noto Sans KR" },
                    _ => [],
                };
                foreach (var family in cjk)
                    if ((system = PdfFontSubstitution.GetSystemFont(family, bold, false)) is not null) break;
            }
            var std = StandardFonts.GetStandardName(normalized);
            _useStandardGlyphMap = std is not null && _isType2 && _encoding.IsIdentity && _toUnicode is null;
            _program = system ?? StandardFonts.GetProgram(StandardFonts.ChooseSubstitute(BaseFont, flags, bold, italic));
        }
        _reverseUnicode = new Lazy<Dictionary<int, int>?>(BuildReverseUnicode);
        ReadAscentDescent(descriptor, null, (a, d) => { Ascent = a; Descent = d; });
    }

    private void ParseWidths(PdfArray w)
    {
        for (int i = 0; i < w.Count;)
        {
            if (w[i] is not PdfNumber first) break;
            if (i + 1 < w.Count && w[i + 1] is PdfArray list)
            {
                for (int k = 0; k < list.Count; k++) _widths[first.IntValue + k] = list.GetNumber(k) / 1000;
                i += 2;
            }
            else if (i + 2 < w.Count && w[i + 1] is PdfNumber last && w[i + 2] is PdfNumber width)
            {
                int count = Math.Min(last.IntValue - first.IntValue, 65535);
                for (int k = 0; k <= count; k++) _widths[first.IntValue + k] = width.Value / 1000;
                i += 3;
            }
            else break;
        }
    }

    private void ParseVerticalWidths(PdfArray w2)
    {
        for (int i = 0; i < w2.Count;)
        {
            if (w2[i] is not PdfNumber first) break;
            if (i + 1 < w2.Count && w2[i + 1] is PdfArray list)
            {
                for (int k = 0; k + 2 < list.Count; k += 3)
                    _vmetrics[first.IntValue + k / 3] = (list.GetNumber(k) / 1000, list.GetNumber(k + 1) / 1000, list.GetNumber(k + 2) / 1000);
                i += 2;
            }
            else if (i + 4 < w2.Count && w2[i + 1] is PdfNumber last)
            {
                var m = (w2.GetNumber(i + 2) / 1000, w2.GetNumber(i + 3) / 1000, w2.GetNumber(i + 4) / 1000);
                int count = Math.Min(last.IntValue - first.IntValue, 65535);
                for (int k = 0; k <= count; k++) _vmetrics[first.IntValue + k] = m;
                i += 5;
            }
            else break;
        }
    }

    public override (int Code, int Length) ReadCode(ReadOnlySpan<byte> bytes, int offset) => _encoding.ReadCharCode(bytes, offset);

    private int Cid(int code) => _encoding.ToCid(code);

    public override double GetWidth(int code)
    {
        int cid = Cid(code);
        return _widths.TryGetValue(cid, out var w) ? w : _defaultWidth;
    }

    public override (double W1Y, double VX, double VY) GetVerticalMetrics(int code)
    {
        int cid = Cid(code);
        if (_vmetrics.TryGetValue(cid, out var m)) return m;
        return (_defaultVMetrics.W1Y, GetWidth(code) / 2, _defaultVMetrics.VY);
    }

    private int GlyphIdForCid(int cid)
    {
        if (!_embedded)
        {
            string? text = UnicodeForCid(cid, out _);
            var tt = _program as TrueTypeFont;
            if (text is { Length: > 0 } && tt?.GetUnicodeCmap() is { } cmap && cmap.TryGetValue(char.ConvertToUtf32(text, 0), out var g)) return g;
            if (text is { Length: > 0 } && _program is Type1Font t1 && GlyphList.GetName(char.ConvertToUtf32(text, 0)) is { } gn) return t1.GetGlyphIdByName(gn);
            if (text is { Length: > 0 } && _program is CffFont cffp && GlyphList.GetName(char.ConvertToUtf32(text, 0)) is { } cn) return cffp.GetGlyphIdByName(cn);
            return -1;
        }
        switch (_program)
        {
            case CffFont cff:
                return cff.GetGlyphIdForCid(cid);
            case TrueTypeFont { Cff: { IsCidFont: true } cffInOtf, HasGlyf: false }:
                return _cidToGid is not null ? ((uint)cid < (uint)_cidToGid.Length ? _cidToGid[cid] : 0) : cffInOtf.GetGlyphIdForCid(cid);
            case TrueTypeFont:
                if (_cidToGid is not null) return (uint)cid < (uint)_cidToGid.Length ? _cidToGid[cid] : 0;
                return cid;
            case Type1Font:
                return cid;
            default:
                return -1;
        }
    }

    public override PdfPath? GetGlyph(int code)
    {
        int cid = Cid(code);
        return _glyphs.GetOrAdd(cid, c =>
        {
            try
            {
                if (_program is null) return null;
                int gid = GlyphIdForCid(c);
                if (gid <= 0 && !(gid == 0 && _embedded && _program is TrueTypeFont && c == 0)) return null;
                var raw = _program.GetGlyphPath(gid);
                if (raw is null) return null;
                var m = _program.FontMatrix;
                if (!_embedded)
                {
                    double adv = _program.GetAdvanceWidth(gid) * m.A;
                    double target = _widths.TryGetValue(c, out var w) ? w : _defaultWidth;
                    if (adv > 0 && target > 0 && target < adv * 0.98) m *= Matrix.Scaling(target / adv, 1);
                    else if (adv > 0 && target > adv * 1.02) m *= Matrix.Translation((target - adv) / 2, 0);
                }
                return Scale(raw, m);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                return null;
            }
        });
    }

    private Dictionary<int, int>? BuildReverseUnicode()
    {
        if (_program is not TrueTypeFont tt || tt.GetUnicodeCmap() is not { } cmap) return null;
        var reverse = new Dictionary<int, int>();
        foreach (var (cp, gid) in cmap) reverse.TryAdd(gid, cp);
        return reverse;
    }

    private string? UnicodeForCid(int cid, out bool fromCMap)
    {
        fromCMap = false;
        if (_cidToUnicode?.ToUnicode(cid) is { Length: > 0 } s)
        {
            fromCMap = true;
            return s;
        }
        if (_useStandardGlyphMap)
        {
            if (StandardFonts.GlyphMapForStandardFonts.Value.TryGetValue(cid, out var cp)) return char.ConvertFromUtf32(cp);
            if (BaseFont.Contains("Calibri", StringComparison.OrdinalIgnoreCase) && StandardFonts.SupplementalGlyphMapForCalibri.Value.TryGetValue(cid, out cp))
                return char.ConvertFromUtf32(cp);
        }
        return null;
    }

    public override string GetUnicode(int code)
    {
        return _unicode.GetOrAdd(code, c =>
        {
            if (_toUnicode?.ToUnicode(c) is { Length: > 0 } t) return t;
            int cid = Cid(c);
            if (UnicodeForCid(cid, out _) is { Length: > 0 } u) return u;
            if (_embedded && _reverseUnicode.Value is { } rev)
            {
                int gid = GlyphIdForCid(cid);
                if (rev.TryGetValue(gid, out var cp)) return char.ConvertFromUtf32(cp);
            }
            return cid is >= 32 and < 0xD800 ? ((char)cid).ToString() : "";
        });
    }
}

/// <summary>Type 3 fonts: glyphs are content streams.</summary>
internal sealed class Type3Font : PdfFont
{
    private readonly double[] _widths = new double[256];
    private readonly string?[] _names = new string?[256];
    private readonly CMap? _toUnicode;

    public Type3Font(PdfDictionary dict)
    {
        BaseFont = dict.GetName(PdfName.Name)?.Value ?? "Type3";
        FontMatrix = Matrix.FromArray(dict.GetArray(PdfName.FontMatrix));
        if (FontMatrix == Matrix.Identity && dict.GetArray(PdfName.FontMatrix) is null) FontMatrix = new Matrix(0.001, 0, 0, 0.001, 0, 0);
        CharProcs = dict.GetDictionary(PdfName.CharProcs);
        Resources = dict.GetDictionary(PdfName.Resources);
        int firstChar = dict.GetInt(PdfName.FirstChar);
        var widths = dict.GetArray(PdfName.Widths);
        for (int code = 0; code < 256; code++)
        {
            int idx = code - firstChar;
            double w = widths is not null && idx >= 0 && idx < widths.Count ? widths.GetNumber(idx) : 0;
            _widths[code] = w * FontMatrix.A + 0 * FontMatrix.C;
        }
        if (dict.GetDictionary(PdfName.Encoding)?.GetArray(PdfName.Differences) is { } diffs)
        {
            int code = 0;
            for (int i = 0; i < diffs.Count; i++)
            {
                if (diffs[i] is PdfNumber n) code = n.IntValue;
                else if (diffs[i] is PdfName gn && code is >= 0 and < 256) _names[code++] = gn.Value;
            }
        }
        _toUnicode = dict.Get(PdfName.ToUnicode) is { } tu ? CMap.Parse(tu, forUnicode: true) : null;
        if (dict.GetArray(PdfName.FontBBox) is { Count: 4 } bbox)
        {
            var r = FontMatrix.TransformRect(new PdfRect(bbox.GetNumber(0), bbox.GetNumber(1), bbox.GetNumber(2), bbox.GetNumber(3)));
            if (r.Height > 0)
            {
                Ascent = Math.Max(0.1, r.Top);
                Descent = Math.Min(0, r.Bottom);
            }
        }
    }

    public Matrix FontMatrix { get; }
    public PdfDictionary? CharProcs { get; }
    public PdfDictionary? Resources { get; }

    public PdfStream? GetCharProc(int code)
    {
        var name = (uint)code < 256 ? _names[code] : null;
        return name is null ? null : CharProcs?.GetStream(PdfName.Get(name));
    }

    public override (int Code, int Length) ReadCode(ReadOnlySpan<byte> bytes, int offset) => (bytes[offset], 1);
    public override double GetWidth(int code) => (uint)code < 256 ? _widths[code] : 0;
    public override PdfPath? GetGlyph(int code) => null;

    public override string GetUnicode(int code)
    {
        if (_toUnicode?.ToUnicode(code) is { Length: > 0 } t) return t;
        var name = (uint)code < 256 ? _names[code] : null;
        return GlyphList.GetText(name) ?? (code >= 32 ? ((char)code).ToString() : "");
    }
}
