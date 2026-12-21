using System.Text;

namespace PdfViewer.Core.Text;

/// <summary>Decoding of PDF text strings (ISO 32000-1, 7.9.2.2), mirroring pdf.js stringToPDFString.</summary>
public static class PdfDocEncoding
{
    private static readonly char[] s_table = CreateTable();

    private static char[] CreateTable()
    {
        var table = new char[256];
        for (int i = 0; i < 256; i++) table[i] = (char)i;
        ReadOnlySpan<char> low = ['\u02D8', '\u02C7', '\u02C6', '\u02D9', '\u02DD', '\u02DB', '\u02DA', '\u02DC'];
        low.CopyTo(table.AsSpan(0x18));
        ReadOnlySpan<char> high =
        [
            '\u2022', '\u2020', '\u2021', '\u2026', '\u2014', '\u2013', '\u0192', '\u2044', '\u2039', '\u203A', '\u2212', '\u2030',
            '\u201E', '\u201C', '\u201D', '\u2018', '\u2019', '\u201A', '\u2122', '\uFB01', '\uFB02', '\u0141', '\u0152', '\u0160',
            '\u0178', '\u017D', '\u0131', '\u0142', '\u0153', '\u0161', '\u017E', '\u009F', '\u20AC',
        ];
        high.CopyTo(table.AsSpan(0x80));
        return table;
    }

    public static string DecodeTextString(ReadOnlySpan<byte> bytes)
    {
        string? decoded = null;
        if (bytes.Length >= 2 && bytes[0] == 0xFE && bytes[1] == 0xFF)
            decoded = Encoding.BigEndianUnicode.GetString(bytes[2..(bytes.Length & ~1)]);
        else if (bytes.Length >= 2 && bytes[0] == 0xFF && bytes[1] == 0xFE)
            decoded = Encoding.Unicode.GetString(bytes[2..(bytes.Length & ~1)]);
        else if (bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF)
            decoded = Encoding.UTF8.GetString(bytes[3..]);
        if (decoded is not null) return StripEscapeSequences(decoded);

        var sb = new StringBuilder(bytes.Length);
        for (int i = 0; i < bytes.Length; i++)
        {
            if (bytes[i] == 0x1B)
            {
                while (++i < bytes.Length && bytes[i] != 0x1B) { }
                continue;
            }
            sb.Append(s_table[bytes[i]]);
        }
        return sb.ToString();
    }

    /// <summary>Removes language escape sequences (ESC lang ESC) used in UTF-16 text strings.</summary>
    private static string StripEscapeSequences(string s)
    {
        if (!s.Contains('\u001B')) return s;
        var sb = new StringBuilder(s.Length);
        for (int i = 0; i < s.Length; i++)
        {
            if (s[i] == '\u001B')
            {
                while (++i < s.Length && s[i] != '\u001B') { }
                continue;
            }
            sb.Append(s[i]);
        }
        return sb.ToString();
    }
}
