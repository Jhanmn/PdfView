namespace PdfViewer.Core.Filters;

/// <summary>Combination operators of ITU-T T.88 (7.4.1.5).</summary>
internal enum Jbig2Operator
{
    Or,
    And,
    Xor,
    Xnor,
    Replace,
}

/// <summary>Bi-level bitmap with one byte per pixel (1 = black).</summary>
internal sealed class Jbig2Bitmap(int width, int height)
{
    public int Width { get; } = width;
    public int Height { get; } = height;
    public byte[] Data { get; } = new byte[width * height];

    /// <summary>Pixels outside of the bitmap are 0.</summary>
    public int GetPixel(int x, int y) => (uint)x < (uint)Width && (uint)y < (uint)Height ? Data[y * Width + x] : 0;

    public Span<byte> Row(int y) => Data.AsSpan(y * Width, Width);

    /// <summary>Draws <paramref name="source"/> with its top left corner at (x, y), clipped to this bitmap.</summary>
    public void Compose(Jbig2Bitmap source, long x, long y, Jbig2Operator op)
    {
        int x0 = (int)Math.Clamp(x, 0, Width), x1 = (int)Math.Clamp(x + source.Width, 0, Width);
        int y0 = (int)Math.Clamp(y, 0, Height), y1 = (int)Math.Clamp(y + source.Height, 0, Height);
        if (x1 <= x0) return;
        for (int row = y0; row < y1; row++)
        {
            var src = source.Row((int)(row - y)).Slice((int)(x0 - x), x1 - x0);
            var dst = Row(row)[x0..x1];
            switch (op)
            {
                case Jbig2Operator.Or:
                    for (int i = 0; i < dst.Length; i++) dst[i] |= src[i];
                    break;
                case Jbig2Operator.And:
                    for (int i = 0; i < dst.Length; i++) dst[i] &= src[i];
                    break;
                case Jbig2Operator.Xor:
                    for (int i = 0; i < dst.Length; i++) dst[i] ^= src[i];
                    break;
                case Jbig2Operator.Xnor:
                    for (int i = 0; i < dst.Length; i++) dst[i] ^= (byte)(src[i] ^ 1);
                    break;
                default:
                    src.CopyTo(dst);
                    break;
            }
        }
    }

    /// <summary>Copies a rectangle; parts outside of this bitmap are 0.</summary>
    public Jbig2Bitmap Extract(int x, int y, int width, int height)
    {
        var result = new Jbig2Bitmap(width, height);
        result.Compose(this, -(long)x, -(long)y, Jbig2Operator.Replace);
        return result;
    }

    /// <summary>
    /// Packs the bitmap to rows of 1-bit samples, cropped or padded with white to the given size. JBIG2Decode yields
    /// 0 for black pixels (ISO 32000-1, 7.4.7), so the bits are inverted.
    /// </summary>
    public byte[] ToPackedSamples(int width, int height)
    {
        int rowBytes = (width + 7) >> 3;
        var output = new byte[(long)rowBytes * height];
        Array.Fill(output, (byte)0xFF);
        int w = Math.Min(width, Width), h = Math.Min(height, Height);
        for (int y = 0; y < h; y++)
        {
            var src = Row(y);
            var dst = output.AsSpan(y * rowBytes, rowBytes);
            for (int x = 0; x < w; x++)
                if (src[x] != 0) dst[x >> 3] &= (byte)~(0x80 >> (x & 7));
        }
        return output;
    }
}
