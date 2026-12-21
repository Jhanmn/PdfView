using PdfViewer.Core.Objects;

namespace PdfViewer.Core.Parsing;

/// <summary>Tokenizer for PDF syntax (port of pdf.js core/parser.js Lexer).</summary>
internal sealed class Lexer
{
    // 0 = regular, 1 = whitespace, 2 = delimiter (same table as pdf.js "specialChars").
    internal static readonly byte[] CharClass = CreateCharClass();

    private readonly HashSet<string>.AlternateLookup<ReadOnlySpan<char>> _knownCommands;
    private readonly bool _hasKnownCommands;
    private byte[] _buffer = new byte[64];
    private char[] _chars = new char[256];

    public Lexer(byte[] data, int start = 0, int end = -1, HashSet<string>? knownCommands = null)
    {
        Data = data;
        End = end < 0 ? data.Length : Math.Min(end, data.Length);
        StreamPosition = start;
        if (knownCommands is not null)
        {
            _knownCommands = knownCommands.GetAlternateLookup<ReadOnlySpan<char>>();
            _hasKnownCommands = true;
        }
        NextChar();
    }

    public byte[] Data { get; }

    public int End { get; }

    /// <summary>Index just past the current character (pdf.js "stream.pos").</summary>
    public int StreamPosition { get; private set; }

    /// <summary>Index of the current character.</summary>
    public int CurrentPosition => StreamPosition - 1;

    public int CurrentChar { get; private set; }

    /// <summary>Position right after the "BI" keyword of the last inline image.</summary>
    public int BeginInlineImagePos { get; private set; } = -1;

    public static bool IsWhiteSpace(int ch) => ch is 0x20 or 0x0A or 0x0D or 0x09 or 0x0C or 0x00;

    /// <summary>Moves so that the byte at <paramref name="position"/> becomes the current character.</summary>
    public void Seek(int position)
    {
        StreamPosition = position;
        NextChar();
    }

    private int NextChar() => CurrentChar = StreamPosition < End ? Data[StreamPosition++] : SetEof();

    private int SetEof()
    {
        StreamPosition = End + 1;
        return -1;
    }

    private int PeekChar() => StreamPosition < End ? Data[StreamPosition] : -1;

    public PdfObject GetObject()
    {
        var comment = false;
        var ch = CurrentChar;
        while (true)
        {
            if (ch < 0) return PdfKeyword.Eof;
            if (comment)
            {
                if (ch == 0x0A || ch == 0x0D) comment = false;
            }
            else if (ch == 0x25)
            {
                comment = true;
            }
            else if (CharClass[ch] != 1)
            {
                break;
            }
            ch = NextChar();
        }

        switch (ch)
        {
            case >= 0x30 and <= 0x39:
            case 0x2B:
            case 0x2D:
            case 0x2E:
                return PdfNumber.Get(GetNumber());
            case 0x28:
                return GetString();
            case 0x2F:
                return GetName();
            case 0x5B:
                NextChar();
                return PdfKeyword.ArrayStart;
            case 0x5D:
                NextChar();
                return PdfKeyword.ArrayEnd;
            case 0x3C:
                ch = NextChar();
                if (ch == 0x3C)
                {
                    NextChar();
                    return PdfKeyword.DictStart;
                }
                return GetHexString();
            case 0x3E:
                ch = NextChar();
                if (ch == 0x3E)
                {
                    NextChar();
                    return PdfKeyword.DictEnd;
                }
                return PdfKeyword.Get(">");
            case 0x7B:
                NextChar();
                return PdfKeyword.BraceStart;
            case 0x7D:
                NextChar();
                return PdfKeyword.BraceEnd;
            case 0x29:
                NextChar();
                throw new PdfFormatException("Illegal character: )");
        }

        int len = 0;
        _chars[len++] = (char)ch;
        if (ch < 0x20 || ch > 0x7F)
        {
            int next = PeekChar();
            if (next >= 0x20 && next <= 0x7F)
            {
                NextChar();
                return PdfKeyword.Get(_chars.AsSpan(0, 1));
            }
        }

        var known = _knownCommands;
        bool hasKnown = _hasKnownCommands;
        bool knownFound = hasKnown && known.Contains(_chars.AsSpan(0, 1));
        while ((ch = NextChar()) >= 0 && CharClass[ch] == 0)
        {
            if (len == 128) throw new PdfFormatException("Command token too long");
            _chars[len] = (char)ch;
            if (knownFound && !known.Contains(_chars.AsSpan(0, len + 1))) break;
            len++;
            if (hasKnown) knownFound = known.Contains(_chars.AsSpan(0, len));
        }

        var span = _chars.AsSpan(0, len);
        if (span.SequenceEqual("true")) return PdfBoolean.True;
        if (span.SequenceEqual("false")) return PdfBoolean.False;
        if (span.SequenceEqual("null")) return PdfNull.Instance;
        if (span.SequenceEqual("BI")) BeginInlineImagePos = StreamPosition;
        return PdfKeyword.Get(span);
    }

    public double GetNumber()
    {
        int ch = CurrentChar;
        bool eNotation = false;
        double divideBy = 0;
        int sign = 1;
        if (ch == 0x2D)
        {
            sign = -1;
            ch = NextChar();
            if (ch == 0x2D) ch = NextChar();
        }
        else if (ch == 0x2B)
        {
            ch = NextChar();
        }
        if (ch == 0x0A || ch == 0x0D)
        {
            do ch = NextChar(); while (ch == 0x0A || ch == 0x0D);
        }
        if (ch == 0x2E)
        {
            divideBy = 10;
            ch = NextChar();
        }
        if (ch < 0x30 || ch > 0x39)
        {
            if (IsWhiteSpace(ch) || ch == 0x28 || ch == 0x3C || ch == -1 || (ch >= 0 && CharClass[ch] == 2)) return 0;
            throw new PdfFormatException($"Invalid number: {(char)ch}");
        }

        double baseValue = ch - 0x30;
        int powerValue = 0, powerSign = 1;
        while ((ch = NextChar()) >= 0)
        {
            if (ch >= 0x30 && ch <= 0x39)
            {
                int digit = ch - 0x30;
                if (eNotation)
                {
                    powerValue = powerValue * 10 + digit;
                }
                else
                {
                    if (divideBy != 0) divideBy *= 10;
                    baseValue = baseValue * 10 + digit;
                }
            }
            else if (ch == 0x2E)
            {
                if (divideBy == 0) divideBy = 1;
                else break;
            }
            else if (ch == 0x2D)
            {
                // Badly formatted number: minus sign in the middle (ignored like pdf.js).
            }
            else if (ch == 0x45 || ch == 0x65)
            {
                ch = PeekChar();
                if (ch == 0x2B || ch == 0x2D)
                {
                    powerSign = ch == 0x2D ? -1 : 1;
                    NextChar();
                }
                else if (ch < 0x30 || ch > 0x39)
                {
                    break;
                }
                eNotation = true;
            }
            else
            {
                break;
            }
        }
        if (divideBy != 0) baseValue /= divideBy;
        if (eNotation) baseValue *= Math.Pow(10, powerSign * powerValue);
        return sign * baseValue;
    }

    private void Append(ref int len, int b)
    {
        if (len == _buffer.Length) Array.Resize(ref _buffer, _buffer.Length * 2);
        _buffer[len++] = (byte)b;
    }

    private PdfString GetString()
    {
        int numParen = 1;
        int len = 0;
        int ch = NextChar();
        while (true)
        {
            bool charBuffered = false;
            bool done = false;
            switch (ch)
            {
                case -1:
                    done = true;
                    break;
                case 0x28:
                    ++numParen;
                    Append(ref len, ch);
                    break;
                case 0x29:
                    if (--numParen == 0)
                    {
                        NextChar();
                        done = true;
                    }
                    else
                    {
                        Append(ref len, ch);
                    }
                    break;
                case 0x5C:
                    ch = NextChar();
                    switch (ch)
                    {
                        case -1: done = true; break;
                        case 0x6E: Append(ref len, '\n'); break;
                        case 0x72: Append(ref len, '\r'); break;
                        case 0x74: Append(ref len, '\t'); break;
                        case 0x62: Append(ref len, '\b'); break;
                        case 0x66: Append(ref len, '\f'); break;
                        case 0x5C:
                        case 0x28:
                        case 0x29:
                            Append(ref len, ch);
                            break;
                        case >= 0x30 and <= 0x37:
                            int x = ch & 0x0F;
                            ch = NextChar();
                            charBuffered = true;
                            if (ch >= 0x30 && ch <= 0x37)
                            {
                                x = (x << 3) + (ch & 0x0F);
                                ch = NextChar();
                                if (ch >= 0x30 && ch <= 0x37)
                                {
                                    charBuffered = false;
                                    x = (x << 3) + (ch & 0x0F);
                                }
                            }
                            Append(ref len, x & 0xFF);
                            break;
                        case 0x0D:
                            if (PeekChar() == 0x0A) NextChar();
                            break;
                        case 0x0A:
                            break;
                        default:
                            Append(ref len, ch);
                            break;
                    }
                    break;
                default:
                    Append(ref len, ch);
                    break;
            }
            if (done) break;
            if (!charBuffered) ch = NextChar();
        }
        return new PdfString(_buffer.AsSpan(0, len).ToArray());
    }

    private static int ToHexDigit(int ch)
    {
        if (ch >= 0x30 && ch <= 0x39) return ch & 0x0F;
        if ((ch >= 0x41 && ch <= 0x46) || (ch >= 0x61 && ch <= 0x66)) return (ch & 0x0F) + 9;
        return -1;
    }

    private PdfName GetName()
    {
        int len = 0;
        int ch;
        while ((ch = NextChar()) >= 0 && CharClass[ch] == 0)
        {
            if (len + 2 >= _chars.Length) Array.Resize(ref _chars, _chars.Length * 2);
            if (ch == 0x23)
            {
                ch = NextChar();
                if (ch < 0 || CharClass[ch] != 0)
                {
                    _chars[len++] = '#';
                    break;
                }
                int x = ToHexDigit(ch);
                if (x != -1)
                {
                    int previous = ch;
                    ch = NextChar();
                    int x2 = ch < 0 ? -1 : ToHexDigit(ch);
                    if (x2 == -1)
                    {
                        _chars[len++] = '#';
                        _chars[len++] = (char)previous;
                        if (ch < 0 || CharClass[ch] != 0) break;
                        _chars[len++] = (char)ch;
                        continue;
                    }
                    _chars[len++] = (char)((x << 4) | x2);
                }
                else
                {
                    _chars[len++] = '#';
                    _chars[len++] = (char)ch;
                }
            }
            else
            {
                _chars[len++] = (char)ch;
            }
        }
        return PdfName.Get(_chars.AsSpan(0, len));
    }

    private PdfString GetHexString()
    {
        int len = 0;
        int ch = CurrentChar;
        int firstDigit = -1;
        while (true)
        {
            if (ch < 0) break;
            if (ch == 0x3E)
            {
                NextChar();
                break;
            }
            if (CharClass[ch] == 1)
            {
                ch = NextChar();
                continue;
            }
            int digit = ToHexDigit(ch);
            if (digit != -1)
            {
                if (firstDigit == -1)
                {
                    firstDigit = digit;
                }
                else
                {
                    Append(ref len, (firstDigit << 4) | digit);
                    firstDigit = -1;
                }
            }
            ch = NextChar();
        }
        if (firstDigit != -1) Append(ref len, firstDigit << 4);
        return new PdfString(_buffer.AsSpan(0, len).ToArray(), isHex: true);
    }

    public void SkipToNextLine()
    {
        int ch = CurrentChar;
        while (ch >= 0)
        {
            if (ch == 0x0D)
            {
                ch = NextChar();
                if (ch == 0x0A) NextChar();
                break;
            }
            if (ch == 0x0A)
            {
                NextChar();
                break;
            }
            ch = NextChar();
        }
    }

    private static byte[] CreateCharClass()
    {
        var t = new byte[256];
        foreach (var c in new[] { 0x00, 0x09, 0x0A, 0x0C, 0x0D, 0x20 }) t[c] = 1;
        foreach (var c in "()<>[]{}/%") t[c] = 2;
        return t;
    }
}

public class PdfFormatException(string message, Exception? inner = null) : Exception(message, inner);
