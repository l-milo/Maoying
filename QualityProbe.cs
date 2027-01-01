using System;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO;
using System.Collections.Generic;
using System.Linq;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace PlayerShell
{
    public static class QualityProbe
    {
        private struct QVal
        {
            public string Label;
            public int Score;
            public bool Real;
            public double Mbps;
            public int Width;
            public int Height;
        }

        private static readonly ConcurrentDictionary<string, QVal> _probedByLine = new ConcurrentDictionary<string, QVal>();

        // Allow adjacent letters/digits (VIP4K, 4K3, 自建4K) — only SD requires token boundaries to avoid URL false positives.
        private static readonly Regex Re4K = new Regex(@"(?i)(?:4k|2160p)", RegexOptions.Compiled);
        // r56: one UA identity for the probe HTTP clients and probe mpv instances — same as the playback default
        // in MpvPlayerForm. A UA-filtering site used to pass the Chrome-UA precheck and then fail the empty-UA
        // mpv decode ("可播但测不出"); per-line headers can still override via ProbePixelsAsync.
        public const string ChromeUa = "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/126.0.0.0 Safari/537.36";
        private static readonly Regex Re2K = new Regex(@"(?i)(?:2k|1440p)", RegexOptions.Compiled);
        private static readonly Regex Re1080 = new Regex(@"(?i)(?:1080p|fhd)", RegexOptions.Compiled);
        private static readonly Regex ReBluray1080 = new Regex(@"(?:蓝光|超清)", RegexOptions.Compiled);
        private static readonly Regex Re720 = new Regex(@"(?i)(?:720p|(?<![a-z0-9])hd(?![a-z0-9])|高清)", RegexOptions.Compiled);
        private static readonly Regex Re480 = new Regex(@"(?i)(?:480p|(?<![a-z0-9])sd(?![a-z0-9]))", RegexOptions.Compiled);
        private static readonly Regex Regex_Uhd = new Regex(@"(?i)uhd", RegexOptions.Compiled);
        private static readonly Regex ReRaw = new Regex(@"(原画|原盘)", RegexOptions.Compiled);
        private static readonly Regex ReRemEp = new Regex(@"(\d{1,4})\s*集", RegexOptions.Compiled);
        private static readonly Regex ReB64Path = new Regex(@"[A-Za-z0-9\-_]{16,2000}", RegexOptions.Compiled);
        private static readonly Regex ReEpSxx = new Regex(@"(?i)S\d{1,2}E0*1(?!\d)", RegexOptions.Compiled);
        private static readonly Regex ReEpE1 = new Regex(@"(?i)(?:^|[\s._\-\[\(])E0*1(?!\d)", RegexOptions.Compiled);
        private static readonly Regex ReEpCn1 = new Regex(@"第\s*0*1\s*[集话]", RegexOptions.Compiled);

        public static int QualityScoreOf(string label)
        {
            switch (label)
            {
                case "4K": return 4000;
                case "2K": return 2000;
                case "1080P": return 1080;
                case "原画": return 2000;
                case "720P": return 720;
                case "480P": return 480;
                default: return 0;
            }
        }

        public static bool IsStandardProbedLabel(string label)
        {
            return label == "4K" || label == "2K" || label == "1080P" || label == "720P" || label == "480P";
        }

        // Pure predicate used by disk cache cleaner + selftest (non-standard legacy labels like 608P are dropped).
        public static bool IsFreshStandardCacheEntry(string label, long ticks, long nowUtcTicks)
        {
            if (!IsStandardProbedLabel(label)) return false;
            if (ticks <= 0 || nowUtcTicks - ticks > CacheMaxAgeTicks || ticks - nowUtcTicks > TimeSpan.TicksPerHour) return false;
            return true;
        }

        public static string QualityFromLongSide(int w, int h)
        {
            int m = Math.Max(w, h);
            int s = Math.Min(w, h);
            if (m <= 0 || s <= 0) return "";
            if (m >= 3600 || s >= 2000) return "4K";
            if (m >= 2400 || s >= 1300) return "2K";
            if (m >= 1800 || s >= 800) return "1080P";
            if (m >= 1024 || s >= 560) return "720P";
            if (m >= 760 || s >= 420) return "480P";
            return "";
        }

        // r48l: still-image codecs are never film frames (MKV covers mux as plain video tracks without image flags).
        public static bool IsImageLikeCodec(string codec)
        {
            if (string.IsNullOrEmpty(codec)) return false;
            var c = codec.ToLowerInvariant();
            return c.Contains("jpeg") || c.Contains("mjpg") || c.Contains("png") || c.Contains("gif") || c.Contains("bmp")
                || c.Contains("webp") || c.Contains("tiff") || c.Contains("pict");
        }

        // r48l: pure pick of the film track among mpv video-track entries. Skips still-image tracks (image/albumart
        // flag or image-like codec) and portrait entries (posters); returns the largest-AREA landscape track, or
        // (0,0) when only poster-like tracks exist — no tier is guessed for a poster.
        public static (int w, int h) PickFilmTrack(List<(int w, int h, bool image, string codec)> tracks)
        {
            int bw = 0, bh = 0; long bArea = 0;
            if (tracks != null)
            {
                foreach (var t in tracks)
                {
                    if (t.image || t.w < 240 || t.h < 200) continue;
                    if (IsImageLikeCodec(t.codec)) continue;
                    if (t.w < t.h) continue;
                    long area = (long)t.w * t.h;
                    if (area > bArea) { bArea = area; bw = t.w; bh = t.h; }
                }
            }
            return (bw, bh);
        }

        public static string LineKey(string sourceId, string flag, IList<RawEp> eps)
        {
            // r54: keep the full PlayId — truncating at 160 chars let distinct long-tail videos collide on one cache key.
            string first = (eps != null && eps.Count > 0) ? (eps[0].PlayId ?? "") : "";
            return (sourceId ?? "") + "|" + (flag ?? "") + "|" + first;
        }

        public class ProbedDiskEntry { public string Label { get; set; } = ""; public int Score { get; set; } public double Mbps { get; set; } public int Width { get; set; } public int Height { get; set; } public long Ticks { get; set; } public int V { get; set; } }
        private static int _diskCacheLoaded = 0;
        private static readonly object _diskSaveGate = new object();
        private static System.Threading.Timer _diskSaveTimer = null;
        private static readonly ConcurrentDictionary<string, QVal> _probedByUrl = new ConcurrentDictionary<string, QVal>(StringComparer.Ordinal);
        private static readonly ConcurrentDictionary<string, long> _probedUtcTicks = new ConcurrentDictionary<string, long>();
        private static readonly ConcurrentDictionary<string, SemaphoreSlim> _urlLocks = new ConcurrentDictionary<string, SemaphoreSlim>(StringComparer.Ordinal);
        private const long CacheMaxAgeTicks = 24L * 3600 * 10000000; // 24h
        private const int ProbeCacheVersion = 3; // r54: key identity change (full PlayId + stable query digest) invalidates all pre-r54 entries

        private static string ProbeCachePath { get { try { return System.IO.Path.Combine(Storage.DataDir, "probe_cache.json"); } catch { return ""; } } }

        private static void EnsureDiskCacheLoaded()
        {
            if (Interlocked.CompareExchange(ref _diskCacheLoaded, 1, 0) != 0) return;
            try
            {
                string p = ProbeCachePath;
                if (string.IsNullOrEmpty(p) || !System.IO.File.Exists(p)) return;
                var d = JsonSerializer.Deserialize<Dictionary<string, ProbedDiskEntry>>(System.IO.File.ReadAllText(p));
                if (d == null) return;
                long now = DateTime.UtcNow.Ticks;
                foreach (var kv in d)
                {
                    if (kv.Value == null || kv.Value.V != ProbeCacheVersion || !IsFreshStandardCacheEntry(kv.Value.Label, kv.Value.Ticks, now)) continue;
                    string stdL = kv.Value.Label;
                    int stdS = QualityScoreOf(stdL);
                    _probedByLine[kv.Key] = new QVal { Label = stdL, Score = stdS, Real = true, Mbps = kv.Value.Mbps, Width = kv.Value.Width, Height = kv.Value.Height };
                    _probedUtcTicks[kv.Key] = kv.Value.Ticks;
                }
            }
            catch { }
        }

        private static void ScheduleDiskSave()
        {
            lock (_diskSaveGate)
            {
                if (_diskSaveTimer == null) _diskSaveTimer = new System.Threading.Timer(_ => FlushDiskSave(), null, 4000, System.Threading.Timeout.Infinite);
                else _diskSaveTimer.Change(4000, System.Threading.Timeout.Infinite);
            }
        }

        private static void FlushDiskSave()
        {
            try
            {
                string p = ProbeCachePath;
                if (string.IsNullOrEmpty(p)) return;
                var d = new Dictionary<string, ProbedDiskEntry>();
                long nowT = DateTime.UtcNow.Ticks;
                foreach (var kv in _probedByLine)
                {
                    long t0;
                    if (!_probedUtcTicks.TryGetValue(kv.Key, out t0)) t0 = nowT;
                    if (nowT - t0 > CacheMaxAgeTicks) continue;
                    d[kv.Key] = new ProbedDiskEntry { Label = kv.Value.Label, Score = kv.Value.Score, Mbps = kv.Value.Mbps, Width = kv.Value.Width, Height = kv.Value.Height, Ticks = t0, V = ProbeCacheVersion };
                }
                string dir = System.IO.Path.GetDirectoryName(p);
                if (!string.IsNullOrEmpty(dir)) System.IO.Directory.CreateDirectory(dir);
                string tmp = p + ".tmp";
                System.IO.File.WriteAllText(tmp, JsonSerializer.Serialize(d));
                if (System.IO.File.Exists(p)) System.IO.File.Delete(p);
                System.IO.File.Move(tmp, p);
            }
            catch { }
        }

        // r54: query params that rotate per request (signatures / expiry / tokens) must not fragment the URL cache,
        // but identity params (id / vid / fid / file / …) must NEVER be dropped — otherwise two different videos on
        // the same path share one probed quality. Stable (non-volatile) params are digested into the cache key.
        private static readonly HashSet<string> VolatileUrlQueryKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "sign", "signature", "sig", "token", "key", "auth", "auth_key", "auth_key_expires", "wssecret",
            "wstime", "t", "st", "exp", "expires", "expire", "deadline", "timeout", "nonce", "timestamp"
        };

        public static string UrlCacheKey(string url)
        {
            try
            {
                var u = new Uri(url);
                string p = u.AbsolutePath ?? "";
                // Only share cache across signed URLs that have a deep, specific file path (>=2 segments and >=14 chars).
                // Root-level short tokens must use full URL so different videos never get mixed up.
                int segs = p.Split(new char[] { '/' }, StringSplitOptions.RemoveEmptyEntries).Length;
                if (p.Length >= 14 && segs >= 2)
                {
                    var stable = new List<string>();
                    string q = u.Query ?? "";
                    if (q.Length > 1)
                    {
                        foreach (var part in q.Substring(1).Split('&'))
                        {
                            if (string.IsNullOrEmpty(part)) continue;
                            int eq = part.IndexOf('=');
                            string k = eq < 0 ? part : part.Substring(0, eq);
                            if (string.IsNullOrEmpty(k) || VolatileUrlQueryKeys.Contains(k)) continue;
                            stable.Add(k.ToLowerInvariant() + "=" + (eq < 0 ? "" : part.Substring(eq + 1)));
                        }
                    }
                    if (stable.Count == 0) return u.Host.ToLowerInvariant() + p.ToLowerInvariant();
                    stable.Sort(StringComparer.Ordinal);
                    using (var sha = System.Security.Cryptography.SHA256.Create())
                    {
                        var hash = sha.ComputeHash(System.Text.Encoding.UTF8.GetBytes(string.Join("&", stable)));
                        var sb = new System.Text.StringBuilder(12);
                        for (int i = 0; i < 6; i++) sb.Append(hash[i].ToString("x2"));
                        return u.Host.ToLowerInvariant() + p.ToLowerInvariant() + "|" + sb.ToString();
                    }
                }
                return u.ToString();
            }
            catch { return url ?? ""; }
        }

        public static void RememberProbed(string key, string label, int score, double mbps = 0, int w = 0, int h = 0)
        {
            EnsureDiskCacheLoaded();
            if (string.IsNullOrEmpty(key) || !IsStandardProbedLabel(label)) return;
            score = QualityScoreOf(label);
            if (_probedByLine.Count > 8000) TrimProbedOldest(2000);
            _probedByLine[key] = new QVal { Label = label, Score = score, Real = true, Mbps = mbps, Width = w, Height = h };
            _probedUtcTicks[key] = DateTime.UtcNow.Ticks;
            ScheduleDiskSave();
        }

        // r36: trim oldest entries by tick instead of nuking the whole cache (keeps tick table in sync)
        private static void TrimProbedOldest(int removeCount)
        {
            try
            {
                foreach (var kv in _probedUtcTicks.ToArray().OrderBy(kv => kv.Value).Take(Math.Max(1, removeCount)))
                {
                    _probedByLine.TryRemove(kv.Key, out _);
                    _probedUtcTicks.TryRemove(kv.Key, out _);
                }
            }
            catch { }
        }

        // r18: update ONLY the speed field of an existing probed scorebook entry, preserving label/width/height.
        public static void RememberProbedSpeedOnly(string key, double mbps)
        {
            if (string.IsNullOrEmpty(key) || mbps <= 0.01) return;
            EnsureDiskCacheLoaded();
            QVal v;
            if (_probedByLine.TryGetValue(key, out v) && IsStandardProbedLabel(v.Label))
            {
                _probedByLine[key] = new QVal { Label = v.Label, Score = v.Score, Real = true, Mbps = mbps, Width = v.Width, Height = v.Height };
                ScheduleDiskSave();
            }
        }

        // 查缓存成绩的公共入口：确保磁盘缓存已载入 + 命中且是标准档才算有效。
        private static bool TryGetProbedVal(string key, out QVal v)
        {
            EnsureDiskCacheLoaded();
            if (!_probedByLine.TryGetValue(key, out v) || !IsStandardProbedLabel(v.Label)) return false;
            // r54: memory reads enforce the same validity as the disk cleaner — no stale (24h+) or future-dated entry.
            if (!_probedUtcTicks.TryGetValue(key, out var t)) return false;
            return IsFreshStandardCacheEntry(v.Label, t, DateTime.UtcNow.Ticks);
        }

        public static bool IsProbed(string key, out string label, out int score, out double mbps)
        {
            label = ""; score = 0; mbps = 0;
            if (!TryGetProbedVal(key, out var v)) return false;
            label = v.Label; score = QualityScoreOf(v.Label); mbps = v.Mbps;
            return true;
        }

        public static bool TryGetProbedDetail(string key, out string label, out int score, out double mbps, out int w, out int h)
        {
            label = ""; score = 0; mbps = 0; w = 0; h = 0;
            if (!TryGetProbedVal(key, out var v)) return false;
            label = v.Label; score = QualityScoreOf(v.Label); mbps = v.Mbps; w = v.Width; h = v.Height;
            return true;
        }

        // r54: selftest hook — memory read must reject stale (24h+) and future-dated entries, accept fresh ones.
        public static bool MemoryCacheExpirySelfProbe()
        {
            string k = "r54_expiry_selfprobe_key";
            try
            {
                RememberProbed(k, "1080P", 0, 0, 1920, 1080);
                long now = DateTime.UtcNow.Ticks;
                _probedUtcTicks[k] = now - CacheMaxAgeTicks - TimeSpan.TicksPerSecond; // >24h old
                if (IsProbed(k, out _, out _, out _)) return false;
                _probedUtcTicks[k] = now + TimeSpan.TicksPerHour * 2; // future clock-skew guard
                if (IsProbed(k, out _, out _, out _)) return false;
                _probedUtcTicks[k] = now - TimeSpan.TicksPerMinute;   // fresh
                return IsProbed(k, out _, out var sc, out _) && sc == QualityScoreOf("1080P");
            }
            finally { _probedByLine.TryRemove(k, out _); _probedUtcTicks.TryRemove(k, out _); }
        }

        private static string DecodeIdentityPath(string playId)
        {
            if (string.IsNullOrEmpty(playId) || playId.IndexOf('*') < 0) return "";
            try
            {
                var parts = playId.Split('*');
                string tail = parts[parts.Length - 1].Trim();
                if (tail.Length < 16 || tail.Length > 2000 || !ReB64Path.IsMatch(tail)) return "";
                string b64 = tail.Replace('-', '+').Replace('_', '/');
                int pad = (4 - (b64.Length % 4)) % 4;
                b64 += new string('=', pad);
                byte[] raw = Convert.FromBase64String(b64);
                string txt = Encoding.UTF8.GetString(raw);
                if (string.IsNullOrEmpty(txt) || txt[0] != '{') return "";
                using (var doc = JsonDocument.Parse(txt))
                {
                    if (doc.RootElement.ValueKind == JsonValueKind.Object && doc.RootElement.TryGetProperty("path", out var p))
                        return p.GetRawText();
                }
            }
            catch { }
            return "";
        }

        private static (string label, int score) TokenQuality(string s)
        {
            if (string.IsNullOrEmpty(s)) return ("", 0);
            if (s.Contains("超高清") || Regex_Uhd.IsMatch(s)) return ("4K", 4000); // r51c: UHD 站标=4K（须先于「高清」判断）
            if (Re4K.IsMatch(s)) return ("4K", 4000);
            if (Re2K.IsMatch(s)) return ("2K", 2000);
            if (Re1080.IsMatch(s)) return ("1080P", 1080);
            if (ReBluray1080.IsMatch(s)) return ("1080P", 1080); // 蓝光/超清 treated as nominal 1K (1080P), never unlabeled
            if (Re720.IsMatch(s)) return ("720P", 720);
            if (Re480.IsMatch(s)) return ("480P", 480);
            return ("", 0);
        }

        // Pure nominal inference from flag/name + sample ep names — takes max numeric tier from BOTH sources (never masks line flag 4K).
        public static (string label, int score) InferNominalQuality(string flag, string name, IList<RawEp> eps)
        {
            int bestS = 0;
            string bestL = "";
            string ln = ((flag ?? "") + " " + (name ?? "")).Trim();
            var lq = TokenQuality(ln);
            if (lq.score > bestS) { bestS = lq.score; bestL = lq.label; }

            if (eps != null && eps.Count > 0)
            {
                var idxSet = new SortedSet<int>();
                idxSet.Add(0);
                if (eps.Count > 1) idxSet.Add(1);
                if (eps.Count > 2) idxSet.Add(eps.Count / 2);
                for (int k = Math.Max(0, eps.Count - 4); k < eps.Count; k++) idxSet.Add(k);
                foreach (int i in idxSet)
                {
                    var ep = eps[i];
                    string sample = (ep != null ? ep.Name : "") + " " + DecodeIdentityPath(ep != null ? ep.PlayId : "");
                    var q = TokenQuality(sample);
                    if (q.score > bestS) { bestS = q.score; bestL = q.label; }
                }
            }
            if (bestS > 0) return (bestL, bestS);
            if (ReRaw.IsMatch(ln)) return ("原画", 2000);
            return ("", 0);
        }

        // Explicit numeric tier (4K = 4000; r45 原画 counts as 2K = 2000); 蓝光/超清 map to 1080 tier (1K nominal); truly unlabeled returns 0.
        public static int NominalTier(string label)
        {
            if (label == "4K") return 4000;
            if (label == "2K" || label == "原画") return 2000;
            if (label == "1080P" || label == "蓝光" || label == "超清") return 1080;
            if (label == "720P") return 720;
            if (label == "480P") return 480;
            return 0;
        }

        // r41: nominal label only counts as 4K when it explicitly says 4K; 原画 is NOT 4K (could be any real resolution).
        public static bool IsNominal4K(string label) => string.Equals(label, "4K", StringComparison.Ordinal);

        // r45: "highest nominal tier" ordering for the detail funnel: 4K > 2K/原画(same tier) > 1080P > 720P > 480P > unlabeled.
        public static int ProbeTierScore(string label)
        {
            switch (label)
            {
                case "4K": return 5000;
                case "原画": case "2K": return 2000;
                case "1080P": case "蓝光": case "超清": return 1080;
                case "720P": return 720;
                case "480P": return 480;
                default: return 0;
            }
        }

        public class FunnelLineInfo
        {
            public bool IsEmby;
            public int EpCount;
            public string NomLabel = "";
            public int SiteId;
            public bool SiteHasNominal4K;
            public bool AlreadyReal;
            public bool FreeLogin;
            public string LineKey = "";
        }

        // r48e detail probe funnel (pure, owner-confirmed order):
        //   Step 0: episode filter — only lines at the max episode count are eligible (movies maxEp<=2 / directProbe skip it).
        //   phase 1 wave A = ALL Emby lines (instant metadata) + ALL eligible non-Emby lines at the highest nominal
        //             tier present (4K when any 4K exists, else whatever tops the list — 1080P/原画/2K), probed whole group.
        //   phase 1 wave B = 免登 (login-free) flag lines below the top tier.
        //   Labeled lines below the top tier are NEVER probed on the detail page.
        //   phase 2 (r50) = per-site unlabeled sampling: sites carrying NO nominal label at all get 1-2 lines probed
        //             (display-front first), regardless of other sites' labels; labeled (e.g. 4K) sites are skipped.
        public static List<(int index, int phase)> SelectFunnelOrder(IList<FunnelLineInfo> lines, bool ignoreEpFilter, int maxUnlabeledTotal = 24)
        {
            var res = new List<(int, int)>();
            if (lines == null || lines.Count == 0) return res;
            int epMax = 0;
            for (int i = 0; i < lines.Count; i++)
            {
                var x = lines[i];
                if (x == null || x.IsEmby) continue;
                if (x.EpCount > epMax) epMax = x.EpCount;
            }
            bool movieLike = epMax <= 2;
            bool ignoreEp = ignoreEpFilter || movieLike;
            bool Eligible(FunnelLineInfo x) => x.IsEmby || ignoreEp || x.EpCount == epMax;

            for (int i = 0; i < lines.Count; i++)
            {
                var x = lines[i];
                if (x == null || !x.IsEmby || x.AlreadyReal) continue;
                res.Add((i, 1));
            }

            // wave A: eligible non-Emby lines at the HIGHEST nominal tier present (4K when any 4K exists,
            // else whatever tops the list — 1080P/原画/2K). Probed as a whole group; lower tiers never probed.
            int targetTier = 0;
            for (int i = 0; i < lines.Count; i++)
            {
                var x = lines[i];
                if (x == null || x.IsEmby || !Eligible(x)) continue;
                int t = ProbeTierScore(x.NomLabel);
                if (t > targetTier) targetTier = t;
            }
            if (targetTier > 0)
            {
                for (int i = 0; i < lines.Count; i++)
                {
                    var x = lines[i];
                    if (x == null || x.IsEmby || !Eligible(x) || x.AlreadyReal) continue;
                    if (ProbeTierScore(x.NomLabel) == targetTier) res.Add((i, 1));
                }
            }

            // wave B: 免登 flag lines ride phase 1 right after the top-tier/Emby wave (top-tier ones already in wave A).
            for (int i = 0; i < lines.Count; i++)
            {
                var x = lines[i];
                if (x == null || x.IsEmby || !Eligible(x) || x.AlreadyReal) continue;
                if (x.FreeLogin && ProbeTierScore(x.NomLabel) < targetTier) res.Add((i, 1));
            }

            // r50 wave C: 每站抽样——一个站只要一条标称都没有，就给它抽 1-2 条实测（显示排最前的优先），
            // 不再因为别的站有 4K 而整站被跳过（猫源"没画质"的主因）。带标称档的站不进抽样：它的标称线已由 A/B 波覆盖。
            if (maxUnlabeledTotal > 0)
            {
                var siteHasLabel = new HashSet<int>();
                for (int i = 0; i < lines.Count; i++)
                {
                    var x = lines[i];
                    if (x == null || string.IsNullOrEmpty(x.NomLabel)) continue;
                    siteHasLabel.Add(x.SiteId);
                }
                var picksBySite = new Dictionary<int, List<int>>();
                var siteIds = new List<int>();
                for (int i = 0; i < lines.Count; i++)
                {
                    var x = lines[i];
                    if (x == null || x.IsEmby || x.AlreadyReal) continue;
                    if (siteHasLabel.Contains(x.SiteId)) continue; // 有标称的站：未标线不再抽测
                    if (!string.IsNullOrEmpty(x.LineKey) && ProbeHub.IsFailedRecently(x.LineKey)) continue; // 冷却中的线：补测换该站另一条
                    if (!Eligible(x)) continue;
                    if (!picksBySite.TryGetValue(x.SiteId, out var lst)) { lst = new List<int>(); picksBySite[x.SiteId] = lst; siteIds.Add(x.SiteId); }
                    if (lst.Count < 2) lst.Add(i);
                }
                var ordered = siteIds.SelectMany(sid => picksBySite[sid])
                    .OrderByDescending(i => lines[i].EpCount)
                    .ThenBy(i => lines[i].SiteId)
                    .Take(Math.Max(0, maxUnlabeledTotal)).ToList();
                foreach (int i in ordered) res.Add((i, 2));
            }

            // r51c wave D: 标称偏低抽样——全场目标档是 4K，而某站最高标称只有 720P/1080P 时，
            // 该站可能把真高清标低了。每站抽 1 条其最高标称线（未实测、不在冷却）进 phase 2，预算封顶 8。
            if (targetTier > 0 && targetTier < 4000)
            {
                var siteTop = new Dictionary<int, (int tier, int idx)>();
                for (int i = 0; i < lines.Count; i++)
                {
                    var x = lines[i];
                    if (x == null || x.IsEmby || x.AlreadyReal || !Eligible(x)) continue;
                    int t = ProbeTierScore(x.NomLabel);
                    if (t <= 0 || t >= targetTier) continue;
                    if (!siteTop.TryGetValue(x.SiteId, out var cur) || t > cur.tier)
                        siteTop[x.SiteId] = (t, i);
                }
                var dPicks = siteTop.Values
                    .Where(v => !string.IsNullOrEmpty(lines[v.idx].LineKey) && !ProbeHub.IsFailedRecently(lines[v.idx].LineKey))
                    .OrderByDescending(v => lines[v.idx].EpCount)
                    .ThenBy(v => v.idx)
                    .Take(8)
                    .Select(v => v.idx);
                foreach (int i in dPicks) res.Add((i, 2));
            }
            return res;
        }

        // 免登线路判定：线路名（flag）含「免登」二字或源已标记 IsFree，与 KeepPlayableLines 的免登口径一致。
        public static bool IsFreeFlagLine(string flag, bool isFreeProp) => isFreeProp || (!string.IsNullOrEmpty(flag) && flag.Contains("免登"));

        // r17: cooldown bookkeeping for background speed-only fill jobs (never loops on lines that cannot yield speed).
        private static readonly ConcurrentDictionary<string, long> _speedOnlyTriedUtcTicks = new ConcurrentDictionary<string, long>();
        public static bool SpeedOnlyInCooldown(string key)
        {
            if (string.IsNullOrEmpty(key)) return true;
            long prev;
            if (!_speedOnlyTriedUtcTicks.TryGetValue(key, out prev)) return false;
            long age = DateTime.UtcNow.Ticks - prev;
            return age >= 0 && age < 20L * 60L * 10000000L;
        }
        public static void ReleaseSpeedOnlyCooldown(string key)
        {
            if (!string.IsNullOrEmpty(key)) { _speedOnlyTriedUtcTicks.TryRemove(key, out _); }
        }

        // Auto queue ordering tiers: 0 = manual click (highest), 1 = unlabeled Emby + 免登flag线, 2 = labeled nominal tier, 3 = normal unlabeled.
        public static int GetProbeQueueRank(string nomLabel, int priority, bool manualPriority, bool srcKindEmby, bool freeFlagLine = false, bool searchCardRep = false)
        {
            // r48e funnel (owner-confirmed order): wave 1 = nominal-4K lines + all Emby (metadata, instant);
            // wave 2 = 免登 flag lines; wave 3 = other labeled tiers; wave 4 = fully-unlabeled sampled only
            // when the eligible group carries no nominal label at all (4K present -> no sampling).
            if (manualPriority || priority >= 9000) return 0; // manual click first
            if (searchCardRep) return 1; // search card representative lines ride wave 1 (only manual is ahead)
            if (srcKindEmby) return 1; // wave 1: Emby lines are always probed (metadata-backed)
            if (IsNominal4K(nomLabel)) return 1; // wave 1: every self-labeled 4K line
            if (freeFlagLine) return 2; // wave 2: 免登 flag lines
            if (NominalTier(nomLabel) > 0) return 3; // wave 3: other labeled tiers (2K/1080P/720P/480P)
            return 4; // wave 4: fully unlabeled (sampled only when the group has no label at all)
        }

        // Cross-site unlabeled sampling: Emby unlabeled gets its own quota (never squeezed by normal sites),
        // normal unlabeled is round-robin per candidate group (1 per site in pass 1, etc.) so one site never eats all slots.
        public static List<int> SelectSpreadUnlabeledIndices(IList<int> groupKeys, IList<bool> isEmby, IList<(string label, int score)> noms, int maxEmbyTotal, int maxNormalTotal, int maxPerNormalSite)
        {
            var res = new List<int>();
            if (noms == null || noms.Count == 0) return res;
            var embyIdx = new List<int>();
            var normalByGroup = new List<List<int>>();
            var groupLookup = new Dictionary<int, int>();
            for (int i = 0; i < noms.Count; i++)
            {
                if (NominalTier(noms[i].label) != 0) continue; // unlabeled only (iron rule for spread part)
                int key = (groupKeys != null && i < groupKeys.Count) ? groupKeys[i] : 0;
                bool em = isEmby != null && i < isEmby.Count && isEmby[i];
                if (em) { embyIdx.Add(i); continue; }
                int gIdx;
                if (!groupLookup.TryGetValue(key, out gIdx)) { gIdx = normalByGroup.Count; groupLookup[key] = gIdx; normalByGroup.Add(new List<int>()); }
                normalByGroup[gIdx].Add(i);
            }
            for (int i = 0; i < embyIdx.Count && i < Math.Max(0, maxEmbyTotal); i++) res.Add(embyIdx[i]);
            int normalAdded = 0;
            int maxLen = 0;
            for (int g = 0; g < normalByGroup.Count; g++) maxLen = Math.Max(maxLen, normalByGroup[g].Count);
            for (int round = 0; round < Math.Min(maxLen, Math.Max(0, maxPerNormalSite)) && normalAdded < maxNormalTotal; round++)
            {
                for (int g = 0; g < normalByGroup.Count && normalAdded < maxNormalTotal; g++)
                {
                    if (round < normalByGroup[g].Count) { res.Add(normalByGroup[g][round]); normalAdded++; }
                }
            }
            return res;
        }

        public static int ParseTotalHint(string remarks, int fallbackTotalEp)
        {
            int n = 0;
            if (!string.IsNullOrEmpty(remarks))
            {
                var m = ReRemEp.Match(remarks);
                if (m.Success)
                {
                    int.TryParse(m.Groups[1].Value, out n);
                    if (n < 2 || n > 5000) n = 0;
                }
            }
            if (n <= 0 && fallbackTotalEp > 1 && fallbackTotalEp < 5000) n = fallbackTotalEp;
            return n;
        }

        public static bool HasFirstEp(IList<RawEp> eps)
        {
            if (eps == null || eps.Count == 0) return false;
            int lim = Math.Min(4, eps.Count);
            for (int i = 0; i < lim; i++)
            {
                var ep = eps[i];
                if (ep == null) continue;
                string num = (ep.Number ?? "").Trim().TrimStart('0');
                if (num == "1") return true;
                string nm = ep.Name ?? "";
                if (ReEpSxx.IsMatch(nm) || ReEpE1.IsMatch(nm) || ReEpCn1.IsMatch(nm)) return true;
            }
            return false;
        }

        public static bool IsFullEpList(IList<RawEp> eps, int totalHint, bool isMovie, int refMaxEps)
        {
            int cnt = eps != null ? eps.Count : 0;
            if (cnt <= 0) return false;
            if (isMovie) return true;
            if (!HasFirstEp(eps)) return false;
            int target = Math.Max(totalHint, refMaxEps);
            if (target <= 0) return cnt >= 8;
            return cnt >= Math.Max(2, (int)Math.Floor(target * 0.85));
        }

        public static int MaxFreeEpCount(List<CandLineView> lines, bool onlyFree)
        {
            int mx = 0;
            if (lines == null) return 0;
            foreach (var l in lines)
            {
                if (l == null) continue;
                if (onlyFree && !l.IsFree) continue;
                int c = l.Eps != null ? l.Eps.Count : 0;
                if (c > mx) mx = c;
            }
            return mx;
        }

        // r50: 跨站集数投票——少数站虚报集数（预告混入、多播放组拼接）。以大多数站的报数为基准，
        // 明显虚高的站（超过共识 1.5 倍 + 2）在资格筛/排序里钳回共识值；播放列表不动，UI 显示真实报数由调用方决定。
        public static int ConsensusEpCount(IEnumerable<int> counts)
        {
            var xs = counts == null ? new List<int>() : counts.Where(c => c > 0).OrderBy(c => c).ToList();
            if (xs.Count == 0) return 0;
            int n = xs.Count;
            return n % 2 == 1 ? xs[n / 2] : (xs[n / 2 - 1] + xs[n / 2]) / 2;
        }

        // r50b: 每站一票——之前的共识按线路取中位数，线路多的虚标站（如 75 集站）一家就劫持了共识，
        // 钳制失效继续霸榜。改为：每站取其线路集数最大值作为一票，再对站票取中位数。
        public static int ConsensusEpCountBySite(IEnumerable<IEnumerable<int>> siteLineEps)
        {
            if (siteLineEps == null) return 0;
            return ConsensusEpCount(siteLineEps.Select(site => site.DefaultIfEmpty(0).Max()));
        }

        public static int ClampEpToConsensus(int ep, int consensus)
        {
            if (ep <= 0 || consensus <= 0 || ep <= consensus) return ep;
            return ep > consensus + (consensus / 2) + 2 ? consensus : ep;
        }

        public static int EffectiveQualityScore(bool qualityReal, string quality, string nominalQuality, string probeState)
        {
            if (qualityReal && IsStandardProbedLabel(quality))
                return QualityScoreOf(quality) * 10;
            if (string.Equals(probeState, "timeout", StringComparison.OrdinalIgnoreCase))
                return 0;
            // Only a valid standard measurement outranks nominal tiers; invalid real labels fall back to nominal.
            string nl = nominalQuality;
            // r51b: nominal(自报)必须排在任何实测档之下——此前标称4K=39999压过实测1080P=10800，
            // 未测线凭自报4K霸占队首（实测优先语义）。映射：4K 4799 / 2K·原画 4599 / 1080P 4399 / 720P 3999 / 480P 3599，全部低于实测480P=4800。
            switch (nl)
            {
                case "4K": return 4799;
                case "2K": case "原画": return 4599;
                case "1080P": return 4399;
                case "720P": return 3999;
                case "480P": return 3599;
                default: return 10;
            }
        }

        public static int PickBestLineIndex(List<CandLineView> lines, int totalHint, bool isMovie, int globalMaxEp, out bool outFull, out int outScore)
        {
            outFull = false; outScore = 0;
            if (lines == null || lines.Count == 0) return 0;
            int localMax = MaxFreeEpCount(lines, false);
            int refMax = Math.Max(globalMaxEp, localMax);
            int bestIdx = 0, bestHas1 = -1, bestQ = -1, bestTier = -1, bestCnt = -1;
            double bestSpd = -1;
            bool any = false;
            for (int i = 0; i < lines.Count; i++)
            {
                var l = lines[i];
                if (l == null || l.Eps == null || l.Eps.Count == 0) continue;
                bool full = IsFullEpList(l.Eps, totalHint, isMovie, refMax);
                bool has1 = isMovie || HasFirstEp(l.Eps);
                int h1 = has1 ? 1 : 0; // bottom line: playable from ep 1 when available
                int tier = full ? 1 : 0;
                int cnt = l.Eps.Count;
                int q = EffectiveQualityScore(l.QualityReal, l.Quality, l.NominalQuality, l.ProbeState);
                double spd = l.SpeedMbps;
                bool better = false;
                if (h1 != bestHas1) better = h1 > bestHas1; // 第1集/正片底线
                else if (cnt != bestCnt) better = cnt > bestCnt;     // r45: 1. 集数最多优先（集数不够看不了）
                else if (tier != bestTier) better = tier > bestTier; // 2. 同集数全集优先
                else if (q != bestQ) better = q > bestQ;             // 3. 同集数比画质（不看免登）
                else better = spd > bestSpd + 0.001;                  // 4. 同画质比速度
                if (!any || better)
                {
                    any = true;
                    bestHas1 = h1; bestQ = q; bestTier = tier; bestCnt = cnt; bestSpd = spd; bestIdx = i;
                    outFull = full; outScore = q;
                }
            }
            return bestIdx;
        }

        public static uint ReadBe32(byte[] b, int off)
        {
            return ((uint)b[off] << 24) | ((uint)b[off + 1] << 16) | ((uint)b[off + 2] << 8) | b[off + 3];
        }

        public static bool TryExtractMp4Size(byte[] b, int n, out int bestW, out int bestH)
        {
            bestW = 0; bestH = 0;
            long bestArea = 0;
            for (int i = 4; i + 92 <= n; i++)
            {
                if (b[i] != 't' || b[i + 1] != 'k' || b[i + 2] != 'h' || b[i + 3] != 'd') continue;
                int boxStart = i - 4;
                uint size = ReadBe32(b, boxStart);
                if (size < 88 || size > 65536) continue;
                byte ver = b[i + 4];
                int offW = ver == 1 ? 96 : 84;
                if (boxStart + offW + 8 > n) continue;
                uint wRaw = ReadBe32(b, boxStart + offW);
                uint hRaw = ReadBe32(b, boxStart + offW + 4);
                uint w = wRaw >> 16, h = hRaw >> 16;
                if (w < 240 || h < 240 || w > 16384 || h > 16384) continue;
                long area = (long)w * h;
                if (area > bestArea) { bestArea = area; bestW = (int)w; bestH = (int)h; if (w >= 3800) return true; }
            }
            return bestW > 0;
        }

        private static long ReadEbmlUInt(byte[] b, int off, int len)
        {
            long v = 0;
            for (int k = 0; k < len; k++) v = (v << 8) | b[off + k];
            return v;
        }

        private static bool ReadVintLen(byte[] b, int pos, int n, out int sizeLen, out int dataLen)
        {
            sizeLen = 0; dataLen = 0;
            if (pos >= n) return false;
            byte first = b[pos];
            if (first == 0) return false;
            for (int mask = 0x80, bits = 1; bits <= 4; mask >>= 1, bits++)
            {
                if ((first & mask) != 0)
                {
                    sizeLen = bits;
                    if (pos + 1 + bits > n) return false;
                    long v = first & (mask - 1);
                    for (int k = 1; k < bits; k++) v = (v << 8) | b[pos + k];
                    dataLen = (int)v;
                    return dataLen >= 1 && dataLen <= 4;
                }
            }
            return false;
        }

        public static bool TryExtractMkvSize(byte[] b, int n, out int bestW, out int bestH)
        {
            bestW = 0; bestH = 0;
            long bestArea = 0;
            for (int i = 0; i + 8 <= n; i++)
            {
                if (b[i] != 0xB0 || b[i + 1] != 0x70) continue;
                int sizeLen, wLen;
                if (!ReadVintLen(b, i + 2, n, out sizeLen, out wLen)) continue;
                int wPos = i + 2 + sizeLen;
                long w = ReadEbmlUInt(b, wPos, wLen);
                if (w < 240 || w > 16384) continue;
                int end = Math.Min(n, i + 48);
                for (int j = wPos + wLen; j + 5 < end; j++)
                {
                    if (b[j] != 0xB0 || b[j + 1] != 0xBA) continue;
                    int sl2, hLen;
                    if (!ReadVintLen(b, j + 2, n, out sl2, out hLen)) continue;
                    int hPos = j + 2 + sl2;
                    long h = ReadEbmlUInt(b, hPos, hLen);
                    if (h < 240 || h > 16384) continue;
                    long area = w * h;
                    if (area > bestArea) { bestArea = area; bestW = (int)w; bestH = (int)h; if (w >= 3800) return true; }
                    break;
                }
            }
            return bestW > 0;
        }

        private sealed class BitReader
        {
            private readonly byte[] _b;
            private readonly int _n;
            private int _p;
            public BitReader(byte[] b, int n) { _b = b; _n = n * 8; }
            public int Bit()
            {
                if (_p >= _n) return 0;
                int v = (_b[_p >> 3] >> (7 - (_p & 7))) & 1;
                _p++;
                return v;
            }
            public uint Bits(int n)
            {
                uint v = 0;
                for (int i = 0; i < n; i++) v = (v << 1) | (uint)Bit();
                return v;
            }
            public int Ue()
            {
                int z = 0;
                while (z < 24 && Bit() == 0) z++;
                return z == 0 ? 0 : ((1 << z) - 1) + (int)Bits(z);
            }
            public int Se()
            {
                int k = Ue();
                return (k & 1) == 1 ? (k + 1) / 2 : -(k / 2);
            }
        }

        private static byte[] RbspFromNal(byte[] data, int start, int count)
        {
            var ms = new List<byte>(count);
            int zeros = 0;
            for (int i = 0; i < count && start + i < data.Length; i++)
            {
                byte b = data[start + i];
                if (zeros >= 2 && b == 3) { zeros = 0; continue; }
                ms.Add(b);
                zeros = b == 0 ? zeros + 1 : 0;
            }
            return ms.ToArray();
        }

        private static void SkipScalingList(BitReader br, int size)
        {
            int lastScale = 8, nextScale = 8;
            for (int j = 0; j < size; j++)
            {
                if (nextScale != 0)
                {
                    int delta = br.Se();
                    nextScale = (lastScale + delta + 256) % 256;
                }
                if (nextScale != 0) lastScale = nextScale;
            }
        }

        private static bool TryParseH264Sps(byte[] nal, out int w, out int h)
        {
            w = 0; h = 0;
            try
            {
                // r45: TS caller passes the NAL starting at the 0x67 header byte — skip the 1-byte NAL header
                // (previously profile became 0x67=103 and every real TS SPS failed to parse -> 0x0).
                if (nal.Length < 4) return false;
                byte[] rb = RbspFromNal(nal, 1, nal.Length - 1);
                if (rb.Length < 8) return false;
                var br = new BitReader(rb, rb.Length);
                int profile = (int)br.Bits(8);
                br.Bits(8); br.Bits(8);
                br.Ue();
                if (profile == 100 || profile == 110 || profile == 122 || profile == 244 || profile == 44 || profile == 83 || profile == 86 || profile == 118 || profile == 128 || profile == 138 || profile == 139 || profile == 134 || profile == 135)
                {
                    int chroma = br.Ue();
                    if (chroma == 3) br.Bit();
                    br.Ue(); br.Ue(); br.Bit();
                    if (br.Bit() == 1)
                    {
                        int lists = chroma == 3 ? 12 : 8;
                        for (int i = 0; i < lists; i++) if (br.Bit() == 1) SkipScalingList(br, i < 6 ? 16 : 64);
                    }
                }
                br.Ue();
                int pocType = br.Ue();
                if (pocType == 0) br.Ue();
                else if (pocType == 1)
                {
                    br.Bit(); br.Se(); br.Se();
                    int nc = br.Ue();
                    if (nc > 256) return false;
                    for (int i = 0; i < nc; i++) br.Se();
                }
                br.Ue(); br.Bit();
                int wMbs = br.Ue() + 1;
                int hMap = br.Ue() + 1;
                int frameOnly = br.Bit();
                if (frameOnly == 0) br.Bit();
                br.Bit();
                int cl = 0, cr = 0, ct = 0, cb = 0;
                if (br.Bit() == 1) { cl = br.Ue(); cr = br.Ue(); ct = br.Ue(); cb = br.Ue(); }
                w = wMbs * 16 - (cl + cr) * 2;
                h = hMap * 16 * (2 - frameOnly) - (ct + cb) * 2 * (2 - frameOnly);
                return ValidDims(w, h);
            }
            catch { return false; }
        }

        private static bool TryParseH265Sps(byte[] nal, out int w, out int h)
        {
            w = 0; h = 0;
            try
            {
                if (nal.Length < 4 || ((nal[0] >> 1) & 0x3F) != 33) return false;
                byte[] rb = RbspFromNal(nal, 2, nal.Length - 2);
                if (rb.Length < 16) return false;
                var br = new BitReader(rb, rb.Length);
                br.Bits(4);
                int maxSub = (int)br.Bits(3);
                br.Bit();
                if (maxSub > 7) return false;
                br.Bits(32); br.Bits(32); br.Bits(32);
                var profP = new bool[8];
                var levP = new bool[8];
                for (int i = 0; i < maxSub; i++) { profP[i] = br.Bit() == 1; levP[i] = br.Bit() == 1; }
                if (maxSub > 0) for (int i = maxSub; i < 8; i++) br.Bits(2);
                for (int i = 0; i < maxSub; i++)
                {
                    if (profP[i]) { br.Bits(32); br.Bits(32); br.Bits(24); }
                    if (levP[i]) br.Bits(8);
                }
                br.Ue();
                int chroma = br.Ue();
                if (chroma == 3) br.Bit();
                if (chroma < 0 || chroma > 3) return false;
                int pw = br.Ue();
                int ph = br.Ue();
                int cl = 0, cr = 0, ct = 0, cb = 0;
                if (br.Bit() == 1) { cl = br.Ue(); cr = br.Ue(); ct = br.Ue(); cb = br.Ue(); }
                int subW = (chroma == 1 || chroma == 2) ? 2 : 1;
                int subH = (chroma == 1) ? 2 : 1;
                w = pw - (cl + cr) * subW;
                h = ph - (ct + cb) * subH;
                return ValidDims(w, h);
            }
            catch { return false; }
        }

        private static bool ValidDims(int w, int h)
        {
            if (w < 320 || h < 200 || w > 12000 || h > 8000) return false;
            double r = (double)w / h;
            return r >= 0.2 && r <= 5.0;
        }

        private static bool TryExtractTsSpsSize(byte[] b, int n, out int bestW, out int bestH)
        {
            bestW = 0; bestH = 0;
            long bestArea = 0;
            for (int i = 0; i + 8 < n; i++)
            {
                if (b[i] != 0 || b[i + 1] != 0 || b[i + 2] != 1) continue;
                int s = i + 3;
                byte hdr = b[s];
                if ((hdr & 0x1F) == 7)
                {
                    int len = Math.Min(120, n - s);
                    var nal = new byte[len];
                    Array.Copy(b, s, nal, 0, len);
                    int w, h;
                    if (TryParseH264Sps(nal, out w, out h) && (long)w * h > bestArea)
                    { bestW = w; bestH = h; bestArea = (long)w * h; }
                }
                else if (((hdr >> 1) & 0x3F) == 33 && hdr == 0x42)
                {
                    int len = Math.Min(120, n - s);
                    var nal = new byte[len];
                    Array.Copy(b, s, nal, 0, len);
                    int w, h;
                    if (TryParseH265Sps(nal, out w, out h) && (long)w * h > bestArea)
                    { bestW = w; bestH = h; bestArea = (long)w * h; }
                }
            }
            return bestW > 0;
        }

        private static bool TryExtractMp4CodecSize(byte[] b, int n, out int bestW, out int bestH)
        {
            bestW = 0; bestH = 0;
            long bestArea = 0;
            for (int i = 4; i + 40 <= n; i++)
            {
                bool isAvc = b[i] == 'a' && b[i + 1] == 'v' && b[i + 2] == 'c' && b[i + 3] == '1';
                bool isHev = b[i] == 'h' && b[i + 1] == 'v' && (b[i + 2] == 'c' || b[i + 2] == 'e') && b[i + 3] == '1';
                if (!isAvc && !isHev) continue;
                int bs = i - 4;
                uint sz = ReadBe32(b, bs);
                if (sz < 36 || sz > 65536) continue;
                uint w = (uint)((b[bs + 32] << 8) | b[bs + 33]);
                uint h = (uint)((b[bs + 34] << 8) | b[bs + 35]);
                if (w < 320 || h < 200 || w > 16384 || h > 16384) continue;
                if (w % 2 != 0 || (double)w / h < 0.2 || (double)w / h > 5.0) continue;
                if ((long)w * h > bestArea) { bestArea = (long)w * h; bestW = (int)w; bestH = (int)h; }
            }
            return bestW > 0;
        }

        private static bool ExtractBestDims(byte[] b, int n, out int w, out int h)
        {
            w = 0; h = 0;
            long bestA = 0;
            int t1w, t1h, t2w, t2h, t3w, t3h, t4w, t4h;
            if (TryExtractMp4Size(b, n, out t1w, out t1h) && (long)t1w * t1h > bestA) { w = t1w; h = t1h; bestA = (long)w * h; }
            if (TryExtractMp4CodecSize(b, n, out t2w, out t2h) && (long)t2w * t2h > bestA) { w = t2w; h = t2h; bestA = (long)w * h; }
            if (TryExtractMkvSize(b, n, out t3w, out t3h) && (long)t3w * t3h > bestA) { w = t3w; h = t3h; bestA = (long)w * h; }
            if (TryExtractTsSpsSize(b, n, out t4w, out t4h) && (long)t4w * t4h > bestA) { w = t4w; h = t4h; bestA = (long)w * h; }
            return w >= 240 && h >= 200;
        }

        private static HttpRequestMessage BuildGetReq(string url, Dictionary<string, string> headers, string rangeSpec)
        {
            var req = new HttpRequestMessage(HttpMethod.Get, url);
            if (headers != null)
            {
                foreach (var kv in headers)
                {
                    if (string.IsNullOrEmpty(kv.Key) || string.IsNullOrEmpty(kv.Value)) continue;
                    try { req.Headers.TryAddWithoutValidation(kv.Key, kv.Value); } catch { }
                }
            }
            if (!string.IsNullOrEmpty(rangeSpec))
            {
                try { req.Headers.TryAddWithoutValidation("Range", rangeSpec); } catch { }
            }
            return req;
        }

        private static async Task<(int w, int h, long bytes, double secs)> ReadVideoStreamAsync(string url, Dictionary<string, string> headers, CancellationToken ct, int maxBytes = 2097152)
        {
            long got = 0;
            var readSw = Stopwatch.StartNew();
            int fw = 0, fh = 0;
            if (maxBytes > 524288 || maxBytes <= 0) maxBytes = 524288;
            using (var req = BuildGetReq(url, headers, "bytes=0-524287"))
            using (var resp = await HttpUtil.Shared.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false))
            {
                if (!resp.IsSuccessStatusCode) return (0, 0, 0, 0);
                byte[] buf = new byte[maxBytes];
                byte[] tmp = new byte[65536];
                int total = 0, nextCheck = 32768;
                using (var st = await resp.Content.ReadAsStreamAsync(ct).ConfigureAwait(false))
                {
                    while (total < maxBytes && !ct.IsCancellationRequested)
                    {
                        int nr = await st.ReadAsync(tmp.AsMemory(0, Math.Min(tmp.Length, maxBytes - total)), ct).ConfigureAwait(false);
                        if (nr <= 0) break;
                        Buffer.BlockCopy(tmp, 0, buf, total, nr);
                        total += nr; got += nr;
                        if (total >= nextCheck || total == maxBytes)
                        {
                            nextCheck = total + 32768;
                            int w1, h1;
                            if (ExtractBestDims(buf, total, out w1, out h1)) { fw = w1; fh = h1; }
                        }
                        if (fw >= 240 && (readSw.Elapsed.TotalSeconds >= 0.5 || total >= 393216)) break;
                    }
                    if (fw < 240) ExtractBestDims(buf, total, out fw, out fh);
                }
            }
            readSw.Stop();
            return (fw, fh, got, readSw.Elapsed.TotalSeconds);
        }

        public static async Task<(string label, int score, int w, int h, double mbps)> ProbeRealQualityAsync(string url, Dictionary<string, string> headers, int timeoutMs, CancellationToken ct)
        {
            if (string.IsNullOrEmpty(url)) return ("", 0, 0, 0, 0);
            using (var cts = CancellationTokenSource.CreateLinkedTokenSource(ct))
            {
                cts.CancelAfter(timeoutMs);
                try
                {
                    int w = 0, h = 0;
                    double mbps = 0;
                    using (var req = BuildGetReq(url, headers, "bytes=0-262143"))
                    using (var resp = await HttpUtil.Shared.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, cts.Token).ConfigureAwait(false))
                    {
                        if (!resp.IsSuccessStatusCode) return ("", 0, 0, 0, 0);
                        string ctHeader = "";
                        try { if (resp.Content.Headers.ContentType != null) ctHeader = resp.Content.Headers.ContentType.ToString(); } catch { }
                        long totalLen = 0;
                        try { if (resp.Content.Headers.ContentRange != null && resp.Content.Headers.ContentRange.To.HasValue) totalLen = resp.Content.Headers.ContentRange.To.Value + 1; } catch { }
                        if (totalLen <= 0) { try { if (resp.Content.Headers.ContentLength.HasValue) totalLen = resp.Content.Headers.ContentLength.Value; } catch { } }

                        using (var st = await resp.Content.ReadAsStreamAsync(cts.Token).ConfigureAwait(false))
                        {
                            byte[] head = new byte[1048576];
                            int hn = 0;
                            bool handledM3u8 = false;
                            var rsw = Stopwatch.StartNew();
                            while (hn < head.Length && !cts.IsCancellationRequested)
                            {
                                int toR = hn == 0 ? 65536 : Math.Min(65536, head.Length - hn);
                                int nr = await st.ReadAsync(head.AsMemory(hn, toR), cts.Token).ConfigureAwait(false);
                                if (nr <= 0) break;
                                hn += nr;
                                string prefix = Encoding.ASCII.GetString(head, 0, Math.Min(hn, 256));
                                bool isM3u8 = prefix.Contains("#EXTM3U") || ctHeader.IndexOf("mpegurl", StringComparison.OrdinalIgnoreCase) >= 0 || ctHeader.IndexOf("m3u8", StringComparison.OrdinalIgnoreCase) >= 0;
                                if (isM3u8)
                                {
                                    while (hn < 262144)
                                    {
                                        int nr2 = await st.ReadAsync(head.AsMemory(hn, Math.Min(65536, 262144 - hn)), cts.Token).ConfigureAwait(false);
                                        if (nr2 <= 0) break;
                                        hn += nr2;
                                    }
                                    handledM3u8 = true;
                                    string txt = Encoding.UTF8.GetString(head, 0, hn);
                                    string finalBase = resp.RequestMessage != null && resp.RequestMessage.RequestUri != null ? resp.RequestMessage.RequestUri.ToString() : url;

                                    // Master playlist: pair each #EXT-X-STREAM-INF with its own URI line and pick the HIGHEST variant.
                                    string segListUrl = null;
                                    int varW = 0, varH = 0, bestBw = -1;
                                    if (txt.Contains("#EXT-X-STREAM-INF"))
                                    {
                                        var mLines = txt.Split('\n');
                                        for (int li = 0; li < mLines.Length; li++)
                                        {
                                            string ml = mLines[li].Trim();
                                            if (!ml.StartsWith("#EXT-X-STREAM-INF", StringComparison.OrdinalIgnoreCase)) continue;
                                            int mw = 0, mh = 0, bw = 0;
                                            var mRes = Regex.Match(ml, @"RESOLUTION\s*=\s*(\d+)\s*[xX]\s*(\d+)", RegexOptions.IgnoreCase);
                                            if (mRes.Success) { int.TryParse(mRes.Groups[1].Value, out mw); int.TryParse(mRes.Groups[2].Value, out mh); }
                                            var mBw = Regex.Match(ml, @"BANDWIDTH\s*=\s*(\d+)", RegexOptions.IgnoreCase);
                                            if (mBw.Success) int.TryParse(mBw.Groups[1].Value, out bw);
                                            string uriLine = null;
                                            for (int lj = li + 1; lj < mLines.Length; lj++)
                                            {
                                                string cand = mLines[lj].Trim();
                                                if (cand.Length == 0) continue;
                                                if (cand.StartsWith("#")) break;
                                                uriLine = cand; break;
                                            }
                                            if (uriLine != null && (mw * (long)mh > varW * (long)varH || (mw * mh == varW * varH && bw > bestBw)))
                                            {
                                                varW = mw; varH = mh; bestBw = bw;
                                                try { segListUrl = new Uri(new Uri(finalBase), uriLine).ToString(); } catch { }
                                            }
                                        }
                                        if (varW > 0 && varH > 0) { w = varW; h = varH; }
                                    }
                                    else
                                    {
                                        segListUrl = finalBase; // media playlist already
                                    }

                                    string segUrl = null;
                                    string segBase = segListUrl ?? finalBase;
                                    if (segListUrl != null && !segListUrl.Equals(finalBase, StringComparison.OrdinalIgnoreCase) && !segListUrl.EndsWith(".ts", StringComparison.OrdinalIgnoreCase) && !segListUrl.EndsWith(".m4s", StringComparison.OrdinalIgnoreCase) && txt.Contains("#EXT-X-STREAM-INF"))
                                    {
                                        // Fetch child media playlist to find its first segment
                                        try
                                        {
                                            using (var subReq = BuildGetReq(segListUrl, headers, null))
                                            using (var subResp = await HttpUtil.Shared.SendAsync(subReq, HttpCompletionOption.ResponseHeadersRead, cts.Token).ConfigureAwait(false))
                                            {
                                                if (subResp.IsSuccessStatusCode)
                                                {
                                                    using (var subSt = await subResp.Content.ReadAsStreamAsync(cts.Token).ConfigureAwait(false))
                                                    {
                                                        byte[] subBuf = new byte[131072];
                                                        int subN = 0;
                                                        while (subN < subBuf.Length && !cts.IsCancellationRequested)
                                                        {
                                                            int r2 = await subSt.ReadAsync(subBuf.AsMemory(subN, Math.Min(65536, subBuf.Length - subN)), cts.Token).ConfigureAwait(false);
                                                            if (r2 <= 0) break;
                                                            subN += r2;
                                                        }
                                                        string subTxt = Encoding.UTF8.GetString(subBuf, 0, subN);
                                                        if (subResp.RequestMessage != null && subResp.RequestMessage.RequestUri != null) segBase = subResp.RequestMessage.RequestUri.ToString();
                                                        foreach (var rl in subTxt.Split('\n'))
                                                        {
                                                            string sl = rl.Trim();
                                                            if (sl.Length == 0 || sl.StartsWith("#")) continue;
                                                            try { segUrl = new Uri(new Uri(segBase), sl).ToString(); } catch { }
                                                            break;
                                                        }
                                                    }
                                                }
                                            }
                                        }
                                        catch { }
                                        // Fallback to master-declared highest variant if child playlist unreachable
                                        if (segUrl == null && varW > 0)
                                        {
                                            var finalLabel = QualityFromLongSide(varW, varH);
                                            rsw.Stop();
                                            return (finalLabel, QualityScoreOf(finalLabel), varW, varH, 0);
                                        }
                                    }
                                    else
                                    {
                                        foreach (var rawLine in txt.Split('\n'))
                                        {
                                            string sl = rawLine.Trim();
                                            if (sl.Length == 0 || sl.StartsWith("#")) continue;
                                            try { segUrl = new Uri(new Uri(finalBase), sl).ToString(); } catch { }
                                            break;
                                        }
                                    }

                                    rsw.Stop();
                                    if (segUrl != null && !cts.IsCancellationRequested)
                                    {
                                        var segTask = ReadVideoStreamAsync(segUrl, headers, cts.Token, 524288);
                                        var segDone = await Task.WhenAny(segTask, Task.Delay(8000, cts.Token)).ConfigureAwait(false);
                                        if (ReferenceEquals(segDone, segTask) && segTask.Status == TaskStatus.RanToCompletion)
                                        {
                                            var segR = segTask.Result;
                                            if (segR.bytes > 0 && segR.secs > 0.05) mbps = Math.Round(segR.bytes / 1048576.0 / segR.secs, 2);
                                            if (segR.w >= 240 && segR.h >= 200) { w = segR.w; h = segR.h; }
                                        }
                                    }
                                    break;
                                }
                                if (hn >= 49152)
                                {
                                    int dw, dh;
                                    if (ExtractBestDims(head, hn, out dw, out dh)) { w = dw; h = dh; }
                                }
                                if (w >= 240 && (rsw.Elapsed.TotalSeconds >= 0.5 || hn >= 393216)) break;
                                if (hn >= head.Length) break;
                            }
                            if (!handledM3u8)
                            {
                                if (w < 240) ExtractBestDims(head, hn, out w, out h);
                                rsw.Stop();
                                mbps = hn > 0 && rsw.Elapsed.TotalSeconds > 0.05 ? Math.Round(hn / 1048576.0 / rsw.Elapsed.TotalSeconds, 2) : 0;
                                if (w < 240 && totalLen > 3 * 1024 * 1024)
                                {
                                    long tailStart = Math.Max(0, totalLen - 2097152);
                                    using (var treq = BuildGetReq(url, headers, "bytes=" + tailStart + "-" + (totalLen - 1)))
                                    using (var tresp = await HttpUtil.Shared.SendAsync(treq, HttpCompletionOption.ResponseHeadersRead, cts.Token).ConfigureAwait(false))
                                    {
                                        if (tresp.IsSuccessStatusCode)
                                        {
                                            using (var tst = await tresp.Content.ReadAsStreamAsync(cts.Token).ConfigureAwait(false))
                                            {
                                                byte[] tb = new byte[2097152];
                                                int tn = 0;
                                                while (tn < tb.Length && !cts.IsCancellationRequested)
                                                {
                                                    int nr = await tst.ReadAsync(tb.AsMemory(tn, Math.Min(65536, tb.Length - tn)), cts.Token).ConfigureAwait(false);
                                                    if (nr <= 0) break;
                                                    tn += nr;
                                                    if (tn % 65536 == 0) { int tw, th; if (ExtractBestDims(tb, tn, out tw, out th)) { w = tw; h = th; break; } }
                                                }
                                                if (w < 240) ExtractBestDims(tb, tn, out w, out h);
                                            }
                                        }
                                    }
                                }
                            }
                        }
                    }
                    if (w >= 240 && h >= 200)
                    {
                        string lbl = QualityFromLongSide(w, h);
                        return (lbl, QualityScoreOf(lbl), w, h, mbps);
                    }
                    return ("", 0, 0, 0, mbps);
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
                catch { return ("", 0, 0, 0, 0); }
            }
        }

        // r41 HTTP fast lane: read just the first ~512KB (plus MP4 tail moov) over DIRECT HTTP (bypasses Clash/system proxy),
        // parse real video dimensions from container/SPS; HLS follows the highest variant and parses the first segment.
        // Returns (0,0,0) on any uncertainty so the caller falls back to the mpv pixel prober.
        private static readonly HttpClient DirectVideoHttp = CreateDirectVideoHttp();
        private static HttpClient CreateDirectVideoHttp()
        {
            var handler = new HttpClientHandler
            {
                UseProxy = false,
                AutomaticDecompression = System.Net.DecompressionMethods.All,
                AllowAutoRedirect = true,
                MaxConnectionsPerServer = 64
            };
            var c = new HttpClient(handler, true) { Timeout = TimeSpan.FromSeconds(20) };
            c.DefaultRequestHeaders.TryAddWithoutValidation("User-Agent", ChromeUa);
            return c;
        }

        public static async Task<(int w, int h, double mbps, int status)> ProbeRealQualityFastAsync(string url, Dictionary<string, string> headers, int timeoutMs, CancellationToken ct)
        {
            if (string.IsNullOrEmpty(url) || !url.StartsWith("http", StringComparison.OrdinalIgnoreCase)) return (0, 0, 0, 0);
            using (var cts = CancellationTokenSource.CreateLinkedTokenSource(ct))
            {
                cts.CancelAfter(timeoutMs);
                try
                {
                    return await ProbeFastCoreAsync(url, headers, cts.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
                catch { return (0, 0, 0, 0); }
            }
        }

        // r57: status carries the FIRST response's HTTP code so the caller can kill dead sources on the same
        // request that tries the header parse (subsumes the old separate precheck round trip).
        private static async Task<(int w, int h, double mbps, int status)> ProbeFastCoreAsync(string url, Dictionary<string, string> headers, CancellationToken ct)
        {
            int w = 0, h = 0; double mbps = 0;
            using (var req = BuildGetReq(url, headers, "bytes=0-524287"))
            using (var resp = await DirectVideoHttp.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false))
            {
                if (!resp.IsSuccessStatusCode) return (0, 0, 0, (int)resp.StatusCode);
                string ctHeader = "";
                try { if (resp.Content.Headers.ContentType != null) ctHeader = resp.Content.Headers.ContentType.ToString(); } catch { }
                long totalLen = 0;
                try { if (resp.Content.Headers.ContentRange != null && resp.Content.Headers.ContentRange.To.HasValue) totalLen = resp.Content.Headers.ContentRange.To.Value + 1; } catch { }
                if (totalLen <= 0) { try { if (resp.Content.Headers.ContentLength.HasValue) totalLen = resp.Content.Headers.ContentLength.Value; } catch { } }
                string finalBase = resp.RequestMessage != null && resp.RequestMessage.RequestUri != null ? resp.RequestMessage.RequestUri.ToString() : url;
                using (var st = await resp.Content.ReadAsStreamAsync(ct).ConfigureAwait(false))
                {
                    byte[] buf = new byte[524288];
                    int n = 0;
                    var sw = Stopwatch.StartNew();
                    while (n < buf.Length && !ct.IsCancellationRequested)
                    {
                        int toRead = n == 0 ? 32768 : Math.Min(65536, buf.Length - n);
                        int nr = await st.ReadAsync(buf.AsMemory(n, toRead), ct).ConfigureAwait(false);
                        if (nr <= 0) break;
                        n += nr;
                        if (n >= 1024)
                        {
                            string prefix = Encoding.ASCII.GetString(buf, 0, Math.Min(n, 512));
                            bool isM3u8 = prefix.Contains("#EXTM3U") || ctHeader.IndexOf("mpegurl", StringComparison.OrdinalIgnoreCase) >= 0 || ctHeader.IndexOf("m3u8", StringComparison.OrdinalIgnoreCase) >= 0;
                            if (isM3u8)
                            {
                                // r45: read only until the first URI line after #EXTINF / #EXT-X-STREAM-INF (max 64KB) —
                                // media playlists used to be fully read (~80KB) and then downloaded AGAIN, blowing the 3s budget.
                                while (n < 65536)
                                {
                                    if (n >= 2048 && FastHlsHasUri(Encoding.UTF8.GetString(buf, 0, n))) break;
                                    int r2 = await st.ReadAsync(buf.AsMemory(n, Math.Min(16384, 65536 - n)), ct).ConfigureAwait(false);
                                    if (r2 <= 0) break;
                                    n += r2;
                                }
                                string txt = Encoding.UTF8.GetString(buf, 0, n);
                                var hls = await ProbeFastHlsAsync(txt, finalBase, headers, ct).ConfigureAwait(false);
                                return (hls.w, hls.h, hls.mbps, 0); // first response was OK — the source is alive even if the variant parse came up empty
                            }
                        }
                        if (n >= 32768)
                        {
                            int tw, th;
                            if (ExtractBestDims(buf, n, out tw, out th)) { w = tw; h = th; break; }
                        }
                        if (sw.ElapsedMilliseconds >= 1200 && n >= 65536) break;
                    }
                    sw.Stop();
                    if (w < 240) ExtractBestDims(buf, n, out w, out h);
                    if (w >= 240 && h >= 200)
                    {
                        double secs = sw.Elapsed.TotalSeconds;
                        mbps = n > 0 && secs > 0.05 ? Math.Round(n / 1048576.0 / secs, 2) : 0;
                        return (w, h, mbps, 0);
                    }
                    if (totalLen > 3L * 1024 * 1024)
                    {
                        long tailStart = Math.Max(0, totalLen - 1048576);
                        using (var treq = BuildGetReq(url, headers, "bytes=" + tailStart + "-" + (totalLen - 1)))
                        using (var tresp = await DirectVideoHttp.SendAsync(treq, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false))
                        {
                            if (tresp.IsSuccessStatusCode)
                            {
                                using (var tst = await tresp.Content.ReadAsStreamAsync(ct).ConfigureAwait(false))
                                {
                                    byte[] tb = new byte[1048576];
                                    int tn = 0;
                                    while (tn < tb.Length && !ct.IsCancellationRequested)
                                    {
                                        int nr = await tst.ReadAsync(tb.AsMemory(tn, Math.Min(65536, tb.Length - tn)), ct).ConfigureAwait(false);
                                        if (nr <= 0) break;
                                        tn += nr;
                                        if (tn % 65536 == 0) { int tw2, th2; if (ExtractBestDims(tb, tn, out tw2, out th2)) { w = tw2; h = th2; break; } }
                                    }
                                    if (w < 240) ExtractBestDims(tb, tn, out w, out h);
                                }
                            }
                        }
                    }
                    if (w >= 240 && h >= 200) return (w, h, mbps, 0);
                    return (0, 0, 0, 0);
                }
            }
        }

        private static bool FastHlsHasUri(string txt)
        {
            if (string.IsNullOrEmpty(txt)) return false;
            bool hasTag = txt.IndexOf("#EXTINF", StringComparison.OrdinalIgnoreCase) >= 0 || txt.IndexOf("#EXT-X-STREAM-INF", StringComparison.OrdinalIgnoreCase) >= 0;
            if (!hasTag) return false;
            bool wantUri = false;
            foreach (var raw in txt.Split('\n'))
            {
                string l = raw.Trim();
                if (l.Length == 0) continue;
                if (l.StartsWith("#EXTINF", StringComparison.OrdinalIgnoreCase) || l.StartsWith("#EXT-X-STREAM-INF", StringComparison.OrdinalIgnoreCase)) { wantUri = true; continue; }
                if (l.StartsWith("#")) continue;
                if (wantUri) return true;
            }
            return false;
        }

        private static string FastHlsFirstUri(string txt)
        {
            if (string.IsNullOrEmpty(txt)) return null;
            bool wantUri = false;
            foreach (var raw in txt.Split('\n'))
            {
                string l = raw.Trim();
                if (l.Length == 0) continue;
                if (l.StartsWith("#EXTINF", StringComparison.OrdinalIgnoreCase) || l.StartsWith("#EXT-X-STREAM-INF", StringComparison.OrdinalIgnoreCase)) { wantUri = true; continue; }
                if (l.StartsWith("#")) continue;
                if (wantUri) return l;
            }
            return null;
        }

        private static async Task<(int w, int h, double mbps)> ProbeFastHlsAsync(string txt, string baseUrl, Dictionary<string, string> headers, CancellationToken ct)
        {
            if (string.IsNullOrEmpty(txt) || txt.IndexOf("#EXTM3U", StringComparison.OrdinalIgnoreCase) < 0) return (0, 0, 0);
            int varW = 0, varH = 0; long bestBw = -1; string variantUrl = null;
            bool hasStreamInf = txt.IndexOf("#EXT-X-STREAM-INF", StringComparison.OrdinalIgnoreCase) >= 0;
            if (hasStreamInf)
            {
                var lines = txt.Split('\n');
                for (int li = 0; li < lines.Length; li++)
                {
                    string ml = lines[li].Trim();
                    if (!ml.StartsWith("#EXT-X-STREAM-INF", StringComparison.OrdinalIgnoreCase)) continue;
                    int mw = 0, mh = 0; long bw = 0;
                    var mRes = Regex.Match(ml, @"RESOLUTION\s*=\s*(\d+)\s*[xX]\s*(\d+)", RegexOptions.IgnoreCase);
                    if (mRes.Success) { int.TryParse(mRes.Groups[1].Value, out mw); int.TryParse(mRes.Groups[2].Value, out mh); }
                    var mBw = Regex.Match(ml, @"BANDWIDTH\s*=\s*(\d+)", RegexOptions.IgnoreCase);
                    if (mBw.Success) long.TryParse(mBw.Groups[1].Value, out bw);
                    string uriLine = null;
                    for (int lj = li + 1; lj < lines.Length; lj++)
                    {
                        string cand = lines[lj].Trim();
                        if (cand.Length == 0) continue;
                        if (cand.StartsWith("#")) break;
                        uriLine = cand; break;
                    }
                    if (uriLine != null && (mw * (long)mh > varW * (long)varH || (mw * mh == varW * varH && bw > bestBw)))
                    {
                        varW = mw; varH = mh; bestBw = bw;
                        try { variantUrl = new Uri(new Uri(baseUrl), uriLine).ToString(); } catch { }
                    }
                }
                // r45: variant playlist already declares RESOLUTION -> trust it immediately, skip extra playlist+segment fetches.
                if (varW >= 240 && varH >= 200) return (varW, varH, 0);
            }
            if (txt.IndexOf("#EXT-X-KEY", StringComparison.OrdinalIgnoreCase) >= 0 && txt.IndexOf("METHOD=NONE", StringComparison.OrdinalIgnoreCase) < 0)
                return (0, 0, 0); // encrypted HLS segments cannot be SPS-parsed over plain HTTP -> let mpv fallback handle it
            int sw = 0, sh = 0; double mbps = 0; bool segFetched = false;
            string segUrl = null;
            if (hasStreamInf && variantUrl != null)
            {
                try
                {
                    using (var vreq = BuildGetReq(variantUrl, headers, null))
                    using (var vresp = await DirectVideoHttp.SendAsync(vreq, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false))
                    {
                        if (vresp.IsSuccessStatusCode)
                        {
                            using (var vst = await vresp.Content.ReadAsStreamAsync(ct).ConfigureAwait(false))
                            {
                                byte[] vb = new byte[65536]; int vn = 0;
                                while (vn < vb.Length && !ct.IsCancellationRequested)
                                {
                                    int r = await vst.ReadAsync(vb.AsMemory(vn, Math.Min(16384, vb.Length - vn)), ct).ConfigureAwait(false);
                                    if (r <= 0) break; vn += r;
                                    if (vn >= 2048 && FastHlsHasUri(Encoding.UTF8.GetString(vb, 0, vn))) break;
                                }
                                string vt = Encoding.UTF8.GetString(vb, 0, vn);
                                string segBase = (vresp.RequestMessage != null && vresp.RequestMessage.RequestUri != null) ? vresp.RequestMessage.RequestUri.ToString() : variantUrl;
                                string first = FastHlsFirstUri(vt);
                                if (first != null) { try { segUrl = new Uri(new Uri(segBase), first).ToString(); } catch { } }
                            }
                        }
                    }
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
                catch { }
            }
            else if (!hasStreamInf)
            {
                // r45: media playlist — reuse the playlist we already downloaded (no second fetch of the same playlist).
                string first = FastHlsFirstUri(txt);
                if (first != null) { try { segUrl = new Uri(new Uri(baseUrl), first).ToString(); } catch { } }
            }
            if (segUrl != null)
            {
                try
                {
                    using (var sreq = BuildGetReq(segUrl, headers, "bytes=0-524287"))
                    using (var sresp = await DirectVideoHttp.SendAsync(sreq, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false))
                    {
                        if (sresp.IsSuccessStatusCode)
                        {
                            using (var sst = await sresp.Content.ReadAsStreamAsync(ct).ConfigureAwait(false))
                            {
                                byte[] sb = new byte[524288]; int sn = 0; var ssw = Stopwatch.StartNew();
                                while (sn < sb.Length && !ct.IsCancellationRequested)
                                {
                                    int r = await sst.ReadAsync(sb.AsMemory(sn, Math.Min(65536, sb.Length - sn)), ct).ConfigureAwait(false);
                                    if (r <= 0) break; sn += r;
                                    if (sn >= 32768) { int tw, th; if (ExtractBestDims(sb, sn, out tw, out th)) { sw = tw; sh = th; break; } }
                                }
                                ssw.Stop();
                                if (sn > 0) segFetched = true;
                                if (sw < 240) ExtractBestDims(sb, sn, out sw, out sh);
                                if (sn > 0 && ssw.Elapsed.TotalSeconds > 0.05) mbps = Math.Round(sn / 1048576.0 / ssw.Elapsed.TotalSeconds, 2);
                            }
                        }
                    }
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
                catch { }
            }
            if (sw >= 240 && sh >= 200) return (sw, sh, mbps);
            if (segFetched && varW >= 240 && varH >= 200) return (varW, varH, mbps);
            return (0, 0, 0);
        }

        // HTTP throughput sampler ONLY for speed MB/s (never derives resolution from stream headers).
        // m3u8 playlists resolve to their first variant/segment and measure real video bytes, never playlist text.
        public static async Task<double> ProbeHttpSpeedOnlyAsync(string url, Dictionary<string, string> headers, int timeoutMs, CancellationToken ct)
        {
            return await ProbeHttpSpeedInternalAsync(url, headers, timeoutMs, 0, ct).ConfigureAwait(false);
        }

        private static async Task<double> ProbeHttpSpeedInternalAsync(string url, Dictionary<string, string> headers, int timeoutMs, int depth, CancellationToken ct)
        {
            if (string.IsNullOrEmpty(url)) return 0;
            using (var cts = CancellationTokenSource.CreateLinkedTokenSource(ct))
            {
                cts.CancelAfter(timeoutMs);
                try
                {
                    using (var req = BuildGetReq(url, headers, "bytes=0-4194303"))
                    using (var resp = await HttpUtil.Shared.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, cts.Token).ConfigureAwait(false))
                    {
                        if (!resp.IsSuccessStatusCode) return 0;
                        string ctType = "";
                        try { if (resp.Content.Headers.ContentType != null) ctType = resp.Content.Headers.ContentType.ToString(); } catch { }
                        bool isM3u8 = url.IndexOf(".m3u8", StringComparison.OrdinalIgnoreCase) >= 0
                            || ctType.IndexOf("mpegurl", StringComparison.OrdinalIgnoreCase) >= 0
                            || ctType.IndexOf("m3u8", StringComparison.OrdinalIgnoreCase) >= 0;
                        using (var st = await resp.Content.ReadAsStreamAsync(cts.Token).ConfigureAwait(false))
                        {
                            if (isM3u8)
                            {
                                if (depth >= 2) return 0; // never measure playlist text
                                byte[] pbuf = new byte[262144];
                                int ptotal = 0;
                                while (ptotal < pbuf.Length && !cts.IsCancellationRequested)
                                {
                                    int rn = await st.ReadAsync(pbuf.AsMemory(ptotal, Math.Min(16384, pbuf.Length - ptotal)), cts.Token).ConfigureAwait(false);
                                    if (rn <= 0) break;
                                    ptotal += rn;
                                    // r17: stop reading playlist early once we already have 8+ segments (avoids burning whole budget on huge episode lists)
                                    if (ptotal >= 4096)
                                    {
                                        string peekTxt = Encoding.UTF8.GetString(pbuf, 0, ptotal);
                                        if (peekTxt.IndexOf("#EXT-X-ENDLIST", StringComparison.OrdinalIgnoreCase) >= 0 || CountPlaylistUriLines(peekTxt) >= 8) break;
                                    }
                                }
                                string text = Encoding.UTF8.GetString(pbuf, 0, ptotal);
                                if (text.IndexOf("#EXTM3U", StringComparison.OrdinalIgnoreCase) < 0) return 0;
                                var lines = new List<string>();
                                string[] linesArr = text.Split(new[] { "\r\n", "\n" }, StringSplitOptions.RemoveEmptyEntries);
                                for (int li = 0; li < linesArr.Length; li++)
                                {
                                    string ln = linesArr[li].Trim();
                                    if (ln.Length == 0 || ln.StartsWith("#", StringComparison.Ordinal)) continue;
                                    lines.Add(ln);
                                }
                                if (lines.Count == 0) return 0;
                                string nextUrl;
                                try { nextUrl = new Uri(new Uri(url), lines[0]).ToString(); } catch { return 0; }
                                if (text.IndexOf("#EXT-X-STREAM-INF", StringComparison.OrdinalIgnoreCase) >= 0)
                                {
                                    return await ProbeHttpSpeedInternalAsync(nextUrl, headers, Math.Max(1500, (int)(timeoutMs * 0.7)), depth + 1, cts.Token).ConfigureAwait(false);
                                }
                                var segPick = lines[Math.Min(lines.Count - 1, Math.Max(0, lines.Count / 3))];
                                string segPickUrl = nextUrl;
                                try { segPickUrl = new Uri(new Uri(url), segPick).ToString(); } catch { }
                                return await MeasureSegmentThroughputAsync(segPickUrl, headers, Math.Max(3000, (int)(timeoutMs * 0.8)), cts.Token).ConfigureAwait(false);
                            }
                            return await ReadThroughputFromStreamAsync(st, cts.Token).ConfigureAwait(false);
                        }
                    }
                }
                catch { return 0; }
            }
        }

        private static int CountPlaylistUriLines(string text)
        {
            if (string.IsNullOrEmpty(text)) return 0;
            int cnt = 0;
            foreach (var raw in text.Split('\n'))
            {
                string s = raw.Trim();
                if (s.Length > 0 && s[0] != '#') cnt++;
            }
            return cnt;
        }

        private static async Task<double> MeasureSegmentThroughputAsync(string segUrl, Dictionary<string, string> headers, int timeoutMs, CancellationToken ct)
        {
            try
            {
                using (var cts = CancellationTokenSource.CreateLinkedTokenSource(ct))
                {
                    cts.CancelAfter(timeoutMs);
                    using (var req = BuildGetReq(segUrl, headers, "bytes=0-4194303"))
                    using (var resp = await HttpUtil.Shared.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, cts.Token).ConfigureAwait(false))
                    {
                        if (!resp.IsSuccessStatusCode) return 0;
                        using (var st = await resp.Content.ReadAsStreamAsync(cts.Token).ConfigureAwait(false))
                            return await ReadThroughputFromStreamAsync(st, cts.Token).ConfigureAwait(false);
                    }
                }
            }
            catch { return 0; }
        }

        private static async Task<double> ReadThroughputFromStreamAsync(Stream st, CancellationToken ct)
        {
            byte[] buf = new byte[65536];
            long total = 0;
            var sw = Stopwatch.StartNew();
            while (sw.ElapsedMilliseconds < 4000 && total < 4194304 && !ct.IsCancellationRequested)
            {
                try
                {
                    int n = await st.ReadAsync(buf.AsMemory(0, buf.Length), ct).ConfigureAwait(false);
                    if (n <= 0) break;
                    total += n;
                }
                catch { break; }
            }
            double secs = sw.Elapsed.TotalSeconds;
            return secs > 0.05 ? Math.Round(total / 1048576.0 / secs, 2) : 0;
        }

        // Hidden mpv instances decode actual video frames and report real video-params; never trusts playlist RESOLUTION tags.
        private static class MpvPixelProber
        {
            private static readonly SemaphoreSlim _poolSem = new SemaphoreSlim(4, 4); // r45: 4 concurrent mpv probes (HTTP fast lane runs first; per-handle hidden window)
            // G2: during main playback, at most ONE manual pixel probe may run (soft decode, no GPU hwdec contention).
            private static readonly SemaphoreSlim _playbackPixelSem = new SemaphoreSlim(1, 1);
            private sealed class PooledMpv { public IntPtr H; public System.Windows.Forms.Form Host; }
            private static readonly System.Collections.Concurrent.ConcurrentQueue<PooledMpv> _idle = new System.Collections.Concurrent.ConcurrentQueue<PooledMpv>();

            private static PooledMpv CreateHandle()
            {
                IntPtr h = MpvApi.mpv_create();
                if (h == IntPtr.Zero) throw new Exception("mpv_create failed");
                System.Windows.Forms.Form hostForm = null;
                try
                {
                    // r45: one dedicated hidden host window per mpv handle — sharing one HWND across concurrent probes caused
                    // 83x "[vo/gpu/win32] unable to create window!" / GPU context failures and 0x0 results.
                    hostForm = CreateHostForm();
                    IntPtr host = (hostForm != null && hostForm.IsHandleCreated) ? hostForm.Handle : IntPtr.Zero;
                    if (host != IntPtr.Zero)
                    {
                        MpvApi.mpv_set_option_string(h, "vo", "gpu");
                        MpvApi.mpv_set_option_string(h, "wid", host.ToInt64().ToString(System.Globalization.CultureInfo.InvariantCulture));
                    }
                    else MpvApi.mpv_set_option_string(h, "vo", "null");
                    MpvApi.mpv_set_option_string(h, "ao", "null");
                    MpvApi.mpv_set_option_string(h, "hwdec", "no");
                    MpvApi.mpv_set_option_string(h, "aid", "no");
                    MpvApi.mpv_set_option_string(h, "sid", "no");
                    MpvApi.mpv_set_option_string(h, "sub-auto", "no");
                    MpvApi.mpv_set_option_string(h, "ytdl", "no");
                    MpvApi.mpv_set_option_string(h, "cache", "yes");
                    MpvApi.mpv_set_option_string(h, "cache-secs", "12");
                    MpvApi.mpv_set_option_string(h, "demuxer-max-bytes", "32MiB");
                    MpvApi.mpv_set_option_string(h, "demuxer-max-back-bytes", "8MiB");
                    MpvApi.mpv_set_option_string(h, "network-timeout", "10");
                    MpvApi.mpv_set_option_string(h, "msg-level", "all=warn");
                    try { MpvApi.mpv_set_option_string(h, "log-file", Path.Combine(Storage.DataDir, "logs", "probe_mpv.log")); } catch { }
                    int r = MpvApi.mpv_initialize(h);
                    if (r < 0) throw new Exception("mpv_initialize rc=" + r);
                    return new PooledMpv { H = h, Host = hostForm };
                }
                catch
                {
                    try { MpvApi.mpv_terminate_destroy(h); } catch { }
                    DisposeHost(hostForm);
                    throw;
                }
            }

            private static System.Windows.Forms.Form CreateHostForm()
            {
                try
                {
                    var f = new System.Windows.Forms.Form
                    {
                        FormBorderStyle = System.Windows.Forms.FormBorderStyle.None,
                        StartPosition = System.Windows.Forms.FormStartPosition.Manual,
                        Location = new System.Drawing.Point(-3200, 0),
                        Size = new System.Drawing.Size(640, 360),
                        ShowInTaskbar = false,
                        Opacity = 1.0
                    };
                    f.CreateControl();
                    try
                    {
                        int ex = GetWindowLong(f.Handle, -20);
                        SetWindowLong(f.Handle, -20, ex | 0x08000000 | 0x80); // WS_EX_NOACTIVATE | WS_EX_TOOLWINDOW
                    }
                    catch { }
                    ShowWindow(f.Handle, 8); // SW_SHOWNA: visible without activation
                    return f;
                }
                catch { return null; }
            }

            private static void DisposeHost(System.Windows.Forms.Form f)
            {
                if (f == null) return;
                try { f.Close(); } catch { }
                try { f.Dispose(); } catch { }
            }

            [System.Runtime.InteropServices.DllImport("user32.dll")]
            private static extern bool ShowWindow(IntPtr hWnd, int nCmdShow);
            [System.Runtime.InteropServices.DllImport("user32.dll")]
            private static extern int GetWindowLong(IntPtr hWnd, int nIndex);
            [System.Runtime.InteropServices.DllImport("user32.dll")]
            private static extern int SetWindowLong(IntPtr hWnd, int nIndex, int dwNewLong);

            private static PooledMpv Rent()
            {
                PooledMpv p;
                while (_idle.TryDequeue(out p))
                {
                    if (p != null && p.H != IntPtr.Zero) return p;
                }
                return CreateHandle();
            }

            private static void Return(PooledMpv p, bool healthy)
            {
                if (p == null || p.H == IntPtr.Zero) return;
                if (!healthy)
                {
                    try { MpvApi.mpv_terminate_destroy(p.H); } catch { }
                    DisposeHost(p.Host);
                    return;
                }
                try
                {
                    MpvApi.Cmd(p.H, "stop");
                    MpvApi.Set(p.H, "http-header-fields", "");
                    // r37: also clear UA/Referer — pooled handles used to leak the previous site's identity cross-site.
                    MpvApi.Set(p.H, "user-agent", "");
                    MpvApi.Set(p.H, "referrer", "");
                    _idle.Enqueue(p);
                }
                catch
                {
                    try { MpvApi.mpv_terminate_destroy(p.H); } catch { }
                    DisposeHost(p.Host);
                }
            }

            // r51b→r57: the standalone precheck was folded into the fast lane (its status now kills dead
            // sources on the same request), so this function is retired.

            public static async Task<(int w, int h, double mbps, bool noFilm)> ProbePixelsAsync(string url, Dictionary<string, string> headers, int timeoutMs, CancellationToken ct, bool ignorePause = false)
            {
                bool entered = false;
                bool enteredPlaybackSem = false;
                bool playbackMode = ProbeHub.PauseByPlayback;
                IntPtr h = IntPtr.Zero;
                PooledMpv ph = null;
                bool healthy = true;
                try
                {
                    using (var cts = CancellationTokenSource.CreateLinkedTokenSource(ct))
                    {
                        cts.CancelAfter(timeoutMs + 1500);
                        if (playbackMode) { await _playbackPixelSem.WaitAsync(cts.Token).ConfigureAwait(false); enteredPlaybackSem = true; }
                        await _poolSem.WaitAsync(cts.Token).ConfigureAwait(false);
                        entered = true;
                        ph = Rent();
                        h = ph.H;
                        // G2: during playback decode pixels in software so probing never takes GPU hwdec sessions away from main player.
                        try { MpvApi.Set(h, "hwdec", playbackMode ? "no" : "auto-safe"); } catch { }
                        // Clear old headers & apply per-source anti-hotlink headers
                        MpvApi.Set(h, "http-header-fields", "");
                        MpvApi.Set(h, "referrer", "");
                        bool uaSet = false;
                        if (headers != null)
                        {
                            string ua, refh;
                            if (headers.TryGetValue("User-Agent", out ua) || headers.TryGetValue("user-agent", out ua)) { try { MpvApi.Set(h, "user-agent", ua); uaSet = true; } catch { } }
                            if (headers.TryGetValue("Referer", out refh) || headers.TryGetValue("Referer".ToLowerInvariant(), out refh) || headers.TryGetValue("referer", out refh)) { try { MpvApi.Set(h, "referrer", refh); } catch { } }
                            var parts = new List<string>();
                            foreach (var kv in headers)
                            {
                                if (string.IsNullOrWhiteSpace(kv.Key) || string.IsNullOrEmpty(kv.Value)) continue;
                                if (kv.Key.Contains(",") || kv.Value.Contains(",")) continue;
                                parts.Add(kv.Key + ": " + kv.Value);
                            }
                            if (parts.Count > 0) MpvApi.Set(h, "http-header-fields", string.Join(",", parts));
                        }
                        // r56: default the probe mpv to the same Chrome UA as playback — the pooled handle used to
                        // run with an empty UA, so UA-filtering sites passed the Chrome-UA precheck and then failed
                        // the mpv decode ("可播但测不出"). A per-line UA (set above) always wins.
                        if (!uaSet) { try { MpvApi.Set(h, "user-agent", QualityProbe.ChromeUa); } catch { } }

                        if (MpvApi.Cmd(h, "loadfile", url, "replace") < 0)
                        {
                            healthy = false;
                            return (0, 0, 0, false);
                        }
                        var sw = Stopwatch.StartNew();
                        bool connKicked = false;
                        bool coverChecked = false;
                        bool imgChecked = false;
                        bool audioOnlyChecked = false;
                        bool noFilm = false;
                        long fwPrev = -1; long fwPrevMs = 0; double bestMbps = 0;
                        (int, int) BestFilmTrack()
                        {
                            int cnt = ParseDim(MpvApi.Get(h, "track-list/count"));
                            if (cnt <= 0) cnt = 24;
                            var tl = new List<(int w, int h, bool image, string codec)>(Math.Min(cnt, 64));
                            for (int ti = 0; ti < cnt && ti < 64; ti++)
                            {
                                bool im = string.Equals(MpvApi.Get(h, "track-list/" + ti + "/image"), "true", StringComparison.OrdinalIgnoreCase)
                                       || string.Equals(MpvApi.Get(h, "track-list/" + ti + "/albumart"), "true", StringComparison.OrdinalIgnoreCase);
                                int tw = ParseDim(MpvApi.Get(h, "track-list/" + ti + "/demux-w"));
                                int th = ParseDim(MpvApi.Get(h, "track-list/" + ti + "/demux-h"));
                                tl.Add((tw, th, im, MpvApi.Get(h, "track-list/" + ti + "/codec") ?? ""));
                            }
                            var r = QualityProbe.PickFilmTrack(tl);
                            return (r.w, r.h);
                        }
                        while (sw.ElapsedMilliseconds < timeoutMs && !cts.IsCancellationRequested && (ignorePause || !ProbeHub.PauseByPlayback))
                        {
                            int w = (int)Math.Round(MpvApi.GetDoubleFast(h, "video-params/w"));
                            int hgt = (int)Math.Round(MpvApi.GetDoubleFast(h, "video-params/h"));
                            if (w < 240 || hgt < 200)
                            {
                                w = (int)Math.Round(MpvApi.GetDoubleFast(h, "width"));
                                hgt = (int)Math.Round(MpvApi.GetDoubleFast(h, "height"));
                            }
                            if (w < 240 || hgt < 200)
                            {
                                // r39: container-declared resolution lands at header parse — no first-frame decode needed,
                                // so a slow source still shows its quality badge before any pixel is decoded.
                                // r48l: pick the largest-area LANDSCAPE film track (was last-wins over all tracks).
                                var (dw, dh) = BestFilmTrack();
                                if (dw >= 240 && dh >= 200) { w = dw; hgt = dh; }
                            }
                            // r48l: cover-art guard — mpv can decode an embedded poster (MKV cover muxed as a plain video
                            // track, often without image/albumart flags) as the main video; video-params then report the
                            // poster (e.g. 1071x1610) which mapped to a fake 1080P. When the decoded frame is portrait or a
                            // still-image codec, prefer a landscape film track; until one is found, refuse a tier entirely.
                            if (w >= 240 && hgt >= 200 && !coverChecked)
                            {
                                string selCodec = "";
                                for (int ti = 0; ti < 64; ti++)
                                {
                                    if (!string.Equals(MpvApi.Get(h, "track-list/" + ti + "/selected"), "true", StringComparison.OrdinalIgnoreCase)) continue;
                                    if (!string.Equals(MpvApi.Get(h, "track-list/" + ti + "/type"), "video", StringComparison.OrdinalIgnoreCase)) continue;
                                    selCodec = MpvApi.Get(h, "track-list/" + ti + "/codec") ?? "";
                                    break;
                                }
                                if (!(hgt > w || IsImageLikeCodec(selCodec)))
                                {
                                    coverChecked = true; // real film frame decoded — trust it from now on
                                }
                                else
                                {
                                    var (cw, ch) = BestFilmTrack();
                                    if (cw >= 240 && ch >= 200 && cw >= ch) { w = cw; hgt = ch; coverChecked = true; }
                                    else { w = 0; hgt = 0; } // poster so far, no film track visible yet — retry next tick
                                }
                            }
                            // r56: no-film fast death — once the demuxer has parsed tracks, a stream whose ONLY video
                            // tracks are posters/covers (image flag or image-like codec) can never produce a film frame;
                            // waiting out the whole first-frame window is pure waste. Portrait REAL video (vertical
                            // dramas) is deliberately NOT dead here — codec decides, orientation does not.
                            if (!imgChecked && sw.ElapsedMilliseconds > 4000)
                            {
                                imgChecked = true;
                                int tCnt = ParseDim(MpvApi.Get(h, "track-list/count"));
                                if (tCnt > 0)
                                {
                                    int filmV = 0, imgV = 0;
                                    for (int ti = 0; ti < tCnt && ti < 64; ti++)
                                    {
                                        if (!string.Equals(MpvApi.Get(h, "track-list/" + ti + "/type"), "video", StringComparison.OrdinalIgnoreCase)) continue;
                                        bool im = string.Equals(MpvApi.Get(h, "track-list/" + ti + "/image"), "true", StringComparison.OrdinalIgnoreCase)
                                               || string.Equals(MpvApi.Get(h, "track-list/" + ti + "/albumart"), "true", StringComparison.OrdinalIgnoreCase);
                                        string cd = MpvApi.Get(h, "track-list/" + ti + "/codec") ?? "";
                                        if (im || IsImageLikeCodec(cd)) imgV++; else filmV++;
                                    }
                                    if (filmV == 0 && imgV > 0) { noFilm = true; break; }
                                }
                            }
                            // r56: audio-only streams (parsed, zero video tracks at all) never decode a frame either;
                            // give HLS/DASH a longer 7s grace before declaring them dead.
                            if (!audioOnlyChecked && sw.ElapsedMilliseconds > 7000)
                            {
                                audioOnlyChecked = true;
                                int tCnt2 = ParseDim(MpvApi.Get(h, "track-list/count"));
                                if (tCnt2 > 0)
                                {
                                    bool anyVideo = false;
                                    for (int ti = 0; ti < tCnt2 && ti < 64; ti++)
                                    {
                                        if (string.Equals(MpvApi.Get(h, "track-list/" + ti + "/type"), "video", StringComparison.OrdinalIgnoreCase)) { anyVideo = true; break; }
                                    }
                                    if (!anyVideo) { noFilm = true; break; }
                                }
                            }
                            // r40: measure download rate from the demuxer cache growth — no separate speed test.
                            long fw = ExtractFwBytes(MpvApi.Get(h, "demuxer-cache-state"));
                            if (fw >= 0)
                            {
                                if (fwPrev >= 0 && fw > fwPrev)
                                {
                                    double dtSec = (sw.ElapsedMilliseconds - fwPrevMs) / 1000.0;
                                    if (dtSec >= 0.2)
                                    {
                                        double mb = (fw - fwPrev) * 8.0 / dtSec / 1000000.0;
                                        if (mb > bestMbps && mb < 4000) bestMbps = mb;
                                    }
                                }
                                fwPrev = fw; fwPrevMs = sw.ElapsedMilliseconds;
                            }
                            if (w >= 240 && hgt >= 200)
                            {
                                string lbl = QualityFromLongSide(w, hgt);
                                if (!string.IsNullOrEmpty(lbl)) return (w, hgt, bestMbps, false);
                            }
                            if (sw.ElapsedMilliseconds > 3500 && !connKicked && ParseDim(MpvApi.Get(h, "track-list/count")) == 0)
                            {
                                // r39: server hung the connect past 10s (network-timeout did not fire) — kick a fresh
                                // loadfile instead of burning the whole poll budget on a dead connection.
                                connKicked = true;
                                try { MpvApi.Cmd(h, "stop"); } catch { }
                                try { MpvApi.Cmd(h, "loadfile", url, "replace"); } catch { }
                            }
                            if (MpvApi.GetBoolFast(h, "eof-reached") && sw.ElapsedMilliseconds > 3000) break;
                            await Task.Delay(120, cts.Token).ConfigureAwait(false);
                        }
                        // r51: diagnose why the first frame never landed — t=track count (0=stream never parsed),
                        // vp=video-params landed but no frame decoded, eof=stream ended early, fw=demux cache bytes seen.
                        try
                        {
                            Storage.Log("MpvPixel timeout t=" + ParseDim(MpvApi.Get(h, "track-list/count"))
                                + " vp=" + (int)Math.Round(MpvApi.GetDoubleFast(h, "video-params/w")) + "x" + (int)Math.Round(MpvApi.GetDoubleFast(h, "video-params/h"))
                                + " eof=" + MpvApi.GetBoolFast(h, "eof-reached") + " fw=" + fwPrev + " mbps=" + bestMbps.ToString("0.0"));
                        }
                        catch { }
                        return (0, 0, bestMbps, noFilm);
                    }
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested) { healthy = false; throw; }
                catch (Exception ex)
                {
                    healthy = false;
                    Storage.Log("MpvPixelProber err: " + ex.Message);
                    return (0, 0, 0, false);
                }
                finally
                {
                    if (ph != null) Return(ph, healthy);
                    if (entered) try { _poolSem.Release(); } catch { }
                    if (enteredPlaybackSem) try { _playbackPixelSem.Release(); } catch { }
                }
            }

            private static int ParseDim(string s)
            {
                try { return int.TryParse(s, out int v) ? v : 0; } catch { return 0; }
            }

            private static long ExtractFwBytes(string json)
            {
                try
                {
                    if (string.IsNullOrEmpty(json)) return -1;
                    using var doc = System.Text.Json.JsonDocument.Parse(json);
                    if (doc.RootElement.ValueKind != System.Text.Json.JsonValueKind.Object) return -1;
                    if (doc.RootElement.TryGetProperty("fw-bytes", out var el) && el.ValueKind == System.Text.Json.JsonValueKind.Number && el.TryGetInt64(out long v)) return v;
                }
                catch { }
                return -1;
            }
        }

        public class ProbeHubItem
        {
            public string LineKey = "";
            public string LineUid = "";
            public string SessionId = "";
            public string SearchCardKey = "";
            public string CandidateId = "";
            public int Priority = 0;
            public string NomLabel = "";
            public int NomScore;
            public bool IsFree;
            public bool Force;
            public bool ManualPriority;
            public bool SpreadAuto;
            public bool Stage3Auto;
            public bool SpeedOnly;
            public bool SlowSite; // r53: 这个站点连续解析不出播放地址——自动探测缩预算、排到队尾
            public string KnownLabel = "";
            public int KnownW = 0;
            public int KnownH = 0;
            public long Seq;
            public SourceConfig Src;
            public CatHost CatHost;
            public CatSite Cat;
            public JsonCmsSite JsonSite;
            public RawLine Line;
        }

        public class ProbeHubResult
        {
            public string LineKey = "";
            public string LineUid = "";
            public string SessionId = "";
            public string SearchCardKey = "";
            public string NomLabel = "";
            public string Label = "";
            public int Score = 0;
            public double Mbps = 0;
            public int Width = 0;
            public int Height = 0;
            public bool Failed = false;
            public string FailReason = "";
            public bool SpeedOnlyUpdate;
        }

        // Shared pixel/speed measurement engine: one queue across search cards and detail lines.
        // Never starves other pages; pauses (not cancels) during video playback and resumes afterwards.
        public static class ProbeHub
        {
            private static readonly ConcurrentDictionary<string, ProbeHubItem> _pending = new ConcurrentDictionary<string, ProbeHubItem>(StringComparer.Ordinal);
            private static readonly ConcurrentDictionary<string, long> _failedAt = new ConcurrentDictionary<string, long>(StringComparer.Ordinal);
            // r56: per-line failure CLASS — cooldown length follows the class (dead link 60min / first-frame
            // timeout 30min / generic error 10min) instead of one-size-10min. Capacity sweep stays with 批次⑥.
            private static readonly ConcurrentDictionary<string, byte> _failClass = new ConcurrentDictionary<string, byte>(StringComparer.Ordinal);
            private static readonly ConcurrentDictionary<string, byte> _inFlight = new ConcurrentDictionary<string, byte>(StringComparer.Ordinal);
            private class RunCtsEntry { public CancellationTokenSource Cts; public bool Manual; }
            private static readonly ConcurrentDictionary<int, RunCtsEntry> _runCts = new ConcurrentDictionary<int, RunCtsEntry>();
            private static int _runSeq = 0;
            private static long _submitSeq = 0;

            // r56: failure-class cooldown matrix (pure; covered by selftest).
            public const byte FailClsError = 0, FailClsTimeout = 1, FailClsDeath = 2;
            public static long FailCooldownTicksFor(byte cls)
                => cls == FailClsDeath ? 60L * 60L * 10000000L
                 : cls == FailClsTimeout ? 30L * 60L * 10000000L
                 : 10L * 60L * 10000000L;
            public static byte ClassifyFailReason(string reason)
            {
                if (string.IsNullOrEmpty(reason)) return FailClsError;
                if (reason.StartsWith("源拒发 HTTP", StringComparison.Ordinal) || reason.StartsWith("无正片轨", StringComparison.Ordinal)) return FailClsDeath;
                if (reason.StartsWith("首帧超时", StringComparison.Ordinal)) return FailClsTimeout;
                return FailClsError;
            }
            private static void RecordFail(string lineKey, byte cls)
            {
                if (string.IsNullOrEmpty(lineKey)) return;
                _failedAt[lineKey] = DateTime.UtcNow.Ticks;
                _failClass[lineKey] = cls;
            }

            // r58: play-time reuse of the probe's own resolve — the probe already paid the (up to 12~30s)
            // resolve cost seconds before the user clicks play; reusing it removes a whole resolve from the
            // start-up path. Bounded + short TTL (play URLs can be short-lived tokens); same-episode only.
            private sealed class PlayResolveEntry { public ResolvedPlay Rp; public string PlayId; public long Ticks; }
            private static readonly ConcurrentDictionary<string, PlayResolveEntry> _playResolve = new ConcurrentDictionary<string, PlayResolveEntry>(StringComparer.Ordinal);
            internal const long PlayResolveTtlTicks = 180L * TimeSpan.TicksPerSecond;
            private static void RememberPlayResolve(string lineKey, ResolvedPlay rp, string playId)
            {
                if (string.IsNullOrEmpty(lineKey) || rp == null || string.IsNullOrEmpty(rp.Url)) return;
                if (_playResolve.Count > 240)
                {
                    foreach (var old in _playResolve.ToArray().OrderBy(kv => kv.Value.Ticks).Take(60)) _playResolve.TryRemove(old.Key, out _);
                }
                _playResolve[lineKey] = new PlayResolveEntry { Rp = rp, PlayId = playId, Ticks = DateTime.UtcNow.Ticks };
            }
            public static bool TryGetFreshPlayResolve(string lineKey, string playId, out ResolvedPlay rp)
            {
                rp = null;
                if (string.IsNullOrEmpty(lineKey) || _playResolve.Count == 0) return false;
                if (!_playResolve.TryGetValue(lineKey, out var e) || e == null || e.Rp == null) return false;
                long age = DateTime.UtcNow.Ticks - e.Ticks;
                if (age < 0 || age > PlayResolveTtlTicks) return false;
                if (!string.Equals(e.PlayId ?? "", playId ?? "", StringComparison.Ordinal)) return false; // 只复用同一集
                rp = e.Rp;
                return true;
            }
            // r58: selftest hook — TTL + same-episode guard on the play-resolve reuse path.
            public static bool PlayResolveCacheSelfProbe()
            {
                string k = "r58_playresolve_key";
                try
                {
                    RememberPlayResolve(k, new ResolvedPlay { Url = "https://example.com/a.m3u8" }, "ep1");
                    if (!TryGetFreshPlayResolve(k, "ep1", out var rp1) || rp1.Url != "https://example.com/a.m3u8") return false;
                    if (TryGetFreshPlayResolve(k, "ep2", out _)) return false; // 不同集不得复用
                    _playResolve[k].Ticks = DateTime.UtcNow.Ticks - PlayResolveTtlTicks - TimeSpan.TicksPerSecond;
                    if (TryGetFreshPlayResolve(k, "ep1", out _)) return false; // 过期不得复用
                    return true;
                }
                finally { _playResolve.TryRemove(k, out _); }
            }

            public static Func<ProbeHubItem, bool> ShouldSkipBeforeRun = null;
            public static Action<ProbeHubItem> JobDroppedBeforeRun = null;
            public static Action<ProbeHubItem> JobRequeued = null;

            public static bool ShouldRequeueForPlaybackCancel(bool pauseByPlayback, bool manualPriority)
            {
                return pauseByPlayback && !manualPriority;
            }

            // r53: 探测自适应按「源|站点」统计解析失败，键与 CatHost 的熔断键一致；只记猫源站点
            //（JSON/Emby 不走猫站那套十几秒的解析预算）。
            internal static string ResolveSiteKey(ProbeHubItem it)
            {
                if (it == null || it.Cat == null) return "";
                return (it.Src != null ? it.Src.Id : "") + "|" + it.Cat.Key;
            }

            public static bool IsInFlightOrPending(string key)
            {
                return _inFlight.ContainsKey(key) || _pending.ContainsKey(key);
            }

            // Selftest/diagnostic read-only snapshot of pending jobs for one session (does not remove or run them).
            public static List<ProbeHubItem> SnapshotPendingForSession(string sessionId)
            {
                return _pending.Values.Where(x => x != null && string.Equals(x.SessionId, sessionId, StringComparison.Ordinal)).ToList();
            }
            public static List<ProbeHubItem> RemovePendingWhere(Func<ProbeHubItem, bool> pred)
            {
                var removed = new List<ProbeHubItem>();
                if (pred == null) return removed;
                foreach (var kv in _pending)
                {
                    bool hit = false;
                    try { hit = pred(kv.Value); } catch { }
                    if (hit && _pending.TryRemove(kv.Key, out var taken)) removed.Add(taken);
                }
                return removed;
            }

            public static bool IsFailedRecently(string key)
            {
                if (string.IsNullOrEmpty(key)) return false;
                if (!_failedAt.TryGetValue(key, out var t)) return false;
                byte cls = _failClass.TryGetValue(key, out var c) ? c : FailClsError;
                return (DateTime.UtcNow.Ticks - t) < FailCooldownTicksFor(cls);
            }

            // r56: selftest hook — class-aware cooldown read path (dict-backed, time-shifted entries).
            public static bool CooldownMatrixSelfProbe()
            {
                string k = "r56_cls_selfprobe_key";
                try
                {
                    RecordFail(k, FailClsDeath);
                    _failedAt[k] = DateTime.UtcNow.Ticks - 30L * 60L * 10000000L; // 30min ago, Death class → still cooling
                    if (!IsFailedRecently(k)) return false;
                    _failedAt[k] = DateTime.UtcNow.Ticks - 61L * 60L * 10000000L; // 61min ago → expired even for Death
                    if (IsFailedRecently(k)) return false;
                    RecordFail(k, FailClsError);
                    _failedAt[k] = DateTime.UtcNow.Ticks - 11L * 60L * 10000000L; // 11min ago, Error class → expired (10min)
                    return !IsFailedRecently(k);
                }
                finally { _failedAt.TryRemove(k, out _); _failClass.TryRemove(k, out _); }
            }

            // r51c: 播放失败反馈闭环——某条线真机播放卡死（P2 两连失败）时由播放器回传，30 分钟内排序降权
            // （等效 timeout=0，掉到未实测标称之下），探测冷却 10min 不自动补测；再次探测成功即清除。
            private static readonly ConcurrentDictionary<string, DateTime> _playbackFailedAt = new ConcurrentDictionary<string, DateTime>(StringComparer.Ordinal);
            public static void ReportPlaybackFailure(string lineKey)
            {
                if (string.IsNullOrEmpty(lineKey)) return;
                _playbackFailedAt[lineKey] = DateTime.UtcNow;
                RecordFail(lineKey, FailClsError);
            }
            public static bool IsPlaybackFailedRecently(string lineKey)
            {
                return _playbackFailedAt.TryGetValue(lineKey, out var t) && (DateTime.UtcNow - t).TotalMinutes < 30;
            }
            internal static void ClearPlaybackFailure(string lineKey) { _playbackFailedAt.TryRemove(lineKey, out _); }

            public static void RetainOnlyCandidate(string sessionId, string candidateId)
            {
                var dropped = new List<ProbeHubItem>();
                foreach (var kv in _pending)
                {
                    // Keep search-card & manual force jobs; drop stale auto detail queues and non-selected candidates.
                    if (string.IsNullOrEmpty(kv.Value.SessionId) || kv.Value.Force || kv.Value.ManualPriority || kv.Value.SpreadAuto) continue;
                    if (!string.Equals(kv.Value.SessionId, sessionId, StringComparison.Ordinal)
                        || !string.Equals(kv.Value.CandidateId ?? "", candidateId ?? "", StringComparison.Ordinal))
                    {
                        if (_pending.TryRemove(kv.Key, out var taken)) dropped.Add(taken);
                    }
                }
                foreach (var d in dropped)
                {
                    try { if (JobDroppedBeforeRun != null) JobDroppedBeforeRun(d); } catch { }
                }
            }

            private static readonly SemaphoreSlim _wake = new SemaphoreSlim(0, 64);
            private static System.Threading.Timer _watchdogTimer = null;
            private static readonly ConcurrentQueue<ProbeHubResult> _outQ = new ConcurrentQueue<ProbeHubResult>();
            private static readonly object _emitGate = new object();
            private static System.Threading.Timer _emitTimer = null;
            private static int _workersStarted = 0;
            public static volatile bool PauseByPlayback = false;
            public static event Action<List<ProbeHubResult>> BatchReady;

            public static void CancelInFlightForPlayback()
            {
                foreach (var kv in _runCts)
                {
                    // Manual probes explicitly requested by the user keep running across playback transitions.
                    if (kv.Value != null && !kv.Value.Manual)
                    {
                        try { kv.Value.Cts.Cancel(); } catch { }
                    }
                }
            }

            public static void ResumeFromPlayback()
            {
                PauseByPlayback = false;
                int n = Math.Min(32, Math.Max(8, _pending.Count));
                for (int i = 0; i < n; i++) { try { _wake.Release(); } catch { } }
            }

            private static void RequeuePending(ProbeHubItem job)
            {
                if (job == null || string.IsNullOrEmpty(job.LineKey)) return;
                // If stage-3 job is now withdrawn (candidate already got real 4K), drop it for good and reset its badge.
                if (job.Stage3Auto && !job.ManualPriority && !job.Force && ShouldSkipBeforeRun != null)
                {
                    bool drop = false;
                    try { drop = ShouldSkipBeforeRun(job); } catch { }
                    if (drop)
                    {
                        try { if (JobDroppedBeforeRun != null) JobDroppedBeforeRun(job); } catch { }
                        return;
                    }
                }
                // Never overwrite a newer/force job that was queued for the same line while we were running.
                if (!_pending.TryGetValue(job.LineKey, out var cur) || cur == null || cur.Seq <= job.Seq)
                {
                    _pending[job.LineKey] = job;
                    MarkOrderDirty(); // r57: pending content changed → next pickup rebuilds the order cache
                }
                try { if (JobRequeued != null) JobRequeued(job); } catch { }
            }

            // r57: sorted-order cache — the rank sort used to run on EVERY worker pickup (O(n log n) each).
            // Every comparator input is submit-time-immutable (rank inputs, SlowSite, Priority, NomScore, Seq),
            // so the order only changes when items are ADDED or requeued: rebuild on mutation, then workers
            // consume removals from the frozen snapshot in head order.
            private static readonly object _orderGate = new object();
            private static List<ProbeHubItem> _orderCache = null;
            private static volatile bool _orderDirty = true;
            private static void MarkOrderDirty() { _orderDirty = true; }
            private static List<ProbeHubItem> OrderSnapshot()
            {
                lock (_orderGate)
                {
                    if (_orderDirty || _orderCache == null)
                    {
                        _orderCache = _pending.Values.OrderBy(x => QualityProbe.GetProbeQueueRank(x.NomLabel, x.Priority, x.ManualPriority, x.Src != null && string.Equals(x.Src.Kind, "emby", StringComparison.OrdinalIgnoreCase), x.Line != null && QualityProbe.IsFreeFlagLine(x.Line.Flag, x.Line.IsFree), !string.IsNullOrEmpty(x.SearchCardKey))).ThenBy(x => x.SlowSite ? 1 : 0).ThenByDescending(x => x.Priority).ThenByDescending(x => x.NomScore).ThenBy(x => x.Seq).ToList();
                        _orderDirty = false;
                    }
                    return _orderCache;
                }
            }

            private static int _emitPending = 0;
            private static void EnqueueResult(ProbeHubResult r)
            {
                if (r == null || string.IsNullOrEmpty(r.LineKey)) return;
                _outQ.Enqueue(r);
                lock (_emitGate)
                {
                    if (_emitTimer == null)
                    {
                        _emitTimer = new System.Threading.Timer(_ =>
                        {
                            // r57: fixed window — the scheduled flush is never postponed by later results;
                            // the flag resets first so results landing during the drain schedule the next window.
                            Interlocked.Exchange(ref _emitPending, 0);
                            var batch = new List<ProbeHubResult>();
                            ProbeHubResult item;
                            while (_outQ.TryDequeue(out item)) batch.Add(item);
                            if (batch.Count > 0 && BatchReady != null) { try { BatchReady(batch); } catch { } }
                        }, null, 450, Timeout.Infinite);
                        Interlocked.Exchange(ref _emitPending, 1);
                    }
                    // r57: was Change(450, Infinite) on EVERY result — a steady backfill stream postponed the
                    // push indefinitely. Fixed window: only schedule when nothing is scheduled; the pending
                    // flush fires on time and carries everything queued up to that moment.
                    else if (Interlocked.CompareExchange(ref _emitPending, 1, 0) == 0) _emitTimer.Change(450, Timeout.Infinite);
                }
            }

            public static void Submit(IEnumerable<ProbeHubItem> items, bool force = false)
            {
                if (items == null) return;
                int added = 0;
                foreach (var it in items)
                {
                    if (it == null || string.IsNullOrEmpty(it.LineKey) || it.Line == null || it.Line.Eps == null || it.Line.Eps.Count == 0) continue;
                    if (force) it.Force = true;
                    it.SlowSite = SiteBreaker.IsSlowSite(ResolveSiteKey(it));
                    if (_inFlight.ContainsKey(it.LineKey)) continue;
                    if (it.SpeedOnly)
                    {
                        // Speed-only jobs target lines that ALREADY have a probed label (so IsProbed skip must not apply).
                        // Never flip Force=true; respect _pending dedupe and a 20-min cooldown per line.
                        if (_pending.ContainsKey(it.LineKey)) continue;
                        if (SpeedOnlyInCooldown(it.LineKey)) continue;
                        _speedOnlyTriedUtcTicks[it.LineKey] = DateTime.UtcNow.Ticks;
                    }
                    else
                    {
                        if (_pending.ContainsKey(it.LineKey) && !force) continue;
                        string lbl; int sc; double mbps;
                        if (!force && IsProbed(it.LineKey, out lbl, out sc, out mbps)) continue;
                        if (!force && IsFailedRecently(it.LineKey)) continue;
                    }
                    it.Seq = Interlocked.Increment(ref _submitSeq);
                    _pending[it.LineKey] = it; // force jobs can replace/bump pending duplicate priority
                    MarkOrderDirty(); // r57: pending content changed → next pickup rebuilds the order cache
                    added++;
                    try { _wake.Release(); } catch { }
                }
                if (added > 0 || _workersStarted == 0) EnsureWorkers();
            }

            private static void EnsureWorkers()
            {
                if (Interlocked.CompareExchange(ref _workersStarted, 1, 0) != 0) return;
                for (int i = 0; i < 16; i++) _ = Task.Run(async () => { await WorkerLoop(); }); // r41: 16 workers (resolve runs in parallel, 8 mpv/HTTP probe slots)
                // Watchdog: never let pending jobs starve if wake signals were consumed during playback pause.
                _watchdogTimer = new System.Threading.Timer(_ =>
                {
                    try
                    {
                        if (PauseByPlayback || _pending.Count == 0) return;
                        int n = Math.Min(16, _pending.Count);
                        for (int i = 0; i < n; i++) { try { _wake.Release(); } catch { } }
                    }
                    catch { }
                }, null, 5000, 5000);
            }

            private static async Task WorkerLoop()
            {
                while (true)
                {
                    try
                    {
                        await _wake.WaitAsync();
                        ProbeHubItem job = null;
                        // r57: consume from the cached sorted snapshot (rebuilt only when pending mutates) —
                        // no per-pickup LINQ sort. The snapshot list is never mutated, only replaced.
                        var snap = OrderSnapshot();
                        // r51c: 领取即原子占位 _inFlight——修「取出后才标记」窗口内重复提交导致同线并发双测。
                        foreach (var cand in snap)
                        {
                            if (!_pending.TryRemove(cand.LineKey, out var taken)) continue;
                            if (_inFlight.TryAdd(taken.LineKey, 1)) { job = taken; break; }
                            // 已有同线任务在跑：把较新的放回 pending（保序），防止丢更新
                            _pending.AddOrUpdate(taken.LineKey, taken, (_, cur) => cur.Seq > taken.Seq ? cur : taken);
                        }
                        if (job == null) continue;
                        if (job.Stage3Auto && !job.ManualPriority && !job.Force && ShouldSkipBeforeRun != null)
                        {
                            bool dropBeforeRun = false;
                            try { dropBeforeRun = ShouldSkipBeforeRun(job); } catch { }
                            if (dropBeforeRun)
                            {
                                _inFlight.TryRemove(job.LineKey, out _);
                                try { if (JobDroppedBeforeRun != null) JobDroppedBeforeRun(job); } catch { }
                                continue;
                            }
                        }
                        if (PauseByPlayback && !job.ManualPriority) { _inFlight.TryRemove(job.LineKey, out _); RequeuePending(job); await Task.Delay(300); continue; }
                        int rid = Interlocked.Increment(ref _runSeq);
                        try { await RunOne(job, rid); } finally { _inFlight.TryRemove(job.LineKey, out _); }
                    }
                    catch { await Task.Delay(300); }
                }
            }

            private static async Task RunOne(ProbeHubItem job, int rid)
            {
                using (var cts = new CancellationTokenSource(32000))
                {
                    _runCts[rid] = new RunCtsEntry { Cts = cts, Manual = job.ManualPriority };
                    var rsw = Stopwatch.StartNew(); // r53: 探测耗时写进日志，看预算花在哪一段
                    try
                    {
                        ResolvedPlay rp = null;
                        string pid = job.Line.Eps[0].PlayId;
                        // r50: cat-site JS resolve is slow (cold bundle + remote API); 12s connect budget (P1-07 口径), manual 15s
                        // r53: 连续解析不出的慢站自动探测只给 5s（手动仍 15s，用户在等这一条）
                        int resMs = SiteBreaker.ResolveBudgetFor(job.SlowSite, job.ManualPriority);
                        string resKey = ResolveSiteKey(job);
                        // r51c: 解析单独预算——超时取消底层任务（Emby 内部网络调用已接 token），不再白占连接
                        using var resolveCts = System.Threading.CancellationTokenSource.CreateLinkedTokenSource(cts.Token);
                        resolveCts.CancelAfter(resMs);
                        var playTask = Task.Run(async () =>
                        {
                            try
                            {
                                if (job.Cat != null && job.Src != null)
                                {
                                    var ch = job.CatHost ?? CatManager.ForSource(job.Src);
                                    if (ch != null) return await ch.PlaySiteAsync(job.Cat, job.Line.Flag, pid, resMs, "", cts.Token, forProbe: true);
                                    return (ResolvedPlay)null;
                                }
                                if (job.JsonSite != null) return await AppServices.Json.PlayAsync(job.JsonSite, job.Line.Flag, pid); // 同步直链，无需取消
                                if (job.Src != null && job.Src.Kind == "emby") return await AppServices.Emby.PlayAsync(job.Src, job.Line.Flag, pid, resolveCts.Token);
                            }
                            catch { }
                            return (ResolvedPlay)null;
                        });
                        try { await Task.WhenAny(playTask, Task.Delay(resMs, cts.Token)); } catch { }
                        if (!playTask.IsCompleted) { try { resolveCts.Cancel(); } catch { } } // r51c: 超时后取消底层解析
                        if (cts.IsCancellationRequested)
                        {
                            if (job.SpeedOnly) { if (PauseByPlayback) ReleaseSpeedOnlyCooldown(job.LineKey); return; }
                            if (ShouldRequeueForPlaybackCancel(PauseByPlayback, job.ManualPriority)) RequeuePending(job); // paused by playback: resume later
                            else { RecordFail(job.LineKey, FailClsError); EmitFail(job, "探测中断"); } // non-pause cancel/32s timeout: must settle badge
                            return;
                        }
                        if (playTask.Status == TaskStatus.RanToCompletion) rp = playTask.Result;
                        // r50: 非直链(parse=1)不再拒测——正常播放本就不管 ParseFlag 直接播，探测照做：
                        // 真能播的解析流现在测得出画质；真是网页的会在像素阶段失败落 timeout，不再被提前误杀。
                        if (rp == null || string.IsNullOrEmpty(rp.Url) || !rp.Url.StartsWith("http", StringComparison.OrdinalIgnoreCase))
                        {
                            string reason = rp == null ? "播放地址解析超时/返回空" : "非法播放URL";
                            if (job.SpeedOnly) { ReleaseSpeedOnlyCooldown(job.LineKey); return; }
                            Storage.Log("Probe fail resolve flag=" + (job.Line.Flag ?? "") + " key=" + job.LineKey + " reason=" + reason + " ms=" + rsw.ElapsedMilliseconds + " budget=" + resMs + (job.SlowSite ? " slow" : ""));
                            // r53: 解析失败按站点累计；连续 3 次后这个站点的自动探测缩预算、排到最后
                            if (resKey.Length > 0) SiteBreaker.RecordResolveFail(resKey, job.Cat.CleanName);
                            RecordFail(job.LineKey, ClassifyFailReason(reason));
                            EmitFail(job, reason);
                            return;
                        }
                        if (resKey.Length > 0) SiteBreaker.RecordResolveOk(resKey);
                        RememberPlayResolve(job.LineKey, rp, pid); // r58: probe already paid the resolve — let play reuse it (same episode, 3min TTL)
                        string uk = UrlCacheKey(rp.Url) + "|flag:" + (job.Line.Flag ?? "");
                        QVal cachedU;
                        var ulk = _urlLocks.GetOrAdd(uk, _ => new SemaphoreSlim(1, 1));
                        await ulk.WaitAsync(cts.Token);
                        try
                        {
                            if (job.SpeedOnly)
                            {
                                string klbl = job.KnownLabel ?? "";
                                int kw = job.KnownW, kh = job.KnownH; double curMb;
                                if (TryGetProbedDetail(job.LineKey, out string tLbl, out int tSc, out curMb, out int cw, out int ch) && !string.IsNullOrEmpty(tLbl))
                                {
                                    if (curMb > 0.01) return; // already filled concurrently
                                    klbl = tLbl; kw = cw; kh = ch;
                                }
                                if (string.IsNullOrEmpty(klbl) || !IsStandardProbedLabel(klbl)) return;
                                int ksc = QualityScoreOf(klbl);
                                if (!job.Force && _probedByUrl.TryGetValue(uk, out var cu0) && cu0.Mbps > 0.01)
                                {
                                    RememberProbed(job.LineKey, klbl, ksc, cu0.Mbps, kw, kh);
                                    EnqueueResult(new ProbeHubResult { LineKey = job.LineKey, LineUid = job.LineUid, SessionId = job.SessionId, SearchCardKey = job.SearchCardKey, NomLabel = job.NomLabel, Label = klbl, Score = ksc, Mbps = cu0.Mbps, Width = kw, Height = kh, SpeedOnlyUpdate = true });
                                    return;
                                }
                                double smb = 0;
                                try { smb = await ProbeHttpSpeedOnlyAsync(rp.Url, rp.Headers, 8500, cts.Token).ConfigureAwait(false); } catch { }
                                if (smb <= 0.01)
                                {
                                    if (PauseByPlayback && !job.ManualPriority) ReleaseSpeedOnlyCooldown(job.LineKey);
                                    return; // never emit fail or touch existing resolution badge for speed-only fill
                                }
                                RememberProbed(job.LineKey, klbl, ksc, smb, kw, kh);
                                if (_probedByUrl.TryGetValue(uk, out var cu1) && cu1.Mbps <= 0.01) { cu1.Mbps = smb; _probedByUrl[uk] = cu1; } // r36: struct copy must be written back or the URL speed cache never fills
                                EnqueueResult(new ProbeHubResult { LineKey = job.LineKey, LineUid = job.LineUid, SessionId = job.SessionId, SearchCardKey = job.SearchCardKey, NomLabel = job.NomLabel, Label = klbl, Score = ksc, Mbps = smb, Width = kw, Height = kh, SpeedOnlyUpdate = true });
                                return;
                            }                            if (!job.Force && _probedByUrl.TryGetValue(uk, out cachedU) && IsStandardProbedLabel(cachedU.Label))
                            {
                                RememberProbed(job.LineKey, cachedU.Label, cachedU.Score, cachedU.Mbps, cachedU.Width, cachedU.Height);
                                EnqueueResult(new ProbeHubResult { LineKey = job.LineKey, LineUid = job.LineUid, SessionId = job.SessionId, SearchCardKey = job.SearchCardKey, NomLabel = job.NomLabel, Label = cachedU.Label, Score = QualityScoreOf(cachedU.Label), Mbps = cachedU.Mbps, Width = cachedU.Width, Height = cachedU.Height });
                                return;
                            }
                            // r37: Emby Static=true direct links remux huge MKV headers before the first frame — longer budget.
                            bool embySrc = (job.Src != null && string.Equals(job.Src.Kind, "emby", StringComparison.OrdinalIgnoreCase))
                                           || job.LineKey.StartsWith("src_emby", StringComparison.Ordinal);
                            // r40: Emby lines never stream-probe — MediaStreams metadata is the real file resolution.
                            // Cat lines get a tight 6s budget and speed is measured from the probe's own download
                            // instead of a separate 9s test.
                            (int w, int h, double mbps, bool noFilm) dims = (rp.RealWidth, rp.RealHeight, 0, false);
                            // r57: fast lane FIRST — its HTTP status subsumes the old r51b precheck: a dead or
                            // unauthorized source now dies on the SAME request that tries the header parse, so
                            // one round trip replaces two (precheck Range-0-0 + fast-lane GET both hit the URL).
                            if (string.IsNullOrEmpty(rp.Url) || rp.Url.StartsWith("http://", StringComparison.OrdinalIgnoreCase) || rp.Url.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
                            {
                                (int w, int h, double mbps, int st) fast = default;
                                bool fastTransportErr = false;
                                try
                                {
                                    fast = await ProbeRealQualityFastAsync(rp.Url, rp.Headers, 4000, cts.Token).ConfigureAwait(false);
                                }
                                catch (OperationCanceledException) when (cts.IsCancellationRequested) { throw; }
                                catch { fastTransportErr = true; } // same rule as the old precheck: transport errors never kill the line
                                if (!fastTransportErr && fast.st >= 400)
                                {
                                    Storage.Log("Probe precheck HTTP " + fast.st + " flag=" + (job.Line.Flag ?? "") + " key=" + job.LineKey);
                                    RecordFail(job.LineKey, FailClsDeath);
                                    EmitFail(job, "源拒发 HTTP " + fast.st);
                                    return;
                                }
                                if (fast.w >= 240 && fast.h >= 200 && IsStandardProbedLabel(QualityFromLongSide(fast.w, fast.h)))
                                    dims = (fast.w, fast.h, fast.mbps, false);
                            }
                            if (!(dims.w >= 240 && dims.h >= 200))
                            {
                                // r51: 6s→10s first-frame window — token-stream cold starts (qq/bili tk, MPD/DASH) regularly land past 6s.
                                if (!(dims.w >= 240 && dims.h >= 200))
                                    dims = await MpvPixelProber.ProbePixelsAsync(rp.Url, rp.Headers, 10000, cts.Token, job.ManualPriority).ConfigureAwait(false);
                                // r51: manual probes get one extended retry — the user is waiting on exactly this line.
                                // r56: a poster-only / audio-only stream never gains a film track, so the 15s retry is pointless.
                                if (!(dims.w >= 240 && dims.h >= 200) && !dims.noFilm && job.ManualPriority && !PauseByPlayback && !cts.IsCancellationRequested)
                                    dims = await MpvPixelProber.ProbePixelsAsync(rp.Url, rp.Headers, 15000, cts.Token, true).ConfigureAwait(false);
                            }
                            if (cts.IsCancellationRequested && ShouldRequeueForPlaybackCancel(PauseByPlayback, job.ManualPriority)) { RequeuePending(job); return; }
                            if (PauseByPlayback && ShouldRequeueForPlaybackCancel(PauseByPlayback, job.ManualPriority)) { RequeuePending(job); return; }
                            string realLbl = QualityFromLongSide(dims.w, dims.h);
                            if (dims.w >= 240 && dims.h >= 200 && IsStandardProbedLabel(realLbl))
                            {
                                int realSc = QualityScoreOf(realLbl);
                                double keepMb = 0; int pw = 0, ph = 0;
                                string pl = ""; int ps = 0;
                                if (TryGetProbedDetail(job.LineKey, out pl, out ps, out keepMb, out pw, out ph)) { } else keepMb = 0;
                                if (dims.mbps > 0.01) keepMb = Math.Round(dims.mbps, 1); // r40: probe-measured download rate wins
                                RememberProbed(job.LineKey, realLbl, realSc, keepMb, dims.w, dims.h);
                                ClearPlaybackFailure(job.LineKey); // r51c: 重测成功清播放失败降权
                                _probedByUrl[uk] = new QVal { Label = realLbl, Score = realSc, Real = true, Mbps = keepMb, Width = dims.w, Height = dims.h };
                                if (_probedByUrl.Count > 8000) { foreach (var kvOld in _probedByUrl.Keys.Take(2000)) _probedByUrl.TryRemove(kvOld, out _); } // r51c: URL 缓存有界
                                Storage.Log("Probe ok flag=" + (job.Line.Flag ?? "") + " got=" + dims.w + "x" + dims.h + " label=" + realLbl + " mbps=" + keepMb.ToString("0.0") + (job.ManualPriority ? " manual" : " auto") + (embySrc ? " emby" : "") + " ms=" + rsw.ElapsedMilliseconds + (job.SlowSite ? " slow" : ""));
                                // 1) Emit resolution badge IMMEDIATELY (2-4s), never held hostage by the speed test.
                                EnqueueResult(new ProbeHubResult { LineKey = job.LineKey, LineUid = job.LineUid, SessionId = job.SessionId, SearchCardKey = job.SearchCardKey, NomLabel = job.NomLabel, Label = realLbl, Score = realSc, Mbps = keepMb, Width = dims.w, Height = dims.h });
                                // 2) r40: speed comes from the probe download itself (dims.mbps) - no separate 9s test.
                            }
                            else
                            {
                                if (dims.noFilm)
                                {
                                    Storage.Log("Probe fail nofilm flag=" + (job.Line.Flag ?? "") + " key=" + job.LineKey + " ms=" + rsw.ElapsedMilliseconds);
                                    RecordFail(job.LineKey, FailClsDeath);
                                    EmitFail(job, "无正片轨（仅海报/图片轨或无视频轨）");
                                }
                                else
                                {
                                    Storage.Log("Probe fail pixel flag=" + (job.Line.Flag ?? "") + " key=" + job.LineKey + $" got={dims.w}x{dims.h} label={realLbl} paused={PauseByPlayback} ms={rsw.ElapsedMilliseconds} resMs={resMs}");
                                    RecordFail(job.LineKey, FailClsTimeout);
                                    EmitFail(job, "首帧超时（源可能需要会员令牌）");
                                }
                            }
                        }
                        finally { try { ulk.Release(); } catch { } }
                    }
                    catch (OperationCanceledException)
                    {
                        if (job.SpeedOnly) { if (PauseByPlayback) ReleaseSpeedOnlyCooldown(job.LineKey); return; }
                        if (ShouldRequeueForPlaybackCancel(PauseByPlayback, job.ManualPriority)) RequeuePending(job);
                        else { RecordFail(job.LineKey, FailClsError); EmitFail(job, "探测中断"); }
                        return;
                    }
                    catch
                    {
                        if (job.SpeedOnly) { if (PauseByPlayback) ReleaseSpeedOnlyCooldown(job.LineKey); return; }
                        if (cts.IsCancellationRequested && ShouldRequeueForPlaybackCancel(PauseByPlayback, job.ManualPriority)) { RequeuePending(job); return; }
                        RecordFail(job.LineKey, FailClsError);
                        EmitFail(job, "探测异常");
                    }
                    finally { _runCts.TryRemove(rid, out _); }
                }
            }

            private static void EmitFail(ProbeHubItem job, string reason = null)
            {
                try { EnqueueResult(new ProbeHubResult { LineKey = job.LineKey, LineUid = job.LineUid, SessionId = job.SessionId, SearchCardKey = job.SearchCardKey, NomLabel = job.NomLabel, Failed = true, FailReason = reason ?? "" }); } catch { }
            }
        }

        public static async Task<List<TOut>> ParallelMap<TIn, TOut>(IEnumerable<TIn> items, int maxParallel, Func<TIn, CancellationToken, Task<TOut>> fn, CancellationToken ct)
        {
            var list = items.ToList();
            var res = new TOut[list.Count];
            int next = -1;
            int workers = Math.Max(1, Math.Min(maxParallel, Math.Max(1, list.Count)));
            var tasks = Enumerable.Range(0, workers).Select(async _ =>
            {
                while (true)
                {
                    if (ct.IsCancellationRequested) break;
                    int idx = Interlocked.Increment(ref next);
                    if (idx >= list.Count) break;
                    try { res[idx] = await fn(list[idx], ct).ConfigureAwait(false); }
                    catch (OperationCanceledException) when (ct.IsCancellationRequested) { break; }
                    catch { }
                }
            }).ToList();
            try { await Task.WhenAll(tasks).ConfigureAwait(false); } catch { }
            return res.ToList();
        }

    }
}
