using Avalonia.Markup.Xaml;
using Avalonia.Styling;

namespace PdfViewer.Avalonia.Themes;

/// <summary>
/// Default control themes for <see cref="Controls.PdfView"/> and <see cref="Controls.PdfViewer"/>.
/// Add it to your application styles after the base theme: <c>&lt;pdf:PdfViewerTheme /&gt;</c>.
/// </summary>
public class PdfViewerTheme : Styles
{
    public PdfViewerTheme() => AvaloniaXamlLoader.Load(this);
}
