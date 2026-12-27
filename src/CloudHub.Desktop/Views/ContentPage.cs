using CloudHub.Core.ViewModels;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Navigation;

namespace CloudHub.Desktop.Views;

/// <summary>A page that shows one list or overview: fetched when it opens, and brought up to date when it is opened again.</summary>
public abstract partial class ContentPage : Page, IRefreshable
{
    private string? _shownFor;

    protected abstract PageViewModel Model { get; }
    public void Refresh() => Model.RefreshCommand.Execute(null);

    protected override void OnNavigatedTo(NavigationEventArgs e)
    {
        base.OnNavigatedTo(e);
        var shell = App.Get<ShellViewModel>();
        var now = $"{shell.Profile?.Id}/{shell.UserName}";
        // What another account saw must not stay on screen.
        _ = Model.LoadAsync(quiet: now == _shownFor && Model.ShowContent);
        _shownFor = now;
    }

    protected override void OnNavigatedFrom(NavigationEventArgs e)
    {
        Model.Leave();
        base.OnNavigatedFrom(e);
    }

    /// <summary>For lists of files: their thumbnails, once they are on screen.</summary>
    protected void OnRowShown(ListViewBase sender, ContainerContentChangingEventArgs args)
    {
        if (!args.InRecycleQueue && args.Item is FileRow row) row.ShowThumbnail();
    }
}
