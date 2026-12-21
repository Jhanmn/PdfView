using System.IO.Compression;
using System.Text;

namespace PdfViewer.Core.Tests;

/// <summary>Builds small, valid PDF files for tests (correct cross-reference offsets).</summary>
internal static class TestPdf
{
    public static byte[] Create(params string[] pageContents) => Create(pageContents, compress: false);

    public static byte[] Create(string[] pageContents, bool compress, string? extraCatalog = null, string? info = null)
    {
        var objects = new List<string>();
        int pageCount = pageContents.Length;
        // 1: catalog, 2: pages, 3: font, then per page: page + content
        string kids = string.Join(" ", Enumerable.Range(0, pageCount).Select(i => $"{4 + i * 2} 0 R"));
        objects.Add($"<< /Type /Catalog /Pages 2 0 R {extraCatalog} >>");
        objects.Add($"<< /Type /Pages /Kids [{kids}] /Count {pageCount} >>");
        objects.Add("<< /Type /Font /Subtype /Type1 /BaseFont /Helvetica /Encoding /WinAnsiEncoding >>");
        var streams = new Dictionary<int, byte[]>();
        for (int i = 0; i < pageCount; i++)
        {
            objects.Add($"<< /Type /Page /Parent 2 0 R /MediaBox [0 0 612 792] /Resources << /Font << /F1 3 0 R >> >> /Contents {5 + i * 2} 0 R >>");
            var data = Encoding.Latin1.GetBytes(pageContents[i]);
            if (compress)
            {
                using var ms = new MemoryStream();
                using (var z = new ZLibStream(ms, CompressionLevel.Optimal, leaveOpen: true)) z.Write(data);
                data = ms.ToArray();
            }
            streams[objects.Count] = data;
            objects.Add($"<< /Length {data.Length}{(compress ? " /Filter /FlateDecode" : "")} >>");
        }
        if (info is not null) objects.Add(info);

        using var output = new MemoryStream();
        void Write(string s) => output.Write(Encoding.Latin1.GetBytes(s));
        Write("%PDF-1.7\n%\u00e2\u00e3\u00cf\u00d3\n");
        var offsets = new List<long>();
        for (int i = 0; i < objects.Count; i++)
        {
            offsets.Add(output.Position);
            Write($"{i + 1} 0 obj\n{objects[i]}\n");
            if (streams.TryGetValue(i, out var data))
            {
                Write("stream\n");
                output.Write(data);
                Write("\nendstream\n");
            }
            Write("endobj\n");
        }
        long xref = output.Position;
        Write($"xref\n0 {objects.Count + 1}\n0000000000 65535 f \n");
        foreach (var o in offsets) Write($"{o:D10} 00000 n \n");
        string infoRef = info is not null ? $" /Info {objects.Count} 0 R" : "";
        Write($"trailer\n<< /Size {objects.Count + 1} /Root 1 0 R{infoRef} >>\nstartxref\n{xref}\n%%EOF\n");
        return output.ToArray();
    }
}
