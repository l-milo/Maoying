using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace PlayerShell
{
    public class EmbyHost
    {
        private static string NormHost(string h)
        {
            h = (h ?? "").Trim().TrimEnd('/');
            return h;
        }

        private static void AddAuthHeader(HttpRequestMessage req, SourceConfig cfg, bool withToken)
        {
            string auth = $"MediaBrowser Client=\"PlayerShell\", Device=\"Windows\", DeviceId=\"{Storage.DeviceId}\", Version=\"1.0.0\"";
            if (withToken && !string.IsNullOrEmpty(cfg.AccessToken)) auth += $", Token=\"{cfg.AccessToken}\"";
            req.Headers.TryAddWithoutValidation("X-Emby-Authorization", auth);
            if (withToken && !string.IsNullOrEmpty(cfg.AccessToken))
                req.Headers.TryAddWithoutValidation("X-Emby-Token", cfg.AccessToken);
        }

        public HttpClient ClientFor(string url)
        {
            return HttpUtil.Shared; // Default: strict TLS certificate validation (never skip validation silently on public hosts)
        }

        public static bool IsLocalOrPrivateHost(string url)
        {
            if (!Uri.TryCreate(url ?? "", UriKind.Absolute, out var u)) return false;
            string h = (u.Host ?? "").Trim().Trim('[', ']').ToLowerInvariant();
            if (h == "localhost" || h.EndsWith(".local") || h.EndsWith(".lan") || h.EndsWith(".internal") || h.EndsWith(".home.arpa")) return true;
            if (IPAddress.TryParse(h, out var ip))
            {
                if (IPAddress.IsLoopback(ip)) return true;
                var b = ip.GetAddressBytes();
                if (b.Length == 4)
                {
                    if (b[0] == 10) return true;
                    if (b[0] == 172 && b[1] >= 16 && b[1] <= 31) return true;
                    if (b[0] == 192 && b[1] == 168) return true;
                    if (b[0] == 169 && b[1] == 254) return true;
                }
                if (b.Length == 16)
                {
                    if (b[0] == 0xFE && (b[1] & 0xC0) == 0x80) return true; // fe80::/10 link-local
                    if ((b[0] & 0xFE) == 0xFC) return true;                  // fc00::/7 unique-local
                }
            }
            return false;
        }

        private static bool IsCertificateFailure(Exception ex)
        {
            int guard = 0;
            for (Exception cur = ex; cur != null && guard < 12; cur = cur.InnerException, guard++)
            {
                if (cur is System.Security.Authentication.AuthenticationException) return true;
            }
            return false;
        }

        // Always try strict TLS first. Only fall back to Insecure when certificate validation fails AND
        // the target is a private/LAN host or the user explicitly enabled AllowInsecureCert on this Emby source.
        private async Task<HttpResponseMessage> SendManagedAsync(SourceConfig cfg, Func<HttpRequestMessage> reqFactory, CancellationToken ct = default)
        {
            try
            {
                return await HttpUtil.Shared.SendAsync(reqFactory(), ct).ConfigureAwait(false);
            }
            catch (Exception ex) when (IsCertificateFailure(ex))
            {
                bool allow = IsLocalOrPrivateHost(cfg != null ? cfg.Host : "") || (cfg != null && cfg.AllowInsecureCert);
                if (!allow)
                    throw new Exception("服务器 SSL 证书校验未通过（可能是自签名证书或证书域名不匹配）。为保护账号密码，已拒绝跳过验证连接；若确认这是你自己的服务器，请在源编辑里勾选「允许自签名证书」后重试。");
                Storage.Log("Emby TLS fallback (self-signed allowed) host=" + (cfg != null ? cfg.Host : ""));
                return await HttpUtil.Insecure.SendAsync(reqFactory(), ct).ConfigureAwait(false);
            }
        }

        // Token check outcomes: ONLY 401/403 counts as an expired/invalid token. Timeouts, SSL hiccups, 5xx, 429
        // and offline blips are TemporaryError and MUST keep the locally saved token without forcing password login.
        public enum TokenState { Valid, Unauthorized, TemporaryError }

        private static string FriendlyNetErr(Exception ex)
        {
            if (IsCertificateFailure(ex)) return "SSL 证书连接异常（可能是服务器证书或本地网络波动）";
            for (Exception cur = ex; cur != null; cur = cur.InnerException)
            {
                if (cur is OperationCanceledException || cur is TaskCanceledException) return "连接服务器超时（网络较慢或抖动）";
            }
            string m = ex != null ? ex.Message : "";
            return string.IsNullOrEmpty(m) ? "网络连接异常" : ("网络连接异常：" + m);
        }

        public async Task<(bool ok, string message, string serverName, bool hasToken, string reason)> TestAndLoginAsync(SourceConfig cfg, bool forceLogin)
        {
            cfg.Host = NormHost(cfg.Host);
            if (string.IsNullOrEmpty(cfg.Host)) throw new Exception("服务器地址不能为空");
            string serverName = cfg.Name;
            try
            {
                using var cts = new CancellationTokenSource(15000);
                using var resp = await SendManagedAsync(cfg, () => new HttpRequestMessage(HttpMethod.Get, cfg.Host + "/System/Info/Public"), cts.Token);
                if (!resp.IsSuccessStatusCode)
                {
                    string reason = ((int)resp.StatusCode >= 500 || (int)resp.StatusCode == 429 || (int)resp.StatusCode == 408) ? "network" : "";
                    return (false, "服务器连不上（HTTP " + (int)resp.StatusCode + "）", "", false, reason);
                }
                string txt = await resp.Content.ReadAsStringAsync(cts.Token);
                using var doc = JsonDocument.Parse(txt);
                serverName = JsonExt.Str(doc.RootElement, "ServerName");
                if (string.IsNullOrEmpty(serverName)) serverName = "Emby";
                cfg.ServerName = serverName;

                if (!string.IsNullOrEmpty(cfg.AccessToken) && !string.IsNullOrEmpty(cfg.EmbyUserId) && !forceLogin)
                {
                    var chk = await ValidateTokenAsync(cfg);
                    if (chk.state == TokenState.Valid) return (true, $"✓ 连接成功：{serverName}（已登录）", serverName, true, "");
                    if (chk.state == TokenState.TemporaryError && (string.IsNullOrWhiteSpace(cfg.User) || string.IsNullOrEmpty(cfg.Pw)))
                        return (true, $"服务器在线：{serverName}（本次验证遇到网络波动，本地登录状态已保留）", serverName, true, "");
                }

                if (string.IsNullOrWhiteSpace(cfg.User) || string.IsNullOrEmpty(cfg.Pw))
                    return (true, $"服务器在线：{serverName}（填好账号密码后点击连接即可登录）", serverName, false, "");

                var authObj = new { Username = cfg.User, Pw = cfg.Pw };
                using var lresp = await SendManagedAsync(cfg, () =>
                {
                    var loginReq = new HttpRequestMessage(HttpMethod.Post, cfg.Host + "/Users/AuthenticateByName")
                    {
                        Content = new StringContent(JsonSerializer.Serialize(authObj), Encoding.UTF8, "application/json")
                    };
                    AddAuthHeader(loginReq, cfg, false);
                    return loginReq;
                }, cts.Token);
                string ltxt = await lresp.Content.ReadAsStringAsync(cts.Token);
                if (!lresp.IsSuccessStatusCode)
                {
                    int lc = (int)lresp.StatusCode;
                    bool netFail = lc >= 500 || lc == 429 || lc == 408;
                    return (false, netFail ? ("服务器暂时繁忙或网络异常（HTTP " + lc + "）") : ("账号或密码不对（HTTP " + lc + "）"), serverName, false, netFail ? "network" : (lc == 401 || lc == 403 ? "auth" : ""));
                }

                using var ldoc = JsonDocument.Parse(ltxt);
                string token = JsonExt.Str(ldoc.RootElement, "AccessToken");
                string uid = "";
                if (ldoc.RootElement.TryGetProperty("User", out var uEl)) uid = JsonExt.Str(uEl, "Id");
                if (string.IsNullOrEmpty(token)) return (false, "登录未返回令牌", serverName, false, "network");

                cfg.AccessToken = token;
                cfg.EmbyUserId = uid;
                cfg.ServerName = serverName;
                return (true, $"✓ 连接成功：{serverName}，已登录 {cfg.User}", serverName, true, "");
            }
            catch (Exception ex)
            {
                return (false, "连接失败：" + FriendlyNetErr(ex), serverName, false, "network");
            }
        }

        private async Task<(TokenState state, string detail)> ValidateTokenAsync(SourceConfig cfg)
        {
            try
            {
                using var cts = new CancellationTokenSource(12000);
                using var resp = await SendManagedAsync(cfg, () =>
                {
                    var req = new HttpRequestMessage(HttpMethod.Get, $"{cfg.Host}/Users/{cfg.EmbyUserId}/Items?Recursive=true&Limit=1");
                    AddAuthHeader(req, cfg, true);
                    return req;
                }, cts.Token);
                if (resp.IsSuccessStatusCode) return (TokenState.Valid, "ok");
                if (resp.StatusCode == HttpStatusCode.Unauthorized || resp.StatusCode == HttpStatusCode.Forbidden)
                    return (TokenState.Unauthorized, "HTTP " + (int)resp.StatusCode);
                return (TokenState.TemporaryError, "服务器返回 HTTP " + (int)resp.StatusCode);
            }
            catch (Exception ex)
            {
                return (TokenState.TemporaryError, FriendlyNetErr(ex));
            }
        }

        private readonly ConcurrentDictionary<string, DateTime> _tokenValidatedAt = new ConcurrentDictionary<string, DateTime>();
        private readonly ConcurrentDictionary<string, SemaphoreSlim> _authLocks = new ConcurrentDictionary<string, SemaphoreSlim>(StringComparer.Ordinal);

        private SemaphoreSlim LockFor(SourceConfig cfg)
        {
            string key = !string.IsNullOrEmpty(cfg.Id) ? cfg.Id : (cfg.Host + "|" + cfg.User);
            return _authLocks.GetOrAdd(key, _ => new SemaphoreSlim(1, 1));
        }

        public void InvalidateTokenCache(SourceConfig cfg)
        {
            if (cfg == null) return;
            _tokenValidatedAt.TryRemove(cfg.Id + "|" + cfg.AccessToken, out _);
        }

        public async Task EnsureReadyAsync(SourceConfig cfg)
        {
            cfg.Host = NormHost(cfg.Host);
            if (string.IsNullOrEmpty(cfg.Host)) throw new Exception("Emby 服务器地址为空");
            var sem = LockFor(cfg);
            await sem.WaitAsync().ConfigureAwait(false);
            try
            {
                if (string.IsNullOrEmpty(cfg.AccessToken) || string.IsNullOrEmpty(cfg.EmbyUserId))
                {
                    var r = await TestAndLoginAsync(cfg, true);
                    if (!r.hasToken)
                    {
                        if (r.reason == "network") throw new Exception("Emby 服务器暂时连不上：" + r.message + "（本地已保存的登录信息未清除，网络恢复后自动重试）");
                        throw new Exception(string.IsNullOrEmpty(r.message) ? "Emby 账号密码登录失败" : r.message);
                    }
                    _tokenValidatedAt[cfg.Id + "|" + cfg.AccessToken] = DateTime.UtcNow;
                    Storage.SaveSettings();
                    return;
                }
                string tokKey = cfg.Id + "|" + cfg.AccessToken;
                DateTime lastOk;
                if (_tokenValidatedAt.TryGetValue(tokKey, out lastOk) && (DateTime.UtcNow - lastOk).TotalMinutes < 20) return;

                var chk = await ValidateTokenAsync(cfg);
                if (chk.state == TokenState.Valid)
                {
                    _tokenValidatedAt[tokKey] = DateTime.UtcNow;
                    return;
                }
                if (chk.state == TokenState.TemporaryError)
                {
                    // Network/server blip: keep using the locally saved token. Re-check after ~1 minute.
                    _tokenValidatedAt[tokKey] = DateTime.UtcNow.AddMinutes(-19);
                    Storage.Log("Emby token check temporary error (keep token, no relogin) host=" + cfg.Host + " detail=" + chk.detail);
                    return;
                }

                // Only explicit 401/403 lands here: silent re-login using the locally saved account+password.
                if (!string.IsNullOrEmpty(cfg.User) && !string.IsNullOrEmpty(cfg.Pw))
                {
                    var r = await TestAndLoginAsync(cfg, true);
                    if (r.hasToken)
                    {
                        _tokenValidatedAt[cfg.Id + "|" + cfg.AccessToken] = DateTime.UtcNow;
                        Storage.SaveSettings();
                        Storage.Log("Emby token 401/403 silent re-login ok host=" + cfg.Host);
                        return;
                    }
                    if (r.reason == "network")
                    {
                        _tokenValidatedAt[tokKey] = DateTime.UtcNow.AddMinutes(-19);
                        Storage.Log("Emby silent relogin hit network error (keep old token) host=" + cfg.Host + " detail=" + r.message);
                        return;
                    }
                    throw new Exception("Emby 账号或密码被服务器拒绝，请在「设置 → 源管理」里核对一下密码（只需改这一次，软件会自动保持登录）");
                }
                throw new Exception("Emby 登录凭证已过期且未保存账号密码，请在「设置 → 源管理」里填账号密码连一次（之后软件自动保持，不用每次登录）");
            }
            finally { sem.Release(); }
        }

        // Explicit "Test" action from Settings -> Source management.
        public async Task<(bool ok, string message)> TestSourceAsync(SourceConfig cfg)
        {
            if (cfg == null) return (false, "源不存在");
            var sw = System.Diagnostics.Stopwatch.StartNew();
            string host = NormHost(cfg.Host);
            if (string.IsNullOrEmpty(host)) return (false, "服务器地址为空");
            cfg.Host = host;
            string serverName = cfg.ServerName;
            try
            {
                using var cts = new CancellationTokenSource(10000);
                using var resp = await SendManagedAsync(cfg, () => new HttpRequestMessage(HttpMethod.Get, host + "/System/Info/Public"), cts.Token);
                if (!resp.IsSuccessStatusCode)
                    return (false, $"服务器连不上（HTTP {(int)resp.StatusCode}，{(sw.Elapsed.TotalSeconds.ToString("0.0", CultureInfo.InvariantCulture))}秒）。本地保存的登录状态未清除。");
                using (var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync(cts.Token)))
                {
                    serverName = JsonExt.Str(doc.RootElement, "ServerName");
                    if (!string.IsNullOrEmpty(serverName)) cfg.ServerName = serverName;
                }
            }
            catch (Exception ex)
            {
                return (false, $"服务器连不上（{FriendlyNetErr(ex)}，{sw.Elapsed.TotalSeconds.ToString("0.0", CultureInfo.InvariantCulture)}秒）。本地保存的登录状态未清除。");
            }

            if (!string.IsNullOrEmpty(cfg.AccessToken) && !string.IsNullOrEmpty(cfg.EmbyUserId))
            {
                var chk = await ValidateTokenAsync(cfg);
                if (chk.state == TokenState.Valid)
                    return (true, $"✓ 服务器正常，登录有效（{(string.IsNullOrEmpty(serverName) ? "Emby" : serverName)} · {sw.Elapsed.TotalSeconds.ToString("0.0", CultureInfo.InvariantCulture)}秒）");
                if (chk.state == TokenState.TemporaryError)
                    return (false, $"服务器能连上，但登录状态验证遇到网络波动（{chk.detail}，{sw.Elapsed.TotalSeconds.ToString("0.0", CultureInfo.InvariantCulture)}秒）。本地登录凭证已保留，不需要重新登录。");
            }

            // Missing token or server explicitly said 401/403: try saved account+password once.
            if (!string.IsNullOrEmpty(cfg.User) && !string.IsNullOrEmpty(cfg.Pw))
            {
                InvalidateTokenCache(cfg);
                try { await EnsureReadyAsync(cfg); } catch (Exception ex) { return (false, ex.Message); }
                if (!string.IsNullOrEmpty(cfg.AccessToken))
                {
                    var chk2 = await ValidateTokenAsync(cfg);
                    if (chk2.state == TokenState.Valid || chk2.state == TokenState.TemporaryError)
                    {
                        if (chk2.state == TokenState.Valid) _tokenValidatedAt[cfg.Id + "|" + cfg.AccessToken] = DateTime.UtcNow;
                        Storage.SaveSettings();
                        return (true, $"✓ 服务器正常，已自动完成登录（{(string.IsNullOrEmpty(serverName) ? "Emby" : serverName)} · {sw.Elapsed.TotalSeconds.ToString("0.0", CultureInfo.InvariantCulture)}秒）");
                    }
                }
            }
            return (false, $"服务器能连上，但还没有登录（{(string.IsNullOrEmpty(serverName) ? "Emby" : serverName)}）。请在「编辑」里填账号密码点连接保存一次。");
        }

        private string ImgOf(SourceConfig cfg, string id)
        {
            if (string.IsNullOrEmpty(id)) return "";
            return AppServices.Img.ProxyUrl($"{cfg.Host}/Items/{id}/Images/Primary?maxHeight=600&api_key={Uri.EscapeDataString(cfg.AccessToken)}");
        }

        public async Task<List<UnifiedItem>> SearchAsync(SourceConfig cfg, string wd)
        {
            var r = await SearchStatusAsync(cfg, wd);
            return r.items;
        }

        public async Task<(List<UnifiedItem> items, bool failed)> SearchStatusAsync(SourceConfig cfg, string wd)
        {
            var list = new List<UnifiedItem>();
            try
            {
                await EnsureReadyAsync(cfg);
                string url = $"{cfg.Host}/Users/{cfg.EmbyUserId}/Items?searchTerm={Uri.EscapeDataString(wd)}&IncludeItemTypes=Movie,Series&Recursive=true&Fields=ProductionYear,Overview,ChildCount&Limit=30";
                using var resp = await SendManagedAsync(cfg, () =>
                {
                    var req = new HttpRequestMessage(HttpMethod.Get, url);
                    AddAuthHeader(req, cfg, true);
                    return req;
                });
                if (resp.StatusCode == HttpStatusCode.Unauthorized || resp.StatusCode == HttpStatusCode.Forbidden) InvalidateTokenCache(cfg);
                if (!resp.IsSuccessStatusCode) return (list, true);
                string txt = await resp.Content.ReadAsStringAsync();
                using var doc = JsonDocument.Parse(txt);
                if (doc.RootElement.TryGetProperty("Items", out var arr) && arr.ValueKind == JsonValueKind.Array)
                {
                    foreach (var it in arr.EnumerateArray()) list.Add(MapItem(cfg, it));
                }
                return (list, false);
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception ex) { Storage.Log("Emby search err: " + ex.Message); return (list, true); }
        }

        public async Task<List<(string id, string name, string type)>> GetViewsAsync(SourceConfig cfg)
        {
            var list = new List<(string, string, string)>();
            await EnsureReadyAsync(cfg);
            string url = $"{cfg.Host}/Users/{cfg.EmbyUserId}/Views";
            using var resp = await SendManagedAsync(cfg, () =>
            {
                var req = new HttpRequestMessage(HttpMethod.Get, url);
                AddAuthHeader(req, cfg, true);
                return req;
            });
            if (!resp.IsSuccessStatusCode) return list;
            using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync());
            if (doc.RootElement.TryGetProperty("Items", out var arr) && arr.ValueKind == JsonValueKind.Array)
            {
                foreach (var it in arr.EnumerateArray())
                {
                    string id = JsonExt.Str(it, "Id");
                    string name = JsonExt.Str(it, "Name");
                    string type = JsonExt.Str(it, "CollectionType");
                    if (!string.IsNullOrEmpty(id) && !string.IsNullOrEmpty(name)) list.Add((id, name, type));
                }
            }
            return list;
        }

        // Real Emby library view with server-side pagination (ParentId = viewId)
        public async Task<(List<UnifiedItem> items, bool hasMore)> GetViewItemsAsync(SourceConfig cfg, string viewId, int page, int limit = 48)
        {
            var list = new List<UnifiedItem>();
            await EnsureReadyAsync(cfg);
            if (page < 1) page = 1;
            int startIndex = (page - 1) * limit;
            string url = $"{cfg.Host}/Users/{cfg.EmbyUserId}/Items?ParentId={Uri.EscapeDataString(viewId)}&IncludeItemTypes=Movie,Series&Recursive=true&Fields=ProductionYear,Overview,ChildCount,Genres,BackdropImageTags&SortBy=DateCreated,SortName&SortOrder=Descending&StartIndex={startIndex}&Limit={limit}";
            using var resp = await SendManagedAsync(cfg, () =>
            {
                var req = new HttpRequestMessage(HttpMethod.Get, url);
                AddAuthHeader(req, cfg, true);
                return req;
            });
            if (!resp.IsSuccessStatusCode) return (list, false);
            using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync());
            int total = 0;
            if (doc.RootElement.TryGetProperty("TotalRecordCount", out var tr) && tr.ValueKind == JsonValueKind.Number) int.TryParse(tr.ToString(), out total);
            if (doc.RootElement.TryGetProperty("Items", out var arr) && arr.ValueKind == JsonValueKind.Array)
            {
                foreach (var it in arr.EnumerateArray()) list.Add(MapItem(cfg, it));
            }
            bool hasMore = total > 0 ? (startIndex + list.Count) < total : (list.Count >= limit);
            return (list, hasMore);
        }

        public async Task<List<UnifiedItem>> GetLibraryAsync(SourceConfig cfg, string libName)
        {
            var r = await GetLibraryAsync(cfg, libName, 1, 48);
            return r.items;
        }

        public async Task<(List<UnifiedItem> items, bool hasMore)> GetLibraryAsync(SourceConfig cfg, string libName, int page, int limit)
        {
            var list = new List<UnifiedItem>();
            bool hasMore = false;
            if (page < 1) page = 1;
            int startIndex = (page - 1) * limit;
            try
            {
                await EnsureReadyAsync(cfg);
                string types = libName == "电影库" ? "Movie" : (libName == "剧集库" ? "Series" : "Movie,Series");
                string extra = libName == "动漫库" ? "&Genres=Animation" : "";
                string url = $"{cfg.Host}/Users/{cfg.EmbyUserId}/Items?IncludeItemTypes={types}&Recursive=true&Fields=ProductionYear,Overview,ChildCount,BackdropImageTags&SortBy=DateCreated&SortOrder=Descending&StartIndex={startIndex}&Limit={limit}{extra}";
                using var resp = await SendManagedAsync(cfg, () =>
                {
                    var req = new HttpRequestMessage(HttpMethod.Get, url);
                    AddAuthHeader(req, cfg, true);
                    return req;
                });
                if (!resp.IsSuccessStatusCode) return (list, false);
                string txt = await resp.Content.ReadAsStringAsync();
                using var doc = JsonDocument.Parse(txt);
                int total = 0;
                if (doc.RootElement.TryGetProperty("TotalRecordCount", out var tr) && tr.ValueKind == JsonValueKind.Number) int.TryParse(tr.ToString(), out total);
                if (doc.RootElement.TryGetProperty("Items", out var arr) && arr.ValueKind == JsonValueKind.Array)
                {
                    foreach (var it in arr.EnumerateArray()) list.Add(MapItem(cfg, it));
                }
                hasMore = total > 0 ? (startIndex + list.Count) < total : (list.Count >= limit);
            }
            catch (Exception ex) { Storage.Log("Emby lib err: " + ex.Message); }
            return (list, hasMore);
        }

        private UnifiedItem MapItem(SourceConfig cfg, JsonElement it)
        {
            string id = JsonExt.Str(it, "Id");
            string name = JsonExt.Str(it, "Name");
            string type = JsonExt.Str(it, "Type");
            string year = it.ValueKind == JsonValueKind.Object && it.TryGetProperty("ProductionYear", out var y) ? y.ToString() : "";
            string ov = JsonExt.Str(it, "Overview");
            string pic = ImgOf(cfg, id);
            string bd = "";
            if (id.Length > 0 && it.ValueKind == JsonValueKind.Object && it.TryGetProperty("BackdropImageTags", out var btags) && btags.ValueKind == JsonValueKind.Array && btags.GetArrayLength() > 0)
            {
                bd = AppServices.Img.ProxyUrl($"{cfg.Host}/Items/{id}/Images/Backdrop?maxWidth=1280&quality=90&api_key={Uri.EscapeDataString(cfg.AccessToken)}");
            }
            bool isMovie = type == "Movie";
            int childCount = JsonExt.Int(it, "ChildCount", 0);
            bool isSeries = type == "Series";
            string sub = (isMovie ? "电影" : "剧集") + (year.Length > 0 ? " · " + year : "");
            return new UnifiedItem
            {
                Key = cfg.Id + "|" + cfg.Id + "|" + id,
                Title = name, Name = name,
                Pic = pic, Poster = pic, Backdrop = bd,
                Sub = sub, Rem = year, Year = year, Badge = childCount > 0 && isSeries ? ("共" + childCount + "集") : (isMovie ? "电影" : ""),
                Kind = isMovie ? "movie" : "series", TotalEp = isMovie ? 1 : (childCount > 0 ? childCount : 0),
                Desc = ov,
                SourceId = cfg.Id, SiteKey = cfg.Id, SiteName = string.IsNullOrEmpty(cfg.ServerName) ? cfg.Name : cfg.ServerName, SiteGroup = "netfree",
                VodId = id, Cat = sub
            };
        }

        private readonly ConcurrentDictionary<string, Dictionary<string, JsonElement>> _msCache = new ConcurrentDictionary<string, Dictionary<string, JsonElement>>();

        public async Task<VodDetail> DetailAsync(SourceConfig cfg, string itemId)
        {
            await EnsureReadyAsync(cfg);
            string url = $"{cfg.Host}/Users/{cfg.EmbyUserId}/Items/{itemId}?Fields=Overview,Genres,MediaSources,ProductionYear";
            using var resp = await SendManagedAsync(cfg, () =>
            {
                var req = new HttpRequestMessage(HttpMethod.Get, url);
                AddAuthHeader(req, cfg, true);
                return req;
            });
            string txt = await resp.Content.ReadAsStringAsync();
            if (!resp.IsSuccessStatusCode) throw new Exception("读取 Emby 条目失败 HTTP " + (int)resp.StatusCode);
            using var doc = JsonDocument.Parse(txt);
            var root = doc.RootElement;
            string type = JsonExt.Str(root, "Type");
            string name = JsonExt.Str(root, "Name");
            string ov = JsonExt.Str(root, "Overview");
            string year = root.TryGetProperty("ProductionYear", out var yEl) ? yEl.ToString() : "";

            var vd = new VodDetail
            {
                VodId = itemId,
                Name = name,
                Pic = $"{cfg.Host}/Items/{itemId}/Images/Primary?maxHeight=600&api_key={Uri.EscapeDataString(cfg.AccessToken)}",
                Intro = ov,
                Year = year,
                Remarks = year
            };

            var msDict = new Dictionary<string, JsonElement>();
            _msCache[cfg.Id + ":" + itemId] = msDict;

            if (type == "Movie")
            {
                vd.Remarks = string.IsNullOrEmpty(year) ? "电影" : (year + " · 电影");
                if (root.TryGetProperty("MediaSources", out var msArr) && msArr.ValueKind == JsonValueKind.Array)
                {
                    int mi = 1;
                    foreach (var ms in msArr.EnumerateArray())
                    {
                        string msId = JsonExt.Str(ms, "Id");
                        string msName = JsonExt.Str(ms, "Name");
                        string container = JsonExt.Str(ms, "Container").ToUpperInvariant();
                        long size = 0;
                        if (ms.TryGetProperty("Size", out var sz) && sz.ValueKind == JsonValueKind.Number) long.TryParse(sz.ToString(), out size);
                        int height = 0; int width = 0;
                        if (ms.TryGetProperty("MediaStreams", out var streams) && streams.ValueKind == JsonValueKind.Array)
                        {
                            foreach (var st in streams.EnumerateArray())
                            {
                                if (JsonExt.Str(st, "Type") == "Video")
                                {
                                    if (st.TryGetProperty("Height", out var hEl)) int.TryParse(hEl.ToString(), out height);
                                    if (st.TryGetProperty("Width", out var wEl)) int.TryParse(wEl.ToString(), out width);
                                    break;
                                }
                            }
                            // cache MediaSource clone for subtitles
                            try { msDict[msId] = ms.Clone(); } catch { }
                        }
                        // r48l: tier from BOTH dims — 3840x1600 scope 4K used to collapse to "1080P" by height alone.
                        // Same mapping the pixel prober uses, so the nominal tag can never disagree with a real probe of those dims.
                        string tag = width > 0
                            ? QualityProbe.QualityFromLongSide(width, height)
                            : (height >= 2000 ? "4K" : (height >= 1000 ? "1080P" : (height >= 700 ? "720P" : (height > 0 ? height + "P" : ""))));
                        string szTxt = size > 0 ? $" · {(size / 1073741824.0):0.##}GB" : "";
                        string lineName = $"{(string.IsNullOrEmpty(tag) ? "原画" : tag + "原画")}{szTxt}" + (!string.IsNullOrEmpty(container) ? $" ({container})" : "");
                        string flag = "emby_ms_" + mi;
                        vd.Lines.Add(new RawLine
                        {
                            Flag = flag, Name = lineName, IsFree = true,
                            Eps = new List<RawEp> { new RawEp { Name = "正片", PlayId = itemId + "|" + msId + "|" + lineName, Number = "正片" } }
                        });
                        mi++;
                    }
                }
                if (vd.Lines.Count == 0)
                {
                    vd.Lines.Add(new RawLine { Flag = "emby_default", Name = "Emby 原画", IsFree = true, Eps = new List<RawEp> { new RawEp { Name = "正片", PlayId = itemId + "||", Number = "正片" } } });
                }
            }
            else
            {
                string epUrl = $"{cfg.Host}/Shows/{itemId}/Episodes?UserId={cfg.EmbyUserId}&Fields=MediaSources&Limit=2000";
                using var epResp = await SendManagedAsync(cfg, () =>
                {
                    var epReq = new HttpRequestMessage(HttpMethod.Get, epUrl);
                    AddAuthHeader(epReq, cfg, true);
                    return epReq;
                });
                string epTxt = await epResp.Content.ReadAsStringAsync();
                var line = new RawLine { Flag = "emby_series", Name = "剧集原画（直连）", IsFree = true };
                int idx = 1;
                if (epResp.IsSuccessStatusCode)
                {
                    using var epDoc = JsonDocument.Parse(epTxt);
                    if (epDoc.RootElement.TryGetProperty("Items", out var arr) && arr.ValueKind == JsonValueKind.Array)
                    {
                        var epsList = arr.EnumerateArray().ToList();
                        epsList.Sort((a, b) =>
                        {
                            int sa = JsonExt.Int(a, "ParentIndexNumber", 1), sb = JsonExt.Int(b, "ParentIndexNumber", 1);
                            if (sa != sb) return sa.CompareTo(sb);
                            return JsonExt.Int(a, "IndexNumber", 0).CompareTo(JsonExt.Int(b, "IndexNumber", 0));
                        });
                        foreach (var ep in epsList)
                        {
                            string eid = JsonExt.Str(ep, "Id");
                            int ino = JsonExt.Int(ep, "IndexNumber", idx);
                            string ename = JsonExt.Str(ep, "Name");
                            string msId = "";
                            if (ep.TryGetProperty("MediaSources", out var ms) && ms.ValueKind == JsonValueKind.Array && ms.GetArrayLength() > 0)
                            {
                                msId = JsonExt.Str(ms[0], "Id");
                                try { msDict[eid + ":" + msId] = ms[0].Clone(); } catch { }
                                // Also index by episode id so PlayAsync (which only knows videoId=eid) hits this cache
                                _msCache[cfg.Id + ":" + eid] = msDict;
                            }
                            string numTxt = ino > 0 ? ino.ToString() : idx.ToString();
                            string label = numTxt;
                            line.Eps.Add(new RawEp { Name = string.IsNullOrEmpty(ename) ? ("第" + idx + "集") : ename, PlayId = eid + "|" + msId + "|" + numTxt, Number = label });
                            idx++;
                        }
                    }
                }
                vd.Remarks = string.IsNullOrEmpty(year) ? "剧集" : (year + " · 共" + line.Eps.Count + "集");
                if (line.Eps.Count > 0) vd.Lines.Add(line);
            }
            return vd;
        }

        public async Task<ResolvedPlay> PlayAsync(SourceConfig cfg, string flag, string playId, CancellationToken ct = default)
        {
            await EnsureReadyAsync(cfg);
            var parts = (playId ?? "").Split('|');
            string videoId = parts.Length > 0 ? parts[0] : "";
            string msId = parts.Length > 1 ? parts[1] : "";
            if (string.IsNullOrEmpty(videoId)) throw new Exception("Emby 播放 ID 为空");

            string url = $"{cfg.Host}/Videos/{videoId}/stream?Static=true&api_key={Uri.EscapeDataString(cfg.AccessToken)}";
            if (!string.IsNullOrEmpty(msId)) url += "&MediaSourceId=" + Uri.EscapeDataString(msId);

            var rp = new ResolvedPlay { Url = url, EpName = parts.Length > 2 ? parts[2] : "" };
            rp.Headers["User-Agent"] = "Maoying/1.0";

            // Find subtitles from cached MediaSources or fetch item
            try
            {
                JsonElement foundMs = default;
                bool hasMs = false;
                if (_msCache.TryGetValue(cfg.Id + ":" + videoId, out var d))
                {
                    string k2 = videoId + ":" + msId;
                    if (d.TryGetValue(k2, out var m1)) { foundMs = m1; hasMs = true; }
                    else if (!string.IsNullOrEmpty(msId) && d.TryGetValue(msId, out var m2)) { foundMs = m2; hasMs = true; }
                    else { foreach (var kv in d) { foundMs = kv.Value; hasMs = true; break; } }
                }
                if (!hasMs)
                {
                    string iu = $"{cfg.Host}/Users/{cfg.EmbyUserId}/Items/{videoId}?Fields=MediaSources";
                    using var iresp = await SendManagedAsync(cfg, () =>
                    {
                        var ireq = new HttpRequestMessage(HttpMethod.Get, iu);
                        AddAuthHeader(ireq, cfg, true);
                        return ireq;
                    }, ct);
                    if (iresp.IsSuccessStatusCode)
                    {
                        using var idoc = JsonDocument.Parse(await iresp.Content.ReadAsStringAsync());
                        if (idoc.RootElement.TryGetProperty("MediaSources", out var msa) && msa.ValueKind == JsonValueKind.Array)
                        {
                            foreach (var ms in msa.EnumerateArray())
                            {
                                if (msId == "" || JsonExt.Str(ms, "Id") == msId) { foundMs = ms.Clone(); hasMs = true; break; }
                            }
                        }
                    }
                }
                if (hasMs && foundMs.TryGetProperty("MediaStreams", out var streams) && streams.ValueKind == JsonValueKind.Array)
                {
                    int si = 0;
                    foreach (var st in streams.EnumerateArray())
                    {
                        int index = JsonExt.Int(st, "Index", si);
                        si++;
                        // r40: Emby MediaStreams carries the real file resolution — badge comes free, no stream probe.
                        if (JsonExt.Str(st, "Type") == "Video")
                        {
                            int vw = JsonExt.Int(st, "Width", 0), vh = JsonExt.Int(st, "Height", 0);
                            if (vw > 0 && vh > 0) { rp.RealWidth = vw; rp.RealHeight = vh; }
                            long br = 0;
                            if (foundMs.ValueKind == JsonValueKind.Object && foundMs.TryGetProperty("Bitrate", out var brEl) && brEl.ValueKind == JsonValueKind.Number && brEl.TryGetInt64(out br) && br > 0)
                                rp.RealBitrateMbps = Math.Round(br / 1000000.0, 2);
                        }
                        if (JsonExt.Str(st, "Type") != "Subtitle") continue;
                        string lang = JsonExt.Str(st, "Language");
                        string disp = JsonExt.Str(st, "DisplayTitle");
                        string label = !string.IsNullOrEmpty(disp) ? disp : (!string.IsNullOrEmpty(lang) ? lang : ("字幕" + index));
                        string msidForUrl = string.IsNullOrEmpty(msId) ? JsonExt.Str(foundMs, "Id") : msId;
                        string subUrl = $"{cfg.Host}/Videos/{videoId}/{msidForUrl}/Subtitles/{index}/Stream.vtt?api_key={Uri.EscapeDataString(cfg.AccessToken)}";
                        rp.Subtitles.Add(new SubTitleItem { Name = label, Url = subUrl });
                    }
                }
            }
            catch (Exception ex) { Storage.Log("Emby sub list err: " + ex.Message); }

            return rp;
        }
    }
}
