using CloudHub.Core.Abstractions;
using CloudHub.Core.Helpers;
using CloudHub.Core.Models;
using CloudHub.Core.Services;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace CloudHub.Core.ViewModels;

public sealed record AccountRow(Account Account, bool IsSelf)
{
    public string Username => Account.Username + (IsSelf ? " (you)" : "");
    public string Role => RoleName(Account.Role);
    public string State => Account.IsActive ? "Active" : "Disabled";
    public bool IsActive => Account.IsActive;
    public string TwoFactor => Account.TwoFactorEnabled ? "On" : "Off";
    public string LastSignIn => Account.LastLoginAt is { } at ? Format.Date(at) : "Never";
    public bool CanChange => !IsSelf;
    public string ToggleText => Account.IsActive ? "Disable" : "Enable";
    public static string RoleName(string role) => role switch { Roles.Admin => "Administrator", Roles.Editor => "Editor", Roles.Viewer => "Viewer", _ => role };
    public override string ToString() => $"{Username}, {Role}, {State}";
}

/// <summary>What the dialog for a new account asks.</summary>
public sealed partial class NewAccountViewModel : ObservableObject
{
    [ObservableProperty][NotifyPropertyChangedFor(nameof(Problem), nameof(IsReady))] public partial string Username { get; set; } = "";
    [ObservableProperty][NotifyPropertyChangedFor(nameof(Problem), nameof(IsReady))] public partial string Password { get; set; } = "";
    [ObservableProperty] public partial int RoleIndex { get; set; }
    public string Role => Roles.All[Math.Clamp(RoleIndex, 0, Roles.All.Count - 1)];
    public string Problem => Username.Length > 0 && Username.Trim().Length < 3 ? "A name has at least 3 characters." : PasswordRule.Problem(Password) ?? "";
    public bool IsReady => Username.Trim().Length >= 3 && Password.Length >= PasswordRule.Shortest;
}

public static class PasswordRule
{
    public const int Shortest = 12;
    /// <summary>Null when it will do, or when nothing was typed yet.</summary>
    public static string? Problem(string password) => password.Length is > 0 and < Shortest ? $"A password has at least {Shortest} characters." : null;
}

/// <summary>Dialogs that only administrators see.</summary>
public interface IAdminDialogs
{
    Task<NewAccountViewModel?> AskNewAccountAsync();
    Task<string?> AskNewPasswordAsync(string username);
    Task<string?> AskRoleAsync(string username, string current);
}

public sealed partial class UsersViewModel(IAdminService admin, IAuthenticationService auth, IDialogs dialogs, IAdminDialogs adminDialogs, INotices notices, FileActions actions) : PageViewModel
{
    public RangeCollection<AccountRow> Items { get; } = [];

    protected override async Task FetchAsync(CancellationToken ct)
    {
        var users = await admin.UsersAsync(ct);
        ct.ThrowIfCancellationRequested();
        Items.ReplaceAll(users.OrderBy(u => u.Username, StringComparer.CurrentCultureIgnoreCase).Select(u => new AccountRow(u, u.Id == auth.User?.Id)));
        IsEmpty = Items.Count == 0;
    }

    [RelayCommand]
    private async Task AddAsync()
    {
        if (await adminDialogs.AskNewAccountAsync() is not { } form) return;
        await Do(() => admin.CreateUserAsync(form.Username.Trim(), form.Password, form.Role), $"{form.Username.Trim()} can now sign in.");
    }

    [RelayCommand]
    private async Task ChangeRoleAsync(AccountRow row)
    {
        if (await adminDialogs.AskRoleAsync(row.Account.Username, row.Account.Role) is not { } role || role == row.Account.Role) return;
        await Do(() => admin.UpdateUserAsync(row.Account.Id, role: role), $"{row.Account.Username} is now {AccountRow.RoleName(role).ToLowerInvariant()}.");
    }

    [RelayCommand]
    private async Task ToggleActiveAsync(AccountRow row)
    {
        var disable = row.Account.IsActive;
        if (disable && !await dialogs.ConfirmAsync($"Disable {row.Account.Username}?", "They can't sign in any more and are signed out within a minute. Their files stay.", "Disable", destructive: true)) return;
        await Do(() => admin.UpdateUserAsync(row.Account.Id, isActive: !disable), $"{row.Account.Username} is {(disable ? "disabled" : "enabled")}.");
    }

    [RelayCommand]
    private async Task ResetPasswordAsync(AccountRow row)
    {
        if (await adminDialogs.AskNewPasswordAsync(row.Account.Username) is not { } password) return;
        await Do(() => admin.UpdateUserAsync(row.Account.Id, password: password), $"{row.Account.Username} has a new password.");
    }

    [RelayCommand]
    private async Task ResetTwoFactorAsync(AccountRow row)
    {
        if (await dialogs.AskPasswordAsync($"Turn off two-step verification for {row.Account.Username}?", "They can then sign in with only a password. Enter your own password to confirm.", "Turn off") is not { } password) return;
        await Do(() => admin.ResetTwoFactorAsync(row.Account.Id, password), $"Two-step verification is off for {row.Account.Username}.");
    }

    [RelayCommand]
    private async Task DeleteAsync(AccountRow row)
    {
        if (!await dialogs.ConfirmAsync($"Delete {row.Account.Username}?", "The account is removed for good. The files it uploaded stay.", "Delete", destructive: true)) return;
        await Do(() => admin.DeleteUserAsync(row.Account.Id), $"{row.Account.Username} is deleted.");
    }

    private async Task Do(Func<Task> change, string done)
    {
        if (await actions.TryAsync(change)) notices.Show(done, NoticeKind.Success);
        await LoadAsync(quiet: true);
    }
}

public sealed record EventRow(SecurityEvent Event)
{
    public string When => Format.Date(Event.CreatedAt);
    private static readonly Dictionary<string, string> Names = new()
    {
        ["auth.login"] = "Sign-in", ["auth.logout"] = "Sign-out", ["user.create"] = "Account created", ["user.update"] = "Account changed",
        ["user.delete"] = "Account deleted", ["user.password"] = "Password changed", ["share.create"] = "Link created", ["share.revoke"] = "Link revoked",
        ["file.trash"] = "Moved to trash", ["file.delete"] = "Deleted for good", ["file.restore"] = "Restored from trash", ["file.purge"] = "Trash emptied",
        ["file.move"] = "Moved", ["file.copy"] = "Copied", ["file.version.restore"] = "Version restored", ["file.version.delete"] = "Version deleted",
        ["two_factor.sms"] = "Code by text message", ["two_factor.disable"] = "Two-step verification off", ["two_factor.phone_change"] = "Verification phone changed",
        ["two_factor.recovery_codes"] = "New recovery codes", ["two_factor.reauth"] = "Password check", ["two_factor.admin_reset"] = "Two-step verification reset",
    };
    /// <summary>An event this app doesn't know is shown under the server's own name for it.</summary>
    public string What => Names.GetValueOrDefault(Event.EventType) ?? Event.EventType;
    public string Who => Event.Username ?? "–";
    public string From => Event.IpAddress;
    public bool IsBad => Event.Outcome is "failure" or "blocked" or "refused" or "denied" or "partial";
    public string Outcome => Event.Outcome switch { "success" => "Success", "failure" => "Failed", "second_factor" => "Code asked", "blocked" => "Blocked", "refused" => "Refused", "partial" => "Partly", var o => o };
    public string Details => string.Join(" · ", new[] { Event.Details, Event.UserAgent }.Where(s => s.Length > 0));
    public override string ToString() => $"{When}, {What}, {Who}, {Outcome}";
}

public sealed partial class SecurityViewModel(IAdminService admin) : PageViewModel
{
    private IReadOnlyList<EventRow> _all = [];
    public RangeCollection<EventRow> Items { get; } = [];
    [ObservableProperty] public partial string Filter { get; set; } = "";
    [ObservableProperty] public partial bool OnlyProblems { get; set; }

    protected override async Task FetchAsync(CancellationToken ct)
    {
        _all = [.. (await admin.EventsAsync(200, ct)).Select(e => new EventRow(e))];
        ct.ThrowIfCancellationRequested();
        Arrange();
    }

    partial void OnFilterChanged(string value) => Arrange();
    partial void OnOnlyProblemsChanged(bool value) => Arrange();

    private void Arrange()
    {
        var text = Filter.Trim();
        Items.ReplaceAll(_all.Where(e => (!OnlyProblems || e.IsBad)
            && (text.Length == 0 || $"{e.What} {e.Who} {e.From} {e.Details} {e.Outcome}".Contains(text, StringComparison.CurrentCultureIgnoreCase))));
        IsEmpty = Items.Count == 0;
    }
}

/// <summary>The signed-in account: its password and two-step verification.</summary>
public sealed partial class AccountViewModel(IAccountService account, IAuthenticationService auth, IDialogs dialogs, INotices notices) : PageViewModel
{
    [ObservableProperty] public partial string Username { get; private set; } = "";
    [ObservableProperty] public partial string Role { get; private set; } = "";
    [ObservableProperty] public partial string Server { get; private set; } = "";

    // Password
    [ObservableProperty][NotifyCanExecuteChangedFor(nameof(ChangePasswordCommand))] public partial string CurrentPassword { get; set; } = "";
    [ObservableProperty][NotifyPropertyChangedFor(nameof(PasswordProblem))][NotifyCanExecuteChangedFor(nameof(ChangePasswordCommand))] public partial string NewPassword { get; set; } = "";
    [ObservableProperty][NotifyPropertyChangedFor(nameof(PasswordProblem))][NotifyCanExecuteChangedFor(nameof(ChangePasswordCommand))] public partial string RepeatPassword { get; set; } = "";
    [ObservableProperty][NotifyCanExecuteChangedFor(nameof(ChangePasswordCommand), nameof(EnableCommand), nameof(ConfirmCommand), nameof(ChangePhoneCommand), nameof(DisableCommand), nameof(NewCodesCommand))] public partial bool IsBusy { get; private set; }
    public string PasswordProblem => PasswordRule.Problem(NewPassword) ?? (RepeatPassword.Length > 0 && RepeatPassword != NewPassword ? "The two passwords are different." : "");

    // Two-step verification
    [ObservableProperty][NotifyPropertyChangedFor(nameof(TwoFactorText), nameof(CanEnable), nameof(IsOn))][NotifyCanExecuteChangedFor(nameof(EnableCommand), nameof(ChangePhoneCommand), nameof(DisableCommand), nameof(NewCodesCommand))] public partial TwoFactorOverview? Overview { get; private set; }
    [ObservableProperty][NotifyPropertyChangedFor(nameof(InStage), nameof(StageText), nameof(CanEnable), nameof(IsOn))] public partial TwoFactorStage? Stage { get; private set; }
    [ObservableProperty][NotifyCanExecuteChangedFor(nameof(ConfirmCommand))] public partial string Code { get; set; } = "";
    [ObservableProperty][NotifyPropertyChangedFor(nameof(HasCodes))] public partial string RecoveryCodes { get; private set; } = "";
    [ObservableProperty][NotifyPropertyChangedFor(nameof(HasProblem))] public partial string? Problem { get; private set; }

    public bool HasProblem => Problem is not null;
    public bool HasCodes => RecoveryCodes.Length > 0;
    public bool InStage => Stage is { Done: false };
    public bool IsOn => Overview is { Enabled: true } && !InStage;
    public bool CanEnable => Overview is { Enabled: false, Available: true } && !InStage;
    public string TwoFactorText => Overview switch
    {
        null => "",
        { Enabled: true } o => $"On. Codes go to the phone ending in {o.PhoneEnding}. You have {Format.Count(o.RecoveryCodesLeft, "recovery code")} left.",
        { Available: false } => "This server isn't set up to send text messages, so two-step verification can't be switched on.",
        _ => "Off. With it on, signing in also takes a code sent to your phone.",
    };
    public string StageText => Stage is { } s
        ? $"Enter the {s.CodeLength}-digit code sent to {(s.Stage == "new" ? "the new phone" : "your phone")}{(s.PhoneEnding is { } e ? $" ending in {e}" : "")}." : "";

    protected override async Task FetchAsync(CancellationToken ct)
    {
        Username = auth.User?.Username ?? "";
        Role = AccountRow.RoleName(auth.User?.Role ?? "");
        Server = auth.Profile?.Url ?? "";
        Overview = await account.TwoFactorAsync(ct);
    }

    public override void Leave()
    {
        base.Leave();
        (CurrentPassword, NewPassword, RepeatPassword, Code, RecoveryCodes, Problem) = ("", "", "", "", "", null);
        if (InStage) _ = account.CancelAsync().ContinueWith(t => _ = t.Exception, TaskScheduler.Default);
        Stage = null;
    }

    private bool CanChangePassword => !IsBusy && CurrentPassword.Length > 0 && NewPassword.Length >= PasswordRule.Shortest && NewPassword == RepeatPassword;

    [RelayCommand(CanExecute = nameof(CanChangePassword))]
    private Task ChangePasswordAsync() => Work(async () =>
    {
        var password = NewPassword;
        await account.ChangePasswordAsync(CurrentPassword, password);
        (CurrentPassword, NewPassword, RepeatPassword) = ("", "", "");
        // The old one would be refused at the next automatic sign-in.
        auth.UpdateSavedPassword(password);
        notices.Show("Your password is changed.", NoticeKind.Success);
    });

    private bool Idle => !IsBusy;
    private bool IdleAndOn => !IsBusy && Overview is { Enabled: true };

    [RelayCommand(CanExecute = nameof(Idle))] private Task EnableAsync() => StartPhoneAsync("Turn on two-step verification");
    [RelayCommand(CanExecute = nameof(IdleAndOn))] private Task ChangePhoneAsync() => StartPhoneAsync("Move to another phone");
    [RelayCommand(CanExecute = nameof(IdleAndOn))] private Task DisableAsync() => StartAsync("disable", "Turn off two-step verification", null);
    [RelayCommand(CanExecute = nameof(IdleAndOn))] private Task NewCodesAsync() => StartAsync("recovery", "Make new recovery codes", null);

    private async Task StartPhoneAsync(string title)
    {
        var phone = await dialogs.AskTextAsync(title, "Mobile number, with country code", "+", "Next",
            p => p.Count(char.IsDigit) < 8 || !p.TrimStart().StartsWith('+') ? "Enter the number with its country code, like +31 6 12345678." : null);
        if (phone is not null) await StartAsync("phone", title, phone);
    }

    private async Task StartAsync(string action, string title, string? phone)
    {
        if (await dialogs.AskPasswordAsync(title, "Enter your password to continue.", "Continue") is not { } password) return;
        RecoveryCodes = "";
        await Work(async () => Take(await account.StartAsync(action, password, phone, useRecoveryCode: false)));
    }

    private void Take(TwoFactorStage stage)
    {
        Code = "";
        Stage = stage;
        Problem = stage.Error?.Message;
        if (!stage.Done) return;
        Stage = null;
        if (stage.RecoveryCodes is { Count: > 0 } codes) RecoveryCodes = string.Join(Environment.NewLine, codes);
        notices.Show(stage.Action switch { "disable" => "Two-step verification is off.", "recovery" => "Your old recovery codes no longer work.", _ => "Two-step verification is on." }, NoticeKind.Success);
        _ = LoadAsync(quiet: true);
    }

    private bool CanConfirm => !IsBusy && Code.Trim().Length >= 4;
    [RelayCommand(CanExecute = nameof(CanConfirm))]
    private Task ConfirmAsync() => Work(async () =>
    {
        // Longer than a text message code: one of the recovery codes, which prove the current phone.
        var recovery = Stage is { RecoveryAllowed: true } s && Code.Trim().Length > s.CodeLength;
        Take(await account.ConfirmAsync(Code, recovery));
    });
    [RelayCommand] private Task ResendAsync() => Work(async () => Take(await account.ResendAsync()));
    [RelayCommand] private Task CancelStageAsync() => Work(async () => { Stage = null; await account.CancelAsync(); });

    private async Task Work(Func<Task> work)
    {
        if (IsBusy) return;
        (IsBusy, Problem) = (true, null);
        try { await work(); }
        catch (ApiException e) { Problem = e.AttemptsLeft is { } n ? $"{e.Message} {Format.Count(n, "attempt")} left." : e.Message; if (e.Code is "TWO_FACTOR_EXPIRED" or "TWO_FACTOR_LOCKED") Stage = null; }
        catch (CloudHubException e) { Problem = e.Message; }
        finally { IsBusy = false; }
    }
}
