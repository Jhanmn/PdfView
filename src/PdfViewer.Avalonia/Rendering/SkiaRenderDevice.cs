using System.Runtime.InteropServices;
using PdfViewer.Core.Graphics;
using PdfViewer.Core.Rendering;
using SkiaSharp;

namespace PdfViewer.Avalonia.Rendering;

/// <summary>
/// <see cref="IRenderDevice"/> implementation on top of SkiaSharp (Avalonia's rendering engine). Pages are rasterized
/// off the UI thread into <see cref="SKBitmap"/>s; transparency groups and soft masks map to Skia layers.
/// </summary>
public sealed class SkiaRenderDevice : IRenderDevice
{
    private readonly SKCanvas _canvas;
    private readonly SKMatrix _base;
    private readonly Stack<SoftMask> _softMasks = new();
    private readonly Dictionary<object, SKPicture> _patternCells = [];

    /// <param name="canvas">Target canvas.</param>
    /// <param name="baseMatrix">Additional device transform applied after every object transform (e.g. a tile offset).</param>
    public SkiaRenderDevice(SKCanvas canvas, SKMatrix? baseMatrix = null)
    {
        _canvas = canvas;
        _base = baseMatrix ?? SKMatrix.Identity;
    }

    private SKMatrix ToDevice(Matrix m) => new SKMatrix((float)m.A, (float)m.C, (float)m.E, (float)m.B, (float)m.D, (float)m.F, 0, 0, 1).PostConcat(_base);

    private static SKMatrix ToSk(Matrix m) => new((float)m.A, (float)m.C, (float)m.E, (float)m.B, (float)m.D, (float)m.F, 0, 0, 1);

    private static SKPath ToSkPath(PdfPath path, FillRule rule)
    {
        var sk = new SKPath { FillType = rule == FillRule.EvenOdd ? SKPathFillType.EvenOdd : SKPathFillType.Winding };
        var verbs = path.Verbs;
        var pts = path.Points;
        int p = 0;
        foreach (var verb in verbs)
        {
            switch (verb)
            {
                case PathVerb.MoveTo:
                    sk.MoveTo((float)pts[p], (float)pts[p + 1]);
                    p += 2;
                    break;
                case PathVerb.LineTo:
                    sk.LineTo((float)pts[p], (float)pts[p + 1]);
                    p += 2;
                    break;
                case PathVerb.QuadTo:
                    sk.QuadTo((float)pts[p], (float)pts[p + 1], (float)pts[p + 2], (float)pts[p + 3]);
                    p += 4;
                    break;
                case PathVerb.CubicTo:
                    sk.CubicTo((float)pts[p], (float)pts[p + 1], (float)pts[p + 2], (float)pts[p + 3], (float)pts[p + 4], (float)pts[p + 5]);
                    p += 6;
                    break;
                case PathVerb.Close:
                    sk.Close();
                    break;
            }
        }
        return sk;
    }

    private static SKBlendMode ToSk(BlendMode mode) => mode switch
    {
        BlendMode.Multiply => SKBlendMode.Multiply,
        BlendMode.Screen => SKBlendMode.Screen,
        BlendMode.Overlay => SKBlendMode.Overlay,
        BlendMode.Darken => SKBlendMode.Darken,
        BlendMode.Lighten => SKBlendMode.Lighten,
        BlendMode.ColorDodge => SKBlendMode.ColorDodge,
        BlendMode.ColorBurn => SKBlendMode.ColorBurn,
        BlendMode.HardLight => SKBlendMode.HardLight,
        BlendMode.SoftLight => SKBlendMode.SoftLight,
        BlendMode.Difference => SKBlendMode.Difference,
        BlendMode.Exclusion => SKBlendMode.Exclusion,
        BlendMode.Hue => SKBlendMode.Hue,
        BlendMode.Saturation => SKBlendMode.Saturation,
        BlendMode.Color => SKBlendMode.Color,
        BlendMode.Luminosity => SKBlendMode.Luminosity,
        _ => SKBlendMode.SrcOver,
    };

    private static SKColor ToSk(RgbColor c, double alpha = 1) => new(c.R8, c.G8, c.B8, (byte)Math.Clamp((int)(alpha * 255 + 0.5), 0, 255));

    // ------------------------------------------------------------------ paints

    /// <summary>Configures <paramref name="sk"/> for <paramref name="paint"/>; shaders are expressed relative to <paramref name="canvasMatrix"/>.</summary>
    private bool ApplyPaint(SKPaint sk, Paint paint, SKMatrix canvasMatrix, BlendMode blend)
    {
        sk.IsAntialias = true;
        sk.BlendMode = ToSk(blend);
        switch (paint)
        {
            case SolidPaint solid:
                sk.Color = ToSk(solid.Color, paint.Alpha);
                return true;
            case AxialShadingPaint or RadialShadingPaint or ImageShadingPaint:
            {
                var shader = CreateShadingShader((ShadingPaint)paint, canvasMatrix);
                if (shader is null) return false;
                sk.Shader = shader;
                sk.Color = new SKColor(0, 0, 0, (byte)Math.Clamp((int)(paint.Alpha * 255 + 0.5), 0, 255));
                return true;
            }
            case TilingPatternPaint tiling:
            {
                var shader = CreateTilingShader(tiling, canvasMatrix);
                if (shader is null) return false;
                sk.Shader = shader;
                sk.Color = new SKColor(0, 0, 0, (byte)Math.Clamp((int)(paint.Alpha * 255 + 0.5), 0, 255));
                return true;
            }
            case MeshShadingPaint mesh:
                // Meshes cannot be expressed as a shader: approximate with the average color.
                if (mesh.Colors.Length == 0) return false;
                float r = 0, g = 0, b = 0;
                foreach (var c in mesh.Colors)
                {
                    r += c.R;
                    g += c.G;
                    b += c.B;
                }
                sk.Color = ToSk(new RgbColor(r / mesh.Colors.Length, g / mesh.Colors.Length, b / mesh.Colors.Length), paint.Alpha);
                return true;
            default:
                return false;
        }
    }

    private static SKMatrix LocalMatrix(Matrix shadingToDevice, SKMatrix canvasMatrix, SKMatrix baseMatrix)
    {
        var toDevice = ToSk(shadingToDevice).PostConcat(baseMatrix);
        return canvasMatrix.TryInvert(out var inverse) ? toDevice.PostConcat(inverse) : toDevice;
    }

    private SKShader? CreateShadingShader(ShadingPaint paint, SKMatrix canvasMatrix)
    {
        var local = LocalMatrix(paint.ShadingToDevice, canvasMatrix, _base);
        switch (paint)
        {
            case AxialShadingPaint axial:
            {
                var (colors, positions, mode) = BuildStops(axial.Stops, axial.ExtendStart, axial.ExtendEnd);
                if (Math.Abs(axial.X1 - axial.X0) < 1e-9 && Math.Abs(axial.Y1 - axial.Y0) < 1e-9) return null;
                return SKShader.CreateLinearGradient(new SKPoint((float)axial.X0, (float)axial.Y0), new SKPoint((float)axial.X1, (float)axial.Y1),
                    colors, positions, mode, local);
            }
            case RadialShadingPaint radial:
            {
                var (colors, positions, mode) = BuildStops(radial.Stops, radial.ExtendStart, radial.ExtendEnd);
                return SKShader.CreateTwoPointConicalGradient(new SKPoint((float)radial.X0, (float)radial.Y0), (float)radial.R0,
                    new SKPoint((float)radial.X1, (float)radial.Y1), (float)radial.R1, colors, positions, mode, local);
            }
            case ImageShadingPaint img:
            {
                var image = GetImage(img.Image);
                if (image is null) return null;
                var imageToUnit = new SKMatrix(1f / img.Image.Width, 0, 0, 0, -1f / img.Image.Height, 1, 0, 0, 1);
                return image.ToShader(SKShaderTileMode.Clamp, SKShaderTileMode.Clamp, new SKSamplingOptions(SKFilterMode.Linear), imageToUnit.PostConcat(local));
            }
            default:
                return null;
        }
    }

    private static (SKColor[] Colors, float[] Positions, SKShaderTileMode Mode) BuildStops(ColorStop[] stops, bool extendStart, bool extendEnd)
    {
        var colors = new List<SKColor>(stops.Length + 2);
        var positions = new List<float>(stops.Length + 2);
        foreach (var s in stops)
        {
            colors.Add(ToSk(s.Color));
            positions.Add((float)Math.Clamp(s.Offset, 0, 1));
        }
        if (extendStart && extendEnd) return ([.. colors], [.. positions], SKShaderTileMode.Clamp);
        if (!extendStart && !extendEnd) return ([.. colors], [.. positions], SKShaderTileMode.Decal);
        // One-sided extension: transparent stop at the non-extended end (pdf.js approach).
        const float eps = 1e-4f;
        if (!extendStart)
        {
            positions[0] = Math.Max(positions[0], eps);
            colors.Insert(0, SKColors.Transparent);
            positions.Insert(0, 0);
        }
        if (!extendEnd)
        {
            positions[^1] = Math.Min(positions[^1], 1 - eps);
            colors.Add(SKColors.Transparent);
            positions.Add(1);
        }
        return ([.. colors], [.. positions], SKShaderTileMode.Clamp);
    }

    private SKShader? CreateTilingShader(TilingPatternPaint tiling, SKMatrix canvasMatrix)
    {
        var key = tiling.CacheKey ?? tiling;
        if (!_patternCells.TryGetValue(key, out var picture))
        {
            var bbox = tiling.BBox;
            var bounds = new SKRect((float)bbox.Left, (float)bbox.Bottom, (float)bbox.Right, (float)bbox.Top);
            using var recorder = new SKPictureRecorder();
            var recordingCanvas = recorder.BeginRecording(bounds);
            try
            {
                tiling.PaintCell(new SkiaRenderDevice(recordingCanvas));
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
            }
            picture = recorder.EndRecording();
            _patternCells[key] = picture;
        }
        var local = LocalMatrix(tiling.PatternToDevice, canvasMatrix, _base);
        var tile = new SKRect((float)tiling.BBox.Left, (float)tiling.BBox.Bottom, (float)(tiling.BBox.Left + tiling.XStep), (float)(tiling.BBox.Bottom + tiling.YStep));
        return picture.ToShader(SKShaderTileMode.Repeat, SKShaderTileMode.Repeat, SKFilterMode.Linear, local, tile);
    }

    // ------------------------------------------------------------------ images

    private static SKImage? GetImage(ImageData image)
    {
        if (image.DeviceCache is SKImage cached) return cached;
        SKImageInfo info = image.IsAlphaMask
            ? new SKImageInfo(image.Width, image.Height, SKColorType.Alpha8, SKAlphaType.Premul)
            : new SKImageInfo(image.Width, image.Height, SKColorType.Rgba8888, image.IsOpaque ? SKAlphaType.Opaque : SKAlphaType.Unpremul);
        var sk = SKImage.FromPixelCopy(info, image.Pixels, info.RowBytes);
        if (sk is not null) image.DeviceCache = sk;
        return sk;
    }

    private static SKSamplingOptions Sampling(ImageData image, SKMatrix total)
    {
        double scaleX = Math.Sqrt(total.ScaleX * total.ScaleX + total.SkewY * total.SkewY) * image.Width;
        double scaleY = Math.Sqrt(total.SkewX * total.SkewX + total.ScaleY * total.ScaleY) * image.Height;
        // Pixel-art upscaling of non-interpolated images keeps hard edges; everything else is filtered with mipmaps.
        if (!image.Interpolate && scaleX > image.Width * 3 && scaleY > image.Height * 3 && !image.IsAlphaMask)
            return new SKSamplingOptions(SKFilterMode.Nearest, SKMipmapMode.None);
        return new SKSamplingOptions(SKFilterMode.Linear, SKMipmapMode.Linear);
    }

    // ------------------------------------------------------------------ IRenderDevice

    public void SaveState() => _canvas.Save();

    public void RestoreState() => _canvas.Restore();

    public void ClipPath(PdfPath path, Matrix transform, FillRule rule)
    {
        using var sk = ToSkPath(path, rule);
        _canvas.SetMatrix(ToDevice(transform));
        _canvas.ClipPath(sk, SKClipOperation.Intersect, antialias: true);
    }

    public void FillPath(PdfPath path, Matrix transform, FillRule rule, Paint paint, BlendMode blendMode)
    {
        var matrix = ToDevice(transform);
        using var sk = ToSkPath(path, rule);
        using var p = new SKPaint { Style = SKPaintStyle.Fill };
        if (!ApplyPaint(p, paint, matrix, blendMode)) return;
        _canvas.SetMatrix(matrix);
        if (paint is ShadingPaint { Background: { } bg })
        {
            using var bgPaint = new SKPaint { Style = SKPaintStyle.Fill, IsAntialias = true, Color = ToSk(bg, paint.Alpha), BlendMode = ToSk(blendMode) };
            _canvas.DrawPath(sk, bgPaint);
        }
        if (paint is MeshShadingPaint mesh)
        {
            _canvas.Save();
            _canvas.ClipPath(sk, SKClipOperation.Intersect, true);
            DrawMesh(mesh, blendMode);
            _canvas.Restore();
            return;
        }
        _canvas.DrawPath(sk, p);
    }

    public void StrokePath(PdfPath path, Matrix transform, StrokeStyle style, Paint paint, BlendMode blendMode)
    {
        var matrix = ToDevice(transform);
        using var sk = ToSkPath(path, FillRule.NonZero);
        using var p = new SKPaint { Style = SKPaintStyle.Stroke };
        if (!ApplyPaint(p, paint, matrix, blendMode)) return;
        double scale = Math.Sqrt(Math.Abs(matrix.ScaleX * matrix.ScaleY - matrix.SkewX * matrix.SkewY));
        // Lines thinner than one device pixel are drawn as hairlines so they never disappear (like pdf.js).
        p.StrokeWidth = style.LineWidth * scale < 1 ? 0 : (float)style.LineWidth;
        p.StrokeCap = style.Cap switch { LineCap.Round => SKStrokeCap.Round, LineCap.Square => SKStrokeCap.Square, _ => SKStrokeCap.Butt };
        p.StrokeJoin = style.Join switch { LineJoin.Round => SKStrokeJoin.Round, LineJoin.Bevel => SKStrokeJoin.Bevel, _ => SKStrokeJoin.Miter };
        p.StrokeMiter = (float)Math.Max(1, style.MiterLimit);
        if (style.DashArray is { Length: > 0 } dash)
        {
            var intervals = dash.Length % 2 == 0 ? dash : [.. dash, .. dash];
            var f = intervals.Select(v => (float)Math.Max(v, 0.01)).ToArray();
            p.PathEffect = SKPathEffect.CreateDash(f, (float)style.DashPhase);
        }
        _canvas.SetMatrix(matrix);
        _canvas.DrawPath(sk, p);
    }

    public void DrawGlyph(PdfPath glyph, Matrix transform, Paint? fill, Paint? stroke, StrokeStyle? strokeStyle, BlendMode blendMode)
    {
        if (fill is null) return;
        var matrix = ToDevice(transform);
        if (glyph.DeviceCache is not SKPath sk)
        {
            sk = ToSkPath(glyph, FillRule.NonZero);
            glyph.DeviceCache = sk;
        }
        using var p = new SKPaint { Style = SKPaintStyle.Fill };
        if (!ApplyPaint(p, fill, matrix, blendMode)) return;
        _canvas.SetMatrix(matrix);
        _canvas.DrawPath(sk, p);
    }

    public void DrawImage(ImageData image, Matrix transform, double alpha, BlendMode blendMode)
    {
        var sk = GetImage(image);
        if (sk is null) return;
        var imageToUnit = new SKMatrix(1f / image.Width, 0, 0, 0, -1f / image.Height, 1, 0, 0, 1);
        var matrix = imageToUnit.PostConcat(ToDevice(transform));
        using var p = new SKPaint { IsAntialias = true, BlendMode = ToSk(blendMode), Color = new SKColor(0, 0, 0, (byte)Math.Clamp((int)(alpha * 255 + 0.5), 0, 255)) };
        _canvas.SetMatrix(matrix);
        _canvas.DrawImage(sk, 0, 0, Sampling(image, matrix), p);
    }

    public void FillMask(ImageData mask, Matrix transform, Paint paint, BlendMode blendMode)
    {
        var sk = GetImage(mask);
        if (sk is null) return;
        var imageToUnit = new SKMatrix(1f / mask.Width, 0, 0, 0, -1f / mask.Height, 1, 0, 0, 1);
        var matrix = imageToUnit.PostConcat(ToDevice(transform));
        using var p = new SKPaint();
        if (!ApplyPaint(p, paint, matrix, blendMode)) return;
        _canvas.SetMatrix(matrix);
        _canvas.DrawImage(sk, 0, 0, Sampling(mask, matrix), p);
    }

    public void PaintShading(ShadingPaint shading, BlendMode blendMode)
    {
        _canvas.Save();
        try
        {
            if (shading.BBox is { } bbox)
            {
                _canvas.SetMatrix(ToDevice(shading.ShadingToDevice));
                _canvas.ClipRect(new SKRect((float)bbox.Left, (float)bbox.Bottom, (float)bbox.Right, (float)bbox.Top), SKClipOperation.Intersect, true);
            }
            if (shading is MeshShadingPaint mesh)
            {
                DrawMesh(mesh, blendMode);
                return;
            }
            _canvas.ResetMatrix();
            var bounds = _canvas.LocalClipBounds;
            using var p = new SKPaint { Style = SKPaintStyle.Fill };
            if (!ApplyPaint(p, shading, SKMatrix.Identity, blendMode)) return;
            _canvas.DrawRect(bounds, p);
        }
        finally
        {
            _canvas.Restore();
        }
    }

    private void DrawMesh(MeshShadingPaint mesh, BlendMode blendMode)
    {
        int count = Math.Min(mesh.Positions.Length / 2, mesh.Colors.Length);
        count -= count % 3;
        if (count == 0) return;
        var points = new SKPoint[count];
        var colors = new SKColor[count];
        byte a = (byte)Math.Clamp((int)(mesh.Alpha * 255 + 0.5), 0, 255);
        for (int i = 0; i < count; i++)
        {
            points[i] = new SKPoint(mesh.Positions[2 * i], mesh.Positions[2 * i + 1]);
            colors[i] = ToSk(mesh.Colors[i], a / 255.0);
        }
        _canvas.SetMatrix(ToDevice(mesh.ShadingToDevice));
        using var p = new SKPaint { IsAntialias = true, BlendMode = ToSk(blendMode) };
        _canvas.DrawVertices(SKVertexMode.Triangles, points, null, colors, p);
    }

    public void BeginTransparencyGroup(PdfRect bbox, Matrix transform, double alpha, BlendMode blendMode, bool isolated, bool knockout)
    {
        using var p = new SKPaint { BlendMode = ToSk(blendMode), Color = new SKColor(0, 0, 0, (byte)Math.Clamp((int)(alpha * 255 + 0.5), 0, 255)) };
        _canvas.ResetMatrix();
        if (!bbox.IsEmpty)
        {
            var m = ToDevice(transform);
            var r = m.MapRect(new SKRect((float)bbox.Left, (float)bbox.Bottom, (float)bbox.Right, (float)bbox.Top));
            r.Inflate(2, 2);
            _canvas.SaveLayer(r, p);
        }
        else
        {
            _canvas.SaveLayer(p);
        }
    }

    public void EndTransparencyGroup() => _canvas.Restore();

    public void BeginSoftMask(SoftMask mask)
    {
        _canvas.SaveLayer();
        _softMasks.Push(mask);
    }

    public void EndSoftMask()
    {
        if (_softMasks.Count == 0) return;
        var mask = _softMasks.Pop();
        using var maskPaint = new SKPaint { BlendMode = SKBlendMode.DstIn };
        SKColorFilter? filter = mask.IsLuminosity ? SKColorFilter.CreateLumaColor() : null;
        if (mask.Transfer is { } transfer)
        {
            var table = new byte[256];
            for (int i = 0; i < 256; i++) table[i] = (byte)Math.Clamp((int)(transfer(i / 255.0) * 255 + 0.5), 0, 255);
            var tableFilter = SKColorFilter.CreateTable(table, null, null, null);
            filter = filter is null ? tableFilter : SKColorFilter.CreateCompose(tableFilter, filter);
        }
        maskPaint.ColorFilter = filter;
        _canvas.ResetMatrix();
        _canvas.SaveLayer(maskPaint);
        try
        {
            if (mask.IsLuminosity)
            {
                _canvas.ResetMatrix();
                _canvas.DrawColor(ToSk(mask.Backdrop), SKBlendMode.Src);
            }
            mask.RenderGroup(this);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
        }
        finally
        {
            _canvas.Restore(); // mask layer (DstIn)
            _canvas.Restore(); // content layer
        }
    }
}

/// <summary>Rasterizes pages to Skia bitmaps.</summary>
public static class PdfSkiaRenderer
{
    /// <summary>Pixel size of a page at <paramref name="scale"/> pixels per point with extra rotation.</summary>
    public static (int Width, int Height) GetPixelSize(Core.PdfPage page, double scale, int rotation)
    {
        bool swap = ((rotation % 360 + 360) % 360) % 180 != 0;
        double w = swap ? page.Height : page.Width, h = swap ? page.Width : page.Height;
        return (Math.Max(1, (int)Math.Ceiling(w * scale - 0.01)), Math.Max(1, (int)Math.Ceiling(h * scale - 0.01)));
    }

    /// <summary>
    /// Renders a page (or the <paramref name="region"/> of it, in pixels of the full rendering) into a new BGRA bitmap.
    /// </summary>
    public static SKBitmap Render(Core.PdfPage page, double scale, int rotation = 0, SKRectI? region = null,
        PdfRenderOptions? options = null, SKColor? background = null, CancellationToken cancellationToken = default)
    {
        var (fullW, fullH) = GetPixelSize(page, scale, rotation);
        var r = region ?? new SKRectI(0, 0, fullW, fullH);
        int w = Math.Max(1, r.Width), h = Math.Max(1, r.Height);
        var bitmap = new SKBitmap(new SKImageInfo(w, h, SKColorType.Bgra8888, SKAlphaType.Premul));
        try
        {
            using var canvas = new SKCanvas(bitmap);
            canvas.Clear(background ?? SKColors.White);
            var device = new SkiaRenderDevice(canvas, SKMatrix.CreateTranslation(-r.Left, -r.Top));
            PdfPageRenderer.Render(page, device, page.GetDisplayMatrix(scale, rotation), options, cancellationToken);
            canvas.Flush();
            return bitmap;
        }
        catch
        {
            bitmap.Dispose();
            throw;
        }
    }

    /// <summary>Renders a page and encodes it as PNG.</summary>
    public static byte[] RenderPng(Core.PdfPage page, double scale, int rotation = 0, CancellationToken cancellationToken = default)
    {
        using var bitmap = Render(page, scale, rotation, cancellationToken: cancellationToken);
        using var image = SKImage.FromBitmap(bitmap);
        using var data = image.Encode(SKEncodedImageFormat.Png, 100);
        return data.ToArray();
    }

    internal static IntPtr Pixels(SKBitmap bitmap) => bitmap.GetPixels();

    internal static int CopyTo(SKBitmap bitmap, Span<byte> destination)
    {
        var span = bitmap.GetPixelSpan();
        span.CopyTo(destination);
        return span.Length;
    }

    internal static GCHandle Pin(byte[] data) => GCHandle.Alloc(data, GCHandleType.Pinned);
}
