using System.IO;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Windows.Foundation;
using Windows.Media.Control;
using Windows.Storage.Streams;

namespace Nowline;

internal sealed class TrackInfo
{
    public string AppId { get; init; } = "";
    public string Title { get; init; } = "";
    public string Artist { get; init; } = "";
    public string Album { get; init; } = "";
    public BitmapSource? Art { get; init; }
    public bool IsPlaying { get; set; }
    public TimeSpan Duration { get; set; }
}

/// <summary>
/// Windows のメディアセッション（GSMTC）を監視し、許可リストに入っているアプリの再生情報だけを取り出す。
/// イベントは UI スレッドで発火する。
/// </summary>
internal sealed class MediaService
{
    readonly Dispatcher _ui;
    readonly Func<IReadOnlyList<string>> _allowed;
    GlobalSystemMediaTransportControlsSessionManager? _manager;

    readonly List<GlobalSystemMediaTransportControlsSession> _hooked = new();
    readonly TypedEventHandler<GlobalSystemMediaTransportControlsSession, MediaPropertiesChangedEventArgs> _onProps;
    readonly TypedEventHandler<GlobalSystemMediaTransportControlsSession, PlaybackInfoChangedEventArgs> _onPlayback;
    readonly TypedEventHandler<GlobalSystemMediaTransportControlsSession, TimelinePropertiesChangedEventArgs> _onTimeline;

    GlobalSystemMediaTransportControlsSession? _session;
    string? _sessionId;
    int _version;

    // 再生位置の推定用
    TimeSpan _anchorPos;
    DateTimeOffset _anchorTime;
    DateTimeOffset _lastSeenUpdate;

    public TrackInfo? Current { get; private set; }
    public event Action? Changed;

    readonly Func<bool> _hideAds;

    public MediaService(Dispatcher ui, Func<IReadOnlyList<string>> allowed, Func<bool> hideAds)
    {
        _ui = ui;
        _allowed = allowed;
        _hideAds = hideAds;
        _onProps = (s, _) => Post(() => OnPropsChanged(s));
        _onPlayback = (_, _) => Post(OnPlaybackChanged);
        _onTimeline = (s, _) => Post(() => OnTimelineChanged(s));
    }

    public async Task InitAsync()
    {
        _manager = await GlobalSystemMediaTransportControlsSessionManager.RequestAsync();
        _manager.SessionsChanged += (_, _) => Post(Refresh);
        _manager.CurrentSessionChanged += (_, _) => Post(Refresh);
        Refresh();
    }

    void Post(Action a) => _ui.BeginInvoke(a);

    /// <summary>今メディアセッションを持っている全アプリのID（設定画面の候補用）。</summary>
    public IReadOnlyList<(string Id, bool Playing)> AllSessions()
    {
        try
        {
            return _manager?.GetSessions()
                .Select(s => (s.SourceAppUserModelId, IsPlaying(s)))
                .ToList() ?? new List<(string, bool)>();
        }
        catch
        {
            return new List<(string, bool)>();
        }
    }

    bool IsAllowed(string appId)
        => _allowed().Any(a => !string.IsNullOrWhiteSpace(a) && appId.Contains(a.Trim(), StringComparison.OrdinalIgnoreCase));

    static bool IsPlaying(GlobalSystemMediaTransportControlsSession s)
    {
        try
        {
            return s.GetPlaybackInfo()?.PlaybackStatus == GlobalSystemMediaTransportControlsSessionPlaybackStatus.Playing;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>セッション一覧を取り直し、イベントを付け直して、表示する曲を選び直す。</summary>
    public void Refresh()
    {
        if (_manager == null) return;
        try
        {
            foreach (var s in _hooked)
            {
                s.MediaPropertiesChanged -= _onProps;
                s.PlaybackInfoChanged -= _onPlayback;
                s.TimelinePropertiesChanged -= _onTimeline;
            }
            _hooked.Clear();

            foreach (var s in _manager.GetSessions().Where(s => IsAllowed(s.SourceAppUserModelId)))
            {
                s.MediaPropertiesChanged += _onProps;
                s.PlaybackInfoChanged += _onPlayback;
                s.TimelinePropertiesChanged += _onTimeline;
                _hooked.Add(s);
            }
        }
        catch (Exception ex)
        {
            Log.Write("セッション一覧の取得に失敗", ex);
        }
        Reselect(forceLoad: true);
    }

    GlobalSystemMediaTransportControlsSession? Choose()
    {
        var cur = _hooked.FirstOrDefault(s => s.SourceAppUserModelId == _sessionId);
        if (cur != null && IsPlaying(cur)) return cur;
        var playing = _hooked.FirstOrDefault(IsPlaying);
        if (playing != null) return playing;
        if (cur != null) return cur;
        try
        {
            var sys = _manager?.GetCurrentSession();
            var match = sys == null ? null : _hooked.FirstOrDefault(s => s.SourceAppUserModelId == sys.SourceAppUserModelId);
            if (match != null) return match;
        }
        catch
        {
            // 無視
        }
        return _hooked.FirstOrDefault();
    }

    void Reselect(bool forceLoad)
    {
        var chosen = Choose();
        bool changed = chosen?.SourceAppUserModelId != _sessionId;
        _session = chosen;
        _sessionId = chosen?.SourceAppUserModelId;
        if (changed || forceLoad || Current == null) _ = LoadAsync();
    }

    void OnPropsChanged(GlobalSystemMediaTransportControlsSession s)
    {
        if (s.SourceAppUserModelId == _sessionId) _ = LoadAsync();
    }

    void OnPlaybackChanged()
    {
        var before = _sessionId;
        Reselect(forceLoad: false);
        if (_sessionId != before || _session == null || Current == null) return;

        var pos = GetPosition();
        Current.IsPlaying = IsPlaying(_session);
        if (!ReadTimeline(_session, onlyIfNew: true))
        {
            // タイムラインが更新されていなければ、今の推定位置からやり直す
            _anchorPos = pos;
            _anchorTime = DateTimeOffset.Now;
        }
        Changed?.Invoke();
    }

    void OnTimelineChanged(GlobalSystemMediaTransportControlsSession s)
    {
        if (s.SourceAppUserModelId != _sessionId || Current == null) return;
        ReadTimeline(s, onlyIfNew: false);
        Changed?.Invoke();
    }

    bool ReadTimeline(GlobalSystemMediaTransportControlsSession s, bool onlyIfNew)
    {
        try
        {
            var t = s.GetTimelineProperties();
            if (t == null) return false;
            if (onlyIfNew && t.LastUpdatedTime == _lastSeenUpdate) return false;
            _lastSeenUpdate = t.LastUpdatedTime;

            var now = DateTimeOffset.Now;
            var updated = t.LastUpdatedTime;
            if (updated.Year < 2000 || updated > now.AddSeconds(2)) updated = now;
            _anchorPos = t.Position;
            _anchorTime = updated;
            if (Current != null)
            {
                var d = t.EndTime - t.StartTime;
                if (d > TimeSpan.Zero) Current.Duration = d;
            }
            return true;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>今の再生位置の推定値。</summary>
    public TimeSpan GetPosition()
    {
        if (Current == null) return TimeSpan.Zero;
        var p = _anchorPos;
        if (Current.IsPlaying) p += DateTimeOffset.Now - _anchorTime;
        if (p < TimeSpan.Zero) p = TimeSpan.Zero;
        if (Current.Duration > TimeSpan.Zero && p > Current.Duration) p = Current.Duration;
        return p;
    }

    async Task LoadAsync(int artRetry = 0)
    {
        int ver = ++_version;
        var s = _session;
        if (s == null)
        {
            Current = null;
            Changed?.Invoke();
            return;
        }
        try
        {
            var props = await s.TryGetMediaPropertiesAsync();
            BitmapSource? art = null;
            if (props?.Thumbnail != null) art = await LoadThumbnailAsync(props.Thumbnail);
            if (ver != _version) return;

            // Spotify の広告中（アーティスト名がない、または「Advertisement」など）は出さない
            if (_hideAds() && IsSpotifyAd(s.SourceAppUserModelId, props?.Title, props?.Artist))
            {
                if (Current != null || !_inAd) Log.Write("広告中なので隠します");
                _inAd = true;
                Current = null;
                Changed?.Invoke();
                return;
            }
            _inAd = false;

            Current = new TrackInfo
            {
                AppId = s.SourceAppUserModelId,
                Title = props?.Title ?? "",
                Artist = props?.Artist ?? "",
                Album = props?.AlbumTitle ?? "",
                Art = art,
                IsPlaying = IsPlaying(s),
            };
            ReadTimeline(s, onlyIfNew: false);
            Changed?.Invoke();

            // ジャケット画像が取れないことがあるので、少し待って数回取り直す
            if (art == null && artRetry < 3)
            {
                await Task.Delay(2000);
                if (ver == _version) await LoadAsync(artRetry + 1);
            }
        }
        catch (Exception ex)
        {
            Log.Write("曲情報の取得に失敗", ex);
        }
    }

    bool _inAd;

    static bool IsSpotifyAd(string appId, string? title, string? artist)
    {
        if (!appId.Contains("Spotify", StringComparison.OrdinalIgnoreCase)) return false;
        string t = (title ?? "").Trim();
        if (string.IsNullOrWhiteSpace(artist)) return true;
        return t is "Advertisement" or "Spotify" or "広告" || artist.Trim() == "Spotify";
    }

    static async Task<BitmapSource?> LoadThumbnailAsync(IRandomAccessStreamReference reference)
    {
        try
        {
            using var ras = await reference.OpenReadAsync();
            using var stream = ras.AsStreamForRead();
            var ms = new MemoryStream();
            await stream.CopyToAsync(ms);
            ms.Position = 0;
            var bmp = new BitmapImage();
            bmp.BeginInit();
            bmp.CacheOption = BitmapCacheOption.OnLoad;
            bmp.DecodePixelWidth = 96;
            bmp.StreamSource = ms;
            bmp.EndInit();
            bmp.Freeze();
            return bmp;
        }
        catch
        {
            return null;
        }
    }

    /// <summary>動作確認用：音を出さずに、指定の曲を再生中ということにする（--demo）。</summary>
    public void SetDemo(TrackInfo track, TimeSpan position)
    {
        Current = track;
        _anchorPos = position;
        _anchorTime = DateTimeOffset.Now;
        Changed?.Invoke();
    }

    /// <summary>再生位置を変えられるか（アプリが対応しているか）。</summary>
    public bool CanSeek
    {
        get
        {
            if (Current?.AppId == "demo") return true;
            try
            {
                return _session?.GetPlaybackInfo()?.Controls?.IsPlaybackPositionEnabled == true;
            }
            catch
            {
                return false;
            }
        }
    }

    /// <summary>指定の位置から再生する。表示はすぐその位置に合わせる。</summary>
    public async void Seek(TimeSpan position)
    {
        if (Current == null) return; // デモ（--demo）ではセッションなしで表示だけ動かす
        if (position < TimeSpan.Zero) position = TimeSpan.Zero;
        if (Current.Duration > TimeSpan.Zero && position > Current.Duration) position = Current.Duration - TimeSpan.FromMilliseconds(500);
        _anchorPos = position;
        _anchorTime = DateTimeOffset.Now;
        Changed?.Invoke();
        await Try(s => s.TryChangePlaybackPositionAsync(position.Ticks));
    }

    public async void Previous() => await Try(s => s.TrySkipPreviousAsync());
    public async void TogglePlayPause() => await Try(s => s.TryTogglePlayPauseAsync());
    public async void Next() => await Try(s => s.TrySkipNextAsync());

    async Task Try(Func<GlobalSystemMediaTransportControlsSession, IAsyncOperation<bool>> op)
    {
        if (_session == null) return;
        try
        {
            await op(_session);
        }
        catch (Exception ex)
        {
            Log.Write("再生操作に失敗", ex);
        }
    }
}
