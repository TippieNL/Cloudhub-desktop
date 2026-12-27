using CloudHub.Core.ViewModels;

namespace CloudHub.Desktop.Views;

public sealed partial class AccountPage : ContentPage
{
    public AccountPage() => InitializeComponent();
    public AccountViewModel ViewModel { get; } = App.Get<AccountViewModel>();
    protected override PageViewModel Model => ViewModel;
}
