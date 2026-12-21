using System.Globalization;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Metadata;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Platform.Storage;
using PdfViewer.Core;

namespace PdfViewer.Avalonia.Controls;

public enum PdfSidebarMode { Thumbnails, Outline }

/// <summary>
/// Complete PDF viewer: toolbar (navigation, zoom, rotation, tools, search), sidebar (thumbnails, outline) and a
/// <see cref="PdfView"/>. Modeled after the pdf.js viewer used by pdfcraft.
/// </summary>
[TemplatePart("PART_View", typeof(PdfView))]
public class PdfViewer : TemplatedControl
{
    public static readonly StyledProperty<PdfDocument?> DocumentProperty = AvaloniaProperty.Register<PdfViewer, PdfDocument?>(nameof(Document));
    public static readonly StyledProperty<string?> SourceProperty = AvaloniaProperty.Register<PdfViewer, string?>(nameof(Source));
    public static readonly StyledProperty<bool> IsSidebarOpenProperty = AvaloniaProperty.Register<PdfViewer, bool>(nameof(IsSidebarOpen), true);
    public static readonly StyledProperty<PdfSidebarMode> SidebarModeProperty = AvaloniaProperty.Register<PdfViewer, PdfSidebarMode>(nameof(SidebarMode));
    public static readonly StyledProperty<bool> ShowToolbarProperty = AvaloniaProperty.Register<PdfViewer, bool>(nameof(ShowToolbar), true);
    public static readonly StyledProperty<bool> ShowOpenButtonProperty = AvaloniaProperty.Register<PdfViewer, bool>(nameof(ShowOpenButton), true);

    private PdfView? _view;
    private TextBox? _pageBox, _searchBox, _passwordBox;
    private TextBlock? _pageCountText, _searchCountText, _statusText;
    private ComboBox? _zoomBox;
    private ListBox? _thumbnails;
    private TreeView? _outline;
    private ToggleButton? _panToggle, _sidebarToggle;
    private Control? _passwordPanel;
    private bool _syncingThumbnails, _syncingZoom;

    private static readonly (string Label, double? Zoom, PdfZoomMode Mode)[] s_zoomItems =
    [
        ("Page width", null, PdfZoomMode.FitWidth), ("Page fit", null, PdfZoomMode.FitPage),
        ("50%", 0.5, PdfZoomMode.Custom), ("75%", 0.75, PdfZoomMode.Custom), ("100%", 1, PdfZoomMode.Custom), ("125%", 1.25, PdfZoomMode.Custom),
        ("150%", 1.5, PdfZoomMode.Custom), ("200%", 2, PdfZoomMode.Custom), ("300%", 3, PdfZoomMode.Custom), ("400%", 4, PdfZoomMode.Custom),
    ];

    public PdfDocument? Document { get => GetValue(DocumentProperty); set => SetValue(DocumentProperty, value); }
    public string? Source { get => GetValue(SourceProperty); set => SetValue(SourceProperty, value); }
    public bool IsSidebarOpen { get => GetValue(IsSidebarOpenProperty); set => SetValue(IsSidebarOpenProperty, value); }
    public PdfSidebarMode SidebarMode { get => GetValue(SidebarModeProperty); set => SetValue(SidebarModeProperty, value); }
    public bool ShowToolbar { get => GetValue(ShowToolbarProperty); set => SetValue(ShowToolbarProperty, value); }
    public bool ShowOpenButton { get => GetValue(ShowOpenButtonProperty); set => SetValue(ShowOpenButtonProperty, value); }

    /// <summary>The page view hosted by the template (available after the template was applied).</summary>
    public PdfView? View => _view;

    public Task OpenAsync(string path, string? password = null) => _view?.OpenAsync(path, password) ?? Task.CompletedTask;
    public Task OpenAsync(Stream stream, string? password = null) => _view?.OpenAsync(stream, password) ?? Task.CompletedTask;

    protected override void OnApplyTemplate(TemplateAppliedEventArgs e)
    {
        base.OnApplyTemplate(e);
        if (_view is not null) _view.PropertyChanged -= OnViewPropertyChanged;
        var ns = e.NameScope;
        _view = ns.Find<PdfView>("PART_View");
        _pageBox = ns.Find<TextBox>("PART_PageBox");
        _searchBox = ns.Find<TextBox>("PART_SearchBox");
        _passwordBox = ns.Find<TextBox>("PART_PasswordBox");
        _pageCountText = ns.Find<TextBlock>("PART_PageCount");
        _searchCountText = ns.Find<TextBlock>("PART_SearchCount");
        _statusText = ns.Find<TextBlock>("PART_Status");
        _zoomBox = ns.Find<ComboBox>("PART_ZoomBox");
        _thumbnails = ns.Find<ListBox>("PART_Thumbnails");
        _outline = ns.Find<TreeView>("PART_Outline");
        _panToggle = ns.Find<ToggleButton>("PART_PanToggle");
        _sidebarToggle = ns.Find<ToggleButton>("PART_SidebarToggle");
        _passwordPanel = ns.Find<Control>("PART_PasswordPanel");

        void Click(string name, Action action)
        {
            if (ns.Find<Button>(name) is { } b) b.Click += (_, _) => action();
        }
        Click("PART_PrevButton", () => _view?.PreviousPage());
        Click("PART_NextButton", () => _view?.NextPage());
        Click("PART_ZoomInButton", () => _view?.ZoomIn());
        Click("PART_ZoomOutButton", () => _view?.ZoomOut());
        Click("PART_RotateLeftButton", () => _view?.RotateCounterClockwise());
        Click("PART_RotateRightButton", () => _view?.RotateClockwise());
        Click("PART_SearchPrevButton", () => _view?.FindPrevious());
        Click("PART_SearchNextButton", () => _view?.FindNext());
        Click("PART_OpenButton", () => _ = OpenWithDialogAsync());
        Click("PART_PasswordButton", SubmitPassword);
        Click("PART_ThumbnailsTab", () => SidebarMode = PdfSidebarMode.Thumbnails);
        Click("PART_OutlineTab", () => SidebarMode = PdfSidebarMode.Outline);

        if (_panToggle is not null)
            _panToggle.IsCheckedChanged += (_, _) => { if (_view is not null) _view.InteractionMode = _panToggle.IsChecked == true ? PdfInteractionMode.Pan : PdfInteractionMode.Select; };
        if (_sidebarToggle is not null)
        {
            _sidebarToggle.IsChecked = IsSidebarOpen;
            _sidebarToggle.IsCheckedChanged += (_, _) => IsSidebarOpen = _sidebarToggle.IsChecked == true;
        }
        if (_pageBox is not null) _pageBox.KeyDown += OnPageBoxKeyDown;
        if (_searchBox is not null) _searchBox.KeyDown += OnSearchBoxKeyDown;
        if (_passwordBox is not null) _passwordBox.KeyDown += (_, args) => { if (args.Key == Key.Enter) SubmitPassword(); };
        if (_zoomBox is not null)
        {
            _zoomBox.ItemsSource = s_zoomItems.Select(z => z.Label).ToList();
            _zoomBox.SelectionChanged += OnZoomSelectionChanged;
        }
        if (_thumbnails is not null) _thumbnails.SelectionChanged += OnThumbnailSelected;
        if (_outline is not null) _outline.SelectionChanged += OnOutlineSelected;

        if (_view is not null)
        {
            _view.PropertyChanged += OnViewPropertyChanged;
            if (Document is not null) _view.Document = Document;
            else if (Source is { Length: > 0 } src) _ = _view.OpenAsync(src);
        }
        UpdateDocumentUi();
        UpdateSidebar();
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == DocumentProperty && _view is not null && !ReferenceEquals(_view.Document, Document)) _view.Document = Document;
        else if (change.Property == SourceProperty && _view is not null && change.GetNewValue<string?>() is { Length: > 0 } path) _ = _view.OpenAsync(path);
        else if (change.Property == SidebarModeProperty || change.Property == IsSidebarOpenProperty) UpdateSidebar();
    }

    private void UpdateSidebar()
    {
        if (_sidebarToggle is not null) _sidebarToggle.IsChecked = IsSidebarOpen;
        if (_thumbnails is not null) _thumbnails.IsVisible = SidebarMode == PdfSidebarMode.Thumbnails;
        if (_outline is not null) _outline.IsVisible = SidebarMode == PdfSidebarMode.Outline;
    }

    private void OnViewPropertyChanged(object? sender, AvaloniaPropertyChangedEventArgs e)
    {
        if (_view is null) return;
        if (e.Property == PdfView.DocumentProperty)
        {
            if (!ReferenceEquals(Document, _view.Document)) SetCurrentValue(DocumentProperty, _view.Document);
            UpdateDocumentUi();
        }
        else if (e.Property == PdfView.PageNumberProperty)
        {
            if (_pageBox is not null && !_pageBox.IsFocused) _pageBox.Text = _view.PageNumber.ToString(CultureInfo.InvariantCulture);
            if (_thumbnails is not null && _view.PageNumber > 0)
            {
                _syncingThumbnails = true;
                _thumbnails.SelectedIndex = _view.PageNumber - 1;
                _thumbnails.ScrollIntoView(_view.PageNumber - 1);
                _syncingThumbnails = false;
            }
        }
        else if (e.Property == PdfView.ZoomProperty || e.Property == PdfView.ZoomModeProperty) UpdateZoomUi();
        else if (e.Property == PdfView.SearchResultCountProperty || e.Property == PdfView.CurrentSearchResultProperty)
        {
            if (_searchCountText is not null)
                _searchCountText.Text = _view.SearchResultCount == 0 ? (string.IsNullOrWhiteSpace(_searchBox?.Text) ? "" : "0 matches")
                    : $"{_view.CurrentSearchResult + 1} of {_view.SearchResultCount}";
        }
        else if (e.Property == PdfView.IsLoadingProperty || e.Property == PdfView.LoadErrorProperty || e.Property == PdfView.IsPasswordRequiredProperty)
        {
            if (_statusText is not null)
            {
                _statusText.Text = _view.IsLoading ? "Loading…" : _view.LoadError ?? "";
                _statusText.IsVisible = _view.IsLoading || _view.LoadError is not null;
            }
            if (_passwordPanel is not null) _passwordPanel.IsVisible = _view.IsPasswordRequired;
            if (_view.IsPasswordRequired) _passwordBox?.Focus();
        }
    }

    private void UpdateDocumentUi()
    {
        var doc = _view?.Document;
        if (_pageCountText is not null) _pageCountText.Text = doc is null ? "/ 0" : $"/ {doc.PageCount}";
        if (_pageBox is not null) _pageBox.Text = doc is null ? "" : _view!.PageNumber.ToString(CultureInfo.InvariantCulture);
        if (_thumbnails is not null) _thumbnails.ItemsSource = doc is null ? null : Enumerable.Range(0, doc.PageCount).Select(i => new PdfThumbnailItem(doc, i)).ToList();
        if (_outline is not null) _outline.ItemsSource = doc?.Outline;
        if (doc is not null && doc.Outline.Count > 0 && SidebarMode == PdfSidebarMode.Thumbnails && _outline is not null) { }
        if (_searchCountText is not null) _searchCountText.Text = "";
        UpdateZoomUi();
    }

    private void UpdateZoomUi()
    {
        if (_zoomBox is null || _view is null) return;
        _syncingZoom = true;
        int index = _view.ZoomMode switch
        {
            PdfZoomMode.FitWidth => 0,
            PdfZoomMode.FitPage => 1,
            _ => Array.FindIndex(s_zoomItems, z => z.Zoom is { } v && Math.Abs(v - _view.Zoom) < 0.005),
        };
        if (index >= 0) _zoomBox.SelectedIndex = index;
        else
        {
            var items = s_zoomItems.Select(z => z.Label).ToList();
            items.Add($"{_view.Zoom * 100:0}%");
            _zoomBox.ItemsSource = items;
            _zoomBox.SelectedIndex = items.Count - 1;
        }
        _syncingZoom = false;
    }

    private void OnZoomSelectionChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (_syncingZoom || _view is null || _zoomBox is null) return;
        int i = _zoomBox.SelectedIndex;
        if ((uint)i >= (uint)s_zoomItems.Length) return;
        var item = s_zoomItems[i];
        if (item.Zoom is { } z) _view.ZoomTo(z, null);
        else _view.ZoomMode = item.Mode;
        _zoomBox.ItemsSource = s_zoomItems.Select(x => x.Label).ToList();
        _syncingZoom = true;
        _zoomBox.SelectedIndex = i;
        _syncingZoom = false;
    }

    private void OnPageBoxKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter || _view is null || _pageBox is null) return;
        if (int.TryParse(_pageBox.Text, out var n)) _view.GoToPage(n);
        _view.Focus();
        e.Handled = true;
    }

    private void OnSearchBoxKeyDown(object? sender, KeyEventArgs e)
    {
        if (_view is null || _searchBox is null) return;
        if (e.Key == Key.Enter)
        {
            if (_view.SearchResultCount > 0 && e.KeyModifiers.HasFlag(KeyModifiers.Shift)) _view.FindPrevious();
            else if (_view.SearchResultCount > 0 && _lastQuery == _searchBox.Text) _view.FindNext();
            else
            {
                _lastQuery = _searchBox.Text;
                _ = _view.SearchAsync(_searchBox.Text ?? "");
            }
            e.Handled = true;
        }
        else if (e.Key == Key.Escape)
        {
            _searchBox.Text = "";
            _lastQuery = null;
            _view.ClearSearch();
            _view.Focus();
            e.Handled = true;
        }
    }

    private string? _lastQuery;

    protected override void OnKeyDown(KeyEventArgs e)
    {
        base.OnKeyDown(e);
        if (e.Handled) return;
        bool ctrl = e.KeyModifiers.HasFlag(KeyModifiers.Control) || e.KeyModifiers.HasFlag(KeyModifiers.Meta);
        if (ctrl && e.Key == Key.F && _searchBox is not null)
        {
            _searchBox.Focus();
            _searchBox.SelectAll();
            e.Handled = true;
        }
        else if (ctrl && e.Key == Key.O && ShowOpenButton)
        {
            _ = OpenWithDialogAsync();
            e.Handled = true;
        }
        else if (e.Key == Key.F3 && _view is not null)
        {
            if (e.KeyModifiers.HasFlag(KeyModifiers.Shift)) _view.FindPrevious();
            else _view.FindNext();
            e.Handled = true;
        }
    }

    private void OnThumbnailSelected(object? sender, SelectionChangedEventArgs e)
    {
        if (_syncingThumbnails || _view is null || _thumbnails is null || _thumbnails.SelectedIndex < 0) return;
        int index = _thumbnails.SelectedIndex;
        _view.GoToPage(index + 1);
    }

    private void OnOutlineSelected(object? sender, SelectionChangedEventArgs e)
    {
        if (_outline?.SelectedItem is not PdfOutlineItem item || _view is null) return;
        if (item.Destination is { } dest) _view.NavigateTo(dest);
        else if (item.Uri is { } uri && Uri.TryCreate(uri, UriKind.Absolute, out var u) && (u.Scheme == Uri.UriSchemeHttp || u.Scheme == Uri.UriSchemeHttps))
            _ = TopLevel.GetTopLevel(this)?.Launcher.LaunchUriAsync(u);
    }

    private void SubmitPassword()
    {
        if (_view is null || _passwordBox is null) return;
        var password = _passwordBox.Text ?? "";
        _passwordBox.Text = "";
        _ = _view.SubmitPasswordAsync(password);
    }

    /// <summary>Shows the platform file picker and opens the selected PDF.</summary>
    public async Task OpenWithDialogAsync()
    {
        var storage = TopLevel.GetTopLevel(this)?.StorageProvider;
        if (storage is null || _view is null) return;
        var files = await storage.OpenFilePickerAsync(new FilePickerOpenOptions
        {
            Title = "Open PDF",
            AllowMultiple = false,
            FileTypeFilter = [new FilePickerFileType("PDF documents") { Patterns = ["*.pdf"], MimeTypes = ["application/pdf"] }, FilePickerFileTypes.All],
        }).ConfigureAwait(true);
        if (files.Count == 0) return;
        if (files[0].TryGetLocalPath() is { } path) await _view.OpenAsync(path).ConfigureAwait(true);
        else
        {
            await using var stream = await files[0].OpenReadAsync().ConfigureAwait(true);
            await _view.OpenAsync(stream).ConfigureAwait(true);
        }
    }
}

/// <summary>Item of the thumbnail list.</summary>
public sealed record PdfThumbnailItem(PdfDocument Document, int PageIndex)
{
    public string Label => Document.GetPageLabel(PageIndex) ?? (PageIndex + 1).ToString(CultureInfo.InvariantCulture);
}
