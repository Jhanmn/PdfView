using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Platform.Storage;

namespace PdfViewer.Demo;

public partial class MainWindow : Window
{
    public MainWindow() : this(null) { }

    public MainWindow(string? path)
    {
        InitializeComponent();
        if (path is not null) Viewer.Source = path;
        DragDrop.SetAllowDrop(this, true);
        AddHandler(DragDrop.DropEvent, OnDrop);
    }

    private async void OnDrop(object? sender, DragEventArgs e)
    {
        var file = e.DataTransfer.TryGetFiles()?.FirstOrDefault();
        if (file?.TryGetLocalPath() is { } path && path.EndsWith(".pdf", StringComparison.OrdinalIgnoreCase))
            await Viewer.OpenAsync(path);
    }
}
