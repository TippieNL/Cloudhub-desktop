using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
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

namespace CloudHub.Desktop;

public partial class App : Application
{
    /// <summary>Given when Windows starts the app: straight to the tray.</summary>
    public const string BackgroundArgument = "--background";
    /// <summary>Used by the installer: ask the app that is running to stop, and wait until it has.</summary>
    public const string QuitArgument = "--quit";
    /// <summary>Used by the uninstaller, once the person agreed: settings, saved servers and passwords.</summary>
    public const string ForgetArgument = "--forget-everything";
    private static ServiceProvider? _services;

    public App()
    {
        InitializeComponent();
        UnhandledException += (_, e) => { Report(e.Exception); e.Handled = _services is not null && Window is not null; };
        // EXPERIMENT: remove once the crash after a second start is understood.
        if (Environment.GetEnvironmentVariable("CLOUDHUB_DESKTOP_TRACE") is { Length: > 0 } trace)
            AppDomain.CurrentDomain.FirstChanceException += (_, e) => { try { File.AppendAllText(trace, $"{DateTime.Now:HH:mm:ss.fff} thread {Environment.CurrentManagedThreadId} {e.Exception.GetType().Name} {e.Exception.HResult:X8} {e.Exception.Message}\n{new System.Diagnostics.StackTrace(1)}\n"); } catch (IOException) { } };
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
        try { Launch(); }
        catch (Exception e)
        {
            // Without a window there is nothing to show it in, and staying behind unseen would be worse.
            Report(e);
            // The installer of a version that does work must be able to replace this one while the message is up.
            Program.OnQuit(() => Environment.Exit(1));
            Native.MessageBox(0, $"{e.Message}\n\nMore about it is in {Path.Combine(Paths.DataFolder, "errors.log")}", "CloudHub Desktop can't start", Native.MessageBoxError);
            Environment.Exit(1);
        }
    }

    private static void Launch()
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
        Program.OnOpen(() => queue.Run(() => { if (Window.BringToFront()) Program.Opened(); }));
        Program.OnQuit(() => queue.Run(() => Window.Exit()));
    }

    /// <summary>What Windows adds to its errors, such as the line in a page that is wrong.</summary>
    private static string Detail(Exception e) => e.Data["RestrictedDescription"] is string { Length: > 0 } text ? $"   {text.Trim()}{Environment.NewLine}" : "";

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
            File.AppendAllText(file, $"{DateTimeOffset.Now:u} {typeof(App).Assembly.GetName().Version} on {Environment.OSVersion.Version}{Environment.NewLine}{e}{Environment.NewLine}{Detail(e)}{Environment.NewLine}");
        }
        catch (Exception x) when (x is IOException or UnauthorizedAccessException) { }
    }
}

/// <summary>Starts the app, or hands over to the one that is running already.</summary>
public static class Program
{
    private static readonly string Key = "CloudHub-" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(App.Paths.DataFolder.ToLowerInvariant())))[..16];
    private static Mutex? _only;
    private static EventWaitHandle? _open, _opened, _quit;

    [STAThread]
    public static int Main(string[] args)
    {
        if (args.Contains(App.QuitArgument)) return Quit() ? 0 : 1;
        if (args.Contains(App.ForgetArgument)) return Quit() && Forget() ? 0 : 1;

        WinRT.ComWrappersSupport.InitializeComWrappers();
        if (!IsFirst()) return 0;
        Native.OleInitialize(0);
        Application.Start(p =>
        {
            SynchronizationContext.SetSynchronizationContext(new DispatcherQueueSynchronizationContext(DispatcherQueue.GetForCurrentThread()));
            _ = new App();
        });
        // Everything is saved by now. An ordinary end would still let every library clean up, and that of Windows for PDF
        // crashes over it on a PC without a graphics card.
        Native.TerminateProcess(Native.GetCurrentProcess(), 0);
        return 0;
    }

    /// <summary>Do this when the installer asks the app to stop.</summary>
    internal static void OnQuit(Action quit)
    {
        _quit = new EventWaitHandle(false, EventResetMode.AutoReset, Key + "-quit");
        ThreadPool.RegisterWaitForSingleObject(_quit, (_, _) => quit(), null, Timeout.Infinite, executeOnlyOnce: true);
    }

    /// <summary>
    /// One per settings folder: two would overwrite each other's transfer list. A second start tells the first to come
    /// forward. Windows itself lets go of the mutex when a program ends, however it ends.
    /// </summary>
    private static bool IsFirst()
    {
        try
        {
            _only = new Mutex(false, Key);
            // One that is still starting doesn't listen yet.
            for (var tries = 0; tries < 150; tries++)
            {
                if (_only.WaitOne(100)) return true;
                if (!EventWaitHandle.TryOpenExisting(Key + "-open", out var open) || !EventWaitHandle.TryOpenExisting(Key + "-opened", out var opened)) continue;
                using (open) using (opened)
                {
                    opened.Reset();
                    // Only a program that was just started may put a window in front; pass that on.
                    Native.AllowSetForegroundWindow(uint.MaxValue);
                    open.Set();
                    // Either it has come forward, or it was closing and has gone: then this one takes its place.
                    return WaitHandle.WaitAny([_only, opened], TimeSpan.FromSeconds(20)) == 0;
                }
            }
        }
        catch (AbandonedMutexException) { return true; }
        catch (UnauthorizedAccessException) { Native.MessageBox(0, "CloudHub Desktop is already running as administrator. Close it first.", "CloudHub Desktop", Native.MessageBoxError); }
        return false;
    }

    /// <summary>Do this when the app is started a second time. It must call <see cref="Opened"/>, unless the app is closing.</summary>
    internal static void OnOpen(Action open)
    {
        _opened = new EventWaitHandle(false, EventResetMode.AutoReset, Key + "-opened");
        _open = new EventWaitHandle(false, EventResetMode.AutoReset, Key + "-open");
        ThreadPool.RegisterWaitForSingleObject(_open, (_, _) => open(), null, Timeout.Infinite, executeOnlyOnce: false);
    }

    internal static void Opened() => _opened?.Set();

    /// <summary>For when the app is asked to stop but something inside it keeps it alive.</summary>
    internal static void EndWithin(TimeSpan time) => new Thread(() =>
    {
        Thread.Sleep(time);
        App.Report(new TimeoutException("The app did not stop by itself."));
        Environment.Exit(0);
    }) { IsBackground = true }.Start();

    /// <summary>Ask until it has gone: an app that is still starting doesn't listen yet, and its files stay in use until the very end.</summary>
    private static bool Quit()
    {
        for (var tries = 0; tries < 150; tries++)
        {
            if (!IsRunningElsewhere()) return true;
            if (EventWaitHandle.TryOpenExisting(Key + "-quit", out var quit)) using (quit) quit.Set();
            Thread.Sleep(200);
        }
        return false;
    }

    private static bool IsRunningElsewhere()
    {
        var found = false;
        foreach (var other in Process.GetProcessesByName(Path.GetFileNameWithoutExtension(Environment.ProcessPath)))
            using (other)
                try { found |= other.Id != Environment.ProcessId && other.MainModule?.FileName == Environment.ProcessPath; }
                // Another person's, or gone in the meantime.
                catch (Exception e) when (e is System.ComponentModel.Win32Exception or InvalidOperationException) { }
        return found;
    }

    private static bool Forget()
    {
        CredentialStore.DeleteAll();
        try { if (Directory.Exists(App.Paths.DataFolder)) Directory.Delete(App.Paths.DataFolder, recursive: true); return true; }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return false; }
    }
}
