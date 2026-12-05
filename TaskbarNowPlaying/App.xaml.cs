using System.Windows;
using System.Windows.Threading;
using Microsoft.Win32;

namespace Nowline;

public partial class App : Application
{
    // 歌詞パネルの高さ = 上下の余白と枠 + 1行の高さ × 行数（幅は曲名表示と同じ）
    const double LyricsChromeDip = 18;
    // 1行の高さ ≒ 文字の大きさ × 1.33 + 上下の余白 4（13px のとき 21.3）
    double LyricsLineDip => Math.Clamp(_settings.LyricsFontSize, 10, 22) * 1.33 + 4;
    double LyricsHeightDip => LyricsChromeDip + LyricsLineDip * Math.Clamp(_settings.LyricsLines, 3, 10);

    const int HotkeyId = 0x4E4C; // "NL"

    const string OpenSettingsEventName = "Nowline.OpenSettings";
    Mutex? _mutex;
    EventWaitHandle? _openSettingsEvent;
    AppSettings _settings = null!;
    MediaService _media = null!;
    readonly LyricsService _lyrics = new();
    readonly TaskbarInsets _insets = new();
    NowPlayingWindow _widget = null!;
    LyricsWindow _lyricsWindow = null!;
    TrayIcon _tray = null!;
    SettingsWindow? _settingsWindow;

    readonly DispatcherTimer _layoutTimer = new() { Interval = TimeSpan.FromMilliseconds(300) };
    readonly DispatcherTimer _lyricsTimer = new() { Interval = TimeSpan.FromMilliseconds(50) };

    string? _lyricsKey;
    bool _lyricsLoaded;
    LyricsResult? _lyricsResult;
    CancellationTokenSource? _lyricsCts;

    protected override async void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

        _mutex = new Mutex(true, "Nowline.SingleInstance", out bool created);
        if (!created)
        {
            // もう動いているなら、そちらの設定画面を開いてもらって終わる（スタートメニューやexeから開き直したとき）
            try
            {
                using var ev = EventWaitHandle.OpenExisting(OpenSettingsEventName);
                Native.AllowSetForegroundWindow(-1);
                ev.Set();
            }
            catch
            {
                // 古い版が動いているなど
            }
            Shutdown();
            return;
        }
        _openSettingsEvent = new EventWaitHandle(false, EventResetMode.AutoReset, OpenSettingsEventName);
        new Thread(() =>
        {
            while (_openSettingsEvent.WaitOne())
                Dispatcher.BeginInvoke(OpenSettings);
        }) { IsBackground = true, Name = "OpenSettingsListener" }.Start();

        DispatcherUnhandledException += (_, ex) =>
        {
            Log.Write("予期しないエラー", ex.Exception);
            ex.Handled = true;
        };

        _settings = AppSettings.Load();
        bool light = Theme.IsLightTaskbar();

        _widget = new NowPlayingWindow();
        _widget.ApplyTheme(light);
        _widget.Clicked += ToggleLyrics;
        _widget.PreviousRequested += () => _media.Previous();
        _widget.PlayPauseRequested += () => _media.TogglePlayPause();
        _widget.NextRequested += () => _media.Next();
        _widget.SizeNeedChanged += UpdateLayout;
        _widget.SeekRequested += frac =>
        {
            var t = _media.Current;
            if (t != null && t.Duration > TimeSpan.Zero) _media.Seek(TimeSpan.FromSeconds(t.Duration.TotalSeconds * frac));
        };
        _widget.MenuRequested += ShowMenu;

        _lyricsWindow = new LyricsWindow();
        _lyricsWindow.ApplyTheme(light);
        _lyricsWindow.CloseRequested += () => SetLyricsOpen(false);
        _lyricsWindow.OffsetChangeRequested += ChangeOffset;
        _lyricsWindow.MenuRequested += ShowMenu;
        _lyricsWindow.SetFontSize(_settings.LyricsFontSize);
        ApplyBackgroundOpacity();
        // 歌詞の行をクリック → その行から再生（ずらし補正の分を戻す。少し手前から始めて頭が切れないようにする）
        _lyricsWindow.LineSeekRequested += time =>
            _media.Seek(time - TimeSpan.FromMilliseconds((_lyricsResult?.OffsetMs ?? 0) + 150));

        // Ctrl+Alt+L で歌詞パネルを開閉
        System.Windows.Interop.HwndSource.FromHwnd(_widget.Handle)?.AddHook((IntPtr h, int msg, IntPtr w, IntPtr l, ref bool handled) =>
        {
            if (msg == Native.WM_HOTKEY && w.ToInt32() == HotkeyId)
            {
                handled = true;
                if (_settings.LyricsEnabled) SetLyricsOpen(!_settings.LyricsOpen);
            }
            return IntPtr.Zero;
        });
        ApplyHotkey();
        if (_settings.AutoStart) AutoStart.Set(true); // 置き場所や名前が変わっていても登録し直す

        _tray = new TrayIcon(light);
        _tray.ToggleLyrics += () => SetLyricsOpen(!_settings.LyricsOpen);
        _tray.OpenSettings += OpenSettings;
        _tray.Exit += ExitApp;
        _tray.SetLyricsChecked(_settings.LyricsOpen);
        _tray.SetLyricsEnabled(_settings.LyricsEnabled);

        SystemEvents.UserPreferenceChanged += OnUserPreferenceChanged;

        _layoutTimer.Tick += (_, _) =>
        {
            UpdateLayout();
            UpdateProgress();
        };
        _layoutTimer.Start();
        _lyricsTimer.Tick += (_, _) => LyricsTick();

        _media = new MediaService(Dispatcher, () => _settings.AllowedApps, () => _settings.HideAds);
        _media.Changed += OnMediaChanged;
        if (e.Args.Contains("--settings")) _ = Dispatcher.BeginInvoke(OpenSettings, DispatcherPriority.ApplicationIdle);
        // --demo または --demo=アーティスト|曲名|秒数|開始位置 で、音を出さずに再生中ということにする
        var demo = e.Args.FirstOrDefault(a => a.StartsWith("--demo"));
        if (demo != null)
        {
            var p = demo.Contains('=') ? demo[(demo.IndexOf('=') + 1)..].Split('|') : Array.Empty<string>();
            _media.SetDemo(new TrackInfo
            {
                AppId = "demo",
                Artist = p.Length > 0 ? p[0] : "Queen",
                Title = p.Length > 1 ? p[1] : "Bohemian Rhapsody",
                Album = p.Length > 0 ? "" : "A Night at the Opera",
                IsPlaying = true,
                Duration = TimeSpan.FromSeconds(p.Length > 2 && int.TryParse(p[2], out var d) ? d : 355),
            }, TimeSpan.FromSeconds(p.Length > 3 && int.TryParse(p[3], out var s) ? s : 50));
            return;
        }
        try
        {
            await _media.InitAsync();
            Log.Write("起動しました");
        }
        catch (Exception ex)
        {
            Log.Write("メディア情報の監視を開始できませんでした", ex);
            MessageBox.Show("Windows のメディア情報を取得できませんでした。\n" + ex.Message, "Nowline");
        }
    }

    void OnUserPreferenceChanged(object? sender, UserPreferenceChangedEventArgs e)
    {
        Dispatcher.BeginInvoke(() =>
        {
            bool light = Theme.IsLightTaskbar();
            _widget.ApplyTheme(light);
            _lyricsWindow.ApplyTheme(light);
            _tray.SetTheme(light);
        });
    }

    void OnMediaChanged()
    {
        var t = _media.Current;
        _widget.SetTrack(t);
        _lyricsWindow.SetArt(t?.Art);
        UpdateLyricsTrack();
        UpdateLayout();
        UpdateProgress();
    }

    void UpdateProgress()
    {
        var t = _media?.Current;
        if (t == null || !_widget.IsVisible) return;
        _widget.SetProgress(_media!.GetPosition(), t.Duration, _media.CanSeek);
    }

    void ApplyHotkey()
    {
        Native.UnregisterHotKey(_widget.Handle, HotkeyId);
        if (!_settings.LyricsHotkey) return;
        if (!Native.RegisterHotKey(_widget.Handle, HotkeyId, Native.MOD_CONTROL | Native.MOD_ALT | Native.MOD_NOREPEAT, 'L'))
            Log.Write("Ctrl+Alt+L を登録できませんでした（ほかのアプリが使っている可能性）");
    }

    // ───────── 右クリックメニュー ─────────

    System.Windows.Controls.ContextMenu? _menu;

    void ShowMenu(UIElement target)
    {
        var t = _media.Current;
        if (_menu != null) _menu.IsOpen = false;
        var menu = new System.Windows.Controls.ContextMenu { PlacementTarget = target, Placement = System.Windows.Controls.Primitives.PlacementMode.MousePoint };
        _menu = menu;

        System.Windows.Controls.MenuItem Item(string header, Action? onClick, bool enabled = true)
        {
            var mi = new System.Windows.Controls.MenuItem { Header = header, IsEnabled = enabled };
            if (onClick != null) mi.Click += (_, _) => onClick();
            return mi;
        }

        if (t != null)
        {
            var (title, artist, isVideo) = LyricsService.CleanForSearch(t.Title, t.Artist);
            if (!isVideo) (title, artist) = (t.Title, t.Artist);
            menu.Items.Add(Item("曲名をコピー", () =>
            {
                try { Clipboard.SetText(string.IsNullOrWhiteSpace(artist) ? title : $"{artist} - {title}"); }
                catch (Exception ex) { Log.Write("クリップボードへのコピーに失敗", ex); }
            }));
            menu.Items.Add(new System.Windows.Controls.Separator());
        }

        bool lyricsOn = _settings.LyricsEnabled && t != null && _lyricsKey != null;
        var pick = Item("別の歌詞を選ぶ", null, lyricsOn);
        if (lyricsOn)
        {
            pick.Items.Add(Item("探しています…", null, false));
            _ = FillCandidatesAsync(pick, t!);
        }
        menu.Items.Add(pick);
        menu.Items.Add(Item("歌詞を取り直す", RefetchLyrics, lyricsOn));
        menu.Items.Add(Item("この曲は歌詞なしにする", MarkNoLyrics, lyricsOn));
        var show = Item("歌詞パネルを表示（Ctrl+Alt+L）", () => SetLyricsOpen(!_settings.LyricsOpen), _settings.LyricsEnabled);
        show.IsCheckable = true;
        show.IsChecked = _settings.LyricsOpen;
        menu.Items.Add(show);
        menu.Items.Add(new System.Windows.Controls.Separator());
        menu.Items.Add(Item("設定...", OpenSettings));
        menu.IsOpen = true;
    }

    async Task FillCandidatesAsync(System.Windows.Controls.MenuItem parent, TrackInfo t)
    {
        string? key = _lyricsKey;
        List<LyricsService.Candidate> list;
        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            list = await _lyrics.SearchCandidatesAsync(t.Title, t.Artist, t.Duration, cts.Token);
        }
        catch (Exception ex)
        {
            Log.Write("歌詞の候補の検索に失敗", ex);
            list = new();
        }
        parent.Items.Clear();
        if (list.Count == 0)
        {
            parent.Items.Add(new System.Windows.Controls.MenuItem { Header = "見つかりませんでした", IsEnabled = false });
            return;
        }
        foreach (var c in list)
        {
            var mi = new System.Windows.Controls.MenuItem { Header = c.Label };
            mi.Click += async (_, _) =>
            {
                if (key != _lyricsKey) return; // もう曲が変わっている
                try
                {
                    using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(15));
                    var r = await c.Load(cts.Token);
                    if (r == null || key != _lyricsKey) return;
                    ApplyLyrics(_lyrics.SaveManual(key!, r), showStatus: true);
                }
                catch (Exception ex)
                {
                    Log.Write("選んだ歌詞の取得に失敗", ex);
                }
            };
            parent.Items.Add(mi);
        }
    }

    void ApplyLyrics(LyricsResult r, bool showStatus)
    {
        _lyricsResult = r;
        _lyricsLoaded = true;
        _lyricsWindow.SetLyrics(r);
        if (showStatus) _lyricsStatusUntil = DateTime.Now.AddSeconds(3);
        UpdateLayout();
    }

    void RefetchLyrics()
    {
        if (_lyricsKey == null) return;
        _lyricsCts?.Cancel();
        _lyrics.Forget(_lyricsKey);
        _lyricsLoaded = false;
        _lyricsResult = null;
        _lyricsStatusUntil = DateTime.Now.AddSeconds(4);
        EnsureLyricsLoaded();
        UpdateLayout();
    }

    void MarkNoLyrics()
    {
        if (_lyricsKey == null) return;
        _lyricsCts?.Cancel();
        ApplyLyrics(_lyrics.SaveManual(_lyricsKey, new LyricsResult { NotFound = true }), showStatus: false);
    }

    // ───────── 配置と表示/非表示 ─────────

    void UpdateLayout()
    {
        try
        {
            var info = TaskbarLocator.Locate(_settings.MonitorDevice);
            if (info == null)
            {
                HideAll();
                return;
            }

            var z = TaskbarLocator.CheckZOrder(info.Taskbar, info.MonitorRect, _widget.Handle, _lyricsWindow.Handle);
            bool show = _media?.Current != null && info.TaskbarOnScreen && !z.Covered;
            if (!show)
            {
                HideAll();
                return;
            }

            double s = info.Scale;
            var tb = info.TaskbarRect;
            // 曲名が短ければ縮める（設定の幅が上限）
            int w = (int)Math.Round(_widget.DesiredWidthDip(_settings.MinWidthDip, _settings.WidthDip) * s);
            int h = tb.Height;
            int off = (int)Math.Round(_settings.OffsetDip * s);
            int gap = (int)Math.Round(4 * s);
            bool right = _settings.Anchor != "Left";
            // 右端基準なら時計・通知領域の左隣、左端基準ならウィジェットの右隣を「端」とみなす
            var (rightLimit, leftLimit, known) = _insets.Get(info.Taskbar);
            // 時計の位置がまだ分からないうちは出さない（起動直後に時計の上へ一瞬かぶるのを防ぐ）
            if (!known && !_widget.IsVisible) return;
            int rightEdge = rightLimit is int rl && rl > tb.Left && rl <= tb.Right ? rl - gap : tb.Right;
            int leftEdge = leftLimit is int ll && ll >= tb.Left && ll < tb.Right ? ll + gap : tb.Left;
            int x = right ? rightEdge - off - w : leftEdge + off;
            int y = tb.Top;
            ShowAt(_widget, _widget.Handle, x, y, w, h, z.TaskbarAboveWidget);

            if (ShouldShowLyricsPanel())
            {
                // 歌詞パネルは曲名表示と同じ幅・同じ横位置で、そのすぐ上に出す
                int lw = w;
                int lh = (int)Math.Round(LyricsHeightDip * s);
                int lx = x;
                var mon = info.MonitorRect;
                int ly = Math.Max(mon.Top, y + (int)Math.Round(4 * s) - lh - (int)Math.Round(6 * s));
                ShowAt(_lyricsWindow, _lyricsWindow.Handle, lx, ly, lw, lh, z.TaskbarAboveWidget);
                if (!_lyricsTimer.IsEnabled) _lyricsTimer.Start();
            }
            else
            {
                HideLyrics();
            }
        }
        catch (Exception ex)
        {
            Log.Write("配置の更新に失敗", ex);
        }
    }

    static void ShowAt(Window w, IntPtr hwnd, int x, int y, int width, int height, bool raise)
    {
        if (!w.IsVisible)
        {
            // 先に位置を決めてから出す（一瞬だけ古い位置に出るのを防ぐ）
            Native.Place(hwnd, x, y, width, height, raise: true);
            w.Show();
        }
        Native.Place(hwnd, x, y, width, height, raise);
    }

    void HideAll()
    {
        if (_widget.IsVisible) _widget.Hide();
        HideLyrics();
    }

    void HideLyrics()
    {
        if (_lyricsWindow.IsVisible) _lyricsWindow.Hide();
        _lyricsTimer.Stop();
    }

    // ───────── 歌詞 ─────────

    /// <summary>この時刻までは、歌詞がなくても「見つかりません」などを出しておく（自分で開いたときの反応として）。</summary>
    DateTime _lyricsStatusUntil;

    /// <summary>今の曲に表示できる歌詞があるか。</summary>
    bool LyricsAvailable => _lyricsResult is { Error: false, NotFound: false, Instrumental: false } r
        && (r.Synced is { Count: > 0 } || !string.IsNullOrWhiteSpace(r.Plain));

    /// <summary>
    /// 歌詞パネルを出すか。開いた状態でも、歌詞がない曲（見つからない・インスト・通信エラー・読み込み中）では自動で隠し、
    /// 歌詞のある曲になったらまた出す。
    /// </summary>
    bool ShouldShowLyricsPanel()
        => _settings.LyricsOpen && _settings.LyricsEnabled && (LyricsAvailable || DateTime.Now < _lyricsStatusUntil);

    /// <summary>曲名表示のクリック。</summary>
    void ToggleLyrics()
    {
        if (!_settings.LyricsEnabled) return;
        // 開いているのに歌詞がなくて隠れているときは、閉じずに理由を少しだけ見せる
        if (_settings.LyricsOpen && !_lyricsWindow.IsVisible)
        {
            _lyricsStatusUntil = DateTime.Now.AddSeconds(3);
            EnsureLyricsLoaded();
            UpdateLayout();
            return;
        }
        SetLyricsOpen(!_settings.LyricsOpen);
    }

    void SetLyricsOpen(bool open)
    {
        if (!_settings.LyricsEnabled) return;
        _settings.LyricsOpen = open;
        _settings.Save();
        _tray.SetLyricsChecked(open);
        if (open)
        {
            _lyricsStatusUntil = DateTime.Now.AddSeconds(3);
            EnsureLyricsLoaded();
        }
        UpdateLayout();
    }

    void UpdateLyricsTrack()
    {
        var t = _media.Current;
        string? key = t == null ? null : LyricsService.MakeKey(t.Artist, t.Title);
        if (key == _lyricsKey) return;

        _lyricsKey = key;
        if (t != null) Log.Write($"曲が変わりました: {t.AppId} / {t.Artist} - {t.Title} / {(t.IsPlaying ? "再生中" : "停止中")}");
        _lyricsLoaded = false;
        _lyricsResult = null;
        _lyricsCts?.Cancel();

        if (t == null)
        {
            _lyricsWindow.SetHeader("", "");
            _lyricsWindow.ShowStatus("");
            return;
        }
        _lyricsWindow.SetHeader(t.Title, t.Artist);
        _lyricsWindow.ShowStatus("歌詞を読み込み中…");
        if (_settings.LyricsOpen && _settings.LyricsEnabled) EnsureLyricsLoaded();
    }

    async void EnsureLyricsLoaded()
    {
        if (_lyricsLoaded || _lyricsKey == null || !_settings.LyricsEnabled) return;
        _lyricsCts?.Cancel();
        var cts = new CancellationTokenSource();
        _lyricsCts = cts;
        var key = _lyricsKey;
        _lyricsLoaded = true;
        _lyricsWindow.ShowStatus("歌詞を読み込み中…");
        try
        {
            // 曲が変わった直後は長さがまだ取れていないことがあるので少し待つ
            await Task.Delay(500, cts.Token);
            var t = _media.Current;
            if (t == null) return;
            var result = await _lyrics.GetAsync(t.Title, t.Artist, t.Album, t.Duration, cts.Token);
            if (cts.IsCancellationRequested || key != _lyricsKey) return;
            _lyricsResult = result;
            _lyricsWindow.SetLyrics(result);
            UpdateLayout(); // 歌詞があれば出す、なければ隠す
            if (result.Error)
            {
                // 通信エラーなら少し待ってもう一度試す
                _lyricsLoaded = false;
                await Task.Delay(TimeSpan.FromSeconds(15), cts.Token);
                if (key == _lyricsKey) EnsureLyricsLoaded();
            }
        }
        catch (OperationCanceledException)
        {
            if (key == _lyricsKey) _lyricsLoaded = false;
        }
        catch (Exception ex)
        {
            Log.Write("歌詞の読み込みに失敗", ex);
            if (key == _lyricsKey) _lyricsLoaded = false;
        }
    }

    void ChangeOffset(int deltaMs)
    {
        if (_lyricsResult == null) return;
        _lyricsResult.OffsetMs = Math.Clamp(_lyricsResult.OffsetMs + deltaMs, -30000, 30000);
        _lyricsWindow.SetOffset(_lyricsResult.OffsetMs);
        _lyrics.Save(_lyricsResult);
    }

    void LyricsTick()
    {
        if (!_lyricsWindow.IsVisible || _media.Current == null) return;
        var pos = _media.GetPosition() + TimeSpan.FromMilliseconds(_lyricsResult?.OffsetMs ?? 0);
        _lyricsWindow.Tick(pos);
    }

    // ───────── 設定・終了 ─────────

    void OpenSettings()
    {
        if (_settingsWindow != null)
        {
            _settingsWindow.Activate();
            return;
        }
        _settingsWindow = new SettingsWindow(_settings, _media.AllSessions);
        var original = _settings.Clone();
        // スライダーを動かしている間はその場で位置・大きさだけ反映する。キャンセルなら元に戻す
        _settingsWindow.PreviewChanged += p => PreviewLayout(p);
        try
        {
            if (_settingsWindow.ShowDialog() == true)
                ApplySettings(_settingsWindow.Result);
            else
                PreviewLayout(original);
        }
        finally
        {
            _settingsWindow = null;
        }
    }

    void PreviewLayout(AppSettings p)
    {
        _settings.MonitorDevice = p.MonitorDevice;
        _settings.Anchor = p.Anchor;
        _settings.OffsetDip = p.OffsetDip;
        _settings.MinWidthDip = p.MinWidthDip;
        _settings.WidthDip = p.WidthDip;
        _settings.LyricsLines = p.LyricsLines;
        _settings.LyricsFontSize = p.LyricsFontSize;
        _lyricsWindow.SetFontSize(p.LyricsFontSize);
        _settings.BackgroundOpacity = p.BackgroundOpacity;
        ApplyBackgroundOpacity();
        UpdateLayout();
    }

    void ApplyBackgroundOpacity()
    {
        var a = Math.Clamp(_settings.BackgroundOpacity, 0.15, 1);
        _widget.SetBackgroundOpacity(a);
        _lyricsWindow.SetBackgroundOpacity(a);
    }

    void ApplySettings(AppSettings s)
    {
        bool autoStartChanged = s.AutoStart != _settings.AutoStart;
        s.LyricsOpen = _settings.LyricsOpen; // 設定画面を開いている間にショートカットで開閉していても上書きしない
        _settings = s;
        _settings.Save();
        _lyricsWindow.SetFontSize(_settings.LyricsFontSize);
        ApplyBackgroundOpacity();
        ApplyHotkey();
        if (autoStartChanged) AutoStart.Set(_settings.AutoStart);
        if (!_settings.LyricsEnabled)
        {
            _lyricsCts?.Cancel();
            _lyricsLoaded = false;
        }
        else if (_settings.LyricsOpen)
        {
            EnsureLyricsLoaded();
        }
        _tray.SetLyricsEnabled(_settings.LyricsEnabled);
        _media.Refresh();
        UpdateLayout();
    }

    void ExitApp()
    {
        Native.UnregisterHotKey(_widget.Handle, HotkeyId);
        _layoutTimer.Stop();
        _lyricsTimer.Stop();
        SystemEvents.UserPreferenceChanged -= OnUserPreferenceChanged;
        _tray.Dispose();
        Shutdown();
    }

    protected override void OnExit(ExitEventArgs e)
    {
        _mutex?.Dispose();
        base.OnExit(e);
    }
}
