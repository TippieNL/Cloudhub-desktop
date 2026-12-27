using CloudHub.Core.Abstractions;
using Microsoft.UI;
using Microsoft.Windows.Storage.Pickers;

namespace CloudHub.Desktop.Platform;

/// <summary>The file dialogs of Windows.</summary>
internal sealed class FilePickers : IFilePickers
{
    private static WindowId Owner => App.Window!.AppWindow.Id;

    public async Task<IReadOnlyList<string>> PickFilesAsync()
    {
        var picker = new FileOpenPicker(Owner) { CommitButtonText = "Upload", FileTypeFilter = { "*" } };
        return [.. (await picker.PickMultipleFilesAsync()).Select(f => f.Path)];
    }

    public async Task<string?> PickFolderAsync() => (await new FolderPicker(Owner).PickSingleFolderAsync())?.Path;

    public async Task<string?> PickSaveAsync(string suggestedName)
    {
        var extension = Path.GetExtension(suggestedName);
        var picker = new FileSavePicker(Owner) { SuggestedFileName = Path.GetFileNameWithoutExtension(suggestedName), SuggestedStartLocation = PickerLocationId.Downloads };
        if (extension.Length > 0)
        {
            picker.DefaultFileExtension = extension;
            picker.FileTypeChoices.Add($"{extension[1..].ToUpperInvariant()} file", [extension]);
        }
        return (await picker.PickSaveFileAsync())?.Path;
    }
}
