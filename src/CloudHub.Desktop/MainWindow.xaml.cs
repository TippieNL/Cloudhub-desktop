using CloudHub.Core.Abstractions;
using CloudHub.Core.Models;
using CloudHub.Core.Services;
using CloudHub.Core.Services.Transfers;
using CloudHub.Core.ViewModels;
using CloudHub.Desktop.Platform;
using CloudHub.Desktop.Views;
using Microsoft.UI.Composition.SystemBackdrops;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Animation;
using Windows.System;

namespace CloudHub.Desktop;

/// <summary>The window: title bar, sidebar, status bar, and which page is in the middle.</summary>
public sealed partial class MainWindow : Window
{
    private static readonly Dictionary<PageKey, Type> PageTypes = new()
    {
        [PageKey.Home] = typeof(HomePage), [PageKey.Files] = typeof(BrowserPage), [PageKey.Favorites] = typeof(FavoritesPage), [PageKey.Recent] = typeof(RecentPage),
        [PageKey.Shared] = typeof(SharedPage), [PageKey.Trash] = typeof(TrashPage), [PageKey.Storage] = typeof(StoragePage), [PageKey.Transfers] = typeof(TransfersPage),
        [PageKey.Users] = typeof(UsersPage), [PageKey.Security] = typeof(SecurityPage), [PageKey.Account] = typeof(AccountPage), [PageKey.Settings] = typeof(SettingsPage),
    };

    private readonly ISettingsService _settings = App.Get<ISettingsService>();
    private readonly ITransferManager _transfers = App.Get<ITransferManager>();
    private readonly WindowPlacementKeeper _placement;
    private readonly TrayIcon _tray;
    private readonly Microsoft.UI.System.ThemeSettings _theme;
    private readonly DispatcherTimer _noticeTimer = new();
    private readonly Stack<PageKey> _visited = new();
    private readonly nint _handle;
    private PageKey _page = PageKey.Files;
    private Func<Task>? _noticeRun;
    private bool _active, _exiting, _choosing;

    public MainWindow()
    {
        Shell = App.Get<ShellViewModel>();
        InitializeComponent();
        _handle = WinRT.Interop.WindowNative.GetWindowHandle(this);
        AppWindow.SetIcon(Path.Combine(AppContext.BaseDirectory, "Assets", "CloudHub.ico"));
        ExtendsContentIntoTitleBar = true;
        SetTitleBar(AppTitleBar);
        if (AppWindow.Presenter is OverlappedPresenter p) (p.PreferredMinimumWidth, p.PreferredMinimumHeight) = ((int)(480 * Scale), (int)(420 * Scale));
        _theme = Microsoft.UI.System.ThemeSettings.CreateForWindowId(AppWindow.Id);
        // Lists keep presses to themselves.
        Root.AddHandler(UIElement.PointerPressedEvent, new PointerEventHandler(OnPointerPressed), handledEventsToo: true);
        UseBackdrop();
        UseTheme();
        _placement = new WindowPlacementKeeper(AppWindow, _settings, Scale);

        _ = new TaskbarProgress(_handle, _transfers.Summary);
        _tray = new TrayIcon(_handle, _transfers.Summary);
        _tray.Open += () => BringToFront();
        _tray.Exit += Exit;
        _tray.PauseAll += _transfers.PauseAll;
        _tray.ResumeAll += _transfers.ResumeAll;
        App.Get<INotificationService>().Clicked += about => DispatcherQueue.Run(() => OnNotificationClicked(about));

        _settings.Changed += _ => DispatcherQueue.Run(OnSettingsChanged);
        Shell.PropertyChanged += (_, e) => { if (e.PropertyName is nameof(ShellViewModel.State)) OnStateChanged(); };
        Shell.Entered += () => { _visited.Clear(); Viewer.Close(); ShowPage(_settings.Current.ReopenLastFolder ? PageKey.Files : PageKey.Home, remember: false); };
        Viewer.Closed += OnViewerClosed;
        _noticeTimer.Tick += (_, _) => { _noticeTimer.Stop(); Notice.IsOpen = false; };
        Navigation.PaneOpened += (_, _) => KeepPane();
        Navigation.PaneClosed += (_, _) => KeepPane();
        Activated += (_, e) => _active = e.WindowActivationState != WindowActivationState.Deactivated;
        AppWindow.Closing += OnClosing;
        OnStateChanged();
    }

    public ShellViewModel Shell { get; }
    public ElementTheme Theme => Root.ActualTheme;
    public bool IsHighContrast => _theme.HighContrast;
    public bool IsInFront => _active && AppWindow.IsVisible;
    private double Scale => Native.GetDpiForWindow(_handle) / 96.0;

    public void Start(bool hidden)
    {
        _tray.IsVisible = _settings.Current.CloseToTray;
        // Hidden only if there is an icon to bring it back with.
        if (!hidden || !_tray.IsVisible) Activate();
        _ = Shell.StartAsync();
    }

    /// <returns>Whether it did: not when it is closing.</returns>
    public bool BringToFront()
    {
        if (_exiting) return false;
        AppWindow.Show();
        if (AppWindow.Presenter is OverlappedPresenter { State: OverlappedPresenterState.Minimized } p) p.Restore();
        Activate();
        Native.SetForegroundWindow(_handle);
        return true;
    }

    // ---- Looks ----

    private void UseBackdrop()
    {
        // Mica is Windows 11; Windows 10 has acrylic, and neither under remote desktop or without transparency effects.
        if (MicaController.IsSupported()) SystemBackdrop = new MicaBackdrop();
        else if (DesktopAcrylicController.IsSupported()) SystemBackdrop = new DesktopAcrylicBackdrop();
        else Root.Background = (Brush)Application.Current.Resources["ApplicationPageBackgroundThemeBrush"];
    }

    private void UseTheme()
    {
        Root.RequestedTheme = _settings.Current.Theme switch { ThemeChoice.Light => ElementTheme.Light, ThemeChoice.Dark => ElementTheme.Dark, _ => ElementTheme.Default };
        AppWindow.TitleBar.PreferredTheme = _settings.Current.Theme switch { ThemeChoice.Light => TitleBarTheme.Light, ThemeChoice.Dark => TitleBarTheme.Dark, _ => TitleBarTheme.UseDefaultAppMode };
    }

    private void OnSettingsChanged()
    {
        // The last change is the place of the window, saved while it closes.
        if (_exiting) return;
        UseTheme();
        _tray.IsVisible = _settings.Current.CloseToTray;
    }

    private void OnStateChanged()
    {
        // Elsewhere the files and the viewer have an arrow of their own, and the other pages are in the sidebar.
        AppTitleBar.IsBackButtonVisible = AppTitleBar.IsBackButtonEnabled = Shell.IsSignIn && Shell.CanReturn;
        if (!Shell.IsReady) Viewer.Close();
        ShowPaneButton();
        if (Shell.IsSignIn) SignIn.FocusFirst();
    }

    private void ShowPaneButton() => AppTitleBar.IsPaneToggleButtonVisible = Shell.IsReady && !Viewer.IsOpen;
    private void OnPaneToggle(TitleBar sender, object args) => Navigation.IsPaneOpen = !Navigation.IsPaneOpen;

    private void KeepPane()
    {
        // Only a choice made in a wide window counts; a narrow one closes it by itself.
        if (Navigation.DisplayMode == NavigationViewDisplayMode.Expanded || !Navigation.IsPaneOpen) _settings.Update(s => s with { SidebarOpen = Navigation.IsPaneOpen });
    }

    // ---- Pages ----

    public void ShowPage(PageKey page) => ShowPage(page, remember: true);

    private void ShowPage(PageKey page, bool remember)
    {
        Viewer.Close();
        if (page != _page && remember) _visited.Push(_page);
        var changed = page != _page || Pages.Content is null;
        _page = page;
        _choosing = true;
        Navigation.SelectedItem = page == PageKey.Settings ? Navigation.SettingsItem
            : Navigation.MenuItems.Concat(Navigation.FooterMenuItems).OfType<NavigationViewItem>().First(i => (string)i.Tag == page.ToString());
        _choosing = false;
        // How many files there are says nothing about any other page.
        FolderStatus.Visibility = page == PageKey.Files ? Visibility.Visible : Visibility.Collapsed;
        if (changed)
        {
            Pages.Navigate(PageTypes[page], null, new EntranceNavigationTransitionInfo());
            Pages.BackStack.Clear();
        }
    }

    public void ShowFolder(string path, string? select)
    {
        ShowPage(PageKey.Files);
        _ = Shell.Browser.GoAsync(path, select);
    }

    public void ShowViewer(IReadOnlyList<FileEntry> files, FileEntry current)
    {
        Viewer.Open(files, current);
        ShowPaneButton();
    }

    private void OnViewerClosed()
    {
        SetFullScreen(false);
        ShowPaneButton();
        if (Pages.Content is BrowserPage browser) browser.FocusList();
    }

    private void OnNavigationSelected(NavigationView sender, NavigationViewSelectionChangedEventArgs args)
    {
        if (_choosing) return;
        if (args.IsSettingsSelected) ShowPage(PageKey.Settings);
        else if (args.SelectedItem is NavigationViewItem { Tag: string tag }) ShowPage(Enum.Parse<PageKey>(tag));
    }

    private bool CanGoBack => Shell.IsSignIn ? Shell.CanReturn : Viewer.IsOpen || (_page == PageKey.Files && Shell.Browser.CanGoBack) || _visited.Count > 0;

    private void GoBack()
    {
        if (!CanGoBack) return;
        if (Shell.IsSignIn) Shell.ReturnCommand.Execute(null);
        else if (Viewer.IsOpen) Viewer.Close();
        else if (_page == PageKey.Files && Shell.Browser.CanGoBack) Shell.Browser.BackCommand.Execute(null);
        else ShowPage(_visited.Pop(), remember: false);
    }

    private void GoForward()
    {
        if (InFiles && _page == PageKey.Files) Shell.Browser.ForwardCommand.Execute(null);
    }

    /// <summary>The two extra buttons many mice have.</summary>
    private void OnPointerPressed(object sender, PointerRoutedEventArgs e)
    {
        var pressed = e.GetCurrentPoint(Root).Properties;
        if (pressed.IsXButton1Pressed) GoBack();
        else if (pressed.IsXButton2Pressed) GoForward();
        else return;
        e.Handled = true;
    }

    private void OnBackRequested(TitleBar sender, object args) => GoBack();
    private void OnTransfersClick(object sender, RoutedEventArgs e) => ShowPage(PageKey.Transfers);

    /// <summary>A film or picture over the whole screen.</summary>
    public void SetFullScreen(bool full)
    {
        if (full == IsFullScreen) return;
        AppWindow.SetPresenter(full ? AppWindowPresenterKind.FullScreen : AppWindowPresenterKind.Default);
        AppTitleBar.Visibility = full ? Visibility.Collapsed : Visibility.Visible;
    }

    public bool IsFullScreen => AppWindow.Presenter.Kind == AppWindowPresenterKind.FullScreen;

    // ---- Account menu ----

    private void OnAccountMenuOpening(object? sender, object e)
    {
        AccountMenu.Items.Clear();
        AccountMenu.Items.Add(new MenuFlyoutItem { Text = $"{Shell.UserName} · {Shell.RoleName}", IsEnabled = false });
        AccountMenu.Items.Add(Item("Account and password", "\uE77B", () => ShowPage(PageKey.Account)));
        AccountMenu.Items.Add(new MenuFlyoutSeparator());
        foreach (var profile in Shell.Profiles)
        {
            var item = new RadioMenuFlyoutItem { Text = $"{SignInViewModel.Display(profile)} ({profile.Username})", GroupName = "servers", IsChecked = profile.Id == Shell.Profile?.Id };
            item.Click += (_, _) => Shell.SwitchToCommand.Execute(profile);
            AccountMenu.Items.Add(item);
        }
        AccountMenu.Items.Add(Item("Add or manage servers…", "\uE710", () => Shell.AddServerCommand.Execute(null)));
        AccountMenu.Items.Add(new MenuFlyoutSeparator());
        AccountMenu.Items.Add(Item("Sign out", "\uF3B1", () => Shell.SignOutCommand.Execute(null)));

        static MenuFlyoutItem Item(string text, string glyph, Action run)
        {
            var item = new MenuFlyoutItem { Text = text, Icon = new FontIcon { Glyph = glyph } };
            item.Click += (_, _) => run();
            return item;
        }
    }

    // ---- Notices ----

    public void ShowNotice(string message, NoticeKind kind, string? action, Func<Task>? run)
    {
        Notice.IsOpen = false;
        Notice.Severity = kind switch { NoticeKind.Success => InfoBarSeverity.Success, NoticeKind.Warning => InfoBarSeverity.Warning, NoticeKind.Error => InfoBarSeverity.Error, _ => InfoBarSeverity.Informational };
        Notice.Message = message;
        _noticeRun = run;
        NoticeAction.Content = action;
        NoticeAction.Visibility = action is null ? Visibility.Collapsed : Visibility.Visible;
        Notice.IsOpen = true;
        _noticeTimer.Stop();
        _noticeTimer.Interval = TimeSpan.FromSeconds(kind is NoticeKind.Error or NoticeKind.Warning || run is not null ? 10 : 5);
        _noticeTimer.Start();
    }

    private void OnNoticeAction(object sender, RoutedEventArgs e)
    {
        var run = _noticeRun;
        Notice.IsOpen = false;
        _ = run?.Invoke();
    }

    private void OnNoticeClosed(InfoBar sender, InfoBarClosedEventArgs args) => _noticeRun = null;

    private void OnNotificationClicked(string? about)
    {
        BringToFront();
        if (about is not null && File.Exists(about)) App.Get<IDesktop>().ShowInExplorer(about);
        else if (Shell.IsReady) ShowPage(PageKey.Transfers);
    }

    // ---- Keys ----

    private bool InFiles => Shell.IsReady && !Viewer.IsOpen;

    private void OnSearchKey(KeyboardAccelerator sender, KeyboardAcceleratorInvokedEventArgs args)
    {
        args.Handled = true;
        if (!InFiles) return;
        ShowPage(PageKey.Files);
        (Pages.Content as BrowserPage)?.FocusSearch();
    }

    private void OnUploadKey(KeyboardAccelerator sender, KeyboardAcceleratorInvokedEventArgs args) => Run(args, PageKey.Files, Shell.Browser.UploadFilesCommand);
    private void OnNewFolderKey(KeyboardAccelerator sender, KeyboardAcceleratorInvokedEventArgs args) => Run(args, PageKey.Files, Shell.Browser.NewFolderCommand);

    private void Run(KeyboardAcceleratorInvokedEventArgs args, PageKey page, System.Windows.Input.ICommand command)
    {
        args.Handled = true;
        if (!InFiles) return;
        ShowPage(page);
        if (command.CanExecute(null)) command.Execute(null);
    }

    private void OnRefreshKey(KeyboardAccelerator sender, KeyboardAcceleratorInvokedEventArgs args)
    {
        args.Handled = true;
        if (InFiles && Pages.Content is IRefreshable page) page.Refresh();
    }

    private void OnBackKey(KeyboardAccelerator sender, KeyboardAcceleratorInvokedEventArgs args) { args.Handled = true; GoBack(); }
    private void OnForwardKey(KeyboardAccelerator sender, KeyboardAcceleratorInvokedEventArgs args)
    {
        args.Handled = true;
        GoForward();
    }
    private void OnUpKey(KeyboardAccelerator sender, KeyboardAcceleratorInvokedEventArgs args)
    {
        args.Handled = true;
        if (InFiles && _page == PageKey.Files) Shell.Browser.UpCommand.Execute(null);
    }

    /// <summary>Keys no control wanted, such as Delete right after a click on the toolbar.</summary>
    private void OnKeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (!Shell.IsReady || e.OriginalSource is TextBox or PasswordBox) return;
        if (Viewer.IsOpen) e.Handled = Viewer.HandleKey(e.Key);
        else if (Pages.Content is BrowserPage browser) e.Handled = browser.HandleKey(e.Key);
    }

    internal static bool IsDown(VirtualKey key) => Microsoft.UI.Input.InputKeyboardSource.GetKeyStateForCurrentThread(key).HasFlag(Windows.UI.Core.CoreVirtualKeyStates.Down);

    // ---- Closing ----

    private void OnClosing(AppWindow sender, AppWindowClosingEventArgs args)
    {
        _placement.Save();
        if (_exiting) return;
        args.Cancel = true;
        if (_settings.Current.CloseToTray && Shell.IsReady && _tray.IsVisible)
        {
            Viewer.Close();
            AppWindow.Hide();
            if (!_settings.Current.TrayExplained)
            {
                _settings.Update(s => s with { TrayExplained = true });
                App.Get<INotificationService>().Show("CloudHub Desktop is still running", "Transfers continue in the background. The icon beside the clock opens the window or closes the app; Settings can change this.");
            }
        }
        else Exit();
    }

    /// <summary>Stop for real. Whatever goes wrong on the way, the app must not stay behind unseen.</summary>
    public async void Exit()
    {
        if (_exiting) return;
        _exiting = true;
        Program.EndWithin(TimeSpan.FromSeconds(10));
        try
        {
            _placement.Save();
            Viewer.Close();
            AppWindow.Hide();
            _tray.Dispose();
            // Writes down how far every transfer is, so that it continues next time.
            await _transfers.ShutdownAsync();
            Shell.Dispose();
        }
        catch (Exception e) { App.Report(e); }
        Application.Current.Exit();
    }
}

/// <summary>A page that can fetch its contents anew.</summary>
internal interface IRefreshable
{
    void Refresh();
}
