using PdfViewer.Core.Filters;
using Xunit;

namespace PdfViewer.Core.Tests;

/// <summary>
/// The jbig2 test files all encode the same picture, each one with other features of the format (coding procedures,
/// templates, Huffman tables, stripes, combination operators, ...).
/// </summary>
public class Jbig2Tests
{
    private static readonly ReferenceImage s_reference = TestData.ReadMonochromeBmp("jbig2/bitmap.bmp");

    public static TheoryData<string> BitmapFiles => TestData.Files("jbig2", "bitmap*.jbig2");

    private static void AssertIsReference(Jbig2Bitmap bitmap)
    {
        Assert.Equal((s_reference.Width, s_reference.Height), (bitmap.Width, bitmap.Height));
        Assert.Equal(0, CountDifferences(bitmap.Data, s_reference.Samples));
    }

    private static int CountDifferences(ReadOnlySpan<byte> actual, ReadOnlySpan<byte> expected)
    {
        Assert.Equal(expected.Length, actual.Length);
        int count = 0;
        for (int i = 0; i < expected.Length; i++) count += actual[i] != expected[i] ? 1 : 0;
        return count;
    }

    /// <summary>A segment of a sequential file in which all segment numbers and pages fit into a byte.</summary>
    internal readonly record struct SegmentPosition(int Type, int Start, int DataStart, int End);

    internal static List<SegmentPosition> FindSegments(byte[] file)
    {
        const int fileHeaderSize = 13;
        var segments = new List<SegmentPosition>();
        for (int start = fileHeaderSize; start < file.Length;)
        {
            int referenceCount = file[start + 5] >> 5;
            int lengthPos = start + 6 + referenceCount + 1;
            int length = (file[lengthPos] << 24) | (file[lengthPos + 1] << 16) | (file[lengthPos + 2] << 8) | file[lengthPos + 3];
            segments.Add(new SegmentPosition(file[start + 4] & 0x3F, start, lengthPos + 4, lengthPos + 4 + length));
            start = segments[^1].End;
        }
        return segments;
    }

    [Theory]
    [MemberData(nameof(BitmapFiles))]
    public void Decodes_file_to_reference_bitmap(string file) =>
        AssertIsReference(Jbig2Decoder.DecodePage(TestData.Read("jbig2/" + file), globals: null));

    [Fact]
    public void Decodes_example_of_the_specification()
    {
        // ITU-T T.88, annex H: the pages use arithmetic and Huffman coding for the same content, page 3 is a detail of it.
        var data = TestData.Read("jbig2/annex-h.jbig2");
        var page1 = Jbig2Decoder.DecodePage(data, null, page: 1);
        var page2 = Jbig2Decoder.DecodePage(data, null, page: 2);
        var page3 = Jbig2Decoder.DecodePage(data, null, page: 3);
        Assert.Equal((64, 56), (page1.Width, page1.Height));
        Assert.Equal(page1.Data, page2.Data);
        string[] expected =
        [
            ".####....####...####....####....####.",
            "#....#.......#..#...#.......#..#....#",
            "#........#####..#...#...#####..#.....",
            "#.......#....#..#...#..#....#..#.....",
            "#....#..#....#..####...#....#..#....#",
            ".####....#####..#.......#####...####.",
            "................#....................",
            "................#....................",
        ];
        Assert.Equal(expected, Enumerable.Range(0, page3.Height).Select(y => string.Concat(page3.Row(y).ToArray().Select(v => v != 0 ? '#' : '.'))));
        Assert.Equal(page3.Data, page1.Extract(4, 1, page3.Width, page3.Height).Data);
    }

    [Fact]
    public void Embedded_stream_yields_inverted_bits_in_the_requested_size()
    {
        const int width = 405, height = 403;
        var samples = Jbig2Decoder.Decode(TestData.Read("jbig2/bitmap-symbol.jbig2"), null, width, height);
        const int rowBytes = (width + 7) / 8;
        Assert.Equal(rowBytes * height, samples.Length);
        for (int y = 0; y < height; y++)
        {
            for (int x = 0; x < width; x++)
            {
                bool black = x < s_reference.Width && y < s_reference.Height && s_reference.Samples[y * s_reference.Width + x] != 0;
                Assert.Equal(black ? 0 : 1, (samples[y * rowBytes + x / 8] >> (7 - x % 8)) & 1);
            }
        }
    }

    [Fact]
    public void Symbols_can_come_from_global_segments()
    {
        var file = TestData.Read("jbig2/bitmap-symbol.jbig2");
        var dictionary = Assert.Single(FindSegments(file), s => s.Type == 0);
        byte[] globals = file[dictionary.Start..dictionary.End];
        byte[] page = [.. file[13..dictionary.Start], .. file[dictionary.End..]];
        AssertIsReference(Jbig2Decoder.DecodePage(page, globals));
        Assert.Throws<Jbig2Exception>(() => Jbig2Decoder.DecodePage(page, globals: null));
    }

    [Fact]
    public void Truncated_stream_keeps_the_decoded_part()
    {
        var file = TestData.Read("jbig2/bitmap-stripe.jbig2");
        var regions = FindSegments(file).Where(s => s.Type is 38 or 39).ToArray();
        Assert.True(regions.Length > 1);
        // The region information starts with width, height, x and y.
        int firstRows = (file[regions[1].DataStart + 14] << 8) | file[regions[1].DataStart + 15];
        Assert.InRange(firstRows, 1, s_reference.Height - 1);
        var bitmap = Jbig2Decoder.DecodePage(file[..regions[1].Start], null);
        Assert.Equal((s_reference.Width, s_reference.Height), (bitmap.Width, bitmap.Height));
        int size = firstRows * s_reference.Width;
        Assert.Equal(0, CountDifferences(bitmap.Data.AsSpan(0, size), s_reference.Samples.AsSpan(0, size)));
    }

    [Theory]
    [InlineData("bitmap.jbig2")]
    [InlineData("bitmap-mmr.jbig2")]
    [InlineData("bitmap-halftone.jbig2")]
    [InlineData("bitmap-refine.jbig2")]
    [InlineData("bitmap-symbol-textrefine.jbig2")]
    [InlineData("bitmap-symbol-symhuff-texthuff.jbig2")]
    [InlineData("bitmap-symbol-symbolrefineseveral.jbig2")]
    public void Damaged_data_fails_only_with_the_decoder_exception(string file) =>
        TestData.ForEachDamagedCopy(TestData.Read("jbig2/" + file), 150, data =>
        {
            try
            {
                Assert.Equal(50 * 400, Jbig2Decoder.Decode(data, null, 399, 400).Length);
            }
            catch (Jbig2Exception)
            {
                // Nothing usable is left.
            }
        });

    [Fact]
    public void Oversized_page_is_rejected()
    {
        var file = TestData.Read("jbig2/bitmap.jbig2");
        var page = Assert.Single(FindSegments(file), s => s.Type == 48);
        file.AsSpan(page.DataStart, 8).Fill(0x7F);
        Assert.Throws<Jbig2Exception>(() => Jbig2Decoder.Decode(file, null, 399, 400));
        Assert.Throws<Jbig2Exception>(() => Jbig2Decoder.Decode([], null, 399, 400));
    }

    [Theory]
    [InlineData(1), InlineData(2), InlineData(3), InlineData(4), InlineData(5), InlineData(6), InlineData(7), InlineData(8)]
    [InlineData(9), InlineData(10), InlineData(11), InlineData(12), InlineData(13), InlineData(14), InlineData(15)]
    public void Standard_huffman_table_is_a_complete_code_without_gaps(int number)
    {
        var lines = Jbig2HuffmanTable.GetStandardLines(number);
        Assert.Equal(1.0, lines.Sum(l => Math.Pow(2, -l.Length)));
        // Each range starts where the previous one ends.
        var ranges = lines.Where(l => l.Kind == Jbig2HuffmanTable.LineKind.Normal).OrderBy(l => l.Low).ToArray();
        for (int i = 1; i < ranges.Length; i++) Assert.Equal(ranges[i].Low, ranges[i - 1].Low + (1L << ranges[i - 1].ExtraBits));
        if (lines.FirstOrDefault(l => l.Kind == Jbig2HuffmanTable.LineKind.Lower) is { Length: > 0 } lower) Assert.Equal(ranges[0].Low - 1, lower.Low);
    }
}
