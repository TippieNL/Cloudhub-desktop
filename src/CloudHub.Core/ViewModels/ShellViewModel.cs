using CloudHub.Core.Abstractions;
using CloudHub.Core.Helpers;
using CloudHub.Core.Models;
using CloudHub.Core.Services;
using CloudHub.Core.Services.Transfers;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace CloudHub.Core.ViewModels;

public enum ShellState { Starting, SignIn, Ready }

/// <summary>The window as a whole: signed in or not, the status bar, and the account menu.</summary>
public sealed partial class ShellViewModel : ObservableObject, IDisposable
{
    private readonly IAuthenticationService _auth;
    private readonly IApiService _api;
    private readonly ISettingsService _settings;
    private readonly IStorageService _storage;
    private readonly IUiDispatcher _ui;
    private readonly Timer _pulse;
    private readonly SignInViewModel _signIn;
    private string? _shownFor;

    public ShellViewModel(IAuthenticationService auth, IApiService api, ISettingsService settings, IStorageService storage, ITransferManager transfers, IFileService files,
        IUiDispatcher ui, SignInViewModel signIn, BrowserViewModel browser, Activity activity)
    {
        (_auth, _api, _settings, _storage, _ui, _signIn) = (auth, api, settings, storage, ui, signIn);
        Browser = browser;
        Activity = activity;
        Transfers = transfers.Summary;
        auth.Changed += () => ui.Post(Follow);
        auth.Expired += () => ui.Post(OnExpired);
        api.ReachableChanged += () => ui.Post(() => { ShowConnection(); _pulse!.Change(PulseTime, PulseTime); });
        transfers.BatchFinished += batch => ui.Post(() => _ = MeasureAsync());
        // Keeps the session alive and the role up to date; more often while the server is away, to see it return.
        _pulse = new Timer(state => ui.Post(() => _ = PulseAsync()), null, PulseTime, PulseTime);
        ShowConnection();
    }

    private TimeSpan PulseTime => _api.IsReachable ? TimeSpan.FromMinutes(5) : TimeSpan.FromSeconds(15);

    public BrowserViewModel Browser { get; }
    public Activity Activity { get; }
    public TransferSummary Transfers { get; }

    [ObservableProperty][NotifyPropertyChangedFor(nameof(IsReady), nameof(IsSignIn), nameof(IsStarting))] public partial ShellState State { get; private set; }
    public bool IsReady => State == ShellState.Ready;
    public bool IsSignIn => State == ShellState.SignIn;
    public bool IsStarting => State == ShellState.Starting;
    [ObservableProperty] public partial string UserName { get; private set; } = "";
    [ObservableProperty] public partial string RoleName { get; private set; } = "";
    [ObservableProperty] public partial string ServerName { get; private set; } = "";
    [ObservableProperty] public partial bool IsAdmin { get; private set; }
    [ObservableProperty] public partial bool CanWrite { get; private set; }
    [ObservableProperty] public partial string Connection { get; private set; } = "";
    [ObservableProperty] public partial bool IsConnected { get; private set; }
    [ObservableProperty] public partial bool IsSecure { get; private set; }
    [ObservableProperty] public partial string StorageText { get; private set; } = "";
    /// <summary>Signed in, to another server or account than was shown before.</summary>
    public event Action? Entered;

    public IReadOnlyList<ServerProfile> Profiles => _settings.Current.Profiles;
    public ServerProfile? Profile => _auth.Profile;

    /// <summary>Open the last server if there is one; otherwise ask.</summary>
    public async Task StartAsync()
    {
        if (_settings.Current.ActiveProfile is { } profile) await _signIn.OpenAsync(profile);
        else _signIn.Edit(null);
        if (_auth.State != SignInState.SignedIn) State = ShellState.SignIn;
    }

    private void Follow()
    {
        ShowConnection();
        if (_auth.State != SignInState.SignedIn || _auth.User is not { } user) return;
        (UserName, RoleName, IsAdmin, CanWrite) = (user.Username, AccountRow.RoleName(user.Role), user.IsAdmin, user.CanWrite);
        ServerName = _auth.Profile is { } p ? SignInViewModel.Display(p) : "";
        IsSecure = _auth.Profile?.Address?.Scheme == Uri.UriSchemeHttps;
        var now = $"{_auth.Profile?.Id}/{user.Username}";
        // Signed in again after a time-out: everything stays where it was.
        if (State == ShellState.Ready && _shownFor == now) return;
        var changed = _shownFor != now;
        _shownFor = now;
        State = ShellState.Ready;
        OnPropertyChanged(nameof(Profiles));
        if (changed)
        {
            _ = Browser.StartAsync(_settings.Current.ReopenLastFolder ? _auth.Profile?.LastFolder ?? "/" : "/");
            Entered?.Invoke();
        }
        else _ = Browser.LoadAsync(quiet: true);
        _ = MeasureAsync();
    }

    private void OnExpired()
    {
        _signIn.Reload();
        _signIn.Edit(_auth.Profile, "Your session has ended. Sign in again to continue; unfinished transfers go on afterwards.");
        State = ShellState.SignIn;
    }

    private void ShowConnection()
    {
        IsConnected = _api.IsReachable && _auth.State == SignInState.SignedIn;
        Connection = _auth.State != SignInState.SignedIn ? "Not signed in" : _api.IsReachable ? "Connected" : "Server can't be reached";
    }

    private async Task PulseAsync()
    {
        if (_auth.State != SignInState.SignedIn) return;
        var away = !_api.IsReachable;
        try { await _auth.RefreshAsync(); }
        catch (CloudHubException) { return; /* the status bar says so */ }
        if (away) _ = Browser.LoadAsync(quiet: true);
        _ = MeasureAsync();
    }

    private async Task MeasureAsync()
    {
        try { if (_auth.State == SignInState.SignedIn) StorageText = StorageMeter.Of(await _storage.MineAsync()).Text; }
        // Not worth a message of its own every time, but an old figure would be wrong.
        catch (CloudHubException) { StorageText = "Storage unknown"; }
    }

    [RelayCommand]
    private async Task SwitchToAsync(ServerProfile profile)
    {
        if (profile.Id == _auth.Profile?.Id && _auth.State == SignInState.SignedIn) return;
        _shownFor = null;
        State = ShellState.SignIn;
        await _signIn.OpenAsync(profile);
    }

    [RelayCommand]
    private void AddServer()
    {
        _signIn.Reload();
        _signIn.Edit(null);
        State = ShellState.SignIn;
    }

    /// <summary>Back to the server in use, after looking at the sign-in page.</summary>
    [RelayCommand] private void Return() { if (_auth.State == SignInState.SignedIn) State = ShellState.Ready; }
    public bool CanReturn => _auth.State == SignInState.SignedIn;

    [RelayCommand]
    private async Task SignOutAsync()
    {
        var profile = _auth.Profile;
        await _auth.SignOutAsync();
        _shownFor = null;
        _signIn.Reload();
        _signIn.Edit(_settings.Current.Profiles.FirstOrDefault(p => p.Id == profile?.Id));
        State = ShellState.SignIn;
    }

    public void Dispose() => _pulse.Dispose();
}

public sealed partial class SettingsViewModel(ISettingsService settings, IFilePickers pickers, IDesktop desktop, IPreviewService previews, INotices notices) : ObservableObject
{
    private AppSettings S => settings.Current;
    private void Set(Func<AppSettings, AppSettings> change, [System.Runtime.CompilerServices.CallerMemberName] string? name = null) { settings.Update(change); OnPropertyChanged(name); }

    public int Theme { get => (int)S.Theme; set => Set(s => s with { Theme = (ThemeChoice)value }); }
    public int Conflict { get => (int)S.Conflict; set => Set(s => s with { Conflict = (ConflictChoice)value }); }
    public double ParallelUploads { get => S.ParallelUploads; set => Set(s => s with { ParallelUploads = Whole(value, 2) }); }
    public double ParallelDownloads { get => S.ParallelDownloads; set => Set(s => s with { ParallelDownloads = Whole(value, 2) }); }
    public bool AskWhereToSave { get => S.AskWhereToSave; set => Set(s => s with { AskWhereToSave = value }); }
    public bool Notifications { get => S.Notifications; set => Set(s => s with { Notifications = value }); }
    public bool CloseToTray { get => S.CloseToTray; set => Set(s => s with { CloseToTray = value }); }
    public bool StartMinimized { get => S.StartMinimized; set => Set(s => s with { StartMinimized = value }); }
    public bool ReopenLastFolder { get => S.ReopenLastFolder; set => Set(s => s with { ReopenLastFolder = value }); }
    public bool ConfirmDelete { get => S.ConfirmDelete; set => Set(s => s with { ConfirmDelete = value }); }
    public string DownloadFolder => S.DownloadFolder ?? desktop.DownloadsFolder;
    [ObservableProperty] public partial string CacheText { get; private set; } = "";

    public bool StartWithWindows
    {
        get => desktop.StartsWithWindows;
        set
        {
            try { desktop.StartsWithWindows = value; }
            catch (Exception e) when (e is UnauthorizedAccessException or System.Security.SecurityException or IOException) { notices.Show($"Windows doesn't allow this: {e.Message}", NoticeKind.Error); }
            OnPropertyChanged();
        }
    }

    /// <summary>An emptied number box says NaN.</summary>
    private static int Whole(double value, int otherwise) => double.IsNaN(value) ? otherwise : Math.Clamp((int)value, 1, 6);

    public async Task LoadAsync() => CacheText = Format.Bytes(await Task.Run(previews.CacheSize));

    [RelayCommand]
    private async Task ChooseDownloadFolderAsync()
    {
        if (await pickers.PickFolderAsync() is not { } folder) return;
        settings.Update(s => s with { DownloadFolder = folder });
        OnPropertyChanged(nameof(DownloadFolder));
    }

    [RelayCommand] private void OpenDownloadFolder() { Directory.CreateDirectory(DownloadFolder); desktop.Open(DownloadFolder); }
    [RelayCommand] private async Task ClearCacheAsync() { await Task.Run(previews.ClearCache); await LoadAsync(); }
}
