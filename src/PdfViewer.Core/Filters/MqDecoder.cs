namespace PdfViewer.Core.Filters;

/// <summary>
/// Adaptive binary arithmetic ("MQ") decoder shared by JBIG2 (ITU-T T.88, annex E) and JPEG 2000 (ITU-T T.800, annex C).
/// A context is one byte: probability state index in the upper seven bits, most probable symbol in the lowest bit.
/// </summary>
internal sealed class MqDecoder
{
    /// <summary>Number of made-up bytes after which integer decoding gives up on a truncated or corrupt stream.</summary>
    private const int MaxOverrun = 256;

    // T.88 table E.1 / T.800 table C.2: Qe, next state after MPS, next state after LPS, switch flag.
    private static readonly (ushort Qe, byte Nmps, byte Nlps, byte Switch)[] States =
    [
        (0x5601, 1, 1, 1), (0x3401, 2, 6, 0), (0x1801, 3, 9, 0), (0x0AC1, 4, 12, 0), (0x0521, 5, 29, 0), (0x0221, 38, 33, 0),
        (0x5601, 7, 6, 1), (0x5401, 8, 14, 0), (0x4801, 9, 14, 0), (0x3801, 10, 14, 0), (0x3001, 11, 17, 0), (0x2401, 12, 18, 0),
        (0x1C01, 13, 20, 0), (0x1601, 29, 21, 0), (0x5601, 15, 14, 1), (0x5401, 16, 14, 0), (0x5101, 17, 15, 0), (0x4801, 18, 16, 0),
        (0x3801, 19, 17, 0), (0x3401, 20, 18, 0), (0x3001, 21, 19, 0), (0x2801, 22, 19, 0), (0x2401, 23, 20, 0), (0x2201, 24, 21, 0),
        (0x1C01, 25, 22, 0), (0x1801, 26, 23, 0), (0x1601, 27, 24, 0), (0x1401, 28, 25, 0), (0x1201, 29, 26, 0), (0x1101, 30, 27, 0),
        (0x0AC1, 31, 28, 0), (0x09C1, 32, 29, 0), (0x08A1, 33, 30, 0), (0x0521, 34, 31, 0), (0x0441, 35, 32, 0), (0x02A1, 36, 33, 0),
        (0x0221, 37, 34, 0), (0x0141, 38, 35, 0), (0x0111, 39, 36, 0), (0x0085, 40, 37, 0), (0x0049, 41, 38, 0), (0x0025, 42, 39, 0),
        (0x0015, 43, 40, 0), (0x0009, 44, 41, 0), (0x0005, 45, 42, 0), (0x0001, 45, 43, 0), (0x5601, 46, 46, 0),
    ];

    // The same table indexed directly by the context byte.
    private static readonly uint[] Qe = new uint[States.Length * 2];
    private static readonly byte[] NextMps = new byte[States.Length * 2];
    private static readonly byte[] NextLps = new byte[States.Length * 2];

    private byte[] _data = [];
    private int _pos, _end, _ct, _overrun;
    private uint _a, _c;

    static MqDecoder()
    {
        for (int i = 0; i < States.Length; i++)
        {
            for (int mps = 0; mps < 2; mps++)
            {
                int cx = Context(i, mps);
                Qe[cx] = States[i].Qe;
                NextMps[cx] = Context(States[i].Nmps, mps);
                NextLps[cx] = Context(States[i].Nlps, mps ^ States[i].Switch);
            }
        }
    }

    public MqDecoder()
    {
    }

    public MqDecoder(byte[] data, int start, int end) => Reset(data, start, end);

    /// <summary>
    /// True once far more data was requested than the stream contains. Encoders may strip trailing bytes that the decoder
    /// makes up again, so this is only a safeguard for loops that are not bounded otherwise.
    /// </summary>
    public bool IsExhausted => _overrun > MaxOverrun;

    /// <summary>Builds a context byte for an initial probability state.</summary>
    public static byte Context(int state, int mps = 0) => (byte)((state << 1) | mps);

    /// <summary>INITDEC: starts decoding at <paramref name="start"/>. Contexts are owned by the caller and stay untouched.</summary>
    public void Reset(byte[] data, int start, int end)
    {
        _data = data;
        _pos = start;
        _end = Math.Min(end, data.Length);
        _overrun = 0;
        _c = (uint)ByteAt(_pos) << 16;
        ByteIn();
        _c <<= 7;
        _ct -= 7;
        _a = 0x8000;
    }

    // Reading past the end behaves as if a marker followed, which feeds 1-bits to the decoder.
    private int ByteAt(int pos) => pos < _end ? _data[pos] : 0xFF;

    private void ByteIn()
    {
        if (ByteAt(_pos) == 0xFF)
        {
            int next = ByteAt(_pos + 1);
            if (next > 0x8F)
            {
                _c += 0xFF00;
                _ct = 8;
                _overrun++;
            }
            else
            {
                _pos++;
                _c += (uint)next << 9;
                _ct = 7;
            }
        }
        else
        {
            _pos++;
            _c += (uint)ByteAt(_pos) << 8;
            _ct = 8;
        }
    }

    public int DecodeBit(ref byte cx)
    {
        int state = cx;
        int bit = state & 1;
        uint qe = Qe[state];
        _a -= qe;
        if (_c >> 16 < qe)
        {
            if (_a < qe)
            {
                cx = NextMps[state];
            }
            else
            {
                bit ^= 1;
                cx = NextLps[state];
            }
            _a = qe;
        }
        else
        {
            _c -= qe << 16;
            if ((_a & 0x8000) != 0) return bit;
            if (_a < qe)
            {
                bit ^= 1;
                cx = NextLps[state];
            }
            else
            {
                cx = NextMps[state];
            }
        }
        do
        {
            if (_ct == 0) ByteIn();
            _a <<= 1;
            _c <<= 1;
            _ct--;
        } while ((_a & 0x8000) == 0);
        return bit;
    }
}
