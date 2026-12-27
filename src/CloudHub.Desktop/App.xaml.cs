using CloudHub.Core;
using CloudHub.Core.Abstractions;
using CloudHub.Core.Services;
using CloudHub.Core.Services.Transfers;
using CloudHub.Core.ViewModels;
using CloudHub.Desktop.Dialogs;
using CloudHub.Desktop.Platform;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml;
using Microsoft.Windows.AppLifecycle;

namespace CloudHub.Desktop;

public partial class App : Application
{
    /// <summary>Given when Windows starts the app: straight to the tray.</summary>
    public const string BackgroundArgument = "--background";
    private static ServiceProvider? _services;

    public App()
    {
        InitializeComponent();
        UnhandledException += (_, e) => { Report(e.Exception); e.Handled = _services is not null && Window is not null; };
        TaskScheduler.UnobservedTaskException += (_, e) => { Report(e.Exception); e.SetObserved(); };
    }

    /// <summary>The one window, from the moment it is made.</summary>
    public static MainWindow Window { get; private set; } = null!;
    public static T Get<T>() where T : notnull => _services!.GetRequiredService<T>();

    public static AppPaths Paths { get; } = MakePaths();

    private static AppPaths MakePaths()
    {
        // The portable version carries its settings along; a file beside the program says so.
        var here = AppContext.BaseDirectory;
        var root = Environment.GetEnvironmentVariable("CLOUDHUB_DESKTOP_DATA") is { Length: > 0 } chosen ? chosen
            : File.Exists(Path.Combine(here, "portable.txt")) ? Path.Combine(here, "data")
            : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "CloudHub Desktop");
        return new AppPaths(root, Path.Combine(root, "cache"));
    }

    protected override void OnLaunched(LaunchActivatedEventArgs args)
    {
        var queue = DispatcherQueue.GetForCurrentThread();
        _services = new ServiceCollection()
            .AddCloudHubCore()
            .AddSingleton(Paths)
            .AddSingleton<ICredentialStore, CredentialStore>()
            .AddSingleton<ISecretProtector, SecretProtector>()
            .AddSingleton<IConnectivity, Connectivity>()
            .AddSingleton<IUiDispatcher>(new UiDispatcher(queue))
            .AddSingleton<IDesktop, DesktopShell>()
            .AddSingleton<FilePickers>().AddSingleton<IFilePickers>(s => s.GetRequiredService<FilePickers>())
            .AddSingleton<DialogService>()
            .AddSingleton<IDialogs>(s => s.GetRequiredService<DialogService>())
            .AddSingleton<IAdminDialogs>(s => s.GetRequiredService<DialogService>())
            .AddSingleton<IConflictPrompt>(s => s.GetRequiredService<DialogService>())
            .AddSingleton<ShellNavigator>()
            .AddSingleton<INavigator>(s => s.GetRequiredService<ShellNavigator>())
            .AddSingleton<INotices>(s => s.GetRequiredService<ShellNavigator>())
            .AddSingleton<INotificationService>(s => new NotificationService(s.GetRequiredService<ISettingsService>(), s.GetRequiredService<ITransferManager>(), () => Window?.IsInFront ?? false))
            .BuildServiceProvider();

        var background = Environment.GetCommandLineArgs().Contains(BackgroundArgument);
        Window = new MainWindow();
        Window.Start(hidden: background || Get<ISettingsService>().Current.StartMinimized);
        // Started a second time: the window that is there comes forward.
        AppInstance.GetCurrent().Activated += (_, _) => queue.TryEnqueue(() => Window?.BringToFront());
    }

    /// <summary>
    /// Write down a fault in this app, for a bug report. Exceptions carry no passwords, cookies or tokens:
    /// those are never put into a message or an address that could end up in one.
    /// </summary>
    public static void Report(Exception e)
    {
        try
        {
            Directory.CreateDirectory(Paths.DataFolder);
            var file = Path.Combine(Paths.DataFolder, "errors.log");
            if (File.Exists(file) && new FileInfo(file).Length > 1 << 20) File.Delete(file);
            File.AppendAllText(file, $"{DateTimeOffset.Now:u} {typeof(App).Assembly.GetName().Version} on {Environment.OSVersion.Version}{Environment.NewLine}{e}{Environment.NewLine}{Environment.NewLine}");
        }
        catch (Exception x) when (x is IOException or UnauthorizedAccessException) { }
    }
}

/// <summary>Starts the app, or hands over to the one that is running already.</summary>
public static class Program
{
    [STAThread]
    public static void Main()
    {
        WinRT.ComWrappersSupport.InitializeComWrappers();
        // One per settings folder: two would overwrite each other's transfer list.
        var key = "CloudHub-" + Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(App.Paths.DataFolder.ToLowerInvariant())))[..16];
        var first = AppInstance.FindOrRegisterForKey(key);
        if (!first.IsCurrent)
        {
            var activation = AppInstance.GetCurrent().GetActivatedEventArgs();
            // Not on this thread, which has to keep handling messages in the meantime.
            Task.Run(async () => await first.RedirectActivationToAsync(activation)).Wait(TimeSpan.FromSeconds(10));
            return;
        }
        Native.OleInitialize(0);
        Application.Start(p =>
        {
            SynchronizationContext.SetSynchronizationContext(new DispatcherQueueSynchronizationContext(DispatcherQueue.GetForCurrentThread()));
            _ = new App();
        });
    }
}
