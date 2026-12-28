using System.Numerics;

namespace PdfViewer.Core.Filters;

/// <summary>
/// Inverse discrete wavelet transforms (ITU-T T.800, annex F): the reversible 5-3 and the irreversible 9-7 filter, both
/// implemented with lifting. The buffer holds the low-pass part of each level in front of the high-pass part.
/// </summary>
internal static class J2kWavelet
{
    private const float Alpha = -1.586134342059924f, Beta = -0.052980118572961f, Gamma = 0.882911075530934f, Delta = 0.443506852043971f;
    private const float K = 1.230174104914001f;

    /// <summary>Number of columns that are transformed together; keeps the vertical pass cache friendly.</summary>
    private static readonly int ColumnBatch = Vector<int>.Count * 4;

    /// <summary>
    /// Combines the four sub-bands of one level in the top left <paramref name="width"/> x <paramref name="height"/> part
    /// of the buffer. (x0, y0) is the position of the level on its reference grid, which decides whether low-pass or
    /// high-pass samples come first.
    /// </summary>
    public static void Inverse<T>(T[] buffer, int stride, int x0, int y0, int width, int height) where T : unmanaged, INumber<T>
    {
        int oddX = x0 & 1, oddY = y0 & 1;
        int lowWidth = (width + 1 - oddX) >> 1, lowHeight = (height + 1 - oddY) >> 1;

        Parallel.For(0, (height + 15) / 16, () => new T[width], (chunk, _, line) =>
        {
            for (int y = chunk * 16; y < Math.Min(height, chunk * 16 + 16); y++)
            {
                var row = buffer.AsSpan(y * stride, width);
                for (int i = 0; i < lowWidth; i++) line[2 * i + oddX] = row[i];
                for (int i = lowWidth; i < width; i++) line[2 * (i - lowWidth) + 1 - oddX] = row[i];
                Lift(line, 1, width, oddX);
                line.AsSpan().CopyTo(row);
            }
            return line;
        }, _ => { });

        int batch = ColumnBatch;
        Parallel.For(0, (width + batch - 1) / batch, () => new T[height * batch], (chunk, _, columns) =>
        {
            int x = chunk * batch, count = Math.Min(batch, width - x);
            for (int y = 0; y < height; y++)
            {
                int target = y < lowHeight ? 2 * y + oddY : 2 * (y - lowHeight) + 1 - oddY;
                buffer.AsSpan(y * stride + x, count).CopyTo(columns.AsSpan(target * batch));
            }
            Lift(columns, batch, height, oddY);
            for (int y = 0; y < height; y++) columns.AsSpan(y * batch, count).CopyTo(buffer.AsSpan(y * stride + x));
            return columns;
        }, _ => { });
    }

    /// <summary>
    /// One-dimensional synthesis of <paramref name="length"/> interleaved elements, each being a group of
    /// <paramref name="size"/> independent samples. <paramref name="odd"/> is 1 if the first element is a high-pass one.
    /// </summary>
    private static void Lift<T>(T[] samples, int size, int length, int odd) where T : unmanaged, INumber<T>
    {
        if (typeof(T) == typeof(int)) Lift53((int[])(object)samples, size, length, odd);
        else Lift97((float[])(object)samples, size, length, odd);
    }

    private static void Lift53(int[] s, int size, int length, int odd)
    {
        if (length == 1)
        {
            if (odd != 0)
                for (int i = 0; i < size; i++) s[i] >>= 1;
            return;
        }
        for (int i = odd; i < length; i += 2)
        {
            var (a, b, target) = Neighbors(s, size, length, i);
            int k = 0;
            if (size >= Vector<int>.Count)
            {
                var two = new Vector<int>(2);
                for (; k <= size - Vector<int>.Count; k += Vector<int>.Count)
                    (new Vector<int>(target[k..]) - ((new Vector<int>(a[k..]) + new Vector<int>(b[k..]) + two) >> 2)).CopyTo(target[k..]);
            }
            for (; k < size; k++) target[k] -= (a[k] + b[k] + 2) >> 2;
        }
        for (int i = 1 - odd; i < length; i += 2)
        {
            var (a, b, target) = Neighbors(s, size, length, i);
            int k = 0;
            if (size >= Vector<int>.Count)
            {
                for (; k <= size - Vector<int>.Count; k += Vector<int>.Count)
                    (new Vector<int>(target[k..]) + ((new Vector<int>(a[k..]) + new Vector<int>(b[k..])) >> 1)).CopyTo(target[k..]);
            }
            for (; k < size; k++) target[k] += (a[k] + b[k]) >> 1;
        }
    }

    private static void Lift97(float[] s, int size, int length, int odd)
    {
        if (length == 1)
        {
            if (odd != 0)
                for (int i = 0; i < size; i++) s[i] *= 0.5f;
            return;
        }
        for (int i = 0; i < length; i++)
        {
            float factor = (i & 1) == odd ? K : 1 / K;
            foreach (ref var sample in s.AsSpan(i * size, size)) sample *= factor;
        }
        Step(odd, Delta);
        Step(1 - odd, Gamma);
        Step(odd, Beta);
        Step(1 - odd, Alpha);

        void Step(int first, float factor)
        {
            for (int i = first; i < length; i += 2)
            {
                var (a, b, target) = Neighbors(s, size, length, i);
                int k = 0;
                if (size >= Vector<float>.Count)
                {
                    for (; k <= size - Vector<float>.Count; k += Vector<float>.Count)
                        (new Vector<float>(target[k..]) - (new Vector<float>(a[k..]) + new Vector<float>(b[k..])) * factor).CopyTo(target[k..]);
                }
                for (; k < size; k++) target[k] -= (a[k] + b[k]) * factor;
            }
        }
    }

    /// <summary>Element <paramref name="i"/> and its two neighbors, mirrored at the ends of the signal.</summary>
    private static Triple<T> Neighbors<T>(T[] s, int size, int length, int i)
    {
        int before = i == 0 ? 1 : i - 1, after = i == length - 1 ? length - 2 : i + 1;
        return new Triple<T>(s.AsSpan(before * size, size), s.AsSpan(after * size, size), s.AsSpan(i * size, size));
    }

    private readonly ref struct Triple<T>(Span<T> before, Span<T> after, Span<T> target)
    {
        private readonly Span<T> _before = before, _after = after, _target = target;

        public void Deconstruct(out Span<T> before, out Span<T> after, out Span<T> target)
        {
            before = _before;
            after = _after;
            target = _target;
        }
    }
}
