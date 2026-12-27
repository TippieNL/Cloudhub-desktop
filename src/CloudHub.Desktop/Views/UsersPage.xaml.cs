using CloudHub.Core.ViewModels;
using Microsoft.UI.Xaml;

namespace CloudHub.Desktop.Views;

public sealed partial class UsersPage : ContentPage
{
    public UsersPage() => InitializeComponent();
    public UsersViewModel ViewModel { get; } = App.Get<UsersViewModel>();
    protected override PageViewModel Model => ViewModel;

    private static AccountRow Row(object sender) => (AccountRow)((FrameworkElement)sender).DataContext;
    private void OnRole(object sender, RoutedEventArgs e) => ViewModel.ChangeRoleCommand.Execute(Row(sender));
    private void OnPassword(object sender, RoutedEventArgs e) => ViewModel.ResetPasswordCommand.Execute(Row(sender));
    private void OnTwoFactor(object sender, RoutedEventArgs e) => ViewModel.ResetTwoFactorCommand.Execute(Row(sender));
    private void OnToggle(object sender, RoutedEventArgs e) => ViewModel.ToggleActiveCommand.Execute(Row(sender));
    private void OnDelete(object sender, RoutedEventArgs e) => ViewModel.DeleteCommand.Execute(Row(sender));
}
