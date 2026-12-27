using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;

namespace CloudHub.Desktop.UiTests;

/// <summary>
/// Starts a program with the rights it has when somebody clicks it. A build machine runs everything as administrator,
/// and WinUI accepts no drag and drop there (github.com/microsoft/microsoft-ui-xaml/issues/7690).
/// </summary>
internal static class OrdinaryRights
{
    private const uint NormalUser = 0x20000;
    private const int IntegrityLevel = 25;

    public static Process Start(string program, params string[] arguments)
    {
        if (!Environment.IsPrivilegedProcess) return Process.Start(new ProcessStartInfo(program, arguments) { UseShellExecute = false })!;
        nint level = 0, token = 0, sid = 0;
        try
        {
            Check(SaferCreateLevel(2, NormalUser, 1, out level, 0));
            Check(SaferComputeTokenFromLevel(level, 0, out token, 0, 0));
            Check(ConvertStringSidToSid("S-1-16-8192", out sid));
            var label = new Label { Sid = sid, Attributes = 0x20 };
            Check(SetTokenInformation(token, IntegrityLevel, ref label, Marshal.SizeOf<Label>() + GetLengthSid(sid)));
            var startup = new Startup { Size = Marshal.SizeOf<Startup>() };
            var line = string.Join(' ', arguments.Prepend(program).Select(a => $"\"{a}\"")).ToCharArray().Append('\0').ToArray();
            Check(CreateProcessAsUser(token, program, line, 0, 0, false, 0, 0, null, ref startup, out var made));
            var process = Process.GetProcessById(made.Id);
            // Taken while it runs; afterwards its exit code could not be asked for.
            _ = process.SafeHandle;
            CloseHandle(made.Process);
            CloseHandle(made.Thread);
            return process;
        }
        finally
        {
            if (sid != 0) LocalFree(sid);
            if (token != 0) CloseHandle(token);
            if (level != 0) SaferCloseLevel(level);
        }
    }

    /// <summary>8192 for ordinary programs, 12288 for those of an administrator. Windows lets nothing be dragged from the first to the second.</summary>
    public static int LevelOf(int processId)
    {
        using var process = Process.GetProcessById(processId);
        Check(OpenProcessToken(process.Handle, 8, out var token));
        var buffer = Marshal.AllocHGlobal(256);
        try
        {
            Check(GetTokenInformation(token, IntegrityLevel, buffer, 256, out _));
            var sid = Marshal.ReadIntPtr(buffer);
            return Marshal.ReadInt32(GetSidSubAuthority(sid, Marshal.ReadByte(GetSidSubAuthorityCount(sid)) - 1));
        }
        finally { Marshal.FreeHGlobal(buffer); CloseHandle(token); }
    }

    private static void Check(bool worked) { if (!worked) throw new Win32Exception(); }

    [StructLayout(LayoutKind.Sequential)] private struct Label { public nint Sid; public uint Attributes; }
    [StructLayout(LayoutKind.Sequential)] private struct Startup { public int Size; public nint Reserved, Desktop, Title; public int X, Y, Width, Height, Columns, Rows, Fill, Flags; public short Show, Extra; public nint More, In, Out, Error; }
    [StructLayout(LayoutKind.Sequential)] private struct Made { public nint Process, Thread; public int Id, ThreadId; }
    [DllImport("advapi32", SetLastError = true)] private static extern bool SaferCreateLevel(uint scope, uint level, uint flags, out nint handle, nint reserved);
    [DllImport("advapi32", SetLastError = true)] private static extern bool SaferComputeTokenFromLevel(nint level, nint from, out nint token, uint flags, nint reserved);
    [DllImport("advapi32", SetLastError = true)] private static extern bool SaferCloseLevel(nint level);
    [DllImport("advapi32", SetLastError = true, CharSet = CharSet.Unicode)] private static extern bool ConvertStringSidToSid(string text, out nint sid);
    [DllImport("advapi32")] private static extern int GetLengthSid(nint sid);
    [DllImport("advapi32")] private static extern nint GetSidSubAuthority(nint sid, int index);
    [DllImport("advapi32")] private static extern nint GetSidSubAuthorityCount(nint sid);
    [DllImport("advapi32", SetLastError = true)] private static extern bool SetTokenInformation(nint token, int what, ref Label label, int size);
    [DllImport("advapi32", SetLastError = true)] private static extern bool GetTokenInformation(nint token, int what, nint into, int size, out int needed);
    [DllImport("advapi32", SetLastError = true)] private static extern bool OpenProcessToken(nint process, uint access, out nint token);
    [DllImport("advapi32", SetLastError = true, CharSet = CharSet.Unicode, EntryPoint = "CreateProcessAsUserW")] private static extern bool CreateProcessAsUser(nint token, string program, [In, Out] char[] line, nint processSecurity, nint threadSecurity, bool inherit, uint flags, nint environment, string? folder, ref Startup startup, out Made made);
    [DllImport("kernel32", SetLastError = true)] private static extern bool CloseHandle(nint handle);
    [DllImport("kernel32")] private static extern nint LocalFree(nint memory);
}
