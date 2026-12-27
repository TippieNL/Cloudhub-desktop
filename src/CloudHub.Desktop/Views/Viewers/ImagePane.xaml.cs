using CloudHub.Core.Helpers;
using CloudHub.Core.Models;
using CloudHub.Core.ViewModels;
using CloudHub.Desktop.Platform;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;
using Windows.Foundation;
using Windows.Graphics.Imaging;
using Windows.System;

namespace CloudHub.Desktop.Views.Viewers;

/// <summary>A picture: fitted, in its own size, enlarged, turned and dragged around.</summary>
public sealed partial class ImagePane : UserControl, IPane
{
    /// <summary>Pictures larger than this are decoded smaller; 8000 by 6000 already takes 190 MB of memory.</summary>
    private const double MostPixels = 48_000_000, LongestSide = 12_000;
    /// <summary>The scroller zooms out to a tenth at most, so a large picture gets a sheet that fits any window at that zoom.</summary>
    private const double LongestSheet = 2500;
    private const double LeastZoom = 0.1, MostZoom = 20;

    private double _width, _height;
    private int _angle;
    private bool _fitted = true;
    private Point? _grip;
    private SoftwareBitmapSource? _bitmap;

    public ImagePane() => InitializeComponent();

    public async Task ShowAsync(ViewerViewModel viewer)
    {
        var entry = viewer.Current!;
        var closing = viewer.Closing;
        var extension = FileTypes.ExtensionOf(entry.Name);
        Exception? broken = null;
        try
        {
            var file = viewer.OpenFile();
            var stream = new RangedStream(file, "", e => broken = e);
            if (extension == "gif") await ShowAnimationAsync(stream);
            else if (extension == "svg") await ShowDrawingAsync(stream);
            else await ShowBitmapAsync(stream, closing);
            closing.ThrowIfCancellationRequested();
            viewer.Measure = $"{_width:0} × {_height:0} pixels";
            viewer.IsLoading = false;
            (_angle, _fitted) = (0, true);
            Lay();
        }
        catch (Exception e)
        {
            // The decoder's own words are numbers; a failed request says what happened.
            viewer.Fail(broken ?? e, Missing(extension));
        }
    }

    private async Task ShowBitmapAsync(RangedStream stream, CancellationToken closing)
    {
        var decoder = await BitmapDecoder.CreateAsync(stream).AsTask(closing);
        (_width, _height) = (decoder.OrientedPixelWidth, decoder.OrientedPixelHeight);
        var scale = Math.Min(1, Math.Min(LongestSide / Math.Max(_width, _height), Math.Sqrt(MostPixels / (_width * _height))));
        var transform = new BitmapTransform { InterpolationMode = BitmapInterpolationMode.Fant };
        if (scale < 1) (transform.ScaledWidth, transform.ScaledHeight) = ((uint)(decoder.PixelWidth * scale), (uint)(decoder.PixelHeight * scale));
        using var bitmap = await decoder.GetSoftwareBitmapAsync(BitmapPixelFormat.Bgra8, BitmapAlphaMode.Premultiplied, transform, ExifOrientationMode.RespectExifOrientation, ColorManagementMode.ColorManageToSRgb).AsTask(closing);
        var source = new SoftwareBitmapSource();
        await source.SetBitmapAsync(bitmap);
        if (closing.IsCancellationRequested) source.Dispose();
        closing.ThrowIfCancellationRequested();
        Picture.Source = _bitmap = source;
    }

    private async Task ShowAnimationAsync(RangedStream stream)
    {
        var picture = new BitmapImage();
        await picture.SetSourceAsync(stream);
        (_width, _height) = (picture.PixelWidth, picture.PixelHeight);
        Picture.Source = picture;
    }

    private async Task ShowDrawingAsync(RangedStream stream)
    {
        if (stream.Size > 16 << 20) throw new InvalidDataException("This drawing is too large to show here. Download it to open it.");
        using var copy = new MemoryStream();
        using (var reader = stream.AsStreamForRead()) await reader.CopyToAsync(copy);
        copy.Position = 0;
        (_width, _height) = SvgSize.Of(copy);
        copy.Position = 0;
        var picture = new SvgImageSource { RasterizePixelWidth = Math.Min(_width * 4, 4096), RasterizePixelHeight = Math.Min(_width * 4, 4096) * _height / _width };
        if (await picture.SetSourceAsync(copy.AsRandomAccessStream()) != SvgImageSourceLoadStatus.Success) throw new InvalidDataException("This drawing can't be shown. Windows only draws simple SVG files.");
        Picture.Source = picture;
    }

    private static string Missing(string extension) => extension switch
    {
        "webp" => "Windows can't open this picture. The free “Webp Image Extensions” from the Microsoft Store add this format.",
        "avif" => "Windows can't open this picture. The free “AV1 Video Extension” and “HEIF Image Extensions” from the Microsoft Store add this format.",
        "heic" => "Windows can't open this picture. The “HEIF Image Extensions” and “HEVC Video Extensions” from the Microsoft Store add this format.",
        _ => "This picture can't be shown. It may be damaged, or in a format Windows doesn't know.",
    };

    public void Clear()
    {
        Picture.Source = null;
        _bitmap?.Dispose();
        _bitmap = null;
        _grip = null;
        (_width, _height) = (0, 0);
        ZoomText.Text = "";
    }

    // ---- Size and place. The sheet has one unit for each pixel of the picture, or for a few of a large one, and the scroller zooms it. ----

    private double PixelsPerUnit => Math.Max(1, Math.Max(_width, _height) / LongestSheet);
    /// <summary>The zoom at which a pixel of the picture is a pixel of the screen.</summary>
    private float Actual => (float)(PixelsPerUnit / (XamlRoot?.RasterizationScale ?? 1));
    private bool Lying => _angle % 180 != 0;

    private void Lay()
    {
        if (_width <= 0) return;
        var (width, height) = (_width / PixelsPerUnit, _height / PixelsPerUnit);
        (Picture.Width, Picture.Height, Turn.Angle) = (width, height, _angle);
        (Sheet.Width, Sheet.Height) = Lying ? (height, width) : (width, height);
        Canvas.SetLeft(Picture, (Sheet.Width - width) / 2);
        Canvas.SetTop(Picture, (Sheet.Height - height) / 2);
        Scroller.UpdateLayout();
        if (_fitted) Fit();
    }

    private void Fit()
    {
        if (_width <= 0 || Scroller.ActualWidth <= 0 || Scroller.ActualHeight <= 0) return;
        _fitted = true;
        // A small picture is not blown up.
        var zoom = Math.Min(Actual, Math.Min(Scroller.ActualWidth / Sheet.Width, Scroller.ActualHeight / Sheet.Height));
        Scroller.ChangeView(0, 0, (float)zoom, true);
        // The next picture of the same size changes nothing in the scroller, which then doesn't say so either.
        ZoomText.Text = $"{zoom / Actual:P0}";
    }

    /// <summary>Zoom, while what is under the given point stays there.</summary>
    private void ZoomTo(double zoom, Point? around = null)
    {
        if (_width <= 0) return;
        _fitted = false;
        var to = (float)Math.Clamp(zoom, LeastZoom, MostZoom);
        var at = around ?? new Point(Scroller.ActualWidth / 2, Scroller.ActualHeight / 2);
        var on = Scroller.TransformToVisual(Sheet).TransformPoint(at);
        Scroller.ChangeView(on.X * to - at.X, on.Y * to - at.Y, to, true);
    }

    private void OnRoomChanged(object sender, SizeChangedEventArgs e) { if (_fitted) Fit(); }
    private void OnViewChanged(object? sender, ScrollViewerViewChangedEventArgs e) => ZoomText.Text = _width > 0 ? $"{Scroller.ZoomFactor / Actual:P0}" : "";
    private void OnFit(object sender, RoutedEventArgs e) => Fit();
    private void OnActual(object sender, RoutedEventArgs e) => ZoomTo(Actual);
    private void OnZoomIn(object sender, RoutedEventArgs e) => ZoomTo(Scroller.ZoomFactor * 1.25);
    private void OnZoomOut(object sender, RoutedEventArgs e) => ZoomTo(Scroller.ZoomFactor / 1.25);
    private void OnTurnLeft(object sender, RoutedEventArgs e) => TurnBy(270);
    private void OnTurnRight(object sender, RoutedEventArgs e) => TurnBy(90);

    private void TurnBy(int degrees)
    {
        (_angle, _fitted) = ((_angle + degrees) % 360, true);
        Lay();
    }

    private void OnWheel(object sender, PointerRoutedEventArgs e)
    {
        var point = e.GetCurrentPoint(Scroller);
        ZoomTo(Scroller.ZoomFactor * Math.Pow(1.0015, point.Properties.MouseWheelDelta), point.Position);
        e.Handled = true;
    }

    private void OnDoubleTapped(object sender, DoubleTappedRoutedEventArgs e)
    {
        if (_fitted) ZoomTo(Math.Max(Actual, Scroller.ZoomFactor * 2), e.GetPosition(Scroller));
        else Fit();
    }

    // Touch pans by itself; a mouse drags the picture.
    private void OnPressed(object sender, PointerRoutedEventArgs e)
    {
        if (e.Pointer.PointerDeviceType != Microsoft.UI.Input.PointerDeviceType.Mouse || !e.GetCurrentPoint(Scroller).Properties.IsLeftButtonPressed) return;
        _grip = e.GetCurrentPoint(Scroller).Position;
        Sheet.CapturePointer(e.Pointer);
    }

    private void OnMoved(object sender, PointerRoutedEventArgs e)
    {
        if (_grip is not { } from) return;
        var to = e.GetCurrentPoint(Scroller).Position;
        Scroller.ChangeView(Scroller.HorizontalOffset + from.X - to.X, Scroller.VerticalOffset + from.Y - to.Y, null, true);
        _grip = to;
    }

    private void OnReleased(object sender, PointerRoutedEventArgs e) => _grip = null;

    public bool HandleKey(VirtualKey key)
    {
        switch (key)
        {
            case VirtualKey.Add or (VirtualKey)187: ZoomTo(Scroller.ZoomFactor * 1.25); return true;
            case VirtualKey.Subtract or (VirtualKey)189: ZoomTo(Scroller.ZoomFactor / 1.25); return true;
            case VirtualKey.Number0 or VirtualKey.NumberPad0: Fit(); return true;
            case VirtualKey.Number1 or VirtualKey.NumberPad1: ZoomTo(Actual); return true;
            case VirtualKey.R: TurnBy(MainWindow.IsDown(VirtualKey.Shift) ? 270 : 90); return true;
            default: return false;
        }
    }
}
