using CloudHub.Core.Helpers;
using CloudHub.Core.Models;
using CloudHub.Core.ViewModels;
using CloudHub.Desktop.Platform;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Xaml.Input;
using Windows.Media;
using Windows.Media.Core;
using Windows.Media.Playback;
using Windows.System;
using DispatcherQueueTimer = Microsoft.UI.Dispatching.DispatcherQueueTimer;

namespace CloudHub.Desktop.Views.Viewers;

/// <summary>Films and music, played by Windows out of the parts of the file it asks for.</summary>
public sealed partial class MediaPane : UserControl, IPane
{
    private static readonly double[] Speeds = [0.5, 0.75, 1, 1.25, 1.5, 1.75, 2];
    private readonly DispatcherQueueTimer _tick;
    private ViewerViewModel? _viewer;
    private MediaPlayer? _player;
    private MediaPlaybackItem? _item;
    private Exception? _broken;
    private bool _following, _wanted;
    private double _speed = 1;
    private DateTime _touched, _kept;

    public MediaPane()
    {
        InitializeComponent();
        _tick = DispatcherQueue.CreateTimer();
        _tick.Interval = TimeSpan.FromMilliseconds(200);
        _tick.Tick += (_, _) => Follow();
        // The slider keeps the arrow keys for itself; here they jump ten and thirty seconds, wherever the focus is.
        Seek.PreviewKeyDown += (_, e) => e.Handled = e.Key is VirtualKey.Left or VirtualKey.Right && HandleKey(e.Key);
    }

    private MediaPlaybackSession? Session => _player?.PlaybackSession;
    private bool IsPlaying => Session?.PlaybackState is MediaPlaybackState.Playing or MediaPlaybackState.Buffering or MediaPlaybackState.Opening;

    public Task ShowAsync(ViewerViewModel viewer)
    {
        _viewer = viewer;
        var entry = viewer.Current!;
        _broken = null;
        _wanted = true;
        viewer.PropertyChanged += OnViewerChanged;
        Song.Visibility = viewer.IsAudio ? Visibility.Visible : Visibility.Collapsed;
        Screen.Visibility = viewer.IsVideo ? Visibility.Visible : Visibility.Collapsed;
        FullScreenButton.Visibility = Screen.Visibility;
        ShowTrack();

        var player = new MediaPlayer { AutoPlay = false, Volume = viewer.Volume, AudioCategory = viewer.IsVideo ? MediaPlayerAudioCategory.Movie : MediaPlayerAudioCategory.Media };
        var item = new MediaPlaybackItem(MediaSource.CreateFromStream(new RangedStream(viewer.OpenFile(), FileTypes.MediaType(entry.Name), e => _broken = e), FileTypes.MediaType(entry.Name)));
        (_player, _item) = (player, item);
        // These come from the player's own threads, and may come after the next file was opened.
        void When(Action action) => DispatcherQueue.TryEnqueue(() => { if (_player == player) action(); });
        player.MediaOpened += (_, _) => When(OnOpened);
        player.MediaFailed += (_, args) => { var (error, code) = (args.Error, args.ExtendedErrorCode); When(() => OnFailed(error, code)); };
        player.MediaEnded += (_, _) => When(OnEnded);
        player.PlaybackSession.PlaybackStateChanged += (_, _) => When(ShowState);
        player.CommandManager.NextBehavior.EnablingRule = player.CommandManager.PreviousBehavior.EnablingRule = MediaCommandEnablingRule.Always;
        player.CommandManager.NextReceived += (_, args) => { args.Handled = true; When(() => viewer.NextCommand.Execute(null)); };
        player.CommandManager.PreviousReceived += (_, args) => { args.Handled = true; When(() => viewer.PreviousCommand.Execute(null)); };
        VolumeSlider.Value = viewer.Volume * 100;
        ShowVolume();
        ShowDisplay();
        if (viewer.IsVideo) Screen.SetMediaPlayer(player);
        player.Source = item;
        _tick.Start();
        Touch();
        _ = viewer.IsVideo ? viewer.LoadSubtitlesAsync() : viewer.LoadTrackAsync();
        return Task.CompletedTask;
    }

    private void OnOpened()
    {
        if (_viewer is not { } viewer || Session is not { } session) return;
        viewer.IsLoading = false;
        var length = session.NaturalDuration;
        viewer.Measure = (session.NaturalVideoWidth > 0 ? $"{session.NaturalVideoWidth} × {session.NaturalVideoHeight}, " : "") + Format.Clock(length);
        _following = true;
        Seek.Maximum = Math.Max(1, length.TotalSeconds);
        _following = false;
        LengthText.Text = Format.Clock(length);
        if (viewer.IsVideo) WarnAboutPicture();
        if (viewer.ResumeAt is { } at && at < length) session.Position = at;
        session.PlaybackRate = _speed;
        // Paused while it was still opening? Then it stays paused.
        if (_wanted) _player!.Play();
        ShowState();
    }

    /// <summary>A film whose sound can be decoded and whose picture can't is "opened" to Windows. Say so.</summary>
    private void WarnAboutPicture()
    {
        if (_item is null) return;
        foreach (var track in _item.VideoTracks)
            if (track.SupportInfo.DecoderStatus is MediaDecoderStatus.UnsupportedSubtype or MediaDecoderStatus.UnsupportedEncoderProperties)
            {
                NoPicture.Message = $"Only the sound can be played: Windows has no decoder for this picture ({track.GetEncodingProperties().Subtype}). {Extensions}";
                NoPicture.IsOpen = true;
                return;
            }
    }

    private const string Extensions = "The Microsoft Store has extensions for HEVC, AV1, VP9 and MPEG-2 video. You can also download the film and open it in another player.";

    private void OnFailed(MediaPlayerError error, Exception? code)
    {
        if (_viewer is not { } viewer) return;
        _tick.Stop();
        Keep();
        // A device without speakers fails the same way as an unknown codec; the code tells them apart.
        viewer.Fail(_broken ?? new Exception(), code?.HResult == unchecked((int)0xC00D36FA)
            ? "Windows has no speakers or headphones to play this on. Connect some and try again."
            : error == MediaPlayerError.SourceNotSupported ? $"Windows has no decoder for this {FileTypes.ExtensionOf(viewer.Title).ToUpperInvariant()} file. {(viewer.IsVideo ? Extensions : "Download it to open it in another player.")}"
            : "The player stopped because this file can't be read further. It may be damaged.");
        ShowState();
    }

    private void OnEnded()
    {
        if (_viewer is not { } viewer) return;
        Keep();
        if (viewer.IsAudio && viewer.NextOfKind()) return;
        _wanted = false;
        ShowState();
        Touch();
    }

    // ---- Following what plays ----

    private void Follow()
    {
        if (_viewer is not { } viewer || Session is not { } session) return;
        var at = session.Position;
        _following = true;
        Seek.Value = at.TotalSeconds;
        _following = false;
        AtText.Text = Format.Clock(at);
        if (viewer.IsVideo) viewer.ShowSubtitleAt(at);
        if (IsPlaying && DateTime.UtcNow - _kept > TimeSpan.FromSeconds(5)) Keep();
        if (viewer.IsVideo && IsPlaying && Bar.Opacity > 0 && DateTime.UtcNow - _touched > TimeSpan.FromSeconds(3) && !AnyMenuOpen && !viewer.HasError) ShowBar(false);
    }

    private bool AnyMenuOpen => SubtitleMenu.IsOpen || SpeedMenu.IsOpen;

    private void Keep()
    {
        if (_viewer is not { } viewer || Session is not { } session || session.NaturalDuration <= TimeSpan.Zero) return;
        _kept = DateTime.UtcNow;
        viewer.KeepPosition(session.Position, session.NaturalDuration);
    }

    private void ShowState()
    {
        if (_viewer is not { } viewer) return;
        PlayIcon.Glyph = IsPlaying ? "\uF8AE" : "\uF5B0";
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(PlayButton, IsPlaying ? "Pause" : "Play");
        Waiting.IsActive = Session?.PlaybackState == MediaPlaybackState.Buffering && !viewer.IsLoading;
        Native.KeepScreenOn(IsPlaying && viewer.IsVideo);
        viewer.Playing(IsPlaying);
        if (!IsPlaying) Touch();
    }

    private void OnViewerChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(ViewerViewModel.Track)) { ShowTrack(); ShowDisplay(); }
        if (e.PropertyName is nameof(ViewerViewModel.HasSubtitles)) SubtitleButton.Visibility = _viewer!.HasSubtitles ? Visibility.Visible : Visibility.Collapsed;
        if (e.PropertyName is nameof(ViewerViewModel.SubtitleLine))
        {
            SubtitleText.Text = _viewer!.SubtitleLine;
            SubtitleBox.Visibility = SubtitleText.Text.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
        }
    }

    private void ShowTrack()
    {
        if (_viewer is not { } viewer) return;
        SongTitle.Text = viewer.Track.Title;
        SongArtist.Text = string.Join(" · ", new[] { viewer.Track.Artist, viewer.Track.Album }.Where(t => t.Length > 0));
    }

    /// <summary>What the media keys' pop-up of Windows says.</summary>
    private void ShowDisplay()
    {
        if (_item is not { } item || _viewer is not { } viewer) return;
        var display = item.GetDisplayProperties();
        display.Type = viewer.IsVideo ? MediaPlaybackType.Video : MediaPlaybackType.Music;
        if (viewer.IsVideo) display.VideoProperties.Title = viewer.Title;
        else (display.MusicProperties.Title, display.MusicProperties.Artist, display.MusicProperties.AlbumTitle) = (viewer.Track.Title, viewer.Track.Artist, viewer.Track.Album);
        item.ApplyDisplayProperties(display);
    }

    // ---- Controls ----

    private void OnPlay(object sender, RoutedEventArgs e) => PlayOrPause();
    private void PlayOrPause()
    {
        if (_player is not { } player || Session is not { } session) return;
        if (IsPlaying) { _wanted = false; player.Pause(); Keep(); return; }
        _wanted = true;
        if (session.NaturalDuration > TimeSpan.Zero && session.Position >= session.NaturalDuration - TimeSpan.FromMilliseconds(300)) session.Position = TimeSpan.Zero;
        player.Play();
    }

    private void Jump(double seconds)
    {
        if (Session is not { NaturalDuration.Ticks: > 0 } session) return;
        session.Position = TimeSpan.FromSeconds(Math.Clamp(session.Position.TotalSeconds + seconds, 0, session.NaturalDuration.TotalSeconds));
        Touch();
        Follow();
    }

    private void OnBack(object sender, RoutedEventArgs e) => Jump(-10);
    private void OnForward(object sender, RoutedEventArgs e) => Jump(30);
    private void OnSeek(object sender, RangeBaseValueChangedEventArgs e)
    {
        if (!_following && Session is { NaturalDuration.Ticks: > 0 } session) session.Position = TimeSpan.FromSeconds(e.NewValue);
        Touch();
    }

    private void OnVolume(object sender, RangeBaseValueChangedEventArgs e)
    {
        if (_player is null || _viewer is null) return;
        _viewer.Volume = _player.Volume = e.NewValue / 100;
        _player.IsMuted = false;
        ShowVolume();
        Touch();
    }

    private void OnMute(object sender, RoutedEventArgs e) => Mute();
    private void Mute()
    {
        if (_player is null) return;
        _player.IsMuted = !_player.IsMuted;
        ShowVolume();
    }

    private void ShowVolume()
    {
        var silent = _player is null || _player.IsMuted || _player.Volume <= 0;
        VolumeIcon.Glyph = silent ? "\uE74F" : _player!.Volume < 0.34 ? "\uE993" : _player.Volume < 0.67 ? "\uE994" : "\uE995";
        Microsoft.UI.Xaml.Automation.AutomationProperties.SetName(VolumeButton, silent ? "Sound on" : "Mute");
    }

    private void OnSpeedMenuOpening(object? sender, object e)
    {
        SpeedMenu.Items.Clear();
        foreach (var speed in Speeds)
        {
            var item = new RadioMenuFlyoutItem { Text = speed == 1 ? "Normal" : $"{speed:0.##}×", GroupName = "speed", IsChecked = speed == _speed };
            item.Click += (_, _) => SetSpeed(speed);
            SpeedMenu.Items.Add(item);
        }
    }

    private void SetSpeed(double speed)
    {
        _speed = speed;
        if (Session is { } session) session.PlaybackRate = speed;
        SpeedButton.Content = $"{speed:0.##}×";
    }

    private void OnSubtitleMenuOpening(object? sender, object e)
    {
        if (_viewer is not { } viewer) return;
        SubtitleMenu.Items.Clear();
        var none = new RadioMenuFlyoutItem { Text = "Off", GroupName = "subtitles", IsChecked = viewer.Subtitle is null };
        none.Click += (_, _) => _ = viewer.ChooseSubtitleAsync(null);
        SubtitleMenu.Items.Add(none);
        foreach (var track in viewer.Subtitles)
        {
            var item = new RadioMenuFlyoutItem { Text = track.Label, GroupName = "subtitles", IsChecked = viewer.Subtitle == track };
            item.Click += (_, _) => _ = viewer.ChooseSubtitleAsync(track);
            SubtitleMenu.Items.Add(item);
        }
    }

    private void OnFullScreen(object sender, RoutedEventArgs e) => ToggleFullScreen();
    internal void ToggleFullScreen()
    {
        if (_viewer?.IsVideo != true) return;
        App.Window.SetFullScreen(!App.Window.IsFullScreen);
        ShowFullScreen();
    }

    internal void ShowFullScreen() => FullScreenIcon.Glyph = App.Window.IsFullScreen ? "\uE73F" : "\uE740";

    // ---- The controls go away while a film plays ----

    /// <summary>The bar appears or goes; the viewer's own bar follows it on a full screen.</summary>
    internal event Action<bool>? BarShown;

    private void Touch() { _touched = DateTime.UtcNow; ShowBar(true); }

    private void ShowBar(bool show)
    {
        Bar.Opacity = show ? 1 : 0;
        Bar.IsHitTestVisible = show;
        ProtectedCursor = show ? null : HiddenCursor.Value;
        SubtitleBox.Margin = new Thickness(32, 0, 32, show ? 120 : 48);
        BarShown?.Invoke(show);
    }

    /// <summary>A cursor that is not there. WinUI has none, but a disposed one is drawn as nothing.</summary>
    private static readonly Lazy<Microsoft.UI.Input.InputCursor> HiddenCursor = new(() =>
    {
        var cursor = Microsoft.UI.Input.InputSystemCursor.Create(Microsoft.UI.Input.InputSystemCursorShape.Arrow);
        cursor.Dispose();
        return cursor;
    });

    private Windows.Foundation.Point _pointer;
    private void OnPointerMoved(object sender, PointerRoutedEventArgs e)
    {
        // Moving things under a pointer that lies still counts as movement to XAML, not to a person.
        var at = e.GetCurrentPoint(Stage).Position;
        if (at == _pointer) return;
        _pointer = at;
        Touch();
    }

    private void OnPointerExited(object sender, PointerRoutedEventArgs e) => _touched = DateTime.UtcNow - TimeSpan.FromSeconds(2);
    private void OnScreenTapped(object sender, TappedRoutedEventArgs e)
    {
        // A finger shows the controls first; a mouse has already shown them by moving.
        if (e.PointerDeviceType == Microsoft.UI.Input.PointerDeviceType.Mouse || Bar.Opacity > 0) PlayOrPause();
        Touch();
    }
    private void OnScreenDoubleTapped(object sender, DoubleTappedRoutedEventArgs e) { PlayOrPause(); ToggleFullScreen(); }

    public bool HandleKey(VirtualKey key)
    {
        switch (key)
        {
            case VirtualKey.Space or VirtualKey.K: PlayOrPause(); Touch(); return true;
            case VirtualKey.Left: Jump(-10); return true;
            case VirtualKey.Right: Jump(30); return true;
            case VirtualKey.Up: VolumeSlider.Value += 5; return true;
            case VirtualKey.Down: VolumeSlider.Value -= 5; return true;
            case VirtualKey.M: Mute(); Touch(); return true;
            case VirtualKey.F or VirtualKey.F11: ToggleFullScreen(); return true;
            default: return false;
        }
    }

    public void Clear()
    {
        _tick.Stop();
        Keep();
        if (_viewer is { } viewer) { viewer.PropertyChanged -= OnViewerChanged; viewer.Playing(false); }
        Native.KeepScreenOn(false);
        var (player, item) = (_player, _item);
        (_viewer, _player, _item) = (null, null, null);
        Screen.SetMediaPlayer(null);
        if (player is not null)
        {
            player.Pause();
            player.Source = null;
            item?.Source.Dispose();
            player.Dispose();
        }
        _following = true;
        Seek.Value = 0;
        _following = false;
        (AtText.Text, LengthText.Text, SubtitleText.Text) = ("0:00", "0:00", "");
        SubtitleBox.Visibility = SubtitleButton.Visibility = Visibility.Collapsed;
        (NoPicture.IsOpen, Waiting.IsActive) = (false, false);
        ShowBar(true);
    }
}
