using System.Buffers.Binary;
using System.Collections.Concurrent;
using PdfViewer.Core.Fonts.Data;
using PdfViewer.Core.Graphics;

namespace PdfViewer.Core.Fonts;

/// <summary>Common interface of parsed font programs (TrueType/OpenType, CFF, Type 1).</summary>
internal interface IFontProgram
{
    int GlyphCount { get; }

    /// <summary>Maps glyph units to text space (1 unit = font size).</summary>
    Matrix FontMatrix { get; }

    PdfPath? GetGlyphPath(int glyphId);

    /// <summary>Advance width in glyph units, or -1 when unknown.</summary>
    double GetAdvanceWidth(int glyphId);

    /// <summary>Glyph id for a PostScript glyph name, or -1.</summary>
    int GetGlyphIdByName(string name);
}

/// <summary>sfnt (TrueType / OpenType) font parser producing glyph outlines (port of pdf.js font_renderer.js).</summary>
internal sealed class TrueTypeFont : IFontProgram
{
    private readonly byte[] _data;
    private readonly Dictionary<string, (int Offset, int Length)> _tables = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<int, PdfPath?> _glyphCache = new();
    private readonly int[] _loca = [];
    private readonly ushort[] _advances = [];
    private readonly List<(int Platform, int Encoding, int Offset)> _cmapSubtables = [];
    private readonly ConcurrentDictionary<(int, int), Dictionary<int, int>?> _cmapCache = new();
    private Dictionary<string, int>? _nameToGlyph;
    private string[]? _glyphNames;

    private TrueTypeFont(byte[] data, int fontOffset)
    {
        _data = data;
        int numTables = U16(fontOffset + 4);
        for (int i = 0; i < numTables; i++)
        {
            int rec = fontOffset + 12 + i * 16;
            if (rec + 16 > data.Length) break;
            string tag = System.Text.Encoding.ASCII.GetString(data, rec, 4);
            int offset = (int)U32(rec + 8), length = (int)U32(rec + 12);
            if (offset < 0 || offset > data.Length) continue;
            length = Math.Min(length, data.Length - offset);
            _tables.TryAdd(tag, (offset, length));
        }

        UnitsPerEm = 1000;
        bool longLoca = false;
        if (_tables.TryGetValue("head", out var head) && head.Length >= 54)
        {
            int upem = U16(head.Offset + 18);
            if (upem is >= 16 and <= 16384) UnitsPerEm = upem;
            longLoca = S16(head.Offset + 50) != 0;
        }
        if (_tables.TryGetValue("maxp", out var maxp) && maxp.Length >= 6) GlyphCount = U16(maxp.Offset + 4);

        if (_tables.TryGetValue("CFF ", out var cff))
        {
            Cff = CffFont.TryParse(data.AsSpan(cff.Offset, cff.Length).ToArray());
            if (Cff is not null && GlyphCount == 0) GlyphCount = Cff.GlyphCount;
        }

        if (_tables.TryGetValue("loca", out var loca) && _tables.ContainsKey("glyf"))
        {
            int entries = longLoca ? loca.Length / 4 : loca.Length / 2;
            if (GlyphCount == 0) GlyphCount = Math.Max(0, entries - 1);
            entries = Math.Min(entries, GlyphCount + 1);
            _loca = new int[entries];
            for (int i = 0; i < entries; i++)
                _loca[i] = longLoca ? (int)U32(loca.Offset + i * 4) : U16(loca.Offset + i * 2) * 2;
        }

        if (_tables.TryGetValue("hhea", out var hhea) && hhea.Length >= 36 && _tables.TryGetValue("hmtx", out var hmtx))
        {
            int numMetrics = U16(hhea.Offset + 34);
            Ascent = S16(hhea.Offset + 4);
            Descent = S16(hhea.Offset + 6);
            numMetrics = Math.Min(numMetrics, hmtx.Length / 4);
            if (numMetrics > 0)
            {
                _advances = new ushort[Math.Max(numMetrics, GlyphCount)];
                for (int i = 0; i < numMetrics; i++) _advances[i] = (ushort)U16(hmtx.Offset + i * 4);
                for (int i = numMetrics; i < _advances.Length; i++) _advances[i] = _advances[numMetrics - 1];
            }
        }

        if (_tables.TryGetValue("cmap", out var cmap) && cmap.Length >= 4)
        {
            int n = U16(cmap.Offset + 2);
            for (int i = 0; i < n; i++)
            {
                int rec = cmap.Offset + 4 + i * 8;
                if (rec + 8 > cmap.Offset + cmap.Length) break;
                int sub = cmap.Offset + (int)U32(rec + 4);
                if (sub < data.Length) _cmapSubtables.Add((U16(rec), U16(rec + 2), sub));
            }
        }
    }

    public static TrueTypeFont? TryParse(byte[] data)
    {
        if (data.Length < 12) return null;
        try
        {
            uint tag = BinaryPrimitives.ReadUInt32BigEndian(data);
            int offset = 0;
            if (tag == 0x74746366) // 'ttcf': use the first font of the collection
            {
                offset = (int)BinaryPrimitives.ReadUInt32BigEndian(data.AsSpan(12));
                tag = BinaryPrimitives.ReadUInt32BigEndian(data.AsSpan(offset));
            }
            if (tag is not (0x00010000 or 0x74727565 or 0x4F54544F or 0x74797031)) return null; // 1.0, 'true', 'OTTO', 'typ1'
            var font = new TrueTypeFont(data, offset);
            return font._tables.Count > 0 ? font : null;
        }
        catch (Exception ex) when (ex is ArgumentOutOfRangeException or IndexOutOfRangeException)
        {
            return null;
        }
    }

    public int UnitsPerEm { get; }
    public int GlyphCount { get; }
    public int Ascent { get; }
    public int Descent { get; }
    public CffFont? Cff { get; }
    public bool HasCmap => _cmapSubtables.Count > 0;
    public bool HasGlyf => _loca.Length > 0;
    public Matrix FontMatrix => Cff is not null && !HasGlyf ? Cff.FontMatrix : new Matrix(1.0 / UnitsPerEm, 0, 0, 1.0 / UnitsPerEm, 0, 0);
    public IEnumerable<(int Platform, int Encoding)> CmapIds => _cmapSubtables.Select(s => (s.Platform, s.Encoding));

    private int U16(int o) => o + 1 < _data.Length && o >= 0 ? (_data[o] << 8) | _data[o + 1] : 0;
    private short S16(int o) => (short)U16(o);
    private uint U32(int o) => o + 3 < _data.Length && o >= 0 ? (uint)((_data[o] << 24) | (_data[o + 1] << 16) | (_data[o + 2] << 8) | _data[o + 3]) : 0;

    public double GetAdvanceWidth(int glyphId)
    {
        if ((uint)glyphId < (uint)_advances.Length) return _advances[glyphId];
        return Cff?.GetAdvanceWidth(glyphId) ?? -1;
    }

    // ------------------------------------------------------------------ cmap

    /// <summary>Returns the mapping of a cmap subtable (code → glyph id), or null when absent.</summary>
    public Dictionary<int, int>? GetCmap(int platform, int encoding) => _cmapCache.GetOrAdd((platform, encoding), key =>
    {
        foreach (var s in _cmapSubtables)
            if (s.Platform == key.Item1 && s.Encoding == key.Item2) return ParseCmapSubtable(s.Offset);
        return null;
    });

    /// <summary>Best Unicode cmap: (3,10), (3,1), (0,x).</summary>
    public Dictionary<int, int>? GetUnicodeCmap() =>
        GetCmap(3, 10) ?? GetCmap(3, 1) ?? GetCmap(0, 4) ?? GetCmap(0, 3) ?? GetCmap(0, 1) ?? GetCmap(0, 0) ?? GetCmap(0, 6);

    /// <summary>The cmap pdf.js would pick for a simple TrueType font (readCmapTable).</summary>
    public (int Platform, int Encoding, Dictionary<int, int> Map)? SelectCmap(bool isSymbolic, bool hasEncoding)
    {
        (int Platform, int Encoding)? potential = null;
        for (int i = 0; i < _cmapSubtables.Count; i++)
        {
            var (platform, encoding, _) = _cmapSubtables[i];
            bool use = false, canBreak = false;
            if (potential is { } p && p.Platform == platform && p.Encoding == encoding) continue;
            if (platform == 0 && encoding is 0 or 1 or 3) use = true;
            else if (platform == 1 && encoding == 0) use = true;
            else if (platform == 3 && encoding == 1 && (hasEncoding || potential is null))
            {
                use = true;
                if (!isSymbolic) canBreak = true;
            }
            else if (isSymbolic && platform == 3 && encoding == 0)
            {
                use = true;
                bool correctlySorted = !(i < _cmapSubtables.Count - 1 && _cmapSubtables[i + 1].Platform < platform);
                if (correctlySorted) canBreak = true;
            }
            if (use) potential = (platform, encoding);
            if (canBreak) break;
        }
        if (potential is not { } sel) return null;
        var map = GetCmap(sel.Platform, sel.Encoding);
        return map is null ? null : (sel.Platform, sel.Encoding, map);
    }

    private Dictionary<int, int>? ParseCmapSubtable(int o)
    {
        var map = new Dictionary<int, int>();
        try
        {
            int format = U16(o);
            switch (format)
            {
                case 0:
                    for (int c = 0; c < 256; c++) AddMapping(map, c, _data[o + 6 + c]);
                    break;
                case 2:
                {
                    // High-byte mapping (CJK double-byte encodings).
                    var subHeaderKeys = new int[256];
                    for (int i = 0; i < 256; i++) subHeaderKeys[i] = U16(o + 6 + i * 2) / 8;
                    int subHeadersStart = o + 6 + 512;
                    for (int hi = 0; hi < 256; hi++)
                    {
                        int k = subHeaderKeys[hi];
                        int sh = subHeadersStart + k * 8;
                        int firstCode = U16(sh), entryCount = U16(sh + 2);
                        short idDelta = S16(sh + 4);
                        int idRangeOffset = U16(sh + 6);
                        int glyphArray = sh + 6 + idRangeOffset;
                        for (int j = 0; j < entryCount; j++)
                        {
                            int g = U16(glyphArray + j * 2);
                            if (g != 0) g = (g + idDelta) & 0xFFFF;
                            int code = k == 0 ? firstCode + j : (hi << 8) | (firstCode + j);
                            if (k == 0 && hi != 0) break;
                            AddMapping(map, code, g);
                        }
                    }
                    break;
                }
                case 4:
                {
                    int segCount = U16(o + 6) / 2;
                    int endCodes = o + 14, startCodes = endCodes + segCount * 2 + 2;
                    int idDeltas = startCodes + segCount * 2, idRangeOffsets = idDeltas + segCount * 2;
                    for (int s = 0; s < segCount; s++)
                    {
                        int end = U16(endCodes + s * 2), start = U16(startCodes + s * 2);
                        int delta = U16(idDeltas + s * 2), rangeOffset = U16(idRangeOffsets + s * 2);
                        if (start > end) continue;
                        for (int c = start; c <= end && c != 0xFFFF; c++)
                        {
                            int g;
                            if (rangeOffset == 0)
                            {
                                g = (c + delta) & 0xFFFF;
                            }
                            else
                            {
                                int addr = idRangeOffsets + s * 2 + rangeOffset + (c - start) * 2;
                                if (addr + 1 >= _data.Length) break;
                                g = U16(addr);
                                if (g != 0) g = (g + delta) & 0xFFFF;
                            }
                            AddMapping(map, c, g);
                        }
                    }
                    break;
                }
                case 6:
                {
                    int first = U16(o + 6), count = U16(o + 8);
                    for (int i = 0; i < count; i++) AddMapping(map, first + i, U16(o + 10 + i * 2));
                    break;
                }
                case 12:
                case 13:
                {
                    int groups = (int)Math.Min(U32(o + 12), 100_000);
                    for (int i = 0; i < groups; i++)
                    {
                        int g0 = o + 16 + i * 12;
                        uint start = U32(g0), end = U32(g0 + 4), startGlyph = U32(g0 + 8);
                        if (end < start || end - start > 0x10FFFF) continue;
                        for (uint c = start; c <= end; c++)
                            AddMapping(map, (int)c, format == 12 ? (int)(startGlyph + (c - start)) : (int)startGlyph);
                    }
                    break;
                }
                default:
                    return null;
            }
        }
        catch (IndexOutOfRangeException)
        {
        }
        return map;
    }

    private static void AddMapping(Dictionary<int, int> map, int code, int glyph)
    {
        if (glyph != 0) map.TryAdd(code, glyph);
    }

    // ------------------------------------------------------------------ post table glyph names

    public int GetGlyphIdByName(string name)
    {
        if (Cff is not null && !HasGlyf) return Cff.GetGlyphIdByName(name);
        _nameToGlyph ??= BuildNameMap();
        return _nameToGlyph.TryGetValue(name, out var gid) ? gid : -1;
    }

    public string? GetGlyphName(int glyphId)
    {
        _nameToGlyph ??= BuildNameMap();
        return _glyphNames is not null && (uint)glyphId < (uint)_glyphNames.Length ? _glyphNames[glyphId] : null;
    }

    private Dictionary<string, int> BuildNameMap()
    {
        var map = new Dictionary<string, int>(StringComparer.Ordinal);
        if (!_tables.TryGetValue("post", out var post) || post.Length < 32) return map;
        uint version = U32(post.Offset);
        try
        {
            if (version == 0x00010000)
            {
                _glyphNames = FontNameTables.MacStandardGlyphOrdering;
            }
            else if (version == 0x00020000)
            {
                int numGlyphs = U16(post.Offset + 32);
                int idxStart = post.Offset + 34;
                int namesStart = idxStart + numGlyphs * 2;
                var custom = new List<string>();
                int p = namesStart;
                int end = post.Offset + post.Length;
                while (p < end)
                {
                    int len = _data[p++];
                    if (p + len > end) break;
                    custom.Add(System.Text.Encoding.Latin1.GetString(_data, p, len));
                    p += len;
                }
                _glyphNames = new string[numGlyphs];
                for (int i = 0; i < numGlyphs; i++)
                {
                    int idx = U16(idxStart + i * 2);
                    _glyphNames[i] = idx < 258 ? FontNameTables.MacStandardGlyphOrdering[idx] : idx - 258 < custom.Count ? custom[idx - 258] : "";
                }
            }
        }
        catch (IndexOutOfRangeException)
        {
        }
        if (_glyphNames is not null)
            for (int i = 0; i < _glyphNames.Length; i++)
                if (!string.IsNullOrEmpty(_glyphNames[i])) map.TryAdd(_glyphNames[i], i);
        return map;
    }

    // ------------------------------------------------------------------ outlines

    public PdfPath? GetGlyphPath(int glyphId)
    {
        if (Cff is not null && !HasGlyf) return Cff.GetGlyphPath(glyphId);
        return _glyphCache.GetOrAdd(glyphId, id =>
        {
            var path = new PdfPath();
            try
            {
                CompileGlyph(id, path, Matrix.Identity, 0);
            }
            catch (IndexOutOfRangeException)
            {
            }
            return path;
        });
    }

    private void CompileGlyph(int glyphId, PdfPath path, Matrix transform, int depth)
    {
        if (depth > 12 || glyphId < 0 || glyphId + 1 >= _loca.Length || !_tables.TryGetValue("glyf", out var glyf)) return;
        int start = glyf.Offset + _loca[glyphId], end = glyf.Offset + _loca[glyphId + 1];
        if (end <= start || start + 10 > _data.Length) return;
        end = Math.Min(end, Math.Min(_data.Length, glyf.Offset + glyf.Length));
        int i = start;
        int numberOfContours = S16(i);
        i += 10;
        if (numberOfContours < 0)
        {
            int flags;
            do
            {
                flags = U16(i);
                int glyphIndex = U16(i + 2);
                i += 4;
                int arg1, arg2;
                if ((flags & 0x01) != 0)
                {
                    arg1 = (flags & 0x02) != 0 ? S16(i) : U16(i);
                    arg2 = (flags & 0x02) != 0 ? S16(i + 2) : U16(i + 2);
                    i += 4;
                }
                else
                {
                    arg1 = (flags & 0x02) != 0 ? (sbyte)_data[i] : _data[i];
                    arg2 = (flags & 0x02) != 0 ? (sbyte)_data[i + 1] : _data[i + 1];
                    i += 2;
                }
                double dx = (flags & 0x02) != 0 ? arg1 : 0, dy = (flags & 0x02) != 0 ? arg2 : 0;
                double a = 1, b = 0, c = 0, d = 1;
                if ((flags & 0x08) != 0)
                {
                    a = d = S16(i) / 16384.0;
                    i += 2;
                }
                else if ((flags & 0x40) != 0)
                {
                    a = S16(i) / 16384.0;
                    d = S16(i + 2) / 16384.0;
                    i += 4;
                }
                else if ((flags & 0x80) != 0)
                {
                    a = S16(i) / 16384.0;
                    b = S16(i + 2) / 16384.0;
                    c = S16(i + 4) / 16384.0;
                    d = S16(i + 6) / 16384.0;
                    i += 8;
                }
                CompileGlyph(glyphIndex, path, new Matrix(a, b, c, d, dx, dy) * transform, depth + 1);
            } while ((flags & 0x20) != 0 && i < end);
            return;
        }

        var endPts = new int[numberOfContours];
        for (int j = 0; j < numberOfContours; j++)
        {
            endPts[j] = U16(i);
            i += 2;
        }
        if (numberOfContours == 0) return;
        int instructionLength = U16(i);
        i += 2 + instructionLength;
        int numberOfPoints = endPts[^1] + 1;
        if (numberOfPoints <= 0 || numberOfPoints > 65536) return;
        var ptFlags = new byte[numberOfPoints];
        for (int p = 0; p < numberOfPoints;)
        {
            byte f = _data[i++];
            int repeat = 1;
            if ((f & 0x08) != 0) repeat += _data[i++];
            while (repeat-- > 0 && p < numberOfPoints) ptFlags[p++] = f;
        }
        var xs = new int[numberOfPoints];
        var ys = new int[numberOfPoints];
        int x = 0, y = 0;
        for (int j = 0; j < numberOfPoints; j++)
        {
            switch (ptFlags[j] & 0x12)
            {
                case 0x00:
                    x += S16(i);
                    i += 2;
                    break;
                case 0x02:
                    x -= _data[i++];
                    break;
                case 0x12:
                    x += _data[i++];
                    break;
            }
            xs[j] = x;
        }
        for (int j = 0; j < numberOfPoints; j++)
        {
            switch (ptFlags[j] & 0x24)
            {
                case 0x00:
                    y += S16(i);
                    i += 2;
                    break;
                case 0x04:
                    y -= _data[i++];
                    break;
                case 0x24:
                    y += _data[i++];
                    break;
            }
            ys[j] = y;
        }

        int startPoint = 0;
        for (int ci = 0; ci < numberOfContours; ci++)
        {
            int endPoint = Math.Min(endPts[ci], numberOfPoints - 1);
            int count = endPoint - startPoint + 1;
            if (count <= 0)
            {
                startPoint = endPoint + 1;
                continue;
            }
            // Build the contour with an on-curve starting point (pdf.js compileGlyf).
            var cx = new List<double>(count + 2);
            var cy = new List<double>(count + 2);
            var on = new List<bool>(count + 2);
            for (int k = startPoint; k <= endPoint; k++)
            {
                cx.Add(xs[k]);
                cy.Add(ys[k]);
                on.Add((ptFlags[k] & 1) != 0);
            }
            if (on[0])
            {
                cx.Add(cx[0]);
                cy.Add(cy[0]);
                on.Add(true);
            }
            else if (on[^1])
            {
                cx.Insert(0, cx[^1]);
                cy.Insert(0, cy[^1]);
                on.Insert(0, true);
            }
            else
            {
                double mx = (cx[0] + cx[^1]) / 2, my = (cy[0] + cy[^1]) / 2;
                cx.Insert(0, mx);
                cy.Insert(0, my);
                on.Insert(0, true);
                cx.Add(mx);
                cy.Add(my);
                on.Add(true);
            }
            var (sx, sy) = transform.Transform(cx[0], cy[0]);
            path.MoveTo(sx, sy);
            for (int j = 1; j < cx.Count; j++)
            {
                if (on[j])
                {
                    var (lx, ly) = transform.Transform(cx[j], cy[j]);
                    path.LineTo(lx, ly);
                }
                else if (j + 1 < cx.Count && on[j + 1])
                {
                    var (qx, qy) = transform.Transform(cx[j], cy[j]);
                    var (ex, ey) = transform.Transform(cx[j + 1], cy[j + 1]);
                    path.QuadTo(qx, qy, ex, ey);
                    j++;
                }
                else if (j + 1 < cx.Count)
                {
                    var (qx, qy) = transform.Transform(cx[j], cy[j]);
                    var (ex, ey) = transform.Transform((cx[j] + cx[j + 1]) / 2, (cy[j] + cy[j + 1]) / 2);
                    path.QuadTo(qx, qy, ex, ey);
                }
            }
            path.ClosePath();
            startPoint = endPoint + 1;
        }
    }
}
