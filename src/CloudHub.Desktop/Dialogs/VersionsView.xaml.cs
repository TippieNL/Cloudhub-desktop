using CloudHub.Core.ViewModels;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace CloudHub.Desktop.Dialogs;

public sealed partial class VersionsView : UserControl
{
    public VersionsView() => InitializeComponent();
    public VersionsViewModel ViewModel { get; } = App.Get<VersionsViewModel>();

    private static VersionRow Row(object sender) => (VersionRow)((FrameworkElement)sender).DataContext;
    private void OnDownload(object sender, RoutedEventArgs e) => ViewModel.DownloadCommand.Execute(Row(sender));
    private void OnRestore(object sender, RoutedEventArgs e) => ViewModel.RestoreCommand.Execute(Row(sender));
    private void OnDelete(object sender, RoutedEventArgs e) => ViewModel.DeleteCommand.Execute(Row(sender));
    private void OnChangeLoaded(object sender, RoutedEventArgs e) => ((Button)sender).IsEnabled = ViewModel.CanWrite;
}
