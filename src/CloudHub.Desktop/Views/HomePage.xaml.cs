using CloudHub.Core.ViewModels;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;

namespace CloudHub.Desktop.Views;

public sealed partial class HomePage : ContentPage
{
    public HomePage() => InitializeComponent();
    public HomeViewModel ViewModel { get; } = App.Get<HomeViewModel>();
    protected override PageViewModel Model => ViewModel;

    private void OnOpen(object sender, ItemClickEventArgs e) => ViewModel.OpenCommand.Execute(e.ClickedItem);
    private void OnFiles(object sender, RoutedEventArgs e) => ViewModel.GoCommand.Execute(Core.Abstractions.PageKey.Files);
    private void OnStorage(object sender, RoutedEventArgs e) => ViewModel.GoCommand.Execute(Core.Abstractions.PageKey.Storage);
    private void OnTransfers(object sender, RoutedEventArgs e) => ViewModel.GoCommand.Execute(Core.Abstractions.PageKey.Transfers);
}
