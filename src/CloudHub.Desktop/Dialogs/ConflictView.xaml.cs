using CloudHub.Core.Helpers;
using CloudHub.Core.Services;
using CloudHub.Core.Services.Transfers;
using Microsoft.UI.Xaml.Controls;

namespace CloudHub.Desktop.Dialogs;

/// <summary>What to do about a file that is already on the server.</summary>
public sealed partial class ConflictView : UserControl
{
    private readonly ConflictQuestion _question;

    public ConflictView(ConflictQuestion question)
    {
        _question = question;
        InitializeComponent();
        Replace.IsEnabled = question.CanReplace;
        if (!question.CanReplace) Replace.Content = "Replace the one on the server (this server doesn't allow it)";
    }

    public string Intro => $"“{_question.Name}” already exists in {(_question.Folder == "/" ? "Files" : _question.Folder)}.";
    public string Mine => $"{Format.Bytes(_question.LocalSize)}{Environment.NewLine}{Format.Date(_question.LocalModified)}";
    public string Theirs => $"{Format.Bytes(_question.Existing.Size)}{Environment.NewLine}{Format.Date(_question.Existing.Modified)}";
    public bool HasMore => _question.Remaining > 0;
    public string AllText => $"Do this for the {Format.Count(_question.Remaining, "other file")} that exist too";
    public ConflictAnswer Answer => new(Choice.SelectedIndex switch { 1 => ConflictChoice.Replace, 2 => ConflictChoice.Skip, _ => ConflictChoice.KeepBoth }, ForAll.IsChecked == true);
}
