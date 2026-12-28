namespace PdfViewer.Core.Filters;

/// <summary>Code-block styles (ITU-T T.800, table A.19).</summary>
[Flags]
internal enum J2kBlockStyle
{
    None = 0,
    SelectiveBypass = 1,
    ResetContexts = 2,
    TerminateEachPass = 4,
    VerticallyCausal = 8,
    PredictableTermination = 16,
    SegmentationSymbols = 32,
    HighThroughput = 64,
}

/// <summary>Sub-band orientations, numbered as in the codestream order of a resolution level.</summary>
internal enum J2kOrientation
{
    LL,
    HL,
    LH,
    HH,
}

/// <summary>A run of coding passes that share one terminated piece of compressed data.</summary>
internal sealed class J2kSegment
{
    public int Passes, MaxPasses, Length;
}

/// <summary>
/// Coefficient bit modeling (EBCOT tier 1, ITU-T T.800, annex D). One instance decodes many code-blocks in sequence, reusing
/// its buffers. After decoding, <see cref="GetValue"/> returns coefficients with one fractional bit: the decoded magnitude
/// plus half of the uncertainty interval.
/// </summary>
internal sealed class J2kBlockDecoder
{
    // State per coefficient: significance of the eight neighbors, sign of the four direct ones and own state.
    private const int SigNE = 1, SigSE = 2, SigSW = 4, SigNW = 8, SigN = 0x10, SigE = 0x20, SigS = 0x40, SigW = 0x80;
    private const int SignN = 0x100, SignE = 0x200, SignS = 0x400, SignW = 0x800;
    private const int Significant = 0x1000, Refined = 0x2000, Visited = 0x4000, Negative = 0x8000;
    private const int AnyNeighbor = 0xFF;

    /// <summary>Hides the row below, which belongs to the next stripe (vertically causal contexts).</summary>
    private const int CausalMask = ~(SigSE | SigS | SigSW | SignS);

    private const int SignContext = 9, MagnitudeContext = 14, RunLengthContext = 17, UniformContext = 18, ContextCount = 19;

    private static readonly byte[] ZeroCodingContexts = CreateZeroCodingTable();
    private static readonly byte[] SignCodingContexts = CreateSignCodingTable();

    private readonly MqDecoder _mq = new();
    private readonly byte[] _contexts = new byte[ContextCount];
    private int[] _magnitudes = [];
    private ushort[] _states = [];
    private int _width, _height, _stride;
    private int _zeroCodingOffset;

    // Raw ("lazy") bit reader for bypassed passes.
    private byte[] _data = [];
    private int _rawPos, _rawEnd, _rawByte, _rawBits;

    public int GetValue(int x, int y)
    {
        int magnitude = _magnitudes[y * _width + x];
        return (_states[(y + 1) * _stride + x + 1] & Negative) != 0 ? -magnitude : magnitude;
    }

    public ReadOnlySpan<int> MagnitudeRow(int y) => _magnitudes.AsSpan(y * _width, _width);

    /// <summary>
    /// Decodes a code-block of the given size whose most significant coded bit plane is <paramref name="bitPlanes"/> - 1.
    /// <paramref name="data"/> holds the segments back to back, starting at 0.
    /// </summary>
    public void Decode(int width, int height, J2kOrientation orientation, J2kBlockStyle style, int bitPlanes, byte[] data, List<J2kSegment> segments)
    {
        _width = width;
        _height = height;
        _stride = width + 2;
        int stateSize = _stride * (height + 2);
        if (_magnitudes.Length < width * height) _magnitudes = new int[width * height];
        if (_states.Length < stateSize) _states = new ushort[stateSize];
        _magnitudes.AsSpan(0, width * height).Clear();
        _states.AsSpan(0, stateSize).Clear();
        _zeroCodingOffset = (int)orientation << 8;
        _data = data;
        ResetContexts();

        bool causal = (style & J2kBlockStyle.VerticallyCausal) != 0;
        int plane = bitPlanes - 1;
        int passType = 2; // 0 = significance propagation, 1 = magnitude refinement, 2 = cleanup
        int passIndex = 0, pos = 0;
        foreach (var segment in segments)
        {
            if (segment.Passes == 0) continue;
            // Bypass applies to the first two pass types after the fourth coded bit plane.
            bool raw = (style & J2kBlockStyle.SelectiveBypass) != 0 && passIndex >= 10 && passType < 2;
            if (raw) StartRaw(pos, pos + segment.Length);
            else _mq.Reset(data, pos, pos + segment.Length);
            pos += segment.Length;
            for (int i = 0; i < segment.Passes; i++)
            {
                if (plane < 0) return;
                switch (passType)
                {
                    case 0:
                        SignificancePropagationPass(plane, raw, causal);
                        break;
                    case 1:
                        MagnitudeRefinementPass(plane, raw, causal);
                        break;
                    default:
                        CleanupPass(plane, causal);
                        if ((style & J2kBlockStyle.SegmentationSymbols) != 0)
                        {
                            // The symbol 1010 only helps to detect errors.
                            for (int k = 0; k < 4; k++) _mq.DecodeBit(ref _contexts[UniformContext]);
                        }
                        break;
                }
                if ((style & J2kBlockStyle.ResetContexts) != 0) ResetContexts();
                passIndex++;
                if (++passType == 3)
                {
                    passType = 0;
                    plane--;
                }
            }
        }
    }

    private void ResetContexts()
    {
        Array.Clear(_contexts);
        _contexts[0] = MqDecoder.Context(4);
        _contexts[RunLengthContext] = MqDecoder.Context(3);
        _contexts[UniformContext] = MqDecoder.Context(46);
    }

    private void SignificancePropagationPass(int plane, bool raw, bool causal)
    {
        int value = (2 << plane) | (1 << plane);
        var states = _states;
        for (int stripe = 0; stripe < _height; stripe += 4)
        {
            int end = Math.Min(stripe + 4, _height);
            for (int x = 0; x < _width; x++)
            {
                int index = (stripe + 1) * _stride + x + 1;
                for (int y = stripe; y < end; y++, index += _stride)
                {
                    int state = states[index];
                    if (causal && y == stripe + 3) state &= CausalMask;
                    if ((state & AnyNeighbor) == 0 || (state & Significant) != 0) continue;
                    if ((raw ? ReadRawBit() : _mq.DecodeBit(ref _contexts[ZeroCodingContexts[_zeroCodingOffset | (state & AnyNeighbor)]])) != 0)
                    {
                        _magnitudes[y * _width + x] = value;
                        SetSignificant(index, raw ? ReadRawBit() : DecodeSign(state));
                    }
                    states[index] |= Visited;
                }
            }
        }
    }

    private void MagnitudeRefinementPass(int plane, bool raw, bool causal)
    {
        int half = 1 << plane;
        var states = _states;
        for (int stripe = 0; stripe < _height; stripe += 4)
        {
            int end = Math.Min(stripe + 4, _height);
            for (int x = 0; x < _width; x++)
            {
                int index = (stripe + 1) * _stride + x + 1;
                for (int y = stripe; y < end; y++, index += _stride)
                {
                    int state = states[index];
                    if ((state & (Significant | Visited)) != Significant) continue;
                    if (causal && y == stripe + 3) state &= CausalMask;
                    int context = (state & Refined) != 0 ? MagnitudeContext + 2 : (state & AnyNeighbor) != 0 ? MagnitudeContext + 1 : MagnitudeContext;
                    int bit = raw ? ReadRawBit() : _mq.DecodeBit(ref _contexts[context]);
                    _magnitudes[y * _width + x] += bit != 0 ? half : -half;
                    states[index] |= Refined;
                }
            }
        }
    }

    private void CleanupPass(int plane, bool causal)
    {
        int value = (2 << plane) | (1 << plane);
        var states = _states;
        for (int stripe = 0; stripe < _height; stripe += 4)
        {
            int end = Math.Min(stripe + 4, _height);
            for (int x = 0; x < _width; x++)
            {
                int index = (stripe + 1) * _stride + x + 1;
                int y = stripe;
                bool runInterrupted = false;
                if (end - stripe == 4)
                {
                    int last = states[index + 3 * _stride];
                    if (causal) last &= CausalMask;
                    int all = states[index] | states[index + _stride] | states[index + 2 * _stride] | last;
                    if ((all & (AnyNeighbor | Significant | Visited)) == 0)
                    {
                        if (_mq.DecodeBit(ref _contexts[RunLengthContext]) == 0) continue;
                        int run = _mq.DecodeBit(ref _contexts[UniformContext]) << 1;
                        run |= _mq.DecodeBit(ref _contexts[UniformContext]);
                        y += run;
                        index += run * _stride;
                        runInterrupted = true;
                    }
                }
                for (; y < end; y++, index += _stride)
                {
                    int state = states[index];
                    if (causal && y == stripe + 3) state &= CausalMask;
                    if (runInterrupted || ((state & (Significant | Visited)) == 0 &&
                                           _mq.DecodeBit(ref _contexts[ZeroCodingContexts[_zeroCodingOffset | (state & AnyNeighbor)]]) != 0))
                    {
                        runInterrupted = false;
                        _magnitudes[y * _width + x] = value;
                        SetSignificant(index, DecodeSign(state));
                    }
                    states[index] &= unchecked((ushort)~Visited);
                }
            }
        }
    }

    private int DecodeSign(int state)
    {
        int entry = SignCodingContexts[(state >> 4) & 0xFF];
        return _mq.DecodeBit(ref _contexts[entry & 0x1F]) ^ (entry >> 7);
    }

    /// <summary>Marks a coefficient as significant and informs its neighbors.</summary>
    private void SetSignificant(int index, int negative)
    {
        var states = _states;
        int above = index - _stride, below = index + _stride;
        states[above - 1] |= SigSE;
        states[above + 1] |= SigSW;
        states[below - 1] |= SigNE;
        states[below + 1] |= SigNW;
        if (negative != 0)
        {
            states[above] |= SigS | SignS;
            states[index - 1] |= SigE | SignE;
            states[index] |= Significant | Negative;
            states[index + 1] |= SigW | SignW;
            states[below] |= SigN | SignN;
        }
        else
        {
            states[above] |= SigS;
            states[index - 1] |= SigE;
            states[index] |= Significant;
            states[index + 1] |= SigW;
            states[below] |= SigN;
        }
    }

    // ------------------------------------------------------------------ raw bits (D.6)

    private void StartRaw(int start, int end)
    {
        _rawPos = start;
        _rawEnd = Math.Min(end, _data.Length);
        _rawByte = 0;
        _rawBits = 0;
    }

    private int ReadRawBit()
    {
        if (_rawBits == 0)
        {
            bool stuffed = _rawByte == 0xFF;
            _rawByte = _rawPos < _rawEnd ? _data[_rawPos++] : 0xFF;
            _rawBits = stuffed ? 7 : 8;
        }
        _rawBits--;
        return (_rawByte >> _rawBits) & 1;
    }

    // ------------------------------------------------------------------ context tables

    /// <summary>Table D.1: contexts 0 to 8 by orientation and neighbor significance.</summary>
    private static byte[] CreateZeroCodingTable()
    {
        var table = new byte[4 << 8];
        for (int orientation = 0; orientation < 4; orientation++)
        {
            for (int state = 0; state < 256; state++)
            {
                static int Has(int state, int flag) => (state & flag) != 0 ? 1 : 0;
                int h = Has(state, SigW) + Has(state, SigE);
                int v = Has(state, SigN) + Has(state, SigS);
                int d = Has(state, SigNW) + Has(state, SigNE) + Has(state, SigSW) + Has(state, SigSE);
                if (orientation == (int)J2kOrientation.HL) (h, v) = (v, h);
                int context = orientation == (int)J2kOrientation.HH
                    ? d switch
                    {
                        >= 3 => 8,
                        2 => h + v >= 1 ? 7 : 6,
                        1 => 3 + Math.Min(h + v, 2),
                        _ => Math.Min(h + v, 2),
                    }
                    : (h, v, d) switch
                    {
                        (2, _, _) => 8,
                        (1, >= 1, _) => 7,
                        (1, 0, >= 1) => 6,
                        (1, 0, 0) => 5,
                        (0, 2, _) => 4,
                        (0, 1, _) => 3,
                        _ => Math.Min(d, 2),
                    };
                table[(orientation << 8) | state] = (byte)context;
            }
        }
        return table;
    }

    /// <summary>Tables D.2 and D.3: context in the lower bits, sign flip in bit 7. Indexed by state bits 4 to 11.</summary>
    private static byte[] CreateSignCodingTable()
    {
        var table = new byte[256];
        for (int i = 0; i < table.Length; i++)
        {
            int state = i << 4;
            int Contribution(int significant, int sign) => (state & significant) == 0 ? 0 : (state & sign) != 0 ? -1 : 1;
            int h = Math.Clamp(Contribution(SigW, SignW) + Contribution(SigE, SignE), -1, 1);
            int v = Math.Clamp(Contribution(SigN, SignN) + Contribution(SigS, SignS), -1, 1);
            bool flip = h < 0 || (h == 0 && v < 0);
            if (flip) (h, v) = (-h, -v);
            int context = SignContext + (h == 0 ? v : 3 + v);
            table[i] = (byte)(context | (flip ? 0x80 : 0));
        }
        return table;
    }
}
