using CloudHub.Core.ViewModels;
using Microsoft.UI.Xaml.Controls;

namespace CloudHub.Desktop.Dialogs;

public sealed partial class FolderPickerView : UserControl
{
    public FolderPickerView() => InitializeComponent();
    public FolderPickerViewModel ViewModel { get; } = App.Get<FolderPickerViewModel>();
    private void OnFolderClick(object sender, ItemClickEventArgs e) => ViewModel.OpenCommand.Execute(e.ClickedItem);
}
