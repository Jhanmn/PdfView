using System.Diagnostics;
using System.Globalization;
using PdfViewer.Avalonia.Rendering;
using PdfViewer.Core;
using PdfViewer.Core.Text;

// PdfRender: rasterizes PDF pages to PNG files (rendering regression checks).
// Usage: PdfRender <file.pdf> [--pages 1,3-5] [--scale 1.5] [--out dir] [--text] [--password pw]
if (args.Length == 0)
{
    Console.WriteLine("Usage: PdfRender <file.pdf> [--pages 1,3-5] [--scale 1.5] [--out dir] [--text] [--password pw]");
    return 1;
}

string input = args[0];
string pages = "all";
double scale = 1.5;
string outDir = "render-out";
bool text = false;
string? password = null;
for (int i = 1; i < args.Length; i++)
{
    switch (args[i])
    {
        case "--pages": pages = args[++i]; break;
        case "--scale": scale = double.Parse(args[++i], CultureInfo.InvariantCulture); break;
        case "--out": outDir = args[++i]; break;
        case "--text": text = true; break;
        case "--password": password = args[++i]; break;
    }
}

var sw = Stopwatch.StartNew();
using var doc = PdfDocument.Open(input, password);
Console.WriteLine($"Opened {Path.GetFileName(input)}: {doc.PageCount} pages, PDF {doc.Version}, encrypted={doc.IsEncrypted}, repaired={doc.WasRepaired} ({sw.ElapsedMilliseconds} ms)");
if (doc.Info.Title is { } title) Console.WriteLine($"  Title: {title}");
Console.WriteLine($"  Outline items: {doc.Outline.Count}");

var indices = new List<int>();
if (pages == "all") indices.AddRange(Enumerable.Range(0, doc.PageCount));
else
{
    foreach (var part in pages.Split(','))
    {
        var range = part.Split('-');
        int a = int.Parse(range[0], CultureInfo.InvariantCulture), b = range.Length > 1 ? int.Parse(range[1], CultureInfo.InvariantCulture) : a;
        for (int p = a; p <= b && p <= doc.PageCount; p++) indices.Add(p - 1);
    }
}

Directory.CreateDirectory(outDir);
var name = Path.GetFileNameWithoutExtension(input);
foreach (var index in indices)
{
    var page = doc.GetPage(index);
    sw.Restart();
    var png = PdfSkiaRenderer.RenderPng(page, scale);
    var file = Path.Combine(outDir, $"{name}-p{index + 1}.png");
    File.WriteAllBytes(file, png);
    Console.Write($"  page {index + 1}: {page.Width:0}x{page.Height:0}pt rot={page.Rotation} links={page.Links.Count} -> {file} ({sw.ElapsedMilliseconds} ms)");
    if (text)
    {
        sw.Restart();
        var pageText = page.ExtractText();
        File.WriteAllText(Path.Combine(outDir, $"{name}-p{index + 1}.txt"), pageText.Text);
        Console.Write($", text {pageText.Text.Length} chars ({sw.ElapsedMilliseconds} ms)");
    }
    Console.WriteLine();
}
return 0;
