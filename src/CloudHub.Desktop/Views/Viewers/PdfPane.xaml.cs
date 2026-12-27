using CloudHub.Core.Abstractions;
using CloudHub.Core.ViewModels;
using CloudHub.Desktop.Platform;
using CommunityToolkit.Mvvm.ComponentModel;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using Windows.Data.Pdf;
using Windows.Storage.Streams;
using Windows.System;
using DispatcherQueueTimer = Microsoft.UI.Dispatching.DispatcherQueueTimer;

namespace CloudHub.Desktop.Views.Viewers;

/// <summary>One page, drawn once it is on screen and forgotten when it has left.</summary>
public sealed partial class PdfPageRow(int number, double width, double height) : ObservableObject
{
    [ObservableProperty] public partial double Width { get; set; }
    [ObservableProperty] public partial double Height { get; set; }
    [ObservableProperty] public partial BitmapImage? Picture { get; set; }
    public string Name => $"Page {number + 1}";
    internal int Number => number;
    internal double Ratio => height / width;
    internal double Natural => width;
    internal bool IsShown { get; set; }
    /// <summary>The width it was last drawn for.</summary>
    internal double Drawn { get; set; }
}

public sealed partial class PdfPane : UserControl, IPane
{
    private readonly DispatcherQueueTimer _redraw;
    private readonly SemaphoreSlim _drawing = new(2);
    private PdfDocument? _document;
    private IReadOnlyList<PdfPageRow> _rows = [];
    private ViewerViewModel? _viewer;
    private ScrollViewer? _scroller;
    private double _zoom = 1;
    private bool _fitted = true;

    public PdfPane()
    {
        InitializeComponent();
        _redraw = DispatcherQueue.CreateTimer();
        (_redraw.Interval, _redraw.IsRepeating) = (TimeSpan.FromMilliseconds(200), false);
        _redraw.Tick += (_, _) => { foreach (var row in _rows) if (row.IsShown) _ = DrawAsync(row); };
    }

    public async Task ShowAsync(ViewerViewModel viewer)
    {
        _viewer = viewer;
        var closing = viewer.Closing;
        Exception? broken = null;
        try
        {
            // Readers of PDF jump about for small parts, so small blocks.
            var stream = new RangedStream(viewer.OpenFile(256 << 10), "application/pdf", e => broken = e);
            PdfDocument document;
            for (string? password = null; ;)
            {
                try
                {
                    document = password is null ? await PdfDocument.LoadFromStreamAsync(stream) : await PdfDocument.LoadFromStreamAsync(stream, password);
                    break;
                }
                // "The specified network password is not correct" is how Windows says that a PDF is locked.
                catch (Exception e) when (broken is null && e.HResult == unchecked((int)0x8007052B))
                {
                    password = await App.Get<IDialogs>().AskPasswordAsync("This document is locked", password is null ? $"“{viewer.Title}” opens with a password." : "That password doesn't open it. Try again.", "Open");
                    closing.ThrowIfCancellationRequested();
                    if (password is null) { viewer.Fail(new InvalidDataException("This document needs a password."), ""); return; }
                    stream.Seek(0);
                }
            }
            closing.ThrowIfCancellationRequested();
            _document = document;
            _fitted = true;
            var rows = new List<PdfPageRow>();
            for (uint n = 0; n < document.PageCount; n++)
            {
                using var page = document.GetPage(n);
                rows.Add(new PdfPageRow((int)n, page.Size.Width, page.Size.Height));
                // Thousands of pages: let the window breathe.
                if (n % 100 == 99) { await Task.Yield(); closing.ThrowIfCancellationRequested(); }
            }
            _rows = rows;
            Resize();
            Pages.ItemsSource = _rows;
            viewer.Measure = Core.Helpers.Format.Count(rows.Count, "page");
            viewer.IsLoading = false;
            Pages.UpdateLayout();
            if (_scroller is null && FindScroller(Pages) is { } scroller) { _scroller = scroller; scroller.ViewChanged += (_, _) => ShowPlace(); }
            _scroller?.ChangeView(0, 0, null, true);
            ShowPlace();
        }
        catch (Exception e) { viewer.Fail(broken ?? e, "This document can't be shown. It may be damaged, or not a real PDF."); }
    }

    private static ScrollViewer? FindScroller(DependencyObject under)
    {
        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(under); i++)
            if (VisualTreeHelper.GetChild(under, i) is var child && (child as ScrollViewer ?? FindScroller(child)) is { } found) return found;
        return null;
    }

    private void OnContainerChanging(ListViewBase sender, ContainerContentChangingEventArgs args)
    {
        if (args.Item is not PdfPageRow row) return;
        row.IsShown = !args.InRecycleQueue;
        if (row.IsShown) _ = DrawAsync(row);
        else (row.Picture, row.Drawn) = (null, 0);
    }

    private async Task DrawAsync(PdfPageRow row)
    {
        if (_document is not { } document || _viewer is not { } viewer) return;
        var closing = viewer.Closing;
        await _drawing.WaitAsync();
        try
        {
            // Scrolled past, or drawn already, while it waited.
            if (closing.IsCancellationRequested || !row.IsShown || row.Drawn == row.Width) return;
            var width = row.Width;
            using var page = document.GetPage((uint)row.Number);
            using var picture = new InMemoryRandomAccessStream();
            var scale = XamlRoot?.RasterizationScale ?? 1;
            await page.RenderToStreamAsync(picture, new PdfPageRenderOptions { DestinationWidth = (uint)Math.Clamp(width * scale, 50, 4000) });
            var image = new BitmapImage();
            await image.SetSourceAsync(picture);
            if (row.IsShown && !closing.IsCancellationRequested) (row.Picture, row.Drawn) = (image, width);
        }
        // A page that fails stays white; what reading the file says is told once.
        catch (Exception e) when (e is not OutOfMemoryException) { if (_document == document) viewer.Fail(e, "A page of this document can't be shown. It may be damaged."); }
        finally { _drawing.Release(); }
    }

    // ---- Size ----

    /// <summary>Windows measures pages in units of 1/96 inch, which is what 100% is here as well.</summary>
    private void Resize()
    {
        if (_rows.Count == 0) return;
        var room = Math.Max(200, Pages.ActualWidth - 48);
        var widest = _rows.Max(r => r.Natural);
        if (_fitted) _zoom = Math.Min(room, 1100) / widest;
        foreach (var row in _rows) (row.Width, row.Height) = (Math.Round(row.Natural * _zoom), Math.Round(row.Natural * _zoom * row.Ratio));
        ZoomText.Text = $"{_zoom:P0}";
        _redraw.Start();
    }

    private void ZoomTo(double zoom)
    {
        if (_rows.Count == 0) return;
        // Stay at the same place in the document.
        var at = _scroller is { ExtentHeight: > 0 } s ? (s.VerticalOffset + s.ViewportHeight / 2) / s.ExtentHeight : 0;
        (_zoom, _fitted) = (Math.Clamp(zoom, 0.1, 5), false);
        Resize();
        Pages.UpdateLayout();
        _scroller?.ChangeView(null, at * _scroller.ExtentHeight - _scroller.ViewportHeight / 2, null, true);
    }

    private void OnRoomChanged(object sender, SizeChangedEventArgs e) { if (_fitted) Resize(); }
    private void OnZoomIn(object sender, RoutedEventArgs e) => ZoomTo(_zoom * 1.25);
    private void OnZoomOut(object sender, RoutedEventArgs e) => ZoomTo(_zoom / 1.25);
    private void OnFit(object sender, RoutedEventArgs e) { _fitted = true; Resize(); }

    private void ShowPlace()
    {
        if (_rows.Count == 0 || _scroller is not { ExtentHeight: > 0 } s) return;
        // The page in the middle, or the first or last one at the very ends. Worked out from the place itself: which
        // pages the list says it shows is, right after a jump, still about where it came from.
        const double between = 16;
        var middle = (s.VerticalOffset + s.ViewportHeight / 2) / s.ExtentHeight * _rows.Sum(r => r.Height + between);
        var page = s.VerticalOffset >= s.ScrollableHeight - 1 ? _rows.Count - 1 : 0;
        if (s.VerticalOffset > 1) while (page < _rows.Count - 1 && (middle -= _rows[page].Height + between) > 0) page++;
        PageText.Text = $"Page {(s.ScrollableHeight < 1 ? 0 : page) + 1} of {_rows.Count}";
    }

    public bool HandleKey(VirtualKey key)
    {
        switch (key)
        {
            case VirtualKey.Add or (VirtualKey)187: ZoomTo(_zoom * 1.25); return true;
            case VirtualKey.Subtract or (VirtualKey)189: ZoomTo(_zoom / 1.25); return true;
            case VirtualKey.Number0 or VirtualKey.NumberPad0: _fitted = true; Resize(); return true;
            case VirtualKey.PageDown or VirtualKey.Space: Scroll(0.9); return true;
            case VirtualKey.PageUp: Scroll(-0.9); return true;
            case VirtualKey.Home: _scroller?.ChangeView(null, 0, null); return true;
            case VirtualKey.End: _scroller?.ChangeView(null, _scroller.ScrollableHeight, null); return true;
            default: return false;
        }
    }

    private void Scroll(double screens) => _scroller?.ChangeView(null, _scroller.VerticalOffset + screens * _scroller.ViewportHeight, null);

    public void Clear()
    {
        Pages.ItemsSource = null;
        (_rows, _document, _viewer) = ([], null, null);
        PageText.Text = ZoomText.Text = "";
    }
}
