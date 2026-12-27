using System.ComponentModel;
using System.Diagnostics;
using System.Net.NetworkInformation;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.Marshalling;
using System.Security.Cryptography;
using System.Text;
using CloudHub.Core.Abstractions;
using CloudHub.Core.Services.Transfers;
using Microsoft.UI.Dispatching;
using Microsoft.Win32;
using Windows.ApplicationModel.DataTransfer;
using Windows.Storage;

namespace CloudHub.Desktop.Platform;

/// <summary>Passwords and session cookies in the Windows Credential Manager, where the person can also see and delete them.</summary>
internal sealed unsafe class CredentialStore : ICredentialStore
{
    public string? Read(string key)
    {
        if (!Native.CredRead(key, Native.CredTypeGeneric, 0, out var credential)) return null;
        try { return Encoding.UTF8.GetString(credential->Blob, (int)credential->BlobSize); }
        finally { Native.CredFree(credential); }
    }

    public void Write(string key, string account, string secret)
    {
        var blob = Encoding.UTF8.GetBytes(secret);
        fixed (char* target = key, user = account)
        fixed (byte* bytes = blob)
        {
            var credential = new Native.Credential
            {
                Type = Native.CredTypeGeneric, TargetName = target, UserName = user, Blob = bytes, BlobSize = (uint)blob.Length,
                // This PC only: it does not travel to others along with a domain profile.
                Persist = Native.CredPersistLocalMachine,
            };
            // Without it the person signs in again next time, which is a nuisance but not a failure.
            if (!Native.CredWrite(credential, 0)) App.Report(new Win32Exception(Marshal.GetLastPInvokeError(), "The Credential Manager refused to keep a sign-in."));
        }
        CryptographicOperations.ZeroMemory(blob);
    }

    public void Delete(string key) => Native.CredDelete(key, Native.CredTypeGeneric, 0);

    /// <summary>Everything this app ever kept, of servers that were removed long ago as well.</summary>
    public static void DeleteAll()
    {
        if (!Native.CredEnumerate("CloudHub Desktop/*", 0, out var count, out var all)) return;
        try { for (var i = 0; i < count; i++) Native.CredDelete(new string(all[i]->TargetName), all[i]->Type, 0); }
        finally { Native.CredFree(all); }
    }
}

/// <summary>DPAPI: only this Windows account on this PC can read it back.</summary>
internal sealed class SecretProtector : ISecretProtector
{
    public byte[] Protect(byte[] data) => ProtectedData.Protect(data, null, DataProtectionScope.CurrentUser);
    public byte[] Unprotect(byte[] data) => ProtectedData.Unprotect(data, null, DataProtectionScope.CurrentUser);
}

internal sealed class Connectivity : IConnectivity
{
    public Connectivity()
    {
        // A changed address covers most cases: Wi-Fi back, another network, a VPN that came up.
        NetworkChange.NetworkAddressChanged += (_, _) => { if (IsOnline) CameOnline?.Invoke(); };
    }

    public bool IsOnline => NetworkInterface.GetIsNetworkAvailable();
    public event Action? CameOnline;
}

internal sealed class UiDispatcher(DispatcherQueue queue) : IUiDispatcher
{
    public void Post(Action action) => queue.TryEnqueue(() => action());
}

/// <summary>The clipboard, Explorer, and starting with Windows.</summary>
internal sealed class DesktopShell : IDesktop
{
    private const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run", RunName = "CloudHub Desktop";
    private static readonly Guid Downloads = new("374DE290-123F-4565-9164-39C4925E467B");

    public string DownloadsFolder { get; } = FindDownloads();

    private static unsafe string FindDownloads()
    {
        // Asked of Windows, because people move this folder to another disk.
        var result = Native.SHGetKnownFolderPath(Downloads, 0, 0, out var path);
        try { return result >= 0 ? new string(path) : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads"); }
        finally { Marshal.FreeCoTaskMem((nint)path); }
    }

    public bool SetClipboardText(string text)
    {
        var data = new DataPackage();
        data.SetText(text);
        // Another program may hold it for a moment; clipboard histories do so after every copy.
        for (var attempt = 0; attempt < 5; attempt++)
        {
            try { Clipboard.SetContent(data); Clipboard.Flush(); return true; }
            catch (COMException) { Thread.Sleep(30); }
        }
        return false;
    }

    public async Task<IReadOnlyList<string>> ClipboardFilesAsync()
    {
        try
        {
            var content = Clipboard.GetContent();
            return content.Contains(StandardDataFormats.StorageItems) ? PathsOf(await content.GetStorageItemsAsync()) : [];
        }
        catch (Exception e) when (e is COMException or UnauthorizedAccessException) { return []; }
    }

    public static IReadOnlyList<string> PathsOf(IReadOnlyList<IStorageItem> items) => [.. items.Select(i => i.Path).Where(p => p.Length > 0)];

    public void Open(string path) => Start(new ProcessStartInfo(path) { UseShellExecute = true });
    public void ShowInExplorer(string path) => Start(File.Exists(path) || Directory.Exists(path)
        ? new ProcessStartInfo("explorer.exe") { Arguments = $"/select,\"{path}\"" }
        : new ProcessStartInfo("explorer.exe") { ArgumentList = { Path.GetDirectoryName(path) ?? "" } });

    private static void Start(ProcessStartInfo info)
    {
        try { using var _ = Process.Start(info); }
        catch (Exception e) when (e is Win32Exception or FileNotFoundException)
        {
            // No program for this kind of file: show where it is instead.
            if (info.UseShellExecute && File.Exists(info.FileName)) Start(new ProcessStartInfo("explorer.exe") { Arguments = $"/select,\"{info.FileName}\"" });
        }
    }

    public bool StartsWithWindows
    {
        get { using var key = Registry.CurrentUser.OpenSubKey(RunKey); return key?.GetValue(RunName) is string; }
        set
        {
            using var key = Registry.CurrentUser.CreateSubKey(RunKey);
            if (value) key.SetValue(RunName, $"\"{Environment.ProcessPath}\" {App.BackgroundArgument}");
            else key.DeleteValue(RunName, throwOnMissingValue: false);
        }
    }
}

/// <summary>Shows the progress of all transfers on the taskbar button.</summary>
internal sealed class TaskbarProgress
{
    private static readonly Guid TaskbarListClass = new("56FDF344-FD6D-11d0-958A-006097C9A090"), TaskbarListInterface = new("ea1afb91-9e28-4b86-90e9-9e9f8a5eefaf");
    private const int None = 0, Indeterminate = 1, Normal = 2, Error = 4, Paused = 8;
    private readonly nint _window;
    private readonly ITaskbarList3? _taskbar;
    private (int, ulong) _shown;

    public TaskbarProgress(nint window, TransferSummary summary)
    {
        _window = window;
        try
        {
            Marshal.ThrowExceptionForHR(CoCreateInstance(TaskbarListClass, 0, 1, TaskbarListInterface, out var pointer));
            _taskbar = (ITaskbarList3)new StrategyBasedComWrappers().GetOrCreateObjectForComInstance(pointer, CreateObjectFlags.None);
            Marshal.Release(pointer);
            _taskbar.HrInit();
        }
        catch (Exception e) when (e is COMException or InvalidCastException) { _taskbar = null; App.Report(e); /* no taskbar, as in kiosk mode */ }
        summary.PropertyChanged += (_, _) => Show(summary);
    }

    [DllImport("ole32")] private static extern int CoCreateInstance(in Guid type, nint outer, uint context, in Guid asInterface, out nint result);

    private void Show(TransferSummary s)
    {
        var state = s.IsBusy ? s.HasTrouble ? Paused : s.Bytes == 0 ? Indeterminate : Normal : s.Failed > 0 ? Error : None;
        var now = (state, state == Error ? 100ul : (ulong)s.Percent);
        if (_taskbar is null || now == _shown) return;
        _shown = now;
        try
        {
            _taskbar.SetProgressState(_window, state);
            if (state is Normal or Error or Paused) _taskbar.SetProgressValue(_window, now.Item2, 100);
        }
        catch (COMException) { /* Explorer is restarting */ }
    }
}
