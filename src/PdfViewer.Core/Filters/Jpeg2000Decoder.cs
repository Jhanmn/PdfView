using System.Buffers.Binary;

namespace PdfViewer.Core.Filters;

internal enum JpxColorSpace
{
    Unknown,
    Gray,
    Rgb,
    Cmyk,
    Lab,
}

/// <summary>One channel of a decoded JPEG 2000 image at full image resolution; values are in 0 .. 2^Precision - 1.</summary>
internal sealed record JpxChannel(int[] Samples, int Precision)
{
    public int MaxValue => (int)((1L << Precision) - 1);

    /// <summary>
    /// Writes the samples as bytes to every <paramref name="step"/>-th element of <paramref name="target"/>, either scaled to
    /// 0..255 or, for palette indices, unchanged.
    /// </summary>
    public void CopyTo(Span<byte> target, int step, bool scale)
    {
        if (!scale || Precision == 8)
        {
            for (int i = 0, t = 0; i < Samples.Length; i++, t += step) target[t] = (byte)Math.Min(Samples[i], 255);
            return;
        }
        long max = MaxValue;
        for (int i = 0, t = 0; i < Samples.Length; i++, t += step) target[t] = (byte)((Samples[i] * 255L + max / 2) / max);
    }
}

/// <summary>Decoded JPEG 2000 image.</summary>
internal sealed class JpxImage
{
    public required int Width { get; init; }
    public required int Height { get; init; }

    /// <summary>Color channels in the order of the color space, followed by channels of unknown meaning.</summary>
    public required JpxChannel[] Colors { get; init; }

    /// <summary>Opacity channel, if the file declares one.</summary>
    public JpxChannel? Opacity { get; init; }

    /// <summary>Color space declared by the file.</summary>
    public JpxColorSpace ColorSpace { get; init; }

    /// <summary>Ranges of a* and b* of a <see cref="JpxColorSpace.Lab"/> image (amin, amax, bmin, bmax).</summary>
    public double[] LabRange { get; init; } = [];

    /// <summary>
    /// Pixel-interleaved 8-bit samples of the first <paramref name="count"/> color channels; missing channels are 0.
    /// </summary>
    public byte[] GetSamples8(int count, bool scale = true)
    {
        var samples = new byte[(long)Width * Height * count];
        for (int c = 0; c < Math.Min(count, Colors.Length); c++) Colors[c].CopyTo(samples.AsSpan(c), count, scale);
        return samples;
    }
}

/// <summary>
/// JPEG 2000 decoder for JPXDecode streams. Handles the JP2/JPX container (ITU-T T.800, annex I): palettes, channel
/// definitions and color specifications. The codestream itself is decoded by <see cref="J2kCodestream"/>.
/// </summary>
internal static class Jpeg2000Decoder
{
    private const long MaxPixels = 120_000_000;

    // Ranges of 170 and 200 with (8-bit) offsets of 128 and 96
    private static readonly double[] s_defaultLabRange = [-128 * 170 / 255.0, 127 * 170 / 255.0, -96 * 200 / 255.0, 159 * 200 / 255.0];

    private const uint BoxHeader = 0x6A703268, BoxCodestream = 0x6A703263; // jp2h, jp2c
    private const uint BoxColor = 0x636F6C72, BoxPalette = 0x70636C72, BoxComponentMapping = 0x636D6170, BoxChannelDefinition = 0x63646566;
    private const uint BoxCompositingLayer = 0x6A706C68, BoxColorGroup = 0x63677270; // jplh, cgrp

    private enum FileColorSpace
    {
        Unknown,
        Gray,
        Rgb,
        Cmyk,
        Lab,
        LumaChroma,
    }

    private sealed class Container
    {
        public (int Start, int End) Codestream;
        public FileColorSpace ColorSpace;
        public double[]? LabRange;
        public (int[] Values, int Precision)[]? Palette;
        public List<(int Component, bool UsesPalette, int Column)> Mapping = [];
        public List<(int Channel, int Type, int Association)> Definitions = [];
    }

    /// <summary>
    /// Decodes an image. With <paramref name="ignorePalette"/> the palette and channel definitions are not applied, as
    /// needed for images with an Indexed color space in the PDF. With <paramref name="ignoreColorSpace"/> the channels are
    /// returned as stored, without converting luminance / chrominance to RGB.
    /// </summary>
    public static JpxImage Decode(byte[] data, bool ignorePalette = false, bool ignoreColorSpace = false)
    {
        try
        {
            return DecodeImage(data, ignorePalette, ignoreColorSpace);
        }
        catch (Exception ex) when (ex is IndexOutOfRangeException or ArgumentException or OverflowException or AggregateException)
        {
            throw new Jpeg2000Exception("Corrupt JPEG 2000 image: " + ex.Message);
        }
    }

    private static JpxImage DecodeImage(byte[] data, bool ignorePalette, bool ignoreColorSpace)
    {
        var container = ReadContainer(data);
        var codestream = J2kCodestream.Decode(data, container.Codestream.Start, container.Codestream.End);
        var channels = Upsample(codestream, out int width, out int height, out bool chromaSubsampled);
        if (container.Palette is not null && !ignorePalette) channels = ApplyPalette(container, channels);

        JpxChannel? opacity = null;
        if (!ignorePalette) (channels, opacity) = OrderChannels(container, channels);

        var colorSpace = container.ColorSpace;
        if (colorSpace == FileColorSpace.Unknown && codestream.UsesComponentTransform) colorSpace = FileColorSpace.Rgb;
        // Sub-sampled chroma without a declaration is always YCC; no other space is stored like that.
        bool lumaChroma = colorSpace == FileColorSpace.LumaChroma || (chromaSubsampled && colorSpace is FileColorSpace.Unknown or FileColorSpace.Rgb);
        if (lumaChroma && !ignoreColorSpace && channels.Length >= 3)
        {
            ConvertLumaChroma(channels);
            colorSpace = FileColorSpace.Rgb;
        }
        return new JpxImage
        {
            Width = width,
            Height = height,
            Colors = channels,
            Opacity = opacity,
            ColorSpace = colorSpace switch
            {
                FileColorSpace.Gray => JpxColorSpace.Gray,
                FileColorSpace.Rgb => JpxColorSpace.Rgb,
                FileColorSpace.Cmyk => JpxColorSpace.Cmyk,
                FileColorSpace.Lab => JpxColorSpace.Lab,
                _ => JpxColorSpace.Unknown,
            },
            LabRange = container.LabRange ?? s_defaultLabRange,
        };
    }

    // ------------------------------------------------------------------ boxes (annex I)

    private static Container ReadContainer(byte[] data)
    {
        var container = new Container();
        // The filter also accepts a bare codestream, which starts with the SOC and SIZ markers.
        ReadOnlySpan<byte> codestreamStart = [0xFF, 0x4F, 0xFF, 0x51];
        if (!data.AsSpan().StartsWith(codestreamStart))
        {
            ReadBoxes(data, 0, data.Length, container);
            if (container.Codestream.End > 0) return container;
        }
        int start = data.AsSpan().IndexOf(codestreamStart);
        if (start < 0) throw new Jpeg2000Exception("No JPEG 2000 codestream found");
        container.Codestream = (start, data.Length);
        return container;
    }

    private static void ReadBoxes(byte[] data, int pos, int end, Container container)
    {
        while (pos + 8 <= end)
        {
            long length = BinaryPrimitives.ReadUInt32BigEndian(data.AsSpan(pos));
            uint type = BinaryPrimitives.ReadUInt32BigEndian(data.AsSpan(pos + 4));
            int body = pos + 8;
            if (length == 1 && pos + 16 <= end)
            {
                length = (long)Math.Min(BinaryPrimitives.ReadUInt64BigEndian(data.AsSpan(pos + 8)), int.MaxValue);
                body = pos + 16;
            }
            if (length == 0) length = end - pos;
            if (length < body - pos) return;
            int bodyEnd = (int)Math.Min(end, pos + length);
            switch (type)
            {
                case BoxHeader or BoxCompositingLayer or BoxColorGroup:
                    ReadBoxes(data, body, bodyEnd, container);
                    break;
                case BoxCodestream:
                    if (container.Codestream.End == 0) container.Codestream = (body, bodyEnd);
                    break;
                case BoxColor:
                    // Several specifications may be present; use the first one that is understood.
                    if (container.ColorSpace == FileColorSpace.Unknown) ReadColorSpecification(data.AsSpan(body, bodyEnd - body), container);
                    break;
                case BoxPalette:
                    ReadPalette(data.AsSpan(body, bodyEnd - body), container);
                    break;
                case BoxComponentMapping:
                    for (int i = body; i + 4 <= bodyEnd; i += 4)
                        container.Mapping.Add((BinaryPrimitives.ReadUInt16BigEndian(data.AsSpan(i)), data[i + 2] == 1, data[i + 3]));
                    break;
                case BoxChannelDefinition:
                    for (int i = body + 2; i + 6 <= bodyEnd; i += 6)
                    {
                        container.Definitions.Add((BinaryPrimitives.ReadUInt16BigEndian(data.AsSpan(i)),
                            BinaryPrimitives.ReadUInt16BigEndian(data.AsSpan(i + 2)), BinaryPrimitives.ReadUInt16BigEndian(data.AsSpan(i + 4))));
                    }
                    break;
            }
            pos = bodyEnd;
        }
    }

    private static void ReadColorSpecification(ReadOnlySpan<byte> box, Container container)
    {
        if (box.Length < 3) return;
        const int enumerated = 1, restrictedIcc = 2, anyIcc = 3;
        switch (box[0])
        {
            case enumerated when box.Length >= 7:
                container.ColorSpace = BinaryPrimitives.ReadUInt32BigEndian(box[3..]) switch
                {
                    1 or 3 or 4 or 18 or 24 => FileColorSpace.LumaChroma, // YCbCr variants, sYCC, e-sYCC
                    12 => FileColorSpace.Cmyk,
                    14 => FileColorSpace.Lab,
                    16 or 20 or 21 => FileColorSpace.Rgb, // sRGB, e-sRGB, ROMM-RGB
                    17 => FileColorSpace.Gray,
                    _ => FileColorSpace.Unknown,
                };
                if (container.ColorSpace == FileColorSpace.Lab && box.Length >= 7 + 6 * 4)
                {
                    // Range and offset of L*, a* and b* (part 2, table M.23); the offsets are encoded values.
                    var parameters = new double[6];
                    for (int i = 0; i < 6; i++) parameters[i] = BinaryPrimitives.ReadUInt32BigEndian(box[(7 + 4 * i)..]);
                    const double max = 255; // offsets are given for the bit depth of the image, which is 8 in practice
                    double aMin = -parameters[3] * parameters[2] / max, bMin = -parameters[5] * parameters[4] / max;
                    if (parameters[2] is > 0 and <= 512 && parameters[4] is > 0 and <= 512)
                        container.LabRange = [aMin, aMin + parameters[2], bMin, bMin + parameters[4]];
                }
                break;
            case restrictedIcc or anyIcc when box.Length >= 3 + 20:
                // The data color space signature of the ICC profile header; the profile itself is not evaluated.
                container.ColorSpace = BinaryPrimitives.ReadUInt32BigEndian(box[(3 + 16)..]) switch
                {
                    0x47524159 => FileColorSpace.Gray, // GRAY
                    0x52474220 => FileColorSpace.Rgb, // RGB
                    0x434D594B => FileColorSpace.Cmyk, // CMYK
                    0x59436272 => FileColorSpace.LumaChroma, // YCbr
                    _ => FileColorSpace.Unknown,
                };
                break;
        }
    }

    private static void ReadPalette(ReadOnlySpan<byte> box, Container container)
    {
        if (box.Length < 3) return;
        int entries = BinaryPrimitives.ReadUInt16BigEndian(box), columns = box[2];
        if (entries is 0 or > 1024 || columns == 0 || box.Length < 3 + columns) return;
        var palette = new (int[] Values, int Precision)[columns];
        for (int c = 0; c < columns; c++) palette[c] = (new int[entries], (box[3 + c] & 0x7F) + 1);
        int pos = 3 + columns;
        for (int i = 0; i < entries; i++)
        {
            foreach (var (values, precision) in palette)
            {
                for (int k = 0; k < (precision + 7) / 8; k++) values[i] = (values[i] << 8) | (pos < box.Length ? box[pos++] : 0);
            }
        }
        container.Palette = palette;
    }

    // ------------------------------------------------------------------ channels

    /// <summary>Brings all components to the resolution of the most finely sampled one.</summary>
    private static JpxChannel[] Upsample(J2kCodestream codestream, out int width, out int height, out bool chromaSubsampled)
    {
        var components = codestream.Components;
        int stepX = components.Min(c => c.StepX), stepY = components.Min(c => c.StepY);
        var area = codestream.Area;
        static int CeilDiv(long a, int b) => (int)((a + b - 1) / b);
        int x0 = CeilDiv(area.X, stepX), y0 = CeilDiv(area.Y, stepY);
        width = CeilDiv((long)area.X + area.Width, stepX) - x0;
        height = CeilDiv((long)area.Y + area.Height, stepY) - y0;
        if (width <= 0 || height <= 0 || (long)width * height > MaxPixels) throw new Jpeg2000Exception("Invalid image size");
        chromaSubsampled = components.Length == 3 && components[0].StepX == stepX && components[0].StepY == stepY &&
                           components[1].StepX * components[1].StepY > stepX * stepY && components[2].StepX * components[2].StepY > stepX * stepY;

        var channels = new JpxChannel[components.Length];
        var columns = new int[width];
        for (int c = 0; c < channels.Length; c++)
        {
            var component = components[c];
            if (component.Width == width && component.Height == height)
            {
                channels[c] = new JpxChannel(component.Samples, component.Precision);
                continue;
            }
            var samples = new int[width * height];
            if (component.Width > 0 && component.Height > 0)
            {
                for (int x = 0; x < width; x++)
                    columns[x] = Math.Clamp((int)((x0 + (long)x) * stepX / component.StepX - component.X0), 0, component.Width - 1);
                for (int y = 0; y < height; y++)
                {
                    int row = Math.Clamp((int)((y0 + (long)y) * stepY / component.StepY - component.Y0), 0, component.Height - 1);
                    var source = component.Samples.AsSpan(row * component.Width, component.Width);
                    var target = samples.AsSpan(y * width, width);
                    for (int x = 0; x < width; x++) target[x] = source[columns[x]];
                }
            }
            channels[c] = new JpxChannel(samples, component.Precision);
        }
        return channels;
    }

    private static JpxChannel[] ApplyPalette(Container container, JpxChannel[] components)
    {
        var palette = container.Palette!;
        var mapping = container.Mapping.Count > 0
            ? container.Mapping
            : [.. Enumerable.Range(0, palette.Length).Select(column => (0, true, column))];
        var channels = new List<JpxChannel>();
        foreach (var (component, usesPalette, column) in mapping)
        {
            if (component >= components.Length || (usesPalette && column >= palette.Length)) throw new Jpeg2000Exception("Invalid component mapping");
            var source = components[component];
            if (!usesPalette)
            {
                channels.Add(source);
                continue;
            }
            var (values, precision) = palette[column];
            var samples = new int[source.Samples.Length];
            for (int i = 0; i < samples.Length; i++) samples[i] = values[Math.Min(source.Samples[i], values.Length - 1)];
            channels.Add(new JpxChannel(samples, precision));
        }
        return [.. channels];
    }

    /// <summary>Applies the channel definitions: sorts color channels and separates the opacity channel.</summary>
    private static (JpxChannel[] Colors, JpxChannel? Opacity) OrderChannels(Container container, JpxChannel[] channels)
    {
        const int color = 0, opacity = 1, premultipliedOpacity = 2;
        var colors = new List<(int Order, JpxChannel Channel)>();
        JpxChannel? alpha = null;
        for (int i = 0; i < channels.Length; i++)
        {
            int index = container.Definitions.FindIndex(d => d.Channel == i);
            var (type, association) = index < 0 ? (color, i + 1) : (container.Definitions[index].Type, container.Definitions[index].Association);
            if (type is opacity or premultipliedOpacity) alpha ??= channels[i];
            else colors.Add((type == color && association is > 0 and < 0xFFFF ? association : 0x10000 + i, channels[i]));
        }
        if (colors.Count == 0) return (channels, null);
        return ([.. colors.OrderBy(c => c.Order).Select(c => c.Channel)], alpha);
    }

    /// <summary>Converts luminance / chrominance channels in place to RGB (full range, ITU-R BT.601).</summary>
    private static void ConvertLumaChroma(JpxChannel[] channels)
    {
        var (luma, blue, red) = (channels[0], channels[1], channels[2]);
        double max = luma.MaxValue, blueScale = max / blue.MaxValue, redScale = max / red.MaxValue;
        double blueOffset = 1 << (blue.Precision - 1), redOffset = 1 << (red.Precision - 1);
        int[] r = new int[luma.Samples.Length], g = new int[r.Length], b = new int[r.Length];
        for (int i = 0; i < r.Length; i++)
        {
            double y = luma.Samples[i], cb = (blue.Samples[i] - blueOffset) * blueScale, cr = (red.Samples[i] - redOffset) * redScale;
            r[i] = (int)Math.Clamp(y + 1.402 * cr + 0.5, 0, max);
            g[i] = (int)Math.Clamp(y - 0.344136 * cb - 0.714136 * cr + 0.5, 0, max);
            b[i] = (int)Math.Clamp(y + 1.772 * cb + 0.5, 0, max);
        }
        channels[0] = new JpxChannel(r, luma.Precision);
        channels[1] = new JpxChannel(g, luma.Precision);
        channels[2] = new JpxChannel(b, luma.Precision);
    }
}
