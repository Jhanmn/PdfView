using System.Security.Cryptography;
using System.Text;
using PdfViewer.Core.Filters;
using PdfViewer.Core.Graphics;
using PdfViewer.Core.Objects;
using PdfViewer.Core.Rendering;
using Xunit;

namespace PdfViewer.Core.Tests;

/// <summary>JPXDecode and JBIG2Decode images as they appear in PDF files.</summary>
public class ImageDecoderTests
{
    private static readonly ReferenceImage s_bitmap = TestData.ReadMonochromeBmp("jbig2/bitmap.bmp");
    private static readonly ReferenceImage s_picture = TestData.ReadPng("jpeg2000/ref.png"); // RGBA
    private static readonly ReferenceImage s_rgbPicture = TestData.ReadPng("jpeg2000/ref-rgb.png");

    private static ImageData Decode(PdfStream stream) => Assert.IsType<ImageData>(ImageDecoder.Decode(stream, null));

    private static ImageData Jbig2(string file, string entries = "/ColorSpace /DeviceGray /BitsPerComponent 1") =>
        Decode(TestData.Image($"/Width 399 /Height 400 /Filter /JBIG2Decode {entries}", TestData.Read("jbig2/" + file)));

    private static ImageData Jpx(string file, string entries = "") => Decode(JpxStream(file, entries));

    private static PdfStream JpxStream(string file, string entries = "") =>
        TestData.Image($"/Width 119 /Height 101 /Filter /JPXDecode {entries}", TestData.Read("jpeg2000/" + file));

    /// <summary>Decodes the image XObjects of the first page, ordered by name.</summary>
    private static ImageData[] DecodePageImages(string file)
    {
        using var document = PdfDocument.Open(TestData.Read("pdf/" + file));
        var resources = document.GetPage(0).Resources;
        var objects = Assert.IsType<PdfDictionary>(resources!.GetDictionary(PdfName.XObject));
        return [.. objects.Keys.OrderBy(k => k.Value, StringComparer.Ordinal).Select(k => Assert.IsType<ImageData>(ImageDecoder.Decode(objects.GetStream(k)!, resources)))];
    }

    private static (byte R, byte G, byte B, byte A) Pixel(ImageData image, int x, int y)
    {
        int i = (y * image.Width + x) * 4;
        return (image.Pixels[i], image.Pixels[i + 1], image.Pixels[i + 2], image.Pixels[i + 3]);
    }

    private static string Hash(string header, byte[] data) =>
        Convert.ToHexStringLower(SHA256.HashData([.. Encoding.ASCII.GetBytes(header), .. data]));

    /// <summary>Hash of a black and white image as PBM file, the format written by pdfimages.</summary>
    private static string PbmHash(ImageData image)
    {
        int rowBytes = (image.Width + 7) / 8;
        var bits = new byte[rowBytes * image.Height];
        for (int i = 0; i < image.Width * image.Height; i++)
        {
            Assert.True(image.Pixels[i * 4] is 0 or 255);
            if (image.Pixels[i * 4] == 0) bits[i / image.Width * rowBytes + i % image.Width / 8] |= (byte)(0x80 >> (i % image.Width % 8));
        }
        return Hash($"P4\n{image.Width} {image.Height}\n", bits);
    }

    /// <summary>Hash of the colors of an image as PPM file, the format written by pdfimages.</summary>
    private static string PpmHash(ImageData image) =>
        Hash($"P6\n{image.Width} {image.Height}\n255\n", [.. image.Pixels.Where((_, i) => i % 4 != 3)]);

    // ------------------------------------------------------------------ JBIG2

    [Fact]
    public void Jbig2_image_is_drawn_black_on_white()
    {
        var image = Jbig2("bitmap-symbol.jbig2");
        Assert.True(image.IsOpaque);
        for (int i = 0; i < s_bitmap.Samples.Length; i++) Assert.Equal(s_bitmap.Samples[i] != 0 ? 0 : 255, image.Pixels[i * 4]);
    }

    [Fact]
    public void Jbig2_image_honors_decode_array_and_indexed_colors()
    {
        var inverted = Jbig2("bitmap-symbol.jbig2", "/ColorSpace /DeviceGray /BitsPerComponent 1 /Decode [1 0]");
        var indexed = Jbig2("bitmap-symbol.jbig2", "/ColorSpace [/Indexed /DeviceRGB 1 <FF0000 0000FF>] /BitsPerComponent 1");
        for (int i = 0; i < s_bitmap.Samples.Length; i++)
        {
            bool black = s_bitmap.Samples[i] != 0;
            Assert.Equal(black ? 255 : 0, inverted.Pixels[i * 4]);
            Assert.Equal((black ? 255 : 0, black ? 0 : 255), (indexed.Pixels[i * 4], indexed.Pixels[i * 4 + 2]));
        }
    }

    [Theory]
    [InlineData("", 1)]
    [InlineData("/Decode [1 0]", 0)]
    public void Jbig2_image_mask_paints_the_selected_samples(string decode, int paintedPixel)
    {
        var mask = Jbig2("bitmap-symbol.jbig2", "/ImageMask true " + decode);
        Assert.True(mask.IsAlphaMask);
        Assert.Equal(s_bitmap.Samples.Select(v => v == paintedPixel ? (byte)255 : (byte)0), mask.Pixels);
    }

    [Fact]
    public void Jbig2_stream_uses_its_globals_and_preceding_filters()
    {
        var file = TestData.Read("jbig2/bitmap-symbol.jbig2");
        var dictionary = Jbig2Tests.FindSegments(file).Single(s => s.Type == 0);
        byte[] page = [.. file[13..dictionary.Start], .. file[dictionary.End..]];
        var stream = TestData.Image("/Width 399 /Height 400 /ColorSpace /DeviceGray /BitsPerComponent 1 /Filter [/ASCIIHexDecode /JBIG2Decode]",
            Encoding.ASCII.GetBytes(Convert.ToHexString(page) + ">"));
        var parms = new PdfDictionary();
        parms.Set(PdfName.JBIG2Globals, new PdfStream(new PdfDictionary(), file[dictionary.Start..dictionary.End]));
        stream.Dictionary.Set(PdfName.DecodeParms, new PdfArray([PdfNull.Instance, parms]));

        var image = Decode(stream);
        for (int i = 0; i < s_bitmap.Samples.Length; i++) Assert.Equal(s_bitmap.Samples[i] != 0 ? 0 : 255, image.Pixels[i * 4]);
        // The generic stream API yields the same as packed samples.
        Assert.Equal(Jbig2Decoder.Decode(file, null, 399, 400), stream.GetData());
    }

    [Theory]
    // Expected values: output of poppler's pdfimages.
    [InlineData("jbig2_symbol_offset.pdf", "d9937c3d14c0dd16d750bf0fc09919e8be341b1f3cec7c6cbf36a0e5b95f17e4")]
    [InlineData("perf_codecs_jbig2.pdf", "f4c7253e41bb1177221bc216761ba91772d65471500eeea44175564656205242")]
    public void Jbig2_image_of_pdf_file_matches_poppler(string file, string hash) =>
        Assert.Equal(hash, PbmHash(Assert.Single(DecodePageImages(file))));

    [Fact]
    public void Jbig2_stream_with_file_header_is_accepted()
    {
        var image = Assert.Single(DecodePageImages("jbig2_file_header.pdf"));
        Assert.Equal((128, 96), (image.Width, image.Height));
        // Hash of the output of jbig2dec
        Assert.Equal("0fb0cf5484739dc62d88b1574a439dca970e47129aa85e94dcf32e99d0b39d1c", PbmHash(image));
    }

    [Theory]
    [InlineData("/EndOfBlock false")]
    [InlineData("")] // The missing end-of-block code is not declared, the last row must be complete nevertheless.
    public void Mmr_region_data_is_also_a_valid_ccitt_group_4_stream(string endOfBlock)
    {
        var file = TestData.Read("jbig2/bitmap-mmr.jbig2");
        var region = Jbig2Tests.FindSegments(file).Single(s => s.Type is 38 or 39);
        const int regionHeaderSize = 18; // region information and flags; there is no end-of-block code
        var image = Decode(TestData.Image("/Width 399 /Height 400 /ColorSpace /DeviceGray /BitsPerComponent 1 /Filter /CCITTFaxDecode " +
            $"/DecodeParms << /K -1 /Columns 399 /Rows 400 {endOfBlock} >>", file[(region.DataStart + regionHeaderSize)..region.End]));
        for (int i = 0; i < s_bitmap.Samples.Length; i++) Assert.Equal(s_bitmap.Samples[i] != 0 ? 0 : 255, image.Pixels[i * 4]);
    }

    // ------------------------------------------------------------------ JPEG 2000

    [Fact]
    public void Jpx_image_takes_size_and_colors_from_its_data()
    {
        var image = Decode(TestData.Image("/Width 1 /Height 1 /Filter /JPXDecode", TestData.Read("jpeg2000/openjpeg-lossless-bgra-u8.jp2")));
        Assert.Equal((119, 101), (image.Width, image.Height));
        // The opacity channel only counts if the PDF asks for it.
        Assert.True(image.IsOpaque);
        for (int i = 0; i < 119 * 101; i++)
        {
            for (int c = 0; c < 3; c++) Assert.Equal(s_picture[i, c], image.Pixels[i * 4 + c]);
            Assert.Equal(255, image.Pixels[i * 4 + 3]);
        }
    }

    [Fact]
    public void Jpx_opacity_channel_is_used_with_SMaskInData()
    {
        var image = Jpx("openjpeg-lossless-bgra-u8.jp2", "/ColorSpace /DeviceRGB /SMaskInData 1");
        Assert.False(image.IsOpaque);
        Assert.Equal(s_picture.Samples, image.Pixels);
        Assert.Contains(image.Pixels.Where((_, i) => i % 4 == 3), a => a is > 0 and < 255);
    }

    [Fact]
    public void Jpx_image_can_have_a_separate_jpx_soft_mask()
    {
        var stream = JpxStream("kakadu-lossless-rgb-u8-prog1-layers1-res6-mct.jp2", "/ColorSpace /DeviceRGB");
        stream.Dictionary.Set(PdfName.SMask, JpxStream("kakadu-lossless-gray-u8-prog1-layers1-res6.jp2", "/ColorSpace /DeviceGray"));
        var image = Decode(stream);
        Assert.False(image.IsOpaque);
        Assert.Equal(TestData.ReadPng("jpeg2000/ref-gray.png").Samples, image.Pixels.Where((_, i) => i % 4 == 3));

        // A damaged mask does not hide the image.
        stream.Dictionary.Set(PdfName.SMask, TestData.Image("/Width 119 /Height 101 /Filter /JPXDecode /ColorSpace /DeviceGray", [1, 2, 3]));
        Assert.All(Decode(stream).Pixels.Where((_, i) => i % 4 == 3), a => Assert.Equal(255, a));
    }

    [Fact]
    public void Jpx_image_supports_color_key_masks()
    {
        var reference = TestData.ReadPng("jpeg2000/ref-gray.png");
        var image = Jpx("kakadu-lossless-gray-u8-prog1-layers1-res6.jp2", "/ColorSpace /DeviceGray /Mask [0 100]");
        for (int i = 0; i < reference.Samples.Length; i++) Assert.Equal(reference.Samples[i] <= 100 ? 0 : 255, image.Pixels[i * 4 + 3]);
    }

    [Fact]
    public void Indexed_color_space_of_the_pdf_replaces_the_jpx_palette()
    {
        // Palette entry i = (i, 255 - i, 0)
        string palette = string.Concat(Enumerable.Range(0, 256).Select(i => $"{i:X2}{255 - i:X2}00"));
        var image = Jpx("openjpeg-lossless-indexed-u8-rgb-u8.jp2", $"/ColorSpace [/Indexed /DeviceRGB 255 <{palette}>]");
        var indices = TestData.ReadPng("jpeg2000/ref-indexed.png").Samples;
        for (int i = 0; i < indices.Length; i++) Assert.Equal((indices[i], (byte)(255 - indices[i]), (byte)0, (byte)255), Pixel(image, i % 119, i / 119));
    }

    [Fact]
    public void Jpx_image_with_lab_colors_is_converted_to_rgb()
    {
        var image = Jpx("kakadu-lossless-lab-u8-prog1-layers1-res6.jp2");
        long difference = 0;
        for (int i = 0; i < 119 * 101; i++)
            for (int c = 0; c < 3; c++) difference += Math.Abs(image.Pixels[i * 4 + c] - s_rgbPicture[i, c]);
        // The Lab color space approximates the sRGB gamma curve like pdf.js; mixed up channels would differ by more than 30.
        Assert.InRange(difference / (119.0 * 101 * 3), 0, 10);
    }

    [Fact]
    public void Jpx_image_mask_paints_dark_samples()
    {
        var reference = TestData.ReadPng("jpeg2000/ref-gray.png");
        var mask = Jpx("kakadu-lossless-gray-u8-prog1-layers1-res6.jp2", "/ImageMask true");
        Assert.True(mask.IsAlphaMask);
        Assert.Equal(reference.Samples.Select(v => v < 128 ? (byte)255 : (byte)0), mask.Pixels);
    }

    [Fact]
    public void Jpx_stream_data_is_available_as_interleaved_samples()
    {
        var data = JpxStream("kakadu-lossless-rgb-u8-prog1-layers1-res6-mct.jp2").GetData();
        Assert.Equal(s_rgbPicture.Samples, data);
    }

    [Theory]
    // Expected values: output of poppler's pdfimages.
    [InlineData("jp2k-resetprob.pdf", "084f9259a4bef2fd1c40731ed3b3402ff6ee558a6f27697a1e117d05bf79662b")]
    [InlineData("bug_jpx.pdf", "5c754ca56b5cda9533f7e9f24702488b2b3e7f212efcdcd2756b3d2183a19ebf")]
    public void Jpx_image_of_pdf_file_matches_poppler(string file, string hash) =>
        Assert.Equal(hash, PpmHash(Assert.Single(DecodePageImages(file))));

    [Fact]
    public void Jpx_images_with_blended_opacity_are_restored()
    {
        // Stored samples of the first image: (128, 255, 128) with opacity 128 and (0, 255, 0) with opacity 0, /Matte is green.
        byte[][] expected =
        [
            [255, 255, 255, 128, 0, 255, 0, 0],
            [255, 0, 0, 128, 0, 0, 200, 255],
            [255, 255, 255, 128, 0, 0, 255, 0],
            [255, 0, 0, 128, 0, 255, 0, 255],
        ];
        Assert.Equal(expected, DecodePageImages("jpx_smaskindata.pdf").Select(i => i.Pixels));
    }

    private static readonly (int X, int Y)[] s_points = [(0, 0), (31, 0), (0, 31), (16, 16), (5, 9)];

    /// <summary>Colors at three corners, the center and one more point of a 32x32 grid across the image.</summary>
    private static (byte, byte, byte, byte)[] Samples(ImageData image) =>
        [.. s_points.Select(p => Pixel(image, p.X * image.Width / 32, p.Y * image.Height / 32))];

    [Fact]
    public void Jpx_images_with_unusual_component_counts_are_decoded()
    {
        // Expected values: components decoded by OpenJPEG, converted by hand with the functions of the DeviceN color spaces.
        // All images start with a horizontal and a vertical ramp.
        (byte, byte, byte, byte)[][] expected =
        [
            // Two components, DeviceN: (a, b, 0)
            [(0, 0, 0, 255), (255, 0, 0, 255), (0, 255, 0, 255), (131, 131, 0, 255), (41, 74, 0, 255)],
            // Two components, no color space: gray
            [(0, 0, 0, 255), (255, 255, 255, 255), (0, 0, 0, 255), (131, 131, 131, 255), (41, 41, 41, 255)],
            // Two components, DeviceN with four colorants: (a, b, 1 - c)
            [(0, 0, 255, 255), (255, 0, 255, 255), (0, 255, 255, 255), (131, 131, 255, 255), (41, 74, 255, 255)],
            // Five components, DeviceN: (a, b, e)
            [(0, 0, 0, 255), (255, 0, 255, 255), (0, 255, 0, 255), (131, 131, 255, 255), (41, 74, 0, 255)],
            // Three components, RGB, /SMaskInData without an opacity channel
            [(0, 0, 64, 255), (255, 0, 255, 255), (0, 255, 255, 255), (131, 131, 64, 255), (41, 74, 255, 255)],
            // Two components, gray, /SMaskInData: opacity
            [(0, 0, 0, 0), (255, 255, 255, 0), (0, 0, 0, 255), (131, 131, 131, 131), (41, 41, 41, 74)],
        ];
        Assert.Equal(expected, DecodePageImages("jpx_numcomps.pdf").Select(Samples));
    }

    [Fact]
    public void Jpx_images_with_subsampled_components_are_scaled()
    {
        // Expected values: component samples as decoded by ffmpeg and OpenJPEG.
        var images = DecodePageImages("jpx_subsampling.pdf");
        Assert.Equal([(32, 32), (32, 32), (16, 16), (32, 32)], images.Select(i => (i.Width, i.Height)));
        (byte, byte, byte, byte)[][] expected =
        [
            // Green and blue at half resolution
            [(0, 0, 0, 255), (255, 0, 255, 255), (0, 255, 255, 255), (131, 136, 0, 255), (41, 68, 255, 255)],
            // The same with an image offset of (1, 1), which shifts the samples of the smaller components by a pixel
            [(0, 0, 0, 255), (255, 0, 255, 255), (0, 255, 255, 255), (131, 119, 0, 255), (41, 68, 255, 255)],
            // All components at half resolution: a smaller image
            [(0, 0, 0, 255), (255, 255, 255, 255), (0, 0, 0, 255), (136, 136, 136, 255), (34, 34, 34, 255)],
            // Second of two components with half the width
            [(0, 0, 0, 255), (255, 0, 0, 255), (0, 255, 0, 255), (131, 131, 0, 255), (41, 74, 0, 255)],
        ];
        Assert.Equal(expected, images.Select(Samples));
    }

    [Fact]
    public void Jpx_image_with_cmyk_colors_is_converted_to_rgb()
    {
        var image = Jpx("cmyk-small.jpf");
        Assert.Equal((4, 2), (image.Width, image.Height));
        Assert.Equal(((byte)255, (byte)255, (byte)255, (byte)255), Pixel(image, 0, 0)); // no ink
        var (r, g, b, _) = Pixel(image, 0, 1); // cyan
        Assert.True(r < 60 && g > 130 && b > 200, $"{r} {g} {b}");
        (r, g, b, _) = Pixel(image, 2, 1); // yellow
        Assert.True(r > 200 && g > 200 && b < 100, $"{r} {g} {b}");
        (r, g, b, _) = Pixel(image, 3, 1); // black
        Assert.True(r < 60 && g < 60 && b < 60, $"{r} {g} {b}");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Unsupported_and_damaged_images_yield_a_placeholder(bool damaged)
    {
        var data = damaged ? new byte[100] : Jpeg2000Tests.WithHighThroughputFlag(TestData.Read("jpeg2000/kakadu-lossless-gray-u8-prog1-layers1-res6.jp2"));
        foreach (string filter in (string[])["JPXDecode", "JBIG2Decode"])
        {
            var image = Decode(TestData.Image($"/Width 119 /Height 101 /ColorSpace /DeviceGray /BitsPerComponent 1 /Filter /{filter}", data));
            var gray = Pixel(image, 0, 0);
            Assert.InRange(gray.R, 200, 254);
            Assert.All(Enumerable.Range(0, image.Width * image.Height), i => Assert.Equal(gray, Pixel(image, i % image.Width, i / image.Width)));
        }
    }
}
