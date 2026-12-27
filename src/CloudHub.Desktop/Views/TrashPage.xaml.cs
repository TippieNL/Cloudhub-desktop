using CloudHub.Core.ViewModels;
using Microsoft.UI.Xaml.Controls;

namespace CloudHub.Desktop.Views;

public sealed partial class TrashPage : ContentPage
{
    public TrashPage() => InitializeComponent();
    public TrashViewModel ViewModel { get; } = App.Get<TrashViewModel>();
    protected override PageViewModel Model => ViewModel;

    private void OnSelectionChanged(object sender, SelectionChangedEventArgs e) => ViewModel.Selection = [.. Rows.SelectedItems.OfType<TrashRow>()];
}
