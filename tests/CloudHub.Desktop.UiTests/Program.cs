using System.Diagnostics;
using System.Windows.Automation;
using CloudHub.Core.Abstractions;
using CloudHub.Core.Services;
using CloudHub.Desktop.UiTests;
using static CloudHub.Desktop.UiTests.Robot;

if (args is [DragSource.Argument, ..]) { DragSource.Run(args[1..]); return 0; }

// Usage: CloudHub.Desktop.UiTests <CloudHubDesktop.exe> [folder for pictures]
// CLOUDHUB_TEST_URL, CLOUDHUB_TEST_2FA_URL and CLOUDHUB_TEST_SMS_LOG come from tests/server/start.ps1.
if (args.Length < 1) { Console.WriteLine("Give the path of CloudHubDesktop.exe."); return 2; }
string Variable(string name) => Environment.GetEnvironmentVariable(name) ?? throw new InvalidOperationException($"{name} is not set. Start a test server with tests/server/start.ps1.");
var (exe, url, codeUrl) = (Path.GetFullPath(args[0]), Variable("CLOUDHUB_TEST_URL"), Variable("CLOUDHUB_TEST_2FA_URL"));
// These tests delete and rename. They never touch anything but a server on this very PC.
if (!new Uri(url).IsLoopback || !new Uri(codeUrl).IsLoopback) { Console.WriteLine("The test server has to run on this PC."); return 2; }

using (var http = new HttpClient())
    foreach (var server in new[] { url, codeUrl })
        try { (await http.GetAsync($"{server}/?route=/api/auth/status")).EnsureSuccessStatusCode(); }
        catch (HttpRequestException e) { Console.WriteLine($"The test server at {server} doesn't answer: {e.Message}"); return 2; }

var work = Directory.CreateTempSubdirectory("cloudhub-ui-").FullName;
var shots = Directory.CreateDirectory(args.Length > 1 ? args[1] : Path.Combine(work, "pictures")).FullName;
var (data, downloads, local) = (Path.Combine(work, "data"), Directory.CreateDirectory(Path.Combine(work, "Downloads")).FullName, Directory.CreateDirectory(Path.Combine(work, "Local")).FullName);
Directory.CreateDirectory(data);
new SettingsService(new AppPaths(data, Path.Combine(data, "cache"))).Update(s => s with { DownloadFolder = downloads, CloseToTray = false, Theme = ThemeChoice.Light });
Environment.SetEnvironmentVariable("CLOUDHUB_DESKTOP_DATA", data);
Environment.SetEnvironmentVariable("CLOUDHUB_DESKTOP_TRACE", Path.Combine(work, "trace.log"));

if (Environment.GetEnvironmentVariable("CI") is not null) { EnlargeScreen(1920, 1080); EndWelcome(); KeepTerminalsAway(); }

var robot = new Robot(shots);
var began = DateTime.Now;
Process app = null!;
var results = new List<(string Name, string? Problem, double Seconds)>();

const string ToastId = "TippieNL.CloudHubDesktop";
// Where the window came up by itself, before it is put in the place all pictures are taken in.
var opened = System.Windows.Rect.Empty;
var asAdministrator = false;
void Start(params string[] arguments)
{
    app = asAdministrator ? Process.Start(new ProcessStartInfo(exe, arguments) { UseShellExecute = false })! : OrdinaryRights.Start(exe, arguments);
    robot.Window = Wait(() => AutomationElement.RootElement.FindFirst(TreeScope.Children, new AndCondition(new PropertyCondition(AutomationElement.ProcessIdProperty, app.Id), new PropertyCondition(AutomationElement.ClassNameProperty, "WinUIDesktopWin32WindowClass"))), "the window", 40);
    Until(() => IsWindowVisible(robot.Window.Current.NativeWindowHandle), "the window to show", 20);
    opened = robot.Window.Current.BoundingRectangle;
    MoveWindow(robot.Window.Current.NativeWindowHandle, 40, 30, 1360, 860, true);
    robot.BringToFront();
}

void Stop()
{
    if (app.HasExited) return;
    PostMessage(robot.Window.Current.NativeWindowHandle, 0x10, 0, 0);
    if (!app.WaitForExit(15000)) { app.Kill(); throw new ExpectationException("The app did not close."); }
    if (app.ExitCode != 0) throw new ExpectationException($"The app ended with code {app.ExitCode:X8}.");
}

// Without a window or a sign-in, every step after it would fail for the same reason.
var hopeless = false;
void Step(string name, Action test, bool essential = false)
{
    if (hopeless) return;
    var watch = Stopwatch.StartNew();
    string? problem = null;
    // One crash is one failure, and not one for every step after it.
    if (app is { HasExited: true } && !name.StartsWith("After a restart")) try { Start(); robot.Find("AccountButton", 30); } catch (ExpectationException e) { Console.WriteLine($"    It didn't start again: {e.Message}"); }
    try { test(); }
    catch (Exception e)
    {
        problem = e is ExpectationException ? e.Message : e.ToString();
        try { robot.Screen($"FAILED {name}"); Console.WriteLine($"    on screen: {robot.AllText()}"); } catch (Exception more) { Console.WriteLine($"    {more.Message}"); }
        // Back to a state the next step can start from.
        try { if (!app.HasExited) for (var i = 0; i < 3; i++) robot.Key(Keys.Escape); } catch { }
    }
    if (app is { HasExited: true } && name is not "It closes")
    {
        problem = $"The app ended by itself, with code {app.ExitCode:X8}. {problem}";
        Thread.Sleep(3000);
        using var log = new EventLog("Application");
        foreach (var entry in log.Entries.Cast<EventLogEntry>().Where(e => e.TimeGenerated > DateTime.Now.AddMinutes(-2) && (e.Source is ".NET Runtime" or "Application Error")).TakeLast(3)) Console.WriteLine($"    {entry.TimeGenerated:HH:mm:ss} {entry.Source}: {entry.Message}");
        if (File.Exists(Path.Combine(work, "trace.log"))) Console.WriteLine($"    TRACE\n{string.Join('\n', File.ReadLines(Path.Combine(work, "trace.log")).TakeLast(150))}\n    END OF TRACE");
    }
    hopeless = essential && problem is not null;
    results.Add((name, problem, watch.Elapsed.TotalSeconds));
    Console.WriteLine($"{(problem is null ? "ok    " : "FAILED")} {watch.Elapsed.TotalSeconds,5:0.0} s  {name}{(problem is null ? "" : $"\n    {problem}")}");
}

void SignIn(string address, string user, string password)
{
    robot.Fill("AddressBox", address);
    robot.Fill("UsernameBox", user);
    robot.Fill("PasswordBox", password);
    robot.Press("SignInButton");
}

void Page(string name) { robot.Press(robot.Find(name, within: robot.Find("Navigation"))); Thread.Sleep(300); }
void Folder(string name) { Page("Files"); robot.Press(Wait(() => robot.Try("Files", robot.Find("Breadcrumb")), "the first crumb")); robot.DoubleClick(robot.Row(name)); Until(() => robot.TryRow(name) is null, $"the folder {name} to open"); }
string Said() => robot.AllText();
// A second click right after another would count as a double click.
void Pause() => Thread.Sleep(800);
// With the window on the left half of the screen, and Explorer on the right.
void BesideExplorer(string folder, Action<AutomationElement> test)
{
    var hwnd = robot.Window.Current.NativeWindowHandle;
    MoveWindow(hwnd, 0, 0, 900, 900, true);
    using var explorer = Process.Start("explorer.exe", $"\"{folder}\"");
    var other = Wait(() => AutomationElement.RootElement.FindFirst(TreeScope.Children, new PropertyCondition(AutomationElement.ClassNameProperty, "CabinetWClass")), "Explorer", 30);
    try
    {
        Console.WriteLine($"    rights: {OrdinaryRights.LevelOf(app.Id)} for the app, {OrdinaryRights.LevelOf(other.Current.ProcessId)} for Explorer");
        MoveWindow(other.Current.NativeWindowHandle, 900, 0, 900, 900, true);
        Thread.Sleep(2500);
        SetForegroundWindow(hwnd);
        Pause();
        test(other);
    }
    finally
    {
        // Now and then it is too busy to listen.
        var asked = Stopwatch.StartNew();
        PostMessage(other.Current.NativeWindowHandle, 0x10, 0, 0);
        Until(() =>
        {
            if (asked.Elapsed.TotalSeconds > 4) { asked.Restart(); PostMessage(other.Current.NativeWindowHandle, 0x10, 0, 0); }
            return AutomationElement.RootElement.FindFirst(TreeScope.Children, new PropertyCondition(AutomationElement.ClassNameProperty, "CabinetWClass")) is null;
        }, "Explorer to close", 30);
        MoveWindow(hwnd, 40, 30, 1360, 860, true);
        robot.BringToFront();
    }
}
// Explorer has the rights of an administrator on a build machine, and Windows lets a program with less neither drag
// something to it nor show progress on its taskbar. For those, this one time, a second app with the same rights.
void WithTheRightsOfExplorer(Action test)
{
    if (!Environment.IsPrivilegedProcess) { test(); return; }
    var (first, window) = (app, robot.Window);
    ShowWindow(window.Current.NativeWindowHandle, 6);
    var other = Directory.CreateDirectory(Path.Combine(work, "data of the second")).FullName;
    new SettingsService(new AppPaths(other, Path.Combine(other, "cache"))).Update(s => s with { CloseToTray = false, Theme = ThemeChoice.Light });
    Environment.SetEnvironmentVariable("CLOUDHUB_DESKTOP_DATA", other);
    asAdministrator = true;
    try
    {
        Start();
        // Signed in already the second time.
        if (Wait(() => robot.Try("AccountButton") ?? robot.Try("SignInButton"), "the app", 30).Current.AutomationId == "SignInButton") SignIn(url, "admin", "smoke-test-pass-123");
        robot.Find("AccountButton", 30);
        test();
    }
    finally
    {
        // Closing the window may only hide it, after a test of just that which went wrong.
        try { if (IsWindowVisible(robot.Window.Current.NativeWindowHandle)) Stop(); else app.Kill(); }
        catch (Exception e) when (e is ElementNotAvailableException or InvalidOperationException) { /* it has closed already */ }
        finally
        {
            (app, robot.Window, asAdministrator) = (first, window, false);
            Environment.SetEnvironmentVariable("CLOUDHUB_DESKTOP_DATA", data);
            ShowWindow(window.Current.NativeWindowHandle, 9);
            robot.BringToFront();
        }
    }
}
int PercentDone() => System.Text.RegularExpressions.Regex.Match(robot.TextOf("SummaryText"), @"(\d+)%") is { Success: true } m ? int.Parse(m.Groups[1].Value) : 0;
void Menu(string row, string item) { robot.Click(robot.Row(row)); robot.Click(robot.Row(row), right: true); robot.Press(Wait(() => Popup(item), "the menu")); }
int Order(string one, string other) => robot.TryRow(one) is { } a && robot.TryRow(other) is { } b ? a.Current.BoundingRectangle.Y.CompareTo(b.Current.BoundingRectangle.Y) : 0;
AutomationElement? FileDialog() => AutomationElement.RootElement.FindFirst(TreeScope.Descendants, new AndCondition(new PropertyCondition(AutomationElement.ClassNameProperty, "#32770"), new PropertyCondition(AutomationElement.ProcessIdProperty, app.Id)));
/// What the viewer shows of a text file.
string ReadText(string name)
{
    robot.DoubleClick(robot.Row(name));
    var text = ((ValuePattern)robot.Find("Contents of the file").GetCurrentPattern(ValuePattern.Pattern)).Current.Value.TrimEnd();
    robot.Key(Keys.Escape);
    robot.Gone("Contents of the file");
    Pause();
    return text;
}
static void PutOnClipboard(params string[] paths)
{
    var files = new System.Collections.Specialized.StringCollection();
    files.AddRange(paths);
    // The clipboard only talks to this kind of thread.
    var thread = new Thread(() => System.Windows.Forms.Clipboard.SetFileDropList(files));
    thread.SetApartmentState(ApartmentState.STA);
    thread.Start();
    thread.Join();
}
void Dialog(string button) { robot.Press("PrimaryButton"); robot.Gone("PrimaryButton"); _ = button; }

Step("It starts and asks for a server", () => { Start(); robot.Find("AddressBox"); robot.Shot("Sign in"); }, essential: true);
Step("A wrong password is explained", () =>
{
    SignIn(url, "admin", "not-the-password");
    Until(() => Said().Contains("Invalid username or password"), "an explanation");
    robot.Shot("Wrong password");
});
Step("Signing in shows the home page", () =>
{
    SignIn(url, "admin", "smoke-test-pass-123");
    robot.Find("AccountButton", 30);
    Page("Home");
    robot.Find("Browse all files");
    Thread.Sleep(800);
    robot.Shot("Home");
}, essential: true);
Step("The file browser lists the files", () =>
{
    Page("Files");
    foreach (var folder in new[] { "Documents", "Many", "Music", "Photos", "Projects", "Videos" }) robot.Row(folder);
    robot.Shot("Files");
});
Step("A folder opens with a double click, and shows pictures as tiles", () =>
{
    Folder("Photos");
    robot.Row("Alps at dawn.jpg");
    Thread.Sleep(1500);
    robot.Shot("Photos in a list");
    robot.Press("GridToggle");
    Thread.Sleep(2500);
    robot.Shot("Photos as tiles");
});
Step("A picture opens, zooms and turns", () =>
{
    robot.DoubleClick(robot.Row("Alps at dawn.jpg"));
    robot.Find("ViewerTitle");
    Until(() => robot.Try("ZoomText") is { } z && z.Current.Name.Contains('%'), "the picture");
    robot.Shot("Picture");
    var before = robot.TextOf("ZoomText");
    robot.Press("Zoom in"); robot.Press("Turn right");
    robot.Press("Zoom in"); robot.Press("Zoom in");
    Until(() => robot.TextOf("ZoomText") != before, "another zoom");
    robot.Press("Information");
    Until(() => Said().Contains("1600 × 1067"), "the size of the picture");
    robot.Shot("Picture turned, with information");
    robot.Press("Information");
});
foreach (var file in new[] { "Badge.png", "Dusk.avif", "Dusk.webp", "Mark.svg", "Panorama.jpg", "Sunrise.gif", "Taken upright.jpg" })
    Step($"{file} is shown, or it is explained why not", () =>
    {
        while (robot.TextOf("ViewerTitle") != file) robot.Press("NextButton");
        Until(() => robot.Try("ErrorText") is not null || (robot.Try("ZoomText")?.Current.Name.Contains('%') ?? false), "the picture or a reason");
        robot.Shot(file);
        if (robot.Try("ErrorText") is { } error) { Console.WriteLine($"    {error.Current.Name}"); if (!file.StartsWith("Dusk")) throw new ExpectationException(error.Current.Name); }
    });
Step("Escape closes the viewer", () => { robot.Key(Keys.Escape); robot.Gone("ViewerTitle"); robot.Press("GridToggle"); });
Step("A film plays with subtitles, and jumps", () =>
{
    Folder("Videos");
    robot.DoubleClick(robot.Row("Boat trip.mp4"));
    robot.Find("PlayButton");
    Until(() => robot.TextOf("LengthText") == "0:30", "the length of the film", 30);
    Until(() => robot.TextOf("AtText") is not "0:00", "the film to run", 20);
    robot.Find("SubtitleButton");
    robot.Press("SubtitleButton");
    robot.Press(Wait(() => Popup("English"), "the English subtitles"));
    Until(() => robot.Try("SubtitleText") is { } s && s.Current.Name.Length > 0, "a subtitle", 20);
    robot.Shot("Film with subtitles");
    robot.Key(Keys.Right);
    Until(() => robot.TextOf("AtText") == "0:30" || int.Parse(robot.TextOf("AtText").Split(':')[1]) > 20, "a jump forward");
    robot.Key(Keys.Left);
    robot.Key(Keys.F);
    Thread.Sleep(1000);
    robot.Screen("Film on the full screen");
    robot.Key(Keys.Escape);
    Thread.Sleep(500);
    robot.Find("PlayButton");
    robot.Key(Keys.Escape);
    robot.Gone("PlayButton");
});
Step("Music shows its title, or that there is nothing to play it on", () =>
{
    Folder("Music");
    robot.DoubleClick(robot.Row("01 Water.mp3"));
    Until(() => Said().Contains("The Oars") || robot.Try("ErrorText") is not null, "the artist", 20);
    if (robot.Try("ErrorText") is { } error) Console.WriteLine($"    {error.Current.Name}");
    robot.Shot("Music");
    robot.Key(Keys.Escape);
});
Step("A PDF shows its pages", () =>
{
    Folder("Documents");
    robot.DoubleClick(robot.Row("Summer house.pdf"));
    Until(() => Said().Contains("Page 1 of 3"), "the number of pages", 20);
    Thread.Sleep(1200);
    robot.Shot("PDF");
    robot.Key(Keys.End);
    Until(() => Said().Contains("Page 3 of 3"), "the last page");
    robot.Key(Keys.Escape);
});
Step("Code and text can be read", () =>
{
    Folder("Projects");
    Pause();
    robot.DoubleClick(robot.Row("backup.py"));
    Until(() => robot.Try("Contents of the file") is { } t && ((ValuePattern)t.GetCurrentPattern(ValuePattern.Pattern)).Current.Value.Contains("def changed"), "the text");
    robot.Shot("Code");
    robot.Key(Keys.Escape);
    robot.Gone("Contents of the file");
});
Step("A folder is made, renamed and opened by keyboard", () =>
{
    Folder("Projects");
    robot.Key(Keys.N, control: true, shift: true);
    robot.Find("PrimaryButton");
    robot.Type("Plans");
    robot.Shot("New folder");
    Dialog("Create");
    robot.Click(robot.Row("Plans"));
    robot.Key(Keys.F2);
    robot.Find("PrimaryButton");
    robot.Key(Keys.A, control: true);
    robot.Type("Plans for spring");
    Dialog("Rename");
    robot.Click(robot.Row("Plans for spring"));
    robot.Key(Keys.Enter);
    Until(() => Said().Contains("This folder is empty"), "an empty folder");
    robot.Shot("Empty folder");
});
Step("Files are uploaded with the file dialog of Windows", () =>
{
    var big = new byte[30 << 20];
    Random.Shared.NextBytes(big);
    File.WriteAllBytes(Path.Combine(local, "Large file.bin"), big);
    File.WriteAllText(Path.Combine(local, "Small file.txt"), "small");
    robot.Key(Keys.U, control: true);
    Wait(FileDialog, "the file dialog");
    Thread.Sleep(800);
    robot.Screen("File dialog");
    robot.Type($"\"{Path.Combine(local, "Large file.bin")}\" \"{Path.Combine(local, "Small file.txt")}\"");
    robot.Key(Keys.Enter);
    robot.Row("Small file.txt", 40);
    robot.Row("Large file.bin", 60);
    robot.Shot("After the upload");
});
Step("The transfer list shows what went up", () =>
{
    robot.Press("TransfersButton");
    robot.Row("Large file.bin");
    robot.Shot("Transfers");
});
Step("Several files are downloaded", () =>
{
    Page("Files");
    robot.Click(robot.Row("Large file.bin"));
    robot.Key(Keys.A, control: true);
    robot.Press("DownloadButton");
    Until(() => File.Exists(Path.Combine(downloads, "Large file.bin")) && File.Exists(Path.Combine(downloads, "Small file.txt")), "both files on the disk", 60);
    if (!File.ReadAllBytes(Path.Combine(downloads, "Large file.bin")).AsSpan().SequenceEqual(File.ReadAllBytes(Path.Combine(local, "Large file.bin")))) throw new ExpectationException("The file came back different.");
});
Step("A file is dragged into a folder", () =>
{
    robot.Key(Keys.N, control: true, shift: true);
    robot.Find("PrimaryButton");
    robot.Type("Inside");
    Dialog("Create");
    robot.Row("Inside");
    Pause();
    robot.Drag(Middle(robot.Row("Small file.txt")), Middle(robot.Row("Inside")), () => robot.Screen("Dragging to a folder"));
    Until(() => robot.TryRow("Small file.txt") is null, "the file to leave", 20);
    Pause();
    robot.DoubleClick(robot.Row("Inside"));
    robot.Row("Small file.txt");
});
Step("A file and a folder are dragged in from another program", () =>
{
    // Not from Explorer itself: on a build machine it has more rights than the app, and Windows keeps the two apart.
    var outside = Directory.CreateDirectory(Path.Combine(work, "Outside")).FullName;
    File.WriteAllText(Path.Combine(outside, "From the PC.txt"), "from the PC");
    File.WriteAllText(Path.Combine(Directory.CreateDirectory(Path.Combine(outside, "Box")).FullName, "In the box.txt"), "in the box");
    using var source = OrdinaryRights.Start(Environment.ProcessPath!, DragSource.Argument, Path.Combine(outside, "From the PC.txt"), Path.Combine(outside, "Box"));
    try
    {
        var other = Wait(() => AutomationElement.RootElement.FindFirst(TreeScope.Children, new PropertyCondition(AutomationElement.ProcessIdProperty, source.Id)), "the other window", 30);
        Thread.Sleep(500);
        var list = robot.Window.Current.BoundingRectangle;
        robot.Drag(Middle(other), new(list.X + list.Width / 2, list.Y + list.Height * 0.7), () => robot.Screen("Dragging from another program"));
        robot.Row("From the PC.txt", 20);
        robot.DoubleClick(robot.Row("Box", 20));
        robot.Row("In the box.txt", 20);
        robot.Key(Keys.Up, alt: true);
        robot.Row("Small file.txt");
    }
    finally { source.Kill(); robot.BringToFront(); }
});
Step("A file is dragged out to Explorer", () =>
{
    var target = Directory.CreateDirectory(Path.Combine(work, "Target")).FullName;
    void Out() => BesideExplorer(target, other =>
    {
        var there = other.Current.BoundingRectangle;
        robot.Drag(Middle(robot.Row("Notes.md")), new(there.X + there.Width / 2, there.Y + there.Height * 0.7), () => robot.Screen("Dragging to Explorer"));
        Until(() => { try { return new FileInfo(Path.Combine(target, "Notes.md")) is { Exists: true, Length: 116 }; } catch (IOException) { return false; } }, "the whole file in the folder of Explorer", 20);
    });
    WithTheRightsOfExplorer(() => { Folder("Documents"); Out(); });
});
Step("Deleting asks first, and the trash gives it back", () =>
{
    robot.Click(robot.Row("Small file.txt"));
    robot.Key(Keys.Delete);
    robot.Find("PrimaryButton");
    robot.Shot("Delete");
    Dialog("Delete");
    Until(() => robot.TryRow("Small file.txt") is null, "the file to go");
    Page("Trash");
    robot.Click(robot.Row("Small file.txt"));
    robot.Shot("Trash");
    robot.Press("RestoreButton");
    Until(() => robot.TryRow("Small file.txt") is null, "the file to leave the trash");
    Page("Files");
    robot.Key(Keys.R, control: true);
    robot.Row("Small file.txt");
});
Step("Files are copied, cut and pasted", () =>
{
    Folder("Documents");
    robot.Click(robot.Row("Packing list.txt"));
    robot.Key(Keys.C, control: true);
    Folder("Projects");
    robot.Key(Keys.V, control: true);
    robot.Click(robot.Row("Packing list.txt", 20));
    robot.Key(Keys.X, control: true);
    Pause();
    robot.DoubleClick(robot.Row("Plans for spring"));
    robot.Row("Large file.bin");
    robot.Key(Keys.V, control: true);
    robot.Row("Packing list.txt", 20);
    robot.Key(Keys.Left, alt: true);
    robot.Row("backup.py");
    if (robot.TryRow("Packing list.txt") is not null) throw new ExpectationException("What was cut is still in its old place.");
    robot.Key(Keys.Right, alt: true);
    robot.Row("Packing list.txt");
});
Step("Move to… lets choose a folder", () =>
{
    Menu("Packing list.txt", "Move to…");
    var folders = robot.Find("PickerFolders");
    robot.Click(robot.Find("Inside", within: folders));
    Until(() => robot.TextOf("PickerPlace").Contains("Inside"), "the folder that was clicked");
    robot.Shot("Move to");
    Dialog("Move here");
    Until(() => robot.TryRow("Packing list.txt") is null, "the file to leave", 20);
    robot.DoubleClick(robot.Row("Inside"));
    robot.Row("Packing list.txt");
});
Step("Files and a folder copied in Explorer are pasted", () =>
{
    var trip = Directory.CreateDirectory(Path.Combine(local, "Trip", "Day 1")).FullName;
    File.WriteAllText(Path.Combine(trip, "Route.txt"), "north");
    File.WriteAllText(Path.Combine(local, "Ticket.txt"), "ticket");
    PutOnClipboard(Path.Combine(local, "Trip"), Path.Combine(local, "Ticket.txt"));
    robot.Key(Keys.V, control: true);
    robot.Row("Ticket.txt", 30);
    robot.DoubleClick(robot.Row("Trip", 30));
    robot.DoubleClick(robot.Row("Day 1", 30));
    robot.Row("Route.txt", 30);
    robot.Key(Keys.Up, alt: true);
    robot.Key(Keys.Up, alt: true);
    robot.Row("Ticket.txt");
});
Step("A file that is already there is asked about, and the old one stays as a version", () =>
{
    File.WriteAllText(Path.Combine(local, "Small file.txt"), "changed on the PC");
    PutOnClipboard(Path.Combine(local, "Small file.txt"));
    robot.Key(Keys.V, control: true);
    robot.Find("Replace the one on the server", 20);
    robot.Shot("Already there");
    robot.Press("Replace the one on the server");
    Dialog("Continue");
    Until(() => ReadText("Small file.txt") == "changed on the PC", "the new contents", 30);
    Menu("Small file.txt", "Versions…");
    robot.Find("Bring this version back", 20);
    robot.Shot("Versions");
    robot.Press("Bring this version back");
    Thread.Sleep(1500);
    robot.Press("CloseButton");
    robot.Gone("CloseButton");
    Until(() => ReadText("Small file.txt") == "small", "the old contents", 20);
});
Step("A large upload pauses and goes on, and Windows tells when it is done", () =>
{
    var film = Path.Combine(local, "Long film.bin");
    using (var file = File.Create(film)) file.SetLength(500L << 20);
    PutOnClipboard(film);
    robot.Key(Keys.V, control: true);
    robot.Press("TransfersButton");
    robot.Row("Long film.bin");
    Until(() => PercentDone() >= 40, "40%", 90);
    robot.Screen("A transfer going on");
    robot.Press("PauseAll");
    Until(() => Said().Contains("Paused"), "the pause");
    var before = Said();
    Thread.Sleep(1500);
    robot.Shot("A transfer paused");
    if (Said() != before) throw new ExpectationException($"Something still moves:\n    {before}\n    {Said()}");
    var center = Windows.UI.Notifications.ToastNotificationManager.History;
    try { center.Clear(ToastId); } catch (Exception e) { Console.WriteLine($"    nothing to clear: {e.Message}"); }
    robot.Press("ResumeAll");
    // It only tells somebody who is looking at something else.
    ShowWindow(robot.Window.Current.NativeWindowHandle, 6);
    try
    {
        // Build machines have "do not disturb" on, so there is no pop-up, but the notification does arrive.
        var toast = Wait(() => center.GetHistory(ToastId).FirstOrDefault(), "a notification", 120);
        Console.WriteLine($"    {string.Join(" | ", toast.Content.GetElementsByTagName("text").Select(t => t.InnerText))}");
        if (!toast.Content.GetXml().Contains("Long film.bin")) throw new ExpectationException("It is about something else.");
    }
    finally { ShowWindow(robot.Window.Current.NativeWindowHandle, 9); robot.BringToFront(); Thread.Sleep(600); }
    Page("Files");
    robot.Row("Long film.bin", 60);
    if (robot.TryRow("500 MB") is null) throw new ExpectationException("The file isn't complete.");
});
Step("The taskbar shows how far a transfer is", () => WithTheRightsOfExplorer(() =>
{
    var film = Path.Combine(local, "Taskbar film.bin");
    using (var file = File.Create(film)) file.SetLength(500L << 20);
    Folder("Documents");
    PutOnClipboard(film);
    var before = Progress();
    robot.Key(Keys.V, control: true);
    robot.Press("TransfersButton");
    robot.Row("Taskbar film.bin");
    Until(() => PercentDone() >= 50, "50%", 90);
    var during = Progress();
    robot.Screen("Progress on the taskbar");
    robot.Press("PauseAll");
    Until(() => Said().Contains("Paused"), "the pause");
    robot.Press("Cancel");
    Until(() => Said().Contains("Cancelled"), "the end of it");
    Thread.Sleep(1500);
    var after = Progress();
    Console.WriteLine($"    pixels of the button that changed: {Different(before, during)} while it ran, {Different(before, after)} afterwards");
    if (Different(before, during) < 30) throw new ExpectationException("The taskbar button looks as it did without a transfer.");
    if (Different(before, after) > Different(before, during) / 2) throw new ExpectationException("The taskbar button keeps showing progress.");
}));
Step("A folder is downloaded as a ZIP", () =>
{
    Page("Files");
    robot.Press(robot.Find("Files", within: robot.Find("Breadcrumb")));
    Menu("Photos", "Download as ZIP…");
    var zip = Path.Combine(downloads, "Photos.zip");
    // Whether or not it asks for a name first, it ends up as this file.
    Wait(() => File.Exists(zip) || FileDialog() is not null ? "" : null, "the ZIP, or the question where to put it", 30);
    if (FileDialog() is not null) { Thread.Sleep(800); robot.Key(Keys.A, control: true); robot.Type(zip); robot.Key(Keys.Enter); }
    Until(() => File.Exists(zip) && new FileInfo(zip).Length > 0, "the ZIP", 60);
    using var archive = System.IO.Compression.ZipFile.OpenRead(zip);
    var pictures = archive.Entries.Count(e => e.Length > 0);
    if (pictures != 13) throw new ExpectationException($"{pictures} files in the ZIP instead of 13.");
});
Step("Columns sort, and a filter leaves one kind", () =>
{
    Folder("Videos");
    robot.Press("SizeHeader");
    Until(() => Order("Boat trip.mp4", "Boat trip.nl.srt") != 0, "the rows");
    var first = Order("Boat trip.mp4", "Boat trip.nl.srt");
    robot.Press("SizeHeader");
    Until(() => Order("Boat trip.mp4", "Boat trip.nl.srt") == -first, "the other way round");
    robot.Press("NameHeader");
    robot.Press("FilterButton");
    robot.Press(Wait(() => Popup("Videos"), "the menu"));
    Until(() => robot.TryRow("Boat trip.nl.srt") is null && robot.TryRow("Boat trip.mp4") is not null, "only the films");
    robot.Shot("Filter");
    robot.Press("FilterButton");
    robot.Press(Wait(() => Popup("Everything") ?? Popup("All files") ?? Popup("All"), "the menu"));
    robot.Row("Boat trip.nl.srt");
});
Step("Search looks in all folders", () =>
{
    robot.Press(robot.Find("Files", within: robot.Find("Breadcrumb")));
    robot.Key(Keys.F, control: true);
    robot.Type("boat");
    robot.Row("Boat trip.mp4", 20);
    robot.Row("/Videos");
    robot.Shot("Search");
    robot.Key(Keys.Escape);
    robot.Row("Many");
    robot.Key(Keys.F, control: true);
    robot.Type("boat");
    robot.Row("Boat trip.mp4", 20);
    robot.Press(robot.Find("Files", within: robot.Find("Breadcrumb")));
    robot.Row("Many");
});
Step("A folder of 3000 files opens and scrolls without waiting", () =>
{
    var watch = Stopwatch.StartNew();
    robot.DoubleClick(robot.Row("Many"));
    robot.Row("File 1.txt", 20);
    Until(() => robot.TextOf("CountsText").Contains('3'), "the count");
    Console.WriteLine($"    first rows after {watch.ElapsedMilliseconds} ms (including 200 ms of the click)");
    MoveTo(Middle(robot.Find("FileList")));
    Until(() => AutomationElement.FocusedElement.Current.ControlType == ControlType.ListItem, "the keyboard to be in the new list", 5);
    watch.Restart();
    for (var i = 0; i < 40; i++) { Wheel(-5); Thread.Sleep(15); }
    robot.Find("CountsText");
    Console.WriteLine($"    answers {watch.ElapsedMilliseconds - 600} ms after scrolling");
    // The list is still gliding from the wheel, and a key pressed in that moment goes nowhere.
    Thread.Sleep(1000);
    watch.Restart();
    robot.Key(Keys.End);
    try { robot.Row("File 3000.txt"); }
    catch (ExpectationException) { var on = AutomationElement.FocusedElement.Current; Console.WriteLine($"    the keyboard is on “{on.Name}” {on.AutomationId} {on.ControlType.ProgrammaticName}"); throw; }
    robot.Key(Keys.A, control: true);
    Until(() => robot.TextOf("SelectionText").Contains("3"), "everything selected");
    Console.WriteLine($"    end and select all: {watch.ElapsedMilliseconds} ms");
    app.Refresh();
    Console.WriteLine($"    memory: {app.WorkingSet64 >> 20} MB");
    robot.Shot("3000 files");
    robot.Key(Keys.Escape);
});
Step("A file is shared and the link shows under Shared", () =>
{
    Folder("Documents");
    robot.Click(robot.Row("Summer house.pdf"));
    robot.Press("ShareButton");
    robot.Press("Create link");
    Until(() => robot.Try("LinkBox") is not null, "the link");
    robot.Shot("Share");
    robot.Press("CloseButton");
    Page("Shared");
    robot.Row("Summer house.pdf");
    robot.Shot("Shared");
});
Step("A favorite shows under Favorites", () =>
{
    Folder("Documents");
    robot.Click(robot.Row("Notes.md"));
    robot.Click(robot.Row("Notes.md"), right: true);
    robot.Press(Wait(() => Popup("Add to favorites"), "the menu"));
    Page("Favorites");
    robot.Row("Notes.md");
    robot.Shot("Favorites");
});
foreach (var (page, sign) in new[] { ("Recent files", "backup.py"), ("Storage", "Largest folders"), ("Users", "viewer"), ("Security log", "admin"), ("Account", "Change password") })
    Step($"{page} shows its contents", () => { Page(page); Until(() => Said().Contains(sign), $"“{sign}”", 30); Thread.Sleep(600); robot.Shot(page); });
Step("An account is made, changed and deleted", () =>
{
    Page("Users");
    robot.Press("AddUser");
    robot.Fill("NewUsername", "guest");
    robot.Fill("NewPassword", "guest-test-pass-123");
    robot.Shot("New account");
    Dialog("Create");
    robot.Row("guest");
    void Change(string what) { robot.Press(robot.Find("Change this account", within: robot.Row("guest"))); robot.Press(Wait(() => Popup(what), "the menu")); robot.Find("PrimaryButton"); }
    Change("Change role…");
    robot.Press(Wait(() => robot.Window.FindAll(TreeScope.Descendants, new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.RadioButton)).Cast<AutomationElement>().FirstOrDefault(r => r.Current.Name.StartsWith("Editor")), "the role Editor"));
    robot.Shot("Change role");
    Dialog("Save");
    Until(() => robot.Try("Editor · Active", robot.Row("guest")) is not null, "the new role in the list");
    Change("Delete…");
    Dialog("Delete");
    Until(() => robot.TryRow("guest") is null, "the account to go");
});
Step("Settings change the look at once", () =>
{
    Page("Settings");
    robot.Find("ThemeBox");
    robot.Shot("Settings");
    var theme = robot.Find("ThemeBox");
    ((ExpandCollapsePattern)theme.GetCurrentPattern(ExpandCollapsePattern.Pattern)).Expand();
    robot.Press(Wait(() => Popup("Dark"), "the choice Dark"));
    Thread.Sleep(500);
    robot.Shot("Settings, dark");
    Folder("Photos");
    Thread.Sleep(1000);
    robot.Shot("Photos, dark");
    Page("Home");
    robot.Shot("Home, dark");
});
Step("Closing the window can leave it beside the clock", () => WithTheRightsOfExplorer(() =>
{
    Page("Settings");
    robot.Press(robot.Reveal("CloseToTraySwitch"));
    var hwnd = robot.Window.Current.NativeWindowHandle;
    void Close()
    {
        Pause();
        PostMessage(hwnd, 0x10, 0, 0);
        Until(() => !IsWindowVisible(hwnd), "the window to go");
        Thread.Sleep(1500);
        if (app.HasExited) throw new ExpectationException("It closed for real.");
    }
    Close();
    // Starting it again brings the same window back.
    using (var second = asAdministrator ? Process.Start(new ProcessStartInfo(exe) { UseShellExecute = false })! : OrdinaryRights.Start(exe))
    {
        Until(() => IsWindowVisible(hwnd), "the window to come back after a second start", 20);
        if (!second.WaitForExit(10000)) throw new ExpectationException("A second one is running.");
    }
    robot.Find("CloseToTraySwitch");
    PromoteTrayIcon();
    Close();
    robot.Click(robot.TrayIcon());
    Until(() => IsWindowVisible(hwnd), "the window to come back after a click on the icon");
    robot.Find("CloseToTraySwitch");
    Close();
    robot.Click(robot.TrayIcon(), right: true);
    var exit = Wait(() => Popup("Exit"), "the menu of the icon");
    robot.Screen("The menu beside the clock");
    robot.Click(exit);
    if (!app.WaitForExit(15000)) throw new ExpectationException("It is still running.");
}));
// This changes a setting of Windows itself, so not on somebody's own PC.
if (Environment.GetEnvironmentVariable("CI") is not null) Step("It can start with Windows", () =>
{
    static string? Entry() { using var key = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Run"); return key?.GetValue("CloudHub Desktop") as string; }
    Page("Settings");
    robot.Press(robot.Reveal("StartWithWindowsSwitch"));
    Until(() => Entry()?.Contains(exe, StringComparison.OrdinalIgnoreCase) ?? false, "the entry in the registry");
    Console.WriteLine($"    {Entry()}");
    robot.Press(robot.Reveal("StartWithWindowsSwitch"));
    Until(() => Entry() is null, "the entry to go");
    Folder("Photos");
});
Step("It closes", Stop);
Step("After a restart it is still signed in", () =>
{
    Start();
    // And once more, while the first is still busy closing.
    PostMessage(robot.Window.Current.NativeWindowHandle, 0x10, 0, 0);
    Start();
    if (opened != new System.Windows.Rect(40, 30, 1360, 860)) throw new ExpectationException($"The window opened at {opened} instead of where it was.");
    robot.Find("AccountButton", 30);
    // Where it was left, and that is what it should do.
    robot.Row("Alps at dawn.jpg");
});
Step("Two-step verification is turned on with a code from a text message", () =>
{
    robot.Press("AccountButton");
    robot.Press(Wait(() => Popup("Add or manage servers…"), "the menu"));
    robot.Shot("Servers");
    SignIn(codeUrl, "editor2", "editor2-test-pass-123");
    robot.Find("AccountButton", 30);
    if (robot.Try("Users", robot.Find("Navigation")) is not null) throw new ExpectationException("An editor sees the page of the administrator.");
    Page("Account");
    robot.Press("EnableTwoFactor");
    robot.Find("PrimaryButton");
    robot.Key(Keys.A, control: true);
    robot.Type("+31612345678");
    robot.Shot("Phone number");
    robot.Press("PrimaryButton");
    robot.Find("Enter your password to continue.");
    Thread.Sleep(500);
    robot.Type("editor2-test-pass-123");
    Dialog("Continue");
    robot.Find("StageCode");
    robot.Fill("StageCode", LastCode());
    robot.Press("Confirm");
    robot.Find("RecoveryCodes");
    robot.Shot("Recovery codes");
});
Step("Signing in then takes such a code", () =>
{
    robot.Press("AccountButton");
    robot.Press(Wait(() => Popup("Sign out"), "the menu"));
    robot.Find("PasswordBox", 30);
    SignIn(codeUrl, "editor2", "editor2-test-pass-123");
    robot.Find("CodeBox", 30);
    var before = LastCode();
    if (robot.Find("SendCodeButton").Current.IsEnabled) robot.Press("SendCodeButton");
    Until(() => LastCode() != before, "a new text message");
    robot.Shot("Code");
    robot.Fill("CodeBox", LastCode());
    robot.Press("VerifyButton");
    robot.Find("AccountButton", 30);
});
Step("Somebody who may only look can't change anything", () =>
{
    robot.Press("AccountButton");
    robot.Press(Wait(() => Popup("Add or manage servers…"), "the menu"));
    SignIn(url, "viewer", "viewer-test-pass-123");
    robot.Find("AccountButton", 30);
    Folder("Documents");
    robot.Click(robot.Row("Notes.md"));
    Until(() => robot.Find("DownloadButton").Current.IsEnabled, "downloading");
    foreach (var button in new[] { "UploadButton", "NewFolderButton", "CutButton", "RenameButton", "DeleteButton", "ShareButton" })
        if (robot.Find(button).Current.IsEnabled) throw new ExpectationException($"{button} can be pressed.");
    robot.Key(Keys.Delete);
    Thread.Sleep(600);
    if (robot.Try("PrimaryButton") is not null) throw new ExpectationException("Delete does something.");
    robot.Shot("Viewer");
});
Step("It closes", Stop);
Step("Nothing crashed on the way", () =>
{
    using var log = new EventLog("Application");
    var crashes = log.Entries.Cast<EventLogEntry>().Where(e => e.TimeGenerated >= began && (e.Source is ".NET Runtime" or "Application Error") && e.Message.Contains("CloudHubDesktop")).Select(e => $"{e.TimeGenerated:HH:mm:ss} {e.Message}").ToList();
    var reports = new[] { data, Path.Combine(work, "data of the second") }.Select(f => Path.Combine(f, "errors.log")).Where(File.Exists).Select(File.ReadAllText).ToList();
    if (crashes.Count + reports.Count > 0) throw new ExpectationException(string.Join('\n', crashes.Concat(reports)));
});

Console.WriteLine();
var failed = results.Count(r => r.Problem is not null);
Console.WriteLine($"{results.Count - failed} of {results.Count} steps passed.");
return failed == 0 ? 0 : 1;

static string LastCode() => System.Text.RegularExpressions.Regex.Matches(File.ReadAllText(Environment.GetEnvironmentVariable("CLOUDHUB_TEST_SMS_LOG")!), @"\b\d{6}\b").Last().Value;

// Menus are windows of their own, over the first one.
AutomationElement? Popup(string name) => AutomationElement.RootElement.FindFirst(TreeScope.Descendants, new AndCondition(
    new PropertyCondition(AutomationElement.ProcessIdProperty, app.Id), new PropertyCondition(AutomationElement.NameProperty, name), new PropertyCondition(AutomationElement.IsOffscreenProperty, false),
    new OrCondition(new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.MenuItem), new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.ListItem), new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.RadioButton))));
