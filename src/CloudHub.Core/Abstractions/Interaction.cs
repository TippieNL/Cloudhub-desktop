using CloudHub.Core.Models;

namespace CloudHub.Core.Abstractions;

/// <summary>Questions to the person. Every one can be answered with "never mind".</summary>
public interface IDialogs
{
    Task<bool> ConfirmAsync(string title, string text, string action, bool destructive = false);
    /// <param name="problem">Says what is wrong with an answer, or null when it will do.</param>
    /// <param name="selectStem">Select the name without its extension, ready to be typed over.</param>
    Task<string?> AskTextAsync(string title, string label, string initial, string action, Func<string, string?> problem, bool selectStem = false);
    Task<string?> AskPasswordAsync(string title, string text, string action);
    Task ShowFailuresAsync(string title, IReadOnlyList<ItemFailure> failures);
    /// <summary>Choose a folder on the server.</summary>
    Task<string?> ChooseFolderAsync(string title, string action, string start, IReadOnlyList<string> notThese);
    Task ShareAsync(FileEntry entry);
    Task ShowVersionsAsync(FileEntry entry);
}

public interface IFilePickers
{
    Task<IReadOnlyList<string>> PickFilesAsync();
    Task<string?> PickFolderAsync();
    Task<string?> PickSaveAsync(string suggestedName);
}

/// <summary>The parts of Windows a view model may use.</summary>
public interface IDesktop
{
    string DownloadsFolder { get; }
    /// <returns>False when another program holds the clipboard.</returns>
    bool SetClipboardText(string text);
    /// <summary>Files copied in Explorer, if any.</summary>
    Task<IReadOnlyList<string>> ClipboardFilesAsync();
    /// <summary>Open a file with the program Windows has for it.</summary>
    void Open(string path);
    void ShowInExplorer(string path);
    bool StartsWithWindows { get; set; }
}

public enum PageKey { Home, Files, Favorites, Recent, Shared, Trash, Storage, Transfers, Users, Security, Account, Settings }

public interface INavigator
{
    void Go(PageKey page);
    /// <summary>Show a folder in the file browser, with one item selected if a name is given.</summary>
    void ShowFolder(string path, string? select = null);
    /// <summary>Open the viewer on one of several files.</summary>
    void View(IReadOnlyList<FileEntry> files, FileEntry current);
}

public enum NoticeKind { Info, Success, Warning, Error }

/// <summary>Short messages inside the window, with at most one thing to do about them.</summary>
public interface INotices
{
    void Show(string message, NoticeKind kind = NoticeKind.Info, string? action = null, Func<Task>? run = null);
}
