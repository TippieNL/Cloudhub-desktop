using CloudHub.Core.Abstractions;
using CloudHub.Core.Models;
using CloudHub.Core.ViewModels;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Windows.System;

namespace CloudHub.Desktop.Views.Viewers;

/// <summary>Text and source code, to read and to copy from.</summary>
public sealed partial class TextPane : UserControl, IPane
{
    private static readonly HashSet<string> Prose = ["txt", "md", "markdown", "log", "nfo"];

    public TextPane() => InitializeComponent();

    public async Task ShowAsync(ViewerViewModel viewer)
    {
        var closing = viewer.Closing;
        await viewer.LoadTextAsync();
        if (closing.IsCancellationRequested || viewer.HasError) return;
        // Prose reads better wrapped, code doesn't.
        WrapButton.IsChecked = viewer.Current is { } entry && Prose.Contains(entry.Extension);
        Wrap();
        CopyButton.Content = "Copy all";
        Words.Text = viewer.Text;
        Cut.IsOpen = viewer.IsTextCut;
    }

    private void OnWrap(object sender, RoutedEventArgs e) => Wrap();
    private void Wrap() => Words.TextWrapping = WrapButton.IsChecked == true ? TextWrapping.Wrap : TextWrapping.NoWrap;
    private void OnCopy(object sender, RoutedEventArgs e) => CopyButton.Content = App.Get<IDesktop>().SetClipboardText(Words.Text) ? "Copied" : "Try again";
    public void Clear() { Words.Text = ""; Cut.IsOpen = false; }
    public bool HandleKey(VirtualKey key) => false;
}
