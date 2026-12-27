using CloudHub.Core.Models;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media.Imaging;

namespace CloudHub.Desktop.Controls;

/// <summary>The icon of a file, replaced by its thumbnail once there is one.</summary>
public sealed partial class FileIcon : UserControl
{
    public FileIcon()
    {
        InitializeComponent();
        ActualThemeChanged += (_, _) => Update();
    }

    public static readonly DependencyProperty KindProperty = DependencyProperty.Register(nameof(Kind), typeof(FileKind), typeof(FileIcon), new PropertyMetadata(FileKind.Other, (d, _) => ((FileIcon)d).Update()));
    public static readonly DependencyProperty ThumbnailProperty = DependencyProperty.Register(nameof(Thumbnail), typeof(string), typeof(FileIcon), new PropertyMetadata(null, (d, _) => ((FileIcon)d).Show()));
    public static readonly DependencyProperty SizeProperty = DependencyProperty.Register(nameof(Size), typeof(double), typeof(FileIcon), new PropertyMetadata(20.0, (d, _) => ((FileIcon)d).Update()));

    public FileKind Kind { get => (FileKind)GetValue(KindProperty); set => SetValue(KindProperty, value); }
    /// <summary>The path of a picture on this PC. Windows makes an empty text of null.</summary>
    public string? Thumbnail { get => (string?)GetValue(ThumbnailProperty); set => SetValue(ThumbnailProperty, value); }
    /// <summary>The size of the icon. A thumbnail fills the control.</summary>
    public double Size { get => (double)GetValue(SizeProperty); set => SetValue(SizeProperty, value); }

    private void Update()
    {
        Icon.Glyph = Ui.Glyph(Kind);
        Icon.Foreground = Ui.Tint(Kind, ActualTheme);
        Icon.FontSize = Size;
    }

    private void Show()
    {
        Update();
        Frame.Visibility = PlayMark.Visibility = Visibility.Collapsed;
        Icon.Visibility = Visibility.Visible;
        Picture.ImageSource = Thumbnail is { Length: > 0 } path ? new BitmapImage(new Uri(path)) { DecodePixelType = DecodePixelType.Logical, DecodePixelWidth = Size > 30 ? 200 : 40 } : null;
    }

    private void OnImageOpened(object sender, RoutedEventArgs e)
    {
        Frame.Visibility = Visibility.Visible;
        Icon.Visibility = Visibility.Collapsed;
        PlayMark.Visibility = Kind == FileKind.Video && Size > 30 ? Visibility.Visible : Visibility.Collapsed;
    }

    /// <summary>A Windows without the codec, such as Server or an N edition: the icon does.</summary>
    private void OnImageFailed(object sender, ExceptionRoutedEventArgs e) => Picture.ImageSource = null;
}
