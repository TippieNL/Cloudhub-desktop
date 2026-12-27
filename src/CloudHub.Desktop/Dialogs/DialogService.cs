using CloudHub.Core.Abstractions;
using CloudHub.Core.Helpers;
using CloudHub.Core.Models;
using CloudHub.Core.Services;
using CloudHub.Core.Services.Transfers;
using CloudHub.Core.ViewModels;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;

namespace CloudHub.Desktop.Dialogs;

/// <summary>Every dialog of the app. A window shows one at a time, so the next waits for the one before.</summary>
internal sealed class DialogService : IDialogs, IAdminDialogs, IConflictPrompt
{
    private readonly SemaphoreSlim _one = new(1, 1);

    private async Task<ContentDialogResult> ShowAsync(ContentDialog dialog)
    {
        await _one.WaitAsync();
        try
        {
            var window = App.Window!;
            // A question that comes up while the window is in the tray would never be seen.
            if (!window.AppWindow.IsVisible) window.BringToFront();
            dialog.XamlRoot = window.Content.XamlRoot;
            dialog.RequestedTheme = window.Theme;
            dialog.Style = (Style)Application.Current.Resources["DefaultContentDialogStyle"];
            return await dialog.ShowAsync();
        }
        finally { _one.Release(); }
    }

    private static TextBlock Words(string text) => new() { Text = text, TextWrapping = TextWrapping.Wrap };

    public async Task<bool> ConfirmAsync(string title, string text, string action, bool destructive = false) => await ShowAsync(new ContentDialog
    {
        Title = title, Content = Words(text), PrimaryButtonText = action, CloseButtonText = action == "OK" ? "" : "Cancel",
        // Enter must not delete anything by accident.
        DefaultButton = destructive ? ContentDialogButton.Close : ContentDialogButton.Primary,
    }) == ContentDialogResult.Primary;

    public async Task<string?> AskTextAsync(string title, string label, string initial, string action, Func<string, string?> problem, bool selectStem = false)
    {
        var box = new TextBox { Header = label, Text = initial, IsSpellCheckEnabled = false, MaxLength = 255 };
        var hint = new TextBlock { Style = (Style)Application.Current.Resources["CaptionTextBlockStyle"], TextWrapping = TextWrapping.Wrap, MinHeight = 32, Margin = new Thickness(0, 4, 0, 0) };
        var dialog = new ContentDialog
        {
            Title = title, Content = new StackPanel { Children = { box, hint }, MinWidth = 360 }, PrimaryButtonText = action, CloseButtonText = "Cancel", DefaultButton = ContentDialogButton.Primary,
        };
        void Check()
        {
            var wrong = box.Text.Length == 0 ? "" : problem(box.Text);
            hint.Text = wrong ?? "";
            dialog.IsPrimaryButtonEnabled = wrong is null;
        }
        box.TextChanged += (_, _) => Check();
        box.Loaded += (_, _) =>
        {
            box.Focus(FocusState.Programmatic);
            var stem = selectStem ? Path.GetFileNameWithoutExtension(initial).Length : 0;
            if (stem > 0) box.Select(0, stem); else if (initial == "+") box.Select(1, 0); else box.SelectAll();
        };
        Check();
        return await ShowAsync(dialog) == ContentDialogResult.Primary ? box.Text : null;
    }

    public async Task<string?> AskPasswordAsync(string title, string text, string action)
    {
        var box = new PasswordBox { Margin = new Thickness(0, 12, 0, 0) };
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(box, "Password");
        var dialog = new ContentDialog
        {
            Title = title, Content = new StackPanel { Children = { Words(text), box } }, PrimaryButtonText = action, CloseButtonText = "Cancel", DefaultButton = ContentDialogButton.Primary, IsPrimaryButtonEnabled = false,
        };
        box.PasswordChanged += (_, _) => dialog.IsPrimaryButtonEnabled = box.Password.Length > 0;
        box.Loaded += (_, _) => box.Focus(FocusState.Programmatic);
        return await ShowAsync(dialog) == ContentDialogResult.Primary ? box.Password : null;
    }

    public async Task ShowFailuresAsync(string title, IReadOnlyList<ItemFailure> failures)
    {
        var rows = new StackPanel { Spacing = 10 };
        foreach (var failure in failures.Take(100))
            rows.Children.Add(new StackPanel
            {
                Children =
                {
                    new TextBlock { Text = failure.Path, TextWrapping = TextWrapping.Wrap, IsTextSelectionEnabled = true },
                    new TextBlock { Text = failure.Message, TextWrapping = TextWrapping.Wrap, Style = (Style)Application.Current.Resources["Quiet"], IsTextSelectionEnabled = true },
                },
            });
        if (failures.Count > 100) rows.Children.Add(Words($"And {failures.Count - 100} more."));
        await ShowAsync(new ContentDialog { Title = title, Content = new ScrollViewer { Content = rows, MaxHeight = 360 }, CloseButtonText = "Close", DefaultButton = ContentDialogButton.Close });
    }

    public async Task<string?> ChooseFolderAsync(string title, string action, string start, IReadOnlyList<string> notThese)
    {
        var view = new FolderPickerView();
        view.ViewModel.NotThese = notThese;
        _ = view.ViewModel.GoAsync(start);
        return await ShowAsync(new ContentDialog { Title = title, Content = view, PrimaryButtonText = action, CloseButtonText = "Cancel" }) == ContentDialogResult.Primary ? view.ViewModel.Path : null;
    }

    public async Task ShareAsync(FileEntry entry)
    {
        var view = new ShareView();
        view.ViewModel.File = entry;
        await ShowAsync(new ContentDialog { Title = $"Share “{entry.Name}”", Content = view, CloseButtonText = "Close" });
    }

    public async Task ShowVersionsAsync(FileEntry entry)
    {
        var view = new VersionsView();
        view.ViewModel.File = entry;
        _ = view.ViewModel.RefreshAsync();
        await ShowAsync(new ContentDialog { Title = $"Versions of “{entry.Name}”", Content = view, CloseButtonText = "Close" });
        view.ViewModel.Leave();
    }

    public Task<ConflictAnswer?> AskAsync(ConflictQuestion question)
    {
        // The upload that asks runs in the background, and there Windows ends the app over the first control that is made.
        var answer = new TaskCompletionSource<ConflictAnswer?>(TaskCreationOptions.RunContinuationsAsynchronously);
        if (!App.Window.DispatcherQueue.TryEnqueue(async () =>
            {
                try { answer.SetResult(await AskConflictAsync(question)); }
                catch (Exception e) { answer.SetException(e); }
            })) answer.SetResult(null);
        return answer.Task;
    }

    private async Task<ConflictAnswer?> AskConflictAsync(ConflictQuestion question)
    {
        var view = new ConflictView(question);
        var dialog = new ContentDialog { Title = "This file is already there", Content = view, PrimaryButtonText = "Continue", CloseButtonText = "Stop the upload", DefaultButton = ContentDialogButton.Primary };
        return await ShowAsync(dialog) == ContentDialogResult.Primary ? view.Answer : null;
    }

    public async Task<NewAccountViewModel?> AskNewAccountAsync()
    {
        var view = new NewAccountView();
        var dialog = new ContentDialog { Title = "New account", Content = view, PrimaryButtonText = "Create", CloseButtonText = "Cancel", DefaultButton = ContentDialogButton.Primary, IsPrimaryButtonEnabled = false };
        view.ViewModel.PropertyChanged += (_, _) => dialog.IsPrimaryButtonEnabled = view.ViewModel.IsReady;
        return await ShowAsync(dialog) == ContentDialogResult.Primary ? view.ViewModel : null;
    }

    public async Task<string?> AskNewPasswordAsync(string username)
    {
        var box = new PasswordBox { Header = $"New password for {username}", PasswordRevealMode = PasswordRevealMode.Peek };
        var hint = new TextBlock { Style = (Style)Application.Current.Resources["Quiet"], TextWrapping = TextWrapping.Wrap, MinHeight = 32, Margin = new Thickness(0, 4, 0, 0), Text = $"At least {PasswordRule.Shortest} characters." };
        var dialog = new ContentDialog { Title = "Set a new password", Content = new StackPanel { Children = { box, hint } }, PrimaryButtonText = "Set password", CloseButtonText = "Cancel", DefaultButton = ContentDialogButton.Primary, IsPrimaryButtonEnabled = false };
        box.PasswordChanged += (_, _) => dialog.IsPrimaryButtonEnabled = box.Password.Length >= PasswordRule.Shortest;
        box.Loaded += (_, _) => box.Focus(FocusState.Programmatic);
        return await ShowAsync(dialog) == ContentDialogResult.Primary ? box.Password : null;
    }

    public async Task<string?> AskRoleAsync(string username, string current)
    {
        var choice = new RadioButtons { Header = $"What {username} may do" };
        foreach (var role in Roles.All) choice.Items.Add($"{AccountRow.RoleName(role)} – {RoleText(role)}");
        choice.SelectedIndex = Math.Max(0, Roles.All.ToList().IndexOf(current));
        return await ShowAsync(new ContentDialog { Title = "Change role", Content = choice, PrimaryButtonText = "Save", CloseButtonText = "Cancel", DefaultButton = ContentDialogButton.Primary }) == ContentDialogResult.Primary
            ? Roles.All[choice.SelectedIndex] : null;
    }

    internal static string RoleText(string role) => role switch
    {
        Roles.Admin => "everything, including users and the security log", Roles.Editor => "add, change, share and delete files", _ => "look at files and download them",
    };
}
