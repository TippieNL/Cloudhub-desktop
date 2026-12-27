using CloudHub.Core.ViewModels;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace CloudHub.Desktop.Controls;

/// <summary>What a page shows in place of its content: still loading, failed, or nothing there.</summary>
public sealed partial class PageState : UserControl
{
    // A quick answer should not flash a spinner first.
    private readonly DispatcherTimer _patience = new() { Interval = TimeSpan.FromMilliseconds(180) };
    private PageViewModel? _page;

    public PageState()
    {
        InitializeComponent();
        _patience.Tick += (_, _) => { _patience.Stop(); if (_page is { IsLoading: true }) Spin(true); };
    }

    public PageViewModel? Page
    {
        get => _page;
        set
        {
            if (_page is not null) _page.PropertyChanged -= OnChanged;
            _page = value;
            if (_page is not null) _page.PropertyChanged += OnChanged;
            Update();
        }
    }

    public static readonly DependencyProperty EmptyGlyphProperty = DependencyProperty.Register(nameof(EmptyGlyph), typeof(string), typeof(PageState), new PropertyMetadata("\uE8B7"));
    public static readonly DependencyProperty EmptyTitleProperty = DependencyProperty.Register(nameof(EmptyTitle), typeof(string), typeof(PageState), new PropertyMetadata("Nothing here"));
    public static readonly DependencyProperty EmptyTextProperty = DependencyProperty.Register(nameof(EmptyText), typeof(string), typeof(PageState), new PropertyMetadata(""));
    public string EmptyGlyph { get => (string)GetValue(EmptyGlyphProperty); set => SetValue(EmptyGlyphProperty, value); }
    public string EmptyTitle { get => (string)GetValue(EmptyTitleProperty); set => SetValue(EmptyTitleProperty, value); }
    public string EmptyText { get => (string)GetValue(EmptyTextProperty); set => SetValue(EmptyTextProperty, value); }

    private void OnChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(PageViewModel.IsLoading) or nameof(PageViewModel.Error) or nameof(PageViewModel.IsEmpty)) Update();
    }

    private void Update()
    {
        if (_page is not { } p) return;
        if (!p.IsLoading) { _patience.Stop(); Spin(false); }
        else if (!_patience.IsEnabled && !Ring.IsActive) _patience.Start();
        ErrorPanel.Visibility = p is { HasError: true, IsLoading: false } ? Visibility.Visible : Visibility.Collapsed;
        ErrorText.Text = p.Error ?? "";
        EmptyPanel.Visibility = p is { IsEmpty: true, HasError: false, IsLoading: false } ? Visibility.Visible : Visibility.Collapsed;
        Visibility = p.ShowContent ? Visibility.Collapsed : Visibility.Visible;
    }

    private void Spin(bool on) { Ring.IsActive = on; Ring.Visibility = on ? Visibility.Visible : Visibility.Collapsed; }
    private void OnRetry(object sender, RoutedEventArgs e) => _page?.RefreshCommand.Execute(null);
}
