using System.ComponentModel;
using System.Diagnostics;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;
using System.Windows.Automation;

namespace CloudHub.Desktop.UiTests;

/// <summary>Something that should be on the screen and isn't, or the other way round.</summary>
public sealed class ExpectationException(string message) : Exception(message);

/// <summary>Finds things in a window the way a screen reader does, and uses real mouse and keyboard input.</summary>
public sealed class Robot(string shots)
{
    public AutomationElement Window = null!;
    private int _shot;

    // ---- Finding ----

    public static T Wait<T>(Func<T?> look, string what, double seconds = 15) where T : class
    {
        var watch = Stopwatch.StartNew();
        while (true)
        {
            try { if (look() is { } found) return found; }
            catch (Exception e) when (e is ElementNotAvailableException or COMException or InvalidOperationException) { /* it was being replaced */ }
            if (watch.Elapsed.TotalSeconds > seconds) throw new ExpectationException($"Not seen within {seconds:0} s: {what}");
            Thread.Sleep(80);
        }
    }

    public static void Until(Func<bool> condition, string what, double seconds = 15) => Wait(() => condition() ? "" : null, what, seconds);

    private static Condition Shown => new PropertyCondition(AutomationElement.IsOffscreenProperty, false);

    public AutomationElement? Try(string idOrName, AutomationElement? within = null) =>
        (within ?? Window).FindFirst(TreeScope.Descendants, new AndCondition(Shown,
            new OrCondition(new PropertyCondition(AutomationElement.AutomationIdProperty, idOrName), new PropertyCondition(AutomationElement.NameProperty, idOrName))));

    public AutomationElement Find(string idOrName, double seconds = 15, AutomationElement? within = null) => Wait(() => Try(idOrName, within), $"“{idOrName}”", seconds);
    public void Gone(string idOrName, double seconds = 15) => Until(() => Try(idOrName) is null, $"“{idOrName}” to disappear", seconds);

    /// <summary>A row or tile in a list, by a text in it.</summary>
    public AutomationElement Row(string text, double seconds = 15) => Wait(() => TryRow(text), $"a row “{text}”", seconds);
    public AutomationElement? TryRow(string text)
    {
        var label = Window.FindFirst(TreeScope.Descendants, new AndCondition(Shown,
            new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Text), new PropertyCondition(AutomationElement.NameProperty, text)));
        for (var e = label; e is not null && !Automation.Compare(e, Window); e = TreeWalker.RawViewWalker.GetParent(e))
            if (e.Current.ControlType == ControlType.ListItem || e.Current.ControlType == ControlType.DataItem) return e;
        return null;
    }

    public string TextOf(string id)
    {
        var e = Find(id);
        return e.TryGetCurrentPattern(ValuePattern.Pattern, out var value) ? ((ValuePattern)value).Current.Value : e.Current.Name;
    }

    public string AllText() => string.Join(" | ", Window.FindAll(TreeScope.Descendants, new AndCondition(Shown, new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Text)))
        .Cast<AutomationElement>().Select(e => { try { return e.Current.Name; } catch (ElementNotAvailableException) { return ""; } }).Where(t => t.Length > 0));

    // ---- Doing ----

    public void Press(string idOrName, double seconds = 15) => Press(Find(idOrName, seconds));
    public void Press(AutomationElement e)
    {
        Until(() => e.Current.IsEnabled, $"“{e.Current.Name}” to be enabled");
        if (e.TryGetCurrentPattern(InvokePattern.Pattern, out var invoke)) ((InvokePattern)invoke).Invoke();
        else if (e.TryGetCurrentPattern(SelectionItemPattern.Pattern, out var select)) ((SelectionItemPattern)select).Select();
        else if (e.TryGetCurrentPattern(TogglePattern.Pattern, out var toggle)) ((TogglePattern)toggle).Toggle();
        else if (e.TryGetCurrentPattern(ExpandCollapsePattern.Pattern, out var expand)) ((ExpandCollapsePattern)expand).Expand();
        else Click(e);
        Thread.Sleep(150);
    }

    public void Fill(string id, string text)
    {
        var e = Find(id);
        if (e.TryGetCurrentPattern(ValuePattern.Pattern, out var value) && !e.Current.IsPassword) ((ValuePattern)value).SetValue(text);
        else { e.SetFocus(); Thread.Sleep(100); Key(Keys.A, control: true); Type(text); }
    }

    public static System.Windows.Point Middle(AutomationElement e)
    {
        var r = e.Current.BoundingRectangle;
        if (r.IsEmpty) throw new ExpectationException($"“{e.Current.Name}” has no place on the screen.");
        return new System.Windows.Point(r.X + r.Width / 2, r.Y + r.Height / 2);
    }

    public void Click(AutomationElement e, bool right = false) { var p = Middle(e); MoveTo(p); Thread.Sleep(60); Button(true, right); Thread.Sleep(30); Button(false, right); Thread.Sleep(200); }
    public void DoubleClick(AutomationElement e)
    {
        MoveTo(Middle(e)); Thread.Sleep(60);
        for (var i = 0; i < 2; i++) { Button(true); Thread.Sleep(20); Button(false); Thread.Sleep(50); }
        Thread.Sleep(200);
    }

    /// <summary>Press the button, move in small steps, and let go: what Windows recognises as dragging.</summary>
    public void Drag(System.Windows.Point from, System.Windows.Point to, Action? before = null)
    {
        MoveTo(from); Thread.Sleep(150);
        Button(true); Thread.Sleep(150);
        for (var i = 1; i <= 30; i++) { MoveTo(new(from.X + (to.X - from.X) * i / 30, from.Y + (to.Y - from.Y) * i / 30)); Thread.Sleep(25); }
        for (var i = 0; i < 12; i++) { MoveTo(new(to.X + i % 3, to.Y)); Thread.Sleep(50); }
        before?.Invoke();
        Button(false); Thread.Sleep(300);
    }

    public enum Keys : ushort { Back = 8, Enter = 13, Shift = 16, Control = 17, Alt = 18, Escape = 27, Space = 32, End = 35, Home = 36, Left = 37, Up = 38, Right = 39, Down = 40, Delete = 46, A = 65, C = 67, F = 70, N = 78, R = 82, U = 85, V = 86, X = 88, F2 = 113, F11 = 122 }

    public void Key(Keys key, bool control = false, bool shift = false, bool alt = false)
    {
        var held = new[] { (control, Keys.Control), (shift, Keys.Shift), (alt, Keys.Alt) }.Where(h => h.Item1).Select(h => (ushort)h.Item2).ToList();
        foreach (var h in held) Send(h, '\0', 0);
        Send((ushort)key, '\0', 0);
        Thread.Sleep(20);
        Send((ushort)key, '\0', 2);
        foreach (var h in held) Send(h, '\0', 2);
        Thread.Sleep(150);
    }

    public void Type(string text)
    {
        foreach (var c in text) { Send(0, c, 4); Send(0, c, 4 | 2); Thread.Sleep(4); }
        Thread.Sleep(100);
    }

    // ---- Pictures ----

    public string Shot(string name)
    {
        Thread.Sleep(350);
        var file = Path.Combine(shots, $"{++_shot:00} {name}.png");
        var r = Window.Current.BoundingRectangle;
        if (r.IsEmpty) return file;
        // Without the invisible border Windows puts around a window for resizing.
        Save(file, (int)r.X + 7, (int)r.Y, (int)r.Width - 14, (int)r.Height - 7);
        return file;
    }

    public string Screen(string name)
    {
        var file = Path.Combine(shots, $"{++_shot:00} {name}.png");
        var b = System.Windows.Forms.Screen.PrimaryScreen!.Bounds;
        Save(file, b.X, b.Y, b.Width, b.Height);
        return file;
    }

    private static void Save(string file, int x, int y, int width, int height)
    {
        try
        {
            using var picture = new System.Drawing.Bitmap(Math.Max(1, width), Math.Max(1, height));
            using (var g = System.Drawing.Graphics.FromImage(picture)) g.CopyFromScreen(x, y, 0, 0, picture.Size);
            picture.Save(file, ImageFormat.Png);
        }
        catch (Win32Exception e) { Console.WriteLine($"  (no picture: {e.Message})"); }
    }

    // ---- Windows ----

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct DisplayMode
    {
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] public string Device;
        public ushort SpecVersion, DriverVersion, Size, DriverExtra;
        public uint Fields;
        public int X, Y;
        public uint Orientation, FixedOutput;
        public short Color, Duplex, YResolution, TTOption, Collate;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] public string Form;
        public ushort LogPixels;
        public uint BitsPerPel, Width, Height, Flags, Frequency, IcmMethod, IcmIntent, MediaType, DitherType, Reserved1, Reserved2, PanningWidth, PanningHeight;
    }
    [DllImport("user32", CharSet = CharSet.Unicode)] private static extern bool EnumDisplaySettings(string? device, int mode, ref DisplayMode settings);
    [DllImport("user32", CharSet = CharSet.Unicode)] private static extern int ChangeDisplaySettings(ref DisplayMode settings, uint flags);

    /// <summary>The screen of a build machine is small. Never used on a PC someone works at.</summary>
    public static void EnlargeScreen(uint width, uint height)
    {
        var mode = new DisplayMode { Size = (ushort)Marshal.SizeOf<DisplayMode>() };
        for (var i = 0; EnumDisplaySettings(null, i, ref mode); i++)
            if (mode.Width == width && mode.Height == height && mode.BitsPerPel == 32) { Console.WriteLine($"Screen {width} × {height}: {ChangeDisplaySettings(ref mode, 0)}"); return; }
        Console.WriteLine($"This screen can't show {width} × {height}.");
    }

    /// <summary>
    /// A desktop like that of any PC. On a build machine Explorer runs as administrator, and Windows lets nothing be
    /// dragged to it from ordinary programs; and a new Windows 11 covers everything with questions about privacy that
    /// nobody answers. Only for such a machine, which is thrown away afterwards.
    /// </summary>
    public static void OrdinaryDesktop()
    {
        if (!Environment.IsPrivilegedProcess) return;
        using (var questions = Microsoft.Win32.Registry.LocalMachine.CreateSubKey(@"SOFTWARE\Policies\Microsoft\Windows\OOBE")) questions.SetValue("DisablePrivacyExperience", 1);
        // Or Windows starts Explorer again by itself, as administrator.
        using (var shell = Microsoft.Win32.Registry.LocalMachine.CreateSubKey(@"SOFTWARE\Microsoft\Windows NT\CurrentVersion\Winlogon")) shell.SetValue("AutoRestartShell", 0);
        foreach (var process in Process.GetProcesses().Where(p => p.ProcessName is "explorer" or "WWAHost"))
            try { process.Kill(); process.WaitForExit(5000); } catch (Exception e) when (e is Win32Exception or InvalidOperationException) { Console.WriteLine($"  {process.ProcessName}: {e.Message}"); }
        Thread.Sleep(1000);
        using var explorer = OrdinaryRights.Start(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "explorer.exe"));
        Wait(() => AutomationElement.RootElement.FindFirst(TreeScope.Children, new PropertyCondition(AutomationElement.ClassNameProperty, "Shell_TrayWnd")), "the taskbar", 40);
        Thread.Sleep(4000);
        // The Start menu may have opened, and would take what is typed.
        Send((ushort)Keys.Escape, '\0', 0);
        Send((ushort)Keys.Escape, '\0', 2);
        Thread.Sleep(500);
        foreach (var w in AutomationElement.RootElement.FindAll(TreeScope.Children, Condition.TrueCondition).Cast<AutomationElement>())
            try { Console.WriteLine($"  window “{w.Current.Name}” {w.Current.ClassName} of {Process.GetProcessById(w.Current.ProcessId).ProcessName}, rights {OrdinaryRights.LevelOf(w.Current.ProcessId)}"); }
            catch (Exception e) when (e is Win32Exception or ArgumentException or ElementNotAvailableException) { Console.WriteLine($"  a window: {e.Message}"); }
    }

    [StructLayout(LayoutKind.Sequential)] private struct Input { public uint Kind; public InputUnion Data; }
    [StructLayout(LayoutKind.Explicit)] private struct InputUnion { [FieldOffset(0)] public MouseInput Mouse; [FieldOffset(0)] public KeyInput Key; }
    [StructLayout(LayoutKind.Sequential)] private struct MouseInput { public int X, Y; public uint Data, Flags, Time; public nint Extra; }
    [StructLayout(LayoutKind.Sequential)] private struct KeyInput { public ushort Key, Scan; public uint Flags, Time; public nint Extra; }
    [DllImport("user32", SetLastError = true)] private static extern uint SendInput(uint count, Input[] inputs, int size);
    [DllImport("user32")] private static extern int GetSystemMetrics(int index);
    [DllImport("user32")] public static extern bool SetForegroundWindow(nint window);
    [DllImport("user32")] public static extern bool ShowWindow(nint window, int how);
    [DllImport("user32")] public static extern bool MoveWindow(nint window, int x, int y, int width, int height, bool repaint);
    [DllImport("user32")] public static extern bool IsWindowVisible(nint window);
    [DllImport("user32")] public static extern bool PostMessage(nint window, uint message, nint w, nint l);

    private static void Send(ushort key, char letter, uint flags)
    {
        // Arrows and the like are "extended" keys; without the flag Windows takes them for the number pad's.
        var extended = key is >= 33 and <= 46 ? 1u : 0;
        SendInput(1, [new Input { Kind = 1, Data = new InputUnion { Key = new KeyInput { Key = key, Scan = letter, Flags = flags | extended } } }], Marshal.SizeOf<Input>());
    }

    public static void MoveTo(System.Windows.Point p) => SendInput(1, [new Input { Data = new InputUnion { Mouse = new MouseInput { X = (int)((p.X + 0.5) * 65536 / GetSystemMetrics(0)), Y = (int)((p.Y + 0.5) * 65536 / GetSystemMetrics(1)), Flags = 0x8001 } } }], Marshal.SizeOf<Input>());
    public static void Button(bool down, bool right = false) => SendInput(1, [new Input { Data = new InputUnion { Mouse = new MouseInput { Flags = (right, down) switch { (false, true) => 2, (false, false) => 4, (true, true) => 8, _ => 16 } } } }], Marshal.SizeOf<Input>());
    public static void Wheel(int clicks) => SendInput(1, [new Input { Data = new InputUnion { Mouse = new MouseInput { Data = unchecked((uint)(clicks * 120)), Flags = 0x800 } } }], Marshal.SizeOf<Input>());
}
