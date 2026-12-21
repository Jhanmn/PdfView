using System.Buffers;
using System.IO.Compression;
using PdfViewer.Core.Objects;

namespace PdfViewer.Core.Filters;

/// <summary>FlateDecode with tolerance for corrupt streams (keeps the data decoded before the error, like pdf.js).</summary>
internal static class FlateFilter
{
    public static byte[] Decode(byte[] input)
    {
        if (input.Length == 0) return [];
        int offset = 0;
        if (input.Length >= 2 && (input[0] & 0x0F) == 8 && ((input[0] << 8) | input[1]) % 31 == 0)
        {
            offset = 2;
            if ((input[1] & 0x20) != 0) offset += 4; // preset dictionary id
        }
        var result = Inflate(input, offset);
        if (result.Length == 0 && offset != 0) result = Inflate(input, 0);
        return result;
    }

    private static byte[] Inflate(byte[] input, int offset)
    {
        if (offset >= input.Length) return [];
        using var source = new MemoryStream(input, offset, input.Length - offset, writable: false);
        using var deflate = new DeflateStream(source, CompressionMode.Decompress);
        using var output = new MemoryStream(Math.Min(input.Length * 4, 64 * 1024 * 1024));
        var buffer = ArrayPool<byte>.Shared.Rent(81920);
        try
        {
            int n;
            while ((n = deflate.Read(buffer, 0, buffer.Length)) > 0) output.Write(buffer, 0, n);
        }
        catch (InvalidDataException)
        {
            // corrupt stream: keep what was decoded so far
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
        return output.ToArray();
    }
}

/// <summary>PNG (10-15) and TIFF (2) predictors.</summary>
internal static class PredictorFilter
{
    public static byte[] Apply(byte[] data, PdfDictionary? parms)
    {
        if (parms is null) return data;
        int predictor = parms.GetInt(PdfName.Predictor, 1);
        if (predictor <= 1) return data;
        int colors = Math.Max(1, parms.GetInt(PdfName.Colors, 1));
        int bits = parms.Get(PdfName.BitsPerComponent, PdfName.BPC).AsInt(8);
        if (bits <= 0) bits = 8;
        int columns = Math.Max(1, parms.GetInt(PdfName.Columns, 1));
        int pixBytes = (colors * bits + 7) >> 3;
        int rowBytes = (columns * colors * bits + 7) >> 3;
        return predictor == 2 ? Tiff(data, colors, bits, columns, rowBytes) : Png(data, pixBytes, rowBytes);
    }

    private static byte[] Png(byte[] data, int pixBytes, int rowBytes)
    {
        int rows = (data.Length + rowBytes) / (rowBytes + 1);
        var output = new byte[rows * rowBytes];
        var prior = new byte[rowBytes];
        int inPos = 0, outPos = 0;
        for (int r = 0; r < rows && inPos < data.Length; r++)
        {
            int type = data[inPos++];
            int available = Math.Min(rowBytes, data.Length - inPos);
            var row = output.AsSpan(outPos, rowBytes);
            data.AsSpan(inPos, available).CopyTo(row);
            inPos += available;
            switch (type)
            {
                case 1:
                    for (int i = pixBytes; i < rowBytes; i++) row[i] = (byte)(row[i] + row[i - pixBytes]);
                    break;
                case 2:
                    for (int i = 0; i < rowBytes; i++) row[i] = (byte)(row[i] + prior[i]);
                    break;
                case 3:
                    for (int i = 0; i < pixBytes && i < rowBytes; i++) row[i] = (byte)(row[i] + (prior[i] >> 1));
                    for (int i = pixBytes; i < rowBytes; i++) row[i] = (byte)(row[i] + ((prior[i] + row[i - pixBytes]) >> 1));
                    break;
                case 4:
                    for (int i = 0; i < rowBytes; i++)
                    {
                        int a = i >= pixBytes ? row[i - pixBytes] : 0;
                        int b = prior[i];
                        int c = i >= pixBytes ? prior[i - pixBytes] : 0;
                        int p = a + b - c;
                        int pa = Math.Abs(p - a), pb = Math.Abs(p - b), pc = Math.Abs(p - c);
                        row[i] = (byte)(row[i] + (pa <= pb && pa <= pc ? a : pb <= pc ? b : c));
                    }
                    break;
            }
            row.CopyTo(prior);
            outPos += rowBytes;
        }
        return outPos == output.Length ? output : output.AsSpan(0, outPos).ToArray();
    }

    private static byte[] Tiff(byte[] data, int colors, int bits, int columns, int rowBytes)
    {
        int rows = data.Length / rowBytes;
        var output = new byte[rows * rowBytes];
        Array.Copy(data, output, output.Length);
        for (int r = 0; r < rows; r++)
        {
            var row = output.AsSpan(r * rowBytes, rowBytes);
            if (bits == 8)
            {
                for (int i = colors; i < rowBytes; i++) row[i] = (byte)(row[i] + row[i - colors]);
            }
            else if (bits == 16)
            {
                int bpp = colors * 2;
                for (int i = bpp; i + 1 < rowBytes; i += 2)
                {
                    int sum = ((row[i] << 8) | row[i + 1]) + ((row[i - bpp] << 8) | row[i - bpp + 1]);
                    row[i] = (byte)(sum >> 8);
                    row[i + 1] = (byte)sum;
                }
            }
            else
            {
                // generic bit depths: differences between successive samples of the same component
                int mask = (1 << bits) - 1;
                var prev = new int[colors];
                long bitPos = 0;
                for (int c = 0; c < columns; c++)
                {
                    for (int k = 0; k < colors; k++)
                    {
                        int v = (int)ReadBits(row, bitPos, bits);
                        v = (v + prev[k]) & mask;
                        prev[k] = v;
                        WriteBits(row, bitPos, bits, v);
                        bitPos += bits;
                    }
                }
            }
        }
        return output;
    }

    private static long ReadBits(Span<byte> row, long bitPos, int bits)
    {
        long v = 0;
        for (int i = 0; i < bits; i++, bitPos++)
            v = (v << 1) | (uint)((row[(int)(bitPos >> 3)] >> (7 - (int)(bitPos & 7))) & 1);
        return v;
    }

    private static void WriteBits(Span<byte> row, long bitPos, int bits, int value)
    {
        for (int i = bits - 1; i >= 0; i--, bitPos++)
        {
            int idx = (int)(bitPos >> 3), shift = 7 - (int)(bitPos & 7);
            row[idx] = (byte)((row[idx] & ~(1 << shift)) | (((value >> i) & 1) << shift));
        }
    }
}

/// <summary>LZWDecode (port of pdf.js LZWStream).</summary>
internal static class LzwFilter
{
    public static byte[] Decode(byte[] input, int earlyChange)
    {
        const int maxDict = 4096;
        var values = new byte[maxDict];
        var lengths = new ushort[maxDict];
        var prevCodes = new ushort[maxDict];
        var sequence = new byte[maxDict];
        for (int i = 0; i < 256; i++)
        {
            values[i] = (byte)i;
            lengths[i] = 1;
        }
        var output = new MemoryStream(input.Length * 3);
        int codeLength = 9, nextCode = 258, prevCode = 0, seqLen = 0;
        int cachedData = 0, bitsCached = 0, inPos = 0;
        while (true)
        {
            while (bitsCached < codeLength)
            {
                if (inPos >= input.Length) return output.ToArray();
                cachedData = (cachedData << 8) | input[inPos++];
                bitsCached += 8;
            }
            bitsCached -= codeLength;
            int code = (cachedData >>> bitsCached) & ((1 << codeLength) - 1);
            bool hasPrev = seqLen > 0;
            if (code < 256)
            {
                sequence[0] = (byte)code;
                seqLen = 1;
            }
            else if (code >= 258)
            {
                if (code < nextCode)
                {
                    seqLen = lengths[code];
                    for (int j = seqLen - 1, q = code; j >= 0; j--)
                    {
                        sequence[j] = values[q];
                        q = prevCodes[q];
                    }
                }
                else
                {
                    if (seqLen >= maxDict - 1) return output.ToArray();
                    sequence[seqLen++] = sequence[0];
                }
            }
            else if (code == 256)
            {
                codeLength = 9;
                nextCode = 258;
                seqLen = 0;
                continue;
            }
            else
            {
                return output.ToArray();
            }

            if (hasPrev && nextCode < maxDict)
            {
                prevCodes[nextCode] = (ushort)prevCode;
                lengths[nextCode] = (ushort)(lengths[prevCode] + 1);
                values[nextCode] = sequence[0];
                nextCode++;
                int v = nextCode + earlyChange;
                codeLength = (v & (v - 1)) != 0 ? codeLength : Math.Min((int)(Math.Log(v) / 0.6931471805599453 + 1), 12);
            }
            prevCode = code;
            output.Write(sequence, 0, seqLen);
        }
    }
}

internal static class Ascii85Filter
{
    public static byte[] Decode(byte[] input)
    {
        var output = new MemoryStream(input.Length * 4 / 5 + 4);
        Span<int> group = stackalloc int[5];
        int count = 0;
        int i = 0;
        // Skip an optional "<~" prefix.
        while (i < input.Length && Parsing.Lexer.IsWhiteSpace(input[i])) i++;
        if (i + 1 < input.Length && input[i] == '<' && input[i + 1] == '~') i += 2;
        for (; i < input.Length; i++)
        {
            int c = input[i];
            if (c == '~') break;
            if (Parsing.Lexer.IsWhiteSpace(c)) continue;
            if (c == 'z' && count == 0)
            {
                output.Write([0, 0, 0, 0]);
                continue;
            }
            if (c < '!' || c > 'u') continue;
            group[count++] = c - '!';
            if (count == 5)
            {
                Flush(output, group, 5);
                count = 0;
            }
        }
        if (count > 1)
        {
            for (int k = count; k < 5; k++) group[k] = 84;
            Flush(output, group, count);
        }
        return output.ToArray();
    }

    private static void Flush(MemoryStream output, Span<int> group, int count)
    {
        uint value = 0;
        for (int k = 0; k < 5; k++) value = unchecked(value * 85 + (uint)group[k]);
        Span<byte> bytes = [(byte)(value >> 24), (byte)(value >> 16), (byte)(value >> 8), (byte)value];
        output.Write(bytes[..(count - 1)]);
    }
}

internal static class AsciiHexFilter
{
    public static byte[] Decode(byte[] input)
    {
        var output = new byte[(input.Length + 1) / 2];
        int n = 0, first = -1;
        foreach (byte c in input)
        {
            if (c == '>') break;
            int d = c >= '0' && c <= '9' ? c - '0' : c >= 'A' && c <= 'F' ? c - 'A' + 10 : c >= 'a' && c <= 'f' ? c - 'a' + 10 : -1;
            if (d < 0) continue;
            if (first < 0) first = d;
            else
            {
                output[n++] = (byte)((first << 4) | d);
                first = -1;
            }
        }
        if (first >= 0) output[n++] = (byte)(first << 4);
        return output.AsSpan(0, n).ToArray();
    }
}

internal static class RunLengthFilter
{
    public static byte[] Decode(byte[] input)
    {
        var output = new MemoryStream(input.Length * 2);
        int i = 0;
        while (i < input.Length)
        {
            int n = input[i++];
            if (n == 128) break;
            if (n < 128)
            {
                int count = Math.Min(n + 1, input.Length - i);
                output.Write(input, i, count);
                i += count;
            }
            else if (i < input.Length)
            {
                byte b = input[i++];
                for (int k = 0; k < 257 - n; k++) output.WriteByte(b);
            }
        }
        return output.ToArray();
    }
}
