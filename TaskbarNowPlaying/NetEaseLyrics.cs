using System.Net.Http;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Nowline;

/// <summary>
/// NetEase（網易雲音楽）から歌詞を取る。日本の曲の時間付き歌詞が多い。
/// 非公式の API なので、仕様が変わると使えなくなることがある（そのときは LRCLIB だけで動く）。
/// </summary>
internal static class NetEaseLyrics
{
    static readonly HttpClient Http = CreateClient();

    /// <summary>先頭に入っている「作词 : ○○」のようなクレジット行。</summary>
    static readonly Regex Credit = new(
        @"^\s*(作词|作詞|作曲|编曲|編曲|制作人|制作|混音|母带|母帶|录音|錄音|和声|和聲|监制|監製|出品|发行|發行|统筹|吉他|贝斯|鼓|弦乐|配唱|人声|OP|SP|Lyrics?|Lyricist|Compose[rd]?|Produce[rd]?|Arrange[rd]?|Mix(ed|ing)?|Master(ed|ing)?|Recorded|Remix(ed|er)?|Vocals?|Rap|Beat|Track|Programming|Bass|Guitar|Drums?|Chorus|Engineer(ed)?|Artwork|Video|Illust(ration)?)( by)?\s*[:：]",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    static readonly Regex NonWord = new(@"[\s\p{P}\p{S}]+", RegexOptions.Compiled);

    static HttpClient CreateClient()
    {
        var c = new HttpClient { BaseAddress = new Uri("https://music.163.com/"), Timeout = TimeSpan.FromSeconds(10) };
        c.DefaultRequestHeaders.UserAgent.ParseAdd("Mozilla/5.0 (Windows NT 10.0; Win64; x64)");
        c.DefaultRequestHeaders.Referrer = new Uri("https://music.163.com/");
        return c;
    }

    /// <summary>空白・記号を除いて小文字にした比較用の文字列。</summary>
    static string Norm(string s) => NonWord.Replace(s.ToLowerInvariant(), "");

    internal sealed record Song(long Id, string Name, List<string> Artists, double Seconds);

    /// <summary>曲を検索する（歌詞はまだ取らない）。</summary>
    internal static async Task<List<Song>> SearchSongsAsync(string query, int limit, CancellationToken ct)
    {
        using var form = new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["s"] = query,
            ["type"] = "1",
            ["limit"] = limit.ToString(),
            ["offset"] = "0",
        });
        using var resp = await Http.PostAsync("api/cloudsearch/pc", form, ct);
        resp.EnsureSuccessStatusCode();
        using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync(ct));
        var list = new List<Song>();
        if (!doc.RootElement.TryGetProperty("result", out var result)
            || !result.TryGetProperty("songs", out var songs)
            || songs.ValueKind != JsonValueKind.Array)
            return list;

        foreach (var s in songs.EnumerateArray())
        {
            if (!s.TryGetProperty("id", out var idEl) || !idEl.TryGetInt64(out long id)) continue;
            string name = s.TryGetProperty("name", out var n) ? n.GetString() ?? "" : "";
            var artists = s.TryGetProperty("ar", out var ar) && ar.ValueKind == JsonValueKind.Array
                ? ar.EnumerateArray().Select(a => a.TryGetProperty("name", out var an) ? an.GetString() ?? "" : "").Where(a => a.Length > 0).ToList()
                : new List<string>();
            double secs = s.TryGetProperty("dt", out var dt) && dt.ValueKind == JsonValueKind.Number ? dt.GetDouble() / 1000.0 : 0;
            list.Add(new Song(id, name, artists, secs));
        }
        return list;
    }

    internal static string QueryFor(string title, string artist)
        => $"{LyricsService.StripFeat(title)} {LyricsService.SplitArtists(artist).FirstOrDefault() ?? artist}";

    public static async Task<LyricsResult?> FetchAsync(string title, string artist, int secs, CancellationToken ct)
    {
        string cleanTitle = LyricsService.StripFeat(title);
        var ourArtists = LyricsService.SplitArtists(artist).Select(Norm).Where(a => a.Length > 0).ToList();
        string wantTitle = Norm(cleanTitle);
        LyricsResult? fallback = null;

        foreach (var s in await SearchSongsAsync(QueryFor(title, artist), 10, ct))
        {
            // 曲名・アーティスト・長さが合うものだけを使う（違う曲の歌詞を出さないため）
            string gotTitle = Norm(LyricsService.StripFeat(s.Name));
            if (wantTitle.Length == 0 || !(gotTitle == wantTitle || gotTitle.StartsWith(wantTitle) || wantTitle.StartsWith(gotTitle) && gotTitle.Length > 0))
                continue;

            var names = s.Artists.Select(Norm).Where(a => a.Length > 0).ToList();
            if (ourArtists.Count > 0 && !names.Any(g => ourArtists.Any(o => g.Contains(o) || o.Contains(g))))
                continue;

            if (secs > 0 && s.Seconds > 0 && Math.Abs(s.Seconds - secs) > 4) continue;

            var r = await GetLyricAsync(s.Id, ct);
            if (r?.Synced != null) return r;
            fallback ??= r;
        }
        return fallback;
    }

    internal static async Task<LyricsResult?> GetLyricAsync(long id, CancellationToken ct)
    {
        using var resp = await Http.GetAsync($"api/song/lyric?id={id}&lv=1", ct);
        resp.EnsureSuccessStatusCode();
        using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync(ct));
        var root = doc.RootElement;

        if (root.TryGetProperty("nolyric", out var nl) && nl.ValueKind == JsonValueKind.True)
            return new LyricsResult { Instrumental = true, Source = "NetEase" };

        string lrc = root.TryGetProperty("lrc", out var l) && l.TryGetProperty("lyric", out var ly) && ly.ValueKind == JsonValueKind.String
            ? ly.GetString() ?? ""
            : "";
        if (string.IsNullOrWhiteSpace(lrc)) return null;

        var lines = LyricsService.ParseLrc(lrc).Where(x => !Credit.IsMatch(x.Text)).ToList();
        // 時間が全部 0 付近なら「時間なし」の歌詞として扱う
        bool timed = lines.Count > 2 && lines.Count(x => x.Time > TimeSpan.FromSeconds(1)) > lines.Count / 2;
        if (timed)
        {
            // 先頭の空行は捨てる
            while (lines.Count > 0 && string.IsNullOrWhiteSpace(lines[0].Text)) lines.RemoveAt(0);
            return new LyricsResult { Synced = lines, Source = "NetEase" };
        }

        var plainLines = lines.Count > 0
            ? lines.Select(x => x.Text)
            : lrc.Replace("\r", "").Split('\n').Where(x => !Credit.IsMatch(x));
        var plain = string.Join("\n", plainLines).Trim();
        return plain.Length > 0 ? new LyricsResult { Plain = plain, Source = "NetEase" } : null;
    }
}
