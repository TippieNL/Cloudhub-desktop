using System.Runtime.InteropServices;
using CloudHub.Core.Helpers;
using CloudHub.Core.Services;
using CloudHub.Core.Services.Transfers;
using Microsoft.Win32;
using Windows.Data.Xml.Dom;
using Windows.UI.Notifications;

namespace CloudHub.Desktop.Platform;

public interface INotificationService
{
    /// <summary>The person clicked a notification. Holds the file or folder it was about, if it named one. Not on the UI thread.</summary>
    event Action<string?>? Clicked;
    void Show(string title, string text, string? about = null);
}

/// <summary>
/// Windows notifications for transfers that finished while the person was looking at something else.
/// Uses the toast API that every supported Windows has, with this app's id registered for the current user.
/// </summary>
internal sealed class NotificationService : INotificationService
{
    public const string AppId = "TippieNL.CloudHubDesktop";
    private ToastNotifier? _notifier;
    /// <summary>Kept so that a click still finds its handler.</summary>
    private readonly Queue<ToastNotification> _shown = new();

    public NotificationService(ISettingsService settings, ITransferManager transfers, Func<bool> isInFront)
    {
        transfers.BatchFinished += batch =>
        {
            // Somebody who is watching has seen it already. Failures are worth saying either way.
            if (!settings.Current.Notifications || (isInFront() && batch.Failed == 0)) return;
            var (title, text) = Describe(batch);
            Show(title, text, batch.Failed == 0 && batch.Downloaded > 0 ? batch.LastPath : null);
        };
    }

    public event Action<string?>? Clicked;

    internal static (string Title, string Text) Describe(BatchResult batch)
    {
        var done = batch.Uploaded + batch.Downloaded;
        if (done == 0) return ("Transfer failed", $"{Format.Count(batch.Failed, "file")} could not be transferred. Open CloudHub Desktop to see why.");
        var verb = batch.Downloaded == 0 ? "uploaded" : batch.Uploaded == 0 ? "downloaded" : "transferred";
        var what = done == 1 ? batch.LastName ?? "1 file" : Format.Count(done, "file");
        return batch.Failed == 0 ? ($"{(verb == "uploaded" ? "Upload" : verb == "downloaded" ? "Download" : "Transfer")} finished", $"{what} {verb}.")
            : ("Transfers finished with problems", $"{what} {verb}, {batch.Failed} failed.");
    }

    public void Show(string title, string text, string? about = null)
    {
        try
        {
            if (_notifier is null)
            {
                using var key = Registry.CurrentUser.CreateSubKey($@"Software\Classes\AppUserModelId\{AppId}");
                key.SetValue("DisplayName", "CloudHub Desktop");
                key.SetValue("IconUri", Path.Combine(AppContext.BaseDirectory, "Assets", "CloudHub.png"));
                _notifier = ToastNotificationManager.CreateToastNotifier(AppId);
            }
            var xml = new XmlDocument();
            xml.LoadXml("<toast><visual><binding template='ToastGeneric'><text/><text/></binding></visual></toast>");
            var lines = xml.GetElementsByTagName("text");
            lines[0].InnerText = title;
            lines[1].InnerText = text;
            var toast = new ToastNotification(xml);
            toast.Activated += (_, _) => Clicked?.Invoke(about);
            _shown.Enqueue(toast);
            while (_shown.Count > 5) _shown.Dequeue();
            _notifier.Show(toast);
        }
        // Switched off by policy, or no notification platform at all. The transfer list shows the same.
        catch (Exception e) when (e is COMException or UnauthorizedAccessException) { }
    }
}
