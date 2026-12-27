using Microsoft.UI.Xaml;
namespace CloudHub.Desktop;
public partial class App : Application
{
    private Window? _window;
    public App() => InitializeComponent();
    protected override void OnLaunched(LaunchActivatedEventArgs args) { _window = new SpikeWindow(); _window.Activate(); }
}
