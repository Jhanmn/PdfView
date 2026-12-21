using Avalonia;
using Avalonia.Headless;
using Avalonia.Themes.Fluent;
using PdfViewer.Avalonia.Tests;

[assembly: AvaloniaTestApplication(typeof(TestAppBuilder))]

namespace PdfViewer.Avalonia.Tests;

public class TestApp : Application
{
    public TestApp()
    {
        Styles.Add(new FluentTheme());
        Styles.Add(new Themes.PdfViewerTheme());
    }
}

public static class TestAppBuilder
{
    public static AppBuilder BuildAvaloniaApp() =>
        AppBuilder.Configure<TestApp>().UseSkia().UseHeadless(new AvaloniaHeadlessPlatformOptions { UseHeadlessDrawing = false });
}
