using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace PlayerShell
{
    public class CandLineView
    {
        [System.Text.Json.Serialization.JsonIgnore]
        public string ProbeKey { get; set; } = "";
        public string LineUid { get; set; } = "";
        public string Flag { get; set; } = "";
        public string Name { get; set; } = "";
        public bool IsFree { get; set; }
        public int EpCount { get; set; }
        public string Quality { get; set; } = "";        // main label for display (nominal until probed; probed label after)
        public string NominalQuality { get; set; } = ""; // pure local filename nominal label (never overwritten by probe)
        [System.Text.Json.Serialization.JsonIgnore]
        public int QualityScore { get; set; }
        public bool QualityReal { get; set; }
        public string ProbeState { get; set; } = "nominal"; // nominal | probing | probed | downgraded | timeout
        public int RealWidth { get; set; }
        public int RealHeight { get; set; }
        public double SpeedMbps { get; set; }
        public List<RawEp> Eps { get; set; } = new List<RawEp>();
    }

    public class DetailCandidate
    {
        public string Id { get; set; } = "";
        public string SourceId { get; set; } = "";
        public string SourceKind { get; set; } = "cat";
        public string SourceName { get; set; } = "";
        public string SiteKey { get; set; } = "";
        public string SiteName { get; set; } = "";
        public string Group { get; set; } = "netfree";
        public string GroupLabel { get; set; } = "免登";
        public string VodId { get; set; } = "";
        public string Poster { get; set; } = "";
        public string Intro { get; set; } = "";
        public string Actor { get; set; } = "";
        public string Remarks { get; set; } = "";
        public int TotalHint { get; set; }
        public string ItemKind { get; set; } = "";
        // r57: cached representative-line sort key for the incremental probe-backfill resort (see ResortSessionAfterProbe).
        public (int repEp, int repQ, int totalEp) R57KeyCache;
        public bool R57KeyDirty = true;
        public List<CandLineView> Lines { get; set; } = new List<CandLineView>();
    }

    public class DetailSession
    {
        public string SessionId { get; set; } = "";
        public UnifiedItem Item { get; set; } = new UnifiedItem();
        public List<DetailCandidate> Candidates { get; set; } = new List<DetailCandidate>();
        public ConcurrentDictionary<string, (CatSite catSite, JsonCmsSite jsonSite, SourceConfig src)> Targets = new ConcurrentDictionary<string, (CatSite, JsonCmsSite, SourceConfig)>();
        public ConcurrentDictionary<string, List<RawLine>> RawLinesMap = new ConcurrentDictionary<string, List<RawLine>>();
        // Exact lookup by LineUid -> (RawLine, owning CandLineView) so switching lines/episodes NEVER resolves a different line.
        public ConcurrentDictionary<string, KeyValuePair<RawLine, CandLineView>> LinesByUid = new ConcurrentDictionary<string, KeyValuePair<RawLine, CandLineView>>();
        public string DefaultCandidateId { get; set; } = "";
        public int DefaultLineIdx { get; set; } = 0;
        public int DefaultEpIndex { get; set; } = 0;
        public double ResumeSec { get; set; } = 0;
        public string Message { get; set; } = "";
        public readonly object ProbeStageLock = new object();
        public bool DirectProbe = false; // r41: entered from a non-exact search card -> skip episode filter, probe this source directly
        public bool FunnelPhase2Opened = false;
        public bool FunnelPhase3Opened = false;
        public HashSet<string> FunnelP1Keys = new HashSet<string>(StringComparer.Ordinal);
        public HashSet<string> FunnelP2Keys = new HashSet<string>(StringComparer.Ordinal);
        public string Wd { get; set; } = "";
        [System.Text.Json.Serialization.JsonIgnore]
        public object SyncRoot { get; } = new object();
    }

    public static class AppServices
    {
        public static LocalImageServer Img = new LocalImageServer();
        public static EmbyHost Emby = new EmbyHost();
        public static JsonCmsHost Json = new JsonCmsHost();
        public static DoubanService Db = new DoubanService();

        public static readonly JsonSerializerOptions Camel = new JsonSerializerOptions
        {
            PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
            PropertyNameCaseInsensitive = true,
            Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
        };

        private static readonly ConcurrentDictionary<string, DetailSession> _sessions = new ConcurrentDictionary<string, DetailSession>();
        private static readonly ConcurrentQueue<string> _sessionOrder = new ConcurrentQueue<string>();

        public static void InitBase()
        {
            Storage.Init();
            Storage.Log("InitBase Storage.Init done processMs=" + Program.ElapsedMs());
            // Preserve user EnabledSites choices across launches (previously reset to null every launch).
            Img.Start();
            Storage.Log("InitBase Img.Start done processMs=" + Program.ElapsedMs());
            // r52: off the startup path — drop stale logs and scrub what mpv itself logged last time.
            _ = Task.Run(() => Storage.MaintainLogs());
            // Start ALL enabled cat sources concurrently in background (each isolated CatHost instance)
            _ = Task.Run(async () =>
            {
                try { await CatManager.EnsureAllStartedAsync(); }
                catch (Exception ex) { Storage.Log("Initial multi-cat start err: " + ex.Message); }
            });
            // Low-frequency cover cache auto-limit checker (only runs when its switch is ON; ON by default since r52)
            _ = Task.Run(async () =>
            {
                while (true)
                {
                    try
                    {
                        await Task.Delay(TimeSpan.FromMinutes(5));
                        if (Storage.Settings != null && Storage.Settings.CoverCacheAutoLimit) TrimCoverCacheIfEnabled();
                    }
                    catch { }
                }
            });
            // Try background Emby silent token refresh if user/pw already saved
            foreach (var s in Storage.Settings.Sources.Where(x => x.Kind == "emby" && x.On && !string.IsNullOrEmpty(x.User) && !string.IsNullOrEmpty(x.Pw)))
            {
                _ = Task.Run(async () =>
                {
                    try { await Emby.EnsureReadyAsync(s); } catch (Exception ex) { Storage.Log("Emby bg auth: " + ex.Message); }
                });
            }
        }

        private static int _shutdownCalled = 0;
        public static void Shutdown()
        {
            if (Interlocked.CompareExchange(ref _shutdownCalled, 1, 0) != 0) return;
            try { Storage.FlushAll(); } catch { }
            try { CatManager.DisposeAll(); } catch { }
            try { Img.Dispose(); } catch { }
            try { Storage.FlushAll(); } catch { }
        }

        // Hidden built-in source (pure package): keep functional in site/search, never reveal URL or allow delete/toggle.
        public static bool ShouldOmitSourceUrl(string sourceId) => string.Equals(sourceId, BuiltinSourceIds.PureMumao, StringComparison.Ordinal);

        public static List<SourceConfig> EnabledSources()
        {
            return Storage.Settings.Sources.Where(s => s.On).ToList();
        }

        public static object GetSourcesView()
        {
            // r52: snapshot under the model lock — add / toggle / delete mutate the same list under this lock.
            lock (Storage.ModelLock) return BuildSourcesViewLocked();
        }

        private static object BuildSourcesViewLocked()
        {
            return Storage.Settings.Sources.Select(s =>
            {
                bool hiddenB = ShouldOmitSourceUrl(s.Id);
                string statusText = "";
                if (s.Kind == "cat")
                {
                    var ch = CatManager.GetExisting(s.Id);
                    statusText = (ch != null && ch.Running) ? $"运行中 · {ch.Sites.Count} 个站点" : (ch != null ? ch.StatusText : "未启动");
                }
                else if (s.Kind == "emby")
                {
                    if (!string.IsNullOrEmpty(s.AccessToken)) statusText = "已登录" + (string.IsNullOrEmpty(s.ServerName) ? "" : " · " + s.ServerName);
                    else statusText = "待填账号密码";
                }
                else
                {
                    statusText = "JSON 接口源";
                }
                return new
                {
                    id = s.Id,
                    kind = s.Kind,
                    name = s.Name,
                    url = hiddenB ? "" : s.Url,
                    host = hiddenB ? "" : s.Host,
                    user = hiddenB ? "" : s.User,
                    hasPw = !hiddenB && !string.IsNullOrEmpty(s.Pw),
                    hiddenBuiltin = hiddenB,
                    allowInsecureCert = s.AllowInsecureCert,
                    on = s.On,
                    serverName = s.ServerName,
                    loggedIn = !string.IsNullOrEmpty(s.AccessToken),
                    enabledSites = s.EnabledSites,
                    statusText
                };
            }).ToList();
        }

        private static SourceConfig FindSource(string id) => Storage.Settings.Sources.FirstOrDefault(s => s.Id == id);
        private static UnifiedItem CloneItem(UnifiedItem u)
        {
            return JsonSerializer.Deserialize<UnifiedItem>(JsonSerializer.Serialize(u, Camel), Camel);
        }

        // ---------------- Home (Douban) ----------------
        public static async Task<object> GetHomeTabAsync(int tab)
        {
            var d = await Db.GetHomeTabAsync(tab);
            var heroView = d.Heroes.Select(h =>
            {
                var it = CloneItem(h.Item);
                if (!string.IsNullOrEmpty(h.WidePic)) { it.Backdrop = h.WidePic; }
                return new { item = it, widePic = h.WidePic, intro = h.Intro };
            }).ToList();
            // Also set wide backdrop on matching top items in items list
            foreach (var h in heroView)
            {
                var match = d.Items.FirstOrDefault(x => x.Key == h.item.Key);
                if (match != null && !string.IsNullOrEmpty(h.widePic)) match.Backdrop = h.widePic;
            }
            return new { ok = d.Items.Count > 0, name = d.Name, sub = d.Sub, items = d.Items, heroes = heroView, message = d.Items.Count == 0 ? "豆瓣榜单加载失败，请检查网络后重试" : "" };
        }

        public static async Task<object> GetHomeMoreAsync(int tab, int start)
        {
            var res = await Db.GetHomeMoreAsync(tab, start);
            var list = res.Item1;
            return new { ok = list.Count > 0, items = list, nextStart = res.Item2, hasMore = res.Item3 };
        }

        // ---------------- Sites page ----------------
        public class SiteInfoView
        {
            public string Key { get; set; } = "";
            public string Name { get; set; } = "";
            public string Group { get; set; } = "netfree";
            public string GroupLabel => Group == "netfree" ? "免登" : "在线";
            public string SourceId { get; set; } = "";
        }

        // Sites page list hygiene (does NOT affect global/detail search site selection):
        // drop aggregator/pan-search/TG sites, short-drama sites, and login-only netdisk sites (quark/baidu/uc/aliyun/115...) without a free-login tag.
        // 纯函数：名字属于需登录网盘（不带「免登」）的站点——与设置开关 BlockLoginNetdisk 配合做全局生效。
        public static bool IsLoginNetdiskSiteName(string key, string clean, string extra)
        {
            string c = clean ?? "";
            string cRaw = c + " " + (extra ?? "");
            bool loginNet = cRaw.Contains("夸克") || cRaw.Contains("百度") || cRaw.Contains("阿里") || cRaw.Contains("天翼")
                            || cRaw.Contains("115") || cRaw.Contains("UC网盘") || cRaw.Contains("UC云盘") || cRaw.Contains("UC盘")
                            || c.Contains("UC") || cRaw.Contains("移动云盘") || cRaw.Contains("联通云盘");
            return loginNet && !cRaw.Contains("免登");
        }

        // 浏览货架上的非网盘噪音（盘搜/TG搜/短剧/豆瓣配置项）始终不进展开项，避免干扰浏览。
        public static bool IsSiteJunkHidden(string key, string clean, string extra)
        {
            string c = clean ?? "";
            string cRaw = c + " " + (extra ?? "");
            if (c == "豆瓣" || c == "配置" || c == "更新") return true;
            if (c.Contains("搜") || cRaw.Contains("盘搜") || cRaw.Contains("TG搜")) return true;
            string k = key ?? "";
            if (k == "nodejs_jjsou" || k == "nodejs_pikasou" || k == "nodejs_quanpansou" || k == "nodejs_pansou" || k == "nodejs_tgchannel" || k == "nodejs_tgsou") return true;
            if (k.StartsWith("nodejs_tg", StringComparison.OrdinalIgnoreCase) || c.StartsWith("TG", StringComparison.OrdinalIgnoreCase)) return true;
            if (c.Contains("短剧") || (extra ?? "").Contains("短剧")) return true;
            return false;
        }

        // 首页展开项/货架浏览专用：非网盘噪音硬过滤 + 需登录网盘只随全局「屏蔽需登录网盘」开关隐藏。
        public static bool IsSiteBrowseHidden(string key, string clean, string extra, bool blockNetdisk)
        {
            return IsSiteJunkHidden(key, clean, extra) || (blockNetdisk && IsLoginNetdiskSiteName(key, clean, extra));
        }

        private static bool IsSiteShelfHidden(string key, string clean, string extra)
        {
            return IsSiteJunkHidden(key, clean, extra) || IsLoginNetdiskSiteName(key, clean, extra);
        }

        public static async Task<List<SiteInfoView>> GetSitesOfSourceAsync(string sourceId)
        {
            var src = FindSource(sourceId);
            var res = new List<SiteInfoView>();
            if (src == null || !src.On) return res;
            bool nbBlock = Storage.Settings != null && Storage.Settings.BlockLoginNetdisk;
            if (src.Kind == "cat")
            {
                try
                {
                    var ch = CatManager.ForSource(src);
                    await ch.EnsureStartedAsync(src.Url);
                    foreach (var s in (ch != null ? ch.GetSitesForSource(src) : new List<CatSite>()))
                    {
                        if (IsShortDramaSiteSafe(s) || IsSiteBrowseHidden(s.Key, s.CleanName, (s.RawName ?? "") + " " + (s.SubTag ?? ""), nbBlock)) continue;
                        res.Add(new SiteInfoView { Key = s.Key, Name = s.CleanName, Group = s.Group, SourceId = src.Id });
                    }
                }
                catch (Exception ex) { Storage.Log("GetSitesOfSource cat err: " + ex.Message); }
            }
            else if (src.Kind == "json")
            {
                try
                {
                    var js = await Json.GetSitesForConfig(src);
                    foreach (var s in js)
                    {
                        if (IsSiteBrowseHidden(s.Key, s.CleanName, s.CleanName, nbBlock)) continue;
                        res.Add(new SiteInfoView { Key = s.Key, Name = s.CleanName, Group = s.Group, SourceId = src.Id });
                    }
                }
                catch (Exception ex) { Storage.Log("GetSitesOfSource json err: " + ex.Message); }
            }
            else if (src.Kind == "emby")
            {
                string nm = string.IsNullOrEmpty(src.ServerName) ? src.Name : src.ServerName;
                if (!string.IsNullOrEmpty(src.AccessToken))
                {
                    try
                    {
                        var views = await Emby.GetViewsAsync(src);
                        foreach (var v in views)
                            res.Add(new SiteInfoView { Key = v.id, Name = v.name, Group = "lib", SourceId = src.Id });
                    }
                    catch (Exception ex) { Storage.Log("GetSitesOfSource emby views err: " + ex.Message); }
                }
                if (res.Count == 0)
                {
                    foreach (var l in new[] { "电影库", "剧集库", "动漫库" })
                        res.Add(new SiteInfoView { Key = src.Id + ":" + l, Name = l, Group = "lib", SourceId = src.Id });
                }
            }
            return res;
        }

        private static bool IsShortDramaSiteSafe(CatSite s) => s != null && CatHost.IsShortDramaSite(s);

        // 通用 TTL 内存缓存：统一「过期判断 + 超限清理」样板（站点片单 5 分钟/300 条、首页大图 15 分钟/80 条，超出时清 20 条过期项）。
        private sealed class TtlMemCache
        {
            private readonly ConcurrentDictionary<string, (DateTime at, object payload)> _d = new ConcurrentDictionary<string, (DateTime, object)>(StringComparer.Ordinal);
            private readonly double _ttlMinutes;
            private readonly int _maxCount;
            private readonly int _evictBatch; // 0 表示清理全部过期项

            public TtlMemCache(double ttlMinutes, int maxCount, int evictBatch = 0)
            {
                _ttlMinutes = ttlMinutes; _maxCount = maxCount; _evictBatch = evictBatch;
            }

            public bool TryGet(string key, out object payload)
            {
                if (_d.TryGetValue(key, out var hit) && (DateTime.UtcNow - hit.at).TotalMinutes < _ttlMinutes) { payload = hit.payload; return true; }
                payload = null;
                return false;
            }

            public void Set(string key, object payload)
            {
                _d[key] = (DateTime.UtcNow, payload);
                if (_d.Count <= _maxCount) return;
                var expired = _d.Where(x => (DateTime.UtcNow - x.Value.at).TotalMinutes >= _ttlMinutes);
                if (_evictBatch > 0) expired = expired.Take(_evictBatch);
                foreach (var old in expired.ToList()) _d.TryRemove(old.Key, out _);
            }

            public void Clear() => _d.Clear();
        }

        private static readonly TtlMemCache _sitePageMemCache = new TtlMemCache(5, 300);
        private static readonly ConcurrentDictionary<string, Lazy<Task<object>>> _sitePageInflight = new ConcurrentDictionary<string, Lazy<Task<object>>>(StringComparer.Ordinal);

        // Public site shelf fetch: 5-minute backend cache for category pages + concurrent duplicate request collapse.
        public static Task<object> GetSitePageAsync(string sourceId, string siteKey, string catId, string kw, int page = 1)
        {
            kw = (kw ?? "").Trim();
            if (page < 1) page = 1;
            if (kw.Length > 0) return GetSitePageAsyncInner(sourceId, siteKey, catId, kw, page); // site search stays live

            string key = (sourceId ?? "") + "|" + (siteKey ?? "") + "|" + (catId ?? "") + "|" + page + "|nb" + ((Storage.Settings != null && Storage.Settings.BlockLoginNetdisk) ? "1" : "0");
            if (_sitePageMemCache.TryGet(key, out var hitPayload))
                return Task.FromResult(hitPayload);

            var lazy = _sitePageInflight.GetOrAdd(key, _ => new Lazy<Task<object>>(
                () => FetchSitePageCachedInner(sourceId, siteKey, catId, page, key),
                LazyThreadSafetyMode.ExecutionAndPublication));
            return lazy.Value;
        }

        private static bool SitePageInnerSucceeded(object o)
        {
            if (o == null) return false;
            try
            {
                var prop = o.GetType().GetProperty("ok");
                if (prop == null) return false;
                var val = prop.GetValue(o);
                return val is bool b && b;
            }
            catch { return false; }
        }

        private static async Task<object> FetchSitePageCachedInner(string sourceId, string siteKey, string catId, int page, string key)
        {
            try
            {
                var res = await GetSitePageAsyncInner(sourceId, siteKey, catId, "", page).ConfigureAwait(false);
                if (SitePageInnerSucceeded(res)) _sitePageMemCache.Set(key, res);
                return res;
            }
            finally { _sitePageInflight.TryRemove(key, out _); }
        }

        private static async Task<object> GetSitePageAsyncInner(string sourceId, string siteKey, string catId, string kw, int page = 1)
        {
            var src = FindSource(sourceId);
            if (src == null || !src.On) return new { ok = false, message = "该源不存在或未开启", items = Array.Empty<UnifiedItem>(), cats = Array.Empty<object>(), curCatId = "", needEmbyAuth = false, page = 1, hasMore = false };
            if (page < 1) page = 1;

            kw = (kw ?? "").Trim();
            bool nbBlock = Storage.Settings != null && Storage.Settings.BlockLoginNetdisk;
            try
            {
                if (src.Kind == "cat")
                {
                    var ch = CatManager.ForSource(src);
                    await ch.EnsureStartedAsync(src.Url);
                    if (!ch.Running) return new { ok = false, message = "猫源服务尚未启动完成，请稍后重试", items = Array.Empty<UnifiedItem>(), cats = Array.Empty<object>(), curCatId = "", needEmbyAuth = false, page = 1, hasMore = false };
                    bool Hidden(CatSite x) => x == null || IsSiteBrowseHidden(x.Key, x.CleanName, (x.RawName ?? "") + " " + (x.SubTag ?? ""), nbBlock);
                    var site = ch.GetSitesForSource(src).FirstOrDefault(s => s.Key == siteKey && !Hidden(s));
                    if (site == null)
                    {
                        bool rawExists = ch.GetSitesForSource(src).Any(s => s.Key == siteKey);
                        string msg = rawExists && nbBlock ? "该网盘站点已被「屏蔽需登录网盘」隐藏，请重新选择站点或在设置里关闭屏蔽" : "该站点不在当前源下或未开启，请重新选择站点";
                        return new { ok = false, message = msg, items = Array.Empty<UnifiedItem>(), cats = Array.Empty<object>(), curCatId = "", needEmbyAuth = false, page = 1, hasMore = false };
                    }

                    if (kw.Length > 0)
                    {
                        var sr = await ch.SearchSiteStatusAsync(src, site, kw, 16000);
                        var items = FilterSiteSearchItems(sr.items, kw);
                        return new { ok = !sr.failed || items.Count > 0, message = sr.failed && items.Count == 0 ? "该站点搜索暂时超时或不可用" : "", items, cats = new[] { new { id = "", name = "" } }, curCatId = "", searched = true, curSiteKey = site.Key, curSiteName = site.CleanName, needEmbyAuth = false, page = 1, hasMore = false };
                    }
                    else
                    {
                        var (cats, curCatId, items, hasMore) = await ch.GetSiteHomeAsync(src, site, catId, page);
                        var catObjs = cats.Select(c => new { id = c.id, name = c.name }).ToList();
                        return new { ok = true, message = "", items, cats = catObjs, curCatId, searched = false, curSiteKey = site.Key, curSiteName = site.CleanName, needEmbyAuth = false, page, hasMore };
                    }
                }
                else if (src.Kind == "json")
                {
                    var all = await Json.GetSitesForConfig(src);
                    var js = all.FirstOrDefault(s => s.Key == siteKey && !IsSiteBrowseHidden(s.Key, s.CleanName, s.CleanName, nbBlock));
                    if (js == null)
                    {
                        bool rawExists = all.Any(s => s.Key == siteKey);
                        string msg = rawExists && nbBlock ? "该网盘站点已被「屏蔽需登录网盘」隐藏，请重新选择站点或在设置里关闭屏蔽" : "该 JSON 站点不在当前源下或未开启";
                        return new { ok = false, message = msg, items = Array.Empty<UnifiedItem>(), cats = Array.Empty<object>(), curCatId = "", needEmbyAuth = false, page = 1, hasMore = false };
                    }
                    if (kw.Length > 0)
                    {
                        var sr = await Json.SearchStatusAsync(js, kw);
                        var items = FilterSiteSearchItems(sr.items, kw);
                        return new { ok = !sr.failed || items.Count > 0, message = sr.failed && items.Count == 0 ? "该站点搜索暂时超时或不可用" : "", items, cats = new[] { new { id = "", name = "" } }, curCatId = "", searched = true, curSiteKey = js.Key, curSiteName = js.CleanName, needEmbyAuth = false, page = 1, hasMore = false };
                    }
                    var (cats, list, hasMore) = await Json.GetCategoryAsync(js, catId ?? "", page);
                    string curCat = catId ?? "";
                    if (!cats.Exists(c => c.id == curCat)) curCat = "";
                    var catObjs = cats.Select(c => new { id = c.id, name = c.name }).ToList();
                    return new { ok = true, message = "", items = list, cats = catObjs, curCatId = curCat, searched = false, curSiteKey = js.Key, curSiteName = js.CleanName, needEmbyAuth = false, page, hasMore };
                }
                else
                {
                    // Emby
                    if (string.IsNullOrEmpty(src.AccessToken) && (string.IsNullOrEmpty(src.User) || string.IsNullOrEmpty(src.Pw)))
                    {
                        return new { ok = false, code = "EMBY_NEED_AUTH", message = "还未填 Emby 账号密码，登录后即可浏览媒体库和搜索", items = Array.Empty<UnifiedItem>(), cats = Array.Empty<object>(), curCatId = "", needEmbyAuth = true };
                    }
                    string lib = string.IsNullOrEmpty(catId) ? "电影库" : catId;
                    List<UnifiedItem> items;
                    bool hasMore = false;
                    bool searched = kw.Length > 0;
                    if (searched) { var esr = await Emby.SearchStatusAsync(src, kw); items = FilterSiteSearchItems(esr.items, kw); }
                    else
                    {
                        var libs2 = new List<(string id, string name, string type)>();
                        try { libs2 = await Emby.GetViewsAsync(src); } catch { }
                        string viewId = string.IsNullOrEmpty(siteKey) || siteKey == src.Id ? "" : siteKey;
                        if (!viewId.Contains(":") && viewId.Length > 0)
                        {
                            var vr = await Emby.GetViewItemsAsync(src, viewId, page, 48);
                            items = vr.items; hasMore = vr.hasMore;
                        }
                        else
                        {
                            string libBucket = "电影库";
                            if (siteKey != null && siteKey.Contains(":")) libBucket = siteKey.Substring(siteKey.IndexOf(':') + 1);
                            else if (lib == "剧集库" || lib == "动漫库" || lib == "电影库") libBucket = lib;
                            if (!new[] { "电影库", "剧集库", "动漫库" }.Contains(libBucket)) libBucket = "电影库";
                            var vr2 = await Emby.GetLibraryAsync(src, libBucket, page, 48);
                            items = vr2.items; hasMore = vr2.hasMore;
                        }
                        var emCats = new List<object>();
                        foreach (var v in libs2) emCats.Add(new { id = v.id, name = v.name });
                        if (emCats.Count == 0) emCats = new[] { "电影库", "剧集库", "动漫库" }.Select(l => (object)new { id = l, name = l }).ToList();
                        return new { ok = true, message = "", items, cats = emCats, curCatId = catId ?? "", searched, curSiteKey = src.Id, curSiteName = src.Name, needEmbyAuth = false, page, hasMore };
                    }
                    var libs = new[] { "电影库", "剧集库", "动漫库" }.Select(l => new { id = l, name = l }).ToList();
                    return new { ok = true, message = "", items, cats = libs, curCatId = lib, searched, curSiteKey = src.Id, curSiteName = src.Name, needEmbyAuth = false, page, hasMore };
                }
            }
            catch (Exception ex)
            {
                Storage.Log("GetSitePage err: " + ex);
                return new { ok = false, message = "加载失败：" + ex.Message, items = Array.Empty<UnifiedItem>(), cats = Array.Empty<object>(), curCatId = catId ?? "", needEmbyAuth = false };
            }
        }

        private static List<UnifiedItem> FilterSiteSearchItems(List<UnifiedItem> raw, string kw)
        {
            var outp = new List<UnifiedItem>();
            if (raw == null) return outp;
            var seen = new HashSet<string>(StringComparer.Ordinal);
            foreach (var it in raw)
            {
                if (it == null) continue;
                string t = string.IsNullOrEmpty(it.Title) ? it.Name : it.Title;
                if (!IsTitleRelevantToQuery(t, kw)) continue;
                string dk = NormStrict(t);
                if (dk.Length == 0 || !seen.Add(dk)) continue;
                outp.Add(it);
            }
            return outp;
        }

        // ---------------- Home merged shelf hero (Emby real Backdrop or top-3 Douban wide stills + intro, cached) ----------------
        private static readonly TtlMemCache _shelfHeroCache = new TtlMemCache(15, 80, 20);

        public static async Task<object> GetShelfHeroesAsync(string sourceId, string siteKey, string catId)
        {
            string ck = (sourceId ?? "") + "|" + (siteKey ?? "") + "|" + (catId ?? "");
            if (_shelfHeroCache.TryGet(ck, out var hcPayload))
                return hcPayload;

            var pg = await GetSitePageAsync(sourceId, siteKey, catId, "", 1);
            if (!SitePageInnerSucceeded(pg))
            {
                return new { ok = false, heroes = new List<object>(), curCatId = catId ?? "", message = "片单暂不可用，无法生成大图" };
            }
            List<UnifiedItem> list = null;
            string curCatId = catId ?? "";
            try
            {
                var t = pg.GetType();
                list = t.GetProperty("items")?.GetValue(pg) as List<UnifiedItem>;
                curCatId = t.GetProperty("curCatId")?.GetValue(pg) as string ?? curCatId;
            }
            catch { }
            if (list == null || list.Count == 0)
                return new { ok = true, heroes = new List<object>(), curCatId = curCatId, message = "" };

            var top = list.Where(x => x != null).Take(3).ToList();
            object MakeFallback(UnifiedItem srcIt)
            {
                var ci = CloneItem(srcIt);
                ci.Backdrop = "";
                if (ci.Desc != null && ci.Desc.Length > 96) ci.Desc = ci.Desc.Substring(0, 96) + "…";
                return new { item = ci, widePic = "", intro = ci.Desc ?? "", fallback = true };
            }

            List<object> heroes;
            var src = FindSource(sourceId);
            if (src != null && src.Kind == "emby")
            {
                heroes = top.Select(it =>
                {
                    var ci = CloneItem(it);
                    string w = ci.Backdrop ?? "";
                    string intro = ci.Desc ?? "";
                    if (intro.Length > 110) intro = intro.Substring(0, 110) + "…";
                    ci.Desc = intro;
                    ci.Backdrop = w; // 为空时前端走模糊氛围底 + 清晰海报小卡
                    return (object)new { item = ci, widePic = w, intro = intro, fallback = string.IsNullOrEmpty(w) };
                }).ToList();
            }
            else
            {
                var tasks = top.Select(it => Task.Run(async () =>
                {
                    try
                    {
                        string q = AppRules.CleanTitleForHeroMatch(string.IsNullOrEmpty(it.Title) ? it.Name : it.Title);
                        if (q.Length == 0) return MakeFallback(it);
                        var sugg = await WithTimeout(Db.SuggestByTitleAsync(q, 6), 4200, new List<UnifiedItem>()).ConfigureAwait(false);
                        var match = sugg.FirstOrDefault(c => AppRules.ShelfHeroTitleMatches(c.Title, q));
                        if (match == null || string.IsNullOrEmpty(match.VodId)) return MakeFallback(it);

                        var wideTask = WithTimeout(Db.GetWideStillUrlAsync(match.VodId), 4200, "");
                        var metaTask = WithTimeout(Db.GetSubjectMetaAsync(match.VodId), 4200, default(System.Text.Json.JsonElement));
                        await Task.WhenAll(wideTask, metaTask).ConfigureAwait(false);
                        string wide = wideTask.Result ?? "";
                        string intro = "";
                        try
                        {
                            if (metaTask.Result.ValueKind == System.Text.Json.JsonValueKind.Object) intro = JsonExt.Str(metaTask.Result, "intro");
                        }
                        catch { intro = ""; }
                        if (intro.Length > 92) intro = intro.Substring(0, 92) + "…";

                        var ci = CloneItem(it);
                        ci.Backdrop = wide;
                        if (intro.Length > 0) ci.Desc = intro;
                        return (object)new { item = ci, widePic = wide, intro = intro, fallback = string.IsNullOrEmpty(wide) };
                    }
                    catch { return MakeFallback(it); }
                })).ToList();

                var allTask = Task.WhenAll(tasks);
                var finished = await Task.WhenAny(allTask, Task.Delay(6500));
                heroes = (finished == allTask) ? allTask.Result.ToList() : top.Select(MakeFallback).ToList();
            }

            var payload = new { ok = true, heroes = heroes, curCatId = curCatId, message = "" };
            if (heroes.Count > 0) _shelfHeroCache.Set(ck, payload);
            return payload;
        }

        // Sites page card click: pull ONLY this site's lines for this exact item (no global re-search).
        public static async Task<DetailSession> BuildDirectSiteDetailAsync(UnifiedItem item, int preferEpIndex, double resumeSec, CancellationToken ct)
        {
            if (item == null) throw new Exception("详情条目为空");
            var src = FindSource(item.SourceId);
            if (src == null || !src.On) throw new Exception("该站点所属源未开启或已删除");
            item = CloneItem(item);
            if (string.IsNullOrEmpty(item.Title)) item.Title = item.Name ?? "";
            if (string.IsNullOrEmpty(item.Name)) item.Name = item.Title;

            string sessionId = "sd" + DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() + "_" + Guid.NewGuid().ToString("N").Substring(0, 6);
            var session = new DetailSession { SessionId = sessionId, Item = item, Wd = item.Title, ResumeSec = resumeSec };
            while (_sessionOrder.Count > 18) { if (_sessionOrder.TryDequeue(out var oldId)) _sessions.TryRemove(oldId, out _); }
            _sessions[sessionId] = session;
            _sessionOrder.Enqueue(sessionId);

            CatSite cs = null; JsonCmsSite js = null;
            // Never fall back to a DIFFERENT site's handle (B5): strict SiteKey match only.
            if (src.Kind == "cat")
            {
                var ch = CatManager.ForSource(src);
                await ch.EnsureStartedAsync(src.Url).WaitAsync(ct);
                cs = ch.Sites.FirstOrDefault(x => x.Key == item.SiteKey);
                if (cs == null) { session.Message = "未找到指定站点句柄，请点下方「搜全网同名」"; return session; }
            }
            else if (src.Kind == "json")
            {
                var jss = await Json.GetSitesForConfig(src).WaitAsync(ct);
                js = jss.FirstOrDefault(x => x.Key == item.SiteKey);
                if (js == null) { session.Message = "未找到指定 JSON 站点句柄，请点下方「搜全网同名」"; return session; }
            }

            VodDetail vd = null;
            if (cs != null) vd = await CatManager.ForSource(src).DetailSiteAsync(cs, item.VodId, 10000, ct);
            else if (js != null) vd = await WithTimeout(Json.DetailAsync(js, item.VodId), 10000, (VodDetail)null, ct);
            else if (src.Kind == "emby") vd = await WithTimeout(Emby.DetailAsync(src, item.VodId), 8000, (VodDetail)null, ct);

            if (vd == null || vd.Lines == null)
            {
                session.Message = "没拉到「" + (cs != null ? cs.CleanName : (js != null ? js.CleanName : src.Name)) + "」该片的详情线路，可重试或搜全网同名";
                return session;
            }

            string rawGrp = src.Kind == "emby" ? "netfree" : (cs != null ? cs.Group : js.Group);
            var keep = KeepPlayableLines(vd.Lines, rawGrp, src.Kind, item.Title);
            if (keep.Count == 0)
            {
                session.Message = "当前站点这部剧没有可直拨的线路" + (Storage.Settings.BlockLoginNetdisk ? "（已屏蔽需登录网盘线）" : "") + "，可点下方「搜全网同名」换其他站点";
                return session;
            }

            string grp = rawGrp == "netfree" || src.Kind == "emby" ? "netfree" : "ol";
            string sName = cs != null ? cs.CleanName : (js != null ? js.CleanName : (string.IsNullOrEmpty(src.ServerName) ? src.Name : src.ServerName));
            string sKey = cs != null ? cs.Key : (js != null ? js.Key : src.Id);
            var dc = new DetailCandidate
            {
                Id = "c0", SourceId = src.Id, SourceKind = src.Kind,
                SourceName = src.Kind == "emby" ? (string.IsNullOrEmpty(src.ServerName) ? src.Name : src.ServerName) : src.Name,
                SiteKey = sKey, SiteName = sName, Group = grp, GroupLabel = grp == "netfree" ? "免登" : "在线",
                VodId = string.IsNullOrEmpty(vd.VodId) ? item.VodId : vd.VodId,
                Poster = !string.IsNullOrEmpty(vd.Pic) ? Img.ProxyUrl(vd.Pic) : item.Poster,
                Intro = string.IsNullOrEmpty(item.Desc) ? vd.Intro : item.Desc,
                Actor = string.IsNullOrEmpty(item.Actor) ? (string.IsNullOrEmpty(vd.Actor) ? "" : ("主演：" + vd.Actor)) : item.Actor,
                Remarks = string.IsNullOrEmpty(vd.Remarks) ? item.Rem : vd.Remarks,
                Lines = new List<CandLineView>(), TotalHint = QualityProbe.ParseTotalHint(vd.Remarks, item.TotalEp), ItemKind = item.Kind
            };
            AttachCandidateLines(session, dc, keep);
            session.Candidates.Add(dc);
            session.Targets["c0"] = (cs, js, src);
            if (string.IsNullOrEmpty(item.Poster)) { item.Poster = dc.Poster; item.Pic = dc.Poster; }
            if (string.IsNullOrEmpty(item.Desc) && !string.IsNullOrEmpty(vd.Intro)) item.Desc = vd.Intro;
            if (string.IsNullOrEmpty(item.Actor) && !string.IsNullOrEmpty(dc.Actor)) item.Actor = dc.Actor;

            int defL = BestLineIdxForCandidate(dc);
            session.DefaultCandidateId = dc.Id;
            session.DefaultLineIdx = defL;
            int maxEp = (defL >= 0 && defL < dc.Lines.Count) ? Math.Max(0, dc.Lines[defL].Eps.Count - 1) : 0;
            session.DefaultEpIndex = preferEpIndex >= 0 ? Math.Min(preferEpIndex, maxEp) : 0;
            SortSessionCandidatesAndLines(session);
            session.Message = "当前站点「" + sName + "」线路已就绪（" + (grp == "netfree" ? "免登线路" : "在线线路") + "）· 想换别的源可点上方「搜全网同名」";
            return session;
        }

        // ---------------- Global search ----------------
        private static readonly Regex ReNormBase = new Regex(@"(第[一二三四五六七八九十百\d]+季|season\d+|part\d+)$", RegexOptions.Compiled | RegexOptions.IgnoreCase);
        private static readonly Regex ReMakeEpNum = new Regex(@"^\d+(\.\d+)?$", RegexOptions.Compiled);

        private static async Task<T> WithTimeout<T>(Task<T> task, int ms, T fallback, CancellationToken ct = default)
        {
            try
            {
                var winner = await Task.WhenAny(task, Task.Delay(ms, ct)).ConfigureAwait(false);
                ct.ThrowIfCancellationRequested();
                return ReferenceEquals(winner, task) ? await task.ConfigureAwait(false) : fallback;
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            catch { return fallback; }
        }

        // r41: recently failed/timed-out search units get a shorter 4s budget next time so they never hold workers for 12s again.
        private static readonly ConcurrentDictionary<string, long> _searchSlowSiteTicks = new ConcurrentDictionary<string, long>(StringComparer.Ordinal);
        private static int SearchSiteTimeoutMs(string unitKey)
        {
            long t;
            if (!string.IsNullOrEmpty(unitKey) && _searchSlowSiteTicks.TryGetValue(unitKey, out t) && (DateTime.UtcNow.Ticks - t) < 10L * 60L * 10000000L) return 4000;
            return 12000;
        }

        public static async Task<object> GlobalSearchAsync(string wd, Action<List<UnifiedItem>, int, int, bool, int> onProgress = null, CancellationToken ct = default, List<string> srcIds = null, List<string> onlyUnitKeys = null)
        {
            wd = (wd ?? "").Trim();
            if (wd.Length == 0) return new { ok = false, message = "请输入片名", items = Array.Empty<UnifiedItem>(), elapsedMs = 0, firstBatchMs = -1, finishedSites = 0, totalSites = 0, failedCount = 0, failedSites = new List<string>(), failedUnitKeys = new List<string>(), skippedSites = 0 };
            using var searchCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            using var stragCts = new CancellationTokenSource(); // stragglers get extra window after main 12s budget
            CancellationToken sTok = stragCts.Token;
            var sw = Stopwatch.StartNew();
            bool blockNetdisk = Storage.Settings != null && Storage.Settings.BlockLoginNetdisk;
            HashSet<string> onlySet = (onlyUnitKeys != null && onlyUnitKeys.Count > 0) ? new HashSet<string>(onlyUnitKeys, StringComparer.Ordinal) : null;
            bool wantUnit(string uk) => onlySet == null || onlySet.Contains(uk);

            try
            {
                var onSrcs = EnabledSources();
                if (srcIds != null) onSrcs = onSrcs.Where(s => srcIds.Contains(s.Id)).ToList();

                var unitsQ = new ConcurrentQueue<(string key, string label, Func<string, Task<(List<UnifiedItem> items, bool failed)>> run)>();
                var allUnitKeys = new HashSet<string>(StringComparer.Ordinal);
                var workSem = new SemaphoreSlim(0);
                int initRemaining = 0;
                int unitsAdded = 0;
                int failedInitSources = 0;
                var initFailLabels = new List<string>();
                int skippedSites = 0; // r53: 熔断中的站点这一轮不排，只报个数

                void EnqueueUnit(string uk, string label, Func<string, Task<(List<UnifiedItem> items, bool failed)>> fn)
                {
                    if (!wantUnit(uk)) return;
                    unitsQ.Enqueue((uk, label, fn));
                    lock (allUnitKeys) allUnitKeys.Add(uk);
                    Interlocked.Increment(ref unitsAdded);
                    try { workSem.Release(); } catch { }
                }

                var catSrcs = onSrcs.Where(s => s.Kind == "cat").ToList();
                var prepTasks = new List<Task>();
                foreach (var src in catSrcs)
                {
                    Interlocked.Increment(ref initRemaining);
                    prepTasks.Add(Task.Run(async () =>
                    {
                        try
                        {
                            var ch = CatManager.ForSource(src);
                            await ch.EnsureStartedAsync(src.Url).WaitAsync(TimeSpan.FromSeconds(20), ct);
                            if (ch.Running)
                            {
                                var sites = ch.GetDefaultSearchSites(src).Concat(ch.GetOnlineSearchSites(src)).GroupBy(s => s.Key).Select(g => g.First())
                                    .Where(s => !(blockNetdisk && IsSiteShelfHidden(s.Key, s.CleanName, (s.RawName ?? "") + " " + (s.SubTag ?? "")))).ToList();
                                foreach (var s in sites)
                                {
                                    var sl = s; var srcL = src; var chL = ch;
                                    string uk = srcL.Id + "|" + sl.Key;
                                    // r53: 熔断中的站点直接不排——不占 worker、不计失败；详情/播放不受这里影响。
                                    if (chL.IsSiteSearchSkipped(sl)) { Interlocked.Increment(ref skippedSites); continue; }
                                    EnqueueUnit(uk, sl.CleanName, async kw => await chL.SearchSiteStatusAsync(srcL, sl, kw, SearchSiteTimeoutMs(uk), stragCts.Token));
                                }
                            }
                            else { Interlocked.Increment(ref failedInitSources); lock (initFailLabels) initFailLabels.Add(src.Name); }
                        }
                        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
                        catch (Exception ex)
                        {
                            Interlocked.Increment(ref failedInitSources); lock (initFailLabels) initFailLabels.Add(src.Name);
                            Storage.Log("Global cat start err (" + src.Name + "): " + ex.Message);
                        }
                        finally { Interlocked.Decrement(ref initRemaining); try { workSem.Release(); } catch { } }
                    }, CancellationToken.None));
                }
                // Non-cat sources (JSON + Emby) prep IN PARALLEL with cat startups (no cat startup coupling).
                foreach (var src in onSrcs.Where(s => s.Kind != "cat"))
                {
                    var sLocal = src;
                    Interlocked.Increment(ref initRemaining);
                    prepTasks.Add(Task.Run(async () =>
                    {
                        try
                        {
                            if (sLocal.Kind == "json")
                            {
                                var js = (await WithTimeout(Json.GetSitesForConfig(sLocal), 6000, new List<JsonCmsSite>(), ct))
                                    .Where(x => x.Searchable && !(blockNetdisk && IsSiteShelfHidden(x.Key, x.CleanName, x.CleanName))).ToList();
                                foreach (var j in js)
                                {
                                    var jl = j; var srcL = sLocal;
                                    string uk = srcL.Id + "|" + jl.Key;
                                    EnqueueUnit(uk, jl.CleanName, async kw =>
                                    {
                                        using var uCts = CancellationTokenSource.CreateLinkedTokenSource(stragCts.Token);
                                        uCts.CancelAfter(SearchSiteTimeoutMs(uk));
                                        try { return await Json.SearchStatusAsync(jl, kw); } catch { return (new List<UnifiedItem>(), true); }
                                    });
                                }
                            }
                            else if (sLocal.Kind == "emby")
                            {
                                string uk = sLocal.Id + "|emby";
                                EnqueueUnit(uk, sLocal.Name, async kw =>
                                {
                                    var t = Emby.SearchStatusAsync(sLocal, kw);
                                    var done = await Task.WhenAny(t, Task.Delay(SearchSiteTimeoutMs(uk), stragCts.Token)).ConfigureAwait(false);
                                    if (!ReferenceEquals(done, t)) return (new List<UnifiedItem>(), true);
                                    return await t.ConfigureAwait(false);
                                });
                            }
                        }
                        catch { }
                        finally { Interlocked.Decrement(ref initRemaining); try { workSem.Release(); } catch { } }
                    }, CancellationToken.None));
                }

                var aggLock = new object();
                var bag = new List<UnifiedItem>();
                var bagKeys = new HashSet<string>(StringComparer.Ordinal);
                var completedKeys = new HashSet<string>(StringComparer.Ordinal);
                var failedUnitKeysBag = new HashSet<string>(StringComparer.Ordinal);
                int doneCount = 0;
                int failedCount = 0;
                long lastPushMs = 0;
                long firstBatchMs = -1;
                var pushLock = new SemaphoreSlim(1, 1);
                var pushTasks = new List<Task>();

                void SchedulePush(bool force)
                {
                    if (onProgress == null || ct.IsCancellationRequested) return;
                    var t = Task.Run(async () =>
                    {
                        List<UnifiedItem> snap = null; int dc = 0, tc = 0, fc = 0;
                        await pushLock.WaitAsync().ConfigureAwait(false);
                        try
                        {
                            if (ct.IsCancellationRequested) return;
                            long now = sw.ElapsedMilliseconds;
                            if (!force && now - lastPushMs < 180) return;
                            lastPushMs = now;
                            lock (aggLock)
                            {
                                tc = Volatile.Read(ref unitsAdded);
                                fc = failedCount;
                                // Report completed units count so UI progress reflects resolved sites.
                                snap = new List<UnifiedItem>(bag);
                                dc = doneCount;
                                if (snap.Count > 0 && firstBatchMs < 0) firstBatchMs = now;
                            }
                            try { onProgress(snap, dc, tc, false, fc); } catch { }
                        }
                        finally { pushLock.Release(); }
                    });
                    lock (pushTasks) pushTasks.Add(t);
                }

                string cleanWd = AppRules.ParseTitle(wd).BaseTitle;

                async Task RunOneUnit(string key, string label, Func<string, Task<(List<UnifiedItem> items, bool failed)>> fn, string query, bool countSite)
                {
                    List<UnifiedItem> r = null; bool failed = false;
                    try { var res = await fn(query).ConfigureAwait(false); r = res.items; failed = res.failed; }
                    catch (OperationCanceledException) { failed = true; }
                    catch { failed = true; }
                    lock (aggLock)
                    {
                        if (!completedKeys.Contains(key)) completedKeys.Add(key);
                        if (r != null)
                        {
                            foreach (var x in r)
                            {
                                if (x == null || string.IsNullOrEmpty(x.VodId) || string.IsNullOrEmpty(x.Title)) continue;
                                bool fz; double fsc;
                                if (!AppRules.MatchTitleGlobal(x.Title, wd, out fz, out fsc)) continue;
                                x.FuzzyMatch = fz;
                                x.FuzzyScore = fz ? Math.Round(fsc, 4) : 0;
                                string dk = (x.SourceId ?? "") + "|" + (x.SiteKey ?? "") + "|" + (x.VodId ?? "");
                                if (bagKeys.Add(dk)) bag.Add(x);
                            }
                        }
                        if (countSite)
                        {
                            if (failed) { failedCount++; failedUnitKeysBag.Add(key); _searchSlowSiteTicks[key] = DateTime.UtcNow.Ticks; }
                            else { doneCount++; _searchSlowSiteTicks.TryRemove(key, out _); }
                        }
                        if (bag.Count > 0 && firstBatchMs < 0) firstBatchMs = sw.ElapsedMilliseconds;
                    }
                    SchedulePush(false);
                }

                // Spawn fixed pool of workers consuming dynamically-arriving units (cat sources join as soon as each starts).
                var workerTasks = new List<Task>();
                for (int w = 0; w < 32; w++)
                {
                    workerTasks.Add(Task.Run(async () =>
                    {
                        while (!stragCts.IsCancellationRequested && !ct.IsCancellationRequested)
                        {
                            if (unitsQ.TryDequeue(out var u))
                            {
                                await RunOneUnit(u.key, u.label, u.run, wd, true);
                                continue;
                            }
                            if (Volatile.Read(ref initRemaining) <= 0) break;
                            try { await workSem.WaitAsync(200, stragCts.Token); } catch { break; }
                        }
                    }, CancellationToken.None));
                }

                // r41: main budget 7s; finish early if all workers drain. Stragglers get up to 3 more seconds (10s total cap).
                var drainAll = Task.WhenAll(workerTasks);
                var mainDelay = Task.Delay(7000, ct);
                await Task.WhenAny(drainAll, mainDelay).ConfigureAwait(false);
                ct.ThrowIfCancellationRequested();

                if (!drainAll.IsCompleted)
                {
                    // Still stragglers after 7s: push current progress and give up to 3 more seconds to finish naturally.
                    SchedulePush(true);
                    var extra = Task.Delay(3000, ct);
                    await Task.WhenAny(drainAll, extra).ConfigureAwait(false);
                    ct.ThrowIfCancellationRequested();
                }

                // Hard cap 10s: cancel remaining in-flight HTTP tasks; only now count them as unresponsive.
                try { stragCts.Cancel(); } catch { }
                try { await Task.WhenAny(drainAll, Task.Delay(1200)).ConfigureAwait(false); } catch { }

                Task[] pendingPush;
                lock (pushTasks) pendingPush = pushTasks.ToArray();
                try { await Task.WhenAny(Task.WhenAll(pendingPush), Task.Delay(400)).ConfigureAwait(false); } catch { }

                List<UnifiedItem> finalItems;
                int finDone, finFailed, totalCount, unfinished;
                List<string> failedNames, failedKeys;
                lock (aggLock)
                {
                    lock (allUnitKeys)
                    {
                        foreach (var uk in allUnitKeys)
                            if (!completedKeys.Contains(uk)) failedUnitKeysBag.Add(uk);
                    }
                    finalItems = new List<UnifiedItem>(bag);
                    totalCount = Volatile.Read(ref unitsAdded);
                    unfinished = Math.Max(0, totalCount - completedKeys.Count);
                    finFailed = failedCount + unfinished;
                    finDone = Math.Max(0, totalCount - finFailed);
                    failedKeys = failedUnitKeysBag.Take(80).ToList();
                    failedNames = new List<string>();
                    foreach (var f in initFailLabels.Take(10)) failedNames.Add(f + "(服务未启动)");
                    if (unfinished > 0) failedNames.Add($"{unfinished} 个站点超时未响应");
                    if (finFailed > 0 && failedNames.Count == 0) failedNames.Add($"{finFailed} 个站点未响应");
                }
                sw.Stop();
                long fbmFinal = firstBatchMs;
                int skippedFinal = Volatile.Read(ref skippedSites);
                if (onProgress != null && !ct.IsCancellationRequested)
                {
                    try { onProgress(finalItems, finDone, totalCount, true, finFailed); } catch { }
                }

                string msg = finalItems.Count == 0
                    ? (finFailed > 0 ? $"没搜到「{wd}」相关片源（{finFailed} 个站点未响应，可点下方补搜或重试）" : $"所有已开启源都没搜到「{wd}」，可以换个关键词")
                    : "";
                if (onlySet == null && !ct.IsCancellationRequested && finalItems != null && finalItems.Count > 0)
                {
                    try { SaveSearchDiskCacheEntry(BuildSearchCacheKey(wd, onSrcs.Select(s => s.Id), blockNetdisk), wd, onSrcs.Select(s => s.Id).ToList(), totalCount, finDone, finalItems); }
                    catch (Exception ex) { Storage.Log("Search 24h cache save failed: " + ex.Message); }
                }
                // r53: 耗时日志——只记数字，不记片名
                if (onlySet == null)
                    Storage.Log($"Search done in {sw.ElapsedMilliseconds}ms firstBatch={(fbmFinal < 0 ? -1 : fbmFinal)}ms sites={finDone}/{totalCount} failed={finFailed} skipped={skippedFinal} items={finalItems.Count}");
                return new
                {
                    ok = true,
                    q = wd,
                    items = finalItems,
                    elapsedMs = sw.ElapsedMilliseconds,
                    firstBatchMs = fbmFinal,
                    finishedSites = finDone,
                    totalSites = totalCount,
                    failedCount = finFailed,
                    failedSites = failedNames,
                    failedUnitKeys = failedKeys,
                    skippedSites = skippedFinal,
                    message = msg
                };
            }
            finally
            {
                try { stragCts.Cancel(); } catch { }
                try { searchCts.Cancel(); } catch { }
            }
        }

        // ---------------- Detail auto-search & session ----------------
        private static string NormStrict(string s) => AppRules.NormStrict(s);

        private static bool IsTitleRelevantToQuery(string title, string wd)
        {
            return AppRules.IsTitleRelevant(title, wd);
        }

        private static bool IsDownloadFlag(string flag)
        {
            return AppRules.IsDownloadFlag(flag);
        }

        // Build c.Lines and session.RawLinesMap[c.Id] in ONE frozen canonical order and register LinesByUid.
        // Neither list order is ever changed again after creation.
        private static void AttachCandidateLines(DetailSession session, DetailCandidate dc, List<RawLine> keep)
        {
            var pairs = new List<KeyValuePair<CandLineView, RawLine>>();
            for (int i = 0; i < keep.Count; i++)
            {
                var raw = keep[i];
                if (raw == null || raw.Eps == null || raw.Eps.Count == 0) continue;
                var v = new CandLineView { LineUid = dc.Id + "_l" + i, Eps = raw.Eps };
                ApplyNominalAndCachedProbe(v, dc.SourceId, raw);
                pairs.Add(new KeyValuePair<CandLineView, RawLine>(v, raw));
            }
            var ordered = pairs
                .OrderByDescending(p => QualityProbe.EffectiveQualityScore(p.Key.QualityReal, p.Key.Quality, p.Key.NominalQuality, p.Key.ProbeState))
                .ThenByDescending(p => p.Key.EpCount)
                .ThenByDescending(p => p.Key.SpeedMbps)
                .ThenBy(p => p.Key.LineUid, StringComparer.Ordinal)
                .ToList();
            dc.Lines = ordered.Select(p => p.Key).ToList();
            session.RawLinesMap[dc.Id] = ordered.Select(p => p.Value).ToList();
            foreach (var p in ordered)
            {
                session.LinesByUid[p.Key.LineUid] = new KeyValuePair<RawLine, CandLineView>(p.Value, p.Key);
            }
        }

        private static void ApplyNominalAndCachedProbe(CandLineView v, string sourceId, RawLine raw)
        {
            AppRules.FillLineNominal(v, raw);
            v.ProbeKey = QualityProbe.LineKey(sourceId, raw.Flag, raw.Eps);
            string lbl; int sc; double mbps; int w, h;
            if (QualityProbe.TryGetProbedDetail(v.ProbeKey, out lbl, out sc, out mbps, out w, out h))
            {
                v.Quality = lbl;
                v.QualityScore = sc > 0 ? sc : v.QualityScore;
                v.QualityReal = true;
                v.SpeedMbps = mbps;
                v.RealWidth = w; v.RealHeight = h;
                v.ProbeState = (!string.IsNullOrEmpty(v.NominalQuality) && !string.Equals(lbl, v.NominalQuality, StringComparison.OrdinalIgnoreCase)) ? "downgraded" : "probed";
            }
            else if (QualityProbe.ProbeHub.IsFailedRecently(v.ProbeKey))
            {
                v.ProbeState = "timeout";
            }
        }

        private static List<RawLine> KeepPlayableLines(List<RawLine> lines, string group, string srcKind, string title = null)
        {
            return AppRules.KeepPlayableLines(lines, group, srcKind, Storage.Settings != null && Storage.Settings.BlockLoginNetdisk, title);
        }

        private static string NormBase(string s)
        {
            string t = NormStrict(s);
            t = ReNormBase.Replace(t, "");
            return t;
        }

        private static int MatchScoreCore(UnifiedItem r, string ws, string wb, string os, string kind)
        {
            if (r == null || string.IsNullOrEmpty(r.Title)) return 0;
            string ns = NormStrict(r.Title), nb = NormBase(r.Title);
            if (ns.Length == 0 || ws.Length == 0) return 0;
            int sc = 0;
            if (!string.IsNullOrEmpty(os) && ns == os) sc = 1000;
            else if (ns == ws) sc = 850;
            else if (wb.Length >= 2 && nb == wb) sc = 600;
            else if ((wb.Length >= 2 && nb.StartsWith(wb)) || (ws.Length >= 2 && ns.StartsWith(ws))) sc = 400;
            else if (wb.Length >= 2 && nb.Contains(wb)) sc = 220;
            else return 0;

            // small penalty for length difference so exact shorter name beats long spinoff
            sc -= Math.Min(80, Math.Max(0, nb.Length - wb.Length) * 12);
            if (kind == "movie" && r.Kind == "movie") sc += 25;
            if (kind == "series" && r.Kind == "series") sc += 25;
            return sc;
        }

        private static UnifiedItem PickBest(List<UnifiedItem> list, string wd, string origTitle, string kind, string clickedVodId)
        {
            if (list == null || list.Count == 0) return null;
            if (!string.IsNullOrEmpty(clickedVodId))
            {
                var exact = list.FirstOrDefault(x => x.VodId == clickedVodId);
                if (exact != null) return exact;
            }
            string ws = NormStrict(wd), wb = NormBase(wd), os = NormStrict(origTitle);
            UnifiedItem best = null;
            int bestSc = 0;
            foreach (var x in list)
            {
                if (!string.IsNullOrEmpty(origTitle) && !IsTitleRelevantToQuery(x.Title, origTitle) && !IsTitleRelevantToQuery(x.Title, wd)) continue;
                int sc = MatchScoreCore(x, ws, wb, os, kind);
                if (sc > bestSc) { bestSc = sc; best = x; }
            }
            return bestSc >= 200 ? best : null;
        }

        private static async Task<List<TOut>> ParallelMap<TIn, TOut>(IEnumerable<TIn> items, int maxParallel, Func<TIn, Task<TOut>> fn, CancellationToken ct = default)
        {
            var list = items.ToList();
            var results = new List<TOut>(new TOut[list.Count]);
            if (list.Count == 0) return results;
            using var sem = new SemaphoreSlim(Math.Max(1, maxParallel));
            var tasks = list.Select(async (item, idx) =>
            {
                try { await sem.WaitAsync(ct); }
                catch (OperationCanceledException) { return; }
                try { results[idx] = await fn(item); }
                catch { }
                finally { sem.Release(); }
            }).ToList();
            try { await Task.WhenAll(tasks); } catch { }
            return results;
        }

        private class SearchHit
        {
            public string SourceId;
            public string SourceKind;
            public string SourceName;
            public string SiteKey;
            public string SiteName;
            public string Group;
            public CatSite CatSite;
            public JsonCmsSite JsonSite;
            public SourceConfig Src;
            public UnifiedItem Found;
            public bool IsClickedEntry;
        }

        public static async Task<DetailSession> BuildDetailAsync(UnifiedItem item, string preferSourceId, string preferSiteKey, string preferLineFlag, int preferEpIndex, double resumeSec, Action<string> progress, Action<DetailSession, bool> onPartial, CancellationToken ct = default, List<UnifiedItem> presetItems = null, bool directProbe = false)
        {
            if (item == null) throw new Exception("详情条目为空");
            item = CloneItem(item);
            if (string.IsNullOrEmpty(item.Title)) item.Title = item.Name ?? "";
            if (string.IsNullOrEmpty(item.Name)) item.Name = item.Title;
            if (item.SourceId == "") await Db.FillItemMetaAsync(item).WaitAsync(ct);

            using var pipeCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            using var olCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            CancellationToken pTok = pipeCts.Token;
            CancellationToken oTok = olCts.Token;
            string streamProbeSid = null;

            try
            {
                string wd = HttpUtil.CleanTitleForSearch(item.Title);
                if (string.IsNullOrEmpty(wd)) wd = item.Title;

                string sessionId = "s" + DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() + "_" + Guid.NewGuid().ToString("N").Substring(0, 6);
                streamProbeSid = sessionId;
                var session = new DetailSession { SessionId = sessionId, Item = item, Wd = wd, ResumeSec = resumeSec, DirectProbe = directProbe };
                while (_sessionOrder.Count > 18) { if (_sessionOrder.TryDequeue(out var oldId)) _sessions.TryRemove(oldId, out _); }
                _sessions[sessionId] = session;
                _sessionOrder.Enqueue(sessionId);
                var swAll = Stopwatch.StartNew();

                bool isPreset = presetItems != null && presetItems.Count > 0;
                var onSrcs = EnabledSources();
                if (isPreset) onSrcs = onSrcs.Where(s => presetItems.Any(x => x != null && x.SourceId == s.Id)).ToList();
                string pSrc = preferSourceId ?? item.SourceId ?? "";
                string pSite = preferSiteKey ?? item.SiteKey ?? "";
                if (isPreset && string.IsNullOrEmpty(preferSiteKey)) { pSrc = ""; pSite = ""; }
                bool explicitClick = pSrc.Length > 0 && !string.IsNullOrEmpty(item.VodId);

                var netfreeTargets = new List<(SourceConfig src, CatSite cat, JsonCmsSite js, SourceConfig emby, bool isClicked)>();
                HashSet<string> targetKeys = new HashSet<string>();

                // Make sure Cat started first (needed for site list)
                bool needCat = onSrcs.Any(s => s.Kind == "cat");
                var catHosts = new Dictionary<string, CatHost>(StringComparer.Ordinal);
                if (needCat)
                {
                    progress?.Invoke("正在启动猫源本地服务…");
                    var catSrcList = onSrcs.Where(s => s.Kind == "cat").ToList();
                    await Task.WhenAll(catSrcList.Select(async src =>
                    {
                        try
                        {
                            var ch = CatManager.ForSource(src);
                            await ch.EnsureStartedAsync(src.Url).WaitAsync(TimeSpan.FromSeconds(14), ct);
                            if (ch.Running) lock (catHosts) catHosts[src.Id] = ch;
                        }
                        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
                        catch (Exception ex) { Storage.Log("Detail cat start err (" + src.Name + "): " + ex.Message); }
                    }));
                }
                ct.ThrowIfCancellationRequested();

                foreach (var src in onSrcs)
                {
                    CatHost chS = null;
                    lock (catHosts) chS = catHosts.TryGetValue(src.Id, out var foundCh) ? foundCh : null;
                    if (src.Kind == "cat" && chS != null && chS.Running)
                    {
                        var sites = chS.GetDefaultSearchSites(src).ToList();
                        foreach (var os in chS.GetOnlineSearchSites(src).Concat(chS.Sites.Where(x => x != null && x.FallbackSearch)))
                            if (os != null && !sites.Exists(x => x.Key == os.Key)) sites.Add(os);
                        if (explicitClick && src.Id == pSrc)
                        {
                            var clickedSite = chS.Sites.FirstOrDefault(x => x.Key == pSite);
                            if (clickedSite != null) sites.Insert(0, clickedSite);
                        }
                        foreach (var s in sites)
                        {
                            bool clicked = explicitClick && src.Id == pSrc && s.Key == pSite;
                            string tk = src.Id + "|" + s.Key;
                            if (targetKeys.Add(tk) || clicked)
                                netfreeTargets.Add((src, s, null, null, clicked));
                        }
                    }
                    else if (src.Kind == "json")
                    {
                        try
                        {
                            var jss = await Json.GetSitesForConfig(src).WaitAsync(ct);
                            var nf = jss.Where(x => x != null && (x.Group == "netfree" || x.Group == "ol") && x.Searchable).ToList();
                            foreach (var js in nf)
                                netfreeTargets.Add((src, null, js, null, explicitClick && src.Id == pSrc && js.Key == pSite));
                        }
                        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
                        catch (Exception ex) { Storage.Log("Detail json targets err: " + ex.Message); }
                    }
                    else if (src.Kind == "emby")
                    {
                        netfreeTargets.Add((src, null, null, src, explicitClick && src.Id == pSrc));
                    }
                }

                var presetFoundByKey = new Dictionary<string, UnifiedItem>(StringComparer.Ordinal);
                if (isPreset)
                {
                    var jsonSiteLookup = new Dictionary<string, JsonCmsSite>(StringComparer.Ordinal);
                    foreach (var src in onSrcs.Where(s => s.Kind == "json"))
                    {
                        try
                        {
                            var jss = await Json.GetSitesForConfig(src).WaitAsync(ct);
                            foreach (var js in jss) if (js != null && !jsonSiteLookup.ContainsKey(src.Id + "|" + js.Key)) jsonSiteLookup[src.Id + "|" + js.Key] = js;
                        }
                        catch { }
                    }
                    var newTargets = new List<(SourceConfig src, CatSite cat, JsonCmsSite js, SourceConfig emby, bool isClicked)>();
                    var preKeys = new HashSet<string>(StringComparer.Ordinal);
                    void AddPresetTarget(UnifiedItem pit)
                    {
                        if (pit == null) return;
                        var src = onSrcs.FirstOrDefault(s => s.Id == pit.SourceId);
                        if (src == null) return;
                        if (src.Kind == "cat")
                        {
                            CatHost chP;
                            lock (catHosts) chP = catHosts.TryGetValue(src.Id, out var c1) ? c1 : null;
                            if (chP == null || !chP.Running) return;
                            var cs = chP.Sites.FirstOrDefault(x => x.Key == pit.SiteKey && (x.Group == "netfree" || (x.Group == "ol" && !CatHost.IsShortDramaSite(x))));
                            if (cs == null) return;
                            string k = src.Id + "|" + cs.Key;
                            if (preKeys.Add(k))
                            {
                                newTargets.Add((src, cs, null, null, false));
                                presetFoundByKey[k] = pit;
                            }
                        }
                        else if (src.Kind == "json" && jsonSiteLookup.TryGetValue(src.Id + "|" + pit.SiteKey, out var js0))
                        {
                            string k = src.Id + "|" + js0.Key;
                            if (preKeys.Add(k))
                            {
                                newTargets.Add((src, null, js0, null, false));
                                presetFoundByKey[k] = pit;
                            }
                        }
                        else if (src.Kind == "emby")
                        {
                            string k = src.Id + "|" + src.Id;
                            if (preKeys.Add(k))
                            {
                                newTargets.Add((src, null, null, src, false));
                                presetFoundByKey[k] = pit;
                            }
                        }
                    }
                    AddPresetTarget(item);
                    foreach (var pit in presetItems) { if (newTargets.Count >= 48) break; AddPresetTarget(pit); }
                    foreach (var src in onSrcs.Where(s => s.Kind == "cat"))
                    {
                        CatHost chO;
                        lock (catHosts) chO = catHosts.TryGetValue(src.Id, out var c2) ? c2 : null;
                        if (chO == null || !chO.Running) continue;
                        foreach (var os in chO.GetOnlineSearchSites(src).Take(10))
                        {
                            if (newTargets.Count >= 56) break;
                            string k = src.Id + "|" + os.Key;
                            if (preKeys.Add(k) && !newTargets.Exists(x => x.cat != null && x.cat.Key == os.Key && x.src.Id == src.Id))
                                newTargets.Add((src, os, null, null, false));
                        }
                    }
                    netfreeTargets = newTargets;
                }

                var hits = new List<SearchHit>();
                
                string wdForSearch = wd;

                // Per-site overlapped pipeline: each site searches then IMMEDIATELY fetches its lines and publishes.
                string[] siteOrder = { "木偶", "花卷", "蓝光", "电影", "玩偶", "爱盼", "多多", "观影", "椰椰" };
                int SiteRank(DetailCandidate c) { int i = Array.IndexOf(siteOrder, c.SiteName); return i < 0 ? 50 : i; }

                var pubLock = session.SyncRoot;
                var allC = new List<DetailCandidate>();
                long lastPubMs = 0;
                bool defaultsSet = false;
                int lineOkCount = 0, searchDoneCount = 0, hitCount = 0;
                int totalTargets = netfreeTargets.Count;
                int trailingPubPending = 0;
                long lastProgMs = 0;
                var progLock = new object();

                void ReportProgress(string txt, bool force)
                {
                    if (progress == null || ct.IsCancellationRequested) return;
                    lock (progLock)
                    {
                        long now = swAll.ElapsedMilliseconds;
                        if (!force && now - lastProgMs < 220) return;
                        lastProgMs = now;
                    }
                    try { progress(txt); } catch { }
                }

                // Called ONLY under lock (pubLock): keeps candidate state updates and onPartial emissions strictly serialized.
                void PublishLocked(bool force, bool done)
                {
                    long nowMs = swAll.ElapsedMilliseconds;
                    if (!force && nowMs - lastPubMs < 200) return;
                    lastPubMs = nowMs;

                    var dedup = new List<DetailCandidate>();
                    foreach (var grp in allC.GroupBy(c => c.SourceId + "|" + c.SiteKey))
                        dedup.Add(grp.FirstOrDefault(c => c.SourceId == pSrc && c.SiteKey == pSite) ?? grp.First());
                    var snapList = dedup.OrderByDescending(c => c.Group == "netfree" ? 1 : 0).ThenByDescending(c => (!string.IsNullOrEmpty(pSite) && c.SourceId == pSrc && c.SiteKey == pSite) ? 1 : 0).ThenBy(c => SiteRank(c)).ToList();

                    session.Candidates = snapList;
                    if (snapList.Count > 0) NoteStreamProbe(session.SessionId); // r41: probe as candidates stream in (no 12.5s wait)

                    int globalMaxEp = snapList.Count > 0 ? snapList.Max(c => QualityProbe.MaxFreeEpCount(c.Lines, false)) : 0;
                    HistoryItem hist = null;
                    lock (Storage.ModelLock) { hist = Storage.History.FirstOrDefault(h => h.Title == item.Title); }
                    bool explicitDefaults = !string.IsNullOrEmpty(preferLineFlag) || preferEpIndex >= 0 || resumeSec > 0 || (hist != null && string.IsNullOrEmpty(preferLineFlag));
                    if (!defaultsSet && snapList.Count > 0)
                    {
                        defaultsSet = true;
                        DetailCandidate chosen = null;
                        int lIdx = 0, eIdx = 0;
                        if (explicitDefaults)
                        {
                            if (!string.IsNullOrEmpty(preferLineFlag))
                            {
                                if (!string.IsNullOrEmpty(pSrc))
                                    chosen = snapList.FirstOrDefault(c => c.SourceId == pSrc && (string.IsNullOrEmpty(pSite) || c.SiteKey == pSite));
                                if (chosen == null) chosen = snapList.OrderByDescending(c => c.Lines != null && c.Lines.Count > 0 ? c.Lines.Max(l => QualityProbe.EffectiveQualityScore(l.QualityReal, l.Quality, l.NominalQuality, l.ProbeState)) : 0).ThenByDescending(c => c.Lines != null ? c.Lines.Max(l => l.EpCount) : 0).FirstOrDefault() ?? snapList[0];
                                lIdx = chosen.Lines.FindIndex(l => l.Flag == preferLineFlag || l.Name == preferLineFlag);
                                if (lIdx < 0) lIdx = 0;
                            }
                            else if (hist != null)
                            {
                                chosen = snapList.FirstOrDefault(c => (string.IsNullOrEmpty(hist.SiteKey) || c.SiteKey == hist.SiteKey) && (string.IsNullOrEmpty(hist.SourceId) || c.SourceId == hist.SourceId));
                                if (chosen == null && !string.IsNullOrEmpty(hist.SiteName))
                                    chosen = snapList.FirstOrDefault(c => c.SiteName == hist.SiteName);
                            }
                            if (chosen == null)
                            {
                                if (!string.IsNullOrEmpty(pSrc) && preferEpIndex >= 0)
                                    chosen = snapList.FirstOrDefault(c => c.SourceId == pSrc && (string.IsNullOrEmpty(pSite) || c.SiteKey == pSite));
                                if (chosen == null) chosen = snapList.OrderByDescending(c => c.Lines != null && c.Lines.Count > 0 ? c.Lines.Max(l => QualityProbe.EffectiveQualityScore(l.QualityReal, l.Quality, l.NominalQuality, l.ProbeState)) : 0).ThenByDescending(c => c.Lines != null ? c.Lines.Max(l => l.EpCount) : 0).FirstOrDefault() ?? snapList[0];
                            }
                            if (lIdx == 0 && (hist != null || preferEpIndex >= 0) && string.IsNullOrEmpty(preferLineFlag) && chosen.Lines.Count > 0)
                            {
                                if (hist != null && !string.IsNullOrEmpty(hist.LineFlag))
                                {
                                    int hi = chosen.Lines.FindIndex(l => l.Flag == hist.LineFlag || l.Name == hist.LineFlag);
                                    lIdx = hi >= 0 ? hi : BestLineIdxForCandidate(chosen, globalMaxEp);
                                }
                                else lIdx = BestLineIdxForCandidate(chosen, globalMaxEp);
                            }
                            if (preferEpIndex >= 0) eIdx = chosen.Lines.Count > lIdx ? Math.Min(preferEpIndex, Math.Max(0, chosen.Lines[lIdx].Eps.Count - 1)) : 0;
                            else if (hist != null && resumeSec <= 0 && chosen.Lines.Count > lIdx && chosen.Lines[lIdx].Eps.Count > 0)
                                eIdx = Math.Min(Math.Max(0, hist.EpIndex), chosen.Lines[lIdx].Eps.Count - 1);
                        }
                        else
                        {
                            // Pure auto entry: completeness (full / from ep1) first, never drop into 14-ep slice over 172-ep full line
                            DetailCandidate bestC = null;
                            double bestQ = -1, bestMaxE = -1, bestSpd = -1;
                            int bestL = 0;
                            foreach (var cand in snapList)
                            {
                                if (cand.Lines == null || cand.Lines.Count == 0) continue;
                                bool candFull; int candScore;
                                int bli = QualityProbe.PickBestLineIndex(cand.Lines, cand.TotalHint, IsMovieCandidate(cand), globalMaxEp, out candFull, out candScore);
                                if (bli < 0 || bli >= cand.Lines.Count) bli = 0;
                                var chosenLine = cand.Lines[bli];
                                int cntE = chosenLine.Eps != null ? chosenLine.Eps.Count : 0;
                                int qEff = QualityProbe.EffectiveQualityScore(chosenLine.QualityReal, chosenLine.Quality, chosenLine.NominalQuality, chosenLine.ProbeState);
                                double spd = chosenLine.SpeedMbps;
                                bool better;
                                if (bestC == null) better = true;
                                else if (qEff != bestQ) better = qEff > bestQ;
                                else if (cntE != bestMaxE) better = cntE > bestMaxE;
                                else better = spd > bestSpd;
                                if (better)
                                {
                                    bestC = cand; bestQ = qEff; bestMaxE = cntE; bestSpd = spd; bestL = bli;
                                }
                            }
                            chosen = bestC ?? snapList[0];
                            lIdx = bestC != null ? bestL : 0;
                            eIdx = 0;
                        }
                        session.DefaultCandidateId = chosen.Id;
                        session.DefaultLineIdx = Math.Max(0, Math.Min(lIdx, Math.Max(0, chosen.Lines.Count - 1)));
                        session.DefaultEpIndex = Math.Max(0, eIdx);
                    }

                    var defC = snapList.FirstOrDefault(c => c.Id == session.DefaultCandidateId) ?? snapList.FirstOrDefault();
                    if (defC != null)
                    {
                        if (string.IsNullOrEmpty(item.Desc) && !string.IsNullOrEmpty(defC.Intro)) item.Desc = defC.Intro;
                        if (string.IsNullOrEmpty(item.Actor) && !string.IsNullOrEmpty(defC.Actor)) item.Actor = defC.Actor;
                        if (string.IsNullOrEmpty(item.Poster) && !string.IsNullOrEmpty(defC.Poster)) { item.Poster = defC.Poster; item.Pic = defC.Poster; }
                    }
                    int nfCount = snapList.Count(c => c.Group == "netfree");
                    string lineRuleTxt = Storage.Settings.BlockLoginNetdisk ? "仅保留免登与在线直链" : "已开启全部线路（含需登录网盘）";
                    session.Message = nfCount > 0 ? $"找到 {nfCount} 个免登站、{snapList.Count - nfCount} 个在线站（{lineRuleTxt}），换站/换线秒切" : (snapList.Count > 0 ? $"找到 {snapList.Count} 个在线站点（{lineRuleTxt}），换站/换线秒切不重搜" : "");

                    if (onPartial != null && snapList.Count > 0)
                    {
                        try { onPartial(session, done); } catch (Exception ex) { Storage.Log("onPartial err: " + ex.Message); }
                    }
                }

                void Publish(bool force, bool done)
                {
                    if (ct.IsCancellationRequested) return;
                    bool scheduledTrailing = false;
                    lock (pubLock)
                    {
                        if (ct.IsCancellationRequested) return;
                        long nowMs = swAll.ElapsedMilliseconds;
                        if (!force && nowMs - lastPubMs < 200)
                        {
                            // Schedule ONE trailing publish so throttled candidates never sit hidden until next event
                            if (Interlocked.CompareExchange(ref trailingPubPending, 1, 0) == 0)
                                scheduledTrailing = true;
                            else return;
                        }
                        else
                        {
                            PublishLocked(force, done);
                        }
                    }
                    if (scheduledTrailing)
                    {
                        _ = Task.Run(async () =>
                        {
                            try { await Task.Delay(210); } catch { }
                            Interlocked.Exchange(ref trailingPubPending, 0);
                            if (ct.IsCancellationRequested || pipeCts.IsCancellationRequested) return;
                            lock (pubLock)
                            {
                                if (ct.IsCancellationRequested || pipeCts.IsCancellationRequested) return;
                                PublishLocked(false, false);
                            }
                        });
                    }
                }

                ReportProgress($"正在并行搜片源并即时拉线路（共 {totalTargets} 站，先出先播）…", true);

                var pipeTasks = new List<Task>();
                for (int ti = 0; ti < netfreeTargets.Count; ti++)
                {
                    var t = netfreeTargets[ti];
                    int myIdx = ti;
                    pipeTasks.Add(Task.Run(async () =>
                    {
                        List<UnifiedItem> list = new List<UnifiedItem>();
                        string skey = t.src.Id + "|" + (t.cat?.Key ?? t.js?.Key ?? t.src.Id);
                        bool hasPre = presetFoundByKey.TryGetValue(skey, out var preIt);
                        try
                        {
                            if (hasPre) list = new List<UnifiedItem> { preIt };
                            else if (t.cat != null)
                                list = await CatManager.ForSource(t.src).SearchSiteAsync(t.src, t.cat, wdForSearch, 3500, pTok);
                            else if (t.js != null)
                                list = await WithTimeout(Json.SearchAsync(t.js, wdForSearch), 6000, new List<UnifiedItem>(), pTok);
                            else if (t.emby != null)
                            {
                                if (!string.IsNullOrEmpty(t.emby.AccessToken) || (!string.IsNullOrEmpty(t.emby.User) && !string.IsNullOrEmpty(t.emby.Pw)))
                                    list = await WithTimeout(Emby.SearchAsync(t.emby, wdForSearch), 6000, new List<UnifiedItem>(), pTok);
                            }
                        }
                        catch (OperationCanceledException) when (pTok.IsCancellationRequested || ct.IsCancellationRequested) { return; }
                        catch (Exception ex)
                        {
                            if (pTok.IsCancellationRequested || ct.IsCancellationRequested) return;
                            Storage.Log("Detail search target err " + skey + ": " + ex.Message);
                        }

                        if (pTok.IsCancellationRequested || ct.IsCancellationRequested) return;
                        int sd = Interlocked.Increment(ref searchDoneCount);
                        string clickedVod = hasPre ? preIt.VodId : (t.isClicked && skey.StartsWith(pSrc + "|") ? item.VodId : null);
                        var best = hasPre ? preIt : PickBest(list, wdForSearch, item.Title, item.Kind, clickedVod);

                        if (best == null)
                        {
                            ReportProgress($"并行搜索中：已搜完 {sd}/{totalTargets} 站，当前命中 {Volatile.Read(ref hitCount)} 站，已出 {Volatile.Read(ref lineOkCount)} 站线路…", false);
                            return;
                        }

                        var h = new SearchHit
                        {
                            SourceId = t.src.Id, SourceKind = t.src.Kind,
                            SourceName = t.src.Kind == "emby" ? (string.IsNullOrEmpty(t.src.ServerName) ? t.src.Name : t.src.ServerName) : t.src.Name,
                            SiteKey = t.cat != null ? t.cat.Key : (t.js != null ? t.js.Key : t.src.Id),
                            SiteName = t.cat != null ? t.cat.CleanName : (t.js != null ? t.js.CleanName : (string.IsNullOrEmpty(t.src.ServerName) ? t.src.Name : t.src.ServerName)),
                            Group = t.emby != null ? "netfree" : (t.cat != null ? t.cat.Group : t.js.Group),
                            CatSite = t.cat, JsonSite = t.js, Src = t.src, Found = best,
                            IsClickedEntry = !isPreset && (t.isClicked || (pSrc == t.src.Id && !string.IsNullOrEmpty(clickedVod) && clickedVod == best.VodId))
                        };
                        Interlocked.Increment(ref hitCount);

                        try
                        {
                            VodDetail vd = null;
                            if (h.CatSite != null) vd = await CatManager.ForSource(h.Src).DetailSiteAsync(h.CatSite, h.Found.VodId, 10000, pTok);
                            else if (h.JsonSite != null) vd = await WithTimeout(Json.DetailAsync(h.JsonSite, h.Found.VodId), 8000, (VodDetail)null, pTok);
                            else if (h.Src.Kind == "emby") vd = await WithTimeout(Emby.DetailAsync(h.Src, h.Found.VodId), 6000, (VodDetail)null, pTok);
                            if (vd == null || vd.Lines == null) return;
                            if (pTok.IsCancellationRequested || ct.IsCancellationRequested) return;

                            List<RawLine> keepLines = KeepPlayableLines(vd.Lines, h.CatSite != null ? h.CatSite.Group : h.Group, h.SourceKind, item.Title);
                            if (keepLines.Count == 0) return;

                            string cid = "c" + myIdx;
                            string grp = h.Group == "netfree" || h.SourceKind == "emby" ? "netfree" : "ol";
                            var dc = new DetailCandidate
                            {
                                Id = cid, SourceId = h.SourceId, SourceKind = h.SourceKind, SourceName = h.SourceName,
                                SiteKey = h.SiteKey, SiteName = h.SiteName, Group = grp, GroupLabel = grp == "netfree" ? "免登" : "在线",
                                VodId = string.IsNullOrEmpty(vd.VodId) ? h.Found.VodId : vd.VodId,
                                Poster = !string.IsNullOrEmpty(vd.Pic) ? Img.ProxyUrl(vd.Pic) : h.Found.Poster,
                                Intro = string.IsNullOrEmpty(item.Desc) ? vd.Intro : item.Desc,
                                Actor = string.IsNullOrEmpty(item.Actor) ? (string.IsNullOrEmpty(vd.Actor) ? "" : ("主演：" + vd.Actor)) : item.Actor,
                                Remarks = string.IsNullOrEmpty(vd.Remarks) ? h.Found.Rem : vd.Remarks,
                                Lines = new List<CandLineView>(), TotalHint = QualityProbe.ParseTotalHint(vd.Remarks, h.Found.TotalEp), ItemKind = item.Kind
                            };
                            bool added = false;
                            lock (pubLock)
                            {
                                if (pTok.IsCancellationRequested || ct.IsCancellationRequested) return;
                                if (!session.Candidates.Any(x => x.SourceId == dc.SourceId && x.SiteKey == dc.SiteKey) && !allC.Exists(x => x.SourceId == dc.SourceId && x.SiteKey == dc.SiteKey))
                                {
                                    AttachCandidateLines(session, dc, keepLines);
                                    session.Targets[cid] = (h.CatSite, h.JsonSite, h.Src);
                                    allC.Add(dc);
                                    added = true;
                                }
                            }
                            if (added)
                            {
                                int lok = Interlocked.Increment(ref lineOkCount);
                                ReportProgress($"已出 {lok} 站可用线路（继续搜剩余 {Math.Max(0, totalTargets - sd)} 站）…", false);
                                Publish(false, false);
                            }
                        }
                        catch (OperationCanceledException) when (pTok.IsCancellationRequested || ct.IsCancellationRequested) { return; }
                        catch (Exception ex)
                        {
                            if (pTok.IsCancellationRequested || ct.IsCancellationRequested) return;
                            Storage.Log("Detail fetch lines err " + h.SiteName + ": " + ex.Message);
                        }
                    }));
                }

                // Explicitly clicked ol site in parallel so it adds no serial wait
                pipeTasks.Add(Task.Run(async () =>
                {
                    try
                    {
                        if (!explicitClick || pTok.IsCancellationRequested) return;
                        var clickSrc = FindSource(pSrc);
                        var clickHost = CatManager.ForSource(clickSrc);
                        if (clickSrc == null || !clickSrc.On || clickSrc.Kind != "cat" || clickHost == null || !clickHost.Running) return;
                        var cs = clickHost.Sites.FirstOrDefault(s => s.Key == pSite);
                        if (cs == null || cs.Group == "netfree") return;
                        var vd = await clickHost.DetailSiteAsync(cs, item.VodId, 7000, pTok);
                        var lns = KeepPlayableLines(vd.Lines, "ol", "cat", item.Title);
                        if (lns.Count > 0)
                        {
                            string cid = "clk0";
                            lock (pubLock)
                            {
                                if (pTok.IsCancellationRequested || ct.IsCancellationRequested) return;
                                allC.RemoveAll(x => x.SourceId == pSrc && x.SiteKey == pSite);
                                // Remove old candidate entries for this site from session maps before replacing
                                foreach (var oldL in session.Candidates.Where(x => x.SourceId == pSrc && x.SiteKey == pSite).ToList())
                                {
                                    foreach (var lv in oldL.Lines) { KeyValuePair<RawLine, CandLineView> dummy; session.LinesByUid.TryRemove(lv.LineUid, out dummy); }
                                    List<RawLine> dummyR; session.RawLinesMap.TryRemove(oldL.Id, out dummyR);
                                }
                                session.Candidates.RemoveAll(x => x.SourceId == pSrc && x.SiteKey == pSite);
                                var dcClk = new DetailCandidate
                                {
                                    Id = cid, SourceId = clickSrc.Id, SourceKind = "cat", SourceName = clickSrc.Name,
                                    SiteKey = cs.Key, SiteName = cs.CleanName, Group = "ol", GroupLabel = "在线",
                                    VodId = string.IsNullOrEmpty(vd.VodId) ? item.VodId : vd.VodId,
                                    Poster = !string.IsNullOrEmpty(vd.Pic) ? Img.ProxyUrl(vd.Pic) : item.Poster,
                                    Intro = !string.IsNullOrEmpty(item.Desc) ? item.Desc : vd.Intro, Actor = item.Actor,
                                    Remarks = string.IsNullOrEmpty(vd.Remarks) ? item.Rem : vd.Remarks,
                                    Lines = new List<CandLineView>(), TotalHint = QualityProbe.ParseTotalHint(vd.Remarks, item.TotalEp), ItemKind = item.Kind
                                };
                                AttachCandidateLines(session, dcClk, lns);
                                session.Targets[cid] = (cs, null, clickSrc);
                                allC.Add(dcClk);
                            }
                            Publish(false, false);
                        }
                    }
                    catch (OperationCanceledException) when (pTok.IsCancellationRequested || ct.IsCancellationRequested) { }
                    catch (Exception ex) { Storage.Log("Clicked ol detail err: " + ex.Message); }
                }));

                try { await Task.WhenAny(Task.WhenAll(pipeTasks), Task.Delay(TimeSpan.FromSeconds(12.5), ct)).ConfigureAwait(false); }
                catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
                catch { }
                ct.ThrowIfCancellationRequested();
                // Cut off remaining slow detail HTTP tasks immediately (no zombie partials after return)
                try { pipeCts.Cancel(); } catch { }
                Publish(true, false);

                // 免登与在线站已全部在主并发批次同权搜片源，不再等「免登无果」才串行兜底搜在线。

                ct.ThrowIfCancellationRequested();
                lock (pubLock)
                {
                    if (session.Candidates.Count == 0)
                    {
                        session.Message = $"在已开启的源里没搜到「{wd}」的可播线路（免登和在线都试了）。可去搜索页勾选其他源再试。";
                        session.DefaultCandidateId = "";
                    }
                    else
                    {
                        int nfCount = session.Candidates.Count(c => c.Group == "netfree");
                        session.Message = nfCount > 0 ? $"找到 {nfCount} 个免登站、{session.Candidates.Count - nfCount} 个在线站（网盘仅免登线，在线全线路），换站/换线秒切" : $"找到 {session.Candidates.Count} 个在线站点，换站/换线秒切不重搜";
                    }
                }
                EnsureProbeHubWired();
                try { SubmitSessionLinesForProbe(session.SessionId); } catch { }
                Publish(true, true);
                return session;
            }
            finally
            {
                try { pipeCts.Cancel(); } catch { }
                try { olCts.Cancel(); } catch { }
                try { if (!string.IsNullOrEmpty(streamProbeSid)) _streamProbeLastMs.TryRemove(streamProbeSid, out _); } catch { }
            }
        }

        public static object BuildSessionView(DetailSession s)
        {
            string sid, defId, msg, title;
            int defL, defE;
            double resS;
            object itemCopy, histObj = null;
            List<object> cands;
            bool isFav;

            lock (s.SyncRoot)
            {
                sid = s.SessionId;
                defId = s.DefaultCandidateId;
                defL = s.DefaultLineIdx;
                defE = s.DefaultEpIndex;
                resS = s.ResumeSec;
                msg = s.Message;
                SortSessionCandidatesAndLines(s);
                title = s.Item != null ? s.Item.Title : "";
                itemCopy = s.Item != null ? CloneItem(s.Item) : new UnifiedItem();
                int epCons = QualityProbe.ConsensusEpCountBySite(s.Candidates.Where(c2 => c2 != null && c2.Lines != null).Select(c2 => c2.Lines.Where(l2 => l2 != null).Select(l2 => l2.EpCount)));
                cands = s.Candidates.Select(c2 => BuildCandidateLiteView(c2, epCons)).ToList();
                isFav = Storage.Favs.Exists(f => f.Title == title);
            }
            HistoryItem hItem = null;
            lock (Storage.ModelLock)
            {
                hItem = Storage.History.FirstOrDefault(h => h.Title == title);
            }
            if (hItem != null)
                histObj = new { epIndex = hItem.EpIndex, epLabel = hItem.EpLabel, sec = hItem.Sec, lineFlag = hItem.LineFlag, siteName = hItem.SiteName, sourceId = hItem.SourceId, siteKey = hItem.SiteKey };

            return new
            {
                ok = true,
                sessionId = sid,
                item = itemCopy,
                candidates = cands,
                defaultCandidateId = defId,
                defaultLineIdx = defL,
                defaultEpIndex = defE,
                resumeSec = resS,
                message = msg,
                isFav = isFav,
                history = histObj
            };
        }

        // Line lite view: epCount always present; full {name, number} list ONLY for first line (li == 0),
        // other lines use eps = null (NOT empty array!) so frontend falls back to line.epCount cleanly.
        // Never includes PlayId anywhere.
        public static Action<object> PostToMainWeb = null;
        private static int _probeHubWired = 0;
        public static void EnsureProbeHubWired()
        {
            if (Interlocked.CompareExchange(ref _probeHubWired, 1, 0) != 0) return;
            QualityProbe.ProbeHub.BatchReady += results =>
            {
                try { HandleProbeBatchResults(results); } catch (Exception ex) { Storage.Log("HandleProbeBatch err: " + ex.Message); }
            };
            QualityProbe.ProbeHub.ShouldSkipBeforeRun = job =>
            {
                try { return WithdrawStage3JobForReal4K(job); } catch { return false; }
            };
            QualityProbe.ProbeHub.JobDroppedBeforeRun = job =>
            {
                try
                {
                    if (job == null || string.IsNullOrEmpty(job.SessionId) || string.IsNullOrEmpty(job.LineUid)) return;
                    DetailSession ds;
                    if (!_sessions.TryGetValue(job.SessionId, out ds) || ds == null) return;
                    lock (ds.SyncRoot) { ResetWithdrawnLineProbingState(ds, job.CandidateId, job.LineUid); }
                }
                catch { }
            };
            QualityProbe.ProbeHub.JobRequeued = job =>
            {
                try { ResetLineProbingOnPause(job); } catch { }
            };
        }

        // r41: when playback pauses probing, requeued auto jobs must drop the "测中" state on their lines.
        private static void ResetLineProbingOnPause(QualityProbe.ProbeHubItem job)
        {
            if (job == null || string.IsNullOrEmpty(job.SessionId) || string.IsNullOrEmpty(job.LineUid)) return;
            DetailSession s;
            if (!_sessions.TryGetValue(job.SessionId, out s) || s == null) return;
            bool changed = false;
            foreach (var c in s.Candidates)
            {
                if (c == null || c.Lines == null) continue;
                if (!string.IsNullOrEmpty(job.CandidateId) && c.Id != job.CandidateId) continue;
                var lv = c.Lines.FirstOrDefault(x => x != null && x.LineUid == job.LineUid);
                if (lv == null || lv.QualityReal || lv.ProbeState != "probing") continue;
                lv.ProbeState = "nominal";
                _pendingLineProbeUpdates.Enqueue(new { candId = c.Id, lineUid = lv.LineUid, quality = lv.Quality ?? "", nominalQuality = lv.NominalQuality ?? "", qualityReal = lv.QualityReal, probeState = lv.ProbeState, realWidth = lv.RealWidth, realHeight = lv.RealHeight, speedMbps = Math.Round(lv.SpeedMbps, 2) });
                changed = true;
            }
            if (changed) ScheduleLineProbePush();
        }

        private static readonly ConcurrentQueue<object> _pendingLineProbeUpdates = new ConcurrentQueue<object>();

        // Apply measured results to matching session lines by exact LineUid and push ONLY lightweight badge updates.
        // NEVER rebuild session candidates, NEVER reorder lines, NEVER touch the user's current selection.
        // r51c: 自检入口——空会话排序不应抛异常
        public static void SortSessionCandidatesAndLinesSafeProbe()
        {
            SortSessionCandidatesAndLines(null);
        }

        // r54: 自检入口——候选站排序必须按代表线路的真实（集数,画质）组合，不得跨线路拼接最优假象
        public static bool RepComboSortSelfProbe()
        {
            try
            {
                var s = new DetailSession { SessionId = "r54_repcombo_selfprobe" };
                s.Item = new UnifiedItem { Kind = "series" }; // 明确剧集口径——UnifiedItem.Kind 默认是 movie
                var a = new DetailCandidate { Id = "candA" };
                a.Lines.Add(new CandLineView { LineUid = "A1", EpCount = 100, QualityReal = true, Quality = "720P", ProbeState = "probed" });
                a.Lines.Add(new CandLineView { LineUid = "A2", EpCount = 5, QualityReal = true, Quality = "4K", ProbeState = "probed" });
                var b = new DetailCandidate { Id = "candB" };
                b.Lines.Add(new CandLineView { LineUid = "B1", EpCount = 100, QualityReal = true, Quality = "1080P", ProbeState = "probed" });
                s.Candidates.Add(a);
                s.Candidates.Add(b);
                SortSessionCandidatesAndLines(s);
                return s.Candidates.Count == 2
                    && string.Equals(s.Candidates[0].Id, "candB", StringComparison.Ordinal)
                    && string.Equals(s.Candidates[1].Id, "candA", StringComparison.Ordinal)
                    && s.Candidates[1].Lines != null && s.Candidates[1].Lines.Count > 0
                    && string.Equals(s.Candidates[1].Lines[0].LineUid, "A1", StringComparison.Ordinal);
            }
            catch { return false; }
        }

        // r57: 自检入口——增量重排（探测回填路径）结果必须与全量重排完全一致：同数据同口径只省工不变形
        public static bool IncrementalResortParitySelfProbe()
        {
            try
            {
                DetailSession BuildSession()
                {
                    var s = new DetailSession { SessionId = "r57_parity" };
                    s.Item = new UnifiedItem { Kind = "series" };
                    var a = new DetailCandidate { Id = "candA" };
                    a.Lines.Add(new CandLineView { LineUid = "A1", EpCount = 100, QualityReal = true, Quality = "720P", ProbeState = "probed" });
                    a.Lines.Add(new CandLineView { LineUid = "A2", EpCount = 5, QualityReal = true, Quality = "4K", ProbeState = "probed" });
                    var b = new DetailCandidate { Id = "candB" };
                    b.Lines.Add(new CandLineView { LineUid = "B1", EpCount = 100, QualityReal = true, Quality = "720P", ProbeState = "probed" });
                    var cc = new DetailCandidate { Id = "candC" };
                    cc.Lines.Add(new CandLineView { LineUid = "C1", EpCount = 100, QualityReal = true, Quality = "1080P", ProbeState = "probed" });
                    s.Candidates.Add(a); s.Candidates.Add(b); s.Candidates.Add(cc);
                    return s;
                }
                var inc = BuildSession();
                SortSessionCandidatesAndLines(inc); // 初始全量：键缓存就绪
                inc.Candidates.First(x => x.Id == "candA").Lines[0].Quality = "1080P"; // 模拟一次探测回填
                ResortSessionAfterProbe(inc, new[] { "candA" });

                var full = BuildSession();
                SortSessionCandidatesAndLines(full);
                full.Candidates.First(x => x.Id == "candA").Lines[0].Quality = "1080P";
                SortSessionCandidatesAndLines(full); // 全量重排对照

                if (inc.Candidates.Count != full.Candidates.Count) return false;
                for (int i = 0; i < inc.Candidates.Count; i++)
                {
                    if (!string.Equals(inc.Candidates[i].Id, full.Candidates[i].Id, StringComparison.Ordinal)) return false;
                    var li = inc.Candidates[i].Lines; var lf = full.Candidates[i].Lines;
                    if (li == null || lf == null || li.Count != lf.Count) return false;
                    for (int j = 0; j < li.Count; j++)
                        if (!string.Equals(li[j].LineUid, lf[j].LineUid, StringComparison.Ordinal)) return false;
                }
                return true;
            }
            catch { return false; }
        }

        // r51c: 播放器 P2 两连失败回传——按 LineUid 定位线路，30min 排序降权 + 徽章转失败态并重排
        public static void ReportPlaybackLineFailure(string lineUid, string sourceId, string siteKey)
        {
            try
            {
                if (string.IsNullOrEmpty(lineUid)) return;
                foreach (var kv in _sessions)
                {
                    var s = kv.Value; if (s == null || s.Candidates == null) continue;
                    foreach (var c in s.Candidates)
                    {
                        if (c == null || c.Lines == null) continue;
                        if (!string.IsNullOrEmpty(sourceId) && c.SourceId != sourceId) continue;
                        var lv = c.Lines.FirstOrDefault(x => x != null && x.LineUid == lineUid);
                        if (lv == null) continue;
                        if (!string.IsNullOrEmpty(lv.ProbeKey)) QualityProbe.ProbeHub.ReportPlaybackFailure(lv.ProbeKey);
                        lv.ProbeState = "timeout";
                        _pendingLineProbeUpdates.Enqueue(new { candId = c.Id, lineUid = lv.LineUid, quality = lv.Quality ?? "", nominalQuality = lv.NominalQuality ?? "", qualityReal = lv.QualityReal, probeState = lv.ProbeState, failReason = "播放失败（线路无响应）", realWidth = lv.RealWidth, realHeight = lv.RealHeight, speedMbps = Math.Round(lv.SpeedMbps, 2) });
                        ScheduleLineProbePush();
                        lock (s.SyncRoot) { SortSessionCandidatesAndLines(s); }
                        return;
                    }
                }
            }
            catch (Exception ex) { Storage.Log("ReportPlaybackLineFailure err: " + ex.Message); }
        }

        private static void HandleProbeBatchResults(List<QualityProbe.ProbeHubResult> results)
        {            if (results == null || results.Count == 0) return;
            EnsureProbeHubWired();
            var touchedSessions = new HashSet<string>(StringComparer.Ordinal);
            var touchedCands = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal); // r57: which candidates this batch touched (incremental resort)
            foreach (var r in results)
            {
                if (r == null) continue;
                if (!string.IsNullOrEmpty(r.SearchCardKey))
                {
                    HandleSearchCardProbeResult(r);
                    continue;
                }
                if (string.IsNullOrEmpty(r.SessionId)) continue; // only detail-session jobs push live line badges
                touchedSessions.Add(r.SessionId);
                DetailSession s;
                if (!_sessions.TryGetValue(r.SessionId, out s) || s == null) continue;
                foreach (var c in s.Candidates)
                {
                    if (c == null || c.Lines == null) continue;
                    var lv = c.Lines.FirstOrDefault(x => x != null && x.LineUid == r.LineUid);
                    if (lv == null) continue;
                    if (!touchedCands.TryGetValue(r.SessionId, out var affSet)) { affSet = new HashSet<string>(StringComparer.Ordinal); touchedCands[r.SessionId] = affSet; }
                    affSet.Add(c.Id); // r57: speed/quality/state changes all feed the line+candidate sort keys
                    if (r.SpeedOnlyUpdate)
                    {
                        if (r.Mbps > 0.01) lv.SpeedMbps = r.Mbps;
                        _pendingLineProbeUpdates.Enqueue(new { candId = c.Id, lineUid = lv.LineUid, quality = lv.Quality ?? "", nominalQuality = lv.NominalQuality ?? "", qualityReal = lv.QualityReal, probeState = lv.ProbeState, realWidth = lv.RealWidth, realHeight = lv.RealHeight, speedMbps = Math.Round(lv.SpeedMbps, 2) });
                        continue;
                    }                    if (r.Failed)
                    {
                        if (lv.QualityReal) continue; // already had a successful real measurement
                        lv.ProbeState = "timeout";
                    }
                    else
                    {
                        string nom = lv.NominalQuality ?? "";
                        lv.Quality = r.Label ?? "";
                        lv.QualityScore = r.Score;
                        lv.QualityReal = true;
                        if (r.Mbps > 0.01 || lv.SpeedMbps <= 0.01) lv.SpeedMbps = r.Mbps;
                        lv.RealWidth = r.Width; lv.RealHeight = r.Height;
                        lv.ProbeState = (!string.IsNullOrEmpty(nom) && !string.Equals(nom, r.Label, StringComparison.OrdinalIgnoreCase)) ? "downgraded" : "probed";
                    }
                    _pendingLineProbeUpdates.Enqueue(new
                    {
                        candId = c.Id,
                        lineUid = lv.LineUid,
                        quality = lv.Quality ?? "",
                        nominalQuality = lv.NominalQuality ?? "",
                        qualityReal = lv.QualityReal,
                        probeState = lv.ProbeState,
                        failReason = r.Failed ? (r.FailReason ?? "") : "",
                        realWidth = lv.RealWidth,
                        realHeight = lv.RealHeight,
                        speedMbps = Math.Round(lv.SpeedMbps, 2)
                    });
                }
            }
            foreach (var sidT in touchedSessions)
            {
                DetailSession sT;
                if (_sessions.TryGetValue(sidT, out sT) && sT != null)
                {
                    // r57: incremental resort — only the candidates this batch touched re-sort their lines;
                    // everyone else reuses cached keys. Order identical to the old full re-sort.
                    touchedCands.TryGetValue(sidT, out var affT);
                    lock (sT.SyncRoot) { ResortSessionAfterProbe(sT, affT); PruneStage3PendingForSession(sT); }
                }
            }
            ScheduleLineProbePush();
        }

        private static int _lineProbePushPending = 0;

        private static void ScheduleLineProbePush()
        {
            if (Interlocked.CompareExchange(ref _lineProbePushPending, 1, 0) != 0) return;
            _ = Task.Run(async () =>
            {
                await Task.Delay(280);
                Interlocked.Exchange(ref _lineProbePushPending, 0);
                FlushLineProbeBatch();
            });
        }

        private static void FlushLineProbeBatch()
        {
            var poster = PostToMainWeb;
            if (poster == null) return;
            var batch = new List<object>();
            while (_pendingLineProbeUpdates.TryDequeue(out var item)) batch.Add(item);
            if (batch.Count == 0) return;
            try { poster(new { type = "lineProbeBatch", updates = batch }); } catch { }
        }

        public static void SetPlaybackProbePause(bool paused)
        {
            if (paused)
            {
                QualityProbe.ProbeHub.PauseByPlayback = true;
                try { QualityProbe.ProbeHub.CancelInFlightForPlayback(); } catch { }
            }
            else
            {
                try { QualityProbe.ProbeHub.ResumeFromPlayback(); } catch { QualityProbe.ProbeHub.PauseByPlayback = false; }
            }
        }

        private static string _activeProbeSessionId = "";
        private static DateTime _activeProbeSessionUtc = DateTime.MinValue;

        private static void NoteActiveProbeSession(string sessionId)
        {
            if (string.IsNullOrEmpty(sessionId)) return;
            _activeProbeSessionId = sessionId;
            _activeProbeSessionUtc = DateTime.UtcNow;
        }

        // r45: site & line lists sort by episode count first (more episodes first), then effective quality
        // (probed real > nominal pending > timeout), then speed.
        // LinesByUid maps by LineUid so reordering never breaks identity; RawLinesMap is kept aligned for consistency.
        private static void SortSessionCandidatesAndLines(DetailSession s)
        {
            if (s == null || s.Candidates == null) return; // r51c: 边界修复——先判空再取字段
            bool isMovieSession = s.Item != null && string.Equals(s.Item.Kind, "movie", StringComparison.OrdinalIgnoreCase);
            int epConsS = isMovieSession ? 0 : QualityProbe.ConsensusEpCountBySite(s.Candidates.Where(c2 => c2 != null && c2.Lines != null).Select(c2 => c2.Lines.Where(l2 => l2 != null).Select(l2 => l2.EpCount)));
            foreach (var c in s.Candidates)
            {
                if (c == null || c.Lines == null || c.Lines.Count == 0) continue;
                var sorted = SortCandLines(c.Lines, epConsS, isMovieSession);
                if (LineOrderEquals(c.Lines, sorted))
                {
                    // Order already correct: skip list churn and the RawLinesMap rebuild (this runs on every probe event under lock).
                    continue;
                }
                c.Lines = sorted;
                if (sessionHasRawMap(s, c)) s.RawLinesMap[c.Id] = sorted.Select(v => { KeyValuePair<RawLine, CandLineView> kv; return s.LinesByUid.TryGetValue(v.LineUid, out kv) ? kv.Key : null; }).Where(x => x != null).ToList();
            }
            // r54: rank candidates by their REPRESENTATIVE line — the first line of the site's own line order —
            // never by merging one line's episode count with another line's quality (a site with a 100-ep 720P
            // line and a separate 5-ep 4K line must rank as "100-ep 720P", not as a fake "100-ep 4K").
            // r57: full path also refreshes every candidate's cached key (the incremental path reuses them).
            var keyed = new List<(DetailCandidate c, int repEp, int repQ, int totalEp)>(s.Candidates.Count);
            foreach (var c in s.Candidates)
            {
                if (c == null) continue;
                c.R57KeyCache = ComputeCandidateKey(c, isMovieSession, epConsS);
                c.R57KeyDirty = false;
                keyed.Add((c, c.R57KeyCache.repEp, c.R57KeyCache.repQ, c.R57KeyCache.totalEp));
            }
            ApplyCandidateOrder(s, keyed);
        }

        // r57: representative-line key = the site's own line order's first line (r54 semantics, extracted
        // so the full sort and the incremental probe-backfill resort share one implementation).
        private static (int repEp, int repQ, int totalEp) ComputeCandidateKey(DetailCandidate c, bool isMovieSession, int epConsS)
        {
            int repEp = 0, repQ = 0, totalEp = 0;
            var rep = (c.Lines != null && c.Lines.Count > 0) ? c.Lines[0] : null;
            if (rep != null)
            {
                repEp = isMovieSession ? 0 : QualityProbe.ClampEpToConsensus(rep.EpCount, epConsS);
                int es = QualityProbe.EffectiveQualityScore(rep.QualityReal, rep.Quality, rep.NominalQuality, rep.ProbeState);
                if (!string.IsNullOrEmpty(rep.ProbeKey) && QualityProbe.ProbeHub.IsPlaybackFailedRecently(rep.ProbeKey)) es = 0; // 与 SortCandLines 同口径
                repQ = es == 10 && rep.QualityScore > 0 ? rep.QualityScore * 10 - 1 : es;
            }
            if (c.Lines != null)
            {
                for (int i = 0; i < c.Lines.Count; i++)
                {
                    var l = c.Lines[i];
                    if (l == null) continue;
                    totalEp += isMovieSession ? 0 : QualityProbe.ClampEpToConsensus(l.EpCount, epConsS);
                }
            }
            return (repEp, repQ, totalEp);
        }

        private static void ApplyCandidateOrder(DetailSession s, List<(DetailCandidate c, int repEp, int repQ, int totalEp)> keyed)
        {
            keyed.Sort((a, b) =>
            {
                int d = b.repEp.CompareTo(a.repEp);
                if (d != 0) return d;
                d = b.repQ.CompareTo(a.repQ);
                if (d != 0) return d;
                d = b.totalEp.CompareTo(a.totalEp);
                if (d != 0) return d;
                return string.CompareOrdinal(a.c.Id, b.c.Id);
            });
            if (keyed.Count == s.Candidates.Count)
            {
                bool same = true;
                for (int i = 0; i < keyed.Count; i++) { if (!ReferenceEquals(keyed[i].c, s.Candidates[i])) { same = false; break; } }
                if (same) return;
            }
            s.Candidates = keyed.Select(k => k.c).ToList();
            if (s.Candidates.Count > 0)
            {
                // DefaultCandidateId is initial-default only: never overwrite on re-sort/probe so frontend never auto-jumps site.
                if (string.IsNullOrEmpty(s.DefaultCandidateId) || !s.Candidates.Any(c => c.Id == s.DefaultCandidateId))
                    s.DefaultCandidateId = s.Candidates[0].Id;
                var dc = s.Candidates.First(c => c.Id == s.DefaultCandidateId);
                s.DefaultLineIdx = BestLineIdxForCandidate(dc);
                if (s.DefaultLineIdx < 0 || dc.Lines == null || s.DefaultLineIdx >= dc.Lines.Count) s.DefaultLineIdx = 0;
            }
        }

        // r57: probe-result backfill path — re-sort ONLY what the batch touched. Probe results never change
        // episode counts, so the consensus is stable; affected candidates re-sort their own line lists and
        // refresh their keys; every other candidate reuses its cached key. Final order is IDENTICAL to a
        // full re-sort — we only stop rescanning untouched sites on every streaming probe result.
        internal static void ResortSessionAfterProbe(DetailSession s, ICollection<string> affectedCandIds)
        {
            if (s == null || s.Candidates == null || affectedCandIds == null || affectedCandIds.Count == 0) return;
            bool isMovieSession = s.Item != null && string.Equals(s.Item.Kind, "movie", StringComparison.OrdinalIgnoreCase);
            int epConsS = isMovieSession ? 0 : QualityProbe.ConsensusEpCountBySite(s.Candidates.Where(c2 => c2 != null && c2.Lines != null).Select(c2 => c2.Lines.Where(l2 => l2 != null).Select(l2 => l2.EpCount)));
            var affected = new HashSet<string>(affectedCandIds, StringComparer.Ordinal);
            foreach (var c in s.Candidates)
            {
                if (c == null || c.Lines == null || c.Lines.Count == 0) continue;
                if (!affected.Contains(c.Id)) continue;
                var sorted = SortCandLines(c.Lines, epConsS, isMovieSession);
                if (LineOrderEquals(c.Lines, sorted)) continue;
                c.Lines = sorted;
                if (sessionHasRawMap(s, c)) s.RawLinesMap[c.Id] = sorted.Select(v => { KeyValuePair<RawLine, CandLineView> kv; return s.LinesByUid.TryGetValue(v.LineUid, out kv) ? kv.Key : null; }).Where(x => x != null).ToList();
            }
            var keyed = new List<(DetailCandidate c, int repEp, int repQ, int totalEp)>(s.Candidates.Count);
            foreach (var c in s.Candidates)
            {
                if (c == null) continue;
                if (affected.Contains(c.Id) || c.R57KeyDirty)
                {
                    c.R57KeyCache = ComputeCandidateKey(c, isMovieSession, epConsS);
                    c.R57KeyDirty = false;
                }
                keyed.Add((c, c.R57KeyCache.repEp, c.R57KeyCache.repQ, c.R57KeyCache.totalEp));
            }
            ApplyCandidateOrder(s, keyed);
        }

        private static bool sessionHasRawMap(DetailSession s, DetailCandidate c) => s.RawLinesMap != null;

        private static bool LineOrderEquals(List<CandLineView> cur, List<CandLineView> sorted)
        {
            if (ReferenceEquals(cur, sorted)) return true;
            if (cur == null || sorted == null || cur.Count != sorted.Count) return false;
            for (int i = 0; i < cur.Count; i++)
            {
                var a = cur[i]; var b = sorted[i];
                if (ReferenceEquals(a, b)) continue;
                if (a == null || b == null) return false;
                if (!string.Equals(a.LineUid, b.LineUid, StringComparison.Ordinal)) return false;
            }
            return true;
        }

        public static List<CandLineView> SortCandLines(List<CandLineView> lines, int epConsensus = 0, bool ignoreEp = false)
        {
            if (lines == null) return new List<CandLineView>();
            if (lines.Count == 0) return new List<CandLineView>();
            if (lines.Count == 1) return lines[0] == null ? new List<CandLineView>() : new List<CandLineView> { lines[0] };
            // Keys computed once per line (was recomputed inside the comparator for every comparison).
            var keyed = new List<(CandLineView l, int ep, int q, int trust, double sp, string uid)>(lines.Count);
            for (int i = 0; i < lines.Count; i++)
            {
                var l = lines[i];
                if (l == null) continue;
                int es = QualityProbe.EffectiveQualityScore(l.QualityReal, l.Quality, l.NominalQuality, l.ProbeState);
                if (!string.IsNullOrEmpty(l.ProbeKey) && QualityProbe.ProbeHub.IsPlaybackFailedRecently(l.ProbeKey)) es = 0; // r51c: 播放失败降权
                int q = es == 10 && l.QualityScore > 0 ? l.QualityScore * 10 - 1 : es;
                int epk = ignoreEp ? 0 : (epConsensus > 0 ? QualityProbe.ClampEpToConsensus(l.EpCount, epConsensus) : l.EpCount);
                int trust = PlayFeedback.TrustScore(l.ProbeKey); // r59: 同画质档内的播放信任分（无样本 → 中性 50）
                if (trust < 0) trust = 50;
                keyed.Add((l, epk, q, trust, l.SpeedMbps, l.LineUid));
            }
            if (keyed.Count == 0) return new List<CandLineView>();
            if (keyed.Count == 1) return new List<CandLineView> { keyed[0].l };
            keyed.Sort((a, b) =>
            {
                int d = b.ep.CompareTo(a.ep);
                if (d != 0) return d;
                d = b.q.CompareTo(a.q);
                if (d != 0) return d;
                d = b.trust.CompareTo(a.trust); // r59: 画质档内信任优先（画质铁律不被信任推翻）
                if (d != 0) return d;
                d = b.sp.CompareTo(a.sp);
                if (d != 0) return d;
                return string.CompareOrdinal(a.uid, b.uid);
            });
            var result = new List<CandLineView>(keyed.Count);
            for (int i = 0; i < keyed.Count; i++) result.Add(keyed[i].l);
            return result;
        }

        // Probe ONLY the currently viewed candidate's highest HD tier (4K/原画 -> 2K -> 1080P -> 720P; 480P and below not auto-probed).
        private static bool HasCandidateReal4K(DetailCandidate c)
        {
            return c != null && c.Lines != null && c.Lines.Any(lv => lv != null && lv.QualityReal && string.Equals(lv.Quality, "4K", StringComparison.OrdinalIgnoreCase));
        }

        private static void ResetWithdrawnLineProbingState(DetailSession s, string candId, string lineUid)
        {
            foreach (var cc in s.Candidates)
            {
                if (cc == null || cc.Lines == null) continue;
                if (!string.IsNullOrEmpty(candId) && cc.Id != candId) continue;
                var lv = cc.Lines.FirstOrDefault(x => x != null && x.LineUid == lineUid);
                if (lv == null || lv.QualityReal || lv.ProbeState != "probing") continue;
                lv.ProbeState = "nominal";
                _pendingLineProbeUpdates.Enqueue(new { candId = cc.Id, lineUid = lv.LineUid, quality = lv.Quality ?? "", nominalQuality = lv.NominalQuality ?? "", qualityReal = lv.QualityReal, probeState = lv.ProbeState, realWidth = lv.RealWidth, realHeight = lv.RealHeight, speedMbps = Math.Round(lv.SpeedMbps, 2) });
            }
            ScheduleLineProbePush();
        }

        // Called by ProbeHub right before dequeuing a stage-3 job to run: drop if its owner candidate now has real 4K.
        private static bool WithdrawStage3JobForReal4K(QualityProbe.ProbeHubItem job)
        {
            if (job == null || string.IsNullOrEmpty(job.SessionId)) return false;
            DetailSession s;
            if (!_sessions.TryGetValue(job.SessionId, out s) || s == null) return false;
            lock (s.SyncRoot)
            {
                var cc = s.Candidates.FirstOrDefault(x => x != null && x.Id == job.CandidateId);
                if (cc == null || !HasCandidateReal4K(cc)) return false;
                ResetWithdrawnLineProbingState(s, job.CandidateId, job.LineUid);
                return true;
            }
        }

        // Immediately purge not-yet-started stage-3 normal unlabeled jobs for candidates that just got a real 4K result.
        private static void PruneStage3PendingForSession(DetailSession s)
        {
            if (s == null) return;
            lock (s.SyncRoot)
            {
                var removed = QualityProbe.ProbeHub.RemovePendingWhere(j =>
                {
                    if (j == null || !j.Stage3Auto || j.ManualPriority || j.Force) return false;
                    if (!string.Equals(j.SessionId, s.SessionId, StringComparison.Ordinal)) return false;
                    var cc = s.Candidates.FirstOrDefault(x => x != null && x.Id == j.CandidateId);
                    return HasCandidateReal4K(cc);
                });
                if (removed.Count > 0)
                {
                    foreach (var j in removed) ResetWithdrawnLineProbingState(s, j.CandidateId, j.LineUid);
                    ScheduleLineProbePush();
                }
                // Safety net: any line still marked "probing" on a 4K-verified candidate that is neither running nor queued
                // must not be left stuck forever (heals races between playback requeue and pending-only pruning).
                foreach (var cc in s.Candidates)
                {
                    if (cc == null || cc.Lines == null || !HasCandidateReal4K(cc)) continue;
                    foreach (var lv in cc.Lines)
                    {
                        if (lv == null || lv.QualityReal || lv.ProbeState != "probing" || string.IsNullOrEmpty(lv.ProbeKey)) continue;
                        if (QualityProbe.ProbeHub.IsInFlightOrPending(lv.ProbeKey)) continue;
                        ResetWithdrawnLineProbingState(s, cc.Id, lv.LineUid);
                    }
                }
            }
        }

        // 统一解析一条「可送测线路」：LineUid/ProbeKey 有效 → 找到 RawLine → 有集且非下载类 → 通过可播线路过滤 → 推断标称清晰度。
        // 返回 false 表示该线应跳过（语义与原各处 continue 条件完全一致）。
        private static bool TryResolveProbeLine(DetailSession s, DetailCandidate cc, CandLineView lv, bool requireProbeKey, out RawLine l, out (string label, int score) nom)
        {
            l = null; nom = ("", 0);
            if (lv == null || string.IsNullOrEmpty(lv.LineUid)) return false;
            if (requireProbeKey && string.IsNullOrEmpty(lv.ProbeKey)) return false;
            if (!s.LinesByUid.TryGetValue(lv.LineUid, out var pair) || pair.Key == null) return false;
            l = pair.Key;
            if (l.Eps == null || l.Eps.Count == 0 || IsDownloadFlag(l.Flag)) return false;
            if (KeepPlayableLines(new List<RawLine> { l }, cc.Group, cc.SourceKind).Count == 0) return false;
            nom = QualityProbe.InferNominalQuality(l.Flag, l.Name, l.Eps);
            return true;
        }

        private const int FunnelEmbyPriority = 8500;
        private const int FunnelP1Priority = 8000;
        private const int FunnelP2Priority = 7000;
        private const int FunnelP3Priority = 6000;
        private const int FunnelUnlabeledMaxTotal = 24; // r50: 未标抽样每站保底，全场封顶 24
        private static readonly ConcurrentDictionary<string, long> _streamProbeLastMs = new ConcurrentDictionary<string, long>(StringComparer.Ordinal);
        private static readonly ConcurrentDictionary<string, byte> _funnelWatchRunning = new ConcurrentDictionary<string, byte>(StringComparer.Ordinal);

        private class FunnelEntry
        {
            public DetailCandidate C;
            public CandLineView Lv;
            public RawLine L;
            public (string label, int score) Nom;
            public SourceConfig Src;
            public CatHost Ch;
            public CatSite Cat;
            public JsonCmsSite Js;
        }

        // r41: probe as detail candidates stream in (first candidate -> ~150ms, then re-evaluate at most every 400ms)
        // instead of waiting for the 12.5s build budget to finish.
        private static void NoteStreamProbe(string sessionId)
        {
            if (string.IsNullOrEmpty(sessionId)) return;
            long now = Environment.TickCount64;
            if (_streamProbeLastMs.TryGetValue(sessionId, out long last) && now - last < 400) return;
            _streamProbeLastMs[sessionId] = now;
            _ = Task.Run(async () =>
            {
                try
                {
                    await Task.Delay(150).ConfigureAwait(false);
                    SubmitSessionLinesForProbe(sessionId);
                }
                catch { }
            });
        }

        public static void SubmitSessionLinesForProbe(string sessionId, string candidateId = null, bool force = false, string firstLineUid = null)
        {
            EnsureProbeHubWired();
            DetailSession s;
            NoteActiveProbeSession(sessionId);
            if (string.IsNullOrEmpty(sessionId) || !_sessions.TryGetValue(sessionId, out s) || s == null) return;

            lock (s.SyncRoot)
            {
                DetailCandidate selC = null;
                if (!string.IsNullOrEmpty(candidateId)) selC = s.Candidates.FirstOrDefault(x => x != null && x.Id == candidateId);
                if (selC == null && !string.IsNullOrEmpty(s.DefaultCandidateId)) selC = s.Candidates.FirstOrDefault(x => x != null && x.Id == s.DefaultCandidateId);
                if (selC == null) selC = s.Candidates.FirstOrDefault(x => x != null);
                if (selC == null) return;

                QualityProbe.ProbeHub.RetainOnlyCandidate(sessionId, selC.Id);

                // Manual "重测当前站" (force): immediate targeted probe on selected candidate, bypass cache, no funnel gate.
                if (force)
                {
                    SubmitTargetedForceJobsLocked(s, selC, true, firstLineUid);
                    ResortSessionAfterProbe(s, new[] { selC.Id }); // r57: targeted force → incremental resort
                    return;
                }

                SubmitFunnelLocked(s);
                if (s.FunnelPhase2Opened) SubmitSpeedOnlyFillJobsLocked(s, selC);
                SortSessionCandidatesAndLines(s);
            }
            EnsureFunnelWatch(sessionId);
        }

        // r45 detail funnel: episode filter first -> only max-ep group is eligible; Emby lines are ALWAYS probed (all, with 4K);
        // ALL lines of the highest nominal tier present are probed (no per-site representative; 原画 counts as 2K); lower tiers are
        // never probed when a higher tier exists. Unlabeled sampling (phase 2) only when the eligible group has no nominal label at all.
        // DirectProbe (non-exact search card entry) skips the episode filter.
        private static void SubmitFunnelLocked(DetailSession s)
        {
            if (s == null || s.Candidates == null) return;
            var entries = new List<FunnelEntry>();
            var infos = new List<QualityProbe.FunnelLineInfo>();
            int grpN = 0;
            foreach (var cc in s.Candidates)
            {
                if (cc == null || cc.Lines == null || cc.Lines.Count == 0) continue;
                (CatSite cat, JsonCmsSite jsonSite, SourceConfig src) tgC;
                if (!s.Targets.TryGetValue(cc.Id, out tgC) || tgC.src == null) continue;
                var chC = tgC.src.Kind == "cat" ? CatManager.ForSource(tgC.src) : null;
                int siteId = grpN++;
                bool isEmby = string.Equals(tgC.src.Kind, "emby", StringComparison.OrdinalIgnoreCase);
                var siteEntries = new List<FunnelEntry>();
                bool siteHas4K = false;
                foreach (var lv in cc.Lines)
                {
                    if (!TryResolveProbeLine(s, cc, lv, true, out var l, out var nom)) continue;
                    if (!isEmby && QualityProbe.IsNominal4K(nom.label)) siteHas4K = true;
                    siteEntries.Add(new FunnelEntry { C = cc, Lv = lv, L = l, Nom = nom, Src = tgC.src, Ch = chC, Cat = tgC.cat, Js = tgC.jsonSite });
                }
                foreach (var e in siteEntries)
                {
                    entries.Add(e);
                    infos.Add(new QualityProbe.FunnelLineInfo
                    {
                        IsEmby = isEmby,
                        EpCount = e.Lv.EpCount > 0 ? e.Lv.EpCount : (e.L != null && e.L.Eps != null ? e.L.Eps.Count : 0),
                        NomLabel = e.Nom.label ?? "",
                        SiteId = siteId,
                        SiteHasNominal4K = siteHas4K,
                        FreeLogin = e.L != null && QualityProbe.IsFreeFlagLine(e.L.Flag, e.L.IsFree),
                        AlreadyReal = e.Lv.QualityReal,
                        LineKey = e.Lv.ProbeKey,
                    });
                }
            }
            if (entries.Count == 0) return;
            int epCons = QualityProbe.ConsensusEpCountBySite(infos.GroupBy(x => x.SiteId).Select(g => g.Select(x => x.EpCount)));
            if (epCons > 0) foreach (var x in infos) x.EpCount = QualityProbe.ClampEpToConsensus(x.EpCount, epCons);
            bool isMovie = s.Item != null && string.Equals(s.Item.Kind, "movie", StringComparison.OrdinalIgnoreCase);
            var order = QualityProbe.SelectFunnelOrder(infos, s.DirectProbe || isMovie, FunnelUnlabeledMaxTotal);
            var jobs = new List<QualityProbe.ProbeHubItem>();
            foreach (var pick in order)
            {
                if (pick.index < 0 || pick.index >= entries.Count) continue;
                if (pick.phase == 2 && !s.FunnelPhase2Opened) continue;
                var e = entries[pick.index];
                int prio = pick.phase == 1 ? (infos[pick.index].IsEmby ? FunnelEmbyPriority : FunnelP1Priority) : FunnelP2Priority;
                var job = TryMakeSessionProbeJob(s.SessionId, e.C, e.Lv, e.L, e.Nom, prio, true, false, e.Src, e.Ch, e.Cat, e.Js, false);
                if (job == null) continue;
                jobs.Add(job);
                if (pick.phase == 1) s.FunnelP1Keys.Add(job.LineKey);
                else if (pick.phase == 2) s.FunnelP2Keys.Add(job.LineKey);
            }
            if (jobs.Count > 0) QualityProbe.ProbeHub.Submit(jobs, false);
        }

        private static void EnsureFunnelWatch(string sessionId)
        {
            if (string.IsNullOrEmpty(sessionId)) return;
            if (_funnelWatchRunning.TryAdd(sessionId, 1) != true) return;
            _ = Task.Run(async () =>
            {
                try
                {
                    var sw = Stopwatch.StartNew();
                    while (sw.ElapsedMilliseconds < 16000)
                    {
                        DetailSession s;
                        if (!_sessions.TryGetValue(sessionId, out s) || s == null) return;
                        if (!string.Equals(_activeProbeSessionId, sessionId, StringComparison.Ordinal)) return;
                        bool openP2 = false;
                        lock (s.SyncRoot)
                        {
                            if (!s.FunnelPhase2Opened)
                            {
                                if (!s.FunnelP1Keys.Any(k => QualityProbe.ProbeHub.IsInFlightOrPending(k))) { s.FunnelPhase2Opened = true; openP2 = true; }
                            }
                            else return;
                        }
                        if (openP2)
                        {
                            try { SubmitSessionLinesForProbe(sessionId); } catch { }
                            return;
                        }
                        await Task.Delay(300).ConfigureAwait(false);
                    }
                    // 16s ceiling: open phase 2 (unlabeled fallback / speed-only fill) so one dead line never starves the rest.
                    DetailSession sLast;
                    if (_sessions.TryGetValue(sessionId, out sLast) && sLast != null && string.Equals(_activeProbeSessionId, sessionId, StringComparison.Ordinal))
                    {
                        bool changed = false;
                        lock (sLast.SyncRoot)
                        {
                            if (!sLast.FunnelPhase2Opened) { sLast.FunnelPhase2Opened = true; changed = true; }
                        }
                        if (changed) { try { SubmitSessionLinesForProbe(sessionId); } catch { } }
                    }
                }
                catch { }
                finally { _funnelWatchRunning.TryRemove(sessionId, out _); }
            });
        }

        // Self-contained offline selftest for the r41 detail funnel: runs real SubmitSessionLinesForProbe with PauseByPlayback=true so no network runs, then cleans queue and restores all state.
        public static List<string> SelfTestFunnelSelectionSnapshot()
        {
            var result = new List<string>();
            string sid = "__selftest_funnel_session__";
            var prevSettings = Storage.Settings;
            bool prevBlock = prevSettings != null && prevSettings.BlockLoginNetdisk;
            bool prevPause = QualityProbe.ProbeHub.PauseByPlayback;
            try
            {
                if (prevSettings == null) Storage.Settings = new AppSettings();
                Storage.Settings.BlockLoginNetdisk = true;
                QualityProbe.ProbeHub.PauseByPlayback = true;

                var s = new DetailSession { SessionId = sid, DefaultCandidateId = "c_a", Item = new UnifiedItem { Title = "自检片", Kind = "series" } };
                var emSrc = new SourceConfig { Id = "emby_st1_selftest", Kind = "emby", Name = "自检Emby", On = true };
                var catSrc = new SourceConfig { Id = "cat_st1_selftest", Kind = "cat", Name = "自检猫源", On = true };

                void AddOne(string cid, SourceConfig src, string grp, string sname, (string flag, bool isFree, int ep)[] lines)
                {
                    var cand = new DetailCandidate { Id = cid, SourceId = src.Id, SourceKind = src.Kind, SourceName = src.Name, SiteKey = cid, SiteName = sname, Group = grp, GroupLabel = grp == "netfree" ? "免登" : "在线", VodId = "v1" };
                    s.Candidates.Add(cand);
                    s.Targets[cid] = (null, null, src);
                    int idx = 0;
                    foreach (var (flag, isFree, epCnt) in lines)
                    {
                        idx++;
                        var rl = new RawLine { Flag = flag, Name = flag, IsFree = isFree };
                        for (int e = 1; e <= epCnt; e++) rl.Eps.Add(new RawEp { Name = "第" + e + "集", Number = e.ToString(), PlayId = $"http://selftest.invalid/{cid}/{idx}/{e}" });
                        var nom = QualityProbe.InferNominalQuality(flag, flag, rl.Eps);
                        var lv = new CandLineView { LineUid = $"{cid}_u{idx}", ProbeKey = QualityProbe.LineKey(src.Id, flag, rl.Eps), Flag = flag, Name = flag, IsFree = isFree, EpCount = epCnt, NominalQuality = nom.label, Quality = nom.label, QualityScore = nom.score };
                        cand.Lines.Add(lv);
                        s.LinesByUid[lv.LineUid] = new KeyValuePair<RawLine, CandLineView>(rl, lv);
                    }
                }
                AddOne("c_emby", emSrc, "netfree", "自检Emby", new[] { ("E未标甲", false, 20), ("4K原盘", false, 20) });
                AddOne("c_a", catSrc, "netfree", "自检A", new[] { ("4K专线", false, 26), ("4K备用", false, 26), ("原画线", false, 26), ("1080P线", false, 26), ("未标线", false, 26), ("4K短集", false, 12) });
                AddOne("c_b", catSrc, "ol", "自检B", new[] { ("4K旧", false, 26), ("未标线B", false, 26) });

                _sessions[sid] = s;
                SubmitSessionLinesForProbe(sid);
                var pend = QualityProbe.ProbeHub.SnapshotPendingForSession(sid);
                foreach (var j in pend)
                {
                    bool sk = j.Src != null && string.Equals(j.Src.Kind, "emby", StringComparison.OrdinalIgnoreCase);
                    bool ff = j.Line != null && QualityProbe.IsFreeFlagLine(j.Line.Flag, j.Line.IsFree);
                    int rk = QualityProbe.GetProbeQueueRank(j.NomLabel, j.Priority, j.ManualPriority, sk, ff);
                    string flg = j.Line != null ? j.Line.Flag : "";
                    result.Add(flg + "|" + rk + "|" + j.Priority);
                }
            }
            finally
            {
                CleanupProbeSelfTest(sid, prevSettings, prevBlock, prevPause);
            }
            return result;
        }
        // r17: Manual "重测本站线路" — re-probe ALL playable lines of the currently selected site (no tier filter, bypass cache, ManualPriority=true).
        // The currently selected line (firstLineUid) is placed first and given highest priority so it starts first.
        private static void SubmitTargetedForceJobsLocked(DetailSession s, DetailCandidate selC, bool force, string firstLineUid = null)
        {
            (CatSite cat, JsonCmsSite jsonSite, SourceConfig src) tgS;
            s.Targets.TryGetValue(selC.Id, out tgS);
            if (tgS.src == null || selC.Lines == null) return;
            var chS = tgS.src.Kind == "cat" ? CatManager.ForSource(tgS.src) : null;
            var playable = new List<(CandLineView lv, RawLine l, (string label, int score) nom)>();
            foreach (var lv in selC.Lines)
            {
                if (!TryResolveProbeLine(s, selC, lv, true, out var l, out var nom)) continue;
                playable.Add((lv, l, nom));
            }
            if (playable.Count == 0) return;
            if (!string.IsNullOrEmpty(firstLineUid))
            {
                var ordered = new List<(CandLineView lv, RawLine l, (string label, int score) nom)>();
                var hitFirst = playable.FirstOrDefault(p => p.lv.LineUid == firstLineUid);
                if (hitFirst.lv != null) { ordered.Add(hitFirst); foreach (var p in playable) if (p.lv.LineUid != firstLineUid) ordered.Add(p); } else ordered = playable;
                playable = ordered;
            }
            var jobs = new List<QualityProbe.ProbeHubItem>();
            for (int i = 0; i < playable.Count; i++)
            {
                var p = playable[i];
                int prio = i == 0 ? 10000 : 9999; // r50: 选中线最优先，前排未测线紧随
                var job = TryMakeSessionProbeJob(s.SessionId, selC, p.lv, p.l, p.nom, prio, false, true, tgS.src, chS, tgS.cat, tgS.jsonSite, false);
                if (job != null)
                {
                    job.ManualPriority = true;
                    job.Force = true;
                    jobs.Add(job);
                    _pendingLineProbeUpdates.Enqueue(new { candId = selC.Id, lineUid = p.lv.LineUid, quality = p.lv.Quality ?? "", nominalQuality = p.lv.NominalQuality ?? "", qualityReal = p.lv.QualityReal, probeState = "probing", realWidth = p.lv.RealWidth, realHeight = p.lv.RealHeight, speedMbps = Math.Round(p.lv.SpeedMbps, 2) });
                }
            }
            if (jobs.Count > 0) { ScheduleLineProbePush(); QualityProbe.ProbeHub.Submit(jobs, true); }
        }

        // r17: gentle background speed-only fill for cached lines that have a resolution label but 0 Mbps. Never touches resolution or stage gates.
        private static void SubmitSpeedOnlyFillJobsLocked(DetailSession s, DetailCandidate selC)
        {
            var soJobs = new List<QualityProbe.ProbeHubItem>();
            var orderedCands = new List<DetailCandidate>();
            if (selC != null) orderedCands.Add(selC);
            foreach (var c in s.Candidates) if (c != null && (selC == null || c.Id != selC.Id)) orderedCands.Add(c);
            foreach (var cc in orderedCands)
            {
                if (soJobs.Count >= 60) break;
                if (cc == null || cc.Lines == null) continue;
                (CatSite cat, JsonCmsSite jsonSite, SourceConfig src) tg;
                if (!s.Targets.TryGetValue(cc.Id, out tg) || tg.src == null) continue;
                var ch = tg.src.Kind == "cat" ? CatManager.ForSource(tg.src) : null;
                bool isCurrent = selC != null && cc.Id == selC.Id;
                int perSiteCap = isCurrent ? 20 : 6;
                int addedForSite = 0;
                foreach (var lv in cc.Lines)
                {
                    if (soJobs.Count >= 60 || addedForSite >= perSiteCap) break;
                    if (lv == null || !lv.QualityReal || lv.SpeedMbps > 0.01 || lv.ProbeState == "probing") continue;
                    if (string.IsNullOrEmpty(lv.Quality) || !QualityProbe.IsStandardProbedLabel(lv.Quality)) continue;
                    if (!TryResolveProbeLine(s, cc, lv, false, out var l, out _)) continue;
                    soJobs.Add(new QualityProbe.ProbeHubItem
                    {
                        SpeedOnly = true, KnownLabel = lv.Quality, KnownW = lv.RealWidth, KnownH = lv.RealHeight,
                        LineKey = lv.ProbeKey, LineUid = lv.LineUid, SessionId = s.SessionId, CandidateId = cc.Id,
                        Priority = 50, NomLabel = "", NomScore = 0, IsFree = l.IsFree || tg.src.Kind == "emby",
                        Force = false, ManualPriority = false, SpreadAuto = false, Stage3Auto = false,
                        Src = tg.src, CatHost = ch, Cat = tg.cat, JsonSite = tg.jsonSite, Line = l
                    });
                    addedForSite++;
                }
            }
            if (soJobs.Count > 0) QualityProbe.ProbeHub.Submit(soJobs, false);
        }

        // Selftest for r17 manual force-all behavior (offline via PauseByPlayback=true).
        public static List<string> SelfTestForceAllSelectionSnapshot()
        {
            var result = new List<string>();
            string sid = "__selftest_force_all__";
            var prevSettings = Storage.Settings;
            bool prevBlock = prevSettings != null && prevSettings.BlockLoginNetdisk;
            bool prevPause = QualityProbe.ProbeHub.PauseByPlayback;
            string blueUid = "selftest_blue_uid";
            try
            {
                if (prevSettings == null) Storage.Settings = new AppSettings();
                Storage.Settings.BlockLoginNetdisk = true;
                QualityProbe.ProbeHub.PauseByPlayback = true;
                var s = new DetailSession { SessionId = sid, DefaultCandidateId = "c_f", Item = new UnifiedItem { Title = "自检片", Kind = "movie" } };
                var catSrc = new SourceConfig { Id = "cat_force_selftest", Kind = "cat", Name = "自检猫源", On = true };
                var cand = new DetailCandidate { Id = "c_f", SourceId = catSrc.Id, SourceKind = "cat", SourceName = catSrc.Name, SiteKey = "sf", SiteName = "自检站", Group = "netfree", GroupLabel = "免登", VodId = "v1" };
                s.Candidates.Add(cand);
                s.Targets["c_f"] = (null, null, catSrc);
                (string flag, bool isFree)[] lines = new[] { ("4K", false), ("蓝光专线A", false), ("线路甲", false), ("线路乙", false), ("夸克", false) };
                for (int i = 0; i < lines.Length; i++)
                {
                    string flag = lines[i].flag;
                    string uid = (flag == "蓝光专线A") ? blueUid : ("f_uid_" + i);
                    var rl = new RawLine { Flag = flag, Name = flag, IsFree = lines[i].isFree };
                    for (int e = 1; e <= 20; e++) rl.Eps.Add(new RawEp { Name = "第" + e + "集", Number = e.ToString(), PlayId = $"http://selftest.invalid/f/{i}/{e}" });
                    var nom = QualityProbe.InferNominalQuality(flag, flag, rl.Eps);
                    var lv = new CandLineView { LineUid = uid, ProbeKey = QualityProbe.LineKey(catSrc.Id, flag, rl.Eps), Flag = flag, Name = flag, IsFree = lines[i].isFree, EpCount = 20, NominalQuality = nom.label, Quality = nom.label, QualityScore = nom.score };
                    cand.Lines.Add(lv);
                    s.LinesByUid[uid] = new KeyValuePair<RawLine, CandLineView>(rl, lv);
                }
                _sessions[sid] = s;
                SubmitSessionLinesForProbe(sid, "c_f", true, blueUid);
                var pend = QualityProbe.ProbeHub.SnapshotPendingForSession(sid);
                foreach (var j in pend)
                    result.Add(j.Line.Flag + "|" + j.Priority + "|" + (j.ManualPriority ? "1" : "0") + "|" + (j.Force ? "1" : "0") + "|" + j.LineUid);
            }
            finally
            {
                CleanupProbeSelfTest(sid, prevSettings, prevBlock, prevPause);
            }
            return result;
        }

        // r36 C1: shared cleanup for probe self-test sessions (pause queue, drain pending jobs, restore state)
        private static void CleanupProbeSelfTest(string sid, AppSettings prevSettings, bool prevBlock, bool prevPause)
        {
            try
            {
                QualityProbe.ProbeHub.PauseByPlayback = true;
                for (int t = 0; t < 8; t++)
                {
                    QualityProbe.ProbeHub.RemovePendingWhere(j => j != null && string.Equals(j.SessionId, sid, StringComparison.Ordinal));
                    if (QualityProbe.ProbeHub.SnapshotPendingForSession(sid).Count == 0) break;
                    System.Threading.Thread.Sleep(30);
                }
            }
            catch { }
            _sessions.TryRemove(sid, out _);
            if (prevSettings == null) Storage.Settings = null; else prevSettings.BlockLoginNetdisk = prevBlock;
            QualityProbe.ProbeHub.PauseByPlayback = prevPause;
        }

        // Builds a queued job for one line or applies 24h scorebook result immediately; returns null when cache already satisfied it.
        private static QualityProbe.ProbeHubItem TryMakeSessionProbeJob(string sessionId, DetailCandidate c, CandLineView lv, RawLine l, (string label, int score) nom, int prio, bool spreadAuto, bool jobForce, SourceConfig src, CatHost catHost, CatSite cat, JsonCmsSite jsonSite, bool stage3Auto)
        {
            if (lv == null || src == null || string.IsNullOrEmpty(lv.ProbeKey)) return null;
            string plbl; int psc; double pmb;
            if (!jobForce && QualityProbe.TryGetProbedDetail(lv.ProbeKey, out plbl, out psc, out pmb, out int pw, out int ph))
            {
                if (!lv.QualityReal)
                {
                    lv.Quality = plbl; lv.QualityScore = psc; lv.QualityReal = true; lv.SpeedMbps = pmb;
                    lv.RealWidth = pw; lv.RealHeight = ph;
                    lv.ProbeState = (!string.IsNullOrEmpty(lv.NominalQuality) && !string.Equals(plbl, lv.NominalQuality, StringComparison.OrdinalIgnoreCase)) ? "downgraded" : "probed";
                    _pendingLineProbeUpdates.Enqueue(new { candId = c.Id, lineUid = lv.LineUid, quality = lv.Quality ?? "", nominalQuality = lv.NominalQuality ?? "", qualityReal = lv.QualityReal, probeState = lv.ProbeState, realWidth = lv.RealWidth, realHeight = lv.RealHeight, speedMbps = Math.Round(lv.SpeedMbps, 2) });
                    ScheduleLineProbePush();
                }
                return null;
            }
            if (!jobForce && QualityProbe.ProbeHub.IsFailedRecently(lv.ProbeKey)) return null;
            lv.ProbeState = "probing";
            return new QualityProbe.ProbeHubItem
            {
                LineKey = lv.ProbeKey, LineUid = lv.LineUid, SessionId = sessionId, CandidateId = c.Id, Priority = prio,
                NomLabel = lv.NominalQuality, NomScore = nom.score, IsFree = l.IsFree || src.Kind == "emby", Force = jobForce,
                SpreadAuto = spreadAuto, Stage3Auto = stage3Auto, Src = src, CatHost = catHost, Cat = cat, JsonSite = jsonSite, Line = l
            };
        }

        // Manual single-line probe ("我点测哪一个，它就测哪一条线"): ignores auto-tier filter and playback pause.
        public static bool ProbeSingleLine(string sessionId, string candId, string lineUid)
        {
            EnsureProbeHubWired();
            DetailSession s;
            if (string.IsNullOrEmpty(lineUid) || !_sessions.TryGetValue(sessionId, out s) || s == null) return false;
            DetailCandidate c = null;
            lock (s.SyncRoot)
            {
                c = s.Candidates.FirstOrDefault(x => x != null && x.Id == candId) ?? s.Candidates.FirstOrDefault(x => x != null && x.Lines != null && x.Lines.Any(l => l != null && l.LineUid == lineUid));
            }
            if (c == null || c.Lines == null) return false;
            CandLineView lv = c.Lines.FirstOrDefault(x => x != null && x.LineUid == lineUid);
            KeyValuePair<RawLine, CandLineView> pair;
            if (lv == null || !s.LinesByUid.TryGetValue(lineUid, out pair) || pair.Key == null) return false;
            RawLine l = pair.Key;
            if (l.Eps == null || l.Eps.Count == 0 || IsDownloadFlag(l.Flag)) return false;
            (CatSite cat, JsonCmsSite jsonSite, SourceConfig src) tg;
            s.Targets.TryGetValue(c.Id, out tg);
            if (tg.src == null) return false;

            // If this exact line is currently playing in main mpv, read decoder real dims directly (instant, zero extra traffic).
            int pw, ph;
            if (MpvPlayerForm.TryReadCurrentPlayingDims(lineUid, out pw, out ph))
            {
                string lbl = QualityProbe.QualityFromLongSide(pw, ph);
                if (QualityProbe.IsStandardProbedLabel(lbl))
                {
                    int sc = QualityProbe.QualityScoreOf(lbl);
                    QualityProbe.RememberProbed(lv.ProbeKey, lbl, sc, lv.SpeedMbps, pw, ph);
                    lv.Quality = lbl; lv.QualityScore = sc; lv.QualityReal = true; lv.RealWidth = pw; lv.RealHeight = ph;
                    lv.ProbeState = (!string.IsNullOrEmpty(lv.NominalQuality) && !string.Equals(lbl, lv.NominalQuality, StringComparison.OrdinalIgnoreCase)) ? "downgraded" : "probed";
                    _pendingLineProbeUpdates.Enqueue(new { candId = c.Id, lineUid = lv.LineUid, quality = lv.Quality ?? "", nominalQuality = lv.NominalQuality ?? "", qualityReal = true, probeState = lv.ProbeState, realWidth = pw, realHeight = ph, speedMbps = Math.Round(lv.SpeedMbps, 2) });
                    ScheduleLineProbePush();
                    lock (s.SyncRoot) { ResortSessionAfterProbe(s, new[] { c.Id }); } // r57: single-line retest → incremental resort
                    return true;
                }
            }

            lv.ProbeState = "probing";
            _pendingLineProbeUpdates.Enqueue(new { candId = c.Id, lineUid = lv.LineUid, quality = lv.Quality ?? "", nominalQuality = lv.NominalQuality ?? "", qualityReal = lv.QualityReal, probeState = "probing", realWidth = lv.RealWidth, realHeight = lv.RealHeight, speedMbps = Math.Round(lv.SpeedMbps, 2) });
            ScheduleLineProbePush();
            var catHost = tg.src.Kind == "cat" ? CatManager.ForSource(tg.src) : null;
            var job = new QualityProbe.ProbeHubItem
            {
                LineKey = lv.ProbeKey, LineUid = lv.LineUid, SessionId = sessionId, CandidateId = c.Id,
                Priority = 9999, Force = true, ManualPriority = true,
                NomLabel = lv.NominalQuality, NomScore = QualityProbe.QualityScoreOf(lv.NominalQuality), IsFree = l.IsFree || tg.src.Kind == "emby",
                Src = tg.src, CatHost = catHost, Cat = tg.cat, JsonSite = tg.jsonSite, Line = l
            };
            Storage.Log("Manual line probe clicked flag=" + (l.Flag ?? "") + " name=" + (l.Name ?? "") + " uid=" + lineUid + $" key={lv.ProbeKey}");
            QualityProbe.ProbeHub.Submit(new[] { job }, true);
            return true;
        }

        // ---------------- Search card representative HD probe (max 2 lines/card: max-tier + unlabeled, unified 24h scorebook) ----------------
        private class CardProbeEntry
        {
            public string Label { get; set; } = "";
            public double Mb { get; set; }
            public bool Real { get; set; }
            public bool Meta { get; set; }
            public long Ticks { get; set; }
        }

        private class CardTargetMeta
        {
            public List<string> AllKeys = new List<string>();
            public List<string> TopKeys = new List<string>(); // keys at max nominal tier
            public string DeclLabel = ""; // r48m: emby-only highest declared-dims tier (metadata-backed card badge)
            public long StartTicks;
            public long LastRequeueTicks;
            public int HoldTimerScheduled;
        }

        private static readonly ConcurrentDictionary<string, CardProbeEntry> _cardProbeCache = new ConcurrentDictionary<string, CardProbeEntry>(StringComparer.Ordinal);
        private static readonly ConcurrentDictionary<string, CardTargetMeta> _cardTargets = new ConcurrentDictionary<string, CardTargetMeta>(StringComparer.Ordinal);
        private static readonly ConcurrentDictionary<string, byte> _cardEmptyNotified = new ConcurrentDictionary<string, byte>(StringComparer.Ordinal);
        private static readonly ConcurrentQueue<UnifiedItem> _cardFetchQueue = new ConcurrentQueue<UnifiedItem>();
        private static readonly SemaphoreSlim _cardWake = new SemaphoreSlim(0);
        private static readonly ConcurrentDictionary<string, long> _cardQueuedAt = new ConcurrentDictionary<string, long>(StringComparer.Ordinal);
        private static readonly ConcurrentQueue<object> _pendingCardProbeUpdates = new ConcurrentQueue<object>();
        private static int _cardProbeWorkersStarted = 0;
        private static int _cardPushPending = 0;
        private const long CardFetchDedupTicks = 5L * 60 * 10000000; // 5 min per card detail-fetch dedup (labels themselves come from 24h scorebook)

        private static string CardItemKey(UnifiedItem it)
        {
            return ((it.SourceId ?? "") + "|" + (it.SiteKey ?? "") + "|" + (it.VodId ?? "")).Trim('|');
        }

        private static void EnsureCardProbeInfra()
        {
            EnsureProbeHubWired();
            // NOTE: search_card_probe.json legacy per-card label cache is intentionally NOT loaded anymore.
            // Card labels derive live from the single shared probe_cache.json scorebook via target LineKeys.
            if (Interlocked.CompareExchange(ref _cardProbeWorkersStarted, 1, 0) == 0)
            {
                for (int i = 0; i < 12; i++) _ = Task.Run(async () => { await CardFetchWorkerLoop(); });
            }
        }

        private static void EnqueueCardProbePush(string key, CardProbeEntry e)
        {
            if (string.IsNullOrEmpty(key) || e == null) return;
            _pendingCardProbeUpdates.Enqueue(new { key, label = e.Label ?? "", real = e.Real, mbps = Math.Round(e.Mb, 2), failed = !e.Real, meta = e.Meta });
            if (Interlocked.CompareExchange(ref _cardPushPending, 1, 0) != 0) return;
            _ = Task.Run(async () =>
            {
                await Task.Delay(250);
                Interlocked.Exchange(ref _cardPushPending, 0);
                var poster = PostToMainWeb;
                if (poster == null) return;
                var list = new List<object>();
                while (_pendingCardProbeUpdates.TryDequeue(out var item)) list.Add(item);
                if (list.Count > 0) { try { poster(new { type = "searchCardProbe", results = list }); } catch { } }
            });
        }

        // Aggregate card badge from unified LineKey scorebook. Anti-snip rule: while max-tier lines are still unresolved
        // (up to 6s grace), an unlabeled line measuring lower quality never preempts the card badge.
        private static void RecomputeAndPushCard(string cardKey)
        {
            if (string.IsNullOrEmpty(cardKey)) return;
            CardTargetMeta meta;
            if (!_cardTargets.TryGetValue(cardKey, out meta) || meta == null || meta.AllKeys.Count == 0) return;

            string bestAnyLbl = ""; double bestAnyMb = 0; int bestAnySc = 0;
            string bestTopLbl = ""; int bestTopSc = 0;
            foreach (var lk in meta.AllKeys)
            {
                string lbl; int sc; double mb; int w, h;
                if (QualityProbe.TryGetProbedDetail(lk, out lbl, out sc, out mb, out w, out h) && QualityProbe.IsStandardProbedLabel(lbl))
                {
                    if (sc > bestAnySc) { bestAnySc = sc; bestAnyLbl = lbl; bestAnyMb = mb; }
                    if (meta.TopKeys.Contains(lk) && sc > bestTopSc) { bestTopSc = sc; bestTopLbl = lbl; }
                }
            }

            // r48m: emby declared tier competes on the same score scale as probed results.
            string declLbl = meta.DeclLabel ?? "";
            int declSc = string.IsNullOrEmpty(declLbl) ? 0 : QualityProbe.QualityScoreOf(declLbl);
            bool declWins = declSc > bestAnySc;
            if (declWins) { bestAnySc = declSc; bestAnyLbl = declLbl; bestAnyMb = 0; }

            if (bestAnySc == 0)
            {
                bool anyPending = meta.AllKeys.Any(k => QualityProbe.ProbeHub.IsInFlightOrPending(k) || (!QualityProbe.IsProbed(k, out _, out _, out _) && !QualityProbe.ProbeHub.IsFailedRecently(k)));
                if (!anyPending && meta.AllKeys.Any(k => QualityProbe.ProbeHub.IsFailedRecently(k)) && _cardEmptyNotified.TryAdd(cardKey, 1))
                {
                    EnqueueCardProbePush(cardKey, new CardProbeEntry { Label = "", Mb = 0, Real = false, Ticks = DateTime.UtcNow.Ticks });
                }
                return; // nothing real measured yet: never paint a card badge
            }

            if (!declWins && bestTopSc == 0 && meta.TopKeys.Count > 0)
            {
                bool topUnresolved = meta.TopKeys.Any(k => !QualityProbe.ProbeHub.IsFailedRecently(k) &&
                    (!QualityProbe.IsProbed(k, out _, out _, out _) || QualityProbe.ProbeHub.IsInFlightOrPending(k)));
                long elapsedMs = (DateTime.UtcNow.Ticks - meta.StartTicks) / TimeSpan.TicksPerMillisecond;
                if (topUnresolved && elapsedMs < 3000)
                {
                    // Hold lower-tier unlabeled result; schedule one timed re-check at the 6s mark.
                    if (Interlocked.CompareExchange(ref meta.HoldTimerScheduled, 1, 0) == 0)
                    {
                        int waitMs = (int)Math.Max(300, 3200 - elapsedMs);
                        _ = Task.Run(async () =>
                        {
                            try { await Task.Delay(waitMs); } catch { }
                            Interlocked.Exchange(ref meta.HoldTimerScheduled, 0);
                            RecomputeAndPushCard(cardKey);
                        });
                    }
                    return;
                }
            }

            var entry = new CardProbeEntry { Label = bestAnyLbl, Mb = bestAnyMb, Real = true, Meta = declWins, Ticks = DateTime.UtcNow.Ticks };
            _cardProbeCache[cardKey] = entry;
            EnqueueCardProbePush(cardKey, entry);
        }

        private static void HandleSearchCardProbeResult(QualityProbe.ProbeHubResult r)
        {
            RecomputeAndPushCard(r.SearchCardKey);
            if (r.Failed || r.SpeedOnlyUpdate || r.Mbps > 0.01) NotifyCardSettledIfIdle(r.SearchCardKey);
        }

        // r18: terminal receipt for a search card when NONE of its representative lines produced a real label
        // and none is still pending/in-flight. Fires once per cardKey so frontend can drop "测中" and finish settle.
        private static void NotifyCardSettledIfIdle(string cardKey)
        {
            if (string.IsNullOrEmpty(cardKey)) return;
            CardTargetMeta meta;
            _cardTargets.TryGetValue(cardKey, out meta);
            bool hasReal = false, anyPending = false;
            if (meta != null && meta.AllKeys != null)
            {
                foreach (var lk in meta.AllKeys)
                {
                    string lbl; int sc; double mb;
                    if (QualityProbe.TryGetProbedDetail(lk, out lbl, out sc, out mb, out _, out _) && QualityProbe.IsStandardProbedLabel(lbl)) hasReal = true;
                    if (QualityProbe.ProbeHub.IsInFlightOrPending(lk)) anyPending = true;
                }
            }
            if (hasReal || anyPending) return;
            if (_cardEmptyNotified.TryAdd(cardKey, 1))
                EnqueueCardProbePush(cardKey, new CardProbeEntry { Label = "", Mb = 0, Real = false, Ticks = DateTime.UtcNow.Ticks });
        }

        public static string SelfTestCardSettleReceipt()
        {
            string ck = "__selftest_card_receipt_" + Guid.NewGuid().ToString("N");
            _cardTargets[ck] = new CardTargetMeta { StartTicks = DateTime.UtcNow.Ticks, LastRequeueTicks = DateTime.UtcNow.Ticks };
            _cardTargets[ck].AllKeys.Add("selftest_nonexistent_linekey_" + ck);
            while (_pendingCardProbeUpdates.TryDequeue(out _)) { }
            NotifyCardSettledIfIdle(ck);
            int c1 = 0;
            var tmp = new List<object>();
            while (_pendingCardProbeUpdates.TryDequeue(out var x)) { tmp.Add(x); var kp = x.GetType().GetProperty("key"); var rp2 = x.GetType().GetProperty("real"); if (kp != null && (string)kp.GetValue(x) == ck && rp2 != null && !(bool)rp2.GetValue(x)) c1++; }
            NotifyCardSettledIfIdle(ck);
            int c2 = 0;
            while (_pendingCardProbeUpdates.TryDequeue(out var x2)) { var kp = x2.GetType().GetProperty("key"); if (kp != null && (string)kp.GetValue(x2) == ck) c2++; }
            _cardTargets.TryRemove(ck, out _); _cardEmptyNotified.TryRemove(ck, out _); _cardProbeCache.TryRemove(ck, out _);
            return c1 + "/" + c2;
        }

        public static void ClearSearchCardProbes()
        {
            while (_cardFetchQueue.TryDequeue(out _)) { }
            foreach (var kv in _cardQueuedAt) _cardQueuedAt.TryRemove(kv.Key, out _);
            // Prune stale (>2h) and overflow target metadata so dictionary never grows unbounded.
            long pruneBefore = DateTime.UtcNow.Ticks - 2L * 3600L * 10000000L;
            foreach (var kv in _cardTargets)
            {
                if (kv.Value != null && kv.Value.StartTicks < pruneBefore) _cardTargets.TryRemove(kv.Key, out _);
            }
            if (_cardTargets.Count > 600)
            {
                foreach (var kv in _cardTargets.OrderBy(x => x.Value != null ? x.Value.StartTicks : 0L).Take(_cardTargets.Count - 600).ToList())
                    _cardTargets.TryRemove(kv.Key, out _);
            }
            // Scorebook results in probe_cache.json are preserved; nothing measured is lost.
        }

        public static int SubmitSearchCardProbes(List<UnifiedItem> items)
        {
            if (items == null || items.Count == 0) return 0;
            EnsureCardProbeInfra();
            int accepted = 0;
            long now = DateTime.UtcNow.Ticks;
            foreach (var it in items)
            {
                if (it == null || it.FuzzyMatch || string.IsNullOrEmpty(it.VodId) || string.IsNullOrEmpty(it.SourceId)) continue;
                string key = CardItemKey(it);
                if (key.Length < 5) continue;

                // Known target lines -> fast scorebook path; re-pick fresh representatives when targets are >24h old
                // or all reps failed/returned nothing and 5 min retry cooldown has elapsed.
                if (_cardTargets.TryGetValue(key, out var exMeta) && exMeta != null)
                {
                    long ageTicks = now - exMeta.StartTicks;
                    long lastRq = exMeta.LastRequeueTicks != 0 ? exMeta.LastRequeueTicks : exMeta.StartTicks;
                    bool stale24h = ageTicks >= 24L * 3600L * 10000000L;
                    bool hasRealRep = exMeta.AllKeys.Any(k => QualityProbe.TryGetProbedDetail(k, out string rl, out _, out _, out _, out _) && QualityProbe.IsStandardProbedLabel(rl));
                    bool anyRepActive = exMeta.AllKeys.Any(k => QualityProbe.ProbeHub.IsInFlightOrPending(k));
                    bool failedRetryDue = !hasRealRep && !anyRepActive && (now - lastRq) >= CardFetchDedupTicks;
                    bool dedupBlocked = _cardQueuedAt.TryGetValue(key, out long oldQt) && (now - oldQt) < CardFetchDedupTicks;
                    if ((!stale24h && !failedRetryDue) || dedupBlocked)
                    {
                        RecomputeAndPushCard(key);
                        continue;
                    }
                    _cardTargets.TryRemove(key, out _);
                    _cardEmptyNotified.TryRemove(key, out _);
                }
                if (_cardQueuedAt.TryGetValue(key, out long qt) && now - qt < CardFetchDedupTicks) continue;
                _cardQueuedAt[key] = now;
                _cardFetchQueue.Enqueue(it);
                try { _cardWake.Release(); } catch { }
                accepted++;
                if (accepted >= 24) break;
            }
            return accepted;
        }

        private static async Task CardFetchWorkerLoop()
        {
            while (true)
            {
                try
                {
                    await _cardWake.WaitAsync();
                    while (QualityProbe.ProbeHub.PauseByPlayback) await Task.Delay(400);
                    UnifiedItem it;
                    if (!_cardFetchQueue.TryDequeue(out it) || it == null) continue;
                    string cardKey = CardItemKey(it);
                    await FetchAndSubmitCardRepresentativeAsync(it, cardKey);
                    await Task.Delay(50);
                }
                catch { await Task.Delay(500); }
            }
        }

        private static async Task FetchAndSubmitCardRepresentativeAsync(UnifiedItem it, string cardKey)
        {
            try
            {
                SourceConfig src = null;
                foreach (var s in EnabledSources()) if (s.Id == it.SourceId) { src = s; break; }
                if (src == null || !src.On) return;
                VodDetail vd = null;
                CatSite cs = null; JsonCmsSite js = null; CatHost ch = null;
                try
                {
                    if (src.Kind == "cat")
                    {
                        ch = CatManager.ForSource(src);
                        await ch.EnsureStartedAsync(src.Url).WaitAsync(TimeSpan.FromSeconds(8));
                        cs = ch.Sites.FirstOrDefault(x => x.Key == it.SiteKey);
                        if (cs == null) return;
                        vd = await WithTimeout(ch.DetailSiteAsync(cs, it.VodId, 5500, CancellationToken.None), 6000, (VodDetail)null, CancellationToken.None);
                    }
                    else if (src.Kind == "json")
                    {
                        var jss = await WithTimeout(Json.GetSitesForConfig(src), 4000, new List<JsonCmsSite>(), CancellationToken.None);
                        js = jss.FirstOrDefault(x => x.Key == it.SiteKey);
                        if (js == null) return;
                        vd = await WithTimeout(Json.DetailAsync(js, it.VodId), 6000, (VodDetail)null, CancellationToken.None);
                    }
                    else if (src.Kind == "emby")
                    {
                        vd = await WithTimeout(Emby.DetailAsync(src, it.VodId), 6000, (VodDetail)null, CancellationToken.None);
                    }
                }
                catch { return; }
                if (QualityProbe.ProbeHub.PauseByPlayback) return;
                if (vd == null || vd.Lines == null || vd.Lines.Count == 0) return;
                string grp = src.Kind == "emby" ? "netfree" : it.SiteGroup;
                if (string.IsNullOrEmpty(grp)) grp = "netfree";
                var keep = KeepPlayableLines(vd.Lines, grp, src.Kind, it.Title)
                    .Where(l => l != null && l.Eps != null && l.Eps.Count > 0).ToList();
                if (keep.Count == 0) return;

                var ranked = keep
                    .Select(l => new { l, nom = QualityProbe.InferNominalQuality(l.Flag, l.Name, l.Eps) })
                    .ToList();
                // r41/r48e: two representative lines per search card — wave 1 = the highest nominal tier
                // (4K first), wave 2 = a 免登 (login-free) line, skipped when the top pick is itself login-free.
                // No labeled line at all -> probe the longest unlabeled line as the sole representative.
                var labeledPick = ranked.Where(x => QualityProbe.ProbeTierScore(x.nom.label) > 0)
                    .OrderByDescending(x => QualityProbe.ProbeTierScore(x.nom.label))
                    .ThenByDescending(x => x.l.Eps.Count)
                    .FirstOrDefault();
                var pick = labeledPick != null
                    ? (l: labeledPick.l, nom: labeledPick.nom, isTop: true)
                    : (l: ranked.OrderByDescending(x => x.l.Eps.Count).First().l, nom: ranked.OrderByDescending(x => x.l.Eps.Count).First().nom, isTop: false);
                var freePick = (labeledPick == null || (!pick.l.IsFree && !QualityProbe.IsFreeFlagLine(pick.l.Flag, pick.l.IsFree)))
                    ? ranked
                        .Where(x => x.l != null && (x.l.IsFree || QualityProbe.IsFreeFlagLine(x.l.Flag, x.l.IsFree)) && !ReferenceEquals(x.l, pick.l))
                        .OrderByDescending(x => QualityProbe.ProbeTierScore(x.nom.label))
                        .ThenByDescending(x => x.l.Eps.Count)
                        .FirstOrDefault()
                    : null;

                var meta = new CardTargetMeta { StartTicks = DateTime.UtcNow.Ticks, LastRequeueTicks = DateTime.UtcNow.Ticks };
                string pickKey = QualityProbe.LineKey(src.Id, pick.l.Flag, pick.l.Eps);
                meta.AllKeys.Add(pickKey);
                if (pick.isTop) meta.TopKeys.Add(pickKey);
                string freeKey = null;
                if (freePick != null)
                {
                    freeKey = QualityProbe.LineKey(src.Id, freePick.l.Flag, freePick.l.Eps);
                    meta.AllKeys.Add(freeKey);
                }
                // r48m: emby lines carry the site's own declared per-file dimensions in their name tag (width+height
                // mapped); the highest declared tier is metadata-backed truth for this card — badge it without waiting
                // for probes. CMS sources keep probe-only badges (their text labels are unreliable).
                if (src.Kind == "emby")
                {
                    foreach (var x in ranked)
                    {
                        if (QualityProbe.QualityScoreOf(x.nom.label) > QualityProbe.QualityScoreOf(meta.DeclLabel))
                            meta.DeclLabel = x.nom.label;
                    }
                }
                _cardTargets[cardKey] = meta;
                _cardEmptyNotified.TryRemove(cardKey, out _);

                var jobs = new List<QualityProbe.ProbeHubItem>();
                if (!QualityProbe.IsProbed(pickKey, out _, out _, out _))
                {
                    jobs.Add(new QualityProbe.ProbeHubItem
                    {
                        LineKey = pickKey, LineUid = "", SessionId = "", SearchCardKey = cardKey, CandidateId = "search",
                        Priority = 2600, NomLabel = pick.nom.label, NomScore = pick.nom.score, IsFree = pick.l.IsFree || src.Kind == "emby",
                        Src = src, CatHost = ch, Cat = cs, JsonSite = js, Line = pick.l
                    });
                }
                if (freeKey != null && !QualityProbe.IsProbed(freeKey, out _, out _, out _))
                {
                    jobs.Add(new QualityProbe.ProbeHubItem
                    {
                        LineKey = freeKey, LineUid = "", SessionId = "", SearchCardKey = cardKey, CandidateId = "search",
                        Priority = 2550, NomLabel = freePick.nom.label, NomScore = freePick.nom.score, IsFree = true,
                        Src = src, CatHost = ch, Cat = cs, JsonSite = js, Line = freePick.l
                    });
                }
                if (jobs.Count > 0) QualityProbe.ProbeHub.Submit(jobs, false);
                RecomputeAndPushCard(cardKey);
            }
            finally
            {
                try { NotifyCardSettledIfIdle(cardKey); } catch { }
            }
        }

            // ---------------- 24h disk-persisted global search cache (instant first paint + background live refresh) ----------------
        private class SearchDiskCacheEntry
        {
            public string Key { get; set; } = "";
            public string Query { get; set; } = "";
            public List<string> SourceIds { get; set; } = new List<string>();
            public long SavedUtcTicks { get; set; }
            public int TotalSites { get; set; }
            public int OkSites { get; set; } // r53: 缓存那一刻正常响应的站点数，用来判断这份快照是否残缺
            public List<UnifiedItem> Items { get; set; } = new List<UnifiedItem>();
        }
        private class SearchDiskCacheFile
        {
            public List<SearchDiskCacheEntry> Entries { get; set; } = new List<SearchDiskCacheEntry>();
        }

        private static readonly object _searchCacheFileLock = new object();
        private static readonly Dictionary<string, SearchDiskCacheEntry> _searchCacheMap = new Dictionary<string, SearchDiskCacheEntry>(StringComparer.Ordinal);
        private static int _searchCacheLoadedFlag = 0;
        private const long SearchCache24hTicks = 24L * 3600L * 10000000L;
        public const long SearchCache24hTicksForTest = SearchCache24hTicks;

        public static string BuildSearchCacheKey(string wd, IEnumerable<string> sourceIds, bool blockNetdisk)
        {
            string q = (wd ?? "").Trim().ToLowerInvariant();
            var ids = (sourceIds ?? Enumerable.Empty<string>()).Where(x => !string.IsNullOrWhiteSpace(x)).Distinct(StringComparer.Ordinal).OrderBy(x => x, StringComparer.Ordinal);
            return q + "|" + (blockNetdisk ? "nb1" : "nb0") + "|" + string.Join(",", ids);
        }

        public static bool IsSearchCacheFresh(long savedUtcTicks, long nowUtcTicks)
        {
            if (savedUtcTicks <= 0) return false;
            long age = nowUtcTicks - savedUtcTicks;
            return age >= 0 && age <= SearchCache24hTicks;
        }

        // r53: 缓存那次有一半以上站点没响应（或老版本缓存没记这项，OkSites=0）就算残缺快照——
        // 先把缓存亮出来，但照旧自动重搜一遍，不把残缺结果钉 24 小时。站点很少时不做此判断。
        public static bool IsWeakSearchSnapshot(int okSites, int totalSites) => totalSites >= 4 && okSites * 2 < totalSites;

        private static string SearchCacheFilePath => System.IO.Path.Combine(Storage.DataDir, "search_cache_24h.json");

        private static void EnsureSearchCacheLoadedLocked()
        {
            if (Interlocked.CompareExchange(ref _searchCacheLoadedFlag, 1, 0) == 1) return;
            try
            {
                if (System.IO.File.Exists(SearchCacheFilePath))
                {
                    var obj = JsonSerializer.Deserialize<SearchDiskCacheFile>(System.IO.File.ReadAllText(SearchCacheFilePath), new JsonSerializerOptions { PropertyNameCaseInsensitive = true });
                    if (obj != null && obj.Entries != null)
                    {
                        long nowT = DateTime.UtcNow.Ticks;
                        foreach (var e in obj.Entries)
                            if (e != null && !string.IsNullOrEmpty(e.Key) && IsSearchCacheFresh(e.SavedUtcTicks, nowT))
                                _searchCacheMap[e.Key] = e;
                    }
                }
            }
            catch (Exception ex) { Storage.Log("Search 24h cache load err: " + ex.Message); }
        }

        private static void PersistSearchCacheLocked()
        {
            long nowT = DateTime.UtcNow.Ticks;
            var fresh = _searchCacheMap.Values.Where(e => e != null && IsSearchCacheFresh(e.SavedUtcTicks, nowT))
                .OrderByDescending(e => e.SavedUtcTicks).Take(60).ToList();
            _searchCacheMap.Clear();
            foreach (var e in fresh) _searchCacheMap[e.Key] = e;
            var json = JsonSerializer.Serialize(new SearchDiskCacheFile { Entries = fresh });
            Storage.WriteCacheFileAtomic(SearchCacheFilePath, json);
        }

        private static void SaveSearchDiskCacheEntry(string key, string wd, List<string> scopeIds, int totalSites, int okSites, List<UnifiedItem> items)
        {
            if (string.IsNullOrEmpty(key) || items == null || items.Count == 0) return;
            var clean = items.Where(x => x != null && !string.IsNullOrEmpty(x.VodId)).Take(600).ToList();
            if (clean.Count == 0) return;
            lock (_searchCacheFileLock)
            {
                EnsureSearchCacheLoadedLocked();
                _searchCacheMap[key] = new SearchDiskCacheEntry
                {
                    Key = key, Query = wd, SourceIds = scopeIds ?? new List<string>(),
                    SavedUtcTicks = DateTime.UtcNow.Ticks, TotalSites = totalSites, OkSites = Math.Max(0, Math.Min(okSites, totalSites)), Items = clean
                };
                PersistSearchCacheLocked();
            }
        }

        public static object GetSearchCacheForQuery(string wd, List<string> srcIds)
        {
            string normQ = (wd ?? "").Trim();
            if (normQ.Length == 0) return new { ok = true, hit = false, items = new List<UnifiedItem>() };
            var scope = EnabledSources();
            if (srcIds != null) scope = scope.Where(s => srcIds.Contains(s.Id)).ToList();
            bool blockNetdisk = Storage.Settings != null && Storage.Settings.BlockLoginNetdisk;
            string key = BuildSearchCacheKey(normQ, scope.Select(s => s.Id), blockNetdisk);
            lock (_searchCacheFileLock)
            {
                EnsureSearchCacheLoadedLocked();
                if (_searchCacheMap.TryGetValue(key, out var e) && e != null && IsSearchCacheFresh(e.SavedUtcTicks, DateTime.UtcNow.Ticks))
                {
                    int mins = Math.Max(0, (int)((DateTime.UtcNow.Ticks - e.SavedUtcTicks) / TimeSpan.TicksPerMinute));
                    // r53: 命中率靠这行看——只记数字，不记片名
                    Storage.Log($"Search cache hit age={mins}min sites={e.OkSites}/{e.TotalSites} items={e.Items.Count} weak={IsWeakSearchSnapshot(e.OkSites, e.TotalSites)}");
                    return new { ok = true, hit = true, ageMinutes = mins, totalSites = e.TotalSites, okSites = e.OkSites, weak = IsWeakSearchSnapshot(e.OkSites, e.TotalSites), items = e.Items };
                }
            }
            return new { ok = true, hit = false, items = new List<UnifiedItem>() };
        }

        public static List<string> GetSearchHistory()
        {
            lock (Storage.ModelLock)
            {
                return (Storage.Settings.SearchHistory ?? new List<string>()).Where(x => !string.IsNullOrWhiteSpace(x)).Take(30).ToList();
            }
        }

        public static List<string> SaveSearchHistory(List<string> list)
        {
            lock (Storage.ModelLock)
            {
                var clean = new List<string>();
                foreach (var s in list ?? new List<string>())
                {
                    string t = (s ?? "").Trim();
                    if (t.Length == 0) continue;
                    if (t.Length > 40) t = t.Substring(0, 40);
                    if (!clean.Contains(t, StringComparer.OrdinalIgnoreCase)) clean.Add(t);
                    if (clean.Count >= 30) break;
                }
                Storage.Settings.SearchHistory = clean;
                Storage.SaveSettings();
                return clean.ToList();
            }
        }

        private static bool IsMovieCandidate(DetailCandidate c)
        {
            if (c == null) return false;
            bool hasMulti = c.Lines != null && c.Lines.Any(l => l != null && l.Eps != null && l.Eps.Count > 1);
            if (hasMulti) return false;
            if (c.ItemKind == "movie") return true;
            return c.Lines != null && c.Lines.Count > 0 && c.Lines[0].Eps != null && c.Lines[0].Eps.Count == 1 && c.Lines[0].Eps[0].Number == "正片";
        }

        private static int BestLineIdxForCandidate(DetailCandidate c, int globalMaxEp = 0)
        {
            if (c == null || c.Lines == null || c.Lines.Count == 0) return 0;
            bool full; int score;
            return QualityProbe.PickBestLineIndex(c.Lines, c.TotalHint, IsMovieCandidate(c), globalMaxEp, out full, out score);
        }

        private static object BuildLineLiteView(CandLineView l, bool withEps, int epCons)
        {
            object eps = null;
            if (withEps && l.Eps != null) eps = l.Eps.Select(e => new { name = e.Name, number = e.Number }).ToList();
            string pstate = l.ProbeState ?? "nominal";
            if ((pstate == "nominal" || pstate == "probing") && !string.IsNullOrEmpty(l.ProbeKey) && QualityProbe.ProbeHub.IsInFlightOrPending(l.ProbeKey))
                pstate = "probing";
            return new
            {
                lineUid = l.LineUid,
                flag = l.Flag,
                name = l.Name,
                isFree = l.IsFree,
                epCount = (epCons > 0 ? QualityProbe.ClampEpToConsensus((l.EpCount > 0 ? l.EpCount : (l.Eps != null ? l.Eps.Count : 0)), epCons) : (l.EpCount > 0 ? l.EpCount : (l.Eps != null ? l.Eps.Count : 0))),
                quality = l.Quality ?? "",
                nominalQuality = l.NominalQuality ?? "",
                qualityReal = l.QualityReal,
                probeState = pstate,
                realWidth = l.RealWidth,
                realHeight = l.RealHeight,
                speedMbps = Math.Round(l.SpeedMbps, 2),
                eps = eps
            };
        }

        private static object BuildCandidateLiteView(DetailCandidate c, int epCons)
        {
            int bi = BestLineIdxForCandidate(c);
            string buid = (c.Lines != null && bi >= 0 && bi < c.Lines.Count) ? c.Lines[bi].LineUid : "";
            return new
            {
                id = c.Id,
                sourceId = c.SourceId,
                sourceKind = c.SourceKind,
                sourceName = c.SourceName,
                siteKey = c.SiteKey,
                siteName = c.SiteName,
                group = c.Group,
                groupLabel = c.GroupLabel,
                vodId = c.VodId,
                poster = c.Poster,
                intro = c.Intro,
                actor = c.Actor,
                remarks = c.Remarks,
                bestLineIdx = bi,
                bestLineUid = buid,
                lines = c.Lines.Select((l, li) => BuildLineLiteView(l, li == 0, epCons)).ToList()
            };
        }

        /// <summary>
        /// Delta view for streaming partial pushes: only candidates not yet in sentIds are sent in `added`;
        /// `candOrder` carries authoritative id order (so reorder / dedup / clk0 replacement stay identical to C#).
        /// sentIds is mutated under s.SyncRoot. Caller invokes this serially.
        /// </summary>
        public static object BuildDeltaView(DetailSession s, HashSet<string> sentIds, bool isDone)
        {
            List<object> added;
            List<string> candOrder;
            string sid, defId, msg, title;
            int defL, defE;
            double resS;
            object itemCopy, histObj = null;
            bool isFav;

            lock (s.SyncRoot)
            {
                SortSessionCandidatesAndLines(s);
                var liveList = s.Candidates;
                int epConsDelta = QualityProbe.ConsensusEpCountBySite(liveList.Where(c2 => c2 != null && c2.Lines != null).Select(c2 => c2.Lines.Where(l2 => l2 != null).Select(l2 => l2.EpCount)));
                added = new List<object>();
                candOrder = new List<string>(liveList.Count);
                foreach (var c in liveList)
                {
                    candOrder.Add(c.Id);
                    if (!sentIds.Contains(c.Id))
                    {
                        added.Add(BuildCandidateLiteView(c, epConsDelta));
                        sentIds.Add(c.Id);
                    }
                }
                sentIds.IntersectWith(candOrder);

                sid = s.SessionId;
                defId = s.DefaultCandidateId;
                defL = s.DefaultLineIdx;
                defE = s.DefaultEpIndex;
                resS = s.ResumeSec;
                msg = s.Message;
                title = s.Item != null ? s.Item.Title : "";
                itemCopy = s.Item != null ? CloneItem(s.Item) : new UnifiedItem();
                isFav = Storage.Favs.Exists(f => f.Title == title);
            }
            HistoryItem hItem = null;
            lock (Storage.ModelLock)
            {
                hItem = Storage.History.FirstOrDefault(h => h.Title == title);
            }
            if (hItem != null)
                histObj = new { epIndex = hItem.EpIndex, epLabel = hItem.EpLabel, sec = hItem.Sec, lineFlag = hItem.LineFlag, siteName = hItem.SiteName, sourceId = hItem.SourceId, siteKey = hItem.SiteKey };

            return new
            {
                ok = true,
                partialDelta = true,
                sessionId = sid,
                item = itemCopy,
                added = added,
                candOrder = candOrder,
                defaultCandidateId = defId,
                defaultLineIdx = defL,
                defaultEpIndex = defE,
                resumeSec = resS,
                message = msg,
                isFav = isFav,
                history = histObj
            };
        }

        /// <summary>Fast in-memory lookup for lazy line episode labels ({name, number} only, no PlayId). Lookup is by LineUid first so lines NEVER cross.</summary>
        public static object GetLineEpsLite(string sessionId, string candId, string lineFlag, int lineIdx = -1, string lineUid = null)
        {
            if (string.IsNullOrEmpty(sessionId) || !_sessions.TryGetValue(sessionId, out var s))
                return new { ok = false, epCount = 0, eps = new List<object>() };
            RawLine line = null;
            CandLineView lView = null;
            if (!string.IsNullOrEmpty(lineUid) && s.LinesByUid.TryGetValue(lineUid, out var pair))
            {
                line = pair.Key; lView = pair.Value;
            }
            if (line == null)
            {
                var cand = s.Candidates.FirstOrDefault(c => c.Id == candId) ?? s.Candidates.FirstOrDefault(c => c.Id == s.DefaultCandidateId) ?? s.Candidates.FirstOrDefault();
                if (cand == null) return new { ok = false, epCount = 0, eps = new List<object>() };
                if (lineIdx >= 0 && lineIdx < cand.Lines.Count)
                {
                    var v = cand.Lines[lineIdx];
                    if (s.LinesByUid.TryGetValue(v.LineUid, out var p2)) { line = p2.Key; lView = p2.Value; }
                }
                if (line == null) lView = cand.Lines.FirstOrDefault(x => x.Flag == lineFlag || x.Name == lineFlag);
                if (line == null && lView != null && s.LinesByUid.TryGetValue(lView.LineUid, out var p3)) { line = p3.Key; lView = p3.Value; }
            }
            if (line == null || line.Eps == null)
                return new { ok = false, epCount = 0, eps = new List<object>() };
            return new
            {
                ok = true,
                sessionId = sessionId,
                lineUid = lView != null ? lView.LineUid : lineUid,
                candId = candId,
                flag = line.Flag,
                epCount = line.Eps.Count,
                eps = line.Eps.Select(e => new { name = e.Name, number = e.Number }).ToList()
            };
        }

        /// <summary>Benchmark helper used by selftest AFTER timing run completes: exact legacy full-candidate push envelope JSON.</summary>
        /// <summary>Benchmark helper: delta envelope JSON over a fixed candidate snapshot (replays exact wire format).</summary>
        // ---------------- Playback resolution ----------------
        private static string MakeEpLabel(RawEp ep, int epIdx, bool isMovie)
        {
            if (isMovie) return "正片";
            string num = string.IsNullOrWhiteSpace(ep.Number) ? (epIdx + 1).ToString() : ep.Number.Trim();
            if (num.StartsWith("第") || num.Contains("集")) return num;
            if (ReMakeEpNum.IsMatch(num)) return "第" + num + "集";
            return string.IsNullOrEmpty(ep.Name) ? num : ep.Name;
        }

        public static (DetailSession session, DetailCandidate cand) GetSessionCandidate(string sessionId, string candId)
        {
            if (string.IsNullOrEmpty(sessionId) || !_sessions.TryGetValue(sessionId, out var s)) return (null, null);
            var cand = s.Candidates.FirstOrDefault(c => c.Id == candId) ?? s.Candidates.FirstOrDefault(c => c.Id == s.DefaultCandidateId) ?? s.Candidates.FirstOrDefault();
            return (s, cand);
        }

        public static async Task<PlayInfo> ResolveEpisodeAsync(string sessionId, string candId, string lineFlag, int epIndex, double seekToSec, int lineIdx = -1, string lineUid = null)
        {
            if (!_sessions.TryGetValue(sessionId, out var s)) throw new Exception("详情会话已过期，请返回重新进入详情页");
            var cand = s.Candidates.FirstOrDefault(c => c.Id == candId) ?? s.Candidates.FirstOrDefault();
            if (cand == null) throw new Exception("当前详情没有可用线路");

            RawLine line = null;
            CandLineView lView = null;
            if (!string.IsNullOrEmpty(lineUid) && s.LinesByUid.TryGetValue(lineUid, out var pair)) { line = pair.Key; lView = pair.Value; }
            if (line == null)
            {
                if (lineIdx >= 0 && lineIdx < cand.Lines.Count)
                {
                    var v = cand.Lines[lineIdx];
                    if (s.LinesByUid.TryGetValue(v.LineUid, out var p2)) { line = p2.Key; lView = p2.Value; }
                }
                if (line == null)
                {
                    lView = cand.Lines.FirstOrDefault(x => x.Flag == lineFlag || x.Name == lineFlag);
                    if (lView != null && s.LinesByUid.TryGetValue(lView.LineUid, out var p3)) { line = p3.Key; lView = p3.Value; }
                }
            }
            if (line == null || line.Eps == null || line.Eps.Count == 0) throw new Exception("当前线路没有分集");
            int idx = epIndex;
            if (idx < 0) idx = 0;
            if (idx >= line.Eps.Count) idx = line.Eps.Count - 1;
            var ep = line.Eps[idx];

            // Enforce netdisk block at resolve time too (toggle may have been switched while detail was open)
            if (cand.SourceKind != "emby" && Storage.Settings != null && Storage.Settings.BlockLoginNetdisk && AppRules.IsLoginNetdiskFlag(line.Flag))
                throw new Exception("该线路属于需登录网盘，已被「屏蔽需登录网盘」开关拦截；请换用免登或在线线路");

            ResolvedPlay rp = null;
            // r58: reuse the probe's fresh resolve when it exists for the SAME episode — play skips a whole
            // cat-site resolve (up to 12~30s) when a probe ran on this line seconds ago.
            string prKey = lView != null ? lView.ProbeKey : "";
            bool playResolveReused = QualityProbe.ProbeHub.TryGetFreshPlayResolve(prKey, ep.PlayId, out var cachedRp);
            if (playResolveReused)
            {
                rp = cachedRp;
                Storage.Log("Play resolve cache hit key=" + prKey);
            }
            if (rp == null)
            {
                if (cand.SourceKind == "cat")
                {
                    if (!s.Targets.TryGetValue(cand.Id, out var tg) || tg.Item1 == null || tg.Item3 == null) throw new Exception("猫源站点句柄失效");
                    var ch = CatManager.ForSource(tg.Item3);
                    rp = await ch.PlaySiteAsync(tg.Item1, line.Flag, ep.PlayId, 30000, string.IsNullOrEmpty(cand.VodId) ? s.Item.VodId : cand.VodId);
                }
                else if (cand.SourceKind == "json")
                {
                    if (!s.Targets.TryGetValue(cand.Id, out var tg) || tg.Item2 == null) throw new Exception("JSON 源站点句柄失效");
                    rp = await Json.PlayAsync(tg.Item2, line.Flag, ep.PlayId);
                }
                else
                {
                    var src = FindSource(cand.SourceId);
                    if (src == null) throw new Exception("找不到对应的 Emby 源配置");
                    rp = await Emby.PlayAsync(src, line.Flag, ep.PlayId);
                }
            }

            var skip = Storage.PeekSkip(s.Item.Title);
            bool isMovie = lView != null && lView.EpCount == 1 && (s.Item.Kind == "movie" || (lView.Eps != null && lView.Eps.Count > 0 && lView.Eps[0].Number == "正片"));

            Storage.Log($"ResolveEpisode cand={cand.SiteName} flag={line.Flag} ep={idx} rpDm={(string.IsNullOrEmpty(rp.DanmakuUrl) ? "NONE" : rp.DanmakuUrl.Substring(0, Math.Min(90, rp.DanmakuUrl.Length)))}");
            return new PlayInfo
            {
                Ok = true,
                Url = rp.Url,
                DanmakuUrl = rp.DanmakuUrl ?? "",
                Headers = rp.Headers,
                Subtitles = rp.Subtitles,
                EpIndex = idx,
                EpCount = line.Eps.Count,
                EpLabel = MakeEpLabel(ep, idx, isMovie),
                LineFlag = line.Flag,
                LineUid = lView != null ? lView.LineUid : lineUid ?? "",
                LineName = line.Name,
                CandId = cand.Id,
                RecordKey = s.Item.Title,
                Title = s.Item.Title,
                Pic = string.IsNullOrEmpty(s.Item.Poster) ? cand.Poster : s.Item.Poster,
                Kind = isMovie ? "movie" : "series",
                IsMovie = isMovie,
                SourceId = cand.SourceId,
                SiteKey = cand.SiteKey,
                SiteName = cand.SiteName,
                VodId = cand.VodId,
                SkipIntroSec = skip.IntroSec,
                SkipOutroSec = skip.OutroStartSec,
                AutoSkip = Storage.Settings.AutoSkip,
                DefaultSkipIn = Storage.Settings.DefaultSkipIn,
                DefaultSkipOut = Storage.Settings.DefaultSkipOut,
                ThumbPreview = Storage.Settings.ThumbPreview,
                Volume = Storage.Settings.Volume,
                StartSec = seekToSec
            };
        }

        // ---------------- Source management ----------------
        public static async Task<object> TestAndSaveSourceAsync(string kind, string editId, string name, string url, string host, string user, string pw, bool allowInsecureCert = false)
        {
            if (ShouldOmitSourceUrl(editId)) return new { ok = false, message = "内置源不可修改" };
            kind = (kind ?? "cat").Trim().ToLowerInvariant();
            url = (url ?? "").Trim();
            host = (host ?? "").Trim();
            user = (user ?? "").Trim();
            pw = pw ?? "";

            // r52: source list reads/writes here go through the model lock (never held across an await).
            SourceConfig existing;
            lock (Storage.ModelLock)
            {
                existing = string.IsNullOrEmpty(editId) ? null : FindSource(editId);
                if (existing != null && existing.Kind != kind) existing = null;
            }

            if (kind == "cat")
            {
                if (!url.StartsWith("http", StringComparison.OrdinalIgnoreCase))
                    return new { ok = false, message = "猫源地址要以 http:// 或 https:// 开头" };
                try
                {
                    using var cts = new CancellationTokenSource(12000);
                    if (url.EndsWith(".md5", StringComparison.OrdinalIgnoreCase))
                    {
                        string md5Txt = await HttpUtil.Shared.GetStringAsync(url, cts.Token);
                        if (!Regex.IsMatch(md5Txt, @"[0-9a-fA-F]{32}"))
                            return new { ok = false, message = "地址能连上，但返回的不是有效的 32 位 MD5 校验码" };
                    }
                    else
                    {
                        byte[] b = await HttpUtil.Shared.GetByteArrayAsync(url, cts.Token);
                        if (b.Length < 50000) return new { ok = false, message = "下载到的文件太小（" + b.Length + " 字节），不像猫源 index.js 包" };
                    }
                }
                catch (Exception ex)
                {
                    return new { ok = false, message = "连不上该地址：" + ex.Message };
                }

                lock (Storage.ModelLock) { if (existing != null && !Storage.Settings.Sources.Contains(existing)) existing = null; }

                if (existing != null)
                {
                    bool urlChanged;
                    lock (Storage.ModelLock)
                    {
                        urlChanged = !string.Equals(existing.Url, url, StringComparison.OrdinalIgnoreCase);
                        existing.Name = string.IsNullOrEmpty(name) ? (existing.Name ?? "猫源") : name;
                        existing.Url = url;
                        if (urlChanged) existing.EnabledSites = null;
                    }
                    Storage.SaveSettings();
                    if (urlChanged)
                    {
                        _ = Task.Run(async () =>
                        {
                            try { await CatManager.RestartSourceAsync(existing); }
                            catch (Exception ex) { Storage.Log("Restart cat source failed: " + ex.Message); }
                        });
                    }
                    return new { ok = true, message = urlChanged ? "✓ 验证通过已保存；该猫源的新包正在后台独立重启生效" : "✓ 验证通过，已保存" };
                }
                else
                {
                    string nm = string.IsNullOrEmpty(name) ? "猫源" : name;
                    var ns = new SourceConfig { Id = "src_cat_" + DateTimeOffset.UtcNow.ToUnixTimeMilliseconds().ToString() + "_" + Guid.NewGuid().ToString("N").Substring(0, 4), Kind = "cat", Name = nm, Url = url, On = true };
                    lock (Storage.ModelLock) Storage.Settings.Sources.Add(ns);
                    Storage.SaveSettings();
                    _ = Task.Run(async () =>
                    {
                        try { await CatManager.EnsureStartedAsync(ns); }
                        catch (Exception ex) { Storage.Log("Start new cat source failed: " + ex.Message); }
                    });
                    return new { ok = true, message = "✓ 猫源验证通过，已添加并独立启动（不影响其它猫源）" };
                }
            }
            else if (kind == "json")
            {
                if (!url.StartsWith("http", StringComparison.OrdinalIgnoreCase))
                    return new { ok = false, message = "JSON 地址要以 http:// 或 https:// 开头" };
                var r = await Json.TestConfigAsync(url);
                if (!r.ok) return new { ok = false, message = r.message };

                lock (Storage.ModelLock) { if (existing != null && !Storage.Settings.Sources.Contains(existing)) existing = null; }
                if (existing != null)
                {
                    lock (Storage.ModelLock)
                    {
                        existing.Name = string.IsNullOrEmpty(name) ? existing.Name : name;
                        existing.Url = url;
                        existing.EnabledSites = null;
                    }
                    Storage.SaveSettings();
                    return new { ok = true, message = r.message };
                }
                string nm = string.IsNullOrEmpty(name) ? "JSON 源" : name;
                var js = new SourceConfig { Id = "src_json_" + DateTimeOffset.UtcNow.ToUnixTimeSeconds(), Kind = "json", Name = nm, Url = url, On = true };
                lock (Storage.ModelLock) Storage.Settings.Sources.Add(js);
                Storage.SaveSettings();
                return new { ok = true, message = r.message };
            }
            else
            {
                if (!host.StartsWith("http", StringComparison.OrdinalIgnoreCase))
                    return new { ok = false, message = "服务器地址要以 http:// 或 https:// 开头（例如 https://example.com:8096）" };

                string effectivePw = pw;
                if (existing != null && string.IsNullOrEmpty(pw) && existing.Host == host.TrimEnd('/'))
                    effectivePw = existing.Pw;

                var tmp = new SourceConfig
                {
                    Id = existing != null ? existing.Id : ("src_emby_" + DateTimeOffset.UtcNow.ToUnixTimeSeconds()),
                    Kind = "emby",
                    Name = string.IsNullOrEmpty(name) ? "Emby" : name,
                    Host = host,
                    User = user,
                    Pw = effectivePw,
                    AccessToken = existing != null && existing.User == user && string.IsNullOrEmpty(pw) ? existing.AccessToken : "",
                    EmbyUserId = existing != null && existing.User == user && string.IsNullOrEmpty(pw) ? existing.EmbyUserId : "",
                    ServerName = existing != null ? existing.ServerName : "",
                    On = existing != null ? existing.On : true,
                    AllowInsecureCert = allowInsecureCert
                };

                var res = await Emby.TestAndLoginAsync(tmp, !string.IsNullOrEmpty(pw) || tmp.AccessToken == "");
                if (!string.IsNullOrEmpty(user) || !string.IsNullOrEmpty(effectivePw))
                {
                    if (!res.hasToken) return new { ok = false, message = res.message };
                }
                else
                {
                    if (!res.ok) return new { ok = false, message = res.message };
                }

                lock (Storage.ModelLock)
                {
                    // deleted in another request while we were logging in? -> fall through and add it back as new
                    if (existing != null && !Storage.Settings.Sources.Contains(existing)) existing = null;
                    if (existing != null)
                    {
                        existing.Name = tmp.Name; existing.Host = tmp.Host.TrimEnd('/'); existing.User = user; existing.Pw = effectivePw;
                        existing.AccessToken = tmp.AccessToken; existing.EmbyUserId = tmp.EmbyUserId; existing.ServerName = tmp.ServerName;
                        existing.AllowInsecureCert = tmp.AllowInsecureCert;
                    }
                    else Storage.Settings.Sources.Add(tmp);
                }
                Storage.SaveSettings();
                return new { ok = true, message = res.message };
            }
        }

        // Settings -> per-source "Test" button: checks real reachability and (for Emby) keeps local token on network blips.
        public static async Task<object> TestSourceAsync(string id)
        {
            var s = FindSource(id);
            if (s == null) return new { ok = false, message = "找不到这个源（可能已被删除）" };
            var sw = System.Diagnostics.Stopwatch.StartNew();
            Func<string, object> wrap = (msg) => new { ok = msg != null && msg.StartsWith("✓"), message = msg, ms = sw.ElapsedMilliseconds };
            try
            {
                if (s.Kind == "emby")
                {
                    var task = Emby.TestSourceAsync(s);
                    var done = await Task.WhenAny(task, Task.Delay(40000)).ConfigureAwait(false);
                    if (done != task) return new { ok = false, message = "测试超时（40 秒没有回应），服务器网络可能很慢。本地登录状态未清除。", ms = sw.ElapsedMilliseconds };
                    var r = await task;
                    try { Storage.SaveSettings(); } catch { }
                    return new { ok = r.ok, message = r.message, ms = sw.ElapsedMilliseconds };
                }
                if (s.Kind == "json")
                {
                    if (string.IsNullOrEmpty(s.Url) || !s.Url.StartsWith("http", StringComparison.OrdinalIgnoreCase))
                        return new { ok = false, message = "JSON 源地址无效", ms = sw.ElapsedMilliseconds };
                    var jTask = Json.TestConfigAsync(s.Url);
                    var jDone = await Task.WhenAny(jTask, Task.Delay(20000)).ConfigureAwait(false);
                    if (jDone != jTask) return new { ok = false, message = "测试超时（20 秒没读出接口配置），地址可能打不开。", ms = sw.ElapsedMilliseconds };
                    var jr = await jTask;
                    return new { ok = jr.ok, message = jr.ok ? ("✓ JSON 接口正常：" + jr.message.TrimStart('✓', ' ')) : jr.message, ms = sw.ElapsedMilliseconds };
                }
                if (s.Kind == "cat")
                {
                    if (!s.On) return new { ok = false, message = "这个猫源当前是「未开启」状态，先打开右边的开关再测试。", ms = sw.ElapsedMilliseconds };
                    using var startCts = new CancellationTokenSource(25000);
                    try { await CatManager.EnsureStartedAsync(s, startCts.Token).ConfigureAwait(false); }
                    catch (OperationCanceledException) { return new { ok = false, message = "猫源本地服务启动超时（25 秒），可重启软件再试。", ms = sw.ElapsedMilliseconds }; }
                    catch (Exception ex) { return new { ok = false, message = "猫源本地服务启动失败：" + ex.Message, ms = sw.ElapsedMilliseconds }; }

                    var ch = CatManager.GetExisting(s.Id);
                    if (ch == null || !ch.Running || ch.Port <= 0)
                        return new { ok = false, message = "猫源本地服务未运行：" + (ch != null ? ch.StatusText : "未启动"), ms = sw.ElapsedMilliseconds };

                    // Confirm local node HTTP server is actually accepting connections on its port.
                    try
                    {
                        using var tcp = new System.Net.Sockets.TcpClient();
                        var cTask = tcp.ConnectAsync("127.0.0.1", ch.Port);
                        var cDone = await Task.WhenAny(cTask, Task.Delay(3000)).ConfigureAwait(false);
                        if (cDone != cTask) return new { ok = false, message = "猫源本地端口（" + ch.Port + "）3 秒内没连上。", ms = sw.ElapsedMilliseconds };
                        await cTask;
                    }
                    catch (Exception ex)
                    {
                        return new { ok = false, message = "猫源本地端口连不上：" + ex.Message, ms = sw.ElapsedMilliseconds };
                    }

                    var site = ch.Sites.FirstOrDefault(x => x != null && x.Group == "netfree") ?? ch.Sites.FirstOrDefault(x => x != null);
                    if (site == null)
                        return new { ok = true, message = "✓ 猫源本地服务正常（" + ch.Port + " 端口运行中，暂无可用站点）", ms = sw.ElapsedMilliseconds };

                    var sTask = ch.SearchSiteStatusAsync(s, site, "电影", 12000, CancellationToken.None);
                    var sDone = await Task.WhenAny(sTask, Task.Delay(15000)).ConfigureAwait(false);
                    if (sDone != sTask)
                        return new { ok = false, message = "本地猫源服务在运行（" + ch.Sites.Count + " 个站点），但站点「" + site.CleanName + "」搜索 15 秒无响应（上游站点可能暂时抽风）。", ms = sw.ElapsedMilliseconds };
                    var sr = await sTask;
                    if (!sr.failed)
                        return new { ok = true, message = "✓ 猫源正常：" + ch.Sites.Count + " 个站点已加载，实测「" + site.CleanName + "」返回 " + sr.items.Count + " 条结果", ms = sw.ElapsedMilliseconds };
                    return new { ok = false, message = "本地服务正常（" + ch.Sites.Count + " 个站点），但实测站点「" + site.CleanName + "」搜索失败（上游网站可能暂时打不开，可换一个时段再试）", ms = sw.ElapsedMilliseconds };
                }
                return new { ok = false, message = "未知源类型：" + s.Kind, ms = sw.ElapsedMilliseconds };
            }
            catch (Exception ex)
            {
                return new { ok = false, message = "测试出错：" + ex.Message, ms = sw.ElapsedMilliseconds };
            }
        }
        public static object ToggleSourceOn(string id, bool on)
        {
            SourceConfig s;
            lock (Storage.ModelLock) { s = FindSource(id); if (s != null && !ShouldOmitSourceUrl(s.Id)) s.On = on; }
            if (s != null && !ShouldOmitSourceUrl(s.Id))
            {
                Storage.SaveSettings();
                if (s.Kind == "cat")
                {
                    if (on) _ = Task.Run(async () => { try { await CatManager.EnsureStartedAsync(s); } catch (Exception ex) { Storage.Log("Toggle cat start err: " + ex.Message); } });
                    else CatManager.StopSource(s.Id);
                }
            }
            return GetSourcesView();
        }

        public static object DeleteSource(string id)
        {
            SourceConfig s;
            lock (Storage.ModelLock) { s = FindSource(id); if (s != null && !ShouldOmitSourceUrl(s.Id)) Storage.Settings.Sources.Remove(s); else s = null; }
            if (s == null) return GetSourcesView();
            Storage.SaveSettings();
            if (s.Kind == "cat") CatManager.StopSource(s.Id);
            return GetSourcesView();
        }

        // ---------------- Favorites / History / Skip / Settings / Store ----------------
        public static object GetFavsView()
        {
            lock (Storage.ModelLock) return Storage.Favs.ToList();
        }

        public static object ToggleFav(UnifiedItem item)
        {
            if (item == null || string.IsNullOrEmpty(item.Title)) return new { ok = false, favs = GetFavsView(), isFav = false };
            bool isFav;
            List<FavItem> snap;
            lock (Storage.ModelLock)
            {
                var ex = Storage.Favs.FirstOrDefault(f => f.Title == item.Title);
                if (ex != null)
                {
                    Storage.Favs.Remove(ex);
                    isFav = false;
                }
                else
                {
                    Storage.Favs.Insert(0, new FavItem
                    {
                        Key = "fav_" + NormBase(item.Title),
                        Title = item.Title,
                        Pic = string.IsNullOrEmpty(item.Poster) ? item.Pic : item.Poster,
                        Sub = item.Sub,
                        Kind = item.Kind,
                        Backdrop = item.Backdrop,
                        Actor = item.Actor,
                        Desc = item.Desc,
                        SourceId = item.SourceId ?? "",
                        SiteKey = item.SiteKey ?? "",
                        SiteName = item.SiteName ?? "",
                        VodId = item.VodId ?? "",
                        AddedAt = DateTimeOffset.UtcNow.ToUnixTimeSeconds()
                    });
                    if (Storage.Favs.Count > 500) Storage.Favs.RemoveRange(500, Storage.Favs.Count - 500);
                    isFav = true;
                }
                snap = Storage.Favs.ToList();
            }
            Storage.SaveFavs();
            return new { ok = true, favs = snap, isFav };
        }

        public static object SaveHistoryItem(HistoryItem h)
        {
            if (h == null || string.IsNullOrEmpty(h.Title)) return GetHistoryView();
            if (string.IsNullOrEmpty(h.Key)) h.Key = "hist_" + NormBase(h.Title);
            if (string.IsNullOrEmpty(h.At)) h.At = DateTime.Now.ToString("MM-dd HH:mm");
            if (h.Sec < 0 || double.IsNaN(h.Sec) || double.IsInfinity(h.Sec)) h.Sec = 0;
            if (h.Dur < 0 || double.IsNaN(h.Dur) || double.IsInfinity(h.Dur)) h.Dur = 0;
            lock (Storage.ModelLock)
            {
                var old = Storage.History.FirstOrDefault(x => x.Title == h.Title);
                if (old != null && h.Sec < 5 && (DateTime.Now - ParseAt(old.At)).TotalSeconds < 10)
                    return Storage.History.ToList();
            }
            Storage.UpsertHistory(h);
            return GetHistoryView();
        }

        private static DateTime ParseAt(string s)
        {
            if (DateTime.TryParse(s, out var d)) return d;
            return DateTime.Now;
        }

        public static object ClearHistory()
        {
            lock (Storage.ModelLock) Storage.History.Clear();
            Storage.SaveHistory();
            return GetHistoryView();
        }

        public static object GetHistoryView()
        {
            lock (Storage.ModelLock) return Storage.History.ToList();
        }

        public static object SetSkip(string recordKey, double introSec, double outroStartSec)
        {
            if (string.IsNullOrEmpty(recordKey)) return new { ok = false };
            lock (Storage.ModelLock)
            {
                if (introSec <= 0 && outroStartSec <= 0)
                    Storage.Skips.Remove(recordKey);
                else
                {
                    var r = Storage.GetSkip(recordKey);
                    r.IntroSec = Math.Max(0, introSec);
                    r.OutroStartSec = Math.Max(0, outroStartSec);
                }
            }
            Storage.SaveSkips();
            return new { ok = true };
        }

        public static string FormatBytes(long bytes)
        {
            if (bytes < 1024) return bytes + " B";
            if (bytes < 1024 * 1024) return (bytes / 1024.0).ToString("0.#") + " KB";
            if (bytes < 1024L * 1024 * 1024) return (bytes / 1048576.0).ToString("0.#") + " MB";
            return (bytes / 1073741824.0).ToString("0.##") + " GB";
        }

        public static object SaveDmSettings(int areaPct, int opacityPct, double speedMul, int fontScalePct)
        {
            Storage.Settings.DmAreaPct = Math.Max(20, Math.Min(100, areaPct));
            Storage.Settings.DmOpacityPct = Math.Max(20, Math.Min(100, opacityPct));
            Storage.Settings.DmSpeedMul = Math.Max(0.5, Math.Min(2.5, Math.Round(speedMul, 2)));
            Storage.Settings.DmFontScalePct = Math.Max(80, Math.Min(140, fontScalePct));
            Storage.SaveSettings();
            return GetSettingsView();
        }

        public static object GetStorageInfo()
        {
            long imgBytes = Storage.DirSize(Storage.ImgCacheDir);
            long runBytes = Storage.DirSize(Storage.CatRunDir);
            return new { cacheText = "封面缓存 " + FormatBytes(imgBytes) + "，猫源运行数据 " + FormatBytes(runBytes), dataDir = Storage.DataDir, settingsPath = Path.Combine(Storage.DataDir, "settings.json") };
        }

        public static AppSettings SaveStorageCleanSettings(bool coverAutoLimit, bool exitClearWebCache)
        {
            Storage.Settings.CoverCacheAutoLimit = coverAutoLimit;
            Storage.Settings.ExitClearWebCache = exitClearWebCache;
            Storage.SaveSettings();
            try { Storage.FlushAll(); } catch { }
            return Storage.Settings;
        }

        // Only invoked when CoverCacheAutoLimit == true. Evicts oldest cover files when cache exceeds 60MB down to 50MB.
        public static void TrimCoverCacheIfEnabled()
        {
            try { Img.TrimDiskAndMemory(); } catch { }
        }

        // Safe WebView2 temp cache cleanup: deletes ONLY exact cache subdirs, never touches Cookies/Local Storage/IndexedDB/config.
        public static void ClearWebTempCacheSafe()
        {
            var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
            {
                "Cache", "Code Cache", "GPUCache", "GrShaderCache", "ShaderCache", "DawnGraphiteCache", "DawnWebGPUCache"
            };
            foreach (var rootName in new[] { "webview2", "webview2_player" })
            {
                try
                {
                    string root = System.IO.Path.Combine(Storage.DataDir, rootName, "EBWebView");
                    if (!System.IO.Directory.Exists(root)) continue;
                    var targets = new List<string>();
                    foreach (var d in System.IO.Directory.EnumerateDirectories(root, "*", System.IO.SearchOption.AllDirectories))
                    {
                        try { if (names.Contains(System.IO.Path.GetFileName(d))) targets.Add(d); } catch { }
                    }
                    targets.Sort((x, y) => y.Length.CompareTo(x.Length));
                    foreach (var d in targets)
                    {
                        try
                        {
                            foreach (var f in System.IO.Directory.EnumerateFiles(d, "*", System.IO.SearchOption.AllDirectories))
                            {
                                try { System.IO.File.SetAttributes(f, System.IO.FileAttributes.Normal); System.IO.File.Delete(f); } catch { }
                            }
                            try { System.IO.Directory.Delete(d, true); } catch { }
                        }
                        catch { }
                    }
                }
                catch { }
            }
        }

        public static object ClearCache()
        {
            Img.ClearAll();
            return GetStorageInfo();
        }

        public static object SavePlaySettings(bool autoSkip, int skipIn, int skipOut, bool thumbPreview, int volume)
        {
            Storage.Settings.AutoSkip = autoSkip;
            Storage.Settings.DefaultSkipIn = Math.Max(0, Math.Min(3600, skipIn));
            Storage.Settings.DefaultSkipOut = Math.Max(0, Math.Min(3600, skipOut));
            Storage.Settings.ThumbPreview = thumbPreview;
            Storage.Settings.Volume = Math.Max(0, Math.Min(130, volume));
            Storage.SaveSettings();
            return GetSettingsView();
        }

        public static object SaveNetdiskBlockSettings(bool blockLoginNetdisk)
        {
            if (Storage.Settings.BlockLoginNetdisk != blockLoginNetdisk)
            {
                _sitePageMemCache.Clear();
                _shelfHeroCache.Clear();
            }
            Storage.Settings.BlockLoginNetdisk = blockLoginNetdisk;
            Storage.SaveSettings();
            return GetSettingsView();
        }

        public static object SaveCatFastStartSettings(bool catFastStart)
        {
            lock (Storage.ModelLock)
            {
                Storage.Settings.CatFastStart = catFastStart;
            }
            Storage.SaveSettings();
            return GetSettingsView();
        }

        public static object SaveAutoUpdateSettings(bool autoCheckUpdate)
        {
            lock (Storage.ModelLock)
            {
                Storage.Settings.AutoCheckUpdate = autoCheckUpdate;
            }
            Storage.SaveSettings();
            return GetSettingsView();
        }

        public static object GetSettingsView()
        {
            lock (Storage.ModelLock)
            {
                return new
                {
                    theme = Storage.Settings.Theme,
                    autoSkip = Storage.Settings.AutoSkip,
                    defaultSkipIn = Storage.Settings.DefaultSkipIn,
                    defaultSkipOut = Storage.Settings.DefaultSkipOut,
                    thumbPreview = Storage.Settings.ThumbPreview,
                    blockLoginNetdisk = Storage.Settings.BlockLoginNetdisk,
                    catFastStart = Storage.Settings.CatFastStart,
                    autoCheckUpdate = Storage.Settings.AutoCheckUpdate,
                    searchHistory = (Storage.Settings.SearchHistory ?? new List<string>()).ToList(),
                    volume = Storage.Settings.Volume,
                    dmAreaPct = Storage.Settings.DmAreaPct,
                    dmOpacityPct = Storage.Settings.DmOpacityPct,
                    dmSpeedMul = Storage.Settings.DmSpeedMul,
                    dmFontScalePct = Storage.Settings.DmFontScalePct,
                    favs = Storage.Favs.ToList(),
                    history = Storage.History.ToList()
                };
            }
        }

        // ---------------- Self test (headless) ----------------
    }
}
