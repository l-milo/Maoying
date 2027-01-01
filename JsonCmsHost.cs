using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Net.Http;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using System.Xml;

namespace PlayerShell
{
    public class JsonCmsSite
    {
        public string Key { get; set; } = "";
        public string CleanName { get; set; } = "";
        public string Api { get; set; } = "";
        public int Type { get; set; } = 1; // 0 xml, 1 json
        public string Group { get; set; } = "ol";
        public bool Searchable { get; set; } = true;
        public string SourceId { get; set; } = "";
    }

    public class JsonCmsHost
    {
        private readonly ConcurrentDictionary<string, (DateTime at, List<JsonCmsSite> sites, int totalCount, int guardCount)> _cfgCache = new ConcurrentDictionary<string, (DateTime, List<JsonCmsSite>, int, int)>();

        private async Task<(List<JsonCmsSite> sites, int total, int guard)> GetConfigAsync(string url)
        {
            if (_cfgCache.TryGetValue(url, out var c) && (DateTime.UtcNow - c.at).TotalMinutes < 15)
                return (c.sites, c.totalCount, c.guardCount);

            using var cts = new CancellationTokenSource(18000);
            string txt = await HttpUtil.Shared.GetStringAsync(url, cts.Token);
            using var doc = JsonDocument.Parse(txt);
            JsonElement sitesEl = default;
            if (doc.RootElement.ValueKind == JsonValueKind.Array) sitesEl = doc.RootElement;
            else if (doc.RootElement.TryGetProperty("sites", out var s) && s.ValueKind == JsonValueKind.Array) sitesEl = s;
            else throw new Exception("JSON 格式不对：找不到 sites 列表");

            var list = new List<JsonCmsSite>();
            int total = 0, guard = 0;
            foreach (var el in sitesEl.EnumerateArray())
            {
                total++;
                int type = JsonExt.Int(el, "type", 3);
                string api = JsonExt.Str(el, "api");
                string name = JsonExt.Str(el, "name");
                int searchable = JsonExt.Int(el, "searchable", 1);

                bool isGuard = type == 3 || api.Contains("Guard", StringComparison.OrdinalIgnoreCase) || api.EndsWith(".jar", StringComparison.OrdinalIgnoreCase) || api.EndsWith(".dex", StringComparison.OrdinalIgnoreCase);
                if (isGuard) { guard++; continue; }
                if ((type != 0 && type != 1) || string.IsNullOrEmpty(api) || !api.StartsWith("http", StringComparison.OrdinalIgnoreCase)) continue;

                string clean = CatHost.CleanSiteName(name);
                bool isCloud = name.Contains("网盘") || name.Contains("免登");
                list.Add(new JsonCmsSite
                {
                    Key = "j_" + clean + "_" + type,
                    CleanName = clean,
                    Api = api,
                    Type = type,
                    Group = isCloud ? "netfree" : "ol",
                    Searchable = searchable != 0,
                    SourceId = url
                });
            }
            _cfgCache[url] = (DateTime.UtcNow, list, total, guard);
            return (list, total, guard);
        }

        public async Task<(bool ok, string message, List<JsonCmsSite> sites, int total, int guard)> TestConfigAsync(string url)
        {
            try
            {
                var (sites, total, guard) = await GetConfigAsync(url);
                if (sites.Count == 0)
                {
                    string why = guard == total ? $"共 {total} 个站点，全部是安卓加固爬虫（Guard），Windows 原生不支持" : $"共 {total} 个站点，没有可在 Windows 直接运行的接口型(type 0/1)站点";
                    return (false, why, sites, total, guard);
                }
                return (true, $"✓ 可用接口站点 {sites.Count} 个（安卓加固源 {guard} 个已自动排除）", sites, total, guard);
            }
            catch (Exception ex)
            {
                return (false, "读取 JSON 失败：" + ex.Message, new List<JsonCmsSite>(), 0, 0);
            }
        }

        public async Task<List<JsonCmsSite>> GetSitesForConfig(SourceConfig cfg)
        {
            var (sites, _, _) = await GetConfigAsync(cfg.Url);
            return sites.Select(s => new JsonCmsSite
            {
                Key = s.Key, CleanName = s.CleanName, Api = s.Api, Type = s.Type, Group = s.Group, Searchable = s.Searchable, SourceId = cfg.Id
            }).ToList();
        }

        private static string BuildQuery(string api, string param, string val, string ac)
        {
            string sep = api.Contains("?") ? (api.EndsWith("?") || api.EndsWith("&") ? "" : "&") : "?";
            return api + sep + "ac=" + ac + "&" + param + "=" + Uri.EscapeDataString(val);
        }

        public async Task<List<UnifiedItem>> SearchAsync(JsonCmsSite site, string wd)
        {
            var r = await SearchStatusAsync(site, wd);
            return r.items;
        }

        public async Task<(List<UnifiedItem> items, bool failed)> SearchStatusAsync(JsonCmsSite site, string wd)
        {
            var res = new List<UnifiedItem>();
            try
            {
                string u = BuildQuery(site.Api, "wd", wd, "videolist");
                string txt;
                using (var cts = new CancellationTokenSource(11000)) txt = await HttpUtil.Shared.GetStringAsync(u, cts.Token);
                var rows = new List<(string id, string name, string pic, string rem, string year)>();

                if (site.Type == 1)
                {
                    using var doc = JsonDocument.Parse(txt);
                    if (doc.RootElement.TryGetProperty("list", out var arr) && arr.ValueKind == JsonValueKind.Array)
                    {
                        foreach (var v in arr.EnumerateArray())
                            rows.Add((JsonExt.Str(v, "vod_id"), JsonExt.Str(v, "vod_name"), JsonExt.Str(v, "vod_pic"), JsonExt.Str(v, "vod_remarks"), JsonExt.Str(v, "vod_year")));
                    }
                }
                else
                {
                    rows = ParseXmlList(txt);
                }

                foreach (var r in rows)
                {
                    if (string.IsNullOrEmpty(r.id) || string.IsNullOrEmpty(r.name)) continue;
                    bool isMovie = !Regex.IsMatch(r.rem + " " + r.name, @"(\d+\s*集|更新至|全\d+集)");
                    int totalEp = 1;
                    var m = Regex.Match(r.rem, @"(\d+)");
                    if (m.Success && !isMovie) int.TryParse(m.Groups[1].Value, out totalEp);
                    string pic = AppServices.Img.ProxyUrl(r.pic);
                    string yr = r.year;
                    if (string.IsNullOrEmpty(yr)) { var ym = Regex.Match(r.rem + " " + r.name, @"(?<!\d)(19\d{2}|20\d{2})(?!\d)"); if (ym.Success) yr = ym.Value; }
                    res.Add(new UnifiedItem
                    {
                        Key = site.SourceId + "|" + site.Key + "|" + r.id,
                        Title = r.name, Name = r.name, Pic = pic, Poster = pic, Backdrop = pic,
                        Sub = r.rem, Rem = r.rem, Year = yr, Badge = r.rem, Kind = isMovie ? "movie" : "series", TotalEp = Math.Max(1, totalEp),
                        SourceId = site.SourceId, SiteKey = site.Key, SiteName = site.CleanName, SiteGroup = site.Group, VodId = r.id
                    });
                }
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception ex) { Storage.Log("JSON search err " + site.CleanName + ": " + ex.Message); return (res, true); }
            return (res, false);
        }

        private static List<(string id, string name, string pic, string rem, string year)> ParseXmlList(string xml)
        {
            var res = new List<(string, string, string, string, string)>();
            try
            {
                var doc = new XmlDocument { XmlResolver = null };
                doc.LoadXml(xml);
                foreach (XmlNode v in doc.SelectNodes("//*[local-name()='video']"))
                {
                    string id = ChildText(v, "id");
                    string name = ChildText(v, "name");
                    string pic = ChildText(v, "pic");
                    string rem = ChildText(v, "note");
                    string yr = ChildText(v, "year");
                    if (!string.IsNullOrEmpty(id)) res.Add((id, name, pic, rem, yr));
                }
            }
            catch (Exception ex) { Storage.Log("XML parse err: " + ex.Message); }
            return res;
        }

        private static string ChildText(XmlNode n, string childName)
        {
            foreach (XmlNode c in n.ChildNodes)
            {
                if (c.NodeType == XmlNodeType.Element && string.Equals(c.LocalName, childName, StringComparison.OrdinalIgnoreCase))
                    return (c.InnerText ?? "").Trim();
            }
            return "";
        }

        public async Task<VodDetail> DetailAsync(JsonCmsSite site, string vodId)
        {
            string u = BuildQuery(site.Api, "ids", vodId, "detail");
            string txt;
            using (var cts = new CancellationTokenSource(14000)) txt = await HttpUtil.Shared.GetStringAsync(u, cts.Token);
            var vd = new VodDetail { VodId = vodId };

            if (site.Type == 1)
            {
                using var doc = JsonDocument.Parse(txt);
                if (!doc.RootElement.TryGetProperty("list", out var arr) || arr.ValueKind != JsonValueKind.Array || arr.GetArrayLength() == 0)
                    throw new Exception(site.CleanName + " 详情为空");
                var d = arr[0];
                vd.Name = JsonExt.Str(d, "vod_name");
                vd.Pic = JsonExt.Str(d, "vod_pic");
                vd.Remarks = JsonExt.Str(d, "vod_remarks");
                vd.Actor = JsonExt.Str(d, "vod_actor");
                vd.Year = JsonExt.Str(d, "vod_year");
                vd.Intro = Regex.Replace(JsonExt.Str(d, "vod_content") != "" ? JsonExt.Str(d, "vod_content") : JsonExt.Str(d, "vod_blurb"), @"<[^>]+>", "").Trim();

                string pf = JsonExt.Str(d, "vod_play_from");
                string pu = JsonExt.Str(d, "vod_play_url");
                string[] froms = string.IsNullOrEmpty(pf) ? new[] { "线路1" } : pf.Split("$$$");
                string[] urls = pu.Split("$$$");
                for (int i = 0; i < froms.Length; i++)
                {
                    string flag = froms[i].Trim();
                    var line = new RawLine { Flag = flag, Name = flag, IsFree = flag.Contains("免登") };
                    string uStr = i < urls.Length ? urls[i] : "";
                    int k = 1;
                    foreach (var seg in uStr.Split('#', StringSplitOptions.RemoveEmptyEntries))
                    {
                        var parts = seg.Split('$');
                        string en = parts.Length >= 2 ? parts[0] : ("第" + k + "集");
                        string pid = parts.Length >= 2 ? string.Join("$", parts.Skip(1)) : parts[0];
                        line.Eps.Add(new RawEp { Name = en, PlayId = pid, Number = CatHost.EpNumberText(en, k) });
                        k++;
                    }
                    if (line.Eps.Count > 0) vd.Lines.Add(line);
                }
            }
            else
            {
                var doc = new XmlDocument { XmlResolver = null };
                doc.LoadXml(txt);
                XmlNode v = doc.SelectSingleNode("//*[local-name()='video']");
                if (v == null) throw new Exception(site.CleanName + " 详情为空");
                vd.Name = ChildText(v, "name");
                vd.Pic = ChildText(v, "pic");
                vd.Remarks = ChildText(v, "note");
                vd.Actor = ChildText(v, "actor");
                vd.Year = ChildText(v, "year");
                vd.Intro = ChildText(v, "des");
                string pf = ChildText(v, "playfrom");
                string[] froms = string.IsNullOrEmpty(pf) ? Array.Empty<string>() : pf.Split("$$$");

                var byFlag = new Dictionary<string, List<string>>();
                foreach (XmlNode n in v.SelectNodes(".//*[local-name()='dd']"))
                {
                    string fl = n.Attributes != null && n.Attributes["flag"] != null ? n.Attributes["flag"].Value : "";
                    if (!byFlag.ContainsKey(fl)) byFlag[fl] = new List<string>();
                    byFlag[fl].Add(n.InnerText);
                }
                foreach (var kv in byFlag)
                {
                    string fname = kv.Key;
                    if (froms.Length > 0)
                    {
                        int fi = Array.FindIndex(froms, f => f == kv.Key || kv.Key.Contains(f) || f.Contains(kv.Key));
                        if (fi >= 0) fname = froms[fi];
                    }
                    var line = new RawLine { Flag = fname, Name = fname, IsFree = fname.Contains("免登") };
                    int k = 1;
                    foreach (var chunk in kv.Value)
                    {
                        foreach (var seg in chunk.Split('#', StringSplitOptions.RemoveEmptyEntries))
                        {
                            var parts = seg.Split('$');
                            string en = parts.Length >= 2 ? parts[0] : ("第" + k + "集");
                            string pid = parts.Length >= 2 ? string.Join("$", parts.Skip(1)) : parts[0];
                            line.Eps.Add(new RawEp { Name = en, PlayId = pid, Number = CatHost.EpNumberText(en, k) });
                            k++;
                        }
                    }
                    if (line.Eps.Count > 0) vd.Lines.Add(line);
                }
            }
            if (vd.Lines.Count == 0) throw new Exception(site.CleanName + " 没有可用线路");
            return vd;
        }

        public Task<ResolvedPlay> PlayAsync(JsonCmsSite site, string flag, string playId)
        {
            string u = playId;
            // Strip quality label prefix if present
            string extracted = CatHost.ExtractHttpUrl(u);
            if (!string.IsNullOrEmpty(extracted)) u = extracted;
            if (string.IsNullOrWhiteSpace(u) || !u.StartsWith("http", StringComparison.OrdinalIgnoreCase))
                throw new Exception("该线路返回的不是直链地址（需要解析器）");
            return Task.FromResult(new ResolvedPlay { Url = u });
        }

        private readonly ConcurrentDictionary<string, (long at, List<(string id, string name)> cats)> _catListCache = new ConcurrentDictionary<string, (long, List<(string, string)>)>();

        public async Task<(List<(string id, string name)> cats, List<UnifiedItem> list, bool hasMore)> GetCategoryAsync(JsonCmsSite site, string catId, int page = 1)
        {
            var cats = new List<(string id, string name)> { ("", "推荐") };
            var items = new List<UnifiedItem>();
            bool hasMore = false;
            string ck = site.Api ?? "";
            bool haveCats = false;
            if (_catListCache.TryGetValue(ck, out var cc) && (DateTime.UtcNow - new DateTime(cc.at, DateTimeKind.Utc)).TotalMinutes < 15 && cc.cats != null && cc.cats.Count > 0)
            {
                foreach (var x in cc.cats) if (!string.IsNullOrEmpty(x.id)) cats.Add(x);
                haveCats = true;
            }

            try
            {
                string listUrl = site.Api + (site.Api.Contains("?") ? "&" : "?") + "ac=list";
                string sep = site.Api.Contains("?") ? "&" : "?";
                string tParam = string.IsNullOrEmpty(catId) ? "" : ("&t=" + Uri.EscapeDataString(catId));
                string vUrl = site.Api + sep + "ac=videolist" + tParam + "&pg=" + Math.Max(1, page);

                // If categories not cached yet, run ac=list and ac=videolist IN PARALLEL (was serial 2-request wait).
                var catFetchTask = !haveCats ? FetchJsonCatsAsync(site, listUrl) : Task.FromResult(new List<(string id, string name)>());
                string vtxt = "";
                for (int attempt = 0; attempt < 2; attempt++)
                {
                    try
                    {
                        using (var cts = new CancellationTokenSource(11000)) vtxt = await HttpUtil.Shared.GetStringAsync(vUrl, cts.Token);
                        if (!string.IsNullOrEmpty(vtxt)) break;
                    }
                    catch (Exception ex)
                    {
                        Storage.Log("JSON videolist err " + site.CleanName + " try" + (attempt + 1) + ": " + ex.Message);
                        if (attempt == 0) await Task.Delay(350);
                    }
                }
                if (!haveCats)
                {
                    try
                    {
                        var extraCats = await Task.WhenAny(catFetchTask, Task.Delay(6000)).ConfigureAwait(false) == catFetchTask ? await catFetchTask.ConfigureAwait(false) : new List<(string id, string name)>();
                        foreach (var c in extraCats) if (!string.IsNullOrEmpty(c.id)) cats.Add(c);
                        if (extraCats.Count > 0) _catListCache[ck] = (DateTime.UtcNow.Ticks, extraCats);
                    }
                    catch { }
                }

                if (!string.IsNullOrEmpty(vtxt))
                {
                    if (site.Type == 1)
                    {
                        using var vdoc = JsonDocument.Parse(vtxt);
                        int pageCount = 0;
                        if (vdoc.RootElement.TryGetProperty("pagecount", out var pc)) int.TryParse(pc.ToString(), out pageCount);
                        hasMore = pageCount > 0 ? page < pageCount : false;
                        if (vdoc.RootElement.TryGetProperty("list", out var arr) && arr.ValueKind == JsonValueKind.Array)
                        {
                            foreach (var v in arr.EnumerateArray()) items.Add(MapRow(site, JsonExt.Str(v, "vod_id"), JsonExt.Str(v, "vod_name"), JsonExt.Str(v, "vod_pic"), JsonExt.Str(v, "vod_remarks"), JsonExt.Str(v, "vod_year")));
                        }
                    }
                    else
                    {
                        foreach (var r in ParseXmlList(vtxt)) items.Add(MapRow(site, r.id, r.name, r.pic, r.rem, r.year));
                        var xm = Regex.Match(vtxt, @"pagecount=[""']?(\d+)");
                        if (xm.Success && int.TryParse(xm.Groups[1].Value, out int xp)) hasMore = page < xp;
                    }
                }
                if (!hasMore && items.Count >= 20) hasMore = true;
            }
            catch (Exception ex) { Storage.Log("JSON category err: " + ex.Message); }
            return (cats, items, hasMore);
        }

        private async Task<List<(string id, string name)>> FetchJsonCatsAsync(JsonCmsSite site, string listUrl)
        {
            var res = new List<(string id, string name)>();
            try
            {
                string ltxt;
                using (var cts = new CancellationTokenSource(10000)) ltxt = await HttpUtil.Shared.GetStringAsync(listUrl, cts.Token);
                if (site.Type == 1)
                {
                    using var doc = JsonDocument.Parse(ltxt);
                    if (doc.RootElement.TryGetProperty("class", out var cl) && cl.ValueKind == JsonValueKind.Array)
                    {
                        foreach (var c in cl.EnumerateArray())
                        {
                            string tn = JsonExt.Str(c, "type_name");
                            string tid = JsonExt.Str(c, "type_id");
                            if (!string.IsNullOrEmpty(tn)) res.Add((tid, tn));
                        }
                    }
                }
                else
                {
                    var xd = new XmlDocument { XmlResolver = null };
                    xd.LoadXml(ltxt);
                    foreach (XmlNode ty in xd.SelectNodes("//*[local-name()='class']/*"))
                    {
                        string tid = ty.Attributes != null && ty.Attributes["id"] != null ? ty.Attributes["id"].Value : "";
                        string tn = (ty.InnerText ?? "").Trim();
                        if (tn == "") tn = ChildText(ty, "name");
                        if (!string.IsNullOrEmpty(tn)) res.Add((tid, tn));
                    }
                }
            }
            catch (Exception ex) { Storage.Log("JSON list err: " + ex.Message); }
            return res;
        }

        private UnifiedItem MapRow(JsonCmsSite site, string vid, string name, string pic, string rem, string year = "")
        {
            if (!string.IsNullOrEmpty(pic) && pic.StartsWith("//")) pic = "https:" + pic;
            bool isMovie = !Regex.IsMatch(rem + " " + name, @"(\d+\s*集|更新至|全\d+集)");
            string pp = AppServices.Img.ProxyUrl(pic);
            if (string.IsNullOrEmpty(year)) { var ym = Regex.Match((rem ?? "") + " " + (name ?? ""), @"(?<!\d)(19\d{2}|20\d{2})(?!\d)"); if (ym.Success) year = ym.Value; }
            return new UnifiedItem { Key = site.SourceId + "|" + site.Key + "|" + vid, Title = name, Name = name, Pic = pp, Poster = pp, Backdrop = pp, Sub = rem, Rem = rem, Year = year, Badge = rem, Kind = isMovie ? "movie" : "series", TotalEp = isMovie ? 1 : 0, SourceId = site.SourceId, SiteKey = site.Key, SiteName = site.CleanName, SiteGroup = site.Group, VodId = vid };
        }
    }
}
