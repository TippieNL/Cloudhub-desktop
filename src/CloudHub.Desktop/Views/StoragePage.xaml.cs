using CloudHub.Core.ViewModels;
using Microsoft.UI.Xaml.Controls;

namespace CloudHub.Desktop.Views;

public sealed partial class StoragePage : ContentPage
{
    public StoragePage() => InitializeComponent();
    public StorageViewModel ViewModel { get; } = App.Get<StorageViewModel>();
    protected override PageViewModel Model => ViewModel;

    private void OnShow(object sender, ItemClickEventArgs e) => ViewModel.ShowItemCommand.Execute(e.ClickedItem);
}
