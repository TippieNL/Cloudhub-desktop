using CloudHub.Core.ViewModels;

namespace CloudHub.Desktop.Views;

public sealed partial class SecurityPage : ContentPage
{
    public SecurityPage() => InitializeComponent();
    public SecurityViewModel ViewModel { get; } = App.Get<SecurityViewModel>();
    protected override PageViewModel Model => ViewModel;
}
