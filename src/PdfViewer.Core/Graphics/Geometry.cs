using PdfViewer.Core.Objects;

namespace PdfViewer.Core.Graphics;

/// <summary>PDF transformation matrix [a b c d e f] (row-vector convention: p' = p × M).</summary>
public readonly record struct Matrix(double A, double B, double C, double D, double E, double F)
{
    public static readonly Matrix Identity = new(1, 0, 0, 1, 0, 0);

    /// <summary>Concatenation: the result applies <paramref name="m1"/> first, then <paramref name="m2"/>.</summary>
    public static Matrix operator *(Matrix m1, Matrix m2) => new(
        m1.A * m2.A + m1.B * m2.C,
        m1.A * m2.B + m1.B * m2.D,
        m1.C * m2.A + m1.D * m2.C,
        m1.C * m2.B + m1.D * m2.D,
        m1.E * m2.A + m1.F * m2.C + m2.E,
        m1.E * m2.B + m1.F * m2.D + m2.F);

    public static Matrix Translation(double dx, double dy) => new(1, 0, 0, 1, dx, dy);
    public static Matrix Scaling(double sx, double sy) => new(sx, 0, 0, sy, 0, 0);

    public static Matrix FromArray(PdfArray? array)
    {
        if (array is null || array.Count < 6) return Identity;
        return new Matrix(array.GetNumber(0), array.GetNumber(1), array.GetNumber(2), array.GetNumber(3), array.GetNumber(4), array.GetNumber(5));
    }

    public double Determinant => A * D - B * C;
    public bool IsInvertible => Math.Abs(Determinant) > 1e-300;

    /// <summary>Approximate uniform scale factor of the matrix.</summary>
    public double ExpansionFactor => Math.Sqrt(Math.Abs(Determinant));

    public double ScaleX => Math.Sqrt(A * A + B * B);
    public double ScaleY => Math.Sqrt(C * C + D * D);

    public (double X, double Y) Transform(double x, double y) => (A * x + C * y + E, B * x + D * y + F);
    public (double X, double Y) TransformVector(double x, double y) => (A * x + C * y, B * x + D * y);

    public Matrix Invert()
    {
        double det = Determinant;
        if (Math.Abs(det) < 1e-300) return Identity;
        double ia = D / det, ib = -B / det, ic = -C / det, id = A / det;
        return new Matrix(ia, ib, ic, id, -(E * ia + F * ic), -(E * ib + F * id));
    }

    public PdfRect TransformRect(PdfRect r)
    {
        var (x1, y1) = Transform(r.Left, r.Bottom);
        var (x2, y2) = Transform(r.Right, r.Bottom);
        var (x3, y3) = Transform(r.Right, r.Top);
        var (x4, y4) = Transform(r.Left, r.Top);
        return new PdfRect(Math.Min(Math.Min(x1, x2), Math.Min(x3, x4)), Math.Min(Math.Min(y1, y2), Math.Min(y3, y4)),
            Math.Max(Math.Max(x1, x2), Math.Max(x3, x4)), Math.Max(Math.Max(y1, y2), Math.Max(y3, y4)));
    }

    public override string ToString() => $"[{A:0.###} {B:0.###} {C:0.###} {D:0.###} {E:0.###} {F:0.###}]";
}

/// <summary>Axis-aligned rectangle in PDF coordinates (y grows upwards).</summary>
public readonly record struct PdfRect
{
    public PdfRect(double x1, double y1, double x2, double y2)
    {
        Left = Math.Min(x1, x2);
        Right = Math.Max(x1, x2);
        Bottom = Math.Min(y1, y2);
        Top = Math.Max(y1, y2);
    }

    public double Left { get; }
    public double Bottom { get; }
    public double Right { get; }
    public double Top { get; }
    public double Width => Right - Left;
    public double Height => Top - Bottom;
    public bool IsEmpty => Width <= 0 || Height <= 0;

    public static PdfRect? FromArray(PdfArray? array)
    {
        if (array is null || array.Count < 4) return null;
        return new PdfRect(array.GetNumber(0), array.GetNumber(1), array.GetNumber(2), array.GetNumber(3));
    }

    public PdfRect Intersect(PdfRect other)
    {
        double l = Math.Max(Left, other.Left), b = Math.Max(Bottom, other.Bottom);
        double r = Math.Min(Right, other.Right), t = Math.Min(Top, other.Top);
        return r < l || t < b ? new PdfRect(l, b, l, b) : new PdfRect(l, b, r, t);
    }

    public PdfRect Union(PdfRect other) =>
        new(Math.Min(Left, other.Left), Math.Min(Bottom, other.Bottom), Math.Max(Right, other.Right), Math.Max(Top, other.Top));

    public bool Contains(double x, double y) => x >= Left && x <= Right && y >= Bottom && y <= Top;

    public bool IntersectsWith(PdfRect other) => other.Left <= Right && other.Right >= Left && other.Bottom <= Top && other.Top >= Bottom;

    public PdfRect Inflate(double d) => new(Left - d, Bottom - d, Right + d, Top + d);
}

public enum PathVerb : byte
{
    MoveTo,
    LineTo,
    QuadTo,
    CubicTo,
    Close,
}

/// <summary>Device independent path (PDF path construction operators, glyph outlines).</summary>
public sealed class PdfPath
{
    private PathVerb[] _verbs;
    private double[] _points;
    private int _verbCount, _pointCount;
    private double _startX, _startY, _curX, _curY;
    private bool _hasCurrentPoint;

    public PdfPath(int verbCapacity = 8)
    {
        _verbs = new PathVerb[Math.Max(4, verbCapacity)];
        _points = new double[Math.Max(8, verbCapacity * 4)];
    }

    public ReadOnlySpan<PathVerb> Verbs => _verbs.AsSpan(0, _verbCount);
    public ReadOnlySpan<double> Points => _points.AsSpan(0, _pointCount);
    public int VerbCount => _verbCount;
    public bool IsEmpty => _verbCount == 0;
    public bool HasCurrentPoint => _hasCurrentPoint;
    public (double X, double Y) CurrentPoint => (_curX, _curY);

    /// <summary>Opaque per-device cache slot (e.g. a native path for cached glyph outlines).</summary>
    public object? DeviceCache { get; set; }

    private void AddVerb(PathVerb verb, int points)
    {
        if (_verbCount == _verbs.Length) Array.Resize(ref _verbs, _verbs.Length * 2);
        if (_pointCount + points * 2 > _points.Length) Array.Resize(ref _points, Math.Max(_points.Length * 2, _pointCount + points * 2));
        _verbs[_verbCount++] = verb;
    }

    private void AddPoint(double x, double y)
    {
        _points[_pointCount++] = x;
        _points[_pointCount++] = y;
    }

    public void MoveTo(double x, double y)
    {
        // Collapse consecutive moveTo operations.
        if (_verbCount > 0 && _verbs[_verbCount - 1] == PathVerb.MoveTo)
        {
            _points[_pointCount - 2] = x;
            _points[_pointCount - 1] = y;
        }
        else
        {
            AddVerb(PathVerb.MoveTo, 1);
            AddPoint(x, y);
        }
        _startX = _curX = x;
        _startY = _curY = y;
        _hasCurrentPoint = true;
    }

    private void EnsureStarted()
    {
        if (!_hasCurrentPoint) MoveTo(_curX, _curY);
    }

    public void LineTo(double x, double y)
    {
        EnsureStarted();
        AddVerb(PathVerb.LineTo, 1);
        AddPoint(x, y);
        _curX = x;
        _curY = y;
    }

    public void QuadTo(double x1, double y1, double x2, double y2)
    {
        EnsureStarted();
        AddVerb(PathVerb.QuadTo, 2);
        AddPoint(x1, y1);
        AddPoint(x2, y2);
        _curX = x2;
        _curY = y2;
    }

    public void CurveTo(double x1, double y1, double x2, double y2, double x3, double y3)
    {
        EnsureStarted();
        AddVerb(PathVerb.CubicTo, 3);
        AddPoint(x1, y1);
        AddPoint(x2, y2);
        AddPoint(x3, y3);
        _curX = x3;
        _curY = y3;
    }

    public void ClosePath()
    {
        if (_verbCount == 0 || _verbs[_verbCount - 1] == PathVerb.Close) return;
        AddVerb(PathVerb.Close, 0);
        _curX = _startX;
        _curY = _startY;
    }

    public void Rectangle(double x, double y, double w, double h)
    {
        MoveTo(x, y);
        LineTo(x + w, y);
        LineTo(x + w, y + h);
        LineTo(x, y + h);
        ClosePath();
    }

    public void Clear()
    {
        _verbCount = _pointCount = 0;
        _hasCurrentPoint = false;
        _curX = _curY = _startX = _startY = 0;
        DeviceCache = null;
    }

    /// <summary>Returns a copy transformed by <paramref name="m"/>.</summary>
    public PdfPath Transform(Matrix m)
    {
        var result = new PdfPath(_verbCount);
        AppendTo(result, m);
        return result;
    }

    /// <summary>Appends this path, transformed by <paramref name="m"/>, to <paramref name="target"/>.</summary>
    public void AppendTo(PdfPath target, Matrix m)
    {
        int p = 0;
        for (int i = 0; i < _verbCount; i++)
        {
            switch (_verbs[i])
            {
                case PathVerb.MoveTo:
                {
                    var (x, y) = m.Transform(_points[p], _points[p + 1]);
                    target.MoveTo(x, y);
                    p += 2;
                    break;
                }
                case PathVerb.LineTo:
                {
                    var (x, y) = m.Transform(_points[p], _points[p + 1]);
                    target.LineTo(x, y);
                    p += 2;
                    break;
                }
                case PathVerb.QuadTo:
                {
                    var (x1, y1) = m.Transform(_points[p], _points[p + 1]);
                    var (x2, y2) = m.Transform(_points[p + 2], _points[p + 3]);
                    target.QuadTo(x1, y1, x2, y2);
                    p += 4;
                    break;
                }
                case PathVerb.CubicTo:
                {
                    var (x1, y1) = m.Transform(_points[p], _points[p + 1]);
                    var (x2, y2) = m.Transform(_points[p + 2], _points[p + 3]);
                    var (x3, y3) = m.Transform(_points[p + 4], _points[p + 5]);
                    target.CurveTo(x1, y1, x2, y2, x3, y3);
                    p += 6;
                    break;
                }
                case PathVerb.Close:
                    target.ClosePath();
                    break;
            }
        }
    }

    public PdfRect GetBounds()
    {
        if (_pointCount == 0) return new PdfRect(0, 0, 0, 0);
        double minX = double.MaxValue, minY = double.MaxValue, maxX = double.MinValue, maxY = double.MinValue;
        for (int i = 0; i < _pointCount; i += 2)
        {
            minX = Math.Min(minX, _points[i]);
            maxX = Math.Max(maxX, _points[i]);
            minY = Math.Min(minY, _points[i + 1]);
            maxY = Math.Max(maxY, _points[i + 1]);
        }
        return new PdfRect(minX, minY, maxX, maxY);
    }
}
