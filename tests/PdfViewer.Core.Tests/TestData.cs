using System.Buffers.Binary;
using System.IO.Compression;
using System.Text;
using PdfViewer.Core.Objects;
using PdfViewer.Core.Parsing;
using Xunit;

namespace PdfViewer.Core.Tests;

/// <summary>8-bit reference image; <see cref="Palette"/> holds RGB triples for indexed images.</summary>
internal sealed record ReferenceImage(int Width, int Height, int Channels, byte[] Samples, byte[]? Palette)
{
    public byte this[int pixel, int channel] => Samples[pixel * Channels + channel];
}

/// <summary>Access to the files in the TestData directory. See TestData/README.md for their origin.</summary>
internal static class TestData
{
    private static string Root => Path.Combine(AppContext.BaseDirectory, "TestData");

    public static byte[] Read(string path) => File.ReadAllBytes(Path.Combine(Root, path));

    public static TheoryData<string> Files(string directory, string pattern, params string[] except) =>
        [.. Directory.GetFiles(Path.Combine(Root, directory), pattern).Select(f => Path.GetFileName(f)).Except(except).Order(StringComparer.Ordinal)];

    public static PdfObject Parse(string pdf) => new Parser(new Lexer(Encoding.Latin1.GetBytes(pdf))).GetObject();

    /// <summary>Creates an image XObject from its dictionary in PDF syntax and its data.</summary>
    public static PdfStream Image(string dictionary, byte[] data) =>
        new(Assert.IsType<PdfDictionary>(Parse($"<< /Subtype /Image {dictionary} >>")), data);

    /// <summary>Reads a monochrome, uncompressed BMP file to one byte per pixel (1 = black).</summary>
    public static ReferenceImage ReadMonochromeBmp(string path)
    {
        var bmp = Read(path);
        int offset = BitConverter.ToInt32(bmp, 10), width = BitConverter.ToInt32(bmp, 18), height = BitConverter.ToInt32(bmp, 22);
        Assert.Equal(1, BitConverter.ToInt16(bmp, 28));
        int paletteStart = 14 + BitConverter.ToInt32(bmp, 14);
        int blackBit = bmp[paletteStart] == 0 ? 0 : 1;
        int rowBytes = (width + 31) / 32 * 4;
        var pixels = new byte[width * height];
        for (int y = 0; y < height; y++)
        {
            int row = offset + (height - 1 - y) * rowBytes; // bottom-up
            for (int x = 0; x < width; x++)
                pixels[y * width + x] = (byte)(((bmp[row + x / 8] >> (7 - x % 8)) & 1) == blackBit ? 1 : 0);
        }
        return new ReferenceImage(width, height, 1, pixels, null);
    }

    /// <summary>Reads an 8 bit per channel PNG file without interlacing.</summary>
    public static ReferenceImage ReadPng(string path)
    {
        var png = Read(path);
        int width = 0, height = 0, channels = 0;
        byte[]? palette = null;
        using var compressed = new MemoryStream();
        for (int pos = 8; pos < png.Length;)
        {
            int length = BinaryPrimitives.ReadInt32BigEndian(png.AsSpan(pos));
            var data = png.AsSpan(pos + 8, length);
            switch (Encoding.ASCII.GetString(png, pos + 4, 4))
            {
                case "IHDR":
                    width = BinaryPrimitives.ReadInt32BigEndian(data);
                    height = BinaryPrimitives.ReadInt32BigEndian(data[4..]);
                    Assert.Equal(8, data[8]);
                    Assert.Equal(0, data[12]);
                    channels = data[9] switch { 0 or 3 => 1, 4 => 2, 2 => 3, 6 => 4, _ => throw new InvalidDataException() };
                    break;
                case "PLTE":
                    palette = data.ToArray();
                    break;
                case "IDAT":
                    compressed.Write(data);
                    break;
            }
            pos += length + 12;
        }
        compressed.Position = 0;
        using var zlib = new ZLibStream(compressed, CompressionMode.Decompress);
        int stride = width * channels;
        var samples = new byte[stride * height];
        var line = new byte[stride + 1];
        for (int y = 0; y < height; y++)
        {
            zlib.ReadExactly(line);
            for (int i = 0; i < stride; i++)
            {
                int left = i >= channels ? samples[y * stride + i - channels] : 0;
                int up = y > 0 ? samples[(y - 1) * stride + i] : 0;
                int upLeft = y > 0 && i >= channels ? samples[(y - 1) * stride + i - channels] : 0;
                samples[y * stride + i] = (byte)(line[i + 1] + line[0] switch
                {
                    0 => 0,
                    1 => left,
                    2 => up,
                    3 => (left + up) / 2,
                    4 => Paeth(left, up, upLeft),
                    _ => throw new InvalidDataException(),
                });
            }
        }
        return new ReferenceImage(width, height, channels, samples, palette);
    }

    private static int Paeth(int left, int up, int upLeft)
    {
        int estimate = left + up - upLeft;
        int a = Math.Abs(estimate - left), b = Math.Abs(estimate - up), c = Math.Abs(estimate - upLeft);
        return a <= b && a <= c ? left : b <= c ? up : upLeft;
    }

    /// <summary>
    /// Damages copies of the data in different ways (cut off, bytes replaced) and passes them to <paramref name="decode"/>.
    /// The damage is the same in each run.
    /// </summary>
    public static void ForEachDamagedCopy(byte[] data, int count, Action<byte[]> decode)
    {
        for (int seed = 0; seed < count; seed++)
        {
            var random = new Random(seed);
            var damaged = data.ToArray();
            if (seed % 4 == 0)
            {
                damaged = damaged[..random.Next(damaged.Length)];
            }
            else
            {
                for (int i = random.Next(1, 6); i > 0; i--) damaged[random.Next(damaged.Length)] = (byte)random.Next(256);
            }
            decode(damaged);
        }
    }
}
