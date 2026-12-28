using System.Runtime.CompilerServices;
using PdfViewer.Core.Objects;
using PdfViewer.Core.Parsing;
using PdfViewer.Core.Rendering;

namespace PdfViewer.Core.Graphics;

/// <summary>PDF color space (ISO 32000-1, 8.6). Converts colors to sRGB like pdf.js.</summary>
public abstract class ColorSpace
{
    private static readonly ConditionalWeakTable<PdfObject, ColorSpace> s_cache = new();

    public static readonly ColorSpace DeviceGray = new DeviceGrayColorSpace();
    public static readonly ColorSpace DeviceRgb = new DeviceRgbColorSpace();
    public static readonly ColorSpace DeviceCmyk = new DeviceCmykColorSpace();

    public abstract int ComponentCount { get; }
    public abstract string Name { get; }

    /// <summary>Converts components (in the natural range of the space) to sRGB.</summary>
    public abstract RgbColor ToRgb(ReadOnlySpan<double> components);

    /// <summary>Initial color when the color space is selected (ISO 32000-1, table 74).</summary>
    public virtual void GetInitialColor(Span<double> components) => components.Clear();

    /// <summary>Default /Decode array for images.</summary>
    public virtual double[] GetDefaultDecode(int bitsPerComponent)
    {
        var d = new double[ComponentCount * 2];
        for (int i = 0; i < ComponentCount; i++) d[2 * i + 1] = 1;
        return d;
    }

    /// <summary>
    /// Converts <paramref name="count"/> pixels of 8-bit samples (default decode, i.e. 0..255 maps to 0..1 or the
    /// index range) to RGBA. Subclasses provide fast paths; the default caches per-pixel conversions.
    /// </summary>
    public virtual void ConvertSamples8(ReadOnlySpan<byte> samples, Span<byte> rgba, int count)
    {
        int n = ComponentCount;
        Span<double> comps = stackalloc double[Math.Max(1, n)];
        var cache = new Dictionary<long, int>();
        bool canCache = n <= 7;
        for (int i = 0, s = 0, d = 0; i < count; i++, s += n, d += 4)
        {
            long key = 0;
            if (canCache)
            {
                for (int c = 0; c < n; c++) key = (key << 8) | samples[s + c];
                if (cache.TryGetValue(key, out int packed))
                {
                    rgba[d] = (byte)packed;
                    rgba[d + 1] = (byte)(packed >> 8);
                    rgba[d + 2] = (byte)(packed >> 16);
                    rgba[d + 3] = 255;
                    continue;
                }
            }
            for (int c = 0; c < n; c++) comps[c] = SampleToComponent(samples[s + c], c);
            var rgb = ToRgb(comps);
            rgba[d] = rgb.R8;
            rgba[d + 1] = rgb.G8;
            rgba[d + 2] = rgb.B8;
            rgba[d + 3] = 255;
            if (canCache && cache.Count < 65536) cache[key] = rgb.R8 | (rgb.G8 << 8) | (rgb.B8 << 16);
        }
    }

    /// <summary>Maps an 8-bit sample with the default decode to the component's natural range.</summary>
    protected virtual double SampleToComponent(byte sample, int component) => sample / 255.0;

    public override string ToString() => Name;

    public static ColorSpace FromName(string name) => name switch
    {
        "DeviceGray" or "G" or "CalGray" => DeviceGray,
        "DeviceRGB" or "RGB" or "CalRGB" => DeviceRgb,
        "DeviceCMYK" or "CMYK" => DeviceCmyk,
        "Pattern" => new PatternColorSpace(null),
        _ => throw new PdfFormatException("Unknown color space " + name),
    };

    /// <summary>Parses a color space object, resolving resource names through <paramref name="resources"/>.</summary>
    public static ColorSpace Parse(PdfObject? obj, PdfDictionary? resources, int depth = 0)
    {
        if (depth > 8) throw new PdfFormatException("Color space nesting too deep");
        switch (obj)
        {
            case PdfName name:
                switch (name.Value)
                {
                    case "DeviceGray" or "G":
                        return DeviceGray;
                    case "DeviceRGB" or "RGB":
                        return DeviceRgb;
                    case "DeviceCMYK" or "CMYK":
                        return DeviceCmyk;
                    case "Pattern":
                        return new PatternColorSpace(null);
                }
                var res = resources?.GetDictionary(PdfName.ColorSpace)?.Get(name);
                if (res is not null) return Parse(res, resources, depth + 1);
                return FromName(name.Value);
            case PdfArray array when array.Count > 0:
                if (s_cache.TryGetValue(array, out var cached)) return cached;
                var cs = ParseArray(array, resources, depth);
                s_cache.AddOrUpdate(array, cs);
                return cs;
            default:
                throw new PdfFormatException("Invalid color space");
        }
    }

    private static ColorSpace ParseArray(PdfArray array, PdfDictionary? resources, int depth)
    {
        var family = (array[0] as PdfName)?.Value;
        switch (family)
        {
            case "DeviceGray" or "G":
                return DeviceGray;
            case "DeviceRGB" or "RGB":
                return DeviceRgb;
            case "DeviceCMYK" or "CMYK":
                return DeviceCmyk;
            case "CalGray":
            {
                var d = array.Count > 1 ? array[1] as PdfDictionary : null;
                return new CalGrayColorSpace(d);
            }
            case "CalRGB":
                return new CalRgbColorSpace(array.Count > 1 ? array[1] as PdfDictionary : null);
            case "Lab":
                return new LabColorSpace(array.Count > 1 ? array[1] as PdfDictionary : null);
            case "ICCBased":
            {
                var stream = array.Count > 1 ? array[1] as PdfStream : null;
                var dict = stream?.Dictionary;
                int n = dict?.GetInt(PdfName.N) ?? 0;
                if (dict?.Get(PdfName.Alternate) is { } alt)
                {
                    try
                    {
                        var altCs = Parse(alt, resources, depth + 1);
                        if (altCs.ComponentCount == n || n == 0) return altCs;
                    }
                    catch (PdfFormatException)
                    {
                    }
                }
                return n switch
                {
                    1 => DeviceGray,
                    4 => DeviceCmyk,
                    _ => DeviceRgb,
                };
            }
            case "Indexed" or "I":
            {
                if (array.Count < 4) throw new PdfFormatException("Invalid Indexed color space");
                var baseCs = Parse(array[1], resources, depth + 1);
                int hival = Math.Clamp(array.GetInt(2), 0, 255);
                byte[] lookup = array[3] switch
                {
                    PdfString s => s.Bytes,
                    PdfStream st => st.GetData(),
                    _ => [],
                };
                return new IndexedColorSpace(baseCs, hival, lookup);
            }
            case "Separation":
            {
                if (array.Count < 4) throw new PdfFormatException("Invalid Separation color space");
                var colorant = (array[1] as PdfName)?.Value ?? "";
                var alt = Parse(array[2], resources, depth + 1);
                var fn = PdfFunction.Parse(array[3]);
                return new AlternateColorSpace("Separation", 1, alt, fn, colorant == "None");
            }
            case "DeviceN":
            {
                if (array.Count < 4) throw new PdfFormatException("Invalid DeviceN color space");
                int n = (array[1] as PdfArray)?.Count ?? 1;
                var alt = Parse(array[2], resources, depth + 1);
                var fn = PdfFunction.Parse(array[3]);
                return new AlternateColorSpace("DeviceN", n, alt, fn, false);
            }
            case "Pattern":
                return new PatternColorSpace(array.Count > 1 ? Parse(array[1], resources, depth + 1) : null);
            default:
                throw new PdfFormatException("Unknown color space family " + family);
        }
    }

    internal static byte ToByte(double v) => v <= 0 ? (byte)0 : v >= 1 ? (byte)255 : (byte)(v * 255 + 0.5);
}

public sealed class DeviceGrayColorSpace : ColorSpace
{
    public override int ComponentCount => 1;
    public override string Name => "DeviceGray";

    public override RgbColor ToRgb(ReadOnlySpan<double> c)
    {
        float g = (float)Math.Clamp(c.Length > 0 ? c[0] : 0, 0, 1);
        return new RgbColor(g, g, g);
    }

    public override void ConvertSamples8(ReadOnlySpan<byte> samples, Span<byte> rgba, int count)
    {
        for (int i = 0, d = 0; i < count; i++, d += 4)
        {
            byte g = samples[i];
            rgba[d] = rgba[d + 1] = rgba[d + 2] = g;
            rgba[d + 3] = 255;
        }
    }
}

public sealed class DeviceRgbColorSpace : ColorSpace
{
    public override int ComponentCount => 3;
    public override string Name => "DeviceRGB";

    public override RgbColor ToRgb(ReadOnlySpan<double> c) =>
        new((float)Math.Clamp(c[0], 0, 1), (float)Math.Clamp(c.Length > 1 ? c[1] : 0, 0, 1), (float)Math.Clamp(c.Length > 2 ? c[2] : 0, 0, 1));

    public override void ConvertSamples8(ReadOnlySpan<byte> samples, Span<byte> rgba, int count)
    {
        for (int i = 0, s = 0, d = 0; i < count; i++, s += 3, d += 4)
        {
            rgba[d] = samples[s];
            rgba[d + 1] = samples[s + 1];
            rgba[d + 2] = samples[s + 2];
            rgba[d + 3] = 255;
        }
    }
}

/// <summary>DeviceCMYK with the polynomial approximation used by pdf.js (derived from the US Web Coated SWOP profile).</summary>
public sealed class DeviceCmykColorSpace : ColorSpace
{
    public override int ComponentCount => 4;
    public override string Name => "DeviceCMYK";

    public override void GetInitialColor(Span<double> components)
    {
        components.Clear();
        if (components.Length > 3) components[3] = 1;
    }

    public static (double R, double G, double B) Convert(double c, double m, double y, double k)
    {
        double r = 255 + c * (-4.387332384609988 * c + 54.48615194189176 * m + 18.82290502165302 * y + 212.25662451639585 * k + -285.2331026137004) +
                   m * (1.7149763477362134 * m - 5.6096736904047315 * y + -17.873870861415444 * k - 5.497006427196366) +
                   y * (-2.5217340131683033 * y - 21.248923337353073 * k + 17.5119270841813) + k * (-21.86122147463605 * k - 189.48180835922747);
        double g = 255 + c * (8.841041422036149 * c + 60.118027045597366 * m + 6.871425592049007 * y + 31.159100130055922 * k + -79.2970844816548) +
                   m * (-15.310361306967817 * m + 17.575251261109482 * y + 131.35250912493976 * k - 190.9453302588951) +
                   y * (4.444339102852739 * y + 9.8632861493405 * k - 24.86741582555878) + k * (-20.737325471181034 * k - 187.80453709719578);
        double b = 255 + c * (0.8842522430003296 * c + 8.078677503112928 * m + 30.89978309703729 * y - 0.23883238689178934 * k + -14.183576799673286) +
                   m * (10.49593273432072 * m + 63.02378494754052 * y + 50.606957656360734 * k - 112.23884253719248) +
                   y * (0.03296041114873217 * y + 115.60384449646641 * k + -193.58209356861505) + k * (-22.33816807309886 * k - 180.12613974708367);
        return (Math.Clamp(r, 0, 255), Math.Clamp(g, 0, 255), Math.Clamp(b, 0, 255));
    }

    public override RgbColor ToRgb(ReadOnlySpan<double> c)
    {
        var (r, g, b) = Convert(Math.Clamp(c[0], 0, 1), Math.Clamp(c[1], 0, 1), Math.Clamp(c[2], 0, 1), Math.Clamp(c[3], 0, 1));
        return new RgbColor((float)(r / 255), (float)(g / 255), (float)(b / 255));
    }

    public override void ConvertSamples8(ReadOnlySpan<byte> samples, Span<byte> rgba, int count)
    {
        const double s = 1.0 / 255;
        var cache = new Dictionary<uint, int>();
        for (int i = 0, si = 0, d = 0; i < count; i++, si += 4, d += 4)
        {
            uint key = (uint)(samples[si] << 24 | samples[si + 1] << 16 | samples[si + 2] << 8 | samples[si + 3]);
            if (!cache.TryGetValue(key, out int packed))
            {
                var (r, g, b) = Convert(samples[si] * s, samples[si + 1] * s, samples[si + 2] * s, samples[si + 3] * s);
                packed = (int)(r + 0.5) | ((int)(g + 0.5) << 8) | ((int)(b + 0.5) << 16);
                if (cache.Count < 100_000) cache[key] = packed;
            }
            rgba[d] = (byte)packed;
            rgba[d + 1] = (byte)(packed >> 8);
            rgba[d + 2] = (byte)(packed >> 16);
            rgba[d + 3] = 255;
        }
    }
}

public sealed class CalGrayColorSpace : ColorSpace
{
    private readonly double _yw, _g;

    public CalGrayColorSpace(PdfDictionary? dict)
    {
        _yw = dict?.GetArray(PdfName.WhitePoint) is { Count: 3 } wp ? wp.GetNumber(1, 1) : 1;
        _g = Math.Max(1, dict?.GetNumber(PdfName.Gamma, 1) ?? 1);
    }

    public override int ComponentCount => 1;
    public override string Name => "CalGray";

    public override RgbColor ToRgb(ReadOnlySpan<double> c)
    {
        double a = Math.Clamp(c[0], 0, 1);
        double l = _yw * Math.Pow(a, _g);
        float v = (float)(Math.Max(295.8 * Math.Cbrt(l) - 40.8, 0) / 255);
        v = Math.Min(v, 1);
        return new RgbColor(v, v, v);
    }
}

/// <summary>CalRGB: gamma + matrix to XYZ, Bradford adaptation to D65, then sRGB (as pdf.js, without black point compensation).</summary>
public sealed class CalRgbColorSpace : ColorSpace
{
    private static readonly double[] Bradford = [0.8951, 0.2664, -0.1614, -0.7502, 1.7135, 0.0367, 0.0389, -0.0685, 1.0296];
    private static readonly double[] BradfordInverse = [0.9869929, -0.1470543, 0.1599627, 0.4323053, 0.5183603, 0.0492912, -0.0085287, 0.0400428, 0.9684867];
    private static readonly double[] XyzToSrgb = [3.2404542, -1.5371385, -0.4985314, -0.9692660, 1.8760108, 0.0415560, 0.0556434, -0.2040259, 1.0572252];
    private static readonly double[] D65 = [0.95047, 1.0, 1.08883];

    private readonly double[] _white;
    private readonly double[] _gamma;
    private readonly double[] _matrix;

    public CalRgbColorSpace(PdfDictionary? dict)
    {
        _white = dict?.GetArray(PdfName.WhitePoint)?.ToDoubleArray() is { Length: 3 } w ? w : [0.9505, 1, 1.089];
        _gamma = dict?.GetArray(PdfName.Gamma)?.ToDoubleArray() is { Length: 3 } g ? g : [1, 1, 1];
        _matrix = dict?.GetArray(PdfName.Matrix)?.ToDoubleArray() is { Length: 9 } m ? m : [1, 0, 0, 0, 1, 0, 0, 0, 1];
    }

    public override int ComponentCount => 3;
    public override string Name => "CalRGB";

    private static void Mul(double[] m, Span<double> v)
    {
        double a = m[0] * v[0] + m[1] * v[1] + m[2] * v[2];
        double b = m[3] * v[0] + m[4] * v[1] + m[5] * v[2];
        double c = m[6] * v[0] + m[7] * v[1] + m[8] * v[2];
        v[0] = a;
        v[1] = b;
        v[2] = c;
    }

    private static double SrgbTransfer(double c) =>
        c <= 0.0031308 ? Math.Clamp(12.92 * c, 0, 1) : c >= 0.99554525 ? 1 : Math.Clamp((1 + 0.055) * Math.Pow(c, 1 / 2.4) - 0.055, 0, 1);

    public override RgbColor ToRgb(ReadOnlySpan<double> c)
    {
        double ag = Math.Pow(Math.Clamp(c[0], 0, 1), _gamma[0]);
        double bg = Math.Pow(Math.Clamp(c[1], 0, 1), _gamma[1]);
        double cg = Math.Pow(Math.Clamp(c[2], 0, 1), _gamma[2]);
        Span<double> xyz =
        [
            _matrix[0] * ag + _matrix[3] * bg + _matrix[6] * cg,
            _matrix[1] * ag + _matrix[4] * bg + _matrix[7] * cg,
            _matrix[2] * ag + _matrix[5] * bg + _matrix[8] * cg,
        ];
        // Bradford chromatic adaptation from the source white point to D65.
        Span<double> srcLms = [_white[0], _white[1], _white[2]];
        Span<double> dstLms = [D65[0], D65[1], D65[2]];
        Mul(Bradford, srcLms);
        Mul(Bradford, dstLms);
        Mul(Bradford, xyz);
        for (int i = 0; i < 3; i++) xyz[i] *= srcLms[i] == 0 ? 1 : dstLms[i] / srcLms[i];
        Mul(BradfordInverse, xyz);
        Mul(XyzToSrgb, xyz);
        return new RgbColor((float)SrgbTransfer(xyz[0]), (float)SrgbTransfer(xyz[1]), (float)SrgbTransfer(xyz[2]));
    }
}

public sealed class LabColorSpace : ColorSpace
{
    private readonly double _xw, _yw, _zw, _amin, _amax, _bmin, _bmax;

    public LabColorSpace(PdfDictionary? dict)
    {
        var wp = dict?.GetArray(PdfName.WhitePoint)?.ToDoubleArray() ?? [0.9505, 1, 1.089];
        (_xw, _yw, _zw) = wp.Length >= 3 ? (wp[0], wp[1], wp[2]) : (0.9505, 1.0, 1.089);
        var range = dict?.GetArray(PdfName.Range)?.ToDoubleArray() ?? [-100, 100, -100, 100];
        if (range.Length < 4 || range[0] > range[1] || range[2] > range[3]) range = [-100, 100, -100, 100];
        (_amin, _amax, _bmin, _bmax) = (range[0], range[1], range[2], range[3]);
    }

    internal LabColorSpace(double[] whitePoint, double[] range)
    {
        (_xw, _yw, _zw) = (whitePoint[0], whitePoint[1], whitePoint[2]);
        (_amin, _amax, _bmin, _bmax) = (range[0], range[1], range[2], range[3]);
    }

    public override int ComponentCount => 3;
    public override string Name => "Lab";

    public override double[] GetDefaultDecode(int bpc) => [0, 100, _amin, _amax, _bmin, _bmax];

    protected override double SampleToComponent(byte sample, int component) => component switch
    {
        0 => sample * 100.0 / 255,
        1 => _amin + sample * (_amax - _amin) / 255,
        _ => _bmin + sample * (_bmax - _bmin) / 255,
    };

    private static double G(double x) => x >= 6.0 / 29 ? x * x * x : 108.0 / 841 * (x - 4.0 / 29);

    public override RgbColor ToRgb(ReadOnlySpan<double> c)
    {
        double ls = c[0], a = Math.Clamp(c[1], _amin, _amax), b = Math.Clamp(c[2], _bmin, _bmax);
        double m = (ls + 16) / 116, l = m + a / 500, n = m - b / 200;
        double x = _xw * G(l), y = _yw * G(m), z = _zw * G(n);
        double r, g, bl;
        if (_zw < 1)
        {
            r = x * 3.1339 + y * -1.617 + z * -0.4906;
            g = x * -0.9785 + y * 1.916 + z * 0.0333;
            bl = x * 0.072 + y * -0.229 + z * 1.4057;
        }
        else
        {
            r = x * 3.2406 + y * -1.5372 + z * -0.4986;
            g = x * -0.9689 + y * 1.8758 + z * 0.0415;
            bl = x * 0.0557 + y * -0.204 + z * 1.057;
        }
        return new RgbColor((float)Math.Clamp(Math.Sqrt(Math.Max(r, 0)), 0, 1), (float)Math.Clamp(Math.Sqrt(Math.Max(g, 0)), 0, 1),
            (float)Math.Clamp(Math.Sqrt(Math.Max(bl, 0)), 0, 1));
    }
}

public sealed class IndexedColorSpace : ColorSpace
{
    private readonly RgbColor[] _palette;
    private readonly byte[] _paletteBytes;

    public IndexedColorSpace(ColorSpace baseSpace, int hival, byte[] lookup)
    {
        BaseSpace = baseSpace;
        HiVal = hival;
        int n = baseSpace.ComponentCount;
        _palette = new RgbColor[hival + 1];
        _paletteBytes = new byte[(hival + 1) * 3];
        Span<double> comps = stackalloc double[n];
        var baseDecode = baseSpace.GetDefaultDecode(8);
        for (int i = 0; i <= hival; i++)
        {
            for (int c = 0; c < n; c++)
            {
                int idx = i * n + c;
                double v = idx < lookup.Length ? lookup[idx] / 255.0 : 0;
                comps[c] = baseDecode[2 * c] + v * (baseDecode[2 * c + 1] - baseDecode[2 * c]);
            }
            var rgb = baseSpace.ToRgb(comps);
            _palette[i] = rgb;
            _paletteBytes[i * 3] = rgb.R8;
            _paletteBytes[i * 3 + 1] = rgb.G8;
            _paletteBytes[i * 3 + 2] = rgb.B8;
        }
    }

    public ColorSpace BaseSpace { get; }
    public int HiVal { get; }
    public override int ComponentCount => 1;
    public override string Name => "Indexed";

    public override double[] GetDefaultDecode(int bpc) => [0, (1 << bpc) - 1];

    public override RgbColor ToRgb(ReadOnlySpan<double> c) => _palette[Math.Clamp((int)Math.Round(c[0]), 0, HiVal)];

    protected override double SampleToComponent(byte sample, int component) => sample;

    public override void ConvertSamples8(ReadOnlySpan<byte> samples, Span<byte> rgba, int count)
    {
        for (int i = 0, d = 0; i < count; i++, d += 4)
        {
            int idx = Math.Min(samples[i], HiVal) * 3;
            rgba[d] = _paletteBytes[idx];
            rgba[d + 1] = _paletteBytes[idx + 1];
            rgba[d + 2] = _paletteBytes[idx + 2];
            rgba[d + 3] = 255;
        }
    }
}

/// <summary>Separation / DeviceN: tint transform into an alternate space.</summary>
public sealed class AlternateColorSpace : ColorSpace
{
    private readonly ColorSpace _alternate;
    private readonly PdfFunction _tintTransform;
    private readonly int _n;
    private readonly string _name;
    private readonly Dictionary<long, RgbColor> _cache = [];
    private readonly object _sync = new();

    public AlternateColorSpace(string name, int n, ColorSpace alternate, PdfFunction tintTransform, bool isNone)
    {
        _name = name;
        _n = Math.Max(1, n);
        _alternate = alternate;
        _tintTransform = tintTransform;
        IsNone = isNone;
    }

    /// <summary>The "None" colorant never marks the page.</summary>
    public bool IsNone { get; }

    public override int ComponentCount => _n;
    public override string Name => _name;

    public override void GetInitialColor(Span<double> components) => components.Fill(1);

    public override RgbColor ToRgb(ReadOnlySpan<double> c)
    {
        long key = 0;
        bool cacheable = _n <= 4;
        if (cacheable)
        {
            for (int i = 0; i < _n; i++) key = (key << 16) | (ushort)(Math.Clamp(i < c.Length ? c[i] : 0, 0, 1) * 65535);
            lock (_sync)
                if (_cache.TryGetValue(key, out var hit)) return hit;
        }
        Span<double> output = stackalloc double[Math.Max(_alternate.ComponentCount, Math.Max(_tintTransform.OutputCount, 4))];
        output.Clear();
        try
        {
            _tintTransform.Evaluate(c, output);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            output.Clear();
        }
        var rgb = _alternate.ToRgb(output[.._alternate.ComponentCount]);
        if (cacheable)
        {
            lock (_sync)
                if (_cache.Count < 65536) _cache[key] = rgb;
        }
        return rgb;
    }
}

/// <summary>Pattern color space; the optional base space describes the color of uncolored tiling patterns.</summary>
public sealed class PatternColorSpace(ColorSpace? baseSpace) : ColorSpace
{
    public ColorSpace? BaseSpace { get; } = baseSpace;
    public override int ComponentCount => BaseSpace?.ComponentCount ?? 0;
    public override string Name => "Pattern";
    public override RgbColor ToRgb(ReadOnlySpan<double> components) => BaseSpace?.ToRgb(components) ?? RgbColor.Black;
}
