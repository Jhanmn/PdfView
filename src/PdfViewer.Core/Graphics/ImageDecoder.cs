using PdfViewer.Core.Filters;
using PdfViewer.Core.Objects;
using PdfViewer.Core.Rendering;

namespace PdfViewer.Core.Graphics;

/// <summary>Decodes image XObjects and inline images to RGBA / alpha masks (ISO 32000-1, 8.9).</summary>
internal static class ImageDecoder
{
    private const long MaxPixels = 120_000_000;

    /// <summary>Decodes an image. A placeholder is returned for damaged or unsupported JPEG 2000 and JBIG2 data.</summary>
    public static ImageData? Decode(PdfStream stream, PdfDictionary? resources)
    {
        try
        {
            return DecodeCore(stream, resources, forceMask: false);
        }
        catch (Exception ex) when (ex is Jpeg2000Exception or Jbig2Exception)
        {
            var dict = stream.Dictionary;
            return CreatePlaceholder(dict.Get(PdfName.Width, PdfName.W).AsInt(), dict.Get(PdfName.Height, PdfName.H).AsInt(),
                dict.Get(PdfName.ImageMask, PdfName.IM) is PdfBoolean { Value: true });
        }
    }

    private static ImageData? DecodeCore(PdfStream stream, PdfDictionary? resources, bool forceMask)
    {
        var dict = stream.Dictionary;
        bool imageMask = forceMask || dict.Get(PdfName.ImageMask, PdfName.IM) is PdfBoolean { Value: true };
        int width = dict.Get(PdfName.Width, PdfName.W).AsInt();
        int height = dict.Get(PdfName.Height, PdfName.H).AsInt();
        bool interpolate = dict.Get(PdfName.Interpolate, PdfName.I) is PdfBoolean { Value: true };

        var data = StreamDecoder.Decode(stream, stopAtImageFilter: true, out var imageFilter, out var imageParms);
        int bpc = imageMask ? 1 : dict.Get(PdfName.BitsPerComponent, PdfName.BPC).AsInt(8);
        ColorSpace? cs = null;
        int codecComponents = 0;

        switch (imageFilter)
        {
            case "DCTDecode":
                data = JpegDecoder.DecodeComponents(data, imageParms, dict, out int jw, out int jh, out codecComponents);
                if (jw > 0 && jh > 0)
                {
                    width = jw;
                    height = jh;
                }
                bpc = 8;
                break;
            case "JPXDecode":
                return DecodeJpx(data, dict, resources, imageMask, interpolate);
            case "JBIG2Decode":
                if ((long)width * height > MaxPixels) return null;
                data = StreamDecoder.DecodeJbig2(data, imageParms, width, height);
                bpc = 1;
                codecComponents = 1;
                break;
        }

        if (width <= 0 || height <= 0 || (long)width * height > MaxPixels) return null;
        if (bpc is not (1 or 2 or 4 or 8 or 16)) bpc = 8;

        if (imageMask)
        {
            var mask = UnpackMask(data, width, height, paintValue: IsInvertedMask(dict) ? 1 : 0);
            return new ImageData(width, height, mask, isAlphaMask: true) { Interpolate = interpolate };
        }

        cs = ParseColorSpace(dict, resources);
        if (codecComponents > 0 && (cs is null || (cs.ComponentCount != codecComponents && cs is not IndexedColorSpace)))
            cs = codecComponents switch { 1 => ColorSpace.DeviceGray, 4 => ColorSpace.DeviceCmyk, _ => ColorSpace.DeviceRgb };
        cs ??= ColorSpace.DeviceGray;
        if (cs is PatternColorSpace) cs = ColorSpace.DeviceGray;

        int n = cs.ComponentCount;
        long pixelCount = (long)width * height;
        var decode = (dict.Get(PdfName.Decode, PdfName.D) as PdfArray)?.ToDoubleArray();
        var defaultDecode = cs.GetDefaultDecode(bpc);
        if (decode is null || decode.Length < n * 2) decode = defaultDecode;

        var samples8 = ToSamples8(data, width, height, n, bpc, decode, defaultDecode, cs is IndexedColorSpace);
        var rgba = new byte[pixelCount * 4];
        cs.ConvertSamples8(samples8, rgba, (int)pixelCount);

        bool opaque = !ApplyMaskStreams(rgba, width, height, dict, resources);
        if (opaque && dict.Get(PdfName.Mask) is PdfArray colorKey && colorKey.Count >= 2 * n)
        {
            ApplyColorKeyMask(rgba, data, width, height, n, bpc, colorKey);
            opaque = false;
        }
        return new ImageData(width, height, rgba, isAlphaMask: false) { Interpolate = interpolate, IsOpaque = opaque };
    }

    private static ColorSpace? ParseColorSpace(PdfDictionary dict, PdfDictionary? resources)
    {
        if (dict.Get(PdfName.ColorSpace, PdfName.CS) is not { } obj) return null;
        try
        {
            return ColorSpace.Parse(obj, resources);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return null;
        }
    }

    /// <summary>True if a mask paints where its samples are 1 instead of 0.</summary>
    private static bool IsInvertedMask(PdfDictionary dict) =>
        dict.Get(PdfName.Decode, PdfName.D) is PdfArray { Count: >= 2 } d && d.GetNumber(0) > d.GetNumber(1);

    // ------------------------------------------------------------------ JPEG 2000

    /// <summary>
    /// Decodes a JPXDecode image (ISO 32000-1, 7.4.9). Size, bit depth and, without a /ColorSpace entry, the color space come
    /// from the image data; /Decode only applies to masks.
    /// </summary>
    private static ImageData DecodeJpx(byte[] data, PdfDictionary dict, PdfDictionary? resources, bool imageMask, bool interpolate)
    {
        var cs = imageMask ? null : ParseColorSpace(dict, resources);
        // A color space of the PDF replaces the one of the file, including any conversion that the latter implies.
        var image = Jpeg2000Decoder.Decode(data, ignorePalette: cs is IndexedColorSpace, ignoreColorSpace: cs is not null);
        int width = image.Width, height = image.Height;
        if (imageMask)
        {
            var mask = image.GetSamples8(1);
            bool paintOnes = IsInvertedMask(dict);
            for (int i = 0; i < mask.Length; i++) mask[i] = mask[i] >= 128 == paintOnes ? (byte)255 : (byte)0;
            return new ImageData(width, height, mask, isAlphaMask: true) { Interpolate = interpolate };
        }

        // Missing colorants of a DeviceN space are simply not applied, other spaces need all of their components.
        if (cs is null or PatternColorSpace || (cs.ComponentCount > image.Colors.Length && cs is not AlternateColorSpace)) cs = GetJpxColorSpace(image);
        int n = cs.ComponentCount;
        var rgba = new byte[(long)width * height * 4];
        cs.ConvertSamples8(image.GetSamples8(n, scale: cs is not IndexedColorSpace), rgba, width * height);

        bool opaque = false;
        int softMaskInData = dict.GetInt(PdfName.SMaskInData);
        // A bare codestream cannot declare the meaning of its channels; opacity follows the colors then.
        var opacity = softMaskInData > 0 ? image.Opacity ?? image.Colors.ElementAtOrDefault(n) : null;
        if (opacity is not null)
        {
            opacity.CopyTo(rgba.AsSpan(3), 4, scale: true);
            if (softMaskInData == 2)
            {
                var matte = dict.GetArray(PdfName.Matte)?.ToDoubleArray();
                RemoveMatte(rgba, matte is not null && matte.Length >= n ? cs.ToRgb(matte) : RgbColor.Black);
            }
        }
        else if (!ApplyMaskStreams(rgba, width, height, dict, resources))
        {
            if (dict.Get(PdfName.Mask) is PdfArray colorKey && colorKey.Count >= 2 * n && image.Colors.Length >= n)
                ApplyColorKeyMask(rgba, image.Colors.AsSpan(0, n), colorKey);
            else
                opaque = true;
        }
        return new ImageData(width, height, rgba, isAlphaMask: false) { Interpolate = interpolate, IsOpaque = opaque };
    }

    private static ColorSpace GetJpxColorSpace(JpxImage image) => (image.ColorSpace, image.Colors.Length) switch
    {
        (JpxColorSpace.Gray, _) or (_, < 3) => ColorSpace.DeviceGray,
        (JpxColorSpace.Cmyk, >= 4) => ColorSpace.DeviceCmyk,
        (JpxColorSpace.Lab, _) => new LabColorSpace(whitePoint: [0.9642, 1, 0.8249], image.LabRange), // D50
        _ => ColorSpace.DeviceRgb,
    };

    private static void ApplyColorKeyMask(byte[] rgba, ReadOnlySpan<JpxChannel> channels, PdfArray colorKey)
    {
        var ranges = colorKey.ToDoubleArray();
        for (int i = 0; i < rgba.Length / 4; i++)
        {
            bool masked = true;
            for (int c = 0; c < channels.Length && masked; c++)
            {
                int sample = channels[c].Samples[i];
                masked = sample >= ranges[2 * c] && sample <= ranges[2 * c + 1];
            }
            if (masked) rgba[i * 4 + 3] = 0;
        }
    }

    /// <summary>Undoes the blending of the colors with a matte color.</summary>
    private static void RemoveMatte(byte[] rgba, RgbColor matte)
    {
        for (int i = 0; i < rgba.Length; i += 4) RemoveMatte(rgba.AsSpan(i, 4), matte.R * 255.0, matte.G * 255.0, matte.B * 255.0);
    }

    private static void RemoveMatte(Span<byte> pixel, double r, double g, double b)
    {
        if (pixel[3] is 0 or 255) return;
        double alpha = pixel[3] / 255.0;
        pixel[0] = (byte)Math.Clamp((pixel[0] - r) / alpha + r, 0, 255);
        pixel[1] = (byte)Math.Clamp((pixel[1] - g) / alpha + g, 0, 255);
        pixel[2] = (byte)Math.Clamp((pixel[2] - b) / alpha + b, 0, 255);
    }

    // ------------------------------------------------------------------ samples and masks

    /// <summary>Applies a soft mask or explicit mask given as a separate image; returns false if there is none.</summary>
    private static bool ApplyMaskStreams(byte[] rgba, int width, int height, PdfDictionary dict, PdfDictionary? resources)
    {
        if (dict.Get(PdfName.SMask) is PdfStream smask) ApplySoftMask(rgba, width, height, smask, resources);
        else if (dict.Get(PdfName.Mask) is PdfStream explicitMask) ApplyExplicitMask(rgba, width, height, explicitMask);
        else return false;
        return true;
    }

    private static ImageData CreatePlaceholder(int width, int height, bool mask)
    {
        width = Math.Clamp(width, 1, 64);
        height = Math.Clamp(height, 1, 64);
        if (mask) return new ImageData(width, height, new byte[width * height], true);
        var px = new byte[width * height * 4];
        for (int i = 0; i < px.Length; i += 4)
        {
            px[i] = px[i + 1] = px[i + 2] = 0xE0;
            px[i + 3] = 255;
        }
        return new ImageData(width, height, px, false) { IsOpaque = true };
    }

    /// <summary>1-bit image mask to coverage bytes (255 = paint).</summary>
    private static byte[] UnpackMask(byte[] data, int width, int height, int paintValue)
    {
        var mask = new byte[width * height];
        int rowBytes = (width + 7) >> 3;
        for (int y = 0; y < height; y++)
        {
            int rowStart = y * rowBytes;
            for (int x = 0; x < width; x++)
            {
                int idx = rowStart + (x >> 3);
                int bit = idx < data.Length ? (data[idx] >> (7 - (x & 7))) & 1 : 1 - paintValue;
                mask[y * width + x] = bit == paintValue ? (byte)255 : (byte)0;
            }
        }
        return mask;
    }

    /// <summary>
    /// Unpacks samples of any depth into 8-bit values in the color space's "default decode" domain
    /// (0..255 representing the default range; palette indices for Indexed spaces).
    /// </summary>
    private static byte[] ToSamples8(byte[] data, int width, int height, int n, int bpc, double[] decode, double[] defaultDecode, bool indexed)
    {
        long total = (long)width * height * n;
        var output = new byte[total];
        int maxSample = (1 << Math.Min(bpc, 16)) - 1;
        bool isDefault = true;
        for (int i = 0; i < n * 2; i++)
            if (Math.Abs(decode[i] - defaultDecode[i]) > 1e-9) isDefault = false;

        if (bpc == 8 && isDefault)
        {
            Array.Copy(data, output, Math.Min(data.Length, output.Length));
            return output;
        }

        // Per-component lookup from raw sample value to 8-bit default-domain value.
        int lutSize = bpc == 16 ? 0 : maxSample + 1;
        byte[][]? luts = lutSize > 0 ? new byte[n][] : null;
        byte Map(int c, int sample)
        {
            double v = decode[2 * c] + sample * (decode[2 * c + 1] - decode[2 * c]) / maxSample;
            if (indexed) return (byte)Math.Clamp((int)Math.Round(v), 0, 255);
            double lo = defaultDecode[2 * c], hi = defaultDecode[2 * c + 1];
            double t = hi == lo ? 0 : (v - lo) / (hi - lo);
            return ColorSpace.ToByte(t);
        }
        if (luts is not null)
        {
            for (int c = 0; c < n; c++)
            {
                luts[c] = new byte[lutSize];
                for (int s = 0; s < lutSize; s++) luts[c][s] = Map(c, s);
            }
        }

        int rowBits = width * n * bpc;
        int rowBytes = (rowBits + 7) >> 3;
        long o = 0;
        for (int y = 0; y < height; y++)
        {
            long bitPos = (long)y * rowBytes * 8;
            for (int x = 0; x < width; x++)
            {
                for (int c = 0; c < n; c++)
                {
                    int sample;
                    long byteIdx = bitPos >> 3;
                    switch (bpc)
                    {
                        case 8:
                            sample = byteIdx < data.Length ? data[byteIdx] : 0;
                            break;
                        case 16:
                            sample = byteIdx + 1 < data.Length ? (data[byteIdx] << 8) | data[byteIdx + 1] : 0;
                            break;
                        default:
                            int shift = 8 - bpc - (int)(bitPos & 7);
                            sample = byteIdx < data.Length ? (data[byteIdx] >> shift) & maxSample : 0;
                            break;
                    }
                    bitPos += bpc;
                    output[o++] = luts is not null ? luts[c][sample] : Map(c, sample);
                }
            }
        }
        return output;
    }

    private static void ApplySoftMask(byte[] rgba, int width, int height, PdfStream smaskStream, PdfDictionary? resources)
    {
        ImageData? smask;
        try
        {
            smask = DecodeCore(smaskStream, resources, forceMask: false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return;
        }
        if (smask is null || smask.IsAlphaMask) return;
        double[]? matte = smaskStream.Dictionary.GetArray(PdfName.Matte)?.ToDoubleArray();
        for (int y = 0; y < height; y++)
        {
            int sy = (int)((long)y * smask.Height / height);
            for (int x = 0; x < width; x++)
            {
                int sx = (int)((long)x * smask.Width / width);
                byte alpha = smask.Pixels[(sy * smask.Width + sx) * 4]; // gray value
                int d = (y * width + x) * 4;
                rgba[d + 3] = alpha;
                if (matte is { Length: >= 3 })
                    RemoveMatte(rgba.AsSpan(d, 4), Math.Clamp(matte[0], 0, 1) * 255, Math.Clamp(matte[1], 0, 1) * 255, Math.Clamp(matte[2], 0, 1) * 255);
            }
        }
    }

    private static void ApplyExplicitMask(byte[] rgba, int width, int height, PdfStream maskStream)
    {
        ImageData? mask;
        try
        {
            mask = DecodeCore(maskStream, null, forceMask: true);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return;
        }
        if (mask is null) return;
        for (int y = 0; y < height; y++)
        {
            int my = (int)((long)y * mask.Height / height);
            for (int x = 0; x < width; x++)
            {
                int mx = (int)((long)x * mask.Width / width);
                rgba[(y * width + x) * 4 + 3] = mask.Pixels[my * mask.Width + mx];
            }
        }
    }

    private static void ApplyColorKeyMask(byte[] rgba, byte[] data, int width, int height, int n, int bpc, PdfArray colorKey)
    {
        var ranges = colorKey.ToDoubleArray();
        int maxSample = (1 << bpc) - 1;
        int rowBytes = (width * n * bpc + 7) >> 3;
        for (int y = 0; y < height; y++)
        {
            long bitPos = (long)y * rowBytes * 8;
            for (int x = 0; x < width; x++)
            {
                bool masked = true;
                for (int c = 0; c < n; c++)
                {
                    long byteIdx = bitPos >> 3;
                    int sample = bpc switch
                    {
                        8 => byteIdx < data.Length ? data[byteIdx] : 0,
                        16 => byteIdx + 1 < data.Length ? (data[byteIdx] << 8) | data[byteIdx + 1] : 0,
                        _ => byteIdx < data.Length ? (data[byteIdx] >> (8 - bpc - (int)(bitPos & 7))) & maxSample : 0,
                    };
                    bitPos += bpc;
                    if (sample < ranges[2 * c] || sample > ranges[2 * c + 1]) masked = false;
                }
                if (masked) rgba[(y * width + x) * 4 + 3] = 0;
            }
        }
    }
}

/// <summary>Size-bounded LRU cache of decoded images, shared by all pages of a document.</summary>
internal sealed class ImageCache(long budgetBytes)
{
    private readonly LinkedList<(PdfStream Key, ImageData Value)> _lru = new();
    private readonly Dictionary<PdfStream, LinkedListNode<(PdfStream Key, ImageData Value)>> _map = new(ReferenceEqualityComparer.Instance);
    private readonly object _sync = new();
    private long _size;

    public ImageData? Get(PdfStream key)
    {
        lock (_sync)
        {
            if (!_map.TryGetValue(key, out var node)) return null;
            _lru.Remove(node);
            _lru.AddFirst(node);
            return node.Value.Value;
        }
    }

    public void Add(PdfStream key, ImageData value)
    {
        long size = value.Pixels.LongLength;
        if (size > budgetBytes / 2) return;
        lock (_sync)
        {
            if (_map.ContainsKey(key)) return;
            _map[key] = _lru.AddFirst((key, value));
            _size += size;
            while (_size > budgetBytes && _lru.Last is { } last)
            {
                _lru.RemoveLast();
                _map.Remove(last.Value.Key);
                _size -= last.Value.Value.Pixels.LongLength;
            }
        }
    }

    public void Clear()
    {
        lock (_sync)
        {
            _lru.Clear();
            _map.Clear();
            _size = 0;
        }
    }
}
