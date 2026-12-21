using System.Globalization;
using System.Text;
using PdfViewer.Core.Graphics;
using PdfViewer.Core.Rendering;

namespace PdfViewer.Core.Text;

/// <summary>A character of the extracted text. Synthesized spaces / line breaks have no bounds.</summary>
public sealed record PdfTextChar(string Text, PdfRect? Bounds, double FontSize, bool IsSynthetic);

/// <summary>A search hit: a range of characters (inclusive start, exclusive end).</summary>
public readonly record struct PdfTextRange(int Start, int End)
{
    public int Length => End - Start;
}

/// <summary>Text of a page with positions (PDF user space), used for search, selection and copy.</summary>
public sealed class PdfPageText
{
    private readonly List<PdfTextChar> _chars;
    private readonly string _searchText;
    private readonly int[] _searchToChar;

    internal PdfPageText(List<PdfTextChar> chars)
    {
        _chars = chars;
        var sb = new StringBuilder();
        var map = new List<int>();
        for (var i = 0; i < chars.Count; i++)
        {
            var t = chars[i].Text;
            if (t == "\n") t = " ";
            foreach (var ch in t)
            {
                sb.Append(ch);
                map.Add(i);
            }
        }
        _searchText = sb.ToString();
        _searchToChar = [.. map];
        Text = string.Concat(chars.Select(c => c.Text));
    }

    public static PdfPageText Empty { get; } = new([]);

    public IReadOnlyList<PdfTextChar> Chars => _chars;

    /// <summary>The full text with synthesized spaces and line breaks.</summary>
    public string Text { get; }

    public string GetText(PdfTextRange range)
    {
        int start = Math.Clamp(range.Start, 0, _chars.Count), end = Math.Clamp(range.End, start, _chars.Count);
        var sb = new StringBuilder();
        for (int i = start; i < end; i++) sb.Append(_chars[i].Text);
        return sb.ToString().Trim('\n');
    }

    /// <summary>Finds all occurrences of <paramref name="query"/>.</summary>
    public List<PdfTextRange> Find(string query, bool matchCase = false, bool wholeWord = false)
    {
        var result = new List<PdfTextRange>();
        if (string.IsNullOrWhiteSpace(query)) return result;
        query = string.Join(' ', query.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)).Normalize(NormalizationForm.FormKC);
        var compare = matchCase ? CompareOptions.Ordinal : CompareOptions.IgnoreCase | CompareOptions.IgnoreNonSpace | CompareOptions.IgnoreWidth;
        var ci = CultureInfo.InvariantCulture.CompareInfo;
        var pos = 0;
        while (pos < _searchText.Length)
        {
            var rel = ci.IndexOf(_searchText.AsSpan(pos), query.AsSpan(), compare, out int matchLength);
            var idx = rel < 0 ? -1 : rel + pos;
            if (idx < 0) break;
            var end = idx + Math.Max(1, matchLength);
            var ok = !wholeWord || ((idx == 0 || !char.IsLetterOrDigit(_searchText[idx - 1])) && (end >= _searchText.Length || !char.IsLetterOrDigit(_searchText[end])));
            if (ok) result.Add(new PdfTextRange(_searchToChar[idx], _searchToChar[end - 1] + 1));
            pos = idx + 1;
        }
        return result;
    }

    /// <summary>Index of the character at (or, with <paramref name="nearest"/>, closest to) a point in PDF user space.</summary>
    public int HitTest(double x, double y, bool nearest)
    {
        var best = -1;
        var bestDist = double.MaxValue;
        for (var i = 0; i < _chars.Count; i++)
        {
            if (_chars[i].Bounds is not { } b) continue;
            if (b.Contains(x, y)) return i;
            if (!nearest) continue;
            var dx = x < b.Left ? b.Left - x : x > b.Right ? x - b.Right : 0;
            var dy = y < b.Bottom ? b.Bottom - y : y > b.Top ? y - b.Top : 0;
            var d = dx * dx + dy * dy * 4; // prefer the same line
            
            if (!(d < bestDist)) continue;
            
            bestDist = d;
            best = i;
        }
        return best;
    }

    /// <summary>True when the point is over a character (used for the I-beam cursor).</summary>
    public bool IsOverText(double x, double y) => HitTest(x, y, nearest: false) >= 0;

    /// <summary>Merged highlight rectangles (one per run of characters on the same line).</summary>
    public List<PdfRect> GetBounds(PdfTextRange range)
    {
        var rects = new List<PdfRect>();
        PdfRect? current = null;
        int start = Math.Clamp(range.Start, 0, _chars.Count), end = Math.Clamp(range.End, start, _chars.Count);
        for (int i = start; i < end; i++)
        {
            if (_chars[i].Bounds is not { } b) continue;
            if (current is { } c && Math.Abs(c.Bottom - b.Bottom) < c.Height * 0.5 && Math.Abs(c.Top - b.Top) < c.Height * 0.5 &&
                b.Left <= c.Right + c.Height && b.Right >= c.Left - c.Height)
            {
                current = c.Union(b);
            }
            else
            {
                if (current is { } done) rects.Add(done);
                current = b;
            }
        }
        if (current is { } last) rects.Add(last);
        return rects;
    }

    /// <summary>Range of the word containing the given character.</summary>
    public PdfTextRange GetWordRange(int index)
    {
        if ((uint)index >= (uint)_chars.Count) return new PdfTextRange(0, 0);
        static bool IsWord(PdfTextChar c) => c.Text.Length > 0 && c.Text.Any(char.IsLetterOrDigit);
        if (!IsWord(_chars[index])) return new PdfTextRange(index, index + 1);
        int s = index, e = index + 1;
        while (s > 0 && IsWord(_chars[s - 1])) s--;
        while (e < _chars.Count && IsWord(_chars[e])) e++;
        return new PdfTextRange(s, e);
    }

    /// <summary>Range of the line containing the given character.</summary>
    public PdfTextRange GetLineRange(int index)
    {
        if ((uint)index >= (uint)_chars.Count) return new PdfTextRange(0, 0);
        int s = index, e = index + 1;
        while (s > 0 && _chars[s - 1].Text != "\n") s--;
        while (e < _chars.Count && _chars[e].Text != "\n") e++;
        return new PdfTextRange(s, e);
    }
}

public static class PdfTextExtractor
{
    /// <summary>Extracts the text of a page with glyph positions in PDF user space.</summary>
    public static PdfPageText ExtractText(this PdfPage page, CancellationToken cancellationToken = default)
    {
        var device = new TextCollectorDevice();
        try
        {
            PdfPageRenderer.Render(page, device, Matrix.Identity, new PdfRenderOptions { RenderAnnotations = false }, cancellationToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // Return what was collected before the failure.
        }
        return device.Build();
    }
}

/// <summary>Device collecting glyphs (no painting) and assembling them into lines and words.</summary>
internal sealed class TextCollectorDevice : IRenderDevice
{
    private readonly List<TextGlyph> _glyphs = [];

    public bool WantsImages => false;
    public bool WantsGraphics => false;

    public void SaveState() { }
    public void RestoreState() { }
    public void ClipPath(PdfPath path, Matrix transform, FillRule rule) { }
    public void FillPath(PdfPath path, Matrix transform, FillRule rule, Paint paint, BlendMode blendMode) { }
    public void StrokePath(PdfPath path, Matrix transform, StrokeStyle style, Paint paint, BlendMode blendMode) { }
    public void DrawGlyph(PdfPath glyph, Matrix transform, Paint? fill, Paint? stroke, StrokeStyle? strokeStyle, BlendMode blendMode) { }
    public void DrawImage(ImageData image, Matrix transform, double alpha, BlendMode blendMode) { }
    public void FillMask(ImageData mask, Matrix transform, Paint paint, BlendMode blendMode) { }
    public void PaintShading(ShadingPaint shading, BlendMode blendMode) { }
    public void BeginTransparencyGroup(PdfRect bbox, Matrix transform, double alpha, BlendMode blendMode, bool isolated, bool knockout) { }
    public void EndTransparencyGroup() { }
    public void BeginSoftMask(SoftMask mask) { }
    public void EndSoftMask() { }

    public void OnTextGlyph(in TextGlyph glyph)
    {
        if (_glyphs.Count < 500_000) _glyphs.Add(glyph);
    }

    public PdfPageText Build()
    {
        var chars = new List<PdfTextChar>(_glyphs.Count + _glyphs.Count / 8);
        TextGlyph? prev = null;
        double prevEndX = 0, prevEndY = 0, prevDirX = 1, prevDirY = 0;
        foreach (var g in _glyphs)
        {
            if (g.Text.Length == 0) continue;
            // Baseline direction and origin of this glyph.
            double dirX = g.X2 - g.X1, dirY = g.Y2 - g.Y1;
            double len = Math.Sqrt(dirX * dirX + dirY * dirY);
            double size = Math.Max(g.FontSize, 0.01);
            if (len < 1e-9)
            {
                double ux = g.X4 - g.X1, uy = g.Y4 - g.Y1;
                double ul = Math.Max(1e-9, Math.Sqrt(ux * ux + uy * uy));
                dirX = uy / ul;
                dirY = -ux / ul;
            }
            else
            {
                dirX /= len;
                dirY /= len;
            }

            if (prev is { } p)
            {
                // Offset of this glyph's origin relative to the end of the previous glyph, in the previous baseline frame.
                double ox = g.X1 - prevEndX, oy = g.Y1 - prevEndY;
                double along = ox * prevDirX + oy * prevDirY;
                double across = -ox * prevDirY + oy * prevDirX;
                bool sameDirection = dirX * prevDirX + dirY * prevDirY > 0.9;
                double lineTolerance = Math.Max(size, p.FontSize) * 0.5;
                bool lastIsBreak = chars.Count > 0 && chars[^1].Text is "\n" or " ";
                if (!sameDirection || Math.Abs(across) > lineTolerance || along < -Math.Max(size, p.FontSize) * 1.5)
                {
                    if (!lastIsBreak || chars[^1].Text != "\n")
                    {
                        if (chars.Count > 0 && chars[^1].Text == " " && chars[^1].IsSynthetic) chars.RemoveAt(chars.Count - 1);
                        chars.Add(new PdfTextChar("\n", null, size, true));
                    }
                }
                else if (along > size * 0.18 && !g.IsWhitespace && !p.IsWhitespace && !lastIsBreak)
                {
                    chars.Add(new PdfTextChar(" ", null, size, true));
                }
            }

            double minX = Math.Min(Math.Min(g.X1, g.X2), Math.Min(g.X3, g.X4)), maxX = Math.Max(Math.Max(g.X1, g.X2), Math.Max(g.X3, g.X4));
            double minY = Math.Min(Math.Min(g.Y1, g.Y2), Math.Min(g.Y3, g.Y4)), maxY = Math.Max(Math.Max(g.Y1, g.Y2), Math.Max(g.Y3, g.Y4));
            var text = g.Text;
            if (text.Length == 1 ? char.IsControl(text[0]) && text[0] != '\t' : false) text = " ";
            var normalized = text.Normalize(NormalizationForm.FormKC);
            if (normalized.Length > 1 && normalized.Length <= 3 && normalized.All(char.IsLetter) && !text.All(char.IsLetter))
            {
                // Ligature (fi, ffl ...): split into characters sharing the glyph box horizontally.
                double w = (maxX - minX) / normalized.Length;
                for (int k = 0; k < normalized.Length; k++)
                    chars.Add(new PdfTextChar(normalized[k].ToString(), new PdfRect(minX + k * w, minY, minX + (k + 1) * w, maxY), size, false));
            }
            else
            {
                chars.Add(new PdfTextChar(g.IsWhitespace && text.Trim().Length == 0 ? " " : text, new PdfRect(minX, minY, maxX, maxY), size, false));
            }
            prev = g;
            prevEndX = g.X2;
            prevEndY = g.Y2;
            prevDirX = dirX;
            prevDirY = dirY;
        }
        return new PdfPageText(chars);
    }
}
