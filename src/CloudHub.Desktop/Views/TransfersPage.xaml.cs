using System.Collections.Specialized;
using CloudHub.Core.Services.Transfers;
using CloudHub.Core.ViewModels;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace CloudHub.Desktop.Views;

public sealed partial class TransfersPage : Page
{
    public TransfersPage()
    {
        InitializeComponent();
        ((INotifyCollectionChanged)ViewModel.Items).CollectionChanged += (_, _) => ShowNothing();
        ShowNothing();
    }

    public TransfersViewModel ViewModel { get; } = App.Get<TransfersViewModel>();

    private void ShowNothing() => Nothing.Visibility = ViewModel.Items.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
    private static TransferItem Row(object sender) => (TransferItem)((FrameworkElement)sender).DataContext;
    private void OnPause(object sender, RoutedEventArgs e) => ViewModel.PauseCommand.Execute(Row(sender));
    private void OnResume(object sender, RoutedEventArgs e) => ViewModel.ResumeCommand.Execute(Row(sender));
    private void OnCancel(object sender, RoutedEventArgs e) => ViewModel.CancelCommand.Execute(Row(sender));
    private void OnShowFile(object sender, RoutedEventArgs e) => ViewModel.ShowCommand.Execute(Row(sender));
    private void OnShow(object sender, ItemClickEventArgs e) => ViewModel.ShowCommand.Execute(e.ClickedItem);
}
