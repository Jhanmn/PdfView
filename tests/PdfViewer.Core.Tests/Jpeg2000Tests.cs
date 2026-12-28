using PdfViewer.Core.Filters;
using Xunit;

namespace PdfViewer.Core.Tests;

/// <summary>
/// Most jpeg2000 test files contain the same RGBA picture, written by different encoders with different options.
/// </summary>
public class Jpeg2000Tests
{
    private static readonly ReferenceImage s_reference = TestData.ReadPng("jpeg2000/ref.png");
    private static readonly ReferenceImage s_rgbReference = TestData.ReadPng("jpeg2000/ref-rgb.png");

    private static JpxImage Decode(string file) => Jpeg2000Decoder.Decode(TestData.Read("jpeg2000/" + file));

    private static JpxChannel[] AllChannels(JpxImage image) => image.Opacity is null ? image.Colors : [.. image.Colors, image.Opacity];

    /// <summary>Compares all channels with the reference, returns the largest and the mean difference.</summary>
    private static (int Max, double Mean) Compare(JpxImage image, ReferenceImage reference, Func<int, int>? expected = null)
    {
        Assert.Equal((reference.Width, reference.Height), (image.Width, image.Height));
        var channels = AllChannels(image);
        int max = 0;
        long sum = 0;
        for (int c = 0; c < channels.Length; c++)
        {
            Assert.Equal(reference.Width * reference.Height, channels[c].Samples.Length);
            for (int i = 0; i < channels[c].Samples.Length; i++)
            {
                int value = reference[i, c];
                int difference = Math.Abs(channels[c].Samples[i] - (expected is null ? value : expected(value)));
                max = Math.Max(max, difference);
                sum += difference;
            }
        }
        return (max, (double)sum / (channels.Length * channels[0].Samples.Length));
    }

    [Theory]
    // Code block styles
    [InlineData("jasper-rgba-u8-cbstyle-01-bypass.jp2")]
    [InlineData("jasper-rgba-u8-cbstyle-01-bypass-layers.jp2")]
    [InlineData("jasper-rgba-u8-cbstyle-02-resetprob.jp2")]
    [InlineData("jasper-rgba-u8-cbstyle-04-termall.jp2")]
    [InlineData("jasper-rgba-u8-cbstyle-05-bypass-termall.jp2")]
    [InlineData("jasper-rgba-u8-cbstyle-08-vcausal.jp2")]
    [InlineData("jasper-rgba-u8-cbstyle-16-pterm.jp2")]
    [InlineData("jasper-rgba-u8-cbstyle-32-segsym.jp2")]
    [InlineData("jasper-rgba-u8-cbstyle-63-all.jp2")]
    // Tiles, tile-parts, layers and all progression orders
    [InlineData("jasper-tile4x2-res5.jp2")]
    [InlineData("openjpeg-lossless-rgba-u8-prog0-tile4x2-cblk4x16-tp3-layers3-res2.jp2")]
    [InlineData("openjpeg-lossless-rgba-u8-prog1-tile4x2-cblk4x16-tp3-layers3-res2.jp2")]
    [InlineData("openjpeg-lossless-rgba-u8-prog2-tile4x2-cblk4x16-tp3-layers3-res2.jp2")]
    [InlineData("openjpeg-lossless-rgba-u8-prog3-tile4x2-cblk4x16-tp3-layers3-res2.jp2")]
    [InlineData("openjpeg-lossless-rgba-u8-prog4-tile4x2-cblk4x16-tp3-layers3-res2.jp2")]
    // Optional markers, region of interest, component transform, channel order
    [InlineData("openjpeg-lossless-rgba-u8-PLT.jp2")]
    [InlineData("openjpeg-lossless-rgba-u8-TLM.jp2")]
    [InlineData("openjpeg-lossless-rgba-u8-prog0-EPH-SOP.jp2")]
    [InlineData("openjpeg-lossless-rgba-u8-prog0-EPH-empty-packets.jp2")]
    [InlineData("openjpeg-lossless-RGN.jp2")]
    [InlineData("openjpeg-lossless-bgra-u8.jp2")]
    [InlineData("kakadu-lossless-rgba-u8-prog1-layers1-res6-mct.jp2")]
    public void Lossless_rgba_file_decodes_exactly(string file)
    {
        var image = Decode(file);
        Assert.Equal(JpxColorSpace.Rgb, image.ColorSpace);
        Assert.Equal(3, image.Colors.Length);
        Assert.NotNull(image.Opacity);
        Assert.Equal(0, Compare(image, s_reference).Max);
    }

    [Fact]
    public void Lossless_rgb_file_without_alpha_decodes_exactly()
    {
        var image = Decode("kakadu-lossless-rgb-u8-prog1-layers1-res6-mct.jp2");
        Assert.Equal(3, image.Colors.Length);
        Assert.Null(image.Opacity);
        Assert.Equal(0, Compare(image, s_rgbReference).Max);
    }

    [Theory]
    [InlineData("kakadu-lossless-gray-u8-prog1-layers1-res6.jp2", "ref-gray.png", false)]
    [InlineData("kakadu-lossless-gray-alpha-u8-prog1-layers1-res6.jp2", "ref-gray-alpha.png", true)]
    public void Lossless_gray_file_decodes_exactly(string file, string reference, bool hasOpacity)
    {
        var image = Decode(file);
        Assert.Equal(JpxColorSpace.Gray, image.ColorSpace);
        Assert.Single(image.Colors);
        Assert.Equal(hasOpacity, image.Opacity is not null);
        Assert.Equal(0, Compare(image, TestData.ReadPng("jpeg2000/" + reference)).Max);
    }

    [Theory]
    [InlineData("kakadu-lossy-rgba-u8-prog0-layers1-res6-mct.jp2", 3)]
    [InlineData("openjpeg-lossy-quantization-scalar-derived.jp2", 2)]
    public void Lossy_file_is_close_to_the_original(string file, int maxDifference)
    {
        var (max, mean) = Compare(Decode(file), s_reference);
        Assert.InRange(max, 1, maxDifference);
        Assert.InRange(mean, 0, 0.5);
    }

    [Fact]
    public void Samples_of_other_depths_are_scaled_to_8_bits()
    {
        var deep = Decode("kakadu-lossless-rgba-u16-prog1-layers1-res6.jp2");
        Assert.All(AllChannels(deep), c => Assert.Equal(16, c.Precision));
        Assert.InRange(Compare(deep, s_reference, v => v * 257).Max, 0, 1); // rounded by the program that wrote the file
        var samples = deep.GetSamples8(3);
        for (int i = 0; i < samples.Length; i++) Assert.Equal(s_reference[i / 3, i % 3], samples[i]);

        var shallow = Decode("openjpeg-lossless-rgba-u4.jp2");
        Assert.All(AllChannels(shallow), c => Assert.Equal(4, c.Precision));
        samples = shallow.GetSamples8(3);
        for (int i = 0; i < samples.Length; i++)
        {
            Assert.Equal(0, samples[i] % 17);
            Assert.InRange(samples[i] - s_reference[i / 3, i % 3], -8, 8); // half a step of the 4-bit original
        }
    }

    [Fact]
    public void Palette_is_applied_unless_the_indices_are_requested()
    {
        var reference = TestData.ReadPng("jpeg2000/ref-indexed.png");
        var data = TestData.Read("jpeg2000/openjpeg-lossless-indexed-u8-rgb-u8.jp2");
        var colors = Jpeg2000Decoder.Decode(data);
        Assert.Equal(3, colors.Colors.Length);
        for (int c = 0; c < 3; c++)
            for (int i = 0; i < colors.Width * colors.Height; i++) Assert.Equal(reference.Palette![reference[i, 0] * 3 + c], colors.Colors[c].Samples[i]);

        var indices = Assert.Single(Jpeg2000Decoder.Decode(data, ignorePalette: true).Colors);
        Assert.Equal(reference.Samples.Select(v => (int)v), indices.Samples);
    }

    [Fact]
    public void Small_palette_file_has_the_expected_colors()
    {
        var image = Decode("indexed-small.jp2");
        Assert.Equal((3, 2), (image.Width, image.Height));
        // Red, green, blue / cyan, magenta, yellow
        Assert.Equal<byte>([255, 0, 0, 0, 255, 0, 0, 0, 255, 0, 255, 255, 255, 0, 255, 255, 255, 0], image.GetSamples8(3));
    }

    [Fact]
    public void Jpx_file_with_cmyk_colors_is_recognized()
    {
        var image = Decode("cmyk-small.jpf");
        Assert.Equal((4, 2), (image.Width, image.Height));
        Assert.Equal(JpxColorSpace.Cmyk, image.ColorSpace);
        Assert.Equal<byte>(
        [
            0, 0, 0, 0, 127, 127, 127, 0, 255, 255, 255, 0, 255, 255, 255, 255,
            255, 0, 0, 0, 0, 255, 0, 0, 0, 0, 255, 0, 0, 0, 0, 255,
        ], image.GetSamples8(4));
    }

    [Fact]
    public void Jpx_file_with_several_codestream_boxes_is_opened()
    {
        var image = Decode("buggie-gray.jpf");
        Assert.Equal((64, 138), (image.Width, image.Height));
        Assert.Equal(JpxColorSpace.Gray, image.ColorSpace);
        Assert.True(image.Colors[0].Samples.Distinct().Count() > 16);
    }

    [Fact]
    public void Bare_codestream_is_decoded()
    {
        var file = TestData.Read("jpeg2000/kakadu-lossless-rgb-u8-prog1-layers1-res6-mct.jp2");
        int start = file.AsSpan().IndexOf<byte>([0xFF, 0x4F, 0xFF, 0x51]);
        Assert.True(start > 0);
        Assert.Equal(0, Compare(Jpeg2000Decoder.Decode(file[start..]), s_rgbReference).Max);
    }

    [Theory]
    // Progression by resolution or layer: each packet refines the whole image.
    [InlineData("kakadu-lossless-rgb-u8-prog1-layers1-res6-mct.jp2")]
    [InlineData("openjpeg-lossless-rgba-u8-prog0-EPH-SOP.jp2")]
    public void Truncated_file_gives_a_coarser_image(string file)
    {
        var data = TestData.Read("jpeg2000/" + file);
        var reference = file.Contains("rgba") ? s_reference : s_rgbReference;
        double previous = double.MaxValue;
        foreach (int percent in (int[])[30, 60, 90, 100])
        {
            double error = Compare(Jpeg2000Decoder.Decode(data[..(data.Length * percent / 100)]), reference).Mean;
            Assert.True(error < previous, $"{percent} %: {error} is not better than {previous}");
            previous = error;
        }
        Assert.Equal(0, previous);
    }

    [Theory]
    [InlineData("openjpeg-lossless-rgba-u8-prog2-tile4x2-cblk4x16-tp3-layers3-res2.jp2")]
    [InlineData("openjpeg-lossy-quantization-scalar-derived.jp2")]
    [InlineData("openjpeg-lossless-indexed-u8-rgb-u8.jp2")]
    [InlineData("jasper-rgba-u8-cbstyle-63-all.jp2")]
    [InlineData("indexed-small.jp2")]
    public void Damaged_data_fails_only_with_the_decoder_exception(string file) =>
        TestData.ForEachDamagedCopy(TestData.Read("jpeg2000/" + file), 100, data =>
        {
            try
            {
                var image = Jpeg2000Decoder.Decode(data);
                Assert.All(AllChannels(image), c => Assert.Equal((long)image.Width * image.Height, c.Samples.Length));
            }
            catch (Jpeg2000Exception)
            {
                // Nothing usable is left.
            }
        });

    [Fact]
    public void High_throughput_code_blocks_are_reported_as_unsupported()
    {
        var file = WithHighThroughputFlag(TestData.Read("jpeg2000/kakadu-lossless-gray-u8-prog1-layers1-res6.jp2"));
        Assert.Throws<Jpeg2000Exception>(() => Jpeg2000Decoder.Decode(file));
    }

    /// <summary>Marks the code blocks as coded according to JPEG 2000 part 15, which the decoder does not support.</summary>
    internal static byte[] WithHighThroughputFlag(byte[] file)
    {
        int cod = file.AsSpan().IndexOf<byte>([0xFF, 0x52, 0x00]);
        Assert.True(cod > 0);
        const int blockStyleOffset = 12; // marker, length, Scod, progression, layers (2), transform, levels, width, height
        file[cod + blockStyleOffset] |= 0x40;
        return file;
    }
}
