using CloudHub.Core.ViewModels;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Navigation;

namespace CloudHub.Desktop.Views;

public sealed partial class SettingsPage : Page
{
    public SettingsPage() => InitializeComponent();
    public SettingsViewModel ViewModel { get; } = App.Get<SettingsViewModel>();
    public string Version => $"Version {typeof(App).Assembly.GetName().Version?.ToString(3)}";

    protected override void OnNavigatedTo(NavigationEventArgs e) { base.OnNavigatedTo(e); _ = ViewModel.LoadAsync(); }
}
