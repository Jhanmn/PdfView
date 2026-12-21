using System.IO.Compression;
using System.Text;
using PdfViewer.Core.Filters;
using PdfViewer.Core.Graphics;
using PdfViewer.Core.Objects;
using PdfViewer.Core.Parsing;
using PdfViewer.Core.Text;
using Xunit;

namespace PdfViewer.Core.Tests;

public class ParsingTests
{
    private static PdfObject Parse(string s) => new Parser(new Lexer(Encoding.Latin1.GetBytes(s))).GetObject();

    [Fact]
    public void Lexer_parses_numbers_strings_names_and_containers()
    {
        var dict = Assert.IsType<PdfDictionary>(Parse("<< /A 1 /B -2.5 /C (He\\(l\\)lo\\101) /D <48656C6C6F> /E /N#41me /F [true false null] /G 3 0 R >>"));
        Assert.Equal(1, dict.GetInt(PdfName.Get("A")));
        Assert.Equal(-2.5, dict.GetNumber(PdfName.Get("B")));
        Assert.Equal("He(l)loA", ((PdfString)dict.GetRaw(PdfName.Get("C"))!).ToLatin1());
        Assert.Equal("Hello", ((PdfString)dict.GetRaw(PdfName.Get("D"))!).ToLatin1());
        Assert.Equal("NAme", ((PdfName)dict.GetRaw(PdfName.Get("E"))!).Value);
        Assert.Equal(3, ((PdfArray)dict.GetRaw(PdfName.Get("F"))!).Count);
        var r = Assert.IsType<PdfReference>(dict.GetRaw(PdfName.Get("G")));
        Assert.Equal(3, r.ObjectNumber);
    }

    [Fact]
    public void Lexer_tolerates_malformed_numbers_like_pdfjs()
    {
        Assert.Equal(-5, ((PdfNumber)Parse("--5")).Value);
        Assert.Equal(1.5, ((PdfNumber)Parse("1.5.3")).Value);
    }

    [Fact]
    public void Text_strings_decode_utf16_and_pdfdocencoding()
    {
        Assert.Equal("Hé", new PdfString([0xFE, 0xFF, 0x00, 0x48, 0x00, 0xE9]).ToText());
        Assert.Equal("\u2022x", new PdfString([0x80, (byte)'x']).ToText());
    }

    [Fact]
    public void Opens_document_reads_pages_info_and_text()
    {
        var pdf = TestPdf.Create(["BT /F1 24 Tf 72 700 Td (Hello PDF world) Tj ET"], compress: true,
            info: "<< /Title (Test Title) /Author (Me) /CreationDate (D:20260102030405+01'00') >>");
        using var doc = PdfDocument.Open(pdf);
        Assert.Equal(1, doc.PageCount);
        Assert.False(doc.WasRepaired);
        Assert.Equal("Test Title", doc.Info.Title);
        Assert.Equal(new DateTimeOffset(2026, 1, 2, 3, 4, 5, TimeSpan.FromHours(1)), doc.Info.CreationDate);
        var page = doc.GetPage(0);
        Assert.Equal(612, page.Width);
        Assert.Equal(792, page.Height);
        var text = page.ExtractText();
        Assert.Equal("Hello PDF world", text.Text);
        var hits = text.Find("pdf");
        var hit = Assert.Single(hits);
        var bounds = Assert.Single(text.GetBounds(hit));
        Assert.True(bounds.Left > 72 && bounds.Bottom < 700 && bounds.Top > 700);
    }

    [Fact]
    public void Recovers_documents_with_broken_xref()
    {
        var pdf = TestPdf.Create("BT /F1 12 Tf 10 10 Td (Recovered) Tj ET");
        var s = Encoding.Latin1.GetString(pdf);
        int idx = s.LastIndexOf("startxref\n", StringComparison.Ordinal) + "startxref\n".Length;
        var broken = Encoding.Latin1.GetBytes(s[..idx] + "999999\n%%EOF\n");
        using var doc = PdfDocument.Open(broken);
        Assert.True(doc.WasRepaired);
        Assert.Equal("Recovered", doc.GetPage(0).ExtractText().Text);
    }

    [Fact]
    public void Text_layout_inserts_spaces_and_line_breaks()
    {
        var pdf = TestPdf.Create("BT /F1 12 Tf 72 700 Td (First) Tj 60 0 Td (word) Tj 0 -20 Td (Second line) Tj ET");
        using var doc = PdfDocument.Open(pdf);
        Assert.Equal("First word\nSecond line", doc.GetPage(0).ExtractText().Text);
    }

    [Fact]
    public void Page_display_matrix_handles_rotation()
    {
        using var doc = PdfDocument.Open(TestPdf.Create("0 0 m 10 10 l S"));
        var page = doc.GetPage(0);
        var (x, y) = page.GetDisplayMatrix(1).Transform(0, 792);
        Assert.Equal((0.0, 0.0), (x, y));
        var (rx, ry) = page.GetDisplayMatrix(1, 90).Transform(0, 792);
        Assert.Equal(792, rx, 6);
        Assert.Equal(0, ry, 6);
    }
}

public class FilterTests
{
    private static byte[] Sample => Encoding.ASCII.GetBytes(string.Concat(Enumerable.Repeat("The quick brown fox jumps over the lazy dog. ", 40)));

    [Fact]
    public void Flate_decodes_and_keeps_partial_data_of_corrupt_streams()
    {
        using var ms = new MemoryStream();
        using (var z = new ZLibStream(ms, CompressionLevel.Optimal, true)) z.Write(Sample);
        var encoded = ms.ToArray();
        Assert.Equal(Sample, FlateFilter.Decode(encoded));
        var truncated = encoded[..(encoded.Length / 2)];
        var partial = FlateFilter.Decode(truncated);
        Assert.True(partial.Length > 0 && Sample.AsSpan().StartsWith(partial));
    }

    [Fact]
    public void Ascii_filters_and_run_length_decode()
    {
        Assert.Equal("Hello", Encoding.ASCII.GetString(AsciiHexFilter.Decode(Encoding.ASCII.GetBytes("48 65 6C 6C 6F>"))));
        Assert.Equal("Hello", Encoding.ASCII.GetString(Ascii85Filter.Decode(Encoding.ASCII.GetBytes("87cURDZ~>"))));
        Assert.Equal(new byte[] { 1, 2, 3, 9, 9, 9, 9 }, RunLengthFilter.Decode([2, 1, 2, 3, 253, 9, 128]));
    }

    [Fact]
    public void Lzw_decodes_spec_example()
    {
        // ISO 32000-1, 7.4.4.2 example: "-----A---B" encoded with early change.
        byte[] encoded = [0x80, 0x0B, 0x60, 0x50, 0x22, 0x0C, 0x0C, 0x85, 0x01];
        Assert.Equal("-----A---B", Encoding.ASCII.GetString(LzwFilter.Decode(encoded, 1)));
    }

    [Fact]
    public void Png_predictor_up_filter()
    {
        var dict = new PdfDictionary();
        dict.Set(PdfName.Predictor, PdfNumber.Get(12));
        dict.Set(PdfName.Columns, PdfNumber.Get(3));
        byte[] data = [2, 1, 2, 3, 2, 1, 1, 1];
        Assert.Equal(new byte[] { 1, 2, 3, 2, 3, 4 }, PredictorFilter.Apply(data, dict));
    }
}

public class GraphicsTests
{
    [Fact]
    public void Matrix_concatenation_and_inverse()
    {
        var m = Matrix.Translation(10, 20) * Matrix.Scaling(2, 3);
        Assert.Equal((22.0, 63.0), m.Transform(1, 1));
        var (x, y) = m.Invert().Transform(22, 63);
        Assert.Equal(1, x, 9);
        Assert.Equal(1, y, 9);
    }

    [Fact]
    public void Cmyk_conversion_matches_pdfjs_polynomial()
    {
        var white = ColorSpace.DeviceCmyk.ToRgb([0, 0, 0, 0]);
        Assert.Equal(255, white.R8);
        var black = ColorSpace.DeviceCmyk.ToRgb([0, 0, 0, 1]);
        Assert.True(black.R8 < 60 && black.G8 < 60 && black.B8 < 60);
    }

    [Fact]
    public void PostScript_function_evaluates()
    {
        var dict = new PdfDictionary();
        dict.Set(PdfName.FunctionType, PdfNumber.Get(4));
        dict.Set(PdfName.Domain, new PdfArray([PdfNumber.Get(0), PdfNumber.Get(1)]));
        dict.Set(PdfName.Range, new PdfArray([PdfNumber.Get(0), PdfNumber.Get(1), PdfNumber.Get(0), PdfNumber.Get(1)]));
        var fn = PdfFunction.Parse(new PdfStream(dict, Encoding.ASCII.GetBytes("{ dup 0.5 gt { 1 exch sub } if dup mul 1 }")));
        Span<double> output = stackalloc double[2];
        fn.Evaluate([0.75], output);
        Assert.Equal(0.0625, output[0], 9);
        Assert.Equal(1, output[1]);
    }

    [Fact]
    public void Standard_fonts_are_bundled_and_render_glyphs()
    {
        foreach (var name in new[] { "Helvetica", "Times-Roman", "Courier-Bold", "Symbol", "ZapfDingbats" })
            Assert.NotNull(Fonts.StandardFonts.GetProgram(name));
        var helvetica = Fonts.StandardFonts.GetProgram("Helvetica")!;
        Assert.False(helvetica.GetGlyphPath(helvetica.GetGlyphIdByName("A"))?.IsEmpty ?? true);
    }

    [Fact]
    public void Predefined_cmaps_are_available()
    {
        var cmap = Fonts.CMap.GetPredefined("Adobe-Japan1-UCS2");
        Assert.NotNull(cmap);
        Assert.Equal("A", cmap!.ToUnicode(34));
    }
}
