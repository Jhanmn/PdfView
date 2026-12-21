using Avalonia.Media;
using PdfViewer.Core.Fonts;

namespace PdfViewer.Avalonia.Rendering;

/// <summary>Resolves non-embedded PDF fonts against the fonts installed on the system via Avalonia's <see cref="FontManager"/>.</summary>
public sealed class AvaloniaSystemFontProvider : ISystemFontProvider
{
    private static int s_installed;

    /// <summary>Registers the provider once (called automatically by the viewer controls).</summary>
    public static void EnsureInstalled()
    {
        if (Interlocked.Exchange(ref s_installed, 1) == 0 && PdfFontSubstitution.SystemFontProvider is null)
            PdfFontSubstitution.SystemFontProvider = new AvaloniaSystemFontProvider();
    }

    public byte[]? GetFontData(string familyName, bool bold, bool italic)
    {
        try
        {
            var typeface = new Typeface(familyName, italic ? FontStyle.Italic : FontStyle.Normal, bold ? FontWeight.Bold : FontWeight.Normal);
            if (!FontManager.Current.TryGetGlyphTypeface(typeface, out var glyphTypeface)) return null;
            // Avoid silently substituting the default UI font for an unknown family.
            bool matches = string.Equals(glyphTypeface.FamilyName, familyName, StringComparison.OrdinalIgnoreCase) ||
                           glyphTypeface.FamilyNames.Values.Any(n => string.Equals(n, familyName, StringComparison.OrdinalIgnoreCase));
            if (!matches) return null;
            if (!glyphTypeface.PlatformTypeface.TryGetStream(out var stream)) return null;
            using (stream)
            {
                using var ms = new MemoryStream();
                stream.CopyTo(ms);
                return ms.ToArray();
            }
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            return null;
        }
    }
}
