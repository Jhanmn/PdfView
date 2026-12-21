using System.Runtime.CompilerServices;
using PdfViewer.Core.Objects;
using PdfViewer.Core.Parsing;

namespace PdfViewer.Core.Graphics;

/// <summary>PDF function (ISO 32000-1, 7.10): sampled, exponential, stitching and PostScript calculator.</summary>
public abstract class PdfFunction
{
    private static readonly ConditionalWeakTable<PdfObject, PdfFunction> s_cache = new();

    protected double[]? Domain;
    protected double[]? Range;

    public int InputCount { get; protected set; } = 1;
    public int OutputCount { get; protected set; } = 1;

    public abstract void Evaluate(ReadOnlySpan<double> input, Span<double> output);

    public static PdfFunction Parse(PdfObject obj)
    {
        if (s_cache.TryGetValue(obj, out var cached)) return cached;
        var fn = Create(obj, 0);
        s_cache.AddOrUpdate(obj, fn);
        return fn;
    }

    private static PdfFunction Create(PdfObject obj, int depth)
    {
        if (depth > 8) throw new PdfFormatException("Function nesting too deep");
        if (obj is PdfArray array)
        {
            var fns = new PdfFunction[array.Count];
            for (int i = 0; i < fns.Length; i++) fns[i] = Create(array[i], depth + 1);
            return new ArrayFunction(fns);
        }
        var dict = obj.AsDictionary() ?? throw new PdfFormatException("Invalid function object");
        int type = dict.GetInt(PdfName.FunctionType, -1);
        PdfFunction fn = type switch
        {
            0 => new SampledFunction(dict, (PdfStream)obj),
            2 => new ExponentialFunction(dict),
            3 => new StitchingFunction(dict, depth),
            4 => new PostScriptFunction(dict, (PdfStream)obj),
            _ => throw new PdfFormatException("Unknown function type " + type),
        };
        fn.Domain = dict.GetArray(PdfName.Domain)?.ToDoubleArray();
        fn.Range ??= dict.GetArray(PdfName.Range)?.ToDoubleArray();
        if (fn.Domain is { Length: >= 2 }) fn.InputCount = Math.Max(fn.InputCount, fn.Domain.Length / 2);
        return fn;
    }

    protected double ClampInput(double x, int i) =>
        Domain is { } d && 2 * i + 1 < d.Length ? Math.Clamp(x, Math.Min(d[2 * i], d[2 * i + 1]), Math.Max(d[2 * i], d[2 * i + 1])) : x;

    protected double ClampOutput(double y, int i) =>
        Range is { } r && 2 * i + 1 < r.Length ? Math.Clamp(y, Math.Min(r[2 * i], r[2 * i + 1]), Math.Max(r[2 * i], r[2 * i + 1])) : y;

    protected static double Interpolate(double x, double xmin, double xmax, double ymin, double ymax) =>
        xmax == xmin ? ymin : ymin + (x - xmin) * ((ymax - ymin) / (xmax - xmin));
}

/// <summary>Array of 1-in functions combined into one multi-output function.</summary>
internal sealed class ArrayFunction : PdfFunction
{
    private readonly PdfFunction[] _functions;

    public ArrayFunction(PdfFunction[] functions)
    {
        _functions = functions;
        OutputCount = functions.Sum(f => f.OutputCount);
        InputCount = functions.Length > 0 ? functions[0].InputCount : 1;
    }

    public override void Evaluate(ReadOnlySpan<double> input, Span<double> output)
    {
        int o = 0;
        Span<double> tmp = stackalloc double[16];
        foreach (var f in _functions)
        {
            int n = Math.Min(f.OutputCount, 16);
            f.Evaluate(input, tmp[..n]);
            for (int i = 0; i < n && o < output.Length; i++) output[o++] = tmp[i];
        }
    }
}

internal sealed class SampledFunction : PdfFunction
{
    private readonly int[] _size;
    private readonly double[] _encode;
    private readonly double[] _decode;
    private readonly double[] _samples;

    public SampledFunction(PdfDictionary dict, PdfStream stream)
    {
        var domain = dict.GetArray(PdfName.Domain)?.ToDoubleArray() ?? throw new PdfFormatException("No domain");
        var range = dict.GetArray(PdfName.Range)?.ToDoubleArray() ?? throw new PdfFormatException("No range");
        InputCount = domain.Length / 2;
        OutputCount = range.Length / 2;
        Range = range;
        _size = dict.GetArray(PdfName.Size)?.ToDoubleArray().Select(v => Math.Max(1, (int)v)).ToArray() ?? throw new PdfFormatException("No size");
        int bps = dict.GetInt(PdfName.BitsPerSample, 8);
        _encode = dict.GetArray(PdfName.Encode)?.ToDoubleArray() ?? Enumerable.Range(0, InputCount).SelectMany(i => new double[] { 0, _size[i] - 1 }).ToArray();
        _decode = dict.GetArray(PdfName.Decode)?.ToDoubleArray() ?? range;

        long count = OutputCount;
        foreach (var s in _size) count *= s;
        if (count > 50_000_000) throw new PdfFormatException("Sampled function too large");
        _samples = new double[count];
        var data = stream.GetData();
        double max = Math.Pow(2, bps) - 1;
        long bitPos = 0;
        for (long i = 0; i < count; i++)
        {
            ulong v = 0;
            for (int b = 0; b < bps; b++, bitPos++)
            {
                long byteIdx = bitPos >> 3;
                int bit = byteIdx < data.Length ? (data[byteIdx] >> (7 - (int)(bitPos & 7))) & 1 : 0;
                v = (v << 1) | (uint)bit;
            }
            _samples[i] = v / max;
        }
    }

    public override void Evaluate(ReadOnlySpan<double> input, Span<double> output)
    {
        int n = InputCount;
        int cubeVertices = 1 << n;
        Span<double> cubeN = stackalloc double[Math.Min(cubeVertices, 256)];
        Span<int> cubeVertex = stackalloc int[Math.Min(cubeVertices, 256)];
        if (cubeVertices > 256) return;
        cubeN.Fill(1);
        cubeVertex.Clear();
        int k = OutputCount, pos = 1;
        for (int i = 0; i < n; i++)
        {
            double xi = ClampInput(i < input.Length ? input[i] : 0, i);
            double e = Interpolate(xi, Domain![2 * i], Domain[2 * i + 1], _encode[2 * i], _encode[2 * i + 1]);
            int sizeI = _size[i];
            e = Math.Clamp(e, 0, sizeI - 1);
            double e0 = e < sizeI - 1 ? Math.Floor(e) : e - 1;
            double n0 = e0 + 1 - e, n1 = e - e0;
            int offset0 = (int)e0 * k, offset1 = offset0 + k;
            if (sizeI == 1)
            {
                n0 = 1;
                n1 = 0;
                offset0 = offset1 = 0;
            }
            for (int j = 0; j < cubeVertices; j++)
            {
                if ((j & pos) != 0)
                {
                    cubeN[j] *= n1;
                    cubeVertex[j] += offset1;
                }
                else
                {
                    cubeN[j] *= n0;
                    cubeVertex[j] += offset0;
                }
            }
            k *= sizeI;
            pos <<= 1;
        }
        for (int j = 0; j < OutputCount && j < output.Length; j++)
        {
            double rj = 0;
            for (int i = 0; i < cubeVertices; i++)
            {
                int idx = cubeVertex[i] + j;
                if ((uint)idx < (uint)_samples.Length) rj += _samples[idx] * cubeN[i];
            }
            rj = Interpolate(rj, 0, 1, _decode[2 * j], _decode[2 * j + 1]);
            output[j] = ClampOutput(rj, j);
        }
    }
}

internal sealed class ExponentialFunction : PdfFunction
{
    private readonly double[] _c0;
    private readonly double[] _diff;
    private readonly double _n;

    public ExponentialFunction(PdfDictionary dict)
    {
        _c0 = dict.GetArray(PdfName.C0)?.ToDoubleArray() ?? [0];
        var c1 = dict.GetArray(PdfName.C1)?.ToDoubleArray() ?? [1];
        _n = dict.GetNumber(PdfName.N, 1);
        int len = Math.Min(_c0.Length, c1.Length);
        _diff = new double[len];
        for (int i = 0; i < len; i++) _diff[i] = c1[i] - _c0[i];
        OutputCount = len;
    }

    public override void Evaluate(ReadOnlySpan<double> input, Span<double> output)
    {
        double x = ClampInput(input.Length > 0 ? input[0] : 0, 0);
        x = _n == 1 ? x : Math.Pow(x, _n);
        if (double.IsNaN(x)) x = 0;
        for (int j = 0; j < _diff.Length && j < output.Length; j++) output[j] = ClampOutput(_c0[j] + x * _diff[j], j);
    }
}

internal sealed class StitchingFunction : PdfFunction
{
    private readonly PdfFunction[] _functions;
    private readonly double[] _bounds;
    private readonly double[] _encode;
    private readonly double[] _domain;

    public StitchingFunction(PdfDictionary dict, int depth)
    {
        _domain = dict.GetArray(PdfName.Domain)?.ToDoubleArray() ?? [0, 1];
        var fnArray = dict.GetArray(PdfName.Functions) ?? throw new PdfFormatException("Missing /Functions");
        _functions = new PdfFunction[fnArray.Count];
        for (int i = 0; i < _functions.Length; i++) _functions[i] = Parse(fnArray[i]);
        _bounds = dict.GetArray(PdfName.Bounds)?.ToDoubleArray() ?? [];
        _encode = dict.GetArray(PdfName.Encode)?.ToDoubleArray() ?? Enumerable.Repeat(new double[] { 0, 1 }, _functions.Length).SelectMany(x => x).ToArray();
        OutputCount = _functions.Length > 0 ? _functions[0].OutputCount : 1;
    }

    public override void Evaluate(ReadOnlySpan<double> input, Span<double> output)
    {
        if (_functions.Length == 0) return;
        double v = Math.Clamp(input.Length > 0 ? input[0] : 0, Math.Min(_domain[0], _domain[1]), Math.Max(_domain[0], _domain[1]));
        int i = 0;
        while (i < _bounds.Length && v >= _bounds[i]) i++;
        i = Math.Min(i, _functions.Length - 1);
        double dmin = i > 0 ? _bounds[i - 1] : _domain[0];
        double dmax = i < _bounds.Length ? _bounds[i] : _domain[1];
        double e0 = 2 * i < _encode.Length ? _encode[2 * i] : 0, e1 = 2 * i + 1 < _encode.Length ? _encode[2 * i + 1] : 1;
        double x = Interpolate(v, dmin, dmax, e0, e1);
        Span<double> tmp = [x];
        _functions[i].Evaluate(tmp, output);
    }
}

/// <summary>Type 4 PostScript calculator function, compiled to a flat instruction list.</summary>
internal sealed class PostScriptFunction : PdfFunction
{
    private enum Op : byte
    {
        Push, JumpIfFalse, Jump,
        Abs, Add, Atan, Ceiling, Cos, Cvi, Cvr, Div, Exp, Floor, Idiv, Ln, Log, Mod, Mul, Neg, Round, Sin, Sqrt, Sub, Truncate,
        And, Bitshift, Eq, False, Ge, Gt, Le, Lt, Ne, Not, Or, True, Xor, Copy, Dup, Exch, Index, Pop, Roll,
    }

    private readonly List<(Op Op, double Arg)> _code = [];
    private readonly Dictionary<long, double[]> _cache = [];
    private readonly object _sync = new();

    public PostScriptFunction(PdfDictionary dict, PdfStream stream)
    {
        Range = dict.GetArray(PdfName.Range)?.ToDoubleArray() ?? throw new PdfFormatException("No range");
        OutputCount = Range.Length / 2;
        var lexer = new Lexer(stream.GetData());
        var first = lexer.GetObject();
        if (!ReferenceEquals(first, PdfKeyword.BraceStart)) throw new PdfFormatException("PostScript function must start with {");
        Compile(lexer);
    }

    private void Compile(Lexer lexer)
    {
        while (true)
        {
            var token = lexer.GetObject();
            switch (token)
            {
                case PdfNumber n:
                    _code.Add((Op.Push, n.Value));
                    break;
                case PdfBoolean b:
                    _code.Add((b.Value ? Op.True : Op.False, 0));
                    break;
                case PdfKeyword k when ReferenceEquals(k, PdfKeyword.BraceEnd) || ReferenceEquals(k, PdfKeyword.Eof):
                    return;
                case PdfKeyword k when ReferenceEquals(k, PdfKeyword.BraceStart):
                {
                    // Conditional block(s): { ... } if   or   { ... } { ... } ifelse
                    int jumpIfFalse = _code.Count;
                    _code.Add((Op.JumpIfFalse, 0));
                    Compile(lexer);
                    var next = lexer.GetObject();
                    if (ReferenceEquals(next, PdfKeyword.BraceStart))
                    {
                        int jumpOverElse = _code.Count;
                        _code.Add((Op.Jump, 0));
                        _code[jumpIfFalse] = (Op.JumpIfFalse, _code.Count);
                        Compile(lexer);
                        _code[jumpOverElse] = (Op.Jump, _code.Count);
                        var ifelse = lexer.GetObject();
                        if (ifelse is not PdfKeyword { Value: "ifelse" }) throw new PdfFormatException("PS function: expected ifelse");
                    }
                    else
                    {
                        if (next is not PdfKeyword { Value: "if" }) throw new PdfFormatException("PS function: expected if");
                        _code[jumpIfFalse] = (Op.JumpIfFalse, _code.Count);
                    }
                    break;
                }
                case PdfKeyword k:
                    if (!Enum.TryParse<Op>(k.Value, ignoreCase: true, out var op) || op <= Op.Jump)
                        throw new PdfFormatException("Unknown PS operator " + k.Value);
                    _code.Add((op, 0));
                    break;
                default:
                    throw new PdfFormatException("Unexpected token in PostScript function");
            }
        }
    }

    public override void Evaluate(ReadOnlySpan<double> input, Span<double> output)
    {
        long key = 0;
        bool cacheable = InputCount <= 4;
        if (cacheable)
        {
            for (int i = 0; i < InputCount; i++) key = key * 65536 + (long)(Math.Clamp(i < input.Length ? input[i] : 0, -1, 1) * 32767 + 32768);
            lock (_sync)
            {
                if (_cache.TryGetValue(key, out var hit))
                {
                    hit.CopyTo(output);
                    return;
                }
            }
        }

        Span<double> stack = stackalloc double[100];
        int sp = 0;
        for (int i = 0; i < InputCount; i++) stack[sp++] = ClampInput(i < input.Length ? input[i] : 0, i);
        Execute(stack, ref sp);
        int start = sp - OutputCount;
        var result = new double[OutputCount];
        for (int i = 0; i < OutputCount; i++)
        {
            double v = start + i >= 0 && start + i < sp ? stack[start + i] : 0;
            result[i] = ClampOutput(v, i);
            if (i < output.Length) output[i] = result[i];
        }
        if (cacheable)
        {
            lock (_sync)
            {
                if (_cache.Count < 4096) _cache[key] = result;
            }
        }
    }

    private void Execute(Span<double> s, ref int sp)
    {
        var code = _code;
        int max = s.Length;
        for (int pc = 0; pc < code.Count; pc++)
        {
            var (op, arg) = code[pc];
            if (sp >= max - 2) return;
            double a, b;
            switch (op)
            {
                case Op.Push: s[sp++] = arg; break;
                case Op.JumpIfFalse:
                    if (sp < 1) return;
                    if (s[--sp] == 0) pc = (int)arg - 1;
                    break;
                case Op.Jump: pc = (int)arg - 1; break;
                case Op.Abs: if (sp < 1) return; s[sp - 1] = Math.Abs(s[sp - 1]); break;
                case Op.Add: if (sp < 2) return; b = s[--sp]; s[sp - 1] += b; break;
                case Op.Atan:
                    if (sp < 2) return;
                    b = s[--sp]; a = s[sp - 1];
                    double ang = Math.Atan2(a, b) * 180 / Math.PI;
                    s[sp - 1] = ang < 0 ? ang + 360 : ang;
                    break;
                case Op.Ceiling: if (sp < 1) return; s[sp - 1] = Math.Ceiling(s[sp - 1]); break;
                case Op.Cos: if (sp < 1) return; s[sp - 1] = Math.Cos(s[sp - 1] * Math.PI / 180); break;
                case Op.Cvi: if (sp < 1) return; s[sp - 1] = Math.Truncate(s[sp - 1]); break;
                case Op.Cvr: break;
                case Op.Div: if (sp < 2) return; b = s[--sp]; s[sp - 1] = b == 0 ? 0 : s[sp - 1] / b; break;
                case Op.Exp: if (sp < 2) return; b = s[--sp]; s[sp - 1] = Math.Pow(s[sp - 1], b); break;
                case Op.Floor: if (sp < 1) return; s[sp - 1] = Math.Floor(s[sp - 1]); break;
                case Op.Idiv: if (sp < 2) return; b = s[--sp]; s[sp - 1] = b == 0 ? 0 : Math.Truncate(s[sp - 1] / b); break;
                case Op.Ln: if (sp < 1) return; s[sp - 1] = Math.Log(s[sp - 1]); break;
                case Op.Log: if (sp < 1) return; s[sp - 1] = Math.Log10(s[sp - 1]); break;
                case Op.Mod: if (sp < 2) return; b = s[--sp]; s[sp - 1] = b == 0 ? 0 : s[sp - 1] % b; break;
                case Op.Mul: if (sp < 2) return; b = s[--sp]; s[sp - 1] *= b; break;
                case Op.Neg: if (sp < 1) return; s[sp - 1] = -s[sp - 1]; break;
                case Op.Round: if (sp < 1) return; s[sp - 1] = Math.Floor(s[sp - 1] + 0.5); break;
                case Op.Sin: if (sp < 1) return; s[sp - 1] = Math.Sin(s[sp - 1] * Math.PI / 180); break;
                case Op.Sqrt: if (sp < 1) return; s[sp - 1] = Math.Sqrt(Math.Max(0, s[sp - 1])); break;
                case Op.Sub: if (sp < 2) return; b = s[--sp]; s[sp - 1] -= b; break;
                case Op.Truncate: if (sp < 1) return; s[sp - 1] = Math.Truncate(s[sp - 1]); break;
                case Op.And: if (sp < 2) return; b = s[--sp]; s[sp - 1] = (long)s[sp - 1] & (long)b; break;
                case Op.Or: if (sp < 2) return; b = s[--sp]; s[sp - 1] = (long)s[sp - 1] | (long)b; break;
                case Op.Xor: if (sp < 2) return; b = s[--sp]; s[sp - 1] = (long)s[sp - 1] ^ (long)b; break;
                case Op.Not:
                    if (sp < 1) return;
                    s[sp - 1] = s[sp - 1] == 0 ? 1 : s[sp - 1] == 1 ? 0 : ~(long)s[sp - 1];
                    break;
                case Op.Bitshift:
                    if (sp < 2) return;
                    b = s[--sp];
                    s[sp - 1] = b >= 0 ? (long)s[sp - 1] << (int)b : (long)s[sp - 1] >> (int)-b;
                    break;
                case Op.Eq: if (sp < 2) return; b = s[--sp]; s[sp - 1] = s[sp - 1] == b ? 1 : 0; break;
                case Op.Ne: if (sp < 2) return; b = s[--sp]; s[sp - 1] = s[sp - 1] != b ? 1 : 0; break;
                case Op.Ge: if (sp < 2) return; b = s[--sp]; s[sp - 1] = s[sp - 1] >= b ? 1 : 0; break;
                case Op.Gt: if (sp < 2) return; b = s[--sp]; s[sp - 1] = s[sp - 1] > b ? 1 : 0; break;
                case Op.Le: if (sp < 2) return; b = s[--sp]; s[sp - 1] = s[sp - 1] <= b ? 1 : 0; break;
                case Op.Lt: if (sp < 2) return; b = s[--sp]; s[sp - 1] = s[sp - 1] < b ? 1 : 0; break;
                case Op.True: s[sp++] = 1; break;
                case Op.False: s[sp++] = 0; break;
                case Op.Copy:
                {
                    if (sp < 1) return;
                    int n = (int)s[--sp];
                    if (n < 0 || n > sp || sp + n >= max) return;
                    for (int i = 0; i < n; i++) s[sp + i] = s[sp - n + i];
                    sp += n;
                    break;
                }
                case Op.Dup: if (sp < 1) return; s[sp] = s[sp - 1]; sp++; break;
                case Op.Exch: if (sp < 2) return; (s[sp - 1], s[sp - 2]) = (s[sp - 2], s[sp - 1]); break;
                case Op.Index:
                {
                    if (sp < 1) return;
                    int n = (int)s[sp - 1];
                    if (n < 0 || n + 2 > sp) return;
                    s[sp - 1] = s[sp - 2 - n];
                    break;
                }
                case Op.Pop: if (sp < 1) return; sp--; break;
                case Op.Roll:
                {
                    if (sp < 2) return;
                    int j = (int)s[--sp];
                    int n = (int)s[--sp];
                    if (n <= 0 || n > sp) break;
                    j = ((j % n) + n) % n;
                    if (j == 0) break;
                    var seg = s.Slice(sp - n, n);
                    Span<double> tmp = stackalloc double[n];
                    for (int i = 0; i < n; i++) tmp[(i + j) % n] = seg[i];
                    tmp.CopyTo(seg);
                    break;
                }
            }
        }
    }
}
