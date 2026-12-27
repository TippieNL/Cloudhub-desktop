using CloudHub.Core.Models;
using CloudHub.Core.ViewModels;
using Microsoft.UI.Xaml.Controls;

namespace CloudHub.Desktop.Dialogs;

public sealed partial class NewAccountView : UserControl
{
    public NewAccountView()
    {
        InitializeComponent();
        foreach (var role in Roles.All) Role.Items.Add($"{AccountRow.RoleName(role)} – {DialogService.RoleText(role)}");
        Role.SelectedIndex = 0;
    }

    public NewAccountViewModel ViewModel { get; } = new();
}
