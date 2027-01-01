using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Net.Http;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace PlayerShell
{
    public class HeroData
    {
        public UnifiedItem Item { get; set; } = new UnifiedItem();
        public string WidePic { get; set; } = "";
        public string Intro { get; set; } = "";
    }

    public class DoubanTabData
    {
        public string Name { get; set; } = "";
        public string Sub { get; set; } = "豆瓣实时榜单";
        public List<UnifiedItem> Items { get; set; } = new List<UnifiedItem>();
        public List<HeroData> Heroes { get; set; } = new List<HeroData>();
    }

    public class DoubanService
    {
        public static readonly string[] TabNames = { "热门电影", "热播剧集", "热播综艺", "电影榜", "电视剧榜", "动漫" };
        private readonly ConcurrentDictionary<int, (DateTime at, DoubanTabData data)> _tabCache = new ConcurrentDictionary<int, (DateTime, DoubanTabData)>();
        private readonly ConcurrentDictionary<string, (DateTime at, JsonElement doc)> _subjectCache = new ConcurrentDictionary<string, (DateTime, JsonElement)>();
        private readonly ConcurrentDictionary<int, ConcurrentDictionary<string, byte>> _seenIds = new ConcurrentDictionary<int, ConcurrentDictionary<string, byte>>();
        private readonly ConcurrentDictionary<string, (DateTime at, List<UnifiedItem> items)> _suggestCache = new ConcurrentDictionary<string, (DateTime, List<UnifiedItem>)>(StringComparer.OrdinalIgnoreCase);
        private readonly ConcurrentDictionary<string, (DateTime at, string url)> _wideStillCache = new ConcurrentDictionary<string, (DateTime, string)>(StringComparer.Ordinal);

        private async Task<JsonElement> GetJsonAsync(string url, string referer = "https://movie.douban.com/")
        {
            using var req = new HttpRequestMessage(HttpMethod.Get, url);
            req.Headers.TryAddWithoutValidation("User-Agent", "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/126.0.0.0 Safari/537.36 Edg/126.0.0.0");
            req.Headers.TryAddWithoutValidation("Referer", referer);
            using var cts = new CancellationTokenSource(12000);
            using var resp = await HttpUtil.Shared.SendAsync(req, cts.Token);
            resp.EnsureSuccessStatusCode();
            string txt = await resp.Content.ReadAsStringAsync(cts.Token);
            using var doc = JsonDocument.Parse(txt);
            return doc.RootElement.Clone();
        }

        private static string ExtractId(JsonElement x)
        {
            string id = JsonExt.Str(x, "id");
            if (!string.IsNullOrEmpty(id)) return id;
            string u = JsonExt.Str(x, "url") + JsonExt.Str(x, "uri");
            var m = Regex.Match(u, @"subject/(\d+)");
            return m.Success ? m.Groups[1].Value : "";
        }

        private UnifiedItem FromSubject(JsonElement x, int tab, string catLabel)
        {
            string id = ExtractId(x);
            string title = JsonExt.Str(x, "title");
            string rate = JsonExt.Str(x, "rate");
            if (string.IsNullOrEmpty(rate)) rate = JsonExt.Str(x, "score");
            string cover = JsonExt.Str(x, "cover");
            if (string.IsNullOrEmpty(cover)) cover = JsonExt.Str(x, "cover_url");
            string ep = JsonExt.Str(x, "episodes_info");
            if (string.IsNullOrEmpty(ep)) ep = JsonExt.Str(x, "episodes_info");

            string u = JsonExt.Str(x, "url");
            var ym = Regex.Match(u, @"year=(\d{4})");
            string year = ym.Success ? ym.Groups[1].Value : "";

            bool isMovie = tab == 0 || tab == 3;
            if (tab == 5) isMovie = string.IsNullOrEmpty(ep); // anime: refine via ep or id lookup
            if (tab == 2) isMovie = false;
            if (tab == 1 || tab == 4) isMovie = false;

            int totalEp = 1;
            var me = Regex.Match(ep, @"(\d+)");
            if (me.Success) int.TryParse(me.Groups[1].Value, out totalEp);
            string rem = !string.IsNullOrEmpty(ep) ? ep : (isMovie ? "电影" : "剧集");
            string sub = (rate.Length > 0 ? "★ " + rate + " · " : "") + rem;
            string pc = AppServices.Img.ProxyUrl(cover);

            return new UnifiedItem
            {
                Key = "db_" + id,
                Title = title, Name = title, Year = year,
                Pic = pc, Poster = pc, Backdrop = pc,
                Sub = sub, Rem = rem, Badge = rem,
                Rate = rate, Kind = isMovie ? "movie" : "series", TotalEp = Math.Max(1, totalEp),
                SourceId = "", SiteKey = "", SiteName = "豆瓣榜单", Cat = catLabel,
                VodId = id
            };
        }

        private async Task<List<UnifiedItem>> FetchSubjectsAsync(string url, int tab, string catLabel, string listProp)
        {
            var root = await GetJsonAsync(url);
            var res = new List<UnifiedItem>();
            if (root.ValueKind == JsonValueKind.Array)
            {
                foreach (var x in root.EnumerateArray()) res.Add(FromSubject(x, tab, catLabel));
            }
            else if (!string.IsNullOrEmpty(listProp) && root.TryGetProperty(listProp, out var arr) && arr.ValueKind == JsonValueKind.Array)
            {
                foreach (var x in arr.EnumerateArray()) res.Add(FromSubject(x, tab, catLabel));
            }
            return res.Where(x => !string.IsNullOrEmpty(x.VodId) && !string.IsNullOrEmpty(x.Title)).ToList();
        }

        public async Task<DoubanTabData> GetHomeTabAsync(int tab)
        {
            if (tab < 0 || tab > 5) tab = 0;
            if (_tabCache.TryGetValue(tab, out var tc) && (DateTime.UtcNow - tc.at).TotalMinutes < 10)
                return tc.data;

            string enc(string s) => Uri.EscapeDataString(s);
            List<UnifiedItem> items = new List<UnifiedItem>();

            try
            {
                switch (tab)
                {
                    case 0:
                        items = await FetchSubjectsAsync("https://movie.douban.com/j/search_subjects?type=movie&tag=" + enc("热门") + "&page_limit=30&page_start=0", 0, "电影", "subjects");
                        break;
                    case 1:
                        items = await FetchSubjectsAsync("https://movie.douban.com/j/new_search_subjects?sort=T&range=0,10&tags=" + enc("电视剧") + "&start=0&limit=30", 1, "剧集", "data");
                        break;
                    case 2:
                        items = await FetchSubjectsAsync("https://movie.douban.com/j/search_subjects?type=tv&tag=" + enc("综艺") + "&page_limit=30&page_start=0", 2, "综艺", "subjects");
                        break;
                    case 3:
                        items = await FetchSubjectsAsync("https://movie.douban.com/j/chart/top_list?type=11&interval_id=100:90&action=&start=0&limit=30", 3, "电影榜", "");
                        break;
                    case 4:
                        items = await FetchSubjectsAsync("https://movie.douban.com/j/new_search_subjects?sort=R&range=0,10&tags=" + enc("电视剧") + "&start=0&limit=30", 4, "电视剧榜", "data");
                        if (items.Count == 0)
                            items = await FetchSubjectsAsync("https://movie.douban.com/j/new_search_subjects?sort=T&range=0,10&tags=" + enc("电视剧") + "&start=0&limit=30", 4, "电视剧榜", "data");
                        break;
                    case 5:
                    {
                        var taskA = FetchSubjectsAsync("https://movie.douban.com/j/new_search_subjects?sort=T&range=0,10&tags=" + enc("动画") + "&start=0&limit=22", 5, "动漫", "data");
                        var taskB = FetchSubjectsAsync("https://movie.douban.com/j/search_subjects?type=tv&tag=" + enc("日本动画") + "&page_limit=12&page_start=0", 5, "动漫番剧", "subjects");
                        var suggests = new List<Task<List<UnifiedItem>>>();
                        foreach (string kw in new[] { "凡人修仙传", "仙逆", "吞噬星空" })
                        {
                            suggests.Add(Task.Run(async () =>
                            {
                                try
                                {
                                    var r = await GetJsonAsync("https://movie.douban.com/j/subject_suggest?q=" + enc(kw));
                                    var l = new List<UnifiedItem>();
                                    if (r.ValueKind == JsonValueKind.Array)
                                    {
                                        foreach (var x in r.EnumerateArray())
                                        {
                                            var it = FromSubject(x, 5, "动漫番剧");
                                            it.Kind = "series"; it.Sub = (it.Rate.Length > 0 ? "★ " + it.Rate + " · " : "") + "番剧"; it.Rem = "番剧"; it.Badge = "番剧";
                                            l.Add(it);
                                        }
                                    }
                                    return l;
                                }
                                catch { return new List<UnifiedItem>(); }
                            }));
                        }
                        await Task.WhenAll(new Task[] { taskA, taskB }.Concat(suggests).ToArray());
                        items.AddRange(taskA.Result);
                        items.AddRange(taskB.Result);
                        foreach (var s in suggests) items.AddRange(s.Result);
                        items = items.GroupBy(x => x.VodId).Select(g => g.First()).ToList();
                        break;
                    }
                }
            }
            catch (Exception ex)
            {
                Storage.Log("Douban tab " + tab + " failed: " + ex.Message);
            }

            var seenMap = new ConcurrentDictionary<string, byte>();
            foreach (var it0 in items) if (!string.IsNullOrEmpty(it0.VodId)) seenMap.TryAdd(it0.VodId, 0);
            _seenIds[tab] = seenMap;
            var tabData = new DoubanTabData { Name = TabNames[tab], Items = items };

            // Build hero data for top 3 items with wide stills + real intro
            var top = items.Take(3).ToList();
            var heroTasks = top.Select(it => Task.Run(async () =>
            {
                var hd = new HeroData { Item = it, WidePic = it.Poster, Intro = "" };
                try
                {
                    var photosRoot = await GetJsonAsync($"https://m.douban.com/rexxar/api/v2/movie/{it.VodId}/photos?type=S&limit=8", "https://m.douban.com/");
                    if (photosRoot.TryGetProperty("photos", out var ph) && ph.ValueKind == JsonValueKind.Array)
                    {
                        foreach (var p in ph.EnumerateArray())
                        {
                            if (p.TryGetProperty("image", out var im) && im.TryGetProperty("large", out var lg))
                            {
                                int w = JsonExt.Int(lg, "width", 0), h = JsonExt.Int(lg, "height", 1);
                                string u = JsonExt.Str(lg, "url");
                                if (w >= 800 && w > h && u.Length > 0)
                                {
                                    hd.WidePic = AppServices.Img.ProxyUrl(u);
                                    break;
                                }
                            }
                        }
                    }
                }
                catch { }
                try
                {
                    var meta = await GetSubjectMetaAsync(it.VodId);
                    hd.Intro = JsonExt.Str(meta, "intro");
                    string introShort = hd.Intro.Length > 92 ? hd.Intro.Substring(0, 92) + "…" : hd.Intro;
                    hd.Intro = introShort;
                    string kindField = "is_tv";
                    bool isTv = meta.TryGetProperty(kindField, out var tvEl) && (tvEl.ValueKind == JsonValueKind.True || tvEl.ToString() == "True" || tvEl.ToString() == "true");
                    int epCount = JsonExt.Int(meta, "episodes_count", 0);
                    if (tab == 5 || tab == 0 || tab == 1 || tab == 2 || tab == 3 || tab == 4)
                    {
                        // correct kind using rexxar is_tv for accuracy
                        it.Kind = isTv ? "series" : "movie";
                        if (epCount > 0) { it.TotalEp = epCount; it.Rem = "全" + epCount + "集"; it.Badge = epCount + "集"; }
                        it.Sub = (it.Rate.Length > 0 ? "★ " + it.Rate + " · " : "") + it.Rem;
                    }
                    string yr = meta.TryGetProperty("year", out var yEl) ? yEl.ToString() : "";
                    it.Desc = hd.Intro;
                    if (yr.Length > 0 && !it.Sub.Contains(yr)) it.Sub = yr + " · " + it.Sub;
                }
                catch { }
                return hd;
            })).ToList();

            try
            {
                var allTask = Task.WhenAll(heroTasks);
                var finished = await Task.WhenAny(allTask, Task.Delay(6000));
                if (finished == allTask)
                    tabData.Heroes = heroTasks.Select(t => t.Result).ToList();
                else
                    tabData.Heroes = top.Select(it => new HeroData { Item = it, WidePic = it.Poster }).ToList();
            }
            catch
            {
                tabData.Heroes = top.Select(it => new HeroData { Item = it, WidePic = it.Poster }).ToList();
            }

            if (items.Count > 0) _tabCache[tab] = (DateTime.UtcNow, tabData);
            return tabData;
        }

        // 分页续载：从 start 游标往后拉 30 部/页，按本会话已发 id 去重，最多连拉 3 页防整页重复导致空页
        public async Task<Tuple<List<UnifiedItem>, int, bool>> GetHomeMoreAsync(int tab, int start)
        {
            if (tab < 0 || tab > 5) tab = 0;
            if (start < 0) start = 0;
            if (start > 5000) return Tuple.Create(new List<UnifiedItem>(), start, false);

            var seen = _seenIds.GetOrAdd(tab, _ => new ConcurrentDictionary<string, byte>());
            string enc(string s) => Uri.EscapeDataString(s);

            int curStart = start;
            for (int attempt = 0; attempt < 3; attempt++)
            {
                string url = "";
                string prop = "";
                string catLabel = "";
                switch (tab)
                {
                    case 0:
                        url = "https://movie.douban.com/j/search_subjects?type=movie&tag=" + enc("热门") + "&page_limit=30&page_start=" + curStart;
                        prop = "subjects"; catLabel = "电影"; break;
                    case 1:
                        url = "https://movie.douban.com/j/new_search_subjects?sort=T&range=0,10&tags=" + enc("电视剧") + "&start=" + curStart + "&limit=30";
                        prop = "data"; catLabel = "剧集"; break;
                    case 2:
                        url = "https://movie.douban.com/j/search_subjects?type=tv&tag=" + enc("综艺") + "&page_limit=30&page_start=" + curStart;
                        prop = "subjects"; catLabel = "综艺"; break;
                    case 3:
                        url = "https://movie.douban.com/j/chart/top_list?type=11&interval_id=100:90&action=&start=" + curStart + "&limit=30";
                        prop = ""; catLabel = "电影榜"; break;
                    case 4:
                        url = "https://movie.douban.com/j/new_search_subjects?sort=R&range=0,10&tags=" + enc("电视剧") + "&start=" + curStart + "&limit=30";
                        prop = "data"; catLabel = "电视剧榜"; break;
                    default:
                        url = "https://movie.douban.com/j/new_search_subjects?sort=T&range=0,10&tags=" + enc("动漫") + "&start=" + curStart + "&limit=30";
                        prop = "data"; catLabel = "动漫"; break;
                }

                try
                {
                    var page = await FetchSubjectsAsync(url, tab, catLabel, prop);
                    int rawCount = page.Count;
                    if (rawCount == 0)
                    {
                        return Tuple.Create(new List<UnifiedItem>(), curStart, false);
                    }
                    curStart += rawCount;
                    var fresh = new List<UnifiedItem>();
                    foreach (var it in page)
                    {
                        if (string.IsNullOrEmpty(it.VodId)) continue;
                        if (seen.TryAdd(it.VodId, 0)) fresh.Add(it);
                    }
                    if (fresh.Count > 0)
                    {
                        return Tuple.Create(fresh, curStart, true);
                    }
                }
                catch (Exception ex)
                {
                    Storage.Log("Douban more tab " + tab + " start=" + curStart + " err: " + ex.Message);
                    return Tuple.Create(new List<UnifiedItem>(), curStart, true);
                }
            }
            return Tuple.Create(new List<UnifiedItem>(), curStart, true);
        }

        // Public suggest + wide still helpers for non-Douban shelf hero enrichment (cached, never touches caller's VodId/SiteKey).
        public async Task<List<UnifiedItem>> SuggestByTitleAsync(string q, int limit = 6)
        {
            q = (q ?? "").Trim();
            if (q.Length == 0) return new List<UnifiedItem>();
            if (limit < 1) limit = 1;
            if (limit > 10) limit = 10;
            if (_suggestCache.TryGetValue(q, out var c) && (DateTime.UtcNow - c.at).TotalMinutes < 10)
                return c.items.Take(limit).ToList();

            string url = "https://movie.douban.com/j/subject_suggest?q=" + Uri.EscapeDataString(q);
            var root = await GetJsonAsync(url, "https://movie.douban.com/");
            var list = new List<UnifiedItem>();
            if (root.ValueKind == JsonValueKind.Array)
            {
                foreach (var x in root.EnumerateArray())
                {
                    var it = FromSubject(x, 1, "剧集");
                    if (!string.IsNullOrEmpty(it.VodId) && !string.IsNullOrEmpty(it.Title)) list.Add(it);
                }
            }
            if (_suggestCache.Count > 300)
            {
                foreach (var kv in _suggestCache.Where(kv => (DateTime.UtcNow - kv.Value.at).TotalMinutes >= 10).Take(80).ToList())
                    _suggestCache.TryRemove(kv.Key, out _);
            }
            _suggestCache[q] = (DateTime.UtcNow, list);
            return list.Take(limit).ToList();
        }

        public async Task<string> GetWideStillUrlAsync(string doubanId)
        {
            if (string.IsNullOrEmpty(doubanId)) return "";
            if (_wideStillCache.TryGetValue(doubanId, out var wc) && (DateTime.UtcNow - wc.at).TotalHours < 2)
                return wc.url;
            string outp = "";
            try
            {
                var photosRoot = await GetJsonAsync($"https://m.douban.com/rexxar/api/v2/movie/{doubanId}/photos?type=S&limit=8", "https://m.douban.com/");
                if (photosRoot.TryGetProperty("photos", out var ph) && ph.ValueKind == JsonValueKind.Array)
                {
                    foreach (var p in ph.EnumerateArray())
                    {
                        if (p.TryGetProperty("image", out var im) && im.TryGetProperty("large", out var lg))
                        {
                            int w = JsonExt.Int(lg, "width", 0), h = JsonExt.Int(lg, "height", 1);
                            string u = JsonExt.Str(lg, "url");
                            if (w >= 800 && w > h && u.Length > 0) { outp = AppServices.Img.ProxyUrl(u); break; }
                        }
                    }
                }
            }
            catch { outp = ""; }
            _wideStillCache[doubanId] = (DateTime.UtcNow, outp);
            return outp;
        }

        public async Task<JsonElement> GetSubjectMetaAsync(string doubanId)
        {
            if (_subjectCache.TryGetValue(doubanId, out var c) && (DateTime.UtcNow - c.at).TotalHours < 2)
                return c.doc;
            var el = await GetJsonAsync($"https://m.douban.com/rexxar/api/v2/movie/{doubanId}", $"https://m.douban.com/movie/subject/{doubanId}");
            _subjectCache[doubanId] = (DateTime.UtcNow, el);
            return el;
        }

        public async Task FillItemMetaAsync(UnifiedItem it)
        {
            if (it == null || string.IsNullOrEmpty(it.VodId) || it.SourceId != "") return;
            try
            {
                var meta = await GetSubjectMetaAsync(it.VodId);
                string intro = JsonExt.Str(meta, "intro");
                if (!string.IsNullOrEmpty(intro)) it.Desc = intro;
                bool isTv = meta.TryGetProperty("is_tv", out var tvEl) && (tvEl.ValueKind == JsonValueKind.True || tvEl.ToString() == "true" || tvEl.ToString() == "True");
                it.Kind = isTv ? "series" : "movie";
                int eps = JsonExt.Int(meta, "episodes_count", 0);
                if (eps > 0) { it.TotalEp = eps; it.Rem = "全" + eps + "集"; }
                string yr = meta.TryGetProperty("year", out var yEl) ? yEl.ToString() : "";
                if (meta.TryGetProperty("actors", out var ac) && ac.ValueKind == JsonValueKind.Array)
                {
                    var names = ac.EnumerateArray().Select(a => JsonExt.Str(a, "name")).Where(n => !string.IsNullOrEmpty(n)).Take(8);
                    string j = string.Join(", ", names);
                    if (!string.IsNullOrEmpty(j)) it.Actor = "主演：" + j;
                }
                if (meta.TryGetProperty("rating", out var rEl)) { string rt = JsonExt.Str(rEl, "value"); if (rt.Length > 0) it.Rate = rt; }
                it.Sub = (it.Rate.Length > 0 ? "★ " + it.Rate + " · " : "") + (it.Kind == "movie" ? "电影" : "剧集") + (yr.Length > 0 ? " · " + yr : "") + (it.Kind == "series" && eps > 0 ? " · 全" + eps + "集" : "");
            }
            catch (Exception ex) { Storage.Log("FillItemMeta err: " + ex.Message); }
        }

    }
}
