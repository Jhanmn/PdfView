using PdfViewer.Core.Filters;
using PdfViewer.Core.Objects;
using PdfViewer.Core.Rendering;

namespace PdfViewer.Core.Graphics;

/// <summary>Decodes image XObjects and inline images to RGBA / alpha masks (ISO 32000-1, 8.9).</summary>
internal static class ImageDecoder
{
    private const long MaxPixels = 120_000_000;

    public static ImageData? Decode(PdfStream stream, PdfDictionary? resources, bool forceMask = false)
    {
        var dict = stream.Dictionary;
        bool imageMask = forceMask || dict.Get(PdfName.ImageMask, PdfName.IM) is PdfBoolean { Value: true };
        int width = dict.Get(PdfName.Width, PdfName.W).AsInt();
        int height = dict.Get(PdfName.Height, PdfName.H).AsInt();
        bool interpolate = dict.Get(PdfName.Interpolate, PdfName.I) is PdfBoolean { Value: true };

        var data = StreamDecoder.Decode(stream, stopAtImageFilter: true, out var imageFilter, out var imageParms);
        int bpc = imageMask ? 1 : dict.Get(PdfName.BitsPerComponent, PdfName.BPC).AsInt(8);
        ColorSpace? cs = null;
        int jpegComponents = 0;

        switch (imageFilter)
        {
            case "DCTDecode":
                data = JpegDecoder.DecodeComponents(data, imageParms, dict, out int jw, out int jh, out jpegComponents);
                if (jw > 0 && jh > 0)
                {
                    width = jw;
                    height = jh;
                }
                bpc = 8;
                break;
            case "JPXDecode":
            case "JBIG2Decode":
                return CreatePlaceholder(width, height, imageMask);
        }

        if (width <= 0 || height <= 0 || (long)width * height > MaxPixels) return null;
        if (bpc is not (1 or 2 or 4 or 8 or 16)) bpc = 8;

        if (imageMask)
        {
            bool invert = dict.Get(PdfName.Decode, PdfName.D) is PdfArray { Count: >= 2 } d && d.GetNumber(0) > d.GetNumber(1);
            var mask = UnpackMask(data, width, height, paintValue: invert ? 1 : 0);
            return new ImageData(width, height, mask, isAlphaMask: true) { Interpolate = interpolate };
        }

        var csObj = dict.Get(PdfName.ColorSpace, PdfName.CS);
        if (csObj is not null)
        {
            try
            {
                cs = ColorSpace.Parse(csObj, resources);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                cs = null;
            }
        }
        if (jpegComponents > 0 && (cs is null || (cs.ComponentCount != jpegComponents && cs is not IndexedColorSpace)))
            cs = jpegComponents switch { 1 => ColorSpace.DeviceGray, 4 => ColorSpace.DeviceCmyk, _ => ColorSpace.DeviceRgb };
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

        bool opaque = true;
        if (dict.Get(PdfName.SMask) is PdfStream smask)
        {
            ApplySoftMask(rgba, width, height, smask, resources);
            opaque = false;
        }
        else if (dict.Get(PdfName.Mask) is PdfStream explicitMask)
        {
            ApplyExplicitMask(rgba, width, height, explicitMask);
            opaque = false;
        }
        else if (dict.Get(PdfName.Mask) is PdfArray colorKey && colorKey.Count >= 2 * n)
        {
            ApplyColorKeyMask(rgba, data, width, height, n, bpc, colorKey);
            opaque = false;
        }
        return new ImageData(width, height, rgba, isAlphaMask: false) { Interpolate = interpolate, IsOpaque = opaque };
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
            smask = Decode(smaskStream, resources);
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
                if (matte is { Length: >= 3 } && alpha > 0 && alpha < 255)
                {
                    double a = alpha / 255.0;
                    for (int c = 0; c < 3; c++)
                    {
                        double m = Math.Clamp(matte[c], 0, 1) * 255;
                        rgba[d + c] = (byte)Math.Clamp((rgba[d + c] - m) / a + m, 0, 255);
                    }
                }
            }
        }
    }

    private static void ApplyExplicitMask(byte[] rgba, int width, int height, PdfStream maskStream)
    {
        ImageData? mask;
        try
        {
            mask = Decode(maskStream, null, forceMask: true);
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
