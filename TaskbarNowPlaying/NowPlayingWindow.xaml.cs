using System.Windows;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace Nowline;

public partial class NowPlayingWindow : Window
{
    public event Action? Clicked;
    public event Action? PreviousRequested;
    public event Action? PlayPauseRequested;
    public event Action? NextRequested;
    /// <summary>必要な幅が変わった（曲が変わった）。</summary>
    public event Action? SizeNeedChanged;

    // NowPlayingWindow.xaml の余白・部品の幅（論理px）
    const double FixedPartsWidth = 2 + 5 + 30 + 8 + 4 + 6 + 4; // 枠 + 左余白 + ジャケット + 間 + 文字の右余白 + 右余白 + ゆとり
    /// <summary>今の曲名・アーティスト名を出すのに必要な幅を min〜max に収めたもの。max を超える分は流して見せる。</summary>
    public double DesiredWidthDip(double min, double max)
    {
        double text = Math.Max(TitleText.TextWidth, ArtistText.TextWidth);
        double w = FixedPartsWidth + text;
        return Math.Clamp(Math.Ceiling(w), min, Math.Max(min, max));
    }

    public IntPtr Handle { get; }

    bool _playing = true;
    bool _hover;
    BitmapSource? _art;

    public NowPlayingWindow()
    {
        InitializeComponent();
        Handle = new WindowInteropHelper(this).EnsureHandle();
        Native.MakeOverlayWindow(Handle);
        // 角丸の外にジャケット背景がはみ出さないように切り抜く
        Clipper.SizeChanged += (_, e) => Clipper.Clip = new RectangleGeometry(new Rect(e.NewSize), 7, 7);

        if (Environment.GetCommandLineArgs().Contains("--trace"))
        {
            HwndSource.FromHwnd(Handle).AddHook((IntPtr h, int msg, IntPtr w, IntPtr l, ref bool handled) =>
            {
                if (msg is 0x0084 or 0x0200 or 0x0201 or 0x0202 or 0x0021 or 0x02A3 or 0x0112 or 0x0313 or 0x00A1)
                    Log.Write($"trace msg=0x{msg:X4} w=0x{w.ToInt64():X} l=0x{l.ToInt64():X}");
                return IntPtr.Zero;
            });
            MouseEnter += (_, _) => Log.Write("trace WPF MouseEnter");
            PreviewMouseDown += (_, _) => Log.Write("trace WPF MouseDown");
        }
    }

    internal void SetTrack(TrackInfo? t)
    {
        if (t == null) return;
        // YouTube などの "歌手 - 曲名 (Official Video)" は、曲名と歌手名に直して見せる
        var (title, artist, isVideo) = LyricsService.CleanForSearch(t.Title, t.Artist);
        if (!isVideo) (title, artist) = (t.Title, t.Artist);
        TitleText.Text = string.IsNullOrWhiteSpace(title) ? "(タイトルなし)" : title;
        ArtistText.Text = artist;

        if (!ReferenceEquals(t.Art, _art))
        {
            _art = t.Art;
            if (_art != null)
            {
                ArtBorder.Background = new ImageBrush(_art) { Stretch = Stretch.UniformToFill };
                ArtPlaceholder.Visibility = Visibility.Collapsed;
                ArtBackground.Source = ArtBlur.Make(_art);
                Dim.Background = new SolidColorBrush(Color.FromArgb(0xA6, 0, 0, 0));
            }
            else
            {
                ArtBorder.Background = new SolidColorBrush(Color.FromArgb(0x30, 0x80, 0x80, 0x80));
                ArtPlaceholder.Visibility = Visibility.Visible;
                ArtBackground.Source = null;
                Dim.Background = Brushes.Transparent;
            }
        }

        _playing = t.IsPlaying;
        PlayPauseButton.Content = _playing ? "" : "";
        UpdateOpacity();
        SizeNeedChanged?.Invoke();
    }

    /// <summary>テーマに関係なく、暗い背景に白い文字で出す（歌詞パネルと揃える）。</summary>
    internal void ApplyTheme(bool light)
    {
    }

    // 一時停止中は中身だけ薄くする
    void UpdateOpacity() => Body.Opacity = _playing || _hover ? 1.0 : 0.55;

    void Root_MouseEnter(object sender, MouseEventArgs e)
    {
        _hover = true;
        HoverTint.Visibility = Visibility.Visible;
        Controls.Visibility = Visibility.Visible;
        UpdateOpacity();
    }

    void Root_MouseLeave(object sender, MouseEventArgs e)
    {
        _hover = false;
        HoverTint.Visibility = Visibility.Collapsed;
        Controls.Visibility = Visibility.Collapsed;
        UpdateOpacity();
    }

    void Root_Click(object sender, MouseButtonEventArgs e) => Clicked?.Invoke();

    /// <summary>右クリック（メニューを出す）。</summary>
    public event Action<UIElement>? MenuRequested;
    void Root_RightClick(object sender, MouseButtonEventArgs e)
    {
        e.Handled = true;
        MenuRequested?.Invoke(Root);
    }

    // ───────── シークバー ─────────

    /// <summary>シークバーで位置を選んだ（0〜1）。</summary>
    public event Action<double>? SeekRequested;

    TimeSpan _duration;
    bool _seekHover, _dragging;

    /// <summary>再生位置を表示に反映する（ドラッグ中は触らない）。</summary>
    internal void SetProgress(TimeSpan position, TimeSpan duration, bool canSeek)
    {
        _duration = duration;
        bool show = duration > TimeSpan.Zero;
        SeekArea.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
        SeekArea.IsHitTestVisible = canSeek;
        if (!show || _dragging) return;
        double frac = Math.Clamp(position.TotalSeconds / duration.TotalSeconds, 0, 1);
        SeekFill.Width = frac * SeekArea.ActualWidth;
        if (_seekHover) TimeText.Text = $"{Fmt(position)} / {Fmt(duration)}";
    }

    static string Fmt(TimeSpan t) => t.TotalHours >= 1 ? t.ToString(@"h\:mm\:ss") : $"{(int)t.TotalMinutes}:{t.Seconds:00}";

    double FracAt(MouseEventArgs e) => SeekArea.ActualWidth <= 0 ? 0 : Math.Clamp(e.GetPosition(SeekArea).X / SeekArea.ActualWidth, 0, 1);

    void SetSeekLook(bool big)
    {
        SeekTrack.Height = SeekFill.Height = big ? 4 : 2;
        TimeText.Visibility = big ? Visibility.Visible : Visibility.Collapsed;
        ArtistText.Visibility = big ? Visibility.Hidden : Visibility.Visible;
    }

    void Seek_Enter(object sender, MouseEventArgs e)
    {
        _seekHover = true;
        SetSeekLook(true);
        Preview(FracAt(e));
    }

    void Seek_Leave(object sender, MouseEventArgs e)
    {
        _seekHover = false;
        if (!_dragging) SetSeekLook(false);
    }

    void Preview(double frac)
    {
        var at = TimeSpan.FromSeconds(_duration.TotalSeconds * frac);
        TimeText.Text = $"{Fmt(at)} / {Fmt(_duration)}";
    }

    void Seek_Down(object sender, MouseButtonEventArgs e)
    {
        _dragging = true;
        SeekArea.CaptureMouse();
        SeekFill.Width = FracAt(e) * SeekArea.ActualWidth;
        Preview(FracAt(e));
        e.Handled = true;
    }

    void Seek_Move(object sender, MouseEventArgs e)
    {
        if (_dragging) SeekFill.Width = FracAt(e) * SeekArea.ActualWidth;
        if (_dragging || _seekHover) Preview(FracAt(e));
    }

    void Seek_Up(object sender, MouseButtonEventArgs e)
    {
        e.Handled = true; // 歌詞パネルの開閉にしない
        if (!_dragging) return;
        _dragging = false;
        SeekArea.ReleaseMouseCapture();
        if (!_seekHover) SetSeekLook(false);
        SeekRequested?.Invoke(FracAt(e));
    }
    void Prev_Click(object sender, RoutedEventArgs e) => PreviousRequested?.Invoke();
    void PlayPause_Click(object sender, RoutedEventArgs e) => PlayPauseRequested?.Invoke();
    void Next_Click(object sender, RoutedEventArgs e) => NextRequested?.Invoke();

    /// <summary>背景（ぼかしたジャケットと下地）の濃さ。文字やボタンは薄くしない。</summary>
    internal void SetBackgroundOpacity(double a)
    {
        var bg = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromArgb((byte)Math.Round(0xF0 * a), 0x1C, 0x1C, 0x1E));
        bg.Freeze();
        Root.Background = bg;
        ArtBackground.Opacity = a;
        Dim.Opacity = a;
    }
}
