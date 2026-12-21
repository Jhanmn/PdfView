using PdfViewer.Core.Fonts;
using PdfViewer.Core.Graphics;
using PdfViewer.Core.Objects;
using PdfViewer.Core.Parsing;

namespace PdfViewer.Core.Rendering;

/// <summary>Options for <see cref="PdfPageRenderer"/>.</summary>
public sealed class PdfRenderOptions
{
    public static readonly PdfRenderOptions Default = new();

    /// <summary>Draw annotation appearance streams (form fields, highlights, stamps ...).</summary>
    public bool RenderAnnotations { get; init; } = true;
}

/// <summary>Renders pages onto an <see cref="IRenderDevice"/>.</summary>
public static class PdfPageRenderer
{
    /// <summary>Interprets the page (and its annotation appearances) using <paramref name="pageToDevice"/> as initial transform.</summary>
    public static void Render(PdfPage page, IRenderDevice device, Matrix pageToDevice, PdfRenderOptions? options = null, CancellationToken cancellationToken = default)
    {
        options ??= PdfRenderOptions.Default;
        var interpreter = new ContentInterpreter(page.Document, device, pageToDevice, cancellationToken);
        device.SaveState();
        try
        {
            var clip = new PdfPath();
            var box = page.CropBox;
            clip.Rectangle(box.Left, box.Bottom, box.Width, box.Height);
            device.ClipPath(clip, pageToDevice, FillRule.NonZero);
            interpreter.Run(page.GetContentData(), page.Resources);
            if (options.RenderAnnotations && device.WantsGraphics)
            {
                foreach (var annot in page.Annotations)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    if (annot.IsHidden || annot.Subtype is "Popup" or "Link") continue;
                    interpreter.RunAnnotation(annot);
                }
            }
        }
        finally
        {
            device.RestoreState();
        }
    }
}

/// <summary>
/// Content stream interpreter (ISO 32000-1, 8-9): executes operators against a render device.
/// Combines the roles of pdf.js' PartialEvaluator and CanvasGraphics.
/// </summary>
internal sealed class ContentInterpreter
{
    private sealed class State
    {
        public Matrix Ctm;
        public ColorSpace StrokeCs = ColorSpace.DeviceGray, FillCs = ColorSpace.DeviceGray;
        public double[] StrokeColor = [0], FillColor = [0];
        public PdfObject? StrokePattern, FillPattern;
        public double LineWidth = 1, MiterLimit = 10, DashPhase;
        public LineCap Cap;
        public LineJoin Join;
        public double[]? Dash;
        public double StrokeAlpha = 1, FillAlpha = 1;
        public BlendMode Blend;
        public PdfFont? Font;
        public double FontSize = 0, CharSpacing, WordSpacing, HScale = 1, Leading, Rise;
        public TextRenderMode TextMode;
        public int SoftMasks; // number of soft masks begun at this state level

        public State Clone()
        {
            var s = (State)MemberwiseClone();
            s.SoftMasks = 0;
            return s;
        }
    }

    private const int MaxDepth = 24;
    private readonly PdfDocument _document;
    private readonly IRenderDevice _device;
    private readonly CancellationToken _ct;
    private readonly bool _wantsGraphics;
    private readonly Stack<State> _stack = new();
    private readonly HashSet<PdfStream> _activeForms = new(ReferenceEqualityComparer.Instance);
    private State _s;
    private PdfPath _path = new();
    private FillRule? _pendingClip;
    private Matrix _tm = Matrix.Identity, _tlm = Matrix.Identity;
    private PdfPath? _textClip;
    private Matrix _patternBase;
    private int _hiddenDepth;
    private readonly Stack<bool> _markedContent = new();
    private int _depth;
    private int _ignoreColorOps;
    private int _opCount;

    public ContentInterpreter(PdfDocument document, IRenderDevice device, Matrix initialCtm, CancellationToken ct)
    {
        _document = document;
        _device = device;
        _ct = ct;
        _wantsGraphics = device.WantsGraphics;
        _s = new State { Ctm = initialCtm };
        _patternBase = initialCtm;
    }

    private bool Visible => _hiddenDepth == 0;

    public void Run(byte[] content, PdfDictionary? resources)
    {
        Execute(content, resources);
        while (_stack.Count > 0) PopState();
        EndSoftMasks(_s);
    }

    // ------------------------------------------------------------------ state

    private void PushState()
    {
        _stack.Push(_s);
        _s = _s.Clone();
        _device.SaveState();
    }

    private void PopState()
    {
        if (_stack.Count == 0) return;
        EndSoftMasks(_s);
        _device.RestoreState();
        _s = _stack.Pop();
    }

    private void EndSoftMasks(State s)
    {
        while (s.SoftMasks > 0)
        {
            _device.EndSoftMask();
            s.SoftMasks--;
        }
    }

    // ------------------------------------------------------------------ execution

    private void Execute(byte[] content, PdfDictionary? resources)
    {
        if (content.Length == 0) return;
        var parser = new Parser(new Lexer(content, knownCommands: ContentOperators.Known), _document.XRef);
        var operands = new List<PdfObject>(16);
        int stackDepthAtStart = _stack.Count;
        int errors = 0;
        while (true)
        {
            PdfObject obj;
            try
            {
                obj = parser.GetObject();
            }
            catch (PdfFormatException)
            {
                if (++errors > 1000) break;
                operands.Clear();
                continue;
            }
            if (ReferenceEquals(obj, PdfKeyword.Eof)) break;
            if (obj is PdfKeyword op)
            {
                if ((++_opCount & 255) == 0) _ct.ThrowIfCancellationRequested();
                try
                {
                    ExecuteOperator(op.Value, operands, resources);
                }
                catch (Exception ex) when (ex is not OperationCanceledException && ex is not OutOfMemoryException)
                {
                    // Skip broken operators like pdf.js (ignoreErrors).
                    if (++errors > 1000) break;
                }
                operands.Clear();
            }
            else
            {
                if (operands.Count < 64) operands.Add(obj);
            }
        }
        // Unbalanced q inside this stream: restore to where we started.
        while (_stack.Count > stackDepthAtStart) PopState();
    }

    private static double Num(List<PdfObject> ops, int i) => i < ops.Count && ops[i] is PdfNumber n ? n.Value : 0;

    private void ExecuteOperator(string op, List<PdfObject> ops, PdfDictionary? resources)
    {
        switch (op)
        {
            // ---------------- graphics state
            case "q":
                if (_stack.Count < 512) PushState();
                break;
            case "Q":
                PopState();
                break;
            case "cm":
                if (ops.Count >= 6) _s.Ctm = new Matrix(Num(ops, 0), Num(ops, 1), Num(ops, 2), Num(ops, 3), Num(ops, 4), Num(ops, 5)) * _s.Ctm;
                break;
            case "w":
                _s.LineWidth = Math.Abs(Num(ops, 0));
                break;
            case "J":
                _s.Cap = (LineCap)Math.Clamp((int)Num(ops, 0), 0, 2);
                break;
            case "j":
                _s.Join = (LineJoin)Math.Clamp((int)Num(ops, 0), 0, 2);
                break;
            case "M":
                _s.MiterLimit = Math.Max(1, Num(ops, 0));
                break;
            case "d":
                if (ops.Count >= 2 && ops[0] is PdfArray dash)
                {
                    var arr = dash.ToDoubleArray();
                    _s.Dash = arr.Length == 0 || arr.All(v => v <= 0) || arr.Any(v => v < 0) ? null : arr;
                    _s.DashPhase = Num(ops, 1);
                }
                break;
            case "ri":
            case "i":
                break;
            case "gs":
                if (ops.Count > 0 && ops[0] is PdfName gsName && resources?.GetDictionary(PdfName.ExtGState)?.GetDictionary(gsName) is { } gs)
                    ApplyExtGState(gs, resources);
                break;

            // ---------------- path construction
            case "m":
                _path.MoveTo(Num(ops, 0), Num(ops, 1));
                break;
            case "l":
                _path.LineTo(Num(ops, 0), Num(ops, 1));
                break;
            case "c":
                _path.CurveTo(Num(ops, 0), Num(ops, 1), Num(ops, 2), Num(ops, 3), Num(ops, 4), Num(ops, 5));
                break;
            case "v":
            {
                var (cx, cy) = _path.CurrentPoint;
                _path.CurveTo(cx, cy, Num(ops, 0), Num(ops, 1), Num(ops, 2), Num(ops, 3));
                break;
            }
            case "y":
                _path.CurveTo(Num(ops, 0), Num(ops, 1), Num(ops, 2), Num(ops, 3), Num(ops, 2), Num(ops, 3));
                break;
            case "h":
                _path.ClosePath();
                break;
            case "re":
                _path.Rectangle(Num(ops, 0), Num(ops, 1), Num(ops, 2), Num(ops, 3));
                break;

            // ---------------- path painting
            case "S":
                PaintPath(fill: false, stroke: true, FillRule.NonZero, close: false);
                break;
            case "s":
                PaintPath(fill: false, stroke: true, FillRule.NonZero, close: true);
                break;
            case "f":
            case "F":
                PaintPath(fill: true, stroke: false, FillRule.NonZero, close: false);
                break;
            case "f*":
                PaintPath(fill: true, stroke: false, FillRule.EvenOdd, close: false);
                break;
            case "B":
                PaintPath(fill: true, stroke: true, FillRule.NonZero, close: false);
                break;
            case "B*":
                PaintPath(fill: true, stroke: true, FillRule.EvenOdd, close: false);
                break;
            case "b":
                PaintPath(fill: true, stroke: true, FillRule.NonZero, close: true);
                break;
            case "b*":
                PaintPath(fill: true, stroke: true, FillRule.EvenOdd, close: true);
                break;
            case "n":
                PaintPath(fill: false, stroke: false, FillRule.NonZero, close: false);
                break;
            case "W":
                _pendingClip = FillRule.NonZero;
                break;
            case "W*":
                _pendingClip = FillRule.EvenOdd;
                break;

            // ---------------- color
            case "CS":
                if (_ignoreColorOps == 0 && ops.Count > 0) SetColorSpace(ops[0], resources, stroke: true);
                break;
            case "cs":
                if (_ignoreColorOps == 0 && ops.Count > 0) SetColorSpace(ops[0], resources, stroke: false);
                break;
            case "SC":
            case "SCN":
                if (_ignoreColorOps == 0) SetColor(ops, resources, stroke: true);
                break;
            case "sc":
            case "scn":
                if (_ignoreColorOps == 0) SetColor(ops, resources, stroke: false);
                break;
            case "G":
                if (_ignoreColorOps == 0) SetDeviceColor(ColorSpace.DeviceGray, ops, stroke: true);
                break;
            case "g":
                if (_ignoreColorOps == 0) SetDeviceColor(ColorSpace.DeviceGray, ops, stroke: false);
                break;
            case "RG":
                if (_ignoreColorOps == 0) SetDeviceColor(ColorSpace.DeviceRgb, ops, stroke: true);
                break;
            case "rg":
                if (_ignoreColorOps == 0) SetDeviceColor(ColorSpace.DeviceRgb, ops, stroke: false);
                break;
            case "K":
                if (_ignoreColorOps == 0) SetDeviceColor(ColorSpace.DeviceCmyk, ops, stroke: true);
                break;
            case "k":
                if (_ignoreColorOps == 0) SetDeviceColor(ColorSpace.DeviceCmyk, ops, stroke: false);
                break;

            // ---------------- text
            case "BT":
                _tm = _tlm = Matrix.Identity;
                _textClip = null;
                break;
            case "ET":
                if (_textClip is not null)
                {
                    if (_wantsGraphics) _device.ClipPath(_textClip, Matrix.Identity, FillRule.NonZero);
                    _textClip = null;
                }
                break;
            case "Tc":
                _s.CharSpacing = Num(ops, 0);
                break;
            case "Tw":
                _s.WordSpacing = Num(ops, 0);
                break;
            case "Tz":
                _s.HScale = Num(ops, 0) / 100;
                break;
            case "TL":
                _s.Leading = Num(ops, 0);
                break;
            case "Tf":
                if (ops.Count >= 2)
                {
                    _s.FontSize = Num(ops, 1);
                    if (ops[0] is PdfName fontName) _s.Font = LoadFont(resources?.GetDictionary(PdfName.Font)?.GetDictionary(fontName));
                }
                break;
            case "Tr":
                _s.TextMode = (TextRenderMode)Math.Clamp((int)Num(ops, 0), 0, 7);
                break;
            case "Ts":
                _s.Rise = Num(ops, 0);
                break;
            case "Td":
                _tlm = Matrix.Translation(Num(ops, 0), Num(ops, 1)) * _tlm;
                _tm = _tlm;
                break;
            case "TD":
                _s.Leading = -Num(ops, 1);
                _tlm = Matrix.Translation(Num(ops, 0), Num(ops, 1)) * _tlm;
                _tm = _tlm;
                break;
            case "Tm":
                if (ops.Count >= 6) _tm = _tlm = new Matrix(Num(ops, 0), Num(ops, 1), Num(ops, 2), Num(ops, 3), Num(ops, 4), Num(ops, 5));
                break;
            case "T*":
                NextLine();
                break;
            case "Tj":
                if (ops.Count > 0 && ops[0] is PdfString tj) ShowText(tj.Bytes, resources);
                break;
            case "'":
                NextLine();
                if (ops.Count > 0 && ops[^1] is PdfString q1) ShowText(q1.Bytes, resources);
                break;
            case "\"":
                if (ops.Count >= 3)
                {
                    _s.WordSpacing = Num(ops, 0);
                    _s.CharSpacing = Num(ops, 1);
                }
                NextLine();
                if (ops.Count > 0 && ops[^1] is PdfString q2) ShowText(q2.Bytes, resources);
                break;
            case "TJ":
                if (ops.Count > 0 && ops[0] is PdfArray tjArray) ShowTextArray(tjArray, resources);
                break;
            case "d0":
                break;
            case "d1":
                _ignoreColorOps++;
                break;

            // ---------------- XObjects, images, shading
            case "Do":
                if (ops.Count > 0 && ops[0] is PdfName xName && resources?.GetDictionary(PdfName.XObject)?.Get(xName) is PdfStream xobj)
                    DoXObject(xobj, resources);
                break;
            case "EI":
                if (ops.Count > 0 && ops[0] is PdfStream inline && Visible && _wantsGraphics) DrawImage(inline, resources, cacheable: false);
                break;
            case "sh":
                if (ops.Count > 0 && ops[0] is PdfName shName && Visible && _wantsGraphics && resources?.GetDictionary(PdfName.Shading)?.Get(shName) is { } shading)
                {
                    var paint = ShadingFactory.Create(shading, resources, _s.Ctm, forPattern: false, _s.FillAlpha);
                    if (paint is not null) _device.PaintShading(paint, _s.Blend);
                }
                break;

            // ---------------- marked content / optional content
            case "BMC":
                _markedContent.Push(false);
                break;
            case "BDC":
            {
                bool hide = false;
                if (ops.Count >= 2 && ops[0] is PdfName { Value: "OC" })
                {
                    var props = ops[1] switch
                    {
                        PdfName pn => resources?.GetDictionary(PdfName.Properties)?.GetDictionary(pn),
                        PdfDictionary pd => pd,
                        _ => null,
                    };
                    hide = props is not null && !_document.OptionalContent.IsVisible(props);
                }
                _markedContent.Push(hide);
                if (hide) _hiddenDepth++;
                break;
            }
            case "EMC":
                if (_markedContent.Count > 0 && _markedContent.Pop()) _hiddenDepth--;
                break;
            case "MP":
            case "DP":
            case "BX":
            case "EX":
                break;
        }
    }

    // ------------------------------------------------------------------ paths

    private StrokeStyle CurrentStrokeStyle()
    {
        double[]? dash = _s.Dash;
        return new StrokeStyle(_s.LineWidth, _s.Cap, _s.Join, _s.MiterLimit, dash, _s.DashPhase);
    }

    private void PaintPath(bool fill, bool stroke, FillRule rule, bool close)
    {
        if (close) _path.ClosePath();
        if (_wantsGraphics && Visible && !_path.IsEmpty)
        {
            if (fill && GetPaint(stroke: false) is { } fillPaint) _device.FillPath(_path, _s.Ctm, rule, fillPaint, _s.Blend);
            if (stroke && GetPaint(stroke: true) is { } strokePaint) _device.StrokePath(_path, _s.Ctm, CurrentStrokeStyle(), strokePaint, _s.Blend);
        }
        if (_pendingClip is { } clipRule)
        {
            if (_wantsGraphics) _device.ClipPath(_path, _s.Ctm, clipRule);
            _pendingClip = null;
        }
        _path = new PdfPath();
    }

    // ------------------------------------------------------------------ color

    private void SetColorSpace(PdfObject csObj, PdfDictionary? resources, bool stroke)
    {
        ColorSpace cs;
        try
        {
            cs = ColorSpace.Parse(csObj, resources);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            cs = ColorSpace.DeviceGray;
        }
        var initial = new double[Math.Max(1, cs.ComponentCount)];
        cs.GetInitialColor(initial);
        if (stroke)
        {
            _s.StrokeCs = cs;
            _s.StrokeColor = initial;
            _s.StrokePattern = null;
        }
        else
        {
            _s.FillCs = cs;
            _s.FillColor = initial;
            _s.FillPattern = null;
        }
    }

    private void SetColor(List<PdfObject> ops, PdfDictionary? resources, bool stroke)
    {
        var cs = stroke ? _s.StrokeCs : _s.FillCs;
        PdfObject? pattern = null;
        int count = ops.Count;
        if (cs is PatternColorSpace && count > 0 && ops[^1] is PdfName patternName)
        {
            pattern = resources?.GetDictionary(PdfName.Pattern)?.Get(patternName);
            count--;
        }
        var comps = new double[Math.Max(count, 1)];
        for (int i = 0; i < count; i++) comps[i] = ops[i] is PdfNumber n ? n.Value : 0;
        if (cs is not PatternColorSpace && count != cs.ComponentCount)
        {
            // Wrong operand count: infer a device space like pdf.js does for broken files.
            cs = count switch { 1 => ColorSpace.DeviceGray, 3 => ColorSpace.DeviceRgb, 4 => ColorSpace.DeviceCmyk, _ => cs };
            if (stroke) _s.StrokeCs = cs;
            else _s.FillCs = cs;
        }
        if (stroke)
        {
            _s.StrokeColor = comps;
            _s.StrokePattern = pattern;
        }
        else
        {
            _s.FillColor = comps;
            _s.FillPattern = pattern;
        }
    }

    private void SetDeviceColor(ColorSpace cs, List<PdfObject> ops, bool stroke)
    {
        var comps = new double[cs.ComponentCount];
        for (int i = 0; i < comps.Length; i++) comps[i] = Num(ops, i);
        if (stroke)
        {
            _s.StrokeCs = cs;
            _s.StrokeColor = comps;
            _s.StrokePattern = null;
        }
        else
        {
            _s.FillCs = cs;
            _s.FillColor = comps;
            _s.FillPattern = null;
        }
    }

    private Paint? GetPaint(bool stroke)
    {
        var cs = stroke ? _s.StrokeCs : _s.FillCs;
        var color = stroke ? _s.StrokeColor : _s.FillColor;
        double alpha = stroke ? _s.StrokeAlpha : _s.FillAlpha;
        if (cs is PatternColorSpace pcs)
        {
            var pattern = stroke ? _s.StrokePattern : _s.FillPattern;
            if (pattern is null) return null;
            return CreatePatternPaint(pattern, pcs, color, alpha);
        }
        if (cs is AlternateColorSpace { IsNone: true }) return null;
        RgbColor rgb;
        try
        {
            rgb = cs.ToRgb(color.Length >= cs.ComponentCount ? color : Pad(color, cs.ComponentCount));
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            rgb = RgbColor.Black;
        }
        return new SolidPaint(rgb) { Alpha = alpha };
    }

    private static double[] Pad(double[] c, int n)
    {
        var r = new double[n];
        Array.Copy(c, r, Math.Min(c.Length, n));
        return r;
    }

    private Paint? CreatePatternPaint(PdfObject patternObj, PatternColorSpace pcs, double[] color, double alpha)
    {
        var dict = patternObj.AsDictionary();
        if (dict is null) return null;
        var patternMatrix = Matrix.FromArray(dict.GetArray(PdfName.Matrix));
        var toDevice = patternMatrix * _patternBase;
        int type = dict.GetInt(PdfName.PatternType);
        if (type == 2)
        {
            var shading = dict.Get(PdfName.Shading);
            if (shading is null) return null;
            double a = alpha;
            if (dict.GetDictionary(PdfName.ExtGState) is { } egs && egs.Get(PdfName.ca) is PdfNumber ca) a *= ca.Value;
            try
            {
                return ShadingFactory.Create(shading, null, toDevice, forPattern: true, a);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                return null;
            }
        }
        if (type != 1 || patternObj is not PdfStream stream) return null;
        var bbox = PdfRect.FromArray(dict.GetArray(PdfName.BBox)) ?? new PdfRect(0, 0, 1, 1);
        double xStep = dict.GetNumber(PdfName.XStep, bbox.Width), yStep = dict.GetNumber(PdfName.YStep, bbox.Height);
        if (xStep == 0 || yStep == 0 || bbox.IsEmpty) return null;
        bool uncolored = dict.GetInt(PdfName.PaintType, 1) == 2;
        RgbColor? fixedColor = null;
        if (uncolored)
        {
            var baseCs = pcs.BaseSpace ?? ColorSpace.DeviceGray;
            fixedColor = baseCs.ToRgb(color.Length >= baseCs.ComponentCount ? color : Pad(color, baseCs.ComponentCount));
        }
        var resources = dict.GetDictionary(PdfName.Resources);
        var document = _document;
        var ct = _ct;
        int depth = _depth;
        return new TilingPatternPaint
        {
            PatternToDevice = toDevice,
            BBox = bbox,
            XStep = Math.Abs(xStep),
            YStep = Math.Abs(yStep),
            Alpha = alpha,
            CacheKey = fixedColor is null ? stream : (stream, fixedColor),
            PaintCell = device =>
            {
                if (depth >= MaxDepth) return;
                var cell = new ContentInterpreter(document, device, Matrix.Identity, ct) { _depth = depth + 1 };
                if (fixedColor is { } fc)
                {
                    cell._s.FillCs = cell._s.StrokeCs = ColorSpace.DeviceRgb;
                    cell._s.FillColor = cell._s.StrokeColor = [fc.R, fc.G, fc.B];
                    cell._ignoreColorOps = 1;
                }
                var clip = new PdfPath();
                clip.Rectangle(bbox.Left, bbox.Bottom, bbox.Width, bbox.Height);
                device.ClipPath(clip, Matrix.Identity, FillRule.NonZero);
                byte[] data;
                try
                {
                    data = stream.GetData();
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    return;
                }
                cell.Run(data, resources);
            },
        };
    }

    // ------------------------------------------------------------------ ExtGState

    private void ApplyExtGState(PdfDictionary gs, PdfDictionary? resources)
    {
        foreach (var key in gs.Keys)
        {
            var value = gs.Get(key);
            switch (key.Value)
            {
                case "LW":
                    _s.LineWidth = Math.Abs(value.AsNumber(1));
                    break;
                case "LC":
                    _s.Cap = (LineCap)Math.Clamp(value.AsInt(), 0, 2);
                    break;
                case "LJ":
                    _s.Join = (LineJoin)Math.Clamp(value.AsInt(), 0, 2);
                    break;
                case "ML":
                    _s.MiterLimit = Math.Max(1, value.AsNumber(10));
                    break;
                case "D":
                    if (value is PdfArray { Count: 2 } d && d[0] is PdfArray dashArr)
                    {
                        var arr = dashArr.ToDoubleArray();
                        _s.Dash = arr.Length == 0 || arr.All(v => v <= 0) ? null : arr;
                        _s.DashPhase = d.GetNumber(1);
                    }
                    break;
                case "Font":
                    if (value is PdfArray { Count: 2 } f && f[0] is PdfDictionary fontDict)
                    {
                        _s.Font = LoadFont(fontDict);
                        _s.FontSize = f.GetNumber(1);
                    }
                    break;
                case "CA":
                    _s.StrokeAlpha = Math.Clamp(value.AsNumber(1), 0, 1);
                    break;
                case "ca":
                    _s.FillAlpha = Math.Clamp(value.AsNumber(1), 0, 1);
                    break;
                case "BM":
                    _s.Blend = ParseBlendMode(value);
                    break;
                case "SMask":
                    if (value is PdfDictionary smask) BeginSoftMask(smask, resources);
                    else if (_s.SoftMasks > 0) EndSoftMasks(_s);
                    break;
            }
        }
    }

    private static BlendMode ParseBlendMode(PdfObject? value)
    {
        var name = value switch
        {
            PdfName n => n.Value,
            PdfArray { Count: > 0 } a => (a[0] as PdfName)?.Value,
            _ => null,
        };
        return name switch
        {
            "Multiply" => BlendMode.Multiply,
            "Screen" => BlendMode.Screen,
            "Overlay" => BlendMode.Overlay,
            "Darken" => BlendMode.Darken,
            "Lighten" => BlendMode.Lighten,
            "ColorDodge" => BlendMode.ColorDodge,
            "ColorBurn" => BlendMode.ColorBurn,
            "HardLight" => BlendMode.HardLight,
            "SoftLight" => BlendMode.SoftLight,
            "Difference" => BlendMode.Difference,
            "Exclusion" => BlendMode.Exclusion,
            "Hue" => BlendMode.Hue,
            "Saturation" => BlendMode.Saturation,
            "Color" => BlendMode.Color,
            "Luminosity" => BlendMode.Luminosity,
            _ => BlendMode.Normal,
        };
    }

    private void BeginSoftMask(PdfDictionary smask, PdfDictionary? resources)
    {
        if (!_wantsGraphics || smask.Get(PdfName.G) is not PdfStream group) return;
        EndSoftMasks(_s);
        bool luminosity = smask.GetName(PdfName.S)?.Value == "Luminosity";
        var backdrop = RgbColor.Black;
        var groupDict = group.Dictionary.GetDictionary(PdfName.Group);
        if (smask.GetArray(PdfName.BC) is { } bc && bc.Count > 0)
        {
            try
            {
                var groupCs = groupDict?.Get(PdfName.CS) is { } gcs ? ColorSpace.Parse(gcs, group.Dictionary.GetDictionary(PdfName.Resources)) : null;
                groupCs ??= bc.Count switch { 1 => ColorSpace.DeviceGray, 4 => ColorSpace.DeviceCmyk, _ => ColorSpace.DeviceRgb };
                backdrop = groupCs.ToRgb(Pad(bc.ToDoubleArray(), groupCs.ComponentCount));
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
            }
        }
        Func<double, double>? transfer = null;
        if (smask.Get(PdfName.TR) is { } tr and not PdfName)
        {
            try
            {
                var fn = PdfFunction.Parse(tr);
                transfer = v =>
                {
                    Span<double> o = stackalloc double[4];
                    fn.Evaluate([v], o);
                    return o[0];
                };
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
            }
        }
        var ctm = _s.Ctm;
        var document = _document;
        var ct = _ct;
        int depth = _depth;
        _device.BeginSoftMask(new SoftMask
        {
            IsLuminosity = luminosity,
            Backdrop = backdrop,
            Transfer = transfer,
            RenderGroup = device =>
            {
                if (depth >= MaxDepth) return;
                var maskInterpreter = new ContentInterpreter(document, device, ctm, ct) { _depth = depth + 1 };
                maskInterpreter.RunForm(group, null, isSoftMaskGroup: true);
                maskInterpreter.Run([], null);
            },
        });
        _s.SoftMasks++;
    }

    // ------------------------------------------------------------------ text

    private PdfFont? LoadFont(PdfDictionary? dict) => dict is null ? null : _document.Fonts.Get(dict);

    private void NextLine()
    {
        _tlm = Matrix.Translation(0, -_s.Leading) * _tlm;
        _tm = _tlm;
    }

    private void ShowTextArray(PdfArray array, PdfDictionary? resources)
    {
        var font = _s.Font;
        bool vertical = font?.IsVertical ?? false;
        for (int i = 0; i < array.Count; i++)
        {
            switch (array[i])
            {
                case PdfString s:
                    ShowText(s.Bytes, resources);
                    break;
                case PdfNumber n:
                    double adjust = -n.Value / 1000 * _s.FontSize;
                    if (vertical) _tm = Matrix.Translation(0, adjust) * _tm;
                    else _tm = Matrix.Translation(adjust * _s.HScale, 0) * _tm;
                    break;
            }
        }
    }

    private void ShowText(byte[] bytes, PdfDictionary? resources)
    {
        var font = _s.Font ??= _document.Fonts.Get(new PdfDictionary());
        if (bytes.Length == 0) return;
        double fontSize = _s.FontSize, hscale = _s.HScale;
        var mode = _s.TextMode;
        bool vertical = font.IsVertical;
        bool doFill = mode is TextRenderMode.Fill or TextRenderMode.FillStroke or TextRenderMode.FillClip or TextRenderMode.FillStrokeClip;
        bool doStroke = mode is TextRenderMode.Stroke or TextRenderMode.FillStroke or TextRenderMode.StrokeClip or TextRenderMode.FillStrokeClip;
        bool doClip = mode >= TextRenderMode.FillClip;
        bool paint = _wantsGraphics && Visible;
        Paint? fillPaint = paint && doFill ? GetPaint(stroke: false) : null;
        Paint? strokePaint = paint && doStroke ? GetPaint(stroke: true) : null;
        var strokeStyle = strokePaint is not null ? CurrentStrokeStyle() : null;
        var textScale = new Matrix(fontSize * hscale, 0, 0, fontSize, 0, _s.Rise);
        var type3 = font as Type3Font;

        int pos = 0;
        while (pos < bytes.Length)
        {
            var (code, length) = font.ReadCode(bytes, pos);
            pos += Math.Max(1, length);
            bool isSpace = font.IsWordSpace(code, length);
            double w0 = font.GetWidth(code);

            Matrix glyphToText = textScale;
            double vx = 0, vy = 0, w1y = 0;
            if (vertical)
            {
                (w1y, vx, vy) = font.GetVerticalMetrics(code);
                glyphToText = Matrix.Translation(-vx, -vy) * textScale;
            }
            var textToUser = glyphToText * _tm;
            var trm = textToUser * _s.Ctm;

            if (type3 is not null)
            {
                if (paint) ShowType3Glyph(type3, code, textToUser, resources);
            }
            else if (paint || doClip)
            {
                var glyph = font.GetGlyph(code);
                if (glyph is not null && !glyph.IsEmpty)
                {
                    if (fillPaint is not null) _device.DrawGlyph(glyph, trm, fillPaint, null, null, _s.Blend);
                    if (strokePaint is not null) _device.StrokePath(glyph.Transform(textToUser), _s.Ctm, strokeStyle!, strokePaint, _s.Blend);
                    if (doClip && _wantsGraphics)
                    {
                        _textClip ??= new PdfPath();
                        glyph.AppendTo(_textClip, trm);
                    }
                }
            }

            if (Visible)
            {
                double advanceX = vertical ? 0 : w0;
                double asc = font.Ascent, desc = font.Descent;
                var unitToDevice = Matrix.Scaling(1, 1) * trm;
                var (x1, y1) = vertical ? unitToDevice.Transform(-0.5 + vx, vy - 1) : unitToDevice.Transform(0, desc);
                var (x2, y2) = vertical ? unitToDevice.Transform(0.5 + vx, vy - 1) : unitToDevice.Transform(advanceX, desc);
                var (x3, y3) = vertical ? unitToDevice.Transform(0.5 + vx, vy) : unitToDevice.Transform(advanceX, asc);
                var (x4, y4) = vertical ? unitToDevice.Transform(-0.5 + vx, vy) : unitToDevice.Transform(0, asc);
                _device.OnTextGlyph(new TextGlyph(font.GetUnicode(code), x1, y1, x2, y2, x3, y3, x4, y4,
                    Math.Abs(fontSize) * _tm.ExpansionFactor * _s.Ctm.ExpansionFactor, isSpace, vertical));
            }

            double spacing = _s.CharSpacing + (isSpace ? _s.WordSpacing : 0);
            if (vertical) _tm = Matrix.Translation(0, w1y * fontSize + spacing) * _tm;
            else _tm = Matrix.Translation((w0 * fontSize + spacing) * hscale, 0) * _tm;
        }
    }

    private void ShowType3Glyph(Type3Font font, int code, Matrix textToUser, PdfDictionary? resources)
    {
        var proc = font.GetCharProc(code);
        if (proc is null || _depth >= MaxDepth || !_activeForms.Add(proc)) return;
        try
        {
            byte[] data = proc.GetData();
            var savedTm = _tm;
            var savedTlm = _tlm;
            PushState();
            _s.Ctm = font.FontMatrix * textToUser * _s.Ctm;
            int savedIgnore = _ignoreColorOps;
            var savedPath = _path;
            _path = new PdfPath();
            _depth++;
            try
            {
                Execute(data, font.Resources ?? resources);
            }
            finally
            {
                _depth--;
                _ignoreColorOps = savedIgnore;
                _path = savedPath;
                PopState();
                _tm = savedTm;
                _tlm = savedTlm;
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
        }
        finally
        {
            _activeForms.Remove(proc);
        }
    }

    // ------------------------------------------------------------------ XObjects

    private void DoXObject(PdfStream xobj, PdfDictionary? resources)
    {
        var dict = xobj.Dictionary;
        if (dict.GetDictionary(PdfName.OC) is { } oc && !_document.OptionalContent.IsVisible(oc)) return;
        switch (dict.GetName(PdfName.Subtype)?.Value)
        {
            case "Image":
                if (Visible && _wantsGraphics) DrawImage(xobj, resources, cacheable: true);
                break;
            case "Form":
                if (Visible) RunForm(xobj, resources, isSoftMaskGroup: false);
                break;
        }
    }

    private void RunForm(PdfStream form, PdfDictionary? parentResources, bool isSoftMaskGroup)
    {
        if (_depth >= MaxDepth || !_activeForms.Add(form)) return;
        try
        {
            var dict = form.Dictionary;
            byte[] data;
            try
            {
                data = form.GetData();
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                return;
            }
            PushState();
            var savedPath = _path;
            var savedBase = _patternBase;
            var savedTm = _tm;
            var savedTlm = _tlm;
            _path = new PdfPath();
            _s.Ctm = Matrix.FromArray(dict.GetArray(PdfName.Matrix)) * _s.Ctm;
            _patternBase = _s.Ctm;
            var bbox = PdfRect.FromArray(dict.GetArray(PdfName.BBox));
            if (bbox is { } b && _wantsGraphics)
            {
                var clip = new PdfPath();
                clip.Rectangle(b.Left, b.Bottom, b.Width, b.Height);
                _device.ClipPath(clip, _s.Ctm, FillRule.NonZero);
            }

            var group = dict.GetDictionary(PdfName.Group);
            bool transparencyGroup = group?.GetName(PdfName.S)?.Value == "Transparency" && _wantsGraphics && !isSoftMaskGroup;
            bool needsGroup = transparencyGroup && (_s.FillAlpha < 1 || _s.Blend != BlendMode.Normal || group!.GetBool(PdfName.K));
            if (needsGroup)
            {
                _device.BeginTransparencyGroup(bbox ?? new PdfRect(0, 0, 0, 0), _s.Ctm, _s.FillAlpha, _s.Blend,
                    group!.GetBool(PdfName.I), group.GetBool(PdfName.K));
                _s.FillAlpha = _s.StrokeAlpha = 1;
                _s.Blend = BlendMode.Normal;
            }
            _depth++;
            try
            {
                Execute(data, dict.GetDictionary(PdfName.Resources) ?? parentResources);
            }
            finally
            {
                _depth--;
                if (needsGroup) _device.EndTransparencyGroup();
                _path = savedPath;
                _patternBase = savedBase;
                PopState();
                _tm = savedTm;
                _tlm = savedTlm;
            }
        }
        finally
        {
            _activeForms.Remove(form);
        }
    }

    private void DrawImage(PdfStream image, PdfDictionary? resources, bool cacheable)
    {
        if (!_device.WantsImages) return;
        if (image.Dictionary.GetDictionary(PdfName.OC) is { } oc && !_document.OptionalContent.IsVisible(oc)) return;
        ImageData? data = cacheable ? _document.Fonts.Images.Get(image) : null;
        if (data is null)
        {
            try
            {
                data = ImageDecoder.Decode(image, resources);
            }
            catch (Exception ex) when (ex is not OperationCanceledException && ex is not OutOfMemoryException)
            {
                data = null;
            }
            if (data is null) return;
            if (cacheable) _document.Fonts.Images.Add(image, data);
        }
        if (data.IsAlphaMask)
        {
            var paint = GetPaint(stroke: false);
            if (paint is not null) _device.FillMask(data, _s.Ctm, paint, _s.Blend);
        }
        else
        {
            _device.DrawImage(data, _s.Ctm, _s.FillAlpha, _s.Blend);
        }
    }

    // ------------------------------------------------------------------ annotations

    public void RunAnnotation(PdfAnnotation annot)
    {
        if (annot.Dictionary.GetDictionary(PdfName.OC) is { } oc && !_document.OptionalContent.IsVisible(oc)) return;
        var appearance = annot.GetNormalAppearance();
        if (appearance is null) return;
        var dict = appearance.Dictionary;
        var bbox = PdfRect.FromArray(dict.GetArray(PdfName.BBox));
        if (bbox is not { } bb || bb.IsEmpty) return;
        var matrix = Matrix.FromArray(dict.GetArray(PdfName.Matrix));
        // ISO 32000-1, 12.5.5: map the transformed bounding box onto the annotation rectangle.
        var bounds = matrix.TransformRect(bb);
        var rect = annot.Rect;
        if (bounds.Width <= 0 || bounds.Height <= 0) return;
        double sx = rect.Width / bounds.Width, sy = rect.Height / bounds.Height;
        var fit = new Matrix(sx, 0, 0, sy, rect.Left - bounds.Left * sx, rect.Bottom - bounds.Bottom * sy);
        var saved = _s.Ctm;
        PushState();
        _s = new State { Ctm = fit * saved };
        try
        {
            RunForm(appearance, null, isSoftMaskGroup: false);
        }
        finally
        {
            PopState();
        }
    }
}
