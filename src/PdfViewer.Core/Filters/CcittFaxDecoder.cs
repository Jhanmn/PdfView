using PdfViewer.Core.Objects;

namespace PdfViewer.Core.Filters;

/// <summary>CCITT Group 3/4 fax decoder (port of pdf.js core/ccitt.js, Apache-2.0).</summary>
internal sealed partial class CcittFaxDecoder
{
    private const int CcittEol = -2, CcittEof = -1;
    private const int TwoDimPass = 0, TwoDimHoriz = 1, TwoDimVert0 = 2, TwoDimVertR1 = 3, TwoDimVertL1 = 4;
    private const int TwoDimVertR2 = 5, TwoDimVertL2 = 6, TwoDimVertR3 = 7, TwoDimVertL3 = 8;

    private readonly byte[] _source;
    private int _sourcePos;
    private bool _eof;
    private readonly int _encoding;
    private readonly bool _eoline, _byteAlign, _eoblock, _black;
    private readonly int _columns, _rows;
    private readonly int[] _codingLine, _refLine;
    private int _codingPos, _row;
    private bool _nextLine2D;
    private int _inputBits, _inputBuf, _outputBits;
    private bool _rowsDone, _err;

    public static byte[] Decode(byte[] data, PdfDictionary? parms, PdfDictionary streamDict)
    {
        var decoder = new CcittFaxDecoder(data,
            k: parms?.GetInt(PdfName.K) ?? 0,
            endOfLine: parms?.GetBool(PdfName.EndOfLine) ?? false,
            byteAlign: parms?.GetBool(PdfName.EncodedByteAlign) ?? false,
            columns: parms?.GetInt(PdfName.Columns, 1728) ?? 1728,
            rows: parms?.GetInt(PdfName.Rows) ?? 0,
            endOfBlock: parms?.GetBool(PdfName.EndOfBlock, true) ?? true,
            blackIs1: parms?.GetBool(PdfName.BlackIs1) ?? false);
        int rowBytes = (decoder._columns + 7) >> 3;
        int expectedRows = decoder._rows > 0 ? decoder._rows : streamDict.Get(PdfName.Height, PdfName.H).AsInt();
        var output = new MemoryStream(expectedRows > 0 ? rowBytes * expectedRows : data.Length * 4);
        int c;
        while ((c = decoder.ReadNextChar()) != -1)
        {
            output.WriteByte((byte)c);
            if (output.Length > StreamDecoder.MaxDecodedSize) break;
        }
        return output.ToArray();
    }

    private CcittFaxDecoder(byte[] source, int k, bool endOfLine, bool byteAlign, int columns, int rows, bool endOfBlock, bool blackIs1)
    {
        _source = source;
        _encoding = k;
        _eoline = endOfLine;
        _byteAlign = byteAlign;
        _columns = columns > 0 ? columns : 1728;
        _rows = rows;
        _eoblock = endOfBlock;
        _black = blackIs1;
        _codingLine = new int[_columns + 1];
        _refLine = new int[_columns + 2];
        _codingLine[0] = _columns;
        _nextLine2D = _encoding < 0;

        int code1;
        while ((code1 = LookBits(12)) == 0) EatBits(1);
        if (code1 == 1) EatBits(12);
        if (_encoding > 0)
        {
            _nextLine2D = LookBits(1) == 0;
            EatBits(1);
        }
    }

    private int Next() => _sourcePos < _source.Length ? _source[_sourcePos++] : -1;

    private void AdvanceRef(ref int refPos)
    {
        while (_refLine[refPos] <= _codingLine[_codingPos] && _refLine[refPos] < _columns) refPos += 2;
    }

    /// <summary>
    /// Decodes a T.6 (MMR) coded bitmap as embedded in JBIG2 streams (ITU-T T.88, 6.2.6) to one byte per pixel (1 = black).
    /// Returns the number of bytes read, including an optional EOFB code.
    /// </summary>
    internal static int DecodeMmr(byte[] data, int start, int end, int width, int height, byte[] pixels)
    {
        var decoder = new CcittFaxDecoder(data[start..end], k: -1, endOfLine: false, byteAlign: false, width, height, endOfBlock: true, blackIs1: false);
        for (int y = 0; y < height && !decoder._eof; y++)
        {
            decoder.DecodeRow2D();
            for (int i = 0, x = 0; x < width; i++)
            {
                int runEnd = decoder._codingLine[i];
                if ((i & 1) != 0) pixels.AsSpan(y * width + x, runEnd - x).Fill(1);
                x = runEnd;
            }
        }
        for (int i = 0; i < 2 && decoder.LookBits(12) == 1; i++) decoder.EatBits(12);
        return decoder._sourcePos - (decoder._inputBits >> 3);
    }

    /// <summary>Decodes one two-dimensionally coded row into <see cref="_codingLine"/>, using the previous one as reference.</summary>
    private void DecodeRow2D()
    {
        var refLine = _refLine;
        var codingLine = _codingLine;
        int columns = _columns;
        int code1, code2, code3;
        int i;
        for (i = 0; codingLine[i] < columns; ++i) refLine[i] = codingLine[i];
        refLine[i++] = columns;
        refLine[i] = columns;
        codingLine[0] = 0;
        _codingPos = 0;
        int refPos = 0, blackPixels = 0;
        while (codingLine[_codingPos] < columns)
        {
            code1 = GetTwoDimCode();
            switch (code1)
            {
                case TwoDimPass:
                    AddPixels(refLine[refPos + 1], blackPixels);
                    if (refLine[refPos + 1] < columns) refPos += 2;
                    break;
                case TwoDimHoriz:
                    code1 = code2 = 0;
                    if (blackPixels != 0)
                    {
                        do code1 += code3 = GetBlackCode(); while (code3 >= 64);
                        do code2 += code3 = GetWhiteCode(); while (code3 >= 64);
                    }
                    else
                    {
                        do code1 += code3 = GetWhiteCode(); while (code3 >= 64);
                        do code2 += code3 = GetBlackCode(); while (code3 >= 64);
                    }
                    AddPixels(codingLine[_codingPos] + code1, blackPixels);
                    if (codingLine[_codingPos] < columns) AddPixels(codingLine[_codingPos] + code2, blackPixels ^ 1);
                    AdvanceRef(ref refPos);
                    break;
                case TwoDimVertR3:
                case TwoDimVertR2:
                case TwoDimVertR1:
                case TwoDimVert0:
                    int delta = code1 switch { TwoDimVertR3 => 3, TwoDimVertR2 => 2, TwoDimVertR1 => 1, _ => 0 };
                    AddPixels(refLine[refPos] + delta, blackPixels);
                    blackPixels ^= 1;
                    if (codingLine[_codingPos] < columns)
                    {
                        ++refPos;
                        AdvanceRef(ref refPos);
                    }
                    break;
                case TwoDimVertL3:
                case TwoDimVertL2:
                case TwoDimVertL1:
                    int ldelta = code1 switch { TwoDimVertL3 => 3, TwoDimVertL2 => 2, _ => 1 };
                    AddPixelsNeg(refLine[refPos] - ldelta, blackPixels);
                    blackPixels ^= 1;
                    if (codingLine[_codingPos] < columns)
                    {
                        if (refPos > 0) --refPos;
                        else ++refPos;
                        AdvanceRef(ref refPos);
                    }
                    break;
                case CcittEof:
                    AddPixels(columns, 0);
                    _eof = true;
                    break;
                default:
                    AddPixels(columns, 0);
                    _err = true;
                    break;
            }
        }
    }

    private int ReadNextChar()
    {
        if (_eof) return -1;
        var codingLine = _codingLine;
        int columns = _columns;

        if (_outputBits == 0)
        {
            if (_rowsDone) _eof = true;
            if (_eof) return -1;
            _err = false;
            int code1, code3;
            if (_nextLine2D)
            {
                DecodeRow2D();
            }
            else
            {
                codingLine[0] = 0;
                _codingPos = 0;
                int blackPixels = 0;
                while (codingLine[_codingPos] < columns)
                {
                    code1 = 0;
                    if (blackPixels != 0)
                    {
                        do code1 += code3 = GetBlackCode(); while (code3 >= 64);
                    }
                    else
                    {
                        do code1 += code3 = GetWhiteCode(); while (code3 >= 64);
                    }
                    AddPixels(codingLine[_codingPos] + code1, blackPixels);
                    blackPixels ^= 1;
                }
            }

            bool gotEol = false;
            if (_byteAlign) _inputBits &= ~7;
            if (!_eoblock && _row == _rows - 1)
            {
                _rowsDone = true;
            }
            else
            {
                code1 = LookBits(12);
                if (_eoline)
                {
                    while (code1 != CcittEof && code1 != 1)
                    {
                        EatBits(1);
                        code1 = LookBits(12);
                    }
                }
                else
                {
                    while (code1 == 0)
                    {
                        EatBits(1);
                        code1 = LookBits(12);
                    }
                }
                if (code1 == 1)
                {
                    EatBits(12);
                    gotEol = true;
                }
                else if (code1 == CcittEof)
                {
                    _rowsDone = true; // the row just decoded still has to be output
                }
            }
            if (!_eof && _encoding > 0 && !_rowsDone)
            {
                _nextLine2D = LookBits(1) == 0;
                EatBits(1);
            }
            if (_eoblock && gotEol && _byteAlign)
            {
                code1 = LookBits(12);
                if (code1 == 1)
                {
                    EatBits(12);
                    if (_encoding > 0)
                    {
                        LookBits(1);
                        EatBits(1);
                    }
                    if (_encoding >= 0)
                    {
                        for (int i = 0; i < 4; ++i)
                        {
                            LookBits(12);
                            EatBits(12);
                            if (_encoding > 0)
                            {
                                LookBits(1);
                                EatBits(1);
                            }
                        }
                    }
                    _eof = true;
                }
            }
            else if (_err && _eoline)
            {
                while (true)
                {
                    code1 = LookBits(13);
                    if (code1 == CcittEof)
                    {
                        _eof = true;
                        return -1;
                    }
                    if (code1 >> 1 == 1) break;
                    EatBits(1);
                }
                EatBits(12);
                if (_encoding > 0)
                {
                    EatBits(1);
                    _nextLine2D = (code1 & 1) == 0;
                }
            }
            _outputBits = codingLine[0] > 0 ? codingLine[_codingPos = 0] : codingLine[_codingPos = 1];
            _row++;
        }

        int c;
        if (_outputBits >= 8)
        {
            c = (_codingPos & 1) != 0 ? 0 : 0xFF;
            _outputBits -= 8;
            if (_outputBits == 0 && codingLine[_codingPos] < columns)
            {
                _codingPos++;
                _outputBits = codingLine[_codingPos] - codingLine[_codingPos - 1];
            }
        }
        else
        {
            int bits = 8;
            c = 0;
            int guard = 0;
            do
            {
                if (++guard > 64) break;
                if (_outputBits > bits)
                {
                    c <<= bits;
                    if ((_codingPos & 1) == 0) c |= 0xFF >> (8 - bits);
                    _outputBits -= bits;
                    bits = 0;
                }
                else
                {
                    c <<= _outputBits;
                    if ((_codingPos & 1) == 0) c |= 0xFF >> (8 - _outputBits);
                    bits -= _outputBits;
                    _outputBits = 0;
                    if (codingLine[_codingPos] < columns)
                    {
                        _codingPos++;
                        _outputBits = codingLine[_codingPos] - codingLine[_codingPos - 1];
                    }
                    else if (bits > 0)
                    {
                        c <<= bits;
                        bits = 0;
                    }
                }
            } while (bits != 0);
        }
        if (_black) c ^= 0xFF;
        return c & 0xFF;
    }

    private void AddPixels(int a1, int blackPixels)
    {
        int codingPos = _codingPos;
        if (a1 > _codingLine[codingPos])
        {
            if (a1 > _columns)
            {
                _err = true;
                a1 = _columns;
            }
            if (((codingPos & 1) ^ blackPixels) != 0) ++codingPos;
            _codingLine[codingPos] = a1;
        }
        _codingPos = codingPos;
    }

    private void AddPixelsNeg(int a1, int blackPixels)
    {
        int codingPos = _codingPos;
        if (a1 > _codingLine[codingPos])
        {
            if (a1 > _columns)
            {
                _err = true;
                a1 = _columns;
            }
            if (((codingPos & 1) ^ blackPixels) != 0) ++codingPos;
            _codingLine[codingPos] = a1;
        }
        else if (a1 < _codingLine[codingPos])
        {
            if (a1 < 0)
            {
                _err = true;
                a1 = 0;
            }
            while (codingPos > 0 && a1 < _codingLine[codingPos - 1]) --codingPos;
            _codingLine[codingPos] = a1;
        }
        _codingPos = codingPos;
    }

    private (bool Found, int Value, bool Matched) FindTableCode(int start, int end, short[] table, int limit = 0)
    {
        for (int i = start; i <= end; ++i)
        {
            int code = LookBits(i);
            if (code == CcittEof) return (true, 1, false);
            if (i < end) code <<= end - i;
            if (limit == 0 || code >= limit)
            {
                int idx = (code - limit) * 2;
                if (idx + 1 < table.Length && table[idx] == i)
                {
                    EatBits(i);
                    return (true, table[idx + 1], true);
                }
            }
        }
        return (false, 0, false);
    }

    private int GetTwoDimCode()
    {
        if (_eoblock)
        {
            int code = LookBits(7);
            if (code >= 0 && code * 2 + 1 < TwoDimTable.Length && TwoDimTable[code * 2] > 0)
            {
                EatBits(TwoDimTable[code * 2]);
                return TwoDimTable[code * 2 + 1];
            }
        }
        else
        {
            var r = FindTableCode(1, 7, TwoDimTable);
            if (r.Found && r.Matched) return r.Value;
        }
        return CcittEof;
    }

    private int GetWhiteCode()
    {
        if (_eoblock)
        {
            int code = LookBits(12);
            if (code == CcittEof) return 1;
            int len, val;
            if (code >> 5 == 0)
            {
                len = WhiteTable1[code * 2];
                val = WhiteTable1[code * 2 + 1];
            }
            else
            {
                len = WhiteTable2[(code >> 3) * 2];
                val = WhiteTable2[(code >> 3) * 2 + 1];
            }
            if (len > 0)
            {
                EatBits(len);
                return val;
            }
        }
        else
        {
            var r = FindTableCode(1, 9, WhiteTable2);
            if (r.Found) return r.Value;
            r = FindTableCode(11, 12, WhiteTable1);
            if (r.Found) return r.Value;
        }
        EatBits(1);
        return 1;
    }

    private int GetBlackCode()
    {
        if (_eoblock)
        {
            int code = LookBits(13);
            if (code == CcittEof) return 1;
            int len, val;
            if (code >> 7 == 0)
            {
                len = BlackTable1[code * 2];
                val = BlackTable1[code * 2 + 1];
            }
            else if (code >> 9 == 0)
            {
                int idx = ((code >> 1) - 64) * 2;
                len = BlackTable2[idx];
                val = BlackTable2[idx + 1];
            }
            else
            {
                len = BlackTable3[(code >> 7) * 2];
                val = BlackTable3[(code >> 7) * 2 + 1];
            }
            if (len > 0)
            {
                EatBits(len);
                return val;
            }
        }
        else
        {
            var r = FindTableCode(2, 6, BlackTable3);
            if (r.Found) return r.Value;
            r = FindTableCode(7, 12, BlackTable2, 64);
            if (r.Found) return r.Value;
            r = FindTableCode(10, 13, BlackTable1);
            if (r.Found) return r.Value;
        }
        EatBits(1);
        return 1;
    }

    private int LookBits(int n)
    {
        int c;
        while (_inputBits < n)
        {
            if ((c = Next()) == -1)
            {
                if (_inputBits == 0) return CcittEof;
                return (_inputBuf << (n - _inputBits)) & (0xFFFF >> (16 - n));
            }
            _inputBuf = (_inputBuf << 8) | c;
            _inputBits += 8;
        }
        return (_inputBuf >> (_inputBits - n)) & (0xFFFF >> (16 - n));
    }

    private void EatBits(int n)
    {
        if ((_inputBits -= n) < 0) _inputBits = 0;
    }
}
