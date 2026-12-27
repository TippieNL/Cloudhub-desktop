using CloudHub.Core.Models;
using CloudHub.Core.ViewModels;
using CloudHub.Desktop.Views.Viewers;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Windows.System;

namespace CloudHub.Desktop.Views;

/// <summary>The viewer over the whole window: which file, what to do with it, and the pane that shows its kind.</summary>
public sealed partial class ViewerView : UserControl
{
    private IPane? _pane;

    public ViewerView()
    {
        InitializeComponent();
        ViewModel.Changed += Show;
        Media.BarShown += show => Head.Visibility = show || !App.Window.IsFullScreen ? Visibility.Visible : Visibility.Collapsed;
        // The text box keeps its keys to itself, except the one that leaves.
        Words.PreviewKeyDown += (_, e) => { if (e.Key == VirtualKey.Escape) { e.Handled = true; Close(); } };
    }

    public ViewerViewModel ViewModel { get; } = App.Get<ViewerViewModel>();
    public bool IsOpen => Visibility == Visibility.Visible;
    public event Action? Closed;

    public Visibility CanStep(IReadOnlyList<FileEntry> files, bool text) => files.Count > 1 && !text ? Visibility.Visible : Visibility.Collapsed;
    public string Say(string? text) => text ?? "";

    public void Open(IReadOnlyList<FileEntry> files, FileEntry current)
    {
        Visibility = Visibility.Visible;
        ViewModel.Start(files, current);
        Focus(FocusState.Programmatic);
    }

    private void Show()
    {
        _pane?.Clear();
        _pane = ViewModel.IsImage ? Images : ViewModel.IsMedia ? Media : ViewModel.IsPdf ? Pdf : Words;
        // Pictures and films look best in the dark.
        RequestedTheme = ViewModel.IsImage || ViewModel.IsMedia ? ElementTheme.Dark : App.Window.Theme;
        if (!ViewModel.IsVideo) App.Window.SetFullScreen(false);
        _ = _pane.ShowAsync(ViewModel);
    }

    public void Close()
    {
        if (!IsOpen) return;
        _pane?.Clear();
        _pane = null;
        Visibility = Visibility.Collapsed;
        ViewModel.Close();
        Closed?.Invoke();
    }

    private void OnClose(object sender, RoutedEventArgs e) => Close();
    private void OnInfo(object sender, RoutedEventArgs e) => ShowInfo(InfoButton.IsChecked == true);
    private void ShowInfo(bool show) => (Info.Visibility, InfoButton.IsChecked) = (show ? Visibility.Visible : Visibility.Collapsed, show);

    private void OnRetry(object sender, RoutedEventArgs e)
    {
        if (ViewModel.Current is { } current) ViewModel.Start(ViewModel.Files, current);
    }

    public bool HandleKey(VirtualKey key)
    {
        if (MainWindow.IsDown(VirtualKey.Control) || MainWindow.IsDown(VirtualKey.Menu)) return false;
        if (key == VirtualKey.Escape)
        {
            if (App.Window.IsFullScreen) Media.ToggleFullScreen();
            else Close();
            return true;
        }
        if (key == VirtualKey.I) { ShowInfo(Info.Visibility == Visibility.Collapsed); return true; }
        if (_pane?.HandleKey(key) == true) return true;
        switch (key)
        {
            case VirtualKey.Left or VirtualKey.PageUp: if (!ViewModel.IsText) ViewModel.PreviousCommand.Execute(null); return true;
            case VirtualKey.Right or VirtualKey.PageDown: if (!ViewModel.IsText) ViewModel.NextCommand.Execute(null); return true;
            default: return false;
        }
    }
}
