using System.Text;
using PdfViewer.Core.Graphics;
using PdfViewer.Core.Objects;
using PdfViewer.Core.Rendering;

namespace PdfViewer.Core;

/// <summary>A resolved destination (ISO 32000-1, 12.3.2). Coordinates are in PDF user space of the target page.</summary>
public sealed record PdfDestination(int PageIndex, PdfDestinationKind Kind, double? Left = null, double? Top = null,
    double? Right = null, double? Bottom = null, double? Zoom = null);

public sealed class PdfOutlineItem
{
    public required string Title { get; init; }
    public PdfDestination? Destination { get; init; }
    public string? Uri { get; init; }
    public string? NamedAction { get; init; }
    public bool IsOpen { get; init; }
    public bool IsBold { get; init; }
    public bool IsItalic { get; init; }
    public RgbColor? Color { get; init; }
    public IReadOnlyList<PdfOutlineItem> Children { get; init; } = [];
    public override string ToString() => Title;
}

/// <summary>A clickable link on a page.</summary>
public sealed class PdfLink
{
    public required PdfRect Rect { get; init; }
    public PdfDestination? Destination { get; init; }
    public string? Uri { get; init; }

    /// <summary>Named action such as NextPage, PrevPage, FirstPage, LastPage.</summary>
    public string? NamedAction { get; init; }

    /// <summary>Optional quadrilaterals (8 numbers each) describing the active area more precisely.</summary>
    public double[]? QuadPoints { get; init; }

    internal static PdfLink? FromAnnotation(PdfDocument document, PdfAnnotation annotation)
    {
        var dict = annotation.Dictionary;
        var (dest, uri, named) = Actions.Read(document, dict.Get(PdfName.Dest), dict.GetDictionary(PdfName.A));
        if (dest is null && uri is null && named is null) return null;
        return new PdfLink
        {
            Rect = annotation.Rect,
            Destination = dest,
            Uri = uri,
            NamedAction = named,
            QuadPoints = dict.GetArray(PdfName.QuadPoints) is { Count: >= 8 } qp && qp.Count % 8 == 0 ? qp.ToDoubleArray() : null,
        };
    }
}

/// <summary>An annotation with its normal appearance.</summary>
public sealed class PdfAnnotation
{
    private const int FlagHidden = 2, FlagNoView = 32;

    private PdfAnnotation(PdfDictionary dict, string subtype, PdfRect rect, int flags)
    {
        Dictionary = dict;
        Subtype = subtype;
        Rect = rect;
        Flags = flags;
    }

    public PdfDictionary Dictionary { get; }
    public string Subtype { get; }
    public PdfRect Rect { get; }
    public int Flags { get; }
    public bool IsHidden => (Flags & (FlagHidden | FlagNoView)) != 0;
    public string? Contents => Dictionary.GetText(PdfName.Contents);

    internal static PdfAnnotation? TryCreate(PdfPage page, PdfDictionary dict)
    {
        var subtype = dict.GetName(PdfName.Subtype)?.Value;
        var rect = PdfRect.FromArray(dict.GetArray(PdfName.Rect));
        if (subtype is null || rect is null) return null;
        return new PdfAnnotation(dict, subtype, rect.Value, dict.GetInt(PdfName.F));
    }

    /// <summary>The normal appearance stream (/AP /N, selecting /AS for appearance state dictionaries).</summary>
    public PdfStream? GetNormalAppearance()
    {
        var ap = Dictionary.GetDictionary(PdfName.AP);
        switch (ap?.Get(PdfName.N))
        {
            case PdfStream s:
                return s;
            case PdfDictionary states:
                var state = Dictionary.GetName(PdfName.AS);
                if (state is not null) return states.Get(state) as PdfStream;
                // No /AS: use the only state if there is exactly one ("Off" otherwise means nothing visible).
                PdfStream? single = null;
                int count = 0;
                foreach (var key in states.Keys)
                {
                    count++;
                    single = states.Get(key) as PdfStream;
                }
                return count == 1 ? single : null;
            default:
                return null;
        }
    }
}

internal static class Actions
{
    public static (PdfDestination? Dest, string? Uri, string? Named) Read(PdfDocument document, PdfObject? dest, PdfDictionary? action)
    {
        if (dest is not null) return (Destinations.Resolve(document, dest), null, null);
        for (int guard = 0; action is not null && guard < 8; guard++)
        {
            switch (action.GetName(PdfName.S)?.Value)
            {
                case "GoTo":
                    return (Destinations.Resolve(document, action.Get(PdfName.D)), null, null);
                case "URI":
                    var uri = action.Get(PdfName.URI) is PdfString s ? DecodeUri(s.Bytes) : null;
                    if (uri is not null && !uri.Contains(':') && document.Catalog.GetDictionary(PdfName.URI)?.GetText(PdfName.Get("Base")) is { } baseUri)
                        uri = baseUri + uri;
                    return (null, uri, null);
                case "Named":
                    return (null, null, action.GetName(PdfName.N)?.Value);
                case "Launch":
                case "GoToR":
                    var file = action.Get(PdfName.F) switch
                    {
                        PdfString fs => fs.ToText(),
                        PdfDictionary fd => fd.GetText(PdfName.Get("UF")) ?? fd.GetText(PdfName.F),
                        _ => null,
                    };
                    return (null, file, null);
            }
            action = action.Get(PdfName.Next) as PdfDictionary;
        }
        return (null, null, null);
    }

    private static string DecodeUri(byte[] bytes)
    {
        if (bytes.Length >= 2 && bytes[0] == 0xFE && bytes[1] == 0xFF) return Text.PdfDocEncoding.DecodeTextString(bytes);
        try
        {
            return new UTF8Encoding(false, true).GetString(bytes);
        }
        catch (DecoderFallbackException)
        {
            return Encoding.Latin1.GetString(bytes);
        }
    }
}

internal static class Destinations
{
    public static PdfDestination? Resolve(PdfDocument document, PdfObject? dest)
    {
        for (int guard = 0; guard < 8; guard++)
        {
            switch (dest)
            {
                case PdfArray array:
                    return FromArray(document, array);
                case PdfDictionary dict:
                    dest = dict.Get(PdfName.D);
                    continue;
                case PdfName name:
                    dest = LookupNamed(document, name.Value, isName: true);
                    continue;
                case PdfString str:
                    dest = LookupNamed(document, str.ToLatin1(), isName: false) ?? LookupNamed(document, str.ToText(), isName: false);
                    continue;
                default:
                    return null;
            }
        }
        return null;
    }

    private static PdfObject? LookupNamed(PdfDocument document, string name, bool isName)
    {
        var catalog = document.Catalog;
        var dests = catalog.GetDictionary(PdfName.Dests);
        if (dests?.Get(PdfName.Get(name)) is { } fromDict) return fromDict;
        var tree = catalog.GetDictionary(PdfName.Names)?.GetDictionary(PdfName.Dests);
        if (tree is not null && NameTree.Lookup(tree, name) is { } fromTree) return fromTree;
        return null;
    }

    private static PdfDestination? FromArray(PdfDocument document, PdfArray array)
    {
        if (array.Count == 0) return null;
        int pageIndex;
        switch (array.GetRaw(0))
        {
            case PdfReference r:
                if (document.GetPageIndex(r) is not { } idx) return null;
                pageIndex = idx;
                break;
            case PdfNumber n:
                pageIndex = n.IntValue; // remote/legacy destinations use page numbers
                break;
            default:
                return null;
        }
        if (pageIndex < 0 || pageIndex >= document.PageCount) return null;

        double? Num(int i) => i < array.Count && array[i] is PdfNumber n ? n.Value : null;
        var kind = (array.Count > 1 ? array[1] as PdfName : null)?.Value switch
        {
            "Fit" => PdfDestinationKind.Fit,
            "FitH" => PdfDestinationKind.FitH,
            "FitV" => PdfDestinationKind.FitV,
            "FitR" => PdfDestinationKind.FitR,
            "FitB" => PdfDestinationKind.FitB,
            "FitBH" => PdfDestinationKind.FitBH,
            "FitBV" => PdfDestinationKind.FitBV,
            _ => PdfDestinationKind.XYZ,
        };
        return kind switch
        {
            PdfDestinationKind.XYZ => new PdfDestination(pageIndex, kind, Left: Num(2), Top: Num(3), Zoom: Num(4) is > 0 and var z ? z : null),
            PdfDestinationKind.FitH or PdfDestinationKind.FitBH => new PdfDestination(pageIndex, kind, Top: Num(2)),
            PdfDestinationKind.FitV or PdfDestinationKind.FitBV => new PdfDestination(pageIndex, kind, Left: Num(2)),
            PdfDestinationKind.FitR => new PdfDestination(pageIndex, kind, Left: Num(2), Bottom: Num(3), Right: Num(4), Top: Num(5)),
            _ => new PdfDestination(pageIndex, kind),
        };
    }
}

internal static class NameTree
{
    public static PdfObject? Lookup(PdfDictionary node, string key, int depth = 0)
    {
        if (depth > 32) return null;
        if (node.GetArray(PdfName.Names) is { } names)
        {
            for (int i = 0; i + 1 < names.Count; i += 2)
            {
                if (names[i] is PdfString s && (s.ToLatin1() == key || s.ToText() == key)) return names[i + 1];
            }
        }
        if (node.GetArray(PdfName.Kids) is { } kids)
        {
            for (int i = 0; i < kids.Count; i++)
            {
                if (kids[i] is not PdfDictionary kid) continue;
                if (kid.GetArray(PdfName.Limits) is { Count: 2 } limits && limits[0] is PdfString lo && limits[1] is PdfString hi)
                {
                    string l = lo.ToLatin1(), h = hi.ToLatin1();
                    if (string.CompareOrdinal(key, l) < 0 || string.CompareOrdinal(key, h) > 0) continue;
                }
                if (Lookup(kid, key, depth + 1) is { } found) return found;
            }
        }
        return null;
    }
}

internal static class NumberTree
{
    public static void Collect(PdfDictionary node, List<(int Key, PdfObject Value)> result, int depth = 0)
    {
        if (depth > 32) return;
        if (node.GetArray(PdfName.Nums) is { } nums)
        {
            for (int i = 0; i + 1 < nums.Count; i += 2)
                if (nums[i] is PdfNumber n) result.Add((n.IntValue, nums[i + 1]));
        }
        if (node.GetArray(PdfName.Kids) is { } kids)
        {
            for (int i = 0; i < kids.Count; i++)
                if (kids[i] is PdfDictionary kid) Collect(kid, result, depth + 1);
        }
    }
}

internal static class PageLabels
{
    public static string?[] Build(PdfDocument document)
    {
        var labels = new string?[document.PageCount];
        if (document.Catalog.GetDictionary(PdfName.PageLabels) is not { } root) return labels;
        var ranges = new List<(int Key, PdfObject Value)>();
        NumberTree.Collect(root, ranges);
        ranges.Sort((a, b) => a.Key.CompareTo(b.Key));
        for (int r = 0; r < ranges.Count; r++)
        {
            int start = Math.Max(0, ranges[r].Key);
            int end = r + 1 < ranges.Count ? Math.Min(ranges[r + 1].Key, labels.Length) : labels.Length;
            var dict = ranges[r].Value as PdfDictionary;
            var style = dict?.GetName(PdfName.S)?.Value;
            var prefix = dict?.GetText(PdfName.P) ?? "";
            int first = Math.Max(1, dict?.GetInt(PdfName.St, 1) ?? 1);
            for (int i = start; i < end; i++)
            {
                int n = first + (i - start);
                labels[i] = prefix + style switch
                {
                    "D" => n.ToString(System.Globalization.CultureInfo.InvariantCulture),
                    "R" => ToRoman(n).ToUpperInvariant(),
                    "r" => ToRoman(n),
                    "A" => ToLetters(n).ToUpperInvariant(),
                    "a" => ToLetters(n),
                    _ => "",
                };
            }
        }
        return labels;
    }

    private static string ToRoman(int n)
    {
        if (n <= 0 || n > 39999) return n.ToString(System.Globalization.CultureInfo.InvariantCulture);
        ReadOnlySpan<int> values = [1000, 900, 500, 400, 100, 90, 50, 40, 10, 9, 5, 4, 1];
        string[] symbols = ["m", "cm", "d", "cd", "c", "xc", "l", "xl", "x", "ix", "v", "iv", "i"];
        var sb = new StringBuilder();
        for (int i = 0; i < values.Length; i++)
            while (n >= values[i])
            {
                sb.Append(symbols[i]);
                n -= values[i];
            }
        return sb.ToString();
    }

    private static string ToLetters(int n)
    {
        char letter = (char)('a' + (n - 1) % 26);
        return new string(letter, (n - 1) / 26 + 1);
    }
}

internal static class OutlineParser
{
    public static IReadOnlyList<PdfOutlineItem> Parse(PdfDocument document)
    {
        try
        {
            var outlines = document.Catalog.GetDictionary(PdfName.Outlines);
            if (outlines is null) return [];
            var visited = new HashSet<PdfDictionary>(ReferenceEqualityComparer.Instance);
            return ParseLevel(document, outlines.GetDictionary(PdfName.First), visited, 0);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return [];
        }
    }

    private static List<PdfOutlineItem> ParseLevel(PdfDocument document, PdfDictionary? item, HashSet<PdfDictionary> visited, int depth)
    {
        var result = new List<PdfOutlineItem>();
        while (item is not null && depth < 64 && visited.Add(item) && visited.Count < 100_000)
        {
            var (dest, uri, named) = Actions.Read(document, item.Get(PdfName.Dest), item.GetDictionary(PdfName.A));
            int flags = item.GetInt(PdfName.F);
            RgbColor? color = item.GetArray(PdfName.C) is { Count: 3 } c && (c.GetNumber(0) != 0 || c.GetNumber(1) != 0 || c.GetNumber(2) != 0)
                ? new RgbColor((float)c.GetNumber(0), (float)c.GetNumber(1), (float)c.GetNumber(2))
                : null;
            result.Add(new PdfOutlineItem
            {
                Title = (item.GetText(PdfName.Title) ?? "").Replace('\r', ' ').Replace('\n', ' ').Trim(),
                Destination = dest,
                Uri = uri,
                NamedAction = named,
                IsOpen = item.GetInt(PdfName.Count) > 0,
                IsItalic = (flags & 1) != 0,
                IsBold = (flags & 2) != 0,
                Color = color,
                Children = ParseLevel(document, item.GetDictionary(PdfName.First), visited, depth + 1),
            });
            item = item.GetDictionary(PdfName.Next);
        }
        return result;
    }
}

/// <summary>Visibility of optional content groups according to the default configuration (/OCProperties /D).</summary>
internal sealed class OptionalContentConfig
{
    private readonly HashSet<PdfDictionary> _hidden = new(ReferenceEqualityComparer.Instance);
    private readonly bool _baseOff;
    private readonly HashSet<PdfDictionary> _on = new(ReferenceEqualityComparer.Instance);

    public OptionalContentConfig(PdfDictionary? ocProperties)
    {
        var d = ocProperties?.GetDictionary(PdfName.D);
        if (d is null) return;
        _baseOff = d.GetName(PdfName.BaseState)?.Value == "OFF";
        if (d.GetArray(PdfName.OFF) is { } off)
            for (int i = 0; i < off.Count; i++)
                if (off[i] is PdfDictionary g) _hidden.Add(g);
        if (d.GetArray(PdfName.ON) is { } on)
            for (int i = 0; i < on.Count; i++)
                if (on[i] is PdfDictionary g) _on.Add(g);
    }

    private bool IsGroupVisible(PdfDictionary group)
    {
        if (_baseOff) return _on.Contains(group);
        return !_hidden.Contains(group);
    }

    /// <summary>Evaluates an optional content group or membership dictionary.</summary>
    public bool IsVisible(PdfDictionary? oc, int depth = 0)
    {
        if (oc is null || depth > 16) return true;
        var type = oc.GetName(PdfName.Type)?.Value;
        if (type == "OCG") return IsGroupVisible(oc);
        if (type != "OCMD") return true;

        if (oc.GetArray(PdfName.VE) is { } ve) return EvaluateExpression(ve, depth);
        var policy = oc.GetName(PdfName.P)?.Value ?? "AnyOn";
        var groups = new List<PdfDictionary>();
        switch (oc.Get(PdfName.OCGs))
        {
            case PdfDictionary g:
                groups.Add(g);
                break;
            case PdfArray arr:
                for (int i = 0; i < arr.Count; i++)
                    if (arr[i] is PdfDictionary gg) groups.Add(gg);
                break;
        }
        if (groups.Count == 0) return true;
        return policy switch
        {
            "AllOn" => groups.All(IsGroupVisible),
            "AnyOff" => groups.Any(g => !IsGroupVisible(g)),
            "AllOff" => groups.All(g => !IsGroupVisible(g)),
            _ => groups.Any(IsGroupVisible),
        };
    }

    private bool EvaluateExpression(PdfArray expr, int depth)
    {
        if (depth > 16 || expr.Count == 0) return true;
        var op = (expr[0] as PdfName)?.Value;
        var operands = new List<bool>();
        for (int i = 1; i < expr.Count; i++)
        {
            operands.Add(expr[i] switch
            {
                PdfArray sub => EvaluateExpression(sub, depth + 1),
                PdfDictionary g => IsGroupVisible(g),
                _ => true,
            });
        }
        return op switch
        {
            "And" => operands.All(x => x),
            "Or" => operands.Any(x => x),
            "Not" => operands.Count > 0 && !operands[0],
            _ => true,
        };
    }
}
