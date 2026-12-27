using System.Runtime.InteropServices.WindowsRuntime;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Media.Imaging;
using Windows.Foundation;
using Windows.Media.Core;
using Windows.Media.Playback;
using Windows.Storage.Streams;
namespace CloudHub.Desktop;

/// <summary>Temporary: proves on real Windows what the design depends on.</summary>
public sealed partial class SpikeWindow : Window
{
    private readonly string _dir = Environment.GetEnvironmentVariable("SPIKE_DIR") ?? AppContext.BaseDirectory;
    public SpikeWindow() { InitializeComponent(); _ = RunAsync(); }
    private void Say(string s) { Log.Text += s + "\n"; File.AppendAllText(Path.Combine(_dir, "spike.log"), s + "\n"); }
    private async Task Try(string name, Func<Task<string>> f)
    {
        try { Say($"{name}: {await f()}"); } catch (Exception e) { Say($"{name}: FAILED {e.GetType().Name} 0x{e.HResult:X8} {e.Message}"); }
    }
    private async Task RunAsync()
    {
        Say($"os {Environment.OSVersion.Version}");
        foreach (var ext in new[] { "webp", "avif", "jpg" })
            await Try(ext, async () =>
            {
                var bmp = new BitmapImage();
                await bmp.SetSourceAsync(new FileRas(Path.Combine(_dir, "t." + ext), "image/" + ext));
                if (ext != "avif") Webp.Source = bmp;
                return $"{bmp.PixelWidth}x{bmp.PixelHeight}";
            });
        await Try("pdf", async () =>
        {
            var doc = await Windows.Data.Pdf.PdfDocument.LoadFromStreamAsync(new FileRas(Path.Combine(_dir, "t.pdf"), "application/pdf"));
            using var page = doc.GetPage(0); using var ms = new InMemoryRandomAccessStream();
            await page.RenderToStreamAsync(ms); var b = new BitmapImage(); await b.SetSourceAsync(ms); Pdf.Source = b;
            return $"{doc.PageCount} pages";
        });
        await Try("notify", () =>
        {
            var m = Microsoft.Windows.AppNotifications.AppNotificationManager.Default;
            var s = $"supported={Microsoft.Windows.AppNotifications.AppNotificationManager.IsSupported()}";
            m.NotificationInvoked += (_, _) => { }; m.Register();
            var n = new Microsoft.Windows.AppNotifications.Builder.AppNotificationBuilder().AddText("hello").BuildNotification(); m.Show(n);
            return Task.FromResult($"{s} id={n.Id} setting={m.Setting}");
        });
        await Try("toast", async () =>
        {
            const string id = "TippieNL.CloudHubDesktop";
            using (var k = Microsoft.Win32.Registry.CurrentUser.CreateSubKey(@"Software\Classes\AppUserModelId\" + id)) k.SetValue("DisplayName", "CloudHub Desktop");
            var xml = new Windows.Data.Xml.Dom.XmlDocument();
            xml.LoadXml("<toast launch='x'><visual><binding template='ToastGeneric'><text>Upload finished</text><text>film.mp4</text></binding></visual></toast>");
            var notifier = Windows.UI.Notifications.ToastNotificationManager.CreateToastNotifier(id);
            var failed = ""; var t = new Windows.UI.Notifications.ToastNotification(xml) { Tag = "t" };
            t.Failed += (_, e) => failed = e.ErrorCode.Message;
            notifier.Show(t); await Task.Delay(1500);
            return $"setting={notifier.Setting} history={Windows.UI.Notifications.ToastNotificationManager.History.GetHistory(id).Count} failed={failed}";
        });
        foreach (var f in new[] { "t.mp3", "t.mp4" })
            await Try(f, async () =>
            {
                var stream = new FileRas(Path.Combine(_dir, f), f.EndsWith("mp4") ? "video/mp4" : "audio/mpeg");
                var p = new MediaPlayer { IsMuted = true }; var done = new TaskCompletionSource<string>();
                p.MediaOpened += (a, _) => done.TrySetResult($"opened {a.PlaybackSession.NaturalDuration} {a.PlaybackSession.NaturalVideoWidth}x{a.PlaybackSession.NaturalVideoHeight}");
                p.MediaFailed += (_, e) => done.TrySetResult($"FAILED {e.Error} 0x{e.ExtendedErrorCode?.HResult:X8} {e.ErrorMessage}");
                p.Source = MediaSource.CreateFromStream(stream, stream.ContentType); Player.SetMediaPlayer(p); p.Play();
                var r = await Task.WhenAny(done.Task, Task.Delay(15000)) == done.Task ? done.Task.Result : "timeout";
                await Task.Delay(1500); var pos = p.PlaybackSession.Position; p.PlaybackSession.Position = TimeSpan.FromSeconds(3); await Task.Delay(1200);
                return $"{r}; pos {pos}; after seek {p.PlaybackSession.Position}; reads {stream.Reads} clones {stream.Clones}";
            });
        Say("done");
    }
}

/// <summary>A C# IRandomAccessStream with asynchronous reads, as the HTTP one will be.</summary>
public sealed partial class FileRas(string path, string type) : IRandomAccessStreamWithContentType
{
    private readonly byte[] _data = File.ReadAllBytes(path);
    private ulong _pos;
    public int Reads, Clones;
    public string ContentType => type;
    public bool CanRead => true; public bool CanWrite => false;
    public ulong Position => _pos;
    public ulong Size { get => (ulong)_data.Length; set => throw new NotSupportedException(); }
    public void Seek(ulong position) => _pos = position;
    public IRandomAccessStream CloneStream() { Clones++; return new FileRas(path, type); }
    public IInputStream GetInputStreamAt(ulong position) { Clones++; var c = new FileRas(path, type); c.Seek(position); return c; }
    public IOutputStream GetOutputStreamAt(ulong position) => throw new NotSupportedException();
    public IAsyncOperationWithProgress<IBuffer, uint> ReadAsync(IBuffer buffer, uint count, InputStreamOptions options) =>
        AsyncInfo.Run<IBuffer, uint>(async (_, _) =>
        {
            await Task.Delay(1).ConfigureAwait(false); Interlocked.Increment(ref Reads);
            var n = (int)Math.Min(count, (ulong)_data.Length - Math.Min(_pos, (ulong)_data.Length));
            _data.AsSpan((int)_pos, n).ToArray().CopyTo(buffer); buffer.Length = (uint)n; _pos += (ulong)n; return buffer;
        });
    public IAsyncOperationWithProgress<uint, uint> WriteAsync(IBuffer buffer) => throw new NotSupportedException();
    public IAsyncOperation<bool> FlushAsync() => throw new NotSupportedException();
    public void Dispose() { }
}
