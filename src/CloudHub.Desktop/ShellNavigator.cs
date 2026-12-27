using CloudHub.Core.Abstractions;
using CloudHub.Core.Models;

namespace CloudHub.Desktop;

/// <summary>Hands what view models want to show to the window.</summary>
internal sealed class ShellNavigator(IUiDispatcher ui) : INavigator, INotices
{
    public void Go(PageKey page) => App.Window?.ShowPage(page);
    public void ShowFolder(string path, string? select = null) => App.Window?.ShowFolder(path, select);
    public void View(IReadOnlyList<FileEntry> files, FileEntry current) => App.Window?.ShowViewer(files, current);
    public void Show(string message, NoticeKind kind = NoticeKind.Info, string? action = null, Func<Task>? run = null) => ui.Post(() => App.Window?.ShowNotice(message, kind, action, run));
}
