using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using CloudHub.Core.Services.Transfers;

namespace CloudHub.Desktop.Platform;

/// <summary>The icon beside the clock: brings the window back, and closes the app for real.</summary>
internal sealed unsafe class TrayIcon : IDisposable
{
    private const uint Message = Native.WmApp + 1;
    private static readonly uint TaskbarCreated = Native.RegisterWindowMessage("TaskbarCreated");
    private readonly nint _window;
    private readonly TransferSummary _summary;
    private readonly GCHandle _self;
    private readonly nint _icon;
    private string _tip = "CloudHub Desktop";
    private bool _visible;

    public event Action? Open;
    public event Action? Exit;
    public event Action? PauseAll;
    public event Action? ResumeAll;

    public TrayIcon(nint window, TransferSummary summary)
    {
        (_window, _summary) = (window, summary);
        _self = GCHandle.Alloc(this);
        var size = Native.GetSystemMetrics(49);
        _icon = Native.LoadImage(0, Path.Combine(AppContext.BaseDirectory, "Assets", "CloudHub.ico"), 1, size, size, 0x10);
        Native.SetWindowSubclass(window, &Procedure, 1, GCHandle.ToIntPtr(_self));
        summary.PropertyChanged += (_, _) => UpdateTip();
    }

    public bool IsVisible
    {
        get => _visible;
        set
        {
            if (value == _visible) return;
            _visible = value ? Send(Native.NimAdd) : !Send(Native.NimDelete) && false;
            if (value) Send(Native.NimSetVersion);
        }
    }

    private void UpdateTip()
    {
        var tip = _summary.IsBusy ? $"CloudHub Desktop\n{_summary.Text}" : "CloudHub Desktop";
        if (tip == _tip) return;
        _tip = tip;
        if (_visible) Send(Native.NimModify);
    }

    private bool Send(uint message)
    {
        var data = new Native.NotifyIconData
        {
            Size = (uint)sizeof(Native.NotifyIconData), Window = _window, Id = 1, CallbackMessage = Message, Icon = _icon,
            Flags = Native.NifMessage | Native.NifIcon | Native.NifTip | Native.NifShowTip, Version = 4,
        };
        var tip = _tip.AsSpan(0, Math.Min(_tip.Length, 127));
        tip.CopyTo(new Span<char>(data.Tip, 128));
        return Native.NotifyIcon(message, data);
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
    private static nint Procedure(nint window, uint message, nint w, nint l, nuint id, nint data)
    {
        // Nothing may escape into Windows' own code.
        try
        {
            if (GCHandle.FromIntPtr(data).Target is TrayIcon tray)
            {
                if (message == Message) tray.OnClick((uint)(l & 0xFFFF));
                // Explorer started again and forgot every icon.
                else if (message == TaskbarCreated && tray._visible) { tray._visible = false; tray.IsVisible = true; }
            }
        }
        catch (Exception e) { App.Report(e); }
        return Native.DefSubclassProc(window, message, w, l);
    }

    private void OnClick(uint what)
    {
        if (what is Native.NinSelect or Native.NinKeySelect) Open?.Invoke();
        if (what != Native.WmContextMenu) return;
        var menu = Native.CreatePopupMenu();
        Native.AppendMenu(menu, 0, 1, "Open CloudHub Desktop");
        if (_summary.IsBusy) Native.AppendMenu(menu, 0, 2, "Pause all transfers");
        else if (_summary.Paused > 0) Native.AppendMenu(menu, 0, 3, "Resume all transfers");
        Native.AppendMenu(menu, 0x800, 0, null);
        Native.AppendMenu(menu, 0, 4, "Exit");
        Native.GetCursorPos(out var at);
        // Without these two the menu stays open when somebody clicks elsewhere.
        Native.SetForegroundWindow(_window);
        var chosen = Native.TrackPopupMenuEx(menu, 0x100 | 0x2, at.X, at.Y, _window, 0);
        Native.PostMessage(_window, Native.WmNull, 0, 0);
        Native.DestroyMenu(menu);
        (chosen switch { 1 => Open, 2 => PauseAll, 3 => ResumeAll, 4 => Exit, _ => null })?.Invoke();
    }

    public void Dispose()
    {
        IsVisible = false;
        Native.RemoveWindowSubclass(_window, &Procedure, 1);
        Native.DestroyIcon(_icon);
        if (_self.IsAllocated) _self.Free();
    }
}
