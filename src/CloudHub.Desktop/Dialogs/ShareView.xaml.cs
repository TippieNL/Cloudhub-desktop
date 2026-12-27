using CloudHub.Core.ViewModels;
using Microsoft.UI.Xaml.Controls;

namespace CloudHub.Desktop.Dialogs;

public sealed partial class ShareView : UserControl
{
    public ShareView() => InitializeComponent();
    public ShareViewModel ViewModel { get; } = App.Get<ShareViewModel>();
}
