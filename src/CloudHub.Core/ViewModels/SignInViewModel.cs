using CloudHub.Core.Abstractions;
using CloudHub.Core.Helpers;
using CloudHub.Core.Models;
using CloudHub.Core.Services;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace CloudHub.Core.ViewModels;

/// <summary>Choosing a server, signing in, and the second step where an account has one.</summary>
public sealed partial class SignInViewModel : ObservableObject
{
    private readonly IAuthenticationService _auth;
    private readonly ISettingsService _settings;
    private readonly IDialogs _dialogs;
    private ServerProfile? _editing;
    private DateTimeOffset _resendAt;

    public SignInViewModel(IAuthenticationService auth, ISettingsService settings, IDialogs dialogs)
    {
        (_auth, _settings, _dialogs) = (auth, settings, dialogs);
        Reload();
    }

    public RangeCollection<ServerProfile> Saved { get; } = [];
    public bool HasSaved => Saved.Count > 0;

    [ObservableProperty][NotifyPropertyChangedFor(nameof(AddressWarning), nameof(HasWarning))][NotifyCanExecuteChangedFor(nameof(SignInCommand))] public partial string Address { get; set; } = "";
    [ObservableProperty][NotifyCanExecuteChangedFor(nameof(SignInCommand))] public partial string Username { get; set; } = "";
    [ObservableProperty][NotifyCanExecuteChangedFor(nameof(SignInCommand))] public partial string Password { get; set; } = "";
    [ObservableProperty] public partial string Label { get; set; } = "";
    [ObservableProperty] public partial bool StaySignedIn { get; set; } = true;
    [ObservableProperty][NotifyCanExecuteChangedFor(nameof(SignInCommand), nameof(VerifyCommand), nameof(SendCodeCommand))][NotifyPropertyChangedFor(nameof(IsIdle))] public partial bool IsBusy { get; private set; }
    [ObservableProperty] public partial string BusyText { get; private set; } = "";
    [ObservableProperty][NotifyPropertyChangedFor(nameof(HasError))] public partial string? Error { get; set; }

    [ObservableProperty][NotifyPropertyChangedFor(nameof(NeedsPassword))] public partial bool NeedsCode { get; private set; }
    [ObservableProperty][NotifyCanExecuteChangedFor(nameof(VerifyCommand))] public partial string Code { get; set; } = "";
    [ObservableProperty][NotifyPropertyChangedFor(nameof(CodeLabel), nameof(SwitchText))][NotifyCanExecuteChangedFor(nameof(SendCodeCommand))] public partial bool UseRecoveryCode { get; set; }
    [ObservableProperty] public partial string CodeText { get; private set; } = "";
    [ObservableProperty] public partial string SendText { get; private set; } = "Send code";

    public bool HasError => Error is not null;
    public bool IsIdle => !IsBusy;
    public bool NeedsPassword => !NeedsCode;
    public string CodeLabel => UseRecoveryCode ? "Recovery code" : "Code from the text message";
    public string SwitchText => UseRecoveryCode ? "Use a text message instead" : "Use a recovery code instead";

    public string AddressWarning => ServerAddress.Parse(Address) is { } uri && ServerAddress.IsExposed(uri)
        ? "This address uses http over the internet: your password and files can be read along the way. Use https if the server offers it." : "";
    public bool HasWarning => AddressWarning.Length > 0;

    public void Reload()
    {
        Saved.ReplaceAll(_settings.Current.Profiles);
        OnPropertyChanged(nameof(HasSaved));
    }

    /// <summary>Show the form for a saved server, or an empty one.</summary>
    public void Edit(ServerProfile? profile, string? error = null)
    {
        _editing = profile;
        Address = profile?.Url ?? "";
        Username = profile?.Username ?? "";
        Label = profile?.Name ?? "";
        StaySignedIn = profile?.RememberPassword ?? true;
        Password = "";
        Error = error;
        NeedsCode = false;
    }

    /// <summary>Open a saved server with what is kept for it, and ask only for what is missing.</summary>
    [RelayCommand]
    public async Task OpenAsync(ServerProfile profile)
    {
        Edit(profile);
        await Work($"Connecting to {profile.Address?.Host}…", async () =>
        {
            await _auth.ResumeAsync(profile);
            if (_auth.State == SignInState.SignedOut) Error = "Enter your password to sign in again.";
        });
        ShowStep();
    }

    private bool CanSignIn => !IsBusy && Address.Trim().Length > 0 && Username.Trim().Length > 0 && Password.Length > 0;

    [RelayCommand(CanExecute = nameof(CanSignIn))]
    private async Task SignInAsync()
    {
        if (ServerAddress.Parse(Address) is not { } typed) { Error = "That doesn't look like a server address. Try something like https://files.example.com or 192.168.1.20:8000."; return; }
        await Work("Signing in…", async () =>
        {
            var found = await _auth.FindServerAsync(typed);
            var profile = (_editing ?? new ServerProfile()) with
            {
                Url = found.AbsoluteUri, Username = Username.Trim(), Name = Label.Trim(), RememberPassword = StaySignedIn,
            };
            // Another server or account under the same entry would mix up two histories.
            if (_editing is { } old && (old.Address != found || !old.Username.Equals(profile.Username, StringComparison.OrdinalIgnoreCase)))
                profile = profile with { Id = new ServerProfile().Id, LastFolder = "/" };
            Address = found.AbsoluteUri;
            await _auth.SignInAsync(profile, Password);
        });
        Password = "";
        Reload();
        ShowStep();
    }

    private void ShowStep()
    {
        NeedsCode = _auth.State == SignInState.NeedsCode;
        if (!NeedsCode) return;
        Code = "";
        var step = _auth.SecondStep ?? new SecondStep();
        UseRecoveryCode = !step.SmsAvailable;
        CodeText = step.SmsAvailable
            ? step.CodeSent ? $"A code was sent to the phone ending in {step.PhoneEnding}." : $"Your account asks for a code by text message to the phone ending in {step.PhoneEnding}."
            : "This server can't send text messages at the moment. Use one of your recovery codes.";
        SendText = step.CodeSent ? "Send another code" : "Send code";
        _resendAt = DateTimeOffset.UtcNow.AddSeconds(step.ResendIn);
        _ = CountDownAsync();
    }

    private bool CanSend => !IsBusy && !UseRecoveryCode && DateTimeOffset.UtcNow >= _resendAt;

    [RelayCommand(CanExecute = nameof(CanSend))]
    private async Task SendCodeAsync()
    {
        await Work("Sending the code…", async () =>
        {
            var sent = await _auth.SendCodeAsync();
            CodeText = $"A code was sent to the phone ending in {sent.PhoneEnding}.";
            _resendAt = DateTimeOffset.UtcNow.AddSeconds(sent.ResendIn);
        });
        _ = CountDownAsync();
    }

    private async Task CountDownAsync()
    {
        var until = _resendAt;
        while (NeedsCode && until == _resendAt && _resendAt - DateTimeOffset.UtcNow is { TotalSeconds: > 0 } left)
        {
            SendText = $"Send another code in {Math.Ceiling(left.TotalSeconds):0} s";
            SendCodeCommand.NotifyCanExecuteChanged();
            await Task.Delay(500);
        }
        if (until != _resendAt) return;
        if (SendText.Contains(" in ")) SendText = "Send another code";
        SendCodeCommand.NotifyCanExecuteChanged();
    }

    private bool CanVerify => !IsBusy && Code.Trim().Length >= 4;

    [RelayCommand(CanExecute = nameof(CanVerify))]
    private async Task VerifyAsync()
    {
        await Work("Checking the code…", async () =>
        {
            var left = await _auth.VerifyAsync(Code, UseRecoveryCode);
            if (left is { } n) await _dialogs.ConfirmAsync("Recovery code used", $"You have {Format.Count(n, "recovery code")} left. You can make new ones on the Account page.", "OK");
        });
        if (_auth.State == SignInState.SignedOut) NeedsCode = false;
        Code = "";
        Reload();
    }

    [RelayCommand] private void SwitchCode() { UseRecoveryCode = !UseRecoveryCode; Code = ""; Error = null; }

    [RelayCommand]
    private async Task BackAsync()
    {
        await _auth.CancelCodeAsync();
        NeedsCode = false;
        Error = null;
    }

    [RelayCommand] private void AddServer() => Edit(null);

    [RelayCommand]
    private async Task ForgetAsync(ServerProfile profile)
    {
        if (!await _dialogs.ConfirmAsync("Remove this server?", $"{Display(profile)} is removed from this PC, together with its saved password. Nothing changes on the server itself.", "Remove", destructive: true)) return;
        _auth.Forget(profile);
        if (_editing?.Id == profile.Id) Edit(null);
        Reload();
    }

    public static string Display(ServerProfile p) => p.Name.Length > 0 ? p.Name : p.Address is { } a ? a.Host + (a.IsDefaultPort ? "" : ":" + a.Port) : p.Url;

    private async Task Work(string text, Func<Task> work)
    {
        if (IsBusy) return;
        (IsBusy, BusyText, Error) = (true, text, null);
        try { await work(); }
        catch (ApiException e) when (e.Code == "TWO_FACTOR_EXPIRED") { Error = "That took too long. Enter your password again."; }
        catch (ApiException e) { Error = e.AttemptsLeft is { } n ? $"{e.Message} {Format.Count(n, "attempt")} left." : e.Message; }
        catch (CloudHubException e) { Error = e.Message; }
        catch (ArgumentException e) { Error = e.Message; }
        finally { (IsBusy, BusyText) = (false, ""); }
    }
}
