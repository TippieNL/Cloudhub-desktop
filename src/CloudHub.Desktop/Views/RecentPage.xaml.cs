using CloudHub.Core.ViewModels;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace CloudHub.Desktop.Views;

public sealed partial class RecentPage : ContentPage
{
    public RecentPage() => InitializeComponent();
    public RecentViewModel ViewModel { get; } = App.Get<RecentViewModel>();
    protected override PageViewModel Model => ViewModel;

    private static FileRow Row(object sender) => (FileRow)((FrameworkElement)sender).DataContext;
    private void OnOpen(object sender, ItemClickEventArgs e) => ViewModel.OpenCommand.Execute(e.ClickedItem);
    private void OnFavorite(object sender, RoutedEventArgs e) => ViewModel.ToggleFavoriteCommand.Execute(Row(sender));
    private void OnDownload(object sender, RoutedEventArgs e) => ViewModel.DownloadCommand.Execute(Row(sender));
    private void OnShowInFolder(object sender, RoutedEventArgs e) => ViewModel.ShowInFolderCommand.Execute(Row(sender));
    private void OnForget(object sender, RoutedEventArgs e) => ViewModel.ForgetCommand.Execute(Row(sender));
}
