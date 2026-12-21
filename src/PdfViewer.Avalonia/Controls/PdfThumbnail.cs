using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using Avalonia.Threading;
using PdfViewer.Avalonia.Rendering;
using PdfViewer.Core;

namespace PdfViewer.Avalonia.Controls;

/// <summary>Lazily rendered page thumbnail (used in the <see cref="PdfViewer"/> sidebar).</summary>
public class PdfThumbnail : Control
{
    private static readonly SemaphoreSlim s_throttle = new(2);

    public static readonly StyledProperty<PdfDocument?> DocumentProperty = AvaloniaProperty.Register<PdfThumbnail, PdfDocument?>(nameof(Document));
    public static readonly StyledProperty<int> PageIndexProperty = AvaloniaProperty.Register<PdfThumbnail, int>(nameof(PageIndex), -1);
    public static readonly StyledProperty<double> ThumbnailWidthProperty = AvaloniaProperty.Register<PdfThumbnail, double>(nameof(ThumbnailWidth), 120);

    private Bitmap? _bitmap;
    private (PdfDocument? Doc, int Page, double Width) _rendered;
    private CancellationTokenSource? _cts;

    static PdfThumbnail()
    {
        AffectsMeasure<PdfThumbnail>(DocumentProperty, PageIndexProperty, ThumbnailWidthProperty);
    }

    public PdfDocument? Document { get => GetValue(DocumentProperty); set => SetValue(DocumentProperty, value); }
    public int PageIndex { get => GetValue(PageIndexProperty); set => SetValue(PageIndexProperty, value); }
    public double ThumbnailWidth { get => GetValue(ThumbnailWidthProperty); set => SetValue(ThumbnailWidthProperty, value); }

    private PdfPage? Page => Document is { } d && (uint)PageIndex < (uint)d.PageCount ? d.GetPage(PageIndex) : null;

    protected override Size MeasureOverride(Size availableSize)
    {
        var page = Page;
        if (page is null) return new Size(ThumbnailWidth, ThumbnailWidth * 1.3);
        return new Size(ThumbnailWidth, ThumbnailWidth * page.Height / Math.Max(1, page.Width));
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == DocumentProperty || change.Property == PageIndexProperty || change.Property == ThumbnailWidthProperty) RequestRender();
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        RequestRender();
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnDetachedFromVisualTree(e);
        _cts?.Cancel();
    }

    private void RequestRender()
    {
        var page = Page;
        var key = (Document, PageIndex, ThumbnailWidth);
        if (page is null || VisualRoot is null || _rendered == key) return;
        _cts?.Cancel();
        var cts = _cts = new CancellationTokenSource();
        double scaling = TopLevel.GetTopLevel(this)?.RenderScaling ?? 1;
        double scale = ThumbnailWidth * scaling / Math.Max(1, page.Width);
        _ = Task.Run(async () =>
        {
            await s_throttle.WaitAsync(cts.Token).ConfigureAwait(false);
            try
            {
                cts.Token.ThrowIfCancellationRequested();
                using var sk = PdfSkiaRenderer.Render(page, scale, 0, null, new Core.Rendering.PdfRenderOptions(), cancellationToken: cts.Token);
                var bitmap = new Bitmap(PixelFormat.Bgra8888, AlphaFormat.Premul, sk.GetPixels(), new PixelSize(sk.Width, sk.Height), new Vector(96, 96), sk.RowBytes);
                Dispatcher.UIThread.Post(() =>
                {
                    if (cts.IsCancellationRequested)
                    {
                        bitmap.Dispose();
                        return;
                    }
                    _bitmap?.Dispose();
                    _bitmap = bitmap;
                    _rendered = key;
                    InvalidateVisual();
                });
            }
            finally
            {
                s_throttle.Release();
            }
        }, cts.Token).ContinueWith(_ => { }, TaskScheduler.Default);
    }

    public override void Render(DrawingContext context)
    {
        var rect = new Rect(Bounds.Size);
        context.FillRectangle(new SolidColorBrush(Color.FromArgb(0x30, 0, 0, 0)), rect.Translate(new Vector(1, 1.5)));
        context.FillRectangle(Brushes.White, rect);
        if (_bitmap is not null) context.DrawImage(_bitmap, new Rect(_bitmap.Size), rect);
    }
}
