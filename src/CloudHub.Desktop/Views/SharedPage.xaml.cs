using CloudHub.Core.ViewModels;
using Microsoft.UI.Xaml;

namespace CloudHub.Desktop.Views;

public sealed partial class SharedPage : ContentPage
{
    public SharedPage() => InitializeComponent();
    public SharedViewModel ViewModel { get; } = App.Get<SharedViewModel>();
    protected override PageViewModel Model => ViewModel;

    private static ShareRow Row(object sender) => (ShareRow)((FrameworkElement)sender).DataContext;
    private void OnCopy(object sender, RoutedEventArgs e) => ViewModel.CopyLinkCommand.Execute(Row(sender));
    private void OnShow(object sender, RoutedEventArgs e) => ViewModel.ShowInFolderCommand.Execute(Row(sender));
    private void OnRevoke(object sender, RoutedEventArgs e) => ViewModel.RevokeCommand.Execute(Row(sender));
}
