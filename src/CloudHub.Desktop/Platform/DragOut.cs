using System.Buffers.Binary;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.Marshalling;
using System.Text;
using CloudHub.Core.Helpers;
using CloudHub.Core.Models;
using CloudHub.Core.Services;
using CloudHub.Core.Services.Transfers;
using Microsoft.UI.Dispatching;

namespace CloudHub.Desktop.Platform;

/// <summary>
/// Files dragged out of the window, into Explorer or any other program. They are offered as "virtual files": a list
/// of names and sizes, and a stream for each that is only read once it was dropped. Nothing is downloaded for a drag
/// that ends nowhere, and nothing passes through a temporary folder.
///
/// WinUI has no way to offer such files, so this uses the drag and drop of Windows underneath it. The object that
/// hands out the files lives outside the window's thread, or the window would hang while Explorer copies.
/// </summary>
internal static class DragOut
{
    /// <summary>Marks a drag as coming from this window, so that the files are moved and not uploaded.</summary>
    public const string RowsFormat = "CloudHubDesktop.Paths";
    private const uint Copy = 1, Move = 2;
    private static readonly Guid DataObjectId = new("0000010E-0000-0000-C000-000000000046"), AsyncId = new("3D8B0590-F691-11D2-8EA9-006097DF5BD4");
    private static readonly StrategyBasedComWrappers Wrappers = new();

    /// <summary>The paths of the drag that is going on, or of the last one.</summary>
    public static IReadOnlyList<string> Current { get; private set; } = [];

    /// <summary>
    /// Only files, not folders: a folder would have to be listed to the bottom before the drag could begin. And only
    /// with a mouse, because Windows watches the mouse button to see when the drag ends.
    /// </summary>
    public static bool CanLeave(IReadOnlyList<FileEntry> entries) => entries.Count > 0 && entries.All(e => !e.IsDirectory) && Native.GetAsyncKeyState(1) < 0;

    public static async Task RunAsync(IReadOnlyList<FileEntry> entries)
    {
        Current = [.. entries.Select(e => e.Path)];
        var api = App.Get<IApiService>();
        var window = Native.GetCurrentThreadId();
        // EXPERIMENT
        var file = Path.Combine(App.Paths.DataFolder, "dragmode.txt");
        var mode = File.Exists(file) ? File.ReadAllText(file).Trim() : "thread";
        var (parcel, thread) = await Task.Run(() => (Wrap(new VirtualFiles(api, entries)), OwnThread.Value));
        if (mode.StartsWith("thread")) thread.TryEnqueue(() => Drag(window, parcel, mode));
        else Drag(0, parcel, mode);
    }

    private static readonly Lazy<DispatcherQueue> OwnThread = new(() =>
    {
        var ready = new TaskCompletionSource<DispatcherQueue>();
        var thread = new Thread(() =>
        {
            Native.OleInitialize(0);
            var queue = DispatcherQueueController.CreateOnCurrentThread().DispatcherQueue;
            ready.SetResult(queue);
            queue.RunEventLoop();
        }) { IsBackground = true, Name = "Drag and drop" };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        return ready.Task.Result;
    });

    private static void Log(string text) { lock (Wrappers) File.AppendAllText(Path.Combine(App.Paths.DataFolder, "drag.log"), $"{DateTime.Now:HH:mm:ss.fff} {text}\n"); }

    private static unsafe void Feed(uint thread, bool post, CancellationToken done)
    {
        nint last = -1;
        var name = stackalloc char[100];
        while (!done.IsCancellationRequested)
        {
            Thread.Sleep(15);
            var info = new Native.GuiThread { Size = Marshal.SizeOf<Native.GuiThread>() };
            if (!Native.GetGUIThreadInfo(thread, ref info)) continue;
            if (info.Capture != last)
            {
                var n = info.Capture == 0 ? 0 : Native.GetClassName(info.Capture, name, 100);
                Log($"  capture {info.Capture:X} {new string(name, 0, n)} button {Native.GetAsyncKeyState(1) < 0}");
                last = info.Capture;
            }
            if (info.Capture == 0 || !post) continue;
            Native.GetCursorPos(out var at);
            Native.ScreenToClient(info.Capture, ref at);
            var down = Native.GetAsyncKeyState(1) < 0;
            Native.PostMessage(info.Capture, down ? 0x200u : 0x202u, down ? 1 : 0, (at.Y << 16) | (at.X & 0xFFFF));
        }
    }

    /// <summary>On a thread outside the window's, so that calls to the object arrive on such threads as well.</summary>
    private static nint Wrap(VirtualFiles files)
    {
        var unknown = Wrappers.GetOrCreateComInterfaceForObject(files, CreateComInterfaceFlags.None);
        try
        {
            Marshal.ThrowExceptionForHR(Native.CoMarshalInterThreadInterfaceInStream(DataObjectId, unknown, out var parcel));
            return parcel;
        }
        finally { Marshal.Release(unknown); }
    }

    /// <summary>Returns when the button is let go. The window keeps working in the meantime.</summary>
    private static unsafe void Drag(uint window, nint parcel, string mode)
    {
        var mine = Native.GetCurrentThreadId();
        using var over = new CancellationTokenSource();
        Log($"{mode}: starts, button {Native.GetAsyncKeyState(1) < 0}");
        if (window != 0) Log($"  attached {Native.AttachThreadInput(mine, window, true)}");
        var feed = Task.Run(() => Feed(mine, mode.EndsWith("post"), over.Token));
        Marshal.ThrowExceptionForHR(Native.CoGetInterfaceAndReleaseStream(parcel, DataObjectId, out var files));
        nint whole = 0;
        try
        {
            // The shell's own object around it brings the picture beside the pointer.
            Marshal.ThrowExceptionForHR(Native.SHCreateDataObject(0, 0, 0, files, DataObjectId, out whole));
            // Explorer copies in the background instead of holding both windows until it is done.
            if (Marshal.QueryInterface(whole, AsyncId, out var async) >= 0)
            {
                ((delegate* unmanaged[Stdcall]<nint, int, int>)(*(nint**)async)[3])(async, 1);
                Marshal.Release(async);
            }
            var hr = Native.SHDoDragDrop(0, whole, 0, Copy | Move, out var effect);
            Log($"  ends with {hr:X8}, effect {effect}, button {Native.GetAsyncKeyState(1) < 0}");
        }
        finally
        {
            over.Cancel();
            if (window != 0) Native.AttachThreadInput(mine, window, false);
            if (whole != 0) Marshal.Release(whole);
            Marshal.Release(files);
        }
    }

    internal static nint StreamFor(IApiService api, FileEntry entry)
    {
        var unknown = Wrappers.GetOrCreateComInterfaceForObject(new RemoteStream(new DownloadReader(api, entry), entry), CreateComInterfaceFlags.None);
        try { return Marshal.QueryInterface(unknown, new Guid("0000000C-0000-0000-C000-000000000046"), out var stream) >= 0 ? stream : 0; }
        finally { Marshal.Release(unknown); }
    }
}

[StructLayout(LayoutKind.Sequential)] internal struct FormatEtc { public ushort Format; public nint Device; public uint Aspect; public int Index; public uint Medium; }
[StructLayout(LayoutKind.Sequential)] internal struct StorageMedium { public uint Medium; public nint Handle; public nint Release; }
[StructLayout(LayoutKind.Sequential)] internal struct StreamStat { public nint Name; public uint Type; public ulong Size; public long Modified, Created, Accessed; public uint Mode, Locks; public Guid Class; public uint State, Reserved; }

/// <summary>IDataObject</summary>
[GeneratedComInterface, Guid("0000010E-0000-0000-C000-000000000046")]
internal unsafe partial interface IOleDataObject
{
    [PreserveSig] int GetData(FormatEtc* format, StorageMedium* medium);
    [PreserveSig] int GetDataHere(FormatEtc* format, StorageMedium* medium);
    [PreserveSig] int QueryGetData(FormatEtc* format);
    [PreserveSig] int GetCanonicalFormatEtc(FormatEtc* format, FormatEtc* result);
    [PreserveSig] int SetData(FormatEtc* format, StorageMedium* medium, int release);
    [PreserveSig] int EnumFormatEtc(uint direction, nint* enumerator);
    [PreserveSig] int DAdvise(FormatEtc* format, uint flags, nint sink, uint* connection);
    [PreserveSig] int DUnadvise(uint connection);
    [PreserveSig] int EnumDAdvise(nint* enumerator);
}

/// <summary>IStream, with what it inherits written out.</summary>
[GeneratedComInterface, Guid("0000000C-0000-0000-C000-000000000046")]
internal unsafe partial interface IOleStream
{
    [PreserveSig] int Read(byte* into, uint count, uint* read);
    [PreserveSig] int Write(byte* from, uint count, uint* written);
    [PreserveSig] int Seek(long offset, uint origin, ulong* position);
    [PreserveSig] int SetSize(ulong size);
    [PreserveSig] int CopyTo(nint stream, ulong count, ulong* read, ulong* written);
    [PreserveSig] int Commit(uint flags);
    [PreserveSig] int Revert();
    [PreserveSig] int LockRegion(ulong offset, ulong count, uint type);
    [PreserveSig] int UnlockRegion(ulong offset, ulong count, uint type);
    [PreserveSig] int Stat(StreamStat* stat, uint flags);
    [PreserveSig] int Clone(nint* stream);
}

[GeneratedComClass]
internal sealed unsafe partial class VirtualFiles(IApiService api, IReadOnlyList<FileEntry> entries) : IOleDataObject
{
    private const int Ok = 0, NotImplemented = unchecked((int)0x80004001), WrongFormat = unchecked((int)0x80040064), WrongIndex = unchecked((int)0x80040068), NoMemory = unchecked((int)0x8007000E), NoAdvice = unchecked((int)0x80040003);
    private const uint InMemory = 1, InStream = 4;
    private static readonly ushort Names = Format("FileGroupDescriptorW"), Contents = Format("FileContents"), Preferred = Format("Preferred DropEffect"), Rows = Format(DragOut.RowsFormat);
    private static ushort Format(string name) => (ushort)Native.RegisterClipboardFormat(name);

    public int QueryGetData(FormatEtc* format) =>
        (format->Format == Names || format->Format == Preferred || format->Format == Rows) && (format->Medium & InMemory) != 0
        || format->Format == Contents && (format->Medium & InStream) != 0 ? Ok : WrongFormat;

    public int GetData(FormatEtc* format, StorageMedium* medium)
    {
        *medium = default;
        if (QueryGetData(format) is not Ok and var refused) return refused;
        if (format->Format == Contents)
        {
            // Some programs ask for the only file without a number.
            var index = format->Index == -1 && entries.Count == 1 ? 0 : format->Index;
            if (index < 0 || index >= entries.Count) return WrongIndex;
            (medium->Medium, medium->Handle) = (InStream, DragOut.StreamFor(api, entries[index]));
            return medium->Handle != 0 ? Ok : NoMemory;
        }
        var data = format->Format == Names ? Describe() : format->Format == Preferred ? [1, 0, 0, 0] : Encoding.UTF8.GetBytes(string.Join('\n', entries.Select(e => e.Path)) + '\0');
        var memory = Native.GlobalAlloc(2, (nuint)data.Length);
        if (memory == 0) return NoMemory;
        data.CopyTo(new Span<byte>(Native.GlobalLock(memory), data.Length));
        Native.GlobalUnlock(memory);
        (medium->Medium, medium->Handle) = (InMemory, memory);
        return Ok;
    }

    /// <summary>FILEGROUPDESCRIPTORW: a count, and 592 bytes about each file.</summary>
    private byte[] Describe()
    {
        const int each = 592;
        var data = new byte[4 + entries.Count * each];
        BinaryPrimitives.WriteInt32LittleEndian(data, entries.Count);
        for (var i = 0; i < entries.Count; i++)
        {
            var entry = entries[i];
            var at = data.AsSpan(4 + i * each, each);
            // Its size and date are given, show progress, and the name is in Unicode.
            BinaryPrimitives.WriteUInt32LittleEndian(at, 0x80004060 & (entry.Modified == default ? ~0x20u : ~0u));
            if (entry.Modified != default) BinaryPrimitives.WriteInt64LittleEndian(at[56..], entry.Modified.ToFileTime());
            BinaryPrimitives.WriteUInt32LittleEndian(at[64..], (uint)(entry.Size >> 32));
            BinaryPrimitives.WriteUInt32LittleEndian(at[68..], (uint)entry.Size);
            Encoding.Unicode.GetBytes(LocalNames.Safe(entry.Name), at[72..]);
        }
        return data;
    }

    public int EnumFormatEtc(uint direction, nint* enumerator)
    {
        *enumerator = 0;
        if (direction != 1) return NotImplemented;
        var formats = stackalloc FormatEtc[4];
        formats[0] = new FormatEtc { Format = Names, Aspect = 1, Index = -1, Medium = InMemory };
        formats[1] = new FormatEtc { Format = Contents, Aspect = 1, Index = -1, Medium = InStream };
        formats[2] = new FormatEtc { Format = Preferred, Aspect = 1, Index = -1, Medium = InMemory };
        formats[3] = new FormatEtc { Format = Rows, Aspect = 1, Index = -1, Medium = InMemory };
        return Native.SHCreateStdEnumFmtEtc(4, formats, enumerator);
    }

    public int GetDataHere(FormatEtc* format, StorageMedium* medium) => NotImplemented;
    public int GetCanonicalFormatEtc(FormatEtc* format, FormatEtc* result) { *result = *format; result->Device = 0; return 0x00040130; }
    public int SetData(FormatEtc* format, StorageMedium* medium, int release) => NotImplemented;
    public int DAdvise(FormatEtc* format, uint flags, nint sink, uint* connection) => NoAdvice;
    public int DUnadvise(uint connection) => NoAdvice;
    public int EnumDAdvise(nint* enumerator) => NoAdvice;
}

/// <summary>One file, read as the program that got it asks for it.</summary>
[GeneratedComClass]
internal sealed unsafe partial class RemoteStream(DownloadReader reader, FileEntry entry) : IOleStream
{
    private const int Ok = 0, NotImplemented = unchecked((int)0x80004001), Denied = unchecked((int)0x80030005), CantRead = unchecked((int)0x8003001E), Bad = unchecked((int)0x80030001);
    private long _position;

    ~RemoteStream() => reader.Dispose();

    public int Read(byte* into, uint count, uint* read)
    {
        if (read != null) *read = 0;
        try
        {
            var data = new byte[(int)Math.Min(count, 4u << 20)];
            var have = 0;
            // Filled completely: Explorer takes a short read for the end of the file.
            while (have < data.Length)
            {
                var n = reader.ReadAsync(_position, data.AsMemory(have)).GetAwaiter().GetResult();
                if (n == 0) break;
                have += n;
                _position += n;
            }
            data.AsSpan(0, have).CopyTo(new Span<byte>(into, have));
            if (read != null) *read = (uint)have;
            return have == count ? Ok : 1;
        }
        // Explorer tells the person that the file could not be read, and offers to try again.
        catch (Exception e) { App.Report(e); return CantRead; }
    }

    public int Seek(long offset, uint origin, ulong* position)
    {
        var to = origin switch { 0 => offset, 1 => _position + offset, 2 => entry.Size + offset, _ => -1 };
        if (to < 0) return Bad;
        _position = to;
        if (position != null) *position = (ulong)to;
        return Ok;
    }

    public int Stat(StreamStat* stat, uint flags)
    {
        *stat = new StreamStat { Type = 2, Size = (ulong)entry.Size, Modified = entry.Modified == default ? 0 : entry.Modified.ToFileTime() };
        if ((flags & 1) == 0) stat->Name = Marshal.StringToCoTaskMemUni(LocalNames.Safe(entry.Name));
        return Ok;
    }

    public int Write(byte* from, uint count, uint* written) => Denied;
    public int SetSize(ulong size) => Denied;
    public int CopyTo(nint stream, ulong count, ulong* read, ulong* written) => NotImplemented;
    public int Commit(uint flags) => Ok;
    public int Revert() => Ok;
    public int LockRegion(ulong offset, ulong count, uint type) => NotImplemented;
    public int UnlockRegion(ulong offset, ulong count, uint type) => NotImplemented;
    public int Clone(nint* stream) { *stream = 0; return NotImplemented; }
}
