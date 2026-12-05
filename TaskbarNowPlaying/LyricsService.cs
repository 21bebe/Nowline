using System.Globalization;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace Nowline;

internal sealed class LyricLine
{
    public TimeSpan Time { get; set; }
    public string Text { get; set; } = "";
}

internal sealed class LyricsResult
{
    public List<LyricLine>? Synced { get; set; }
    public string? Plain { get; set; }
    public bool Instrumental { get; set; }
    public bool NotFound { get; set; }
    public DateTime FetchedUtc { get; set; }
    /// <summary>表示のずらし量。プラスなら歌詞を先に進める。</summary>
    public int OffsetMs { get; set; }
    /// <summary>取得元（"LRCLIB" / "NetEase"）。</summary>
    public string? Source { get; set; }
    /// <summary>キャッシュの形式。取得元を増やしたときに「見つからない」キャッシュを取り直すのに使う。</summary>
    public int Version { get; set; }
    /// <summary>自分で選んだ歌詞（または「歌詞なし」）。自動では取り直さない。</summary>
    public bool Manual { get; set; }

    [JsonIgnore] public bool Error { get; set; }
    [JsonIgnore] public string Key { get; set; } = "";
}

/// <summary>
/// 歌詞を取ってきて、ローカルにキャッシュする。
/// まず LRCLIB (lrclib.net) を探し、時間付きの歌詞がなければ NetEase（網易雲音楽）を探す。
/// </summary>
internal sealed class LyricsService
{
    const int CacheVersion = 2; // 2: NetEase を追加
    static readonly HttpClient Http = CreateClient();
    static readonly Regex TimeTag = new(@"\[(\d{1,3}):(\d{1,2}(?:[.:]\d{1,3})?)\]", RegexOptions.Compiled);
    static readonly TimeSpan NotFoundRetry = TimeSpan.FromDays(3);

    readonly string _dir = Path.Combine(AppSettings.Dir, "lyrics");

    static HttpClient CreateClient()
    {
        var c = new HttpClient { BaseAddress = new Uri("https://lrclib.net/"), Timeout = TimeSpan.FromSeconds(10) };
        c.DefaultRequestHeaders.UserAgent.ParseAdd("Nowline/0.2");
        return c;
    }

    public static string MakeKey(string artist, string title)
    {
        var raw = $"{artist.Trim().ToLowerInvariant()}\n{title.Trim().ToLowerInvariant()}";
        return Convert.ToHexString(SHA1.HashData(Encoding.UTF8.GetBytes(raw))).ToLowerInvariant();
    }

    public async Task<LyricsResult> GetAsync(string title, string artist, string album, TimeSpan duration, CancellationToken ct)
    {
        var key = MakeKey(artist, title);
        var cached = LoadCache(key);
        bool staleNotFound = cached is { NotFound: true, Manual: false }
            && (cached.Version < CacheVersion || DateTime.UtcNow - cached.FetchedUtc > NotFoundRetry);
        if (cached != null && !staleNotFound)
        {
            cached.Key = key;
            return cached;
        }

        LyricsResult result;
        try
        {
            // YouTube などの動画タイトル（"歌手 - 曲名 (Official Video)"、チャンネル名が歌手）を曲名と歌手に直してから探す
            var (qTitle, qArtist, isVideo) = CleanForSearch(title, artist);
            if (isVideo) album = "";
            if (qTitle != title || qArtist != artist) Log.Write($"検索用に整形: {artist} - {title} → {qArtist} - {qTitle}");
            result = await FetchAsync(qTitle, qArtist, album, duration, ct);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            Log.Write($"歌詞の取得に失敗: {artist} - {title}", ex);
            return new LyricsResult { Error = true, Key = key };
        }

        result.Key = key;
        result.FetchedUtc = DateTime.UtcNow;
        result.Version = CacheVersion;
        if (cached != null) result.OffsetMs = cached.OffsetMs;
        Log.Write($"歌詞: {artist} - {title} → {(result.NotFound ? "見つからない" : $"{result.Source} {(result.Synced != null ? "時間付き" : result.Instrumental ? "インスト" : "時間なし")}")}");
        Save(result);
        return result;
    }

    async Task<LyricsResult> FetchAsync(string title, string artist, string album, TimeSpan duration, CancellationToken ct)
    {
        int secs = (int)Math.Round(duration.TotalSeconds);

        LyricsResult? lrclib = null;
        Exception? lrclibError = null;
        try
        {
            lrclib = await FetchLrclibAsync(title, artist, album, secs, ct);
            lrclib.Source ??= "LRCLIB";
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            lrclibError = ex;
            Log.Write("LRCLIB からの取得に失敗", ex);
        }
        if (lrclib?.Synced != null) return lrclib;

        // LRCLIB に時間付きの歌詞がなければ NetEase を探す
        LyricsResult? netease = null;
        Exception? neteaseError = null;
        try
        {
            netease = await NetEaseLyrics.FetchAsync(title, artist, secs, ct);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            neteaseError = ex;
            Log.Write("NetEase からの取得に失敗", ex);
        }
        if (netease?.Synced != null) return netease;
        if (lrclib is { NotFound: false }) return lrclib;
        if (netease != null) return netease;

        // どちらかが通信エラーなら「見つからない」と決めつけず、エラーとして扱う（キャッシュしない）
        if (lrclibError != null) throw lrclibError;
        if (neteaseError != null) throw neteaseError;
        return new LyricsResult { NotFound = true };
    }

    async Task<LyricsResult> FetchLrclibAsync(string title, string artist, string album, int secs, CancellationToken ct)
    {

        // 1. 曲名・アーティスト・アルバム・長さで完全一致を探す
        if (!string.IsNullOrWhiteSpace(album) && secs > 0)
        {
            var url = $"api/get?track_name={E(title)}&artist_name={E(artist)}&album_name={E(album)}&duration={secs}";
            using var resp = await Http.GetAsync(url, ct);
            if (resp.IsSuccessStatusCode)
            {
                using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync(ct));
                var r = FromJson(doc.RootElement);
                if (r != null) return r;
            }
            else if (resp.StatusCode != HttpStatusCode.NotFound)
            {
                resp.EnsureSuccessStatusCode();
            }
        }

        // 2. 曲名とアーティストで検索して、長さが近いものを選ぶ
        foreach (var a in ArtistCandidates(artist))
        {
            var r = await SearchAsync($"api/search?track_name={E(title)}&artist_name={E(a)}", secs, ct);
            if (r != null) return r;
        }

        // 3. キーワード検索
        var q = await SearchAsync($"api/search?q={E(title + " " + artist)}", secs, ct);
        return q ?? new LyricsResult { NotFound = true };
    }

    static IEnumerable<string> ArtistCandidates(string artist)
    {
        yield return artist;
        var first = SplitArtists(artist).FirstOrDefault();
        if (!string.IsNullOrEmpty(first) && first != artist) yield return first;
    }

    /// <summary>"A, B & C feat. D" のような表記を個々のアーティスト名に分ける。</summary>
    internal static List<string> SplitArtists(string artist)
        => artist.Split(new[] { ", ", ",", "、", " & ", " x ", " × ", " feat. ", " feat ", " ft. ", " with " }, StringSplitOptions.RemoveEmptyEntries)
            .Select(a => a.Trim())
            .Where(a => a.Length > 0)
            .ToList();

    static readonly Regex FeatPart = new(@"\s*[\(\[（](feat|ft|with)\.?\s[^\)\]）]*[\)\]）]", RegexOptions.IgnoreCase | RegexOptions.Compiled);

    // 動画タイトルに付く飾り：(Official Video)、【MV】、[Lyric Video]、(Audio) など
    static readonly Regex VideoTag = new(
        @"\s*[\(\[【［（「『]\s*[^\)\]】］）」』]*?(\bofficial\b|\bmusic\s*video\b|\bvideo\b|\bm\s*/?\s*v\b|\baudio\b|\blyrics?\b|\bvisuali[sz]er\b|\bhd\b|\b4k\b|\bfull\s*ver|公式|歌詞|ミュージック\s*ビデオ|ﾐｭｰｼﾞｯｸﾋﾞﾃﾞｵ|音源|試聴)[^\)\]】］）」』]*[\)\]】］）」』]",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);
    static readonly Regex ChannelSuffix = new(
        @"\s*(-\s*topic|vevo|official(\s*(youtube)?\s*channel)?|公式(チャンネル)?|channel|チャンネル)\s*$",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);
    static readonly string[] TitleSeparators = { " - ", " – ", " — ", " ｰ ", " / ", "／" };

    /// <summary>
    /// 動画サイトのタイトル・チャンネル名を、歌詞検索に使える曲名・歌手名に直す。
    /// 例: "YOASOBI「アイドル」 Official Music Video" / "Ayase / YOASOBI" や
    ///     "Queen – Bohemian Rhapsody (Official Video Remastered)" / "Queen Official"
    /// </summary>
    internal static (string Title, string Artist, bool IsVideo) CleanForSearch(string title, string artist)
    {
        string t = title.Trim(), a = artist.Trim();
        bool video = false;

        string stripped = VideoTag.Replace(t, "").Trim();
        if (stripped != t && stripped.Length > 0) { t = stripped; video = true; }
        // 末尾の "| xxx" や "Official Music Video" を落とす
        int bar = t.IndexOf(" | ", StringComparison.Ordinal);
        if (bar > 0) { t = t[..bar].Trim(); video = true; }
        var tail = Regex.Replace(t, @"\s+(official\s+)?(music\s+)?(video|mv|m/v|audio)$", "", RegexOptions.IgnoreCase).Trim();
        if (tail != t && tail.Length > 0) { t = tail; video = true; }

        string cleanArtist = ChannelSuffix.Replace(a, "").Trim();
        if (cleanArtist != a && cleanArtist.Length > 0) { a = cleanArtist; video = true; }

        // "歌手 - 曲名" の形なら分ける（左側が歌手名と重なるとき、または動画らしいとき）
        foreach (var sep in TitleSeparators)
        {
            int i = t.IndexOf(sep, StringComparison.Ordinal);
            if (i <= 0) continue;
            string left = t[..i].Trim(), right = t[(i + sep.Length)..].Trim();
            if (right.Length == 0) continue;
            bool overlaps = Contains(a, left) || Contains(left, a);
            if (overlaps || video)
            {
                a = left;
                t = right;
                video = true;
            }
            break;
        }

        // "YOASOBI「アイドル」" の形
        var m = Regex.Match(t, @"^(?<a>[^「『]+)[「『](?<t>[^」』]+)[」』]\s*$");
        if (m.Success && (Contains(a, m.Groups["a"].Value.Trim()) || Contains(m.Groups["a"].Value.Trim(), a) || video))
        {
            a = Regex.Replace(m.Groups["a"].Value, @"\s*\b(MV|PV|M/V)\s*$", "", RegexOptions.IgnoreCase).Trim();
            t = m.Groups["t"].Value.Trim();
            video = true;
        }
        return (t, a, video);

        static bool Contains(string x, string y)
            => y.Length > 0 && x.Replace(" ", "").Contains(y.Replace(" ", ""), StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>曲名から "(feat. ...)" を取り除く。</summary>
    internal static string StripFeat(string title) => FeatPart.Replace(title, "").Trim();

    async Task<LyricsResult?> SearchAsync(string url, int secs, CancellationToken ct)
    {
        using var resp = await Http.GetAsync(url, ct);
        resp.EnsureSuccessStatusCode();
        using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync(ct));
        if (doc.RootElement.ValueKind != JsonValueKind.Array) return null;

        var best = doc.RootElement.EnumerateArray()
            .Select(e => (Item: e, Diff: secs > 0 && e.TryGetProperty("duration", out var d) && d.ValueKind == JsonValueKind.Number
                ? Math.Abs(d.GetDouble() - secs) : 0))
            .Where(x => secs <= 0 || x.Diff <= 5)
            .Select(x => (x.Item, x.Diff, Result: FromJson(x.Item)))
            .Where(x => x.Result != null)
            .OrderBy(x => x.Result!.Synced != null ? 0 : x.Result!.Instrumental ? 2 : 1)
            .ThenBy(x => x.Diff)
            .FirstOrDefault();
        return best.Result;
    }

    static LyricsResult? FromJson(JsonElement e)
    {
        string? synced = e.TryGetProperty("syncedLyrics", out var s) && s.ValueKind == JsonValueKind.String ? s.GetString() : null;
        string? plain = e.TryGetProperty("plainLyrics", out var p) && p.ValueKind == JsonValueKind.String ? p.GetString() : null;
        bool instrumental = e.TryGetProperty("instrumental", out var i) && i.ValueKind == JsonValueKind.True;

        var lines = string.IsNullOrWhiteSpace(synced) ? null : ParseLrc(synced!);
        if (lines is { Count: 0 }) lines = null;
        if (lines == null && string.IsNullOrWhiteSpace(plain) && !instrumental) return null;
        return new LyricsResult { Synced = lines, Plain = plain, Instrumental = instrumental && lines == null && string.IsNullOrWhiteSpace(plain) };
    }

    public static List<LyricLine> ParseLrc(string lrc)
    {
        var list = new List<LyricLine>();
        foreach (var raw in lrc.Split('\n'))
        {
            var line = raw.TrimEnd('\r');
            var matches = TimeTag.Matches(line);
            if (matches.Count == 0) continue;
            var last = matches[^1];
            var text = line[(last.Index + last.Length)..].Trim();
            foreach (Match m in matches)
            {
                int min = int.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture);
                double sec = double.Parse(m.Groups[2].Value.Replace(':', '.'), CultureInfo.InvariantCulture);
                list.Add(new LyricLine { Time = TimeSpan.FromSeconds(min * 60 + sec), Text = text });
            }
        }
        return list.OrderBy(l => l.Time).ToList();
    }

    static string E(string s) => Uri.EscapeDataString(s ?? "");

    // ───────── 歌詞を選び直す ─────────

    internal sealed record Candidate(string Label, double DurationDiff, bool Synced, Func<CancellationToken, Task<LyricsResult?>> Load);

    /// <summary>LRCLIB と NetEase から候補を集める（長さが近い順、時間付き優先）。</summary>
    public async Task<List<Candidate>> SearchCandidatesAsync(string title, string artist, TimeSpan duration, CancellationToken ct)
    {
        var (t, a, _) = CleanForSearch(title, artist);
        double secs = duration.TotalSeconds;
        var list = new List<Candidate>();

        var lrclib = Task.Run(async () =>
        {
            var found = new List<Candidate>();
            using var resp = await Http.GetAsync($"api/search?q={E(StripFeat(t) + " " + a)}", ct);
            resp.EnsureSuccessStatusCode();
            using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync(ct));
            if (doc.RootElement.ValueKind != JsonValueKind.Array) return found;
            foreach (var e in doc.RootElement.EnumerateArray().Take(12))
            {
                var r = FromJson(e);
                if (r == null || r.Instrumental) continue;
                string name = e.TryGetProperty("trackName", out var n) ? n.GetString() ?? "" : "";
                string by = e.TryGetProperty("artistName", out var b) ? b.GetString() ?? "" : "";
                double d = e.TryGetProperty("duration", out var du) && du.ValueKind == JsonValueKind.Number ? du.GetDouble() : 0;
                r.Source = "LRCLIB";
                found.Add(new Candidate(Label(name, by, d, r.Synced != null, "LRCLIB"), Diff(d), r.Synced != null, _ => Task.FromResult<LyricsResult?>(r)));
            }
            return found;
        }, ct);

        var netease = Task.Run(async () =>
        {
            var found = new List<Candidate>();
            foreach (var s in (await NetEaseLyrics.SearchSongsAsync(NetEaseLyrics.QueryFor(t, a), 8, ct)))
            {
                var id = s.Id;
                // 時間付きかどうかは開くまで分からないので、ここでは「NetEase」とだけ出す
                found.Add(new Candidate(Label(s.Name, string.Join(", ", s.Artists), s.Seconds, null, "NetEase"), Diff(s.Seconds), true,
                    c => NetEaseLyrics.GetLyricAsync(id, c)));
            }
            return found;
        }, ct);

        foreach (var task in new[] { lrclib, netease })
        {
            try { list.AddRange(await task); }
            catch (Exception ex) when (!ct.IsCancellationRequested) { Log.Write("歌詞の候補の検索に失敗", ex); }
        }
        return list.OrderBy(c => c.DurationDiff > 5 ? 1 : 0).ThenBy(c => c.Synced ? 0 : 1).ThenBy(c => c.DurationDiff).Take(12).ToList();

        double Diff(double d) => secs > 0 && d > 0 ? Math.Abs(d - secs) : 999;

        static string Label(string name, string by, double d, bool? synced, string source)
        {
            string len = d > 0 ? $"{(int)d / 60}:{(int)d % 60:00}" : "-:--";
            string kind = synced switch { true => "時間付き", false => "時間なし", null => "" };
            return $"{name} / {by}  ({len}{(kind.Length > 0 ? "・" + kind : "")}・{source})";
        }
    }

    /// <summary>自分で選んだ歌詞をこの曲の歌詞として保存する。</summary>
    public LyricsResult SaveManual(string key, LyricsResult r)
    {
        r.Key = key;
        r.Manual = true;
        r.FetchedUtc = DateTime.UtcNow;
        r.Version = CacheVersion;
        r.OffsetMs = 0;
        Save(r);
        Log.Write($"歌詞を手で選びました: {(r.NotFound ? "歌詞なし" : r.Source)}");
        return r;
    }

    /// <summary>キャッシュを消す（取り直し用）。</summary>
    public void Forget(string key)
    {
        try
        {
            var path = Path.Combine(_dir, key + ".json");
            if (File.Exists(path)) File.Delete(path);
        }
        catch (Exception ex)
        {
            Log.Write("歌詞キャッシュの削除に失敗", ex);
        }
    }

    LyricsResult? LoadCache(string key)
    {
        try
        {
            var path = Path.Combine(_dir, key + ".json");
            return File.Exists(path) ? JsonSerializer.Deserialize<LyricsResult>(File.ReadAllText(path)) : null;
        }
        catch
        {
            return null;
        }
    }

    /// <summary>キャッシュに保存する（ずらし量の保存にも使う）。</summary>
    public void Save(LyricsResult r)
    {
        if (r.Error || string.IsNullOrEmpty(r.Key)) return;
        try
        {
            Directory.CreateDirectory(_dir);
            File.WriteAllText(Path.Combine(_dir, r.Key + ".json"), JsonSerializer.Serialize(r));
        }
        catch (Exception ex)
        {
            Log.Write("歌詞キャッシュの保存に失敗", ex);
        }
    }
}
