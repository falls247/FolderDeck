using System.Windows;
using System.Windows.Input;
using System.Windows.Threading;
using FolderDeck.Core.Listing;

namespace FolderDeck.Views;

/// <summary>
/// The video of a video file's preview (動画プレビューを有効化する): WPF's MediaElement (Windows' own codecs: what
/// Windows cannot play keeps the shell's frame). Muted and looping; the bar moves the position, the buttons step
/// 10 s, a click on the picture pauses / plays and a double click opens the file (<see cref="OnVideoPress"/>).
/// The picture (the shell's frame) stays until the video has opened, so a slow or failed open shows what the
/// preview showed before. One video at a time: the controller stops it when the preview closes (<see cref="StopVideo"/>).
/// </summary>
public partial class PreviewView
{
    /// <summary>One press of 10 秒戻す / 10 秒進める.</summary>
    private static readonly TimeSpan VideoStep = TimeSpan.FromSeconds(10);

    /// <summary>A video that has not opened after this is given up (a slow network folder): the picture stays.</summary>
    private static readonly TimeSpan VideoOpenTimeout = TimeSpan.FromSeconds(5);

    // Segoe Fluent Icons (Font.Icons): Play, Pause, Volume, Mute
    private const string PlayGlyph = "";
    private const string PauseGlyph = "";
    private const string VolumeGlyph = "";
    private const string MuteGlyph = "";

    /// <summary>Moves the bar and the time while the video plays (MediaElement has no position event).</summary>
    private DispatcherTimer? _videoTimer;

    /// <summary>Gives up an open that takes too long (<see cref="VideoOpenTimeout"/>).</summary>
    private DispatcherTimer? _videoOpenTimer;

    /// <summary>The bar is being set from the position (<see cref="UpdateVideoBar"/>): its ValueChanged is no seek.</summary>
    private bool _settingVideoBar;

    private bool _videoWired;
    private bool _videoPlaying;

    /// <summary>The video has opened and is shown in place of the picture: a click on it pauses, a double click opens.</summary>
    public bool IsVideoShown { get; private set; }

    /// <summary>The video opened: its length and pixel size, for the info line.</summary>
    public event Action<TimeSpan?, int, int>? VideoOpened;

    /// <summary>A shown video was stopped (it failed while playing, or the preview closes): the picture shows again.</summary>
    public event Action? VideoClosed;

    /// <summary>
    /// Starts opening <paramref name="path"/> (muted). Nothing shows until it has opened: then it takes the picture's
    /// place and plays (<see cref="OnVideoOpened"/>). A file Windows cannot play, or one that does not open in time,
    /// leaves the picture as it is.
    /// </summary>
    public void StartVideo(string path)
    {
        WireVideo();
        StopVideo();
        Video.IsMuted = true;
        Video.Source = new Uri(path);
        Video.Play();
        _videoOpenTimer!.Start();
    }

    /// <summary>Stops and releases the video (the preview closes): the file and the decoder are let go.</summary>
    public void StopVideo()
    {
        _videoTimer?.Stop();
        _videoOpenTimer?.Stop();
        if (Video.Source is not null)
        {
            Video.Stop();
            Video.Close();
            Video.Source = null;
        }

        _videoPlaying = false;
        if (IsVideoShown)
        {
            IsVideoShown = false;
            VideoPanel.Visibility = Visibility.Collapsed;
            PictureFrame.Visibility = Visibility.Visible;
            Card.Cursor = Cursors.Hand; // the whole card opens with a click again
            VideoClosed?.Invoke(); // the picture is back: a click opens the file again
        }
    }

    private void WireVideo()
    {
        if (_videoWired)
        {
            return;
        }

        _videoWired = true;
        _videoTimer = new DispatcherTimer(DispatcherPriority.Background, Dispatcher) { Interval = TimeSpan.FromMilliseconds(250) };
        _videoTimer.Tick += (_, _) => UpdateVideoBar();
        _videoOpenTimer = new DispatcherTimer(DispatcherPriority.Background, Dispatcher) { Interval = VideoOpenTimeout };
        _videoOpenTimer.Tick += (_, _) =>
        {
            _videoOpenTimer.Stop();
            if (!IsVideoShown)
            {
                StopVideo(); // the picture stays
            }
        };
        Video.MediaOpened += (_, _) => OnVideoOpened();
        Video.MediaFailed += (_, _) => StopVideo(); // a format or codec Windows lacks: the picture stays
        Video.MediaEnded += (_, _) =>
        {
            Video.Position = TimeSpan.Zero; // loop
            if (_videoPlaying)
            {
                Video.Play();
            }
        };
        VideoBack.Click += (_, _) => StepVideo(-VideoStep);
        VideoForward.Click += (_, _) => StepVideo(VideoStep);
        VideoPlay.Click += (_, _) => ToggleVideo();
        VideoMute.Click += (_, _) =>
        {
            Video.IsMuted = !Video.IsMuted;
            UpdateVideoButtons();
        };
        VideoSeek.ValueChanged += (_, e) =>
        {
            if (!_settingVideoBar && IsVideoShown)
            {
                Video.Position = TimeSpan.FromSeconds(e.NewValue); // a click on the bar or a drag of its thumb
                UpdateVideoTime();
            }
        };
    }

    private void OnVideoOpened()
    {
        _videoOpenTimer?.Stop();
        int width = Video.NaturalVideoWidth;
        int height = Video.NaturalVideoHeight;
        if (width <= 0 || height <= 0)
        {
            StopVideo(); // sound only (an .mp4 of audio): the picture stays
            return;
        }

        TimeSpan? length = Video.NaturalDuration.HasTimeSpan ? Video.NaturalDuration.TimeSpan : null;
        _settingVideoBar = true;
        VideoSeek.Maximum = Math.Max(length?.TotalSeconds ?? 0, 0.1);
        VideoSeek.SmallChange = 1;
        VideoSeek.LargeChange = VideoStep.TotalSeconds;
        _settingVideoBar = false;
        VideoSeek.IsEnabled = length is not null;
        FitVideo();
        PictureFrame.Visibility = Visibility.Collapsed;
        VideoPanel.Visibility = Visibility.Visible;
        Card.Cursor = Cursors.Arrow; // only the title opens with a click now (it keeps its hand: PreviewView.xaml)
        IsVideoShown = true;
        _videoPlaying = true;
        UpdateVideoButtons();
        UpdateVideoBar();
        _videoTimer!.Start();
        VideoOpened?.Invoke(length, width, height);
    }

    /// <summary>
    /// The video's size: the picture area's width (the card's inner width), as tall as its aspect ratio makes it, up to
    /// <see cref="BodyMaxHeight"/> less the bar (then narrower). Also when the フリー size is dragged (<see cref="ApplySize"/>).
    /// </summary>
    private void FitVideo()
    {
        int width = Video.NaturalVideoWidth;
        int height = Video.NaturalVideoHeight;
        if (width <= 0 || height <= 0)
        {
            return;
        }

        double maxHeight = Math.Max(40, BodyMaxHeight - VideoBarHeight);
        double w = ImageWidth;
        double h = w * height / width;
        if (h > maxHeight)
        {
            (w, h) = (maxHeight * width / height, maxHeight);
        }

        Video.Width = Math.Floor(w);
        Video.Height = Math.Floor(h);
        VideoBar.Width = ImageWidth; // the bar keeps the full width under a narrow (portrait) video
    }

    /// <summary>The bar under the video: its buttons' height and the gap above it (PreviewView.xaml).</summary>
    private const double VideoBarHeight = 24 + 6;

    private void ToggleVideo()
    {
        if (!IsVideoShown)
        {
            return;
        }

        _videoPlaying = !_videoPlaying;
        if (_videoPlaying)
        {
            Video.Play();
            _videoTimer?.Start();
        }
        else
        {
            Video.Pause();
            _videoTimer?.Stop();
        }

        UpdateVideoButtons();
        UpdateVideoBar();
    }

    private void StepVideo(TimeSpan step)
    {
        if (!IsVideoShown)
        {
            return;
        }

        var to = Video.Position + step;
        if (Video.NaturalDuration.HasTimeSpan && to > Video.NaturalDuration.TimeSpan)
        {
            to = Video.NaturalDuration.TimeSpan;
        }

        Video.Position = to < TimeSpan.Zero ? TimeSpan.Zero : to;
        UpdateVideoBar();
    }

    private void UpdateVideoButtons()
    {
        VideoPlay.Content = _videoPlaying ? PauseGlyph : PlayGlyph;
        VideoPlay.ToolTip = _videoPlaying ? "一時停止（映像のクリックでも）" : "再生（映像のクリックでも）";
        AutomationPropertiesName(VideoPlay, _videoPlaying ? "一時停止" : "再生");
        VideoMute.Content = Video.IsMuted ? MuteGlyph : VolumeGlyph;
        VideoMute.ToolTip = Video.IsMuted ? "音を出す" : "音を消す";
        AutomationPropertiesName(VideoMute, Video.IsMuted ? "音を出す" : "音を消す");
    }

    private static void AutomationPropertiesName(DependencyObject element, string name) =>
        System.Windows.Automation.AutomationProperties.SetName(element, name);

    private void UpdateVideoBar()
    {
        if (!IsVideoShown)
        {
            return;
        }

        _settingVideoBar = true;
        VideoSeek.Value = Math.Min(Video.Position.TotalSeconds, VideoSeek.Maximum);
        _settingVideoBar = false;
        UpdateVideoTime();
    }

    private void UpdateVideoTime()
    {
        TimeSpan? length = Video.NaturalDuration.HasTimeSpan ? Video.NaturalDuration.TimeSpan : null;
        VideoTime.Text = length is { } l ? $"{VideoTimes.Format(Video.Position, l)} / {VideoTimes.Format(l, l)}" : VideoTimes.Format(Video.Position, Video.Position);
    }

    /// <summary>
    /// A press inside the card while the video is shown: on the bar, its own (no click, no drag of the file); on the
    /// picture, a single click pauses / plays on release and a double click opens the file; on the title, the card's
    /// (one click opens); anywhere else, nothing. Returns whether it decided
    /// the press (the card's handler then does nothing more with it). Pressing and moving still drags the file out.
    /// </summary>
    private bool OnVideoPress(MouseButtonEventArgs e)
    {
        _videoClick = false;
        if (!IsVideoShown || e.OriginalSource is not DependencyObject source)
        {
            return false;
        }

        if (RenameEditor.IsWithin(source, VideoBar))
        {
            _pressed = false;
            return true;
        }

        if (!RenameEditor.IsWithin(source, VideoHost))
        {
            if (RenameEditor.IsWithin(source, TitleText))
            {
                return false; // the title still opens the file with one click
            }

            // the rest of the card (the info line, the gaps around the video and the bar, the padding) does nothing:
            // a click that misses a button of the bar must not open the file
            _pressed = false;
            e.Handled = true;
            return true;
        }

        e.Handled = true;
        if (e.ClickCount >= 2)
        {
            _pressed = false;
            _videoClick = false;
            Clicked?.Invoke(this); // ダブルクリックで開く
            return true;
        }

        _pressed = true; // may still become a drag (TryStartDrag)
        _videoClick = true;
        _pressedAt = e.GetPosition(Card);
        return true;
    }

    /// <summary>The press on the picture of a shown video: its release pauses / plays instead of opening the file.</summary>
    private bool _videoClick;

    /// <summary>The release after <see cref="OnVideoPress"/>: true when it was the video's (pause / play).</summary>
    private bool OnVideoRelease()
    {
        if (!_videoClick)
        {
            return false;
        }

        _videoClick = false;
        if (_pressed)
        {
            _pressed = false;
            ToggleVideo();
        }

        return true;
    }

    // ---- animated GIF -----------------------------------------------------------------------

    /// <summary>
    /// Plays an animated GIF's composed frames (GifAnimation.Load) in the picture, looping, in place of its still picture: an
    /// animation of the picture's Source (it wins over the binding to the model's Image while it runs). The picture's zoom and
    /// panning stay as for any picture, and a click still opens the file.
    /// </summary>
    public void StartGif(IReadOnlyList<FolderDeck.Shell.GifAnimation.Frame> frames)
    {
        var animation = new System.Windows.Media.Animation.ObjectAnimationUsingKeyFrames
        {
            RepeatBehavior = System.Windows.Media.Animation.RepeatBehavior.Forever,
        };
        var at = TimeSpan.Zero;
        foreach (var frame in frames)
        {
            animation.KeyFrames.Add(new System.Windows.Media.Animation.DiscreteObjectKeyFrame(
                frame.Picture, System.Windows.Media.Animation.KeyTime.FromTimeSpan(at)));
            at += frame.Delay;
        }

        animation.Duration = new Duration(at);
        animation.Freeze();
        Picture.BeginAnimation(System.Windows.Controls.Image.SourceProperty, animation);
        IsGifPlaying = true;
    }

    /// <summary>Stops the GIF (the preview closes): the picture is the model's still one again, and the frames can be collected.</summary>
    public void StopGif()
    {
        if (IsGifPlaying)
        {
            Picture.BeginAnimation(System.Windows.Controls.Image.SourceProperty, null);
            IsGifPlaying = false;
        }
    }

    /// <summary>An animated GIF plays in the picture (<see cref="StartGif"/>).</summary>
    public bool IsGifPlaying { get; private set; }
}
