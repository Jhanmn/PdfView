using System.Globalization;
using PdfViewer.Core.Fonts.Data;

namespace PdfViewer.Core.Fonts;

/// <summary>Adobe Glyph List lookups (pdf.js glyphlist.js / getUnicodeForGlyph).</summary>
internal static class GlyphList
{
    private static readonly Lazy<Dictionary<string, int>> s_glyphs = new(() => Parse(GlyphListData.Glyphs));
    private static readonly Lazy<Dictionary<string, int>> s_dingbats = new(() => Parse(GlyphListData.DingbatsGlyphs));
    private static readonly Lazy<Dictionary<int, string>> s_reverse = new(() =>
    {
        var map = new Dictionary<int, string>();
        foreach (var (name, cp) in s_glyphs.Value) map.TryAdd(cp, name);
        return map;
    });

    private static Dictionary<string, int> Parse(string packed)
    {
        var map = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var entry in packed.Split(','))
        {
            int colon = entry.LastIndexOf(':');
            if (colon <= 0) continue;
            map.TryAdd(entry[..colon], int.Parse(entry.AsSpan(colon + 1), NumberStyles.HexNumber, CultureInfo.InvariantCulture));
        }
        return map;
    }

    /// <summary>Unicode code point for a glyph name, or -1.</summary>
    public static int GetUnicode(string? name, bool dingbats = false)
    {
        if (string.IsNullOrEmpty(name)) return -1;
        if (dingbats && s_dingbats.Value.TryGetValue(name, out var d)) return d;
        if (s_glyphs.Value.TryGetValue(name, out var cp)) return cp;
        // Strip suffixes like "a.sc" or "f_i" ligature components are not resolved here.
        int dot = name.IndexOf('.');
        if (dot > 0 && s_glyphs.Value.TryGetValue(name[..dot], out cp)) return cp;
        if (name[0] == 'u')
        {
            string? hex = null;
            if (name.Length == 7 && name.StartsWith("uni", StringComparison.Ordinal)) hex = name[3..];
            else if (name.Length is >= 5 and <= 7) hex = name[1..];
            if (hex is not null && hex == hex.ToUpperInvariant() &&
                int.TryParse(hex, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var v) && v >= 0)
                return v;
        }
        return -1;
    }

    /// <summary>Text for a glyph name, including multi-character "uniXXXXYYYY" and ligature names (e.g. f_f_i).</summary>
    public static string? GetText(string? name, bool dingbats = false)
    {
        int cp = GetUnicode(name, dingbats);
        if (cp >= 0) return char.ConvertFromUtf32(Math.Min(cp, 0x10FFFF) is var c && (c < 0xD800 || c > 0xDFFF) ? c : 0xFFFD);
        if (string.IsNullOrEmpty(name)) return null;
        if (name.StartsWith("uni", StringComparison.Ordinal) && name.Length > 7 && (name.Length - 3) % 4 == 0)
        {
            var sb = new System.Text.StringBuilder();
            for (int i = 3; i < name.Length; i += 4)
            {
                if (!int.TryParse(name.AsSpan(i, 4), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var u)) return null;
                sb.Append((char)u);
            }
            return sb.ToString();
        }
        if (name.Contains('_'))
        {
            var parts = name.Split('_');
            var sb = new System.Text.StringBuilder();
            foreach (var p in parts)
            {
                int pc = GetUnicode(p);
                if (pc < 0) return null;
                sb.Append(char.ConvertFromUtf32(pc));
            }
            return sb.ToString();
        }
        return null;
    }

    public static string? GetName(int codePoint) => s_reverse.Value.TryGetValue(codePoint, out var n) ? n : null;
}

internal static class Encodings
{
    public static string[]? Get(string? name) => name switch
    {
        "StandardEncoding" => EncodingTables.StandardEncoding,
        "WinAnsiEncoding" => EncodingTables.WinAnsiEncoding,
        "MacRomanEncoding" => EncodingTables.MacRomanEncoding,
        "MacExpertEncoding" => EncodingTables.MacExpertEncoding,
        "SymbolSetEncoding" => EncodingTables.SymbolSetEncoding,
        "ZapfDingbatsEncoding" => EncodingTables.ZapfDingbatsEncoding,
        "ExpertEncoding" => EncodingTables.ExpertEncoding,
        _ => null,
    };
}

/// <summary>Standard 14 fonts: name normalization, AFM metrics and the bundled substitute font programs (pdf.js standard_fonts.js).</summary>
internal static class StandardFonts
{
    private static readonly Dictionary<string, Lazy<Dictionary<string, int>?>> s_widths = StandardFontMetricsData.Widths.ToDictionary(
        kv => kv.Key,
        kv => new Lazy<Dictionary<string, int>?>(() => ParseWidths(kv.Value)),
        StringComparer.Ordinal);

    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, IFontProgram?> s_programs = new(StringComparer.Ordinal);

    private static Dictionary<string, int>? ParseWidths(string packed)
    {
        if (!packed.Contains(':')) return null; // fixed pitch
        var map = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var entry in packed.Split(','))
        {
            int colon = entry.LastIndexOf(':');
            if (colon > 0 && int.TryParse(entry.AsSpan(colon + 1), NumberStyles.Integer, CultureInfo.InvariantCulture, out var w))
                map[entry[..colon]] = w;
        }
        return map;
    }

    /// <summary>Removes subset prefix ("ABCDEF+"), spaces and normalizes separators as pdf.js normalizeFontName.</summary>
    public static string NormalizeName(string name)
    {
        int plus = name.IndexOf('+');
        if (plus == 6 && name[..6].All(char.IsAsciiLetterUpper)) name = name[(plus + 1)..];
        name = name.Replace(" ", "");
        int comma = name.IndexOf(',');
        if (comma > 0) name = name[..comma] + "-" + name[(comma + 1)..];
        return name;
    }

    /// <summary>Maps a font name to one of the standard 14 names (or null).</summary>
    public static string? GetStandardName(string? baseFont)
    {
        if (string.IsNullOrEmpty(baseFont)) return null;
        var name = NormalizeName(baseFont);
        if (StandardFontNameData.StdFontMap.TryGetValue(name, out var std)) return std;
        return null;
    }

    public static bool IsSerif(string name) => StandardFontNameData.SerifFonts.Contains(name.Split('-')[0]);
    public static bool IsSymbolsFont(string name) => StandardFontNameData.SymbolsFonts.Contains(name);

    /// <summary>AFM width for a glyph of a standard font, or null.</summary>
    public static double? GetWidth(string standardName, string? glyphName)
    {
        if (!StandardFontMetricsData.Widths.TryGetValue(standardName, out var packed)) return null;
        var widths = s_widths[standardName].Value;
        if (widths is null) return double.Parse(packed, CultureInfo.InvariantCulture);
        return glyphName is not null && widths.TryGetValue(glyphName, out var w) ? w : null;
    }

    public static (int Ascent, int Descent)? GetBasicMetrics(string standardName) =>
        StandardFontMetricsData.Basic.TryGetValue(standardName, out var m) ? (m.Ascent, m.Descent) : null;

    /// <summary>Chooses a standard font for a non-embedded font using flags and name heuristics.</summary>
    public static string ChooseSubstitute(string? baseFont, int flags, bool bold, bool italic)
    {
        var name = baseFont is null ? "" : NormalizeName(baseFont);
        if (GetStandardName(name) is { } std) return std;
        if (StandardFontNameData.NonStdFontMap.TryGetValue(name, out var nonStd) && StandardFontNameData.FontNameToFile.ContainsKey(nonStd)) return nonStd;
        var lower = name.ToLowerInvariant();
        if (lower.Contains("dingbat") || lower.Contains("wingding")) return "ZapfDingbats";
        if (lower.StartsWith("symbol", StringComparison.Ordinal)) return "Symbol";
        bool fixedPitch = (flags & 1) != 0 || lower.Contains("courier") || lower.Contains("mono") || lower.Contains("consol");
        bool serif = (flags & 2) != 0 || IsSerif(name) || lower.Contains("times") || lower.Contains("serif") && !lower.Contains("sans") ||
                     lower.Contains("roman") || lower.Contains("georgia") || lower.Contains("garamond") || lower.Contains("cambria") ||
                     lower.Contains("palatino") || lower.Contains("bookman") || lower.Contains("minion");
        if (lower.Contains("sans") || lower.Contains("arial") || lower.Contains("helvetica") || lower.Contains("verdana") || lower.Contains("calibri"))
            serif = false;
        string family = fixedPitch ? "Courier" : serif ? "Times" : "Helvetica";
        return (family, bold, italic) switch
        {
            ("Times", false, false) => "Times-Roman",
            ("Times", true, false) => "Times-Bold",
            ("Times", false, true) => "Times-Italic",
            ("Times", true, true) => "Times-BoldItalic",
            (_, false, false) => family,
            (_, true, false) => family + "-Bold",
            (_, false, true) => family + "-Oblique",
            _ => family + "-BoldOblique",
        };
    }

    /// <summary>Loads the bundled font program substituting a standard 14 font (Foxit Type 1 / Liberation Sans).</summary>
    public static IFontProgram? GetProgram(string standardName)
    {
        if (!StandardFontNameData.FontNameToFile.TryGetValue(standardName, out var file)) return null;
        return s_programs.GetOrAdd(file, static f =>
        {
            using var stream = typeof(StandardFonts).Assembly.GetManifestResourceStream("PdfViewer.Core.StandardFonts." + f);
            if (stream is null) return null;
            using var ms = new MemoryStream();
            stream.CopyTo(ms);
            var data = ms.ToArray();
            // pdf.js ships the Foxit fonts as bare CFF despite the .pfb extension: sniff the format.
            if (data.Length > 4 && data[0] == 1 && data[1] == 0) return CffFont.TryParse(data);
            return f.EndsWith(".ttf", StringComparison.OrdinalIgnoreCase) ? TrueTypeFont.TryParse(data) : Type1Font.TryParse(data);
        });
    }

    /// <summary>Glyph id → Unicode table for non-embedded standard fonts addressed by glyph id (Identity-H Arial etc.).</summary>
    public static readonly Lazy<Dictionary<int, int>> GlyphMapForStandardFonts = new(() => ParseIntMap(StandardFontNameData.GlyphMapForStandardFonts));
    public static readonly Lazy<Dictionary<int, int>> SupplementalGlyphMapForCalibri = new(() => ParseIntMap(StandardFontNameData.SupplementalGlyphMapForCalibri));

    private static Dictionary<int, int> ParseIntMap(string packed)
    {
        var map = new Dictionary<int, int>();
        foreach (var entry in packed.Split(','))
        {
            int colon = entry.IndexOf(':');
            if (colon > 0 && int.TryParse(entry.AsSpan(0, colon), out var k) && int.TryParse(entry.AsSpan(colon + 1), out var v)) map[k] = v;
        }
        return map;
    }
}
