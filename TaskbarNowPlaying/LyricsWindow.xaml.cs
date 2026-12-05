using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Imaging;

namespace Nowline;

public partial class LyricsWindow : Window
{
    const double DimOpacity = 0.42;
    const double LineFontSize = 13;
    static readonly Duration MoveDuration = TimeSpan.FromMilliseconds(380);
    static readonly Duration FadeDuration = TimeSpan.FromMilliseconds(200);
    static readonly IEasingFunction Ease = new CubicEase { EasingMode = EasingMode.EaseOut };

    public event Action<int>? OffsetChangeRequested;
    public event Action? CloseRequested;

    public IntPtr Handle { get; }

    List<LyricLine>? _synced;
    readonly List<TextBlock> _blocks = new();
    int _current = -2;
    DateTime _manualUntil;
    bool _manual;
    BitmapSource? _artSource;

    public LyricsWindow()
    {
        InitializeComponent();
        Handle = new WindowInteropHelper(this).EnsureHandle();
        Native.MakeOverlayWindow(Handle);
        Viewport.SizeChanged += (_, _) => Recenter(animate: false);
        Lines.SizeChanged += (_, _) => Recenter(animate: false);
        // 角丸の外にジャケット背景がはみ出さないように切り抜く
        Clipper.SizeChanged += (_, e) =>
            Clipper.Clip = new RectangleGeometry(new Rect(e.NewSize), 9, 9);
    }

    /// <summary>テーマに関係なく、暗い透かしの上に白い文字で出す（ジャケットの色が映えるように）。</summary>
    internal void ApplyTheme(bool light)
    {
    }

    /// <summary>背景のジャケットを差し替える。ぼかしは1回だけ計算して画像にしておく（毎フレームぼかすと重いため）。</summary>
    internal void SetArt(BitmapSource? art)
    {
        if (ReferenceEquals(art, _artSource)) return;
        _artSource = art;
        ArtBackground.Source = art == null ? null : ArtBlur.Make(art);
        Dim.Background = new SolidColorBrush(art == null ? Color.FromArgb(0x00, 0, 0, 0) : Color.FromArgb(0xA6, 0, 0, 0));
    }

    internal void SetHeader(string title, string artist)
    {
        // 見出しは出さない（曲名はタスクバーに出ているので）
    }

    internal void ShowStatus(string text)
    {
        _synced = null;
        _blocks.Clear();
        Lines.Children.Clear();
        _current = -2;
        _manual = false;
        SetShift(0, animate: false);
        StatusText.Text = text;
        StatusText.Visibility = Visibility.Visible;
        OffsetPanel.Visibility = Visibility.Collapsed;
    }

    internal void SetLyrics(LyricsResult r)
    {
        if (r.Error)
        {
            ShowStatus("歌詞を取得できませんでした（通信エラー）");
            return;
        }
        if (r.Synced is { Count: > 0 })
        {
            ShowStatus("");
            StatusText.Visibility = Visibility.Collapsed;
            _synced = r.Synced;
            foreach (var line in r.Synced)
                AddLine(string.IsNullOrWhiteSpace(line.Text) ? "♪" : line.Text, DimOpacity);
            OffsetPanel.Visibility = Visibility.Visible;
            SetOffset(r.OffsetMs);
            _current = -1;
            Recenter(animate: false);
            return;
        }
        if (!string.IsNullOrWhiteSpace(r.Plain))
        {
            ShowStatus("");
            StatusText.Visibility = Visibility.Collapsed;
            foreach (var line in r.Plain!.Replace("\r", "").Split('\n'))
                AddLine(line, 0.9);
            return; // 時間情報がないので、ホイールで手で読む
        }
        ShowStatus(r.Instrumental ? "♪ インスト曲です" : "歌詞が見つかりませんでした");
    }

    void AddLine(string text, double opacity)
    {
        var tb = new TextBlock
        {
            Text = text,
            FontSize = _fontSize,
            FontWeight = FontWeights.SemiBold,
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 2, 0, 2),
            Opacity = opacity,
            Background = Brushes.Transparent,
        };
        if (_synced != null)
        {
            // 時間付きの行はクリックでその位置へ飛べる
            int index = _blocks.Count;
            tb.Cursor = Cursors.Hand;
            tb.MouseEnter += (_, _) => tb.Background = HoverBrush;
            tb.MouseLeave += (_, _) => tb.Background = Brushes.Transparent;
            tb.MouseLeftButtonUp += (_, e) =>
            {
                if (_synced == null || index >= _synced.Count) return;
                e.Handled = true;
                _manual = false;
                LineSeekRequested?.Invoke(_synced[index].Time);
            };
        }
        _blocks.Add(tb);
        Lines.Children.Add(tb);
    }

    static readonly Brush HoverBrush = new SolidColorBrush(Color.FromArgb(0x1C, 0xFF, 0xFF, 0xFF));

    /// <summary>歌詞の行をクリックした（その行の時刻）。</summary>
    public event Action<TimeSpan>? LineSeekRequested;

    /// <summary>右クリック（メニューを出す）。</summary>
    public event Action<UIElement>? MenuRequested;

    double _fontSize = LineFontSize;

    internal void SetFontSize(double size)
    {
        if (Math.Abs(size - _fontSize) < 0.01) return;
        _fontSize = size;
        foreach (var b in _blocks) b.FontSize = size;
        Recenter(animate: false);
    }

    void Panel_RightClick(object sender, MouseButtonEventArgs e)
    {
        e.Handled = true;
        MenuRequested?.Invoke(Panel);
    }

    internal void SetOffset(int ms)
        => OffsetText.Text = ms == 0 ? "タイミング ±0" : $"{Math.Abs(ms) / 1000.0:0.0}秒{(ms > 0 ? "早く" : "遅く")}";

    /// <summary>再生位置に合わせて今の行を決める。行が変わったときだけ動かす。</summary>
    internal void Tick(TimeSpan position)
    {
        if (_synced == null) return;

        int idx = -1;
        for (int i = 0; i < _synced.Count; i++)
        {
            if (_synced[i].Time <= position) idx = i;
            else break;
        }

        bool manualEnded = _manual && DateTime.Now >= _manualUntil;
        if (manualEnded) _manual = false;

        if (idx != _current)
        {
            if (_current >= 0 && _current < _blocks.Count) Fade(_blocks[_current], DimOpacity);
            if (idx >= 0) Fade(_blocks[idx], 1.0);
            _current = idx;
            if (!_manual) Recenter(animate: true);
        }
        else if (manualEnded)
        {
            Recenter(animate: true);
        }
    }

    static void Fade(UIElement e, double to)
        => e.BeginAnimation(OpacityProperty, new DoubleAnimation(to, FadeDuration));

    /// <summary>
    /// 今の行がパネルの真ん中に来るように動かす。
    /// ただし歌詞の最初と最後では、上や下に空白ができないように端で止める。
    /// </summary>
    void Recenter(bool animate)
    {
        if (_synced == null || _blocks.Count == 0 || _manual) return;
        double viewH = Viewport.ActualHeight;
        if (viewH <= 0) return;

        double y = 0;
        if (_current >= 0)
        {
            var b = _blocks[_current];
            double top = b.TranslatePoint(new Point(0, 0), Lines).Y;
            y = viewH / 2 - (top + b.ActualHeight / 2);
        }
        SetShift(ClampShift(y), animate);
    }

    double ClampShift(double y)
    {
        double min = Math.Min(0, Viewport.ActualHeight - Lines.ActualHeight);
        return Math.Clamp(y, min, 0);
    }

    void SetShift(double y, bool animate)
    {
        if (!animate)
        {
            Shift.BeginAnimation(TranslateTransform.YProperty, null);
            Shift.Y = y;
            return;
        }
        var anim = new DoubleAnimation(y, MoveDuration) { EasingFunction = Ease };
        Timeline.SetDesiredFrameRate(anim, 60);
        Shift.BeginAnimation(TranslateTransform.YProperty, anim);
    }

    void Viewport_Wheel(object sender, MouseWheelEventArgs e)
    {
        if (_blocks.Count == 0) return;
        // 手でスクロールしたら、しばらく自動で戻さない
        SetShift(ClampShift(Shift.Y + e.Delta * 0.3), animate: false);
        _manual = true;
        _manualUntil = DateTime.Now.AddSeconds(4);
        e.Handled = true;
    }

    void Panel_MouseEnter(object sender, MouseEventArgs e) => Controls.Visibility = Visibility.Visible;
    void Panel_MouseLeave(object sender, MouseEventArgs e) => Controls.Visibility = Visibility.Collapsed;

    void Minus_Click(object sender, RoutedEventArgs e) => OffsetChangeRequested?.Invoke(-500);
    void Plus_Click(object sender, RoutedEventArgs e) => OffsetChangeRequested?.Invoke(500);
    void Close_Click(object sender, RoutedEventArgs e) => CloseRequested?.Invoke();

    /// <summary>背景（ぼかしたジャケットと下地）の濃さ。文字やボタンは薄くしない。</summary>
    internal void SetBackgroundOpacity(double a)
    {
        var bg = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromArgb((byte)Math.Round(0xF0 * a), 0x1C, 0x1C, 0x1E));
        bg.Freeze();
        Panel.Background = bg;
        ArtBackground.Opacity = a;
        Dim.Opacity = a;
    }
}
