using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Metadata;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using Avalonia.Threading;
using PdfViewer.Avalonia.Rendering;
using PdfViewer.Core;
using PdfViewer.Core.Security;
using PdfViewer.Core.Text;
using SkiaSharp;
using PdfMatrix = PdfViewer.Core.Graphics.Matrix;

namespace PdfViewer.Avalonia.Controls;

public enum PdfZoomMode { Custom, FitWidth, FitPage }

public enum PdfInteractionMode { Select, Pan }

/// <summary>Page arrangement (pdf.js scroll/spread modes).</summary>
public enum PdfLayoutMode { Vertical, Horizontal, TwoPage, TwoPageCover }

public sealed class PdfLinkClickedEventArgs(PdfLink link) : EventArgs
{
    public PdfLink Link { get; } = link;

    /// <summary>Set to true to suppress the default action (navigation / opening the URI).</summary>
    public bool Handled { get; set; }
}

/// <summary>A search hit on a page.</summary>
public readonly record struct PdfSearchResult(int PageIndex, PdfTextRange Range);

/// <summary>Scrollable, zoomable PDF page view. Rendering happens on background threads.</summary>
[TemplatePart("PART_ScrollViewer", typeof(ScrollViewer))]
public class PdfView : TemplatedControl
{
    public const double PointsToDip = 96.0 / 72.0;
    private const long MaxPagePixels = 16_000_000;

    public static readonly StyledProperty<PdfDocument?> DocumentProperty = AvaloniaProperty.Register<PdfView, PdfDocument?>(nameof(Document));
    public static readonly StyledProperty<string?> SourceProperty = AvaloniaProperty.Register<PdfView, string?>(nameof(Source));
    public static readonly StyledProperty<double> ZoomProperty = AvaloniaProperty.Register<PdfView, double>(nameof(Zoom), 1.0, coerce: (_, v) => Math.Clamp(double.IsFinite(v) ? v : 1, 0.05, 16));
    public static readonly StyledProperty<PdfZoomMode> ZoomModeProperty = AvaloniaProperty.Register<PdfView, PdfZoomMode>(nameof(ZoomMode), PdfZoomMode.FitWidth);
    public static readonly StyledProperty<int> RotationProperty = AvaloniaProperty.Register<PdfView, int>(nameof(Rotation), coerce: (_, v) => ((v % 360) + 360) % 360 / 90 * 90);
    public static readonly StyledProperty<double> PageSpacingProperty = AvaloniaProperty.Register<PdfView, double>(nameof(PageSpacing), 12);
    public static readonly StyledProperty<PdfLayoutMode> LayoutModeProperty = AvaloniaProperty.Register<PdfView, PdfLayoutMode>(nameof(LayoutMode));
    public static readonly StyledProperty<bool> RightToLeftSpreadsProperty = AvaloniaProperty.Register<PdfView, bool>(nameof(RightToLeftSpreads));
    public static readonly StyledProperty<PdfInteractionMode> InteractionModeProperty = AvaloniaProperty.Register<PdfView, PdfInteractionMode>(nameof(InteractionMode));
    public static readonly StyledProperty<bool> AutoCopySelectionProperty = AvaloniaProperty.Register<PdfView, bool>(nameof(AutoCopySelection));
    public static readonly StyledProperty<IBrush?> SelectionBrushProperty = AvaloniaProperty.Register<PdfView, IBrush?>(nameof(SelectionBrush), new SolidColorBrush(Color.FromArgb(0x60, 0x33, 0x88, 0xFF)));
    public static readonly StyledProperty<IBrush?> SearchHighlightBrushProperty = AvaloniaProperty.Register<PdfView, IBrush?>(nameof(SearchHighlightBrush), new SolidColorBrush(Color.FromArgb(0x70, 0xFF, 0xE0, 0x00)));
    public static readonly StyledProperty<IBrush?> CurrentSearchHighlightBrushProperty = AvaloniaProperty.Register<PdfView, IBrush?>(nameof(CurrentSearchHighlightBrush), new SolidColorBrush(Color.FromArgb(0x90, 0xFF, 0x80, 0x00)));
    public static readonly StyledProperty<IBrush?> PageShadowBrushProperty = AvaloniaProperty.Register<PdfView, IBrush?>(nameof(PageShadowBrush), new SolidColorBrush(Color.FromArgb(0x40, 0, 0, 0)));

    public static readonly DirectProperty<PdfView, int> PageNumberProperty = AvaloniaProperty.RegisterDirect<PdfView, int>(nameof(PageNumber), o => o.PageNumber, (o, v) => o.PageNumber = v);
    public static readonly DirectProperty<PdfView, int> PageCountProperty = AvaloniaProperty.RegisterDirect<PdfView, int>(nameof(PageCount), o => o.PageCount);
    public static readonly DirectProperty<PdfView, string> SelectedTextProperty = AvaloniaProperty.RegisterDirect<PdfView, string>(nameof(SelectedText), o => o.SelectedText);
    public static readonly DirectProperty<PdfView, bool> IsLoadingProperty = AvaloniaProperty.RegisterDirect<PdfView, bool>(nameof(IsLoading), o => o.IsLoading);
    public static readonly DirectProperty<PdfView, string?> LoadErrorProperty = AvaloniaProperty.RegisterDirect<PdfView, string?>(nameof(LoadError), o => o.LoadError);
    public static readonly DirectProperty<PdfView, bool> IsPasswordRequiredProperty = AvaloniaProperty.RegisterDirect<PdfView, bool>(nameof(IsPasswordRequired), o => o.IsPasswordRequired);
    public static readonly DirectProperty<PdfView, int> SearchResultCountProperty = AvaloniaProperty.RegisterDirect<PdfView, int>(nameof(SearchResultCount), o => o.SearchResultCount);
    public static readonly DirectProperty<PdfView, int> CurrentSearchResultProperty = AvaloniaProperty.RegisterDirect<PdfView, int>(nameof(CurrentSearchResult), o => o.CurrentSearchResult);

    private readonly PdfPagesPresenter _presenter;
    private ScrollViewer? _scrollViewer;
    private Rect[] _pageRects = [];
    private Size _extent;
    private int _pageNumber, _pageCount, _searchResultCount, _currentSearchResult = -1;
    private string _selectedText = "";
    private bool _isLoading, _isPasswordRequired, _updatingPageNumber;
    private string? _loadError;
    private object? _lastSource;
    private int _generation;

    // Rendering
    private readonly Dictionary<int, PageBitmap> _bitmaps = [];
    private readonly Dictionary<int, PageBitmap> _details = [];
    private readonly Dictionary<long, RenderJob> _jobs = [];
    private readonly object _jobLock = new();
    private int _workers;

    // Text, selection, search
    private readonly Dictionary<int, PdfPageText> _texts = [];
    private readonly HashSet<int> _textLoading = [];
    private (int Page, int Char)? _selAnchor, _selFocus;
    private List<PdfSearchResult> _searchResults = [];
    private CancellationTokenSource? _searchCts;
    private Point? _panStart;
    private Vector _panOffset;
    private bool _selecting, _dragged;
    private Point _pressPoint;

    internal sealed record PageBitmap(Bitmap Bitmap, double Scale, int Rotation, Rect PixelRegion);

    private sealed class RenderJob
    {
        public required int Page;
        public required double Scale;
        public required int Rotation;
        public required SKRectI? Region;
        public required int Priority;
        public required int Generation;
        public required PdfDocument Doc;
        public CancellationTokenSource Cts = new();
        public bool Running;
    }

    static PdfView()
    {
        FocusableProperty.OverrideDefaultValue<PdfView>(true);
        AffectsArrange<PdfView>(ZoomProperty, RotationProperty, PageSpacingProperty, LayoutModeProperty, RightToLeftSpreadsProperty);
    }

    public PdfView()
    {
        AvaloniaSystemFontProvider.EnsureInstalled();
        _presenter = new PdfPagesPresenter(this);
        AddHandler(PointerWheelChangedEvent, OnPreviewWheel, global::Avalonia.Interactivity.RoutingStrategies.Tunnel);
    }

    // ------------------------------------------------------------------ properties

    public PdfDocument? Document { get => GetValue(DocumentProperty); set => SetValue(DocumentProperty, value); }

    /// <summary>File path of a PDF to open (convenience for XAML).</summary>
    public string? Source { get => GetValue(SourceProperty); set => SetValue(SourceProperty, value); }

    /// <summary>Zoom factor: 1.0 shows pages at their physical size (96 DIP per inch).</summary>
    public double Zoom { get => GetValue(ZoomProperty); set => SetValue(ZoomProperty, value); }

    public PdfZoomMode ZoomMode { get => GetValue(ZoomModeProperty); set => SetValue(ZoomModeProperty, value); }

    /// <summary>Additional clockwise view rotation in degrees (multiple of 90).</summary>
    public int Rotation { get => GetValue(RotationProperty); set => SetValue(RotationProperty, value); }

    public double PageSpacing { get => GetValue(PageSpacingProperty); set => SetValue(PageSpacingProperty, value); }
    public PdfLayoutMode LayoutMode { get => GetValue(LayoutModeProperty); set => SetValue(LayoutModeProperty, value); }

    /// <summary>Arranges two-page spreads right-to-left (reading direction toggle known from pdfcraft).</summary>
    public bool RightToLeftSpreads { get => GetValue(RightToLeftSpreadsProperty); set => SetValue(RightToLeftSpreadsProperty, value); }

    public PdfInteractionMode InteractionMode { get => GetValue(InteractionModeProperty); set => SetValue(InteractionModeProperty, value); }

    /// <summary>Copy selected text to the clipboard as soon as the selection is made (pdfcraft "auto copy").</summary>
    public bool AutoCopySelection { get => GetValue(AutoCopySelectionProperty); set => SetValue(AutoCopySelectionProperty, value); }

    public IBrush? SelectionBrush { get => GetValue(SelectionBrushProperty); set => SetValue(SelectionBrushProperty, value); }
    public IBrush? SearchHighlightBrush { get => GetValue(SearchHighlightBrushProperty); set => SetValue(SearchHighlightBrushProperty, value); }
    public IBrush? CurrentSearchHighlightBrush { get => GetValue(CurrentSearchHighlightBrushProperty); set => SetValue(CurrentSearchHighlightBrushProperty, value); }
    public IBrush? PageShadowBrush { get => GetValue(PageShadowBrushProperty); set => SetValue(PageShadowBrushProperty, value); }

    /// <summary>Current (1-based) page; setting it scrolls to the page.</summary>
    public int PageNumber
    {
        get => _pageNumber;
        set
        {
            int clamped = PageCount == 0 ? 0 : Math.Clamp(value, 1, PageCount);
            if (SetAndRaise(PageNumberProperty, ref _pageNumber, clamped) && !_updatingPageNumber && clamped > 0) ScrollToPage(clamped - 1, null);
        }
    }

    public int PageCount { get => _pageCount; private set => SetAndRaise(PageCountProperty, ref _pageCount, value); }
    public string SelectedText { get => _selectedText; private set => SetAndRaise(SelectedTextProperty, ref _selectedText, value); }
    public bool IsLoading { get => _isLoading; private set => SetAndRaise(IsLoadingProperty, ref _isLoading, value); }
    public string? LoadError { get => _loadError; private set => SetAndRaise(LoadErrorProperty, ref _loadError, value); }
    public bool IsPasswordRequired { get => _isPasswordRequired; private set => SetAndRaise(IsPasswordRequiredProperty, ref _isPasswordRequired, value); }
    public int SearchResultCount { get => _searchResultCount; private set => SetAndRaise(SearchResultCountProperty, ref _searchResultCount, value); }

    /// <summary>Index of the current search hit (-1 when none).</summary>
    public int CurrentSearchResult { get => _currentSearchResult; private set => SetAndRaise(CurrentSearchResultProperty, ref _currentSearchResult, value); }

    public IReadOnlyList<PdfSearchResult> SearchResults => _searchResults;

    public event EventHandler<PdfLinkClickedEventArgs>? LinkClicked;
    public event EventHandler? DocumentLoaded;

    internal IReadOnlyList<Rect> PageRects => _pageRects;
    internal double LayoutScale => Zoom * PointsToDip;

    // ------------------------------------------------------------------ template & properties

    protected override void OnApplyTemplate(TemplateAppliedEventArgs e)
    {
        base.OnApplyTemplate(e);
        if (_scrollViewer is not null)
        {
            _scrollViewer.ScrollChanged -= OnScrollChanged;
            _scrollViewer.Content = null;
        }
        _scrollViewer = e.NameScope.Find<ScrollViewer>("PART_ScrollViewer");
        if (_scrollViewer is not null)
        {
            _scrollViewer.Content = _presenter;
            _scrollViewer.ScrollChanged += OnScrollChanged;
        }
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == DocumentProperty) OnDocumentChanged(change.GetOldValue<PdfDocument?>(), change.GetNewValue<PdfDocument?>());
        else if (change.Property == SourceProperty && change.GetNewValue<string?>() is { Length: > 0 } path) _ = OpenAsync(path);
        else if (change.Property == ZoomModeProperty) ApplyZoomMode();
        else if (change.Property == ZoomProperty || change.Property == RotationProperty || change.Property == PageSpacingProperty ||
                 change.Property == LayoutModeProperty || change.Property == RightToLeftSpreadsProperty)
        {
            if (change.Property != ZoomProperty && ZoomMode != PdfZoomMode.Custom) ApplyZoomMode();
            UpdateLayoutRects();
        }
        else if (change.Property == InteractionModeProperty) _presenter.Cursor = null;
    }

    protected override Size ArrangeOverride(Size finalSize)
    {
        var result = base.ArrangeOverride(finalSize);
        if (ZoomMode != PdfZoomMode.Custom) ApplyZoomMode();
        return result;
    }

    // ------------------------------------------------------------------ opening documents

    public Task OpenAsync(string path, string? password = null) => OpenCoreAsync(path, password, () => PdfDocument.Open(path, password));

    public Task OpenAsync(byte[] data, string? password = null) => OpenCoreAsync(data, password, () => PdfDocument.Open(data, password));

    public async Task OpenAsync(Stream stream, string? password = null)
    {
        using var ms = new MemoryStream();
        await stream.CopyToAsync(ms).ConfigureAwait(true);
        await OpenAsync(ms.ToArray(), password).ConfigureAwait(true);
    }

    /// <summary>Retries the last open request with a password.</summary>
    public Task SubmitPasswordAsync(string password) => _lastSource switch
    {
        string path => OpenAsync(path, password),
        byte[] data => OpenAsync(data, password),
        _ => Task.CompletedTask,
    };

    private async Task OpenCoreAsync(object source, string? password, Func<PdfDocument> open)
    {
        _lastSource = source;
        IsLoading = true;
        LoadError = null;
        IsPasswordRequired = false;
        try
        {
            var doc = await Task.Run(open).ConfigureAwait(true);
            var old = Document;
            Document = doc;
            old?.Dispose();
        }
        catch (PdfPasswordException ex)
        {
            IsPasswordRequired = true;
            LoadError = ex.IncorrectPassword ? "Incorrect password." : null;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            LoadError = ex.Message;
        }
        finally
        {
            IsLoading = false;
        }
    }

    private void OnDocumentChanged(PdfDocument? oldDoc, PdfDocument? newDoc)
    {
        _generation++;
        CancelAllJobs();
        foreach (var b in _bitmaps.Values) b.Bitmap.Dispose();
        foreach (var b in _details.Values) b.Bitmap.Dispose();
        _bitmaps.Clear();
        _details.Clear();
        _texts.Clear();
        _textLoading.Clear();
        ClearSelection();
        ClearSearch();
        PageCount = newDoc?.PageCount ?? 0;
        _updatingPageNumber = true;
        PageNumber = PageCount > 0 ? 1 : 0;
        _updatingPageNumber = false;
        if (ZoomMode != PdfZoomMode.Custom) ApplyZoomMode();
        UpdateLayoutRects();
        if (_scrollViewer is not null) _scrollViewer.Offset = default;
        if (newDoc is not null) DocumentLoaded?.Invoke(this, EventArgs.Empty);
    }

    // ------------------------------------------------------------------ layout

    private Size PageSizeDip(int index)
    {
        var page = Document!.GetPage(index);
        bool swap = Rotation % 180 != 0;
        double w = swap ? page.Height : page.Width, h = swap ? page.Width : page.Height;
        return new Size(w * LayoutScale, h * LayoutScale);
    }

    internal void UpdateLayoutRects()
    {
        var doc = Document;
        if (doc is null)
        {
            _pageRects = [];
            _extent = default;
            _presenter.InvalidateMeasure();
            _presenter.InvalidateVisual();
            return;
        }
        double spacing = PageSpacing;
        int n = doc.PageCount;
        var rects = new Rect[n];
        var sizes = new Size[n];
        for (int i = 0; i < n; i++) sizes[i] = PageSizeDip(i);
        double extentW = 0, extentH = 0;
        switch (LayoutMode)
        {
            case PdfLayoutMode.Horizontal:
            {
                double x = spacing, maxH = sizes.Max(s => s.Height);
                for (int i = 0; i < n; i++)
                {
                    rects[i] = new Rect(x, spacing + (maxH - sizes[i].Height) / 2, sizes[i].Width, sizes[i].Height);
                    x += sizes[i].Width + spacing;
                }
                extentW = x;
                extentH = maxH + 2 * spacing;
                break;
            }
            case PdfLayoutMode.TwoPage:
            case PdfLayoutMode.TwoPageCover:
            {
                var spreads = new List<int[]>();
                int start = 0;
                if (LayoutMode == PdfLayoutMode.TwoPageCover && n > 0)
                {
                    spreads.Add([0]);
                    start = 1;
                }
                for (int i = start; i < n; i += 2) spreads.Add(i + 1 < n ? [i, i + 1] : [i]);
                double maxW = spreads.Max(s => s.Sum(p => sizes[p].Width) + (s.Length - 1) * spacing / 2);
                double y = spacing;
                foreach (var spread in spreads)
                {
                    double w = spread.Sum(p => sizes[p].Width) + (spread.Length - 1) * spacing / 2;
                    double h = spread.Max(p => sizes[p].Height);
                    double x = spacing + (maxW - w) / 2;
                    var order = RightToLeftSpreads ? spread.Reverse().ToArray() : spread;
                    foreach (var p in order)
                    {
                        rects[p] = new Rect(x, y + (h - sizes[p].Height) / 2, sizes[p].Width, sizes[p].Height);
                        x += sizes[p].Width + spacing / 2;
                    }
                    y += h + spacing;
                }
                extentW = maxW + 2 * spacing;
                extentH = y;
                break;
            }
            default:
            {
                double y = spacing, maxW = sizes.Max(s => s.Width);
                for (int i = 0; i < n; i++)
                {
                    rects[i] = new Rect(spacing + (maxW - sizes[i].Width) / 2, y, sizes[i].Width, sizes[i].Height);
                    y += sizes[i].Height + spacing;
                }
                extentW = maxW + 2 * spacing;
                extentH = y;
                break;
            }
        }
        // Center horizontally when narrower than the viewport.
        double viewportW = _scrollViewer?.Viewport.Width ?? Bounds.Width;
        if (extentW < viewportW)
        {
            double dx = (viewportW - extentW) / 2;
            for (int i = 0; i < n; i++) rects[i] = rects[i].Translate(new Vector(dx, 0));
            extentW = viewportW;
        }
        _pageRects = rects;
        _extent = new Size(extentW, extentH);
        _presenter.InvalidateMeasure();
        _presenter.InvalidateVisual();
        ScheduleRenders();
    }

    internal Size Extent => _extent;

    private void ApplyZoomMode()
    {
        var doc = Document;
        if (doc is null || _scrollViewer is null || ZoomMode == PdfZoomMode.Custom) return;
        var viewport = _scrollViewer.Viewport;
        if (viewport.Width <= 0 || viewport.Height <= 0) viewport = _scrollViewer.Bounds.Size;
        if (viewport.Width <= 0 || viewport.Height <= 0) return;
        var page = doc.GetPage(Math.Clamp(PageNumber - 1, 0, doc.PageCount - 1));
        bool swap = Rotation % 180 != 0;
        double pw = (swap ? page.Height : page.Width) * PointsToDip, ph = (swap ? page.Width : page.Height) * PointsToDip;
        if (LayoutMode is PdfLayoutMode.TwoPage or PdfLayoutMode.TwoPageCover) pw = pw * 2 + PageSpacing / 2;
        double spacing = PageSpacing * 2 + 20; // room for the vertical scrollbar
        double zoom = ZoomMode == PdfZoomMode.FitWidth
            ? (viewport.Width - spacing) / pw
            : Math.Min((viewport.Width - spacing) / pw, (viewport.Height - PageSpacing * 2) / ph);
        if (zoom > 0 && Math.Abs(zoom - Zoom) > 1e-4) SetCurrentValue(ZoomProperty, zoom);
    }

    // ------------------------------------------------------------------ navigation

    public void GoToPage(int pageNumber) => PageNumber = pageNumber;
    public void NextPage() => PageNumber = Math.Min(PageCount, PageNumber + (LayoutMode is PdfLayoutMode.TwoPage or PdfLayoutMode.TwoPageCover ? 2 : 1));
    public void PreviousPage() => PageNumber = Math.Max(1, PageNumber - (LayoutMode is PdfLayoutMode.TwoPage or PdfLayoutMode.TwoPageCover ? 2 : 1));
    public void FirstPage() => PageNumber = 1;
    public void LastPage() => PageNumber = PageCount;

    public void ZoomIn() => ZoomTo(NextZoomStep(Zoom, +1), null);
    public void ZoomOut() => ZoomTo(NextZoomStep(Zoom, -1), null);
    public void RotateClockwise() => Rotation += 90;
    public void RotateCounterClockwise() => Rotation -= 90;

    private static readonly double[] s_zoomSteps = [0.1, 0.25, 0.33, 0.5, 0.67, 0.75, 0.8, 0.9, 1, 1.1, 1.25, 1.5, 1.75, 2, 2.5, 3, 4, 5, 6, 8, 10, 12, 16];

    private static double NextZoomStep(double zoom, int direction)
    {
        if (direction > 0) return s_zoomSteps.FirstOrDefault(s => s > zoom * 1.01, s_zoomSteps[^1]);
        return s_zoomSteps.LastOrDefault(s => s < zoom * 0.99, s_zoomSteps[0]);
    }

    /// <summary>Zooms keeping <paramref name="anchor"/> (viewport coordinates; default: center) fixed.</summary>
    public void ZoomTo(double zoom, Point? anchor)
    {
        if (_scrollViewer is null || Document is null)
        {
            SetCurrentValue(ZoomModeProperty, PdfZoomMode.Custom);
            Zoom = zoom;
            return;
        }
        var viewport = _scrollViewer.Viewport;
        var a = anchor ?? new Point(viewport.Width / 2, viewport.Height / 2);
        var content = a + _scrollViewer.Offset;
        var hit = HitPage(content, nearest: true);
        PdfMatrix? toPage = null;
        if (hit >= 0) toPage = DisplayMatrix(hit).Invert();
        var pagePoint = toPage is { } inv ? inv.Transform(content.X - _pageRects[hit].X, content.Y - _pageRects[hit].Y) : default;

        SetCurrentValue(ZoomModeProperty, PdfZoomMode.Custom);
        Zoom = zoom;
        UpdateLayoutRects();
        _scrollViewer.UpdateLayout();
        if (hit >= 0)
        {
            var (x, y) = DisplayMatrix(hit).Transform(pagePoint.X, pagePoint.Y);
            var newContent = new Point(x + _pageRects[hit].X, y + _pageRects[hit].Y);
            _scrollViewer.Offset = new Vector(Math.Max(0, newContent.X - a.X), Math.Max(0, newContent.Y - a.Y));
        }
    }

    /// <summary>Navigates to a resolved destination (outline item, link).</summary>
    public void NavigateTo(PdfDestination destination)
    {
        if (Document is null || (uint)destination.PageIndex >= (uint)PageCount) return;
        if (destination.Zoom is { } z && z > 0)
        {
            SetCurrentValue(ZoomModeProperty, PdfZoomMode.Custom);
            Zoom = z;
            UpdateLayoutRects();
            _scrollViewer?.UpdateLayout();
        }
        var page = Document.GetPage(destination.PageIndex);
        (double X, double Y)? point = null;
        if (destination.Top is not null || destination.Left is not null)
            point = (destination.Left ?? page.CropBox.Left, destination.Top ?? page.CropBox.Top);
        ScrollToPage(destination.PageIndex, point);
    }

    private void ScrollToPage(int index, (double X, double Y)? pdfPoint)
    {
        if (_scrollViewer is null || (uint)index >= (uint)_pageRects.Length) return;
        var rect = _pageRects[index];
        double x = _scrollViewer.Offset.X, y = rect.Y - PageSpacing / 2;
        if (LayoutMode == PdfLayoutMode.Horizontal)
        {
            x = rect.X - PageSpacing / 2;
            y = _scrollViewer.Offset.Y;
        }
        if (pdfPoint is { } p)
        {
            var (px, py) = DisplayMatrix(index).Transform(p.X, p.Y);
            y = rect.Y + py - 8;
            if (rect.Width > _scrollViewer.Viewport.Width) x = rect.X + px - 8;
        }
        _updatingPageNumber = true;
        try
        {
            _scrollViewer.Offset = new Vector(Math.Max(0, x), Math.Max(0, y));
            SetAndRaise(PageNumberProperty, ref _pageNumber, index + 1);
        }
        finally
        {
            _updatingPageNumber = false;
        }
    }

    private void OnScrollChanged(object? sender, ScrollChangedEventArgs e)
    {
        if (e.ViewportDelta != default && ZoomMode != PdfZoomMode.Custom) ApplyZoomMode();
        if (e.ViewportDelta.X != 0) UpdateLayoutRects();
        UpdateCurrentPage();
        ScheduleRenders();
        _presenter.InvalidateVisual();
    }

    private void UpdateCurrentPage()
    {
        if (_scrollViewer is null || _pageRects.Length == 0) return;
        var view = new Rect(_scrollViewer.Offset.X, _scrollViewer.Offset.Y, _scrollViewer.Viewport.Width, _scrollViewer.Viewport.Height);
        int best = -1;
        double bestArea = 0;
        for (int i = 0; i < _pageRects.Length; i++)
        {
            var inter = _pageRects[i].Intersect(view);
            double area = inter.Width * inter.Height / Math.Max(1, _pageRects[i].Width * _pageRects[i].Height);
            if (inter.Width > 0 && inter.Height > 0 && area > bestArea + 1e-6)
            {
                bestArea = area;
                best = i;
            }
        }
        if (best < 0) return;
        _updatingPageNumber = true;
        PageNumber = best + 1;
        _updatingPageNumber = false;
    }

    internal Rect VisibleRect => _scrollViewer is null ? default : new Rect(_scrollViewer.Offset.X, _scrollViewer.Offset.Y, _scrollViewer.Viewport.Width, _scrollViewer.Viewport.Height);

    /// <summary>Maps PDF user space of a page to page-local DIPs.</summary>
    internal PdfMatrix DisplayMatrix(int index) => Document!.GetPage(index).GetDisplayMatrix(LayoutScale, Rotation);

    internal int HitPage(Point content, bool nearest)
    {
        int best = -1;
        double bestDist = double.MaxValue;
        for (int i = 0; i < _pageRects.Length; i++)
        {
            var r = _pageRects[i];
            if (r.Contains(content)) return i;
            if (!nearest) continue;
            double dx = Math.Max(0, Math.Max(r.Left - content.X, content.X - r.Right));
            double dy = Math.Max(0, Math.Max(r.Top - content.Y, content.Y - r.Bottom));
            double d = dx * dx + dy * dy;
            if (d < bestDist)
            {
                bestDist = d;
                best = i;
            }
        }
        return best;
    }

    internal (double X, double Y) ToPdf(int page, Point content)
    {
        var inv = DisplayMatrix(page).Invert();
        return inv.Transform(content.X - _pageRects[page].X, content.Y - _pageRects[page].Y);
    }

    internal Rect ToContent(int page, Core.Graphics.PdfRect pdfRect)
    {
        var r = DisplayMatrix(page).TransformRect(pdfRect);
        return new Rect(r.Left + _pageRects[page].X, r.Bottom + _pageRects[page].Y, r.Width, r.Height);
    }

    // ------------------------------------------------------------------ rendering

    internal double RenderScaling => TopLevel.GetTopLevel(this)?.RenderScaling ?? 1.0;

    internal PageBitmap? GetBitmap(int index) => _bitmaps.GetValueOrDefault(index);
    internal PageBitmap? GetDetail(int index) => _details.GetValueOrDefault(index);

    private void ScheduleRenders()
    {
        var doc = Document;
        if (doc is null || _scrollViewer is null || _pageRects.Length == 0) return;
        var view = VisibleRect;
        if (view.Width <= 0 || view.Height <= 0) return;
        var prefetch = view.Inflate(new Thickness(view.Width * 0.5, view.Height));
        double scale = LayoutScale * RenderScaling;
        int rotation = Rotation;
        var wanted = new Dictionary<long, (int Page, double Scale, SKRectI? Region, int Priority)>();
        for (int i = 0; i < _pageRects.Length; i++)
        {
            var rect = _pageRects[i];
            if (!rect.Intersects(prefetch)) continue;
            bool visible = rect.Intersects(view);
            var page = doc.GetPage(i);
            var (pw, ph) = PdfSkiaRenderer.GetPixelSize(page, scale, rotation);
            double fullScale = scale;
            if ((long)pw * ph > MaxPagePixels)
            {
                fullScale = scale * Math.Sqrt(MaxPagePixels / ((double)pw * ph));
                if (visible)
                {
                    // Detail tile: only the visible part of the page at full resolution.
                    var vis = rect.Intersect(view.Inflate(64));
                    double f = RenderScaling;
                    var region = new SKRectI((int)Math.Floor((vis.X - rect.X) * f), (int)Math.Floor((vis.Y - rect.Y) * f),
                        (int)Math.Ceiling((vis.Right - rect.X) * f), (int)Math.Ceiling((vis.Bottom - rect.Y) * f));
                    var existing = _details.GetValueOrDefault(i);
                    bool covers = existing is not null && Math.Abs(existing.Scale - scale) < 1e-6 && existing.Rotation == rotation &&
                                  existing.PixelRegion.Contains(new Rect((vis.X - rect.X) * f, (vis.Y - rect.Y) * f, vis.Width * f, vis.Height * f));
                    if (!covers)
                    {
                        var padded = new SKRectI(Math.Max(0, region.Left - 256), Math.Max(0, region.Top - 256), Math.Min(pw, region.Right + 256), Math.Min(ph, region.Bottom + 256));
                        wanted[1_000_000L + i] = (i, scale, padded, 0);
                    }
                }
            }
            var current = _bitmaps.GetValueOrDefault(i);
            if (current is null || Math.Abs(current.Scale / fullScale - 1) > 0.01 || current.Rotation != rotation)
                wanted[i] = (i, fullScale, null, visible ? 1 + (int)Math.Abs(rect.Center.Y - view.Center.Y) / 100 : 1000 + (int)Math.Abs(rect.Center.Y - view.Center.Y) / 100);
        }

        lock (_jobLock)
        {
            foreach (var (key, job) in _jobs.ToList())
            {
                if (!wanted.TryGetValue(key, out var w) || Math.Abs(w.Scale - job.Scale) > 1e-6 || job.Rotation != rotation || job.Generation != _generation)
                {
                    job.Cts.Cancel();
                    _jobs.Remove(key);
                }
            }
            foreach (var (key, w) in wanted)
            {
                if (_jobs.TryGetValue(key, out var existing))
                {
                    existing.Priority = w.Priority;
                    continue;
                }
                _jobs[key] = new RenderJob { Page = w.Page, Scale = w.Scale, Rotation = rotation, Region = w.Region, Priority = w.Priority, Generation = _generation, Doc = doc };
            }
            int maxWorkers = Math.Clamp(Environment.ProcessorCount / 2, 1, 3);
            while (_workers < maxWorkers && _jobs.Values.Any(j => !j.Running))
            {
                _workers++;
                _ = Task.Run(RenderWorker);
            }
        }
        EvictBitmaps(prefetch);
    }

    private void RenderWorker()
    {
        while (true)
        {
            RenderJob? job;
            long key;
            lock (_jobLock)
            {
                var next = _jobs.Where(kv => !kv.Value.Running).OrderBy(kv => kv.Value.Priority).FirstOrDefault();
                if (next.Value is null)
                {
                    _workers--;
                    return;
                }
                (key, job) = (next.Key, next.Value);
                job.Running = true;
            }
            var doc = job.Doc;
            Bitmap? result = null;
            Rect pixelRegion = default;
            try
            {
                var page = doc.GetPage(job.Page);
                if (page is not null && !job.Cts.IsCancellationRequested)
                {
                    using var sk = PdfSkiaRenderer.Render(page, job.Scale, job.Rotation, job.Region, cancellationToken: job.Cts.Token);
                    result = new Bitmap(PixelFormat.Bgra8888, AlphaFormat.Premul, sk.GetPixels(), new PixelSize(sk.Width, sk.Height), new Vector(96, 96), sk.RowBytes);
                    var r = job.Region ?? new SKRectI(0, 0, sk.Width, sk.Height);
                    pixelRegion = new Rect(r.Left, r.Top, r.Width, r.Height);
                }
            }
            catch (OperationCanceledException)
            {
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                System.Diagnostics.Debug.WriteLine($"PdfView: page {job.Page + 1} failed to render: {ex}");
            }
            var finished = job;
            var bitmap = result;
            Dispatcher.UIThread.Post(() =>
            {
                lock (_jobLock)
                {
                    if (_jobs.TryGetValue(key, out var j) && ReferenceEquals(j, finished)) _jobs.Remove(key);
                }
                if (bitmap is null) return;
                if (finished.Generation != _generation || finished.Cts.IsCancellationRequested)
                {
                    bitmap.Dispose();
                    return;
                }
                var target = finished.Region is null ? _bitmaps : _details;
                if (target.Remove(finished.Page, out var old)) old.Bitmap.Dispose();
                target[finished.Page] = new PageBitmap(bitmap, finished.Scale, finished.Rotation, pixelRegion);
                _presenter.InvalidateVisual();
            });
        }
    }

    private void CancelAllJobs()
    {
        lock (_jobLock)
        {
            foreach (var job in _jobs.Values) job.Cts.Cancel();
            _jobs.Clear();
        }
    }

    private void EvictBitmaps(Rect keepArea)
    {
        var keep = keepArea.Inflate(new Thickness(keepArea.Width, keepArea.Height * 2));
        foreach (var index in _bitmaps.Keys.ToList())
        {
            if (index < _pageRects.Length && _pageRects[index].Intersects(keep)) continue;
            _bitmaps.Remove(index, out var b);
            b?.Bitmap.Dispose();
        }
        foreach (var index in _details.Keys.ToList())
        {
            if (index < _pageRects.Length && _pageRects[index].Intersects(VisibleRect)) continue;
            _details.Remove(index, out var b);
            b?.Bitmap.Dispose();
        }
    }

    // ------------------------------------------------------------------ text, selection, search

    internal PdfPageText? GetText(int index)
    {
        if (_texts.TryGetValue(index, out var t)) return t;
        var doc = Document;
        if (doc is null || !_textLoading.Add(index)) return null;
        int generation = _generation;
        _ = Task.Run(() => doc.GetPage(index).ExtractText()).ContinueWith(task =>
        {
            Dispatcher.UIThread.Post(() =>
            {
                _textLoading.Remove(index);
                if (generation != _generation) return;
                _texts[index] = task.IsCompletedSuccessfully ? task.Result : PdfPageText.Empty;
                _presenter.InvalidateVisual();
            });
        }, TaskScheduler.Default);
        return null;
    }

    private Task<PdfPageText> GetTextAsync(int index, CancellationToken ct)
    {
        if (_texts.TryGetValue(index, out var t)) return Task.FromResult(t);
        var doc = Document!;
        return Task.Run(() => doc.GetPage(index).ExtractText(ct), ct);
    }

    internal IEnumerable<(int Page, PdfTextRange Range)> SelectionRanges()
    {
        if (_selAnchor is not { } a || _selFocus is not { } f) yield break;
        var (s, e) = (a.Page < f.Page || (a.Page == f.Page && a.Char <= f.Char)) ? (a, f) : (f, a);
        for (int p = s.Page; p <= e.Page; p++)
        {
            if (!_texts.TryGetValue(p, out var text)) continue;
            int start = p == s.Page ? s.Char : 0;
            int end = p == e.Page ? e.Char + 1 : text.Chars.Count;
            if (end > start) yield return (p, new PdfTextRange(start, end));
        }
    }

    public void ClearSelection()
    {
        _selAnchor = _selFocus = null;
        SelectedText = "";
        _presenter.InvalidateVisual();
    }

    /// <summary>Selects all text of the loaded pages (text is extracted on demand).</summary>
    public async Task SelectAllAsync()
    {
        if (Document is null) return;
        for (int i = 0; i < PageCount; i++)
            if (!_texts.ContainsKey(i)) _texts[i] = await GetTextAsync(i, CancellationToken.None).ConfigureAwait(true);
        int last = PageCount - 1;
        _selAnchor = (0, 0);
        _selFocus = (last, Math.Max(0, _texts[last].Chars.Count - 1));
        UpdateSelectedText();
    }

    private void UpdateSelectedText()
    {
        var parts = SelectionRanges().Select(r => _texts[r.Page].GetText(r.Range)).Where(s => s.Length > 0);
        SelectedText = string.Join(Environment.NewLine, parts);
        _presenter.InvalidateVisual();
    }

    public async Task CopySelectionAsync()
    {
        if (SelectedText.Length == 0) return;
        var clipboard = TopLevel.GetTopLevel(this)?.Clipboard;
        if (clipboard is not null) await clipboard.SetTextAsync(SelectedText).ConfigureAwait(true);
    }

    /// <summary>Searches the document and highlights all hits. Returns the number of hits.</summary>
    public async Task<int> SearchAsync(string query, bool matchCase = false, bool wholeWord = false)
    {
        _searchCts?.Cancel();
        var cts = _searchCts = new CancellationTokenSource();
        _searchResults = [];
        SearchResultCount = 0;
        CurrentSearchResult = -1;
        _presenter.InvalidateVisual();
        if (Document is null || string.IsNullOrWhiteSpace(query)) return 0;
        int start = Math.Max(0, PageNumber - 1);
        bool jumped = false;
        try
        {
            for (int k = 0; k < PageCount; k++)
            {
                int i = (start + k) % PageCount;
                var text = await GetTextAsync(i, cts.Token).ConfigureAwait(true);
                if (cts.IsCancellationRequested) return 0;
                _texts.TryAdd(i, text);
                foreach (var range in text.Find(query, matchCase, wholeWord)) _searchResults.Add(new PdfSearchResult(i, range));
                SearchResultCount = _searchResults.Count;
                if (!jumped && _searchResults.Count > 0)
                {
                    jumped = true;
                    ShowSearchResult(0);
                }
                _presenter.InvalidateVisual();
            }
        }
        catch (OperationCanceledException)
        {
            return 0;
        }
        // Keep document order while preserving the current hit.
        var current = CurrentSearchResult >= 0 ? _searchResults[CurrentSearchResult] : default;
        _searchResults.Sort((a, b) => a.PageIndex != b.PageIndex ? a.PageIndex.CompareTo(b.PageIndex) : a.Range.Start.CompareTo(b.Range.Start));
        if (_searchResults.Count > 0) CurrentSearchResult = Math.Max(0, _searchResults.IndexOf(current));
        _presenter.InvalidateVisual();
        return _searchResults.Count;
    }

    public void FindNext() => ShowSearchResult(_searchResults.Count == 0 ? -1 : (CurrentSearchResult + 1) % _searchResults.Count);
    public void FindPrevious() => ShowSearchResult(_searchResults.Count == 0 ? -1 : (CurrentSearchResult - 1 + _searchResults.Count) % _searchResults.Count);

    public void ClearSearch()
    {
        _searchCts?.Cancel();
        _searchResults = [];
        SearchResultCount = 0;
        CurrentSearchResult = -1;
        _presenter.InvalidateVisual();
    }

    private void ShowSearchResult(int index)
    {
        if ((uint)index >= (uint)_searchResults.Count || _scrollViewer is null) return;
        CurrentSearchResult = index;
        var hit = _searchResults[index];
        if (!_texts.TryGetValue(hit.PageIndex, out var text)) return;
        var bounds = text.GetBounds(hit.Range);
        if (bounds.Count == 0) return;
        var rect = ToContent(hit.PageIndex, bounds[0]);
        var view = VisibleRect;
        if (!view.Contains(rect))
        {
            double x = rect.Width > view.Width || (rect.X >= view.X && rect.Right <= view.Right) ? view.X : rect.X - view.Width / 3;
            _scrollViewer.Offset = new Vector(Math.Max(0, x), Math.Max(0, rect.Y - view.Height / 3));
        }
        _presenter.InvalidateVisual();
    }

    // ------------------------------------------------------------------ input

    private void OnPreviewWheel(object? sender, PointerWheelEventArgs e)
    {
        if (!e.KeyModifiers.HasFlag(KeyModifiers.Control) || _scrollViewer is null) return;
        var anchor = e.GetPosition(_scrollViewer);
        double factor = Math.Pow(1.15, e.Delta.Y);
        ZoomTo(Math.Clamp(Zoom * factor, 0.05, 16), anchor);
        e.Handled = true;
    }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        base.OnKeyDown(e);
        bool ctrl = e.KeyModifiers.HasFlag(KeyModifiers.Control) || e.KeyModifiers.HasFlag(KeyModifiers.Meta);
        switch (e.Key)
        {
            case Key.C when ctrl:
                _ = CopySelectionAsync();
                break;
            case Key.A when ctrl:
                _ = SelectAllAsync();
                break;
            case Key.OemPlus or Key.Add when ctrl:
                ZoomIn();
                break;
            case Key.OemMinus or Key.Subtract when ctrl:
                ZoomOut();
                break;
            case Key.D0 or Key.NumPad0 when ctrl:
                ZoomTo(1, null);
                break;
            case Key.PageDown:
                _scrollViewer?.PageDown();
                break;
            case Key.PageUp:
                _scrollViewer?.PageUp();
                break;
            case Key.Home when ctrl:
                FirstPage();
                break;
            case Key.End when ctrl:
                LastPage();
                break;
            case Key.Escape:
                ClearSelection();
                break;
            default:
                return;
        }
        e.Handled = true;
    }

    internal PdfLink? HitLink(Point content, out int page)
    {
        page = HitPage(content, nearest: false);
        if (page < 0) return null;
        var (x, y) = ToPdf(page, content);
        foreach (var link in Document!.GetPage(page).Links)
            if (link.Rect.Contains(x, y)) return link;
        return null;
    }

    internal void OnPresenterPointerPressed(PointerPressedEventArgs e)
    {
        Focus();
        var point = e.GetCurrentPoint(_presenter);
        var pos = point.Position;
        _pressPoint = pos;
        _dragged = false;
        bool pan = InteractionMode == PdfInteractionMode.Pan || point.Properties.IsMiddleButtonPressed;
        if (pan && _scrollViewer is not null)
        {
            _panStart = e.GetPosition(_scrollViewer);
            _panOffset = _scrollViewer.Offset;
            e.Pointer.Capture(_presenter);
            e.Handled = true;
            return;
        }
        if (!point.Properties.IsLeftButtonPressed) return;
        int page = HitPage(pos, nearest: false);
        if (page < 0)
        {
            ClearSelection();
            return;
        }
        var text = GetText(page);
        if (text is null) return;
        var (x, y) = ToPdf(page, pos);
        int ch = text.HitTest(x, y, nearest: true);
        if (ch < 0)
        {
            ClearSelection();
            return;
        }
        if (e.ClickCount == 2)
        {
            var w = text.GetWordRange(ch);
            _selAnchor = (page, w.Start);
            _selFocus = (page, Math.Max(w.Start, w.End - 1));
            UpdateSelectedText();
            FinishSelection();
            return;
        }
        if (e.ClickCount >= 3)
        {
            var l = text.GetLineRange(ch);
            _selAnchor = (page, l.Start);
            _selFocus = (page, Math.Max(l.Start, l.End - 1));
            UpdateSelectedText();
            FinishSelection();
            return;
        }
        _selAnchor = _selFocus = null;
        SelectedText = "";
        _selecting = true;
        _selAnchor = (page, ch);
        e.Pointer.Capture(_presenter);
        _presenter.InvalidateVisual();
    }

    internal void OnPresenterPointerMoved(PointerEventArgs e)
    {
        var pos = e.GetPosition(_presenter);
        if (_panStart is { } start && _scrollViewer is not null)
        {
            var delta = e.GetPosition(_scrollViewer) - start;
            _scrollViewer.Offset = _panOffset - delta;
            _presenter.Cursor = new Cursor(StandardCursorType.SizeAll);
            return;
        }
        if (_selecting && _selAnchor is not null)
        {
            if (Math.Abs(pos.X - _pressPoint.X) + Math.Abs(pos.Y - _pressPoint.Y) > 3) _dragged = true;
            int page = HitPage(pos, nearest: true);
            if (page >= 0 && GetText(page) is { } text)
            {
                var (x, y) = ToPdf(page, pos);
                int ch = text.HitTest(x, y, nearest: true);
                if (ch >= 0 && _dragged)
                {
                    _selFocus = (page, ch);
                    UpdateSelectedText();
                }
            }
            AutoScroll(e);
            return;
        }
        // Cursor feedback.
        Cursor? cursor = null;
        if (HitLink(pos, out _) is not null) cursor = new Cursor(StandardCursorType.Hand);
        else if (InteractionMode == PdfInteractionMode.Pan) cursor = new Cursor(StandardCursorType.Hand);
        else
        {
            int page = HitPage(pos, nearest: false);
            if (page >= 0 && GetText(page) is { } text)
            {
                var (x, y) = ToPdf(page, pos);
                if (text.IsOverText(x, y)) cursor = new Cursor(StandardCursorType.Ibeam);
            }
        }
        _presenter.Cursor = cursor;
    }

    private void AutoScroll(PointerEventArgs e)
    {
        if (_scrollViewer is null) return;
        var p = e.GetPosition(_scrollViewer);
        var vp = _scrollViewer.Viewport;
        double dy = p.Y < 0 ? p.Y : p.Y > vp.Height ? p.Y - vp.Height : 0;
        double dx = p.X < 0 ? p.X : p.X > vp.Width ? p.X - vp.Width : 0;
        if (dx != 0 || dy != 0) _scrollViewer.Offset += new Vector(dx / 2, dy / 2);
    }

    internal void OnPresenterPointerReleased(PointerReleasedEventArgs e)
    {
        var pos = e.GetPosition(_presenter);
        e.Pointer.Capture(null);
        if (_panStart is not null)
        {
            _panStart = null;
            _presenter.Cursor = null;
            return;
        }
        bool wasSelecting = _selecting;
        _selecting = false;
        if (wasSelecting && !_dragged)
        {
            _selAnchor = _selFocus = null;
            SelectedText = "";
            _presenter.InvalidateVisual();
            if (e.InitialPressMouseButton == MouseButton.Left && HitLink(pos, out _) is { } link) ActivateLink(link);
            return;
        }
        if (wasSelecting) FinishSelection();
        else if (e.InitialPressMouseButton == MouseButton.Left && !_dragged && HitLink(pos, out _) is { } link) ActivateLink(link);
    }

    private void FinishSelection()
    {
        if (AutoCopySelection && SelectedText.Length > 0) _ = CopySelectionAsync();
    }

    private void ActivateLink(PdfLink link)
    {
        var args = new PdfLinkClickedEventArgs(link);
        LinkClicked?.Invoke(this, args);
        if (args.Handled) return;
        if (link.Destination is { } dest) NavigateTo(dest);
        else if (link.NamedAction is { } named)
        {
            switch (named)
            {
                case "NextPage": NextPage(); break;
                case "PrevPage": PreviousPage(); break;
                case "FirstPage": FirstPage(); break;
                case "LastPage": LastPage(); break;
            }
        }
        else if (link.Uri is { } uri && Uri.TryCreate(uri, UriKind.Absolute, out var u) && (u.Scheme == Uri.UriSchemeHttp || u.Scheme == Uri.UriSchemeHttps || u.Scheme == Uri.UriSchemeMailto))
        {
            _ = TopLevel.GetTopLevel(this)?.Launcher.LaunchUriAsync(u);
        }
    }
}

/// <summary>Draws the pages of a <see cref="PdfView"/> (content of its scroll viewer).</summary>
internal sealed class PdfPagesPresenter : Control
{
    private readonly PdfView _owner;

    public PdfPagesPresenter(PdfView owner)
    {
        _owner = owner;
        ClipToBounds = true;
        RenderOptions.SetBitmapInterpolationMode(this, BitmapInterpolationMode.HighQuality);
        Background = Brushes.Transparent;
    }

    public IBrush? Background { get; set; }

    protected override Size MeasureOverride(Size availableSize) => _owner.Extent;

    protected override void OnPointerPressed(PointerPressedEventArgs e)
    {
        base.OnPointerPressed(e);
        _owner.OnPresenterPointerPressed(e);
    }

    protected override void OnPointerMoved(PointerEventArgs e)
    {
        base.OnPointerMoved(e);
        _owner.OnPresenterPointerMoved(e);
    }

    protected override void OnPointerReleased(PointerReleasedEventArgs e)
    {
        base.OnPointerReleased(e);
        _owner.OnPresenterPointerReleased(e);
    }

    public override void Render(DrawingContext context)
    {
        context.FillRectangle(Brushes.Transparent, new Rect(Bounds.Size));
        var doc = _owner.Document;
        if (doc is null) return;
        var view = _owner.VisibleRect.Inflate(32);
        var rects = _owner.PageRects;
        var shadow = _owner.PageShadowBrush;
        double scaling = _owner.RenderScaling;
        for (int i = 0; i < rects.Count; i++)
        {
            var rect = rects[i];
            if (!rect.Intersects(view)) continue;
            if (shadow is not null) context.FillRectangle(shadow, rect.Translate(new Vector(1.5, 2)).Inflate(1));
            context.FillRectangle(Brushes.White, rect);
            if (_owner.GetBitmap(i) is { } page)
                context.DrawImage(page.Bitmap, new Rect(page.Bitmap.Size), rect);
            if (_owner.GetDetail(i) is { } detail)
            {
                var r = detail.PixelRegion;
                var dest = new Rect(rect.X + r.X / scaling, rect.Y + r.Y / scaling, r.Width / scaling, r.Height / scaling);
                using (context.PushClip(rect)) context.DrawImage(detail.Bitmap, new Rect(detail.Bitmap.Size), dest);
            }
        }

        // Search highlights.
        var results = _owner.SearchResults;
        var hl = _owner.SearchHighlightBrush;
        var current = _owner.CurrentSearchHighlightBrush;
        for (int k = 0; k < results.Count; k++)
        {
            var hit = results[k];
            if (hit.PageIndex >= rects.Count || !rects[hit.PageIndex].Intersects(view)) continue;
            var text = _owner.GetText(hit.PageIndex);
            if (text is null) continue;
            var brush = k == _owner.CurrentSearchResult ? current : hl;
            if (brush is null) continue;
            foreach (var b in text.GetBounds(hit.Range)) context.FillRectangle(brush, _owner.ToContent(hit.PageIndex, b));
        }

        // Selection.
        if (_owner.SelectionBrush is { } sel)
        {
            foreach (var (pageIndex, range) in _owner.SelectionRanges())
            {
                if (!rects[pageIndex].Intersects(view)) continue;
                var text = _owner.GetText(pageIndex);
                if (text is null) continue;
                foreach (var b in text.GetBounds(range)) context.FillRectangle(sel, _owner.ToContent(pageIndex, b));
            }
        }
    }
}
