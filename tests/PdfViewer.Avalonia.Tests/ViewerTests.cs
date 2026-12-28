using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Threading;
using PdfViewer.Avalonia.Controls;
using PdfViewer.Avalonia.Rendering;
using PdfViewer.Core;
using PdfViewer.Core.Tests;
using SkiaSharp;
using Xunit;

namespace PdfViewer.Avalonia.Tests;

public class ViewerTests
{
    private static PdfDocument CreateDocument(int pages) => PdfDocument.Open(TestPdf.Create(
        Enumerable.Range(1, pages).Select(i => $"0 0 1 rg 72 72 200 100 re f BT /F1 36 Tf 72 600 Td (Page {i} hello) Tj ET").ToArray(),
        compress: true));

    private static void Pump(Func<bool> done, int timeoutMs = 10000)
    {
        var sw = System.Diagnostics.Stopwatch.StartNew();
        while (!done() && sw.ElapsedMilliseconds < timeoutMs)
        {
            Dispatcher.UIThread.RunJobs();
            Thread.Sleep(10);
        }
        Dispatcher.UIThread.RunJobs();
    }

    [Fact]
    public void Skia_renderer_draws_shapes_and_text()
    {
        using var doc = CreateDocument(1);
        using var bitmap = PdfSkiaRenderer.Render(doc.GetPage(0), 1.0);
        Assert.Equal(612, bitmap.Width);
        // Blue rectangle at (72,72)-(272,172) in PDF space => y from 792-172 to 792-72 in pixels.
        var blue = bitmap.GetPixel(150, 792 - 120);
        Assert.True(blue.Blue > 200 && blue.Red < 50, $"expected blue, got {blue}");
        Assert.Equal(SKColors.White, bitmap.GetPixel(500, 400));
        // Some dark text pixels in the text area.
        bool dark = false;
        for (int x = 72; x < 400 && !dark; x++)
            for (int y = 160; y < 200 && !dark; y++)
                dark = bitmap.GetPixel(x, y).Red < 100;
        Assert.True(dark, "text was not rendered");
    }

    [Fact]
    public void Skia_renderer_draws_jbig2_images()
    {
        var reference = TestData.ReadMonochromeBmp("jbig2/bitmap.bmp");
        using var doc = PdfDocument.Open(TestData.Read("pdf/bitmap-symbol.pdf"));
        using var bitmap = PdfSkiaRenderer.Render(doc.GetPage(0), 1.0);
        Assert.Equal((reference.Width, reference.Height), (bitmap.Width, bitmap.Height));
        for (int y = 0; y < bitmap.Height; y++)
            for (int x = 0; x < bitmap.Width; x++)
                Assert.Equal(reference.Samples[y * reference.Width + x] != 0 ? SKColors.Black : SKColors.White, bitmap.GetPixel(x, y));
    }

    [Fact]
    public void Skia_renderer_draws_jpeg_2000_images()
    {
        // The first image has 32x32 samples, a horizontal ramp of red and a vertical ramp of green, on a square of 100 units.
        using var doc = PdfDocument.Open(TestData.Read("pdf/jpx_numcomps.pdf"));
        using var bitmap = PdfSkiaRenderer.Render(doc.GetPage(0), 1.0);
        const int left = 10, top = 10, size = 100, samples = 32;
        Assert.Equal(SKColors.White, bitmap.GetPixel(left - 5, top - 5));
        for (int y = 1; y < size; y += 7)
        {
            for (int x = 1; x < size; x += 7)
            {
                var color = bitmap.GetPixel(left + x, top + y);
                Assert.InRange(color.Red, 255 * (x * samples / size) / (samples - 1) - 10, 255 * (x * samples / size) / (samples - 1) + 10);
                Assert.InRange(color.Green, 255 * (y * samples / size) / (samples - 1) - 10, 255 * (y * samples / size) / (samples - 1) + 10);
                Assert.Equal(0, color.Blue);
            }
        }
    }

    [AvaloniaFact]
    public void Viewer_loads_navigates_zooms_and_searches()
    {
        using var doc = CreateDocument(5);
        var viewer = new Controls.PdfViewer { Document = doc };
        var window = new Window { Width = 1000, Height = 800, Content = viewer };
        window.Show();
        Pump(() => viewer.View is { PageCount: 5 });
        var view = viewer.View!;
        Assert.Equal(5, view.PageCount);
        Assert.Equal(1, view.PageNumber);

        view.GoToPage(3);
        Pump(() => view.PageNumber == 3, 1000);
        Assert.Equal(3, view.PageNumber);

        view.ZoomTo(2, null);
        Assert.Equal(PdfZoomMode.Custom, view.ZoomMode);
        Assert.Equal(2, view.Zoom, 3);

        var search = view.SearchAsync("hello");
        Pump(() => search.IsCompleted);
        Assert.Equal(5, search.Result);
        view.FindNext();
        Assert.InRange(view.CurrentSearchResult, 0, 4);

        view.ZoomMode = PdfZoomMode.FitWidth;
        Pump(() => false, 600);
        var frame = window.CaptureRenderedFrame();
        Assert.NotNull(frame);
        var dir = Path.Combine(AppContext.BaseDirectory, "render-out");
        Directory.CreateDirectory(dir);
        frame!.Save(Path.Combine(dir, "viewer.png"));
        window.Close();
    }
}
