# PdfViewer for Avalonia

A PDF viewer component for [Avalonia UI](https://avaloniaui.net/) (.NET 10) with a **fully managed PDF engine**.
There are no third-party dependencies besides Avalonia (pages are rasterized with SkiaSharp, the rendering
engine that ships with `Avalonia.Skia`).

## Usage

```xml
<!-- App.axaml -->
<Application.Styles>
  <FluentTheme />
  <pdf:PdfViewerTheme />   <!-- xmlns:pdf="using:PdfViewer.Avalonia.Themes" -->
</Application.Styles>

<!-- Full viewer -->
<pdf:PdfViewer Source="C:\docs\manual.pdf" />   <!-- xmlns:pdf="using:PdfViewer.Avalonia.Controls" -->

<!-- Just the pages -->
<pdf:PdfView Name="Pages" ZoomMode="FitWidth" LayoutMode="Vertical" />
```

```csharp
await Pages.OpenAsync(path);                 // or Pages.Document = PdfDocument.Open(bytes, password);
Pages.GoToPage(10);
Pages.ZoomTo(1.5, anchor: null);
int hits = await Pages.SearchAsync("torque");
Pages.FindNext();
Pages.LinkClicked += (_, e) => { /* e.Link.Uri / e.Link.Destination, set e.Handled to override */ };
```

`PdfView` features: continuous vertical / horizontal layout, two-page spreads (optionally right-to-left, fit width / fit page / custom zoom (Ctrl+wheel zooms around the pointer),
view rotation, text selection (double/triple click for word/line, Ctrl+C, optional auto-copy), search highlighting,
internal and external links, hand tool, keyboard navigation, password prompt support and background rendering with
progressive high-zoom detail tiles.

Engine only:

```csharp
using var doc = PdfDocument.Open("file.pdf");
var text = doc.GetPage(0).ExtractText().Text;
byte[] png = PdfSkiaRenderer.RenderPng(doc.GetPage(0), scale: 2);   // PdfViewer.Avalonia
```

## Build & test

```powershell
dotnet build PdfViewer.Avalonia.slnx
dotnet test PdfViewer.Avalonia.slnx
dotnet run --project samples/PdfViewer.Demo -- path\to\file.pdf
dotnet run --project tools/PdfRender -- path\to\file.pdf --pages 1-3 --scale 2 --text
```

## Projects

| Project | Description |
|---------|-------------|
| `src/PdfViewer.Core` | PDF engine without any package dependency: lexer/parser, xref (streams, object streams, repair of broken files), filters (Flate, LZW, ASCII85/Hex, RunLength, CCITT, DCT/JPEG, JPX/JPEG 2000, JBIG2), RC4/AES-128/AES-256 decryption, fonts (TrueType, CFF, Type 1, Type 3, CID/CMaps, bundled standard 14 fonts), color spaces, functions, shadings, patterns, images, annotations, outline, links, text extraction and search. |
| `src/PdfViewer.Avalonia` | Avalonia controls `PdfView` (pages only) and `PdfViewer` (toolbar, thumbnails, outline, search) plus the Skia render device. |
| `samples/PdfViewer.Demo` | Desktop demo application (open via toolbar, drag & drop or command line argument). |
| `tools/PdfRender` | CLI that renders pages to PNG and extracts text (useful for regression checks). |
| `tests/*` | xUnit v3 tests for the engine and headless Avalonia UI tests. |

## Known limitations

- JPEG 2000 images with high-throughput block coding (HTJ2K, ISO 15444-15) and JBIG2 regions with extended
  reference templates are not decoded; a light gray placeholder is drawn if nothing of the image can be decoded.
- ICC profiles are approximated by their device equivalent (pdf.js uses a wasm color management module).
- Non-embedded fonts are substituted with the bundled standard fonts or installed system fonts (CJK via
  Avalonia's font manager), so glyph shapes can differ from the original.
- Interactive forms are rendered from their appearance streams but are not editable.
