using Microsoft.UI.Dispatching;

namespace CloudHub.Desktop;

internal static class QueueExtensions
{
    /// <summary>
    /// Do this on the thread of the window. A fault in it is written down like any other: thrown out of the queue it would
    /// end the app at once, without <see cref="Microsoft.UI.Xaml.Application.UnhandledException"/> ever hearing of it.
    /// </summary>
    public static bool Run(this DispatcherQueue queue, Action action, DispatcherQueuePriority priority = DispatcherQueuePriority.Normal) => queue.TryEnqueue(priority, () =>
    {
        try { action(); }
        catch (Exception e) { App.Report(e); }
    });
}
