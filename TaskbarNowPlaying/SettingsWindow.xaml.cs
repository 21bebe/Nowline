using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;

namespace Nowline;

public partial class SettingsWindow : Window
{
    sealed record MonitorItem(string Device, string Label)
    {
        public override string ToString() => Label;
    }

    internal AppSettings Result { get; }

    /// <summary>位置・幅・高さが動いたとき（その場で反映するため）。</summary>
    internal event Action<AppSettings>? PreviewChanged;

    bool _ready;

    /// <summary>一覧の1行。Key がアプリIDに含まれていれば対象にする。</summary>
    sealed class AppItem : INotifyPropertyChanged
    {
        public AppItem(string name, string key, string hint) { Name = name; Key = key; Hint = hint; }
        public string Name { get; }
        public string Key { get; }
        public string Hint { get; }
        public bool On { get; set; }
        string _status = "";
        public string Status
        {
            get => _status;
            set { _status = value; PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Status))); }
        }
        public event PropertyChangedEventHandler? PropertyChanged;
    }

    // よく使うアプリ（Key は Windows のアプリIDに含まれる文字）
    static readonly (string Name, string Key)[] KnownApps =
    {
        ("Spotify", "Spotify"),
        ("Brave", "Brave"),
        ("Google Chrome", "Chrome"),
        ("Microsoft Edge", "MSEdge"),
        ("Firefox", "308046B0AF4A39CB"),
        ("Apple Music", "AppleMusic"),
        ("Amazon Music", "Amazon"),
    };

    readonly ObservableCollection<AppItem> _apps = new();
    readonly Func<IReadOnlyList<(string Id, bool Playing)>> _sessions;

    bool IsOn(string key) => Result.AllowedApps.Any(a => string.Equals(a.Trim(), key, StringComparison.OrdinalIgnoreCase));

    AppItem? FindItem(string key) => _apps.FirstOrDefault(x => string.Equals(x.Key, key, StringComparison.OrdinalIgnoreCase));

    static bool Matches(string id, string key) => id.Contains(key, StringComparison.OrdinalIgnoreCase);

    /// <summary>今メディアを持っているアプリを一覧に足し、状態を出し直す。</summary>
    void ReloadSessions()
    {
        var sessions = _sessions();
        foreach (var (id, _) in sessions)
        {
            if (_apps.Any(x => Matches(id, x.Key))) continue;
            var name = System.IO.Path.GetFileNameWithoutExtension(id.Split('!')[0]);
            if (string.IsNullOrEmpty(name)) name = id;
            _apps.Add(new AppItem(name, id, $"（{id}）"));
        }
        foreach (var item in _apps)
        {
            var hits = sessions.Where(s => Matches(s.Id, item.Key)).ToList();
            item.Status = hits.Count == 0 ? "" : hits.Any(h => h.Playing) ? "● 再生中" : "● 一時停止中";
        }
    }

    void Reload_Click(object sender, RoutedEventArgs e) => ReloadSessions();

    void CustomBox_KeyDown(object sender, KeyEventArgs e)
    {
        // Enter で「保存」ではなく「追加」にする
        if (e.Key != Key.Enter) return;
        e.Handled = true;
        AddCustom();
    }

    void AddCustom()
    {
        var text = CustomBox.Text?.Trim();
        if (string.IsNullOrEmpty(text)) return;
        var item = FindItem(text);
        if (item == null)
        {
            item = new AppItem(text, text, "");
            _apps.Add(item);
        }
        item.On = true;
        AppList.Items.Refresh();
        CustomBox.Text = "";
        ReloadSessions();
    }

    internal SettingsWindow(AppSettings current, Func<IReadOnlyList<(string Id, bool Playing)>> sessions)
    {
        InitializeComponent();
        Loaded += (_, _) => Activate(); // トレイや別プロセスから開いたときも前に出す
        Result = current.Clone();

        var monitors = System.Windows.Forms.Screen.AllScreens
            .OrderBy(s => s.Bounds.Left)
            .Select(s => new MonitorItem(s.DeviceName,
                $"{s.DeviceName.Replace(@"\\.\", "")}（{(s.Primary ? "メイン" : "サブ")}）{s.Bounds.Width}×{s.Bounds.Height}"))
            .ToList();
        MonitorCombo.ItemsSource = monitors;
        MonitorCombo.SelectedValue = Result.MonitorDevice;
        if (MonitorCombo.SelectedIndex < 0) MonitorCombo.SelectedIndex = 0;

        AnchorCombo.SelectedValue = Result.Anchor == "Left" ? "Left" : "Right";
        OffsetSlider.Value = Math.Clamp(Result.OffsetDip, OffsetSlider.Minimum, OffsetSlider.Maximum);
        WidthSlider.Value = Math.Clamp(Result.WidthDip, WidthSlider.Minimum, WidthSlider.Maximum);
        MinWidthSlider.Value = Math.Clamp(Result.MinWidthDip, MinWidthSlider.Minimum, WidthSlider.Value);
        LinesSlider.Value = Math.Clamp(Result.LyricsLines, 3, 10);
        OpacitySlider.Value = Math.Clamp(Math.Round(Result.BackgroundOpacity * 100), 15, 100);
        FontSlider.Value = Math.Clamp(Result.LyricsFontSize, FontSlider.Minimum, FontSlider.Maximum);

        _sessions = sessions;
        foreach (var k in KnownApps)
            _apps.Add(new AppItem(k.Name, k.Key, "") { On = IsOn(k.Key) });
        foreach (var a in Result.AllowedApps)
            if (!string.IsNullOrWhiteSpace(a) && FindItem(a) == null)
                _apps.Add(new AppItem(a.Trim(), a.Trim(), "") { On = true });
        AppList.ItemsSource = _apps;
        ReloadSessions();

        LyricsCheck.IsChecked = Result.LyricsEnabled;
        AutoStartCheck.IsChecked = Result.AutoStart;
        HotkeyCheck.IsChecked = Result.LyricsHotkey;
        HideAdsCheck.IsChecked = Result.HideAds;

        MonitorCombo.SelectionChanged += (_, _) => Changed();
        AnchorCombo.SelectionChanged += (_, _) => Changed();
        _ready = true;
        UpdateLabels();
    }

    void Slider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (!_ready) return;
        // 最小 ≦ 最大 を保つ（動かした方に合わせて、もう片方を押す）
        if (sender == MinWidthSlider && MinWidthSlider.Value > WidthSlider.Value)
            WidthSlider.Value = MinWidthSlider.Value;
        else if (sender == WidthSlider && WidthSlider.Value < MinWidthSlider.Value)
            MinWidthSlider.Value = WidthSlider.Value;
        Changed();
    }

    void Changed()
    {
        if (!_ready) return;
        UpdateLabels();
        ReadLayout(Result);
        PreviewChanged?.Invoke(Result);
    }

    void UpdateLabels()
    {
        OffsetLabel.Text = $"{OffsetSlider.Value:0} px";
        MinWidthLabel.Text = $"{MinWidthSlider.Value:0} px";
        WidthLabel.Text = $"{WidthSlider.Value:0} px";
        LinesLabel.Text = $"{LinesSlider.Value:0} 行";
        FontLabel.Text = $"{FontSlider.Value:0.#} px";
        OpacityLabel.Text = $"{OpacitySlider.Value:0} %";
    }

    void ReadLayout(AppSettings s)
    {
        s.MonitorDevice = MonitorCombo.SelectedValue as string ?? s.MonitorDevice;
        s.Anchor = AnchorCombo.SelectedValue as string ?? "Right";
        s.OffsetDip = Math.Round(OffsetSlider.Value);
        s.MinWidthDip = Math.Round(MinWidthSlider.Value);
        s.WidthDip = Math.Round(WidthSlider.Value);
        s.LyricsLines = (int)Math.Round(LinesSlider.Value);
        s.LyricsFontSize = Math.Round(FontSlider.Value * 2) / 2;
        s.BackgroundOpacity = Math.Round(OpacitySlider.Value) / 100;
    }

    void Add_Click(object sender, RoutedEventArgs e) => AddCustom();

    // ───────── 見た目（ダークのタイトルバー・角丸・左のメニュー） ─────────

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);
        var hwnd = new System.Windows.Interop.WindowInteropHelper(this).Handle;
        int dark = 1, round = 2; // DWMWA_USE_IMMERSIVE_DARK_MODE = 20, DWMWA_WINDOW_CORNER_PREFERENCE = 33（丸める）
        DwmSetWindowAttribute(hwnd, 20, ref dark, sizeof(int));
        DwmSetWindowAttribute(hwnd, 33, ref round, sizeof(int));
    }

    [System.Runtime.InteropServices.DllImport("dwmapi.dll")]
    static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int value, int size);

    protected override void OnKeyDown(KeyEventArgs e)
    {
        base.OnKeyDown(e);
        if (e.Key == Key.Escape) DialogResult = false;
    }

    void Cancel_Click(object sender, RoutedEventArgs e) => DialogResult = false;

    FrameworkElement SectionFor(object nav)
        => nav == NavLyrics ? SecLyrics : nav == NavApps ? SecApps : nav == NavGeneral ? SecGeneral : SecPosition;

    bool _navScrolling;

    void Nav_Click(object sender, RoutedEventArgs e)
    {
        var target = SectionFor(sender);
        double y = target.TranslatePoint(new Point(0, 0), ContentPanel).Y;
        _navScrolling = true;
        Scroller.ScrollToVerticalOffset(Math.Max(0, y - 4));
    }

    void Scroller_ScrollChanged(object sender, ScrollChangedEventArgs e)
    {
        if (_navScrolling)
        {
            _navScrolling = false;
            return;
        }
        // 今見えている見出しに合わせて左のメニューを切り替える
        RadioButton current = NavPosition;
        foreach (var (nav, sec) in new[] { (NavPosition, (FrameworkElement)SecPosition), (NavLyrics, SecLyrics), (NavApps, SecApps), (NavGeneral, SecGeneral) })
        {
            if (sec.TranslatePoint(new Point(0, 0), ContentPanel).Y - Scroller.VerticalOffset <= 60) current = nav;
        }
        if (Scroller.VerticalOffset >= Scroller.ScrollableHeight - 1) current = NavGeneral; // いちばん下まで来たら最後の項目

        current.IsChecked = true;
    }

    void Save_Click(object sender, RoutedEventArgs e)
    {
        AddCustom(); // 入れたまま「追加」を押し忘れていても拾う
        ReadLayout(Result);
        Result.AllowedApps = _apps.Where(x => x.On).Select(x => x.Key).ToList();
        Result.LyricsEnabled = LyricsCheck.IsChecked == true;
        Result.AutoStart = AutoStartCheck.IsChecked == true;
        Result.LyricsHotkey = HotkeyCheck.IsChecked == true;
        Result.HideAds = HideAdsCheck.IsChecked == true;
        DialogResult = true;
    }
}
