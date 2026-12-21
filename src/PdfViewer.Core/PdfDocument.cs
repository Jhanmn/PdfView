using System.Collections.Concurrent;
using System.Globalization;
using PdfViewer.Core.Fonts;
using PdfViewer.Core.Graphics;
using PdfViewer.Core.Objects;
using PdfViewer.Core.Parsing;
using PdfViewer.Core.Security;

namespace PdfViewer.Core;

/// <summary>Document information dictionary (ISO 32000-1, 14.3.3).</summary>
public sealed record PdfDocumentInfo(
    string? Title, string? Author, string? Subject, string? Keywords, string? Creator, string? Producer,
    DateTimeOffset? CreationDate, DateTimeOffset? ModificationDate);

/// <summary>A loaded PDF document. Thread-safe for concurrent page access and rendering.</summary>
public sealed class PdfDocument : IDisposable
{
    private readonly XRef _xref;
    private readonly List<PageEntry> _pageEntries = [];
    private readonly Dictionary<PdfReference, int> _pageIndexByRef = [];
    private readonly ConcurrentDictionary<int, PdfPage> _pages = new();
    private readonly Lazy<IReadOnlyList<PdfOutlineItem>> _outline;
    private readonly Lazy<PdfDocumentInfo> _info;
    private readonly Lazy<string?[]> _pageLabels;
    private readonly Lazy<OptionalContentConfig> _optionalContent;

    internal sealed record PageEntry(PdfDictionary Dict, PdfReference? Ref, PdfDictionary? Resources, PdfArray? MediaBox, PdfArray? CropBox, int Rotate);

    private PdfDocument(XRef xref)
    {
        _xref = xref;
        LoadPageTree();
        if (_pageEntries.Count == 0) throw new PdfFormatException("Document has no pages");
        _outline = new Lazy<IReadOnlyList<PdfOutlineItem>>(() => OutlineParser.Parse(this), LazyThreadSafetyMode.ExecutionAndPublication);
        _info = new Lazy<PdfDocumentInfo>(ReadInfo, LazyThreadSafetyMode.ExecutionAndPublication);
        _pageLabels = new Lazy<string?[]>(() => PageLabels.Build(this), LazyThreadSafetyMode.ExecutionAndPublication);
        _optionalContent = new Lazy<OptionalContentConfig>(() => new OptionalContentConfig(Catalog.GetDictionary(PdfName.OCProperties)), LazyThreadSafetyMode.ExecutionAndPublication);
        Fonts = new FontCache(this);
    }

    /// <summary>Opens a document from a file. Throws <see cref="PdfPasswordException"/> when a password is required.</summary>
    public static PdfDocument Open(string path, string? password = null) => Open(File.ReadAllBytes(path), password);

    public static PdfDocument Open(Stream stream, string? password = null)
    {
        if (stream is MemoryStream ms && ms.TryGetBuffer(out var segment) && segment.Offset == 0 && segment.Count == segment.Array!.Length)
            return Open(segment.Array, password);
        using var copy = new MemoryStream();
        stream.CopyTo(copy);
        return Open(copy.ToArray(), password);
    }

    public static PdfDocument Open(byte[] data, string? password = null)
    {
        ArgumentNullException.ThrowIfNull(data);
        try
        {
            return new PdfDocument(XRef.Open(data, password));
        }
        catch (PdfPasswordException)
        {
            throw;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // Structure looked fine but pages could not be loaded: rebuild everything from a full scan.
            try
            {
                return new PdfDocument(XRef.Open(data, password, forceRecovery: true));
            }
            catch (PdfPasswordException)
            {
                throw;
            }
            catch (Exception)
            {
                throw new PdfFormatException("Invalid or corrupted PDF file: " + ex.Message, ex);
            }
        }
    }

    public static Task<PdfDocument> OpenAsync(string path, string? password = null, CancellationToken cancellationToken = default) =>
        Task.Run(async () => Open(await File.ReadAllBytesAsync(path, cancellationToken).ConfigureAwait(false), password), cancellationToken);

    public static Task<PdfDocument> OpenAsync(Stream stream, string? password = null, CancellationToken cancellationToken = default) =>
        Task.Run(() => Open(stream, password), cancellationToken);

    internal XRef XRef => _xref;
    internal FontCache Fonts { get; }
    internal PdfDictionary Catalog => _xref.Root;
    internal OptionalContentConfig OptionalContent => _optionalContent.Value;

    public int PageCount => _pageEntries.Count;
    public string Version => Catalog.GetName(PdfName.Version)?.Value ?? _xref.Version;
    public bool IsEncrypted => _xref.Security is not null;

    /// <summary>True when the cross-reference data was broken and had to be rebuilt.</summary>
    public bool WasRepaired => _xref.IsRecovered;

    public PdfDocumentInfo Info => _info.Value;
    public IReadOnlyList<PdfOutlineItem> Outline => _outline.Value;

    /// <summary>Gets a page by zero-based index.</summary>
    public PdfPage GetPage(int index)
    {
        if ((uint)index >= (uint)_pageEntries.Count) throw new ArgumentOutOfRangeException(nameof(index));
        return _pages.GetOrAdd(index, i => new PdfPage(this, i, _pageEntries[i]));
    }

    public IEnumerable<PdfPage> Pages
    {
        get
        {
            for (int i = 0; i < PageCount; i++) yield return GetPage(i);
        }
    }

    /// <summary>Page label (e.g. "iv", "A-3") as defined by /PageLabels, or null when not defined.</summary>
    public string? GetPageLabel(int index) => (uint)index < (uint)_pageLabels.Value.Length ? _pageLabels.Value[index] : null;

    internal int? GetPageIndex(PdfReference reference) => _pageIndexByRef.TryGetValue(reference, out var i) ? i : null;

    /// <summary>Resolves an explicit or named destination to a page and view.</summary>
    public PdfDestination? ResolveDestination(PdfObject? dest) => Destinations.Resolve(this, dest);

    private void LoadPageTree()
    {
        if (Catalog.Get(PdfName.Pages) is not PdfDictionary root) return;
        var visited = new HashSet<PdfDictionary>(ReferenceEqualityComparer.Instance);
        var stack = new Stack<(PdfObject Node, PdfDictionary? Res, PdfArray? Media, PdfArray? Crop, int Rotate, int Depth)>();
        stack.Push((Catalog.GetRaw(PdfName.Pages)!, null, null, null, 0, 0));
        while (stack.Count > 0)
        {
            var (node, res, media, crop, rotate, depth) = stack.Pop();
            var reference = node as PdfReference;
            var dict = (reference is not null ? _xref.Fetch(reference) : node) as PdfDictionary;
            if (dict is null || !visited.Add(dict) || depth > 64) continue;

            res = dict.Get(PdfName.Resources) as PdfDictionary ?? res;
            media = dict.GetArray(PdfName.MediaBox) ?? media;
            crop = dict.GetArray(PdfName.CropBox) ?? crop;
            if (dict.Get(PdfName.Rotate) is PdfNumber r) rotate = r.IntValue;

            var kids = dict.GetArray(PdfName.Kids);
            var type = dict.GetName(PdfName.Type)?.Value;
            if (kids is not null && type != "Page")
            {
                for (int i = kids.Count - 1; i >= 0; i--) stack.Push((kids.GetRaw(i), res, media, crop, rotate, depth + 1));
                continue;
            }
            if (type is not null && type != "Page" && kids is null && !dict.ContainsKey(PdfName.Contents) && !dict.ContainsKey(PdfName.MediaBox)) continue;
            if (reference is not null) _pageIndexByRef.TryAdd(reference, _pageEntries.Count);
            _pageEntries.Add(new PageEntry(dict, reference, res, media, crop, rotate));
        }
    }

    private PdfDocumentInfo ReadInfo()
    {
        var info = _xref.Trailer.GetDictionary(PdfName.Info);
        if (info is null) return new PdfDocumentInfo(null, null, null, null, null, null, null, null);
        string? Text(PdfName key) => info.GetText(key) is { } s && !string.IsNullOrWhiteSpace(s) ? s.Trim('\0', ' ') : null;
        return new PdfDocumentInfo(Text(PdfName.Title), Text(PdfName.Author), Text(PdfName.Subject), Text(PdfName.Keywords),
            Text(PdfName.Creator), Text(PdfName.Producer), ParseDate(Text(PdfName.CreationDate)), ParseDate(Text(PdfName.ModDate)));
    }

    /// <summary>Parses a PDF date string (D:YYYYMMDDHHmmSSOHH'mm').</summary>
    public static DateTimeOffset? ParseDate(string? s)
    {
        if (string.IsNullOrEmpty(s)) return null;
        if (s.StartsWith("D:", StringComparison.Ordinal)) s = s[2..];
        int Part(int start, int len, int def) =>
            s.Length >= start + len && int.TryParse(s.AsSpan(start, len), NumberStyles.None, CultureInfo.InvariantCulture, out var v) ? v : def;
        int year = Part(0, 4, -1);
        if (year < 0) return null;
        int month = Math.Clamp(Part(4, 2, 1), 1, 12), day = Math.Clamp(Part(6, 2, 1), 1, 31);
        int hour = Math.Clamp(Part(8, 2, 0), 0, 23), minute = Math.Clamp(Part(10, 2, 0), 0, 59), second = Math.Clamp(Part(12, 2, 0), 0, 59);
        var offset = TimeSpan.Zero;
        if (s.Length > 14 && (s[14] == '+' || s[14] == '-'))
        {
            int oh = Part(15, 2, 0), om = s.Length > 18 ? Part(18, 2, 0) : 0;
            offset = new TimeSpan(oh, om, 0);
            if (s[14] == '-') offset = -offset;
        }
        try
        {
            day = Math.Min(day, DateTime.DaysInMonth(year, month));
            return new DateTimeOffset(year, month, day, hour, minute, second, offset);
        }
        catch (ArgumentException)
        {
            return null;
        }
    }

    public void Dispose()
    {
        _pages.Clear();
        Fonts.Clear();
    }
}
