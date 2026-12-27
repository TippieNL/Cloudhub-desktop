using System.Runtime.InteropServices;

namespace CloudHub.Desktop.Platform;

/// <summary>The few Windows functions that have no managed counterpart.</summary>
internal static unsafe partial class Native
{
    [LibraryImport("user32", EntryPoint = "MessageBoxW", StringMarshalling = StringMarshalling.Utf16)]
    public static partial int MessageBox(nint owner, string text, string title, uint kind);
    public const uint MessageBoxError = 0x10;

    // Credential Manager
    [StructLayout(LayoutKind.Sequential)]
    public struct Credential
    {
        public uint Flags, Type;
        public char* TargetName, Comment;
        public long LastWritten;
        public uint BlobSize;
        public byte* Blob;
        public uint Persist, AttributeCount;
        public nint Attributes;
        public char* TargetAlias, UserName;
    }
    public const uint CredTypeGeneric = 1, CredPersistLocalMachine = 2;
    [LibraryImport("advapi32", EntryPoint = "CredReadW", StringMarshalling = StringMarshalling.Utf16, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static partial bool CredRead(string target, uint type, uint flags, out Credential* credential);
    [LibraryImport("advapi32", EntryPoint = "CredWriteW", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static partial bool CredWrite(in Credential credential, uint flags);
    [LibraryImport("advapi32", EntryPoint = "CredDeleteW", StringMarshalling = StringMarshalling.Utf16, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static partial bool CredDelete(string target, uint type, uint flags);
    [LibraryImport("advapi32", EntryPoint = "CredEnumerateW", StringMarshalling = StringMarshalling.Utf16, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static partial bool CredEnumerate(string filter, uint flags, out uint count, out Credential** credentials);
    [LibraryImport("advapi32")] public static partial void CredFree(void* buffer);

    // Known folders
    [LibraryImport("shell32")] public static partial int SHGetKnownFolderPath(in Guid folder, uint flags, nint token, out char* path);

    // Tray icon and window messages
    [StructLayout(LayoutKind.Sequential)]
    public struct NotifyIconData
    {
        public uint Size;
        public nint Window;
        public uint Id, Flags, CallbackMessage;
        public nint Icon;
        public fixed char Tip[128];
        public uint State, StateMask;
        public fixed char Info[256];
        public uint Version;
        public fixed char InfoTitle[64];
        public uint InfoFlags;
        public Guid Item;
        public nint BalloonIcon;
    }
    public const uint NimAdd = 0, NimModify = 1, NimDelete = 2, NimSetVersion = 4;
    public const uint NifMessage = 1, NifIcon = 2, NifTip = 4, NifShowTip = 0x80;
    public const uint WmDestroy = 2, WmContextMenu = 0x7B, WmLeftButtonUp = 0x202, NinSelect = 0x400, NinKeySelect = 0x401, WmApp = 0x8000, WmNull = 0;
    [LibraryImport("shell32", EntryPoint = "Shell_NotifyIconW")]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static partial bool NotifyIcon(uint message, in NotifyIconData data);
    [LibraryImport("user32", EntryPoint = "RegisterWindowMessageW", StringMarshalling = StringMarshalling.Utf16)]
    public static partial uint RegisterWindowMessage(string name);
    [LibraryImport("comctl32")]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static partial bool SetWindowSubclass(nint window, delegate* unmanaged[Stdcall]<nint, uint, nint, nint, nuint, nint, nint> procedure, nuint id, nint data);
    [LibraryImport("comctl32")]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static partial bool RemoveWindowSubclass(nint window, delegate* unmanaged[Stdcall]<nint, uint, nint, nint, nuint, nint, nint> procedure, nuint id);
    [LibraryImport("comctl32")] public static partial nint DefSubclassProc(nint window, uint message, nint w, nint l);
    [LibraryImport("user32", EntryPoint = "LoadImageW", StringMarshalling = StringMarshalling.Utf16, SetLastError = true)]
    public static partial nint LoadImage(nint instance, string name, uint type, int width, int height, uint flags);
    [LibraryImport("user32")] [return: MarshalAs(UnmanagedType.Bool)] public static partial bool DestroyIcon(nint icon);
    [LibraryImport("user32")] public static partial int GetSystemMetrics(int index);
    [LibraryImport("user32")] public static partial uint GetDpiForWindow(nint window);
    [LibraryImport("user32")] public static partial nint CreatePopupMenu();
    [LibraryImport("user32", EntryPoint = "AppendMenuW", StringMarshalling = StringMarshalling.Utf16)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static partial bool AppendMenu(nint menu, uint flags, nuint id, string? text);
    [LibraryImport("user32")] public static partial int TrackPopupMenuEx(nint menu, uint flags, int x, int y, nint window, nint parameters);
    [LibraryImport("user32")] [return: MarshalAs(UnmanagedType.Bool)] public static partial bool DestroyMenu(nint menu);
    [LibraryImport("user32")] [return: MarshalAs(UnmanagedType.Bool)] public static partial bool GetCursorPos(out Point point);
    [LibraryImport("user32")] [return: MarshalAs(UnmanagedType.Bool)] public static partial bool SetForegroundWindow(nint window);
    [LibraryImport("user32", EntryPoint = "PostMessageW")] [return: MarshalAs(UnmanagedType.Bool)] public static partial bool PostMessage(nint window, uint message, nint w, nint l);
    [LibraryImport("user32")] public static partial short GetAsyncKeyState(int key);

    // Drag and drop with other programs
    [LibraryImport("user32")] public static partial uint GetWindowThreadProcessId(nint window, nint process);
    [LibraryImport("kernel32")] public static partial uint GetCurrentThreadId();
    [LibraryImport("user32")] [return: MarshalAs(UnmanagedType.Bool)] public static partial bool AttachThreadInput(uint thread, uint to, [MarshalAs(UnmanagedType.Bool)] bool attach);
    // EXPERIMENT
    [StructLayout(LayoutKind.Sequential)] public struct GuiThread { public int Size; public uint Flags; public nint Active, Focus, Capture, MenuOwner, MoveSize, Caret; public int L, T, R, B; }
    [LibraryImport("user32")] [return: MarshalAs(UnmanagedType.Bool)] public static partial bool GetGUIThreadInfo(uint thread, ref GuiThread info);
    [LibraryImport("user32")] [return: MarshalAs(UnmanagedType.Bool)] public static partial bool ScreenToClient(nint window, ref Point point);
    [LibraryImport("user32", EntryPoint = "GetClassNameW")] public static partial int GetClassName(nint window, char* name, int count);
    [LibraryImport("ole32")] public static partial int OleInitialize(nint reserved);
    [LibraryImport("ole32")] public static partial int CoMarshalInterThreadInterfaceInStream(in Guid iid, nint unknown, out nint stream);
    [LibraryImport("ole32")] public static partial int CoGetInterfaceAndReleaseStream(nint stream, in Guid iid, out nint pointer);
    [LibraryImport("shell32")] public static partial int SHCreateDataObject(nint folder, uint count, nint items, nint inner, in Guid iid, out nint dataObject);
    [LibraryImport("shell32")] public static partial int SHDoDragDrop(nint window, nint dataObject, nint dropSource, uint effects, out uint effect);
    [LibraryImport("shell32")] public static partial int SHCreateStdEnumFmtEtc(uint count, void* formats, nint* enumerator);
    [LibraryImport("user32", EntryPoint = "RegisterClipboardFormatW", StringMarshalling = StringMarshalling.Utf16)] public static partial uint RegisterClipboardFormat(string name);
    [LibraryImport("kernel32")] public static partial nint GlobalAlloc(uint flags, nuint bytes);
    [LibraryImport("kernel32")] public static partial void* GlobalLock(nint memory);
    [LibraryImport("kernel32")] [return: MarshalAs(UnmanagedType.Bool)] public static partial bool GlobalUnlock(nint memory);

    [LibraryImport("kernel32")] public static partial uint SetThreadExecutionState(uint state);
    [StructLayout(LayoutKind.Sequential)] public struct Point { public int X, Y; }

    /// <summary>Keep the screen on while a film plays. For the calling thread, until it is told otherwise.</summary>
    public static void KeepScreenOn(bool on) => SetThreadExecutionState(on ? 0x80000003 : 0x80000000);
}

/// <summary>Progress on the taskbar button.</summary>
[System.Runtime.InteropServices.Marshalling.GeneratedComInterface]
[Guid("ea1afb91-9e28-4b86-90e9-9e9f8a5eefaf")]
internal partial interface ITaskbarList3
{
    void HrInit();
    void AddTab(nint window);
    void DeleteTab(nint window);
    void ActivateTab(nint window);
    void SetActiveAlt(nint window);
    void MarkFullscreenWindow(nint window, [MarshalAs(UnmanagedType.Bool)] bool fullscreen);
    void SetProgressValue(nint window, ulong completed, ulong total);
    void SetProgressState(nint window, int state);
}
