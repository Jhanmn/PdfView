using PdfViewer.Core.Objects;
using PdfViewer.Core.Parsing;
using PdfViewer.Core.Rendering;

namespace PdfViewer.Core.Graphics;

/// <summary>Builds device paints from shading dictionaries (port of pdf.js core/pattern.js).</summary>
internal static class ShadingFactory
{
    public static ShadingPaint? Create(PdfObject shadingObj, PdfDictionary? resources, Matrix shadingToDevice, bool forPattern, double alpha)
    {
        var dict = shadingObj.AsDictionary();
        if (dict is null) return null;
        int type = dict.GetInt(PdfName.ShadingType);
        var cs = ColorSpace.Parse(dict.Get(PdfName.ColorSpace, PdfName.CS), resources);
        var bbox = PdfRect.FromArray(dict.GetArray(PdfName.BBox));
        RgbColor? background = null;
        if (forPattern && dict.GetArray(PdfName.Background) is { } bg && bg.Count >= cs.ComponentCount)
            background = cs.ToRgb(bg.ToDoubleArray());

        switch (type)
        {
            case 2:
            case 3:
                return CreateAxialRadial(dict, cs, type, shadingToDevice, bbox, background, alpha);
            case 1:
                return CreateFunctionBased(dict, cs, shadingToDevice, bbox, background, alpha);
            case 4:
            case 5:
            case 6:
            case 7:
                if (shadingObj is not PdfStream stream) return null;
                return CreateMesh(stream, dict, cs, type, shadingToDevice, bbox, background, alpha);
            default:
                return null;
        }
    }

    private static PdfFunction? GetFunction(PdfDictionary dict) => dict.Get(PdfName.Function) is { } f ? PdfFunction.Parse(f) : null;

    private static RgbColor EvalColor(PdfFunction? fn, ColorSpace cs, ReadOnlySpan<double> input, Span<double> buffer)
    {
        if (fn is null) return cs.ToRgb(input);
        buffer.Clear();
        fn.Evaluate(input, buffer);
        return cs.ToRgb(buffer[..cs.ComponentCount]);
    }

    private static ShadingPaint? CreateAxialRadial(PdfDictionary dict, ColorSpace cs, int type, Matrix toDevice, PdfRect? bbox, RgbColor? background, double alpha)
    {
        var coords = dict.GetArray(PdfName.Coords)?.ToDoubleArray();
        if (coords is null || coords.Length < (type == 2 ? 4 : 6)) return null;
        var domain = dict.GetArray(PdfName.Domain)?.ToDoubleArray() is { Length: 2 } d ? d : [0.0, 1.0];
        var extend = dict.GetArray(PdfName.Extend);
        bool extendStart = extend is { Count: 2 } && extend[0] is PdfBoolean { Value: true };
        bool extendEnd = extend is { Count: 2 } && extend[1] is PdfBoolean { Value: true };
        var fn = GetFunction(dict);
        var stops = SampleStops(fn, cs, domain[0], domain[1]);
        if (stops.Length == 0) return null;

        if (type == 2)
        {
            return new AxialShadingPaint
            {
                X0 = coords[0], Y0 = coords[1], X1 = coords[2], Y1 = coords[3],
                Stops = stops, ExtendStart = extendStart, ExtendEnd = extendEnd,
                ShadingToDevice = toDevice, BBox = bbox, Background = background, Alpha = alpha,
            };
        }
        return new RadialShadingPaint
        {
            X0 = coords[0], Y0 = coords[1], R0 = Math.Max(0, coords[2]), X1 = coords[3], Y1 = coords[4], R1 = Math.Max(0, coords[5]),
            Stops = stops, ExtendStart = extendStart, ExtendEnd = extendEnd,
            ShadingToDevice = toDevice, BBox = bbox, Background = background, Alpha = alpha,
        };
    }

    /// <summary>Samples the color function 840 times and keeps only the stops needed for piecewise-linear accuracy (pdf.js).</summary>
    private static ColorStop[] SampleStops(PdfFunction? fn, ColorSpace cs, double t0, double t1)
    {
        const int samples = 840;
        double step = (t1 - t0) / samples;
        if (t0 >= t1 || step <= 0) return [];
        var buffer = new double[32];
        var input = new double[1];
        (int R, int G, int B) Sample(double t)
        {
            input[0] = t;
            var c = EvalColor(fn, cs, input, buffer);
            return (c.R8, c.G8, c.B8);
        }
        static RgbColor ToColor((int R, int G, int B) c) => new(c.R / 255f, c.G / 255f, c.B / 255f);

        var stops = new List<ColorStop>();
        var baseC = Sample(t0);
        int iBase = 0;
        stops.Add(new ColorStop(0, ToColor(baseC)));
        int iPrev = 1;
        var prev = Sample(t0 + step);
        double maxR = prev.R - baseC.R + 1, maxG = prev.G - baseC.G + 1, maxB = prev.B - baseC.B + 1;
        double minR = prev.R - baseC.R - 1, minG = prev.G - baseC.G - 1, minB = prev.B - baseC.B - 1;
        for (int i = 2; i < samples; i++)
        {
            var c = Sample(t0 + i * step);
            int run = i - iBase;
            maxR = Math.Min(maxR, (c.R - baseC.R + 1.0) / run);
            maxG = Math.Min(maxG, (c.G - baseC.G + 1.0) / run);
            maxB = Math.Min(maxB, (c.B - baseC.B + 1.0) / run);
            minR = Math.Max(minR, (c.R - baseC.R - 1.0) / run);
            minG = Math.Max(minG, (c.G - baseC.G - 1.0) / run);
            minB = Math.Max(minB, (c.B - baseC.B - 1.0) / run);
            if (!(minR <= maxR && minG <= maxG && minB <= maxB))
            {
                stops.Add(new ColorStop((double)iPrev / samples, ToColor(prev)));
                maxR = c.R - prev.R + 1;
                maxG = c.G - prev.G + 1;
                maxB = c.B - prev.B + 1;
                minR = c.R - prev.R - 1;
                minG = c.G - prev.G - 1;
                minB = c.B - prev.B - 1;
                iBase = iPrev;
                baseC = prev;
            }
            iPrev = i;
            prev = c;
        }
        stops.Add(new ColorStop(1, ToColor(prev)));
        return [.. stops];
    }

    private static ShadingPaint? CreateFunctionBased(PdfDictionary dict, ColorSpace cs, Matrix toDevice, PdfRect? bbox, RgbColor? background, double alpha)
    {
        var fn = GetFunction(dict);
        if (fn is null) return null;
        var domain = dict.GetArray(PdfName.Domain)?.ToDoubleArray() is { Length: 4 } d ? d : [0.0, 1, 0, 1];
        var matrix = Matrix.FromArray(dict.GetArray(PdfName.Matrix));
        var domainToDevice = matrix * toDevice;
        var devRect = domainToDevice.TransformRect(new PdfRect(domain[0], domain[2], domain[1], domain[3]));
        int w = Math.Clamp((int)Math.Ceiling(devRect.Width), 2, 512);
        int h = Math.Clamp((int)Math.Ceiling(devRect.Height), 2, 512);
        var px = new byte[w * h * 4];
        Span<double> buffer = stackalloc double[32];
        Span<double> input = stackalloc double[2];
        for (int row = 0; row < h; row++)
        {
            input[1] = domain[3] - (row + 0.5) / h * (domain[3] - domain[2]);
            for (int col = 0; col < w; col++)
            {
                input[0] = domain[0] + (col + 0.5) / w * (domain[1] - domain[0]);
                var c = EvalColor(fn, cs, input, buffer);
                int o = (row * w + col) * 4;
                px[o] = c.R8;
                px[o + 1] = c.G8;
                px[o + 2] = c.B8;
                px[o + 3] = 255;
            }
        }
        var unitToDomain = new Matrix(domain[1] - domain[0], 0, 0, domain[3] - domain[2], domain[0], domain[2]);
        return new ImageShadingPaint
        {
            Image = new ImageData(w, h, px, false) { Interpolate = true, IsOpaque = true },
            ShadingToDevice = unitToDomain * domainToDevice,
            BBox = bbox,
            Background = background,
            Alpha = alpha,
        };
    }

    // ---------------------------------------------------------------- mesh shadings

    private sealed class MeshReader(byte[] data, int bitsPerCoordinate, int bitsPerComponent, int bitsPerFlag, double[] decode, int numComps,
        PdfFunction? fn, ColorSpace cs)
    {
        private int _pos;
        private ulong _buffer;
        private int _bufferLength;
        private readonly double[] _comps = new double[Math.Max(1, numComps)];
        private readonly double[] _csComps = new double[Math.Max(4, cs.ComponentCount)];

        public bool HasData => _pos < data.Length;

        private uint ReadBits(int n)
        {
            while (_bufferLength < n)
            {
                _buffer = (_buffer << 8) | (_pos < data.Length ? data[_pos] : 0u);
                _pos++;
                _bufferLength += 8;
            }
            _bufferLength -= n;
            uint value = (uint)((_buffer >> _bufferLength) & ((1UL << n) - 1));
            _buffer &= (1UL << _bufferLength) - 1;
            return value;
        }

        public void Align()
        {
            _buffer = 0;
            _bufferLength = 0;
        }

        public int ReadFlag() => (int)ReadBits(bitsPerFlag);

        public (double X, double Y) ReadCoordinate()
        {
            uint xi = ReadBits(bitsPerCoordinate), yi = ReadBits(bitsPerCoordinate);
            double scale = bitsPerCoordinate < 32 ? 1.0 / ((1L << bitsPerCoordinate) - 1) : 2.3283064365386963e-10;
            return (xi * scale * (decode[1] - decode[0]) + decode[0], yi * scale * (decode[3] - decode[2]) + decode[2]);
        }

        public RgbColor ReadColor()
        {
            double scale = bitsPerComponent < 32 ? 1.0 / ((1L << bitsPerComponent) - 1) : 2.3283064365386963e-10;
            for (int i = 0, j = 4; i < numComps; i++, j += 2)
            {
                uint ci = ReadBits(bitsPerComponent);
                double lo = j < decode.Length ? decode[j] : 0, hi = j + 1 < decode.Length ? decode[j + 1] : 1;
                _comps[i] = ci * scale * (hi - lo) + lo;
            }
            if (fn is null) return cs.ToRgb(_comps);
            Array.Clear(_csComps);
            fn.Evaluate(_comps, _csComps);
            return cs.ToRgb(_csComps.AsSpan(0, cs.ComponentCount));
        }
    }

    private static ShadingPaint? CreateMesh(PdfStream stream, PdfDictionary dict, ColorSpace cs, int type, Matrix toDevice, PdfRect? bbox, RgbColor? background, double alpha)
    {
        var fn = GetFunction(dict);
        var decode = dict.GetArray(PdfName.Decode)?.ToDoubleArray();
        if (decode is null || decode.Length < 4) return null;
        int bpc = dict.GetInt(PdfName.BitsPerCoordinate), bpcomp = dict.GetInt(PdfName.BitsPerComponent), bpf = dict.GetInt(PdfName.BitsPerFlag);
        if (bpc is < 1 or > 32 || bpcomp is < 1 or > 16) return null;
        var reader = new MeshReader(stream.GetData(), bpc, bpcomp, bpf, decode, fn is not null ? 1 : cs.ComponentCount, fn, cs);

        var coords = new List<(double X, double Y)>();
        var colors = new List<RgbColor>();
        var positions = new List<float>();
        var vertexColors = new List<RgbColor>();

        void AddTriangle(int a, int b, int c)
        {
            foreach (var i in (ReadOnlySpan<int>)[a, b, c])
            {
                positions.Add((float)coords[i].X);
                positions.Add((float)coords[i].Y);
                vertexColors.Add(colors[i]);
            }
        }

        void AddLattice(int[] ps, int[] cl, int verticesPerRow)
        {
            int rows = ps.Length / verticesPerRow;
            for (int r = 0; r + 1 < rows; r++)
            {
                for (int c = 0; c + 1 < verticesPerRow; c++)
                {
                    int i0 = r * verticesPerRow + c, i1 = i0 + 1, i2 = i0 + verticesPerRow, i3 = i2 + 1;
                    AddTriangleIndexed(ps, cl, i0, i1, i2);
                    AddTriangleIndexed(ps, cl, i1, i3, i2);
                }
            }
        }

        void AddTriangleIndexed(int[] ps, int[] cl, int a, int b, int c)
        {
            foreach (var i in (ReadOnlySpan<int>)[a, b, c])
            {
                positions.Add((float)coords[ps[i]].X);
                positions.Add((float)coords[ps[i]].Y);
                vertexColors.Add(colors[cl[i]]);
            }
        }

        try
        {
            switch (type)
            {
                case 4:
                {
                    var ps = new List<int>();
                    int verticesLeft = 0;
                    while (reader.HasData)
                    {
                        int f = reader.ReadFlag();
                        var coord = reader.ReadCoordinate();
                        var color = reader.ReadColor();
                        if (verticesLeft == 0)
                        {
                            switch (f)
                            {
                                case 0:
                                    verticesLeft = 3;
                                    break;
                                case 1:
                                    if (ps.Count < 2) return null;
                                    ps.Add(ps[^2]);
                                    ps.Add(ps[^2]);
                                    verticesLeft = 1;
                                    break;
                                case 2:
                                    if (ps.Count < 3) return null;
                                    ps.Add(ps[^3]);
                                    ps.Add(ps[^2]);
                                    verticesLeft = 1;
                                    break;
                                default:
                                    verticesLeft = 3;
                                    break;
                            }
                        }
                        ps.Add(coords.Count);
                        coords.Add(coord);
                        colors.Add(color);
                        verticesLeft--;
                        reader.Align();
                    }
                    for (int i = 0; i + 2 < ps.Count; i += 3) AddTriangle(ps[i], ps[i + 1], ps[i + 2]);
                    break;
                }
                case 5:
                {
                    int verticesPerRow = dict.GetInt(PdfName.VerticesPerRow);
                    if (verticesPerRow < 2) return null;
                    var ps = new List<int>();
                    while (reader.HasData)
                    {
                        var coord = reader.ReadCoordinate();
                        var color = reader.ReadColor();
                        ps.Add(coords.Count);
                        coords.Add(coord);
                        colors.Add(color);
                    }
                    var arr = ps.ToArray();
                    AddLattice(arr, arr, verticesPerRow);
                    break;
                }
                default:
                {
                    var patches = DecodePatches(reader, coords, colors, tensor: type == 7);
                    if (coords.Count == 0) return null;
                    var bounds = Bounds(coords);
                    foreach (var (pi, ci) in patches)
                    {
                        var (lps, lcs, vpr) = BuildFigureFromPatch(pi, ci, coords, colors, bounds);
                        AddLattice(lps, lcs, vpr);
                    }
                    break;
                }
            }
        }
        catch (Exception ex) when (ex is ArgumentOutOfRangeException or IndexOutOfRangeException or PdfFormatException)
        {
            // Truncated mesh data: draw what was decoded.
        }

        if (positions.Count == 0) return null;
        return new MeshShadingPaint
        {
            Positions = [.. positions],
            Colors = [.. vertexColors],
            ShadingToDevice = toDevice,
            BBox = bbox,
            Background = background,
            Alpha = alpha,
        };
    }

    private static (double MinX, double MinY, double MaxX, double MaxY) Bounds(List<(double X, double Y)> coords)
    {
        double minX = double.MaxValue, minY = double.MaxValue, maxX = double.MinValue, maxY = double.MinValue;
        foreach (var (x, y) in coords)
        {
            minX = Math.Min(minX, x);
            minY = Math.Min(minY, y);
            maxX = Math.Max(maxX, x);
            maxY = Math.Max(maxY, y);
        }
        return (minX, minY, maxX, maxY);
    }

    private static List<(int[] Ps, int[] Cs)> DecodePatches(MeshReader reader, List<(double X, double Y)> coords, List<RgbColor> colors, bool tensor)
    {
        var result = new List<(int[], int[])>();
        var ps = new int[16];
        var cs = new int[4];
        bool first = true;
        while (reader.HasData)
        {
            int f = reader.ReadFlag();
            if (f is < 0 or > 3) break;
            if (first && f != 0) break;
            first = false;
            int pi = coords.Count;
            int count = tensor ? (f != 0 ? 12 : 16) : (f != 0 ? 8 : 12);
            for (int i = 0; i < count; i++) coords.Add(reader.ReadCoordinate());
            int ci = colors.Count;
            for (int i = 0, n = f != 0 ? 2 : 4; i < n; i++) colors.Add(reader.ReadColor());
            int tmp1, tmp2, tmp3, tmp4;
            switch (f)
            {
                case 0:
                    ps[12] = pi + 3; ps[13] = pi + 4; ps[14] = pi + 5; ps[15] = pi + 6;
                    ps[8] = pi + 2; ps[11] = pi + 7; ps[4] = pi + 1; ps[7] = pi + 8;
                    ps[0] = pi; ps[1] = pi + 11; ps[2] = pi + 10; ps[3] = pi + 9;
                    if (tensor)
                    {
                        ps[9] = pi + 13; ps[10] = pi + 14; ps[5] = pi + 12; ps[6] = pi + 15;
                    }
                    cs[2] = ci + 1; cs[3] = ci + 2; cs[0] = ci; cs[1] = ci + 3;
                    break;
                case 1:
                    tmp1 = ps[12]; tmp2 = ps[13]; tmp3 = ps[14]; tmp4 = ps[15];
                    ps[12] = tmp4; ps[13] = pi; ps[14] = pi + 1; ps[15] = pi + 2;
                    ps[8] = tmp3; ps[11] = pi + 3; ps[4] = tmp2; ps[7] = pi + 4;
                    ps[0] = tmp1; ps[1] = pi + 7; ps[2] = pi + 6; ps[3] = pi + 5;
                    if (tensor)
                    {
                        ps[9] = pi + 9; ps[10] = pi + 10; ps[5] = pi + 8; ps[6] = pi + 11;
                    }
                    tmp1 = cs[2]; tmp2 = cs[3];
                    cs[2] = tmp2; cs[3] = ci; cs[0] = tmp1; cs[1] = ci + 1;
                    break;
                case 2:
                    tmp1 = ps[15]; tmp2 = ps[11];
                    ps[12] = ps[3]; ps[13] = pi; ps[14] = pi + 1; ps[15] = pi + 2;
                    ps[8] = ps[7]; ps[11] = pi + 3; ps[4] = tmp2; ps[7] = pi + 4;
                    ps[0] = tmp1; ps[1] = pi + 7; ps[2] = pi + 6; ps[3] = pi + 5;
                    if (tensor)
                    {
                        ps[9] = pi + 9; ps[10] = pi + 10; ps[5] = pi + 8; ps[6] = pi + 11;
                    }
                    tmp1 = cs[3];
                    cs[2] = cs[1]; cs[3] = ci; cs[0] = tmp1; cs[1] = ci + 1;
                    break;
                case 3:
                    ps[12] = ps[0]; ps[13] = pi; ps[14] = pi + 1; ps[15] = pi + 2;
                    ps[8] = ps[1]; ps[11] = pi + 3; ps[4] = ps[2]; ps[7] = pi + 4;
                    ps[0] = ps[3]; ps[1] = pi + 7; ps[2] = pi + 6; ps[3] = pi + 5;
                    if (tensor)
                    {
                        ps[9] = pi + 9; ps[10] = pi + 10; ps[5] = pi + 8; ps[6] = pi + 11;
                    }
                    cs[2] = cs[0]; cs[3] = ci; cs[0] = cs[1]; cs[1] = ci + 1;
                    break;
            }
            if (!tensor)
            {
                // Coons patch: derive the four interior control points.
                (double X, double Y) P(int i) => coords[ps[i]];
                (double, double) Interior(int a, int b, int c, int d, int e, int f2, int g, int h, int k, int l) =>
                    ((-4 * P(a).X - P(b).X + 6 * (P(c).X + P(d).X) - 2 * (P(e).X + P(f2).X) + 3 * (P(g).X + P(h).X)) / 9,
                     (-4 * P(a).Y - P(b).Y + 6 * (P(c).Y + P(d).Y) - 2 * (P(e).Y + P(f2).Y) + 3 * (P(g).Y + P(h).Y)) / 9);
                ps[5] = coords.Count;
                coords.Add(Interior(0, 15, 4, 1, 12, 3, 13, 7, 0, 0));
                ps[6] = coords.Count;
                coords.Add(Interior(3, 12, 2, 7, 0, 15, 4, 14, 0, 0));
                ps[9] = coords.Count;
                coords.Add(Interior(12, 3, 8, 13, 0, 15, 11, 1, 0, 0));
                ps[10] = coords.Count;
                coords.Add(Interior(15, 0, 11, 14, 12, 3, 2, 8, 0, 0));
            }
            result.Add(((int[])ps.Clone(), (int[])cs.Clone()));
        }
        return result;
    }

    private static double[][] BuildB(int count)
    {
        var lut = new double[count + 1][];
        for (int i = 0; i <= count; i++)
        {
            double t = (double)i / count, t_ = 1 - t;
            lut[i] = [t_ * t_ * t_, 3 * t * t_ * t_, 3 * t * t * t_, t * t * t];
        }
        return lut;
    }

    private static (int[] Ps, int[] Cs, int VerticesPerRow) BuildFigureFromPatch(int[] pi, int[] ci, List<(double X, double Y)> coords,
        List<RgbColor> colors, (double MinX, double MinY, double MaxX, double MaxY) bounds)
    {
        const int density = 20, minSplit = 3, maxSplit = 20;
        double fMinX = Math.Min(Math.Min(coords[pi[0]].X, coords[pi[3]].X), Math.Min(coords[pi[12]].X, coords[pi[15]].X));
        double fMaxX = Math.Max(Math.Max(coords[pi[0]].X, coords[pi[3]].X), Math.Max(coords[pi[12]].X, coords[pi[15]].X));
        double fMinY = Math.Min(Math.Min(coords[pi[0]].Y, coords[pi[3]].Y), Math.Min(coords[pi[12]].Y, coords[pi[15]].Y));
        double fMaxY = Math.Max(Math.Max(coords[pi[0]].Y, coords[pi[3]].Y), Math.Max(coords[pi[12]].Y, coords[pi[15]].Y));
        double bw = Math.Max(1e-9, bounds.MaxX - bounds.MinX), bh = Math.Max(1e-9, bounds.MaxY - bounds.MinY);
        int splitX = Math.Clamp((int)Math.Ceiling((fMaxX - fMinX) * density / bw), minSplit, maxSplit);
        int splitY = Math.Clamp((int)Math.Ceiling((fMaxY - fMinY) * density / bh), minSplit, maxSplit);
        int vpr = splitX + 1;
        var figCoords = new int[(splitY + 1) * vpr];
        var figColors = new int[(splitY + 1) * vpr];
        var c0 = colors[ci[0]];
        var c1 = colors[ci[1]];
        var c2 = colors[ci[2]];
        var c3 = colors[ci[3]];
        var bRow = BuildB(splitY);
        var bCol = BuildB(splitX);
        int k = 0;
        for (int row = 0; row <= splitY; row++)
        {
            float ty = (float)row / splitY;
            var cl = Lerp(c0, c2, ty);
            var cr = Lerp(c1, c3, ty);
            for (int col = 0; col <= splitX; col++, k++)
            {
                if ((row == 0 || row == splitY) && (col == 0 || col == splitX)) continue;
                double x = 0, y = 0;
                int q = 0;
                for (int i = 0; i <= 3; i++)
                {
                    for (int j = 0; j <= 3; j++, q++)
                    {
                        double m = bRow[row][i] * bCol[col][j];
                        x += coords[pi[q]].X * m;
                        y += coords[pi[q]].Y * m;
                    }
                }
                figCoords[k] = coords.Count;
                coords.Add((x, y));
                figColors[k] = colors.Count;
                colors.Add(Lerp(cl, cr, (float)col / splitX));
            }
        }
        figCoords[0] = pi[0];
        figColors[0] = ci[0];
        figCoords[splitX] = pi[3];
        figColors[splitX] = ci[1];
        figCoords[vpr * splitY] = pi[12];
        figColors[vpr * splitY] = ci[2];
        figCoords[vpr * splitY + splitX] = pi[15];
        figColors[vpr * splitY + splitX] = ci[3];
        return (figCoords, figColors, vpr);
    }

    private static RgbColor Lerp(RgbColor a, RgbColor b, float t) =>
        new(a.R + (b.R - a.R) * t, a.G + (b.G - a.G) * t, a.B + (b.B - a.B) * t);
}
