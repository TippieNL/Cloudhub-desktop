using CloudHub.Core.Services;
using CloudHub.Core.ViewModels;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Windows.System;

namespace CloudHub.Desktop.Views;

public sealed partial class SignInView : UserControl
{
    public SignInView()
    {
        ViewModel = App.Get<SignInViewModel>();
        InitializeComponent();
        ViewModel.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(SignInViewModel.NeedsCode)) DispatcherQueue.TryEnqueue(FocusFirst);
            // The box is off while signing in, which takes the focus away.
            if (e.PropertyName == nameof(SignInViewModel.IsBusy) && !ViewModel.IsBusy) DispatcherQueue.TryEnqueue(FocusFirst);
        };
    }

    public SignInViewModel ViewModel { get; }

    /// <summary>Put the cursor in the first box that still needs something.</summary>
    public void FocusFirst()
    {
        if (Visibility != Visibility.Visible) return;
        Control box = ViewModel.NeedsCode ? CodeBox : ViewModel.Address.Length == 0 ? AddressBox : ViewModel.Username.Length == 0 ? UsernameBox : PasswordBox;
        box.Focus(FocusState.Programmatic);
    }

    private void OnFormKey(object sender, KeyRoutedEventArgs e) => Enter(e, ViewModel.SignInCommand);
    private void OnCodeKey(object sender, KeyRoutedEventArgs e) => Enter(e, ViewModel.VerifyCommand);

    private static void Enter(KeyRoutedEventArgs e, System.Windows.Input.ICommand command)
    {
        if (e.Key != VirtualKey.Enter || !command.CanExecute(null)) return;
        e.Handled = true;
        command.Execute(null);
    }

    private void OnServerClick(object sender, ItemClickEventArgs e) => ViewModel.OpenCommand.Execute(e.ClickedItem);
    private void OnForgetClick(object sender, RoutedEventArgs e) { if (((FrameworkElement)sender).DataContext is ServerProfile p) ViewModel.ForgetCommand.Execute(p); }
}
