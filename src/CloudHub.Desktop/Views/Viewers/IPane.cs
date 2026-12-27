using CloudHub.Core.ViewModels;
using Windows.System;

namespace CloudHub.Desktop.Views.Viewers;

/// <summary>What shows one kind of file inside the viewer.</summary>
internal interface IPane
{
    /// <summary>Show the current file. Reports its own problems through the view model.</summary>
    Task ShowAsync(ViewerViewModel viewer);
    /// <summary>Let go of everything, because another file comes or the viewer closes.</summary>
    void Clear();
    bool HandleKey(VirtualKey key);
}
