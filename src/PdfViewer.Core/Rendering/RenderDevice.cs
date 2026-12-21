using PdfViewer.Core.Graphics;

namespace PdfViewer.Core.Rendering;

public enum FillRule { NonZero, EvenOdd }

public enum LineCap { Butt = 0, Round = 1, Square = 2 }

public enum LineJoin { Miter = 0, Round = 1, Bevel = 2 }

public enum BlendMode
{
    Normal, Multiply, Screen, Overlay, Darken, Lighten, ColorDodge, ColorBurn, HardLight, SoftLight, Difference, Exclusion,
    Hue, Saturation, Color, Luminosity,
}

public enum TextRenderMode { Fill = 0, Stroke = 1, FillStroke = 2, Invisible = 3, FillClip = 4, StrokeClip = 5, FillStrokeClip = 6, Clip = 7 }

/// <summary>sRGB color with components in [0, 1].</summary>
public readonly record struct RgbColor(float R, float G, float B)
{
    public static readonly RgbColor Black = new(0, 0, 0);
    public static readonly RgbColor White = new(1, 1, 1);

    public byte R8 => (byte)Math.Clamp((int)(R * 255 + 0.5f), 0, 255);
    public byte G8 => (byte)Math.Clamp((int)(G * 255 + 0.5f), 0, 255);
    public byte B8 => (byte)Math.Clamp((int)(B * 255 + 0.5f), 0, 255);
}

public sealed record StrokeStyle(double LineWidth, LineCap Cap, LineJoin Join, double MiterLimit, double[]? DashArray, double DashPhase);

public readonly record struct ColorStop(double Offset, RgbColor Color);

/// <summary>Base class of everything that can be used to fill or stroke.</summary>
public abstract class Paint
{
    public double Alpha { get; init; } = 1;
}

public sealed class SolidPaint(RgbColor color) : Paint
{
    public RgbColor Color { get; } = color;
}

/// <summary>Common data of shading based paints. <see cref="ShadingToDevice"/> maps shading space to device space.</summary>
public abstract class ShadingPaint : Paint
{
    public Matrix ShadingToDevice { get; init; } = Matrix.Identity;

    /// <summary>Optional clip rectangle in shading space (/BBox).</summary>
    public PdfRect? BBox { get; init; }

    /// <summary>Background color (only used for shading patterns, not for the sh operator).</summary>
    public RgbColor? Background { get; init; }
}

public sealed class AxialShadingPaint : ShadingPaint
{
    public double X0 { get; init; }
    public double Y0 { get; init; }
    public double X1 { get; init; }
    public double Y1 { get; init; }
    public required ColorStop[] Stops { get; init; }
    public bool ExtendStart { get; init; }
    public bool ExtendEnd { get; init; }
}

public sealed class RadialShadingPaint : ShadingPaint
{
    public double X0 { get; init; }
    public double Y0 { get; init; }
    public double R0 { get; init; }
    public double X1 { get; init; }
    public double Y1 { get; init; }
    public double R1 { get; init; }
    public required ColorStop[] Stops { get; init; }
    public bool ExtendStart { get; init; }
    public bool ExtendEnd { get; init; }
}

/// <summary>Gouraud shaded triangles (types 4-7 are converted to triangles). Positions are x,y pairs; colors one RgbColor per vertex.</summary>
public sealed class MeshShadingPaint : ShadingPaint
{
    public required float[] Positions { get; init; }
    public required RgbColor[] Colors { get; init; }
}

/// <summary>Shading rasterized to an image (function based shadings). <see cref="ShadingPaint.ShadingToDevice"/> maps the unit square.</summary>
public sealed class ImageShadingPaint : ShadingPaint
{
    public required ImageData Image { get; init; }
}

public sealed class TilingPatternPaint : Paint
{
    /// <summary>Maps pattern space to device space.</summary>
    public Matrix PatternToDevice { get; init; } = Matrix.Identity;
    public PdfRect BBox { get; init; }
    public double XStep { get; init; }
    public double YStep { get; init; }

    /// <summary>Renders one pattern cell (in pattern space) onto the given device.</summary>
    public required Action<IRenderDevice> PaintCell { get; init; }

    /// <summary>Stable key for caching the rendered cell.</summary>
    public object? CacheKey { get; init; }
}

/// <summary>Decoded image. RGBA (unpremultiplied, 4 bytes/pixel) or, for masks, 1 byte coverage per pixel.</summary>
public sealed class ImageData(int width, int height, byte[] pixels, bool isAlphaMask)
{
    public int Width { get; } = width;
    public int Height { get; } = height;
    public byte[] Pixels { get; } = pixels;
    public bool IsAlphaMask { get; } = isAlphaMask;
    public bool Interpolate { get; init; }

    /// <summary>True when every pixel is fully opaque (allows faster drawing).</summary>
    public bool IsOpaque { get; init; }

    /// <summary>Opaque per-device cache slot (e.g. a native image).</summary>
    public object? DeviceCache { get; set; }
}

public sealed class SoftMask
{
    public bool IsLuminosity { get; init; }
    public RgbColor Backdrop { get; init; } = RgbColor.Black;
    public required Action<IRenderDevice> RenderGroup { get; init; }

    /// <summary>Optional transfer function applied to the mask values (0..1).</summary>
    public Func<double, double>? Transfer { get; init; }
}

/// <summary>A positioned glyph, reported for text extraction. Quad corners are in device space.</summary>
public readonly record struct TextGlyph(
    string Text,
    double X1, double Y1, double X2, double Y2, double X3, double Y3, double X4, double Y4,
    double FontSize,
    bool IsWhitespace,
    bool IsVertical);

/// <summary>
/// Rendering back-end used by the content interpreter. All transforms map from the coordinate space
/// of the drawn object to device space.
/// </summary>
public interface IRenderDevice
{
    /// <summary>When false, images are not decoded (text extraction).</summary>
    bool WantsImages => true;

    /// <summary>When false, painting operations are skipped entirely (text extraction).</summary>
    bool WantsGraphics => true;

    void SaveState();
    void RestoreState();
    void ClipPath(PdfPath path, Matrix transform, FillRule rule);
    void FillPath(PdfPath path, Matrix transform, FillRule rule, Paint paint, BlendMode blendMode);
    void StrokePath(PdfPath path, Matrix transform, StrokeStyle style, Paint paint, BlendMode blendMode);

    /// <summary>Draws a cached glyph outline. Either paint may be null.</summary>
    void DrawGlyph(PdfPath glyph, Matrix transform, Paint? fill, Paint? stroke, StrokeStyle? strokeStyle, BlendMode blendMode);

    /// <summary>Draws an image into the unit square mapped by <paramref name="transform"/> (image row 0 at y = 1).</summary>
    void DrawImage(ImageData image, Matrix transform, double alpha, BlendMode blendMode);

    /// <summary>Paints <paramref name="paint"/> through a stencil mask (ImageMask images).</summary>
    void FillMask(ImageData mask, Matrix transform, Paint paint, BlendMode blendMode);

    /// <summary>Fills the current clip with a shading (sh operator).</summary>
    void PaintShading(ShadingPaint shading, BlendMode blendMode);

    void BeginTransparencyGroup(PdfRect bbox, Matrix transform, double alpha, BlendMode blendMode, bool isolated, bool knockout);
    void EndTransparencyGroup();

    void BeginSoftMask(SoftMask mask);
    void EndSoftMask();

    void OnTextGlyph(in TextGlyph glyph) { }
}
