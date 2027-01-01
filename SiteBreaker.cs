using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Threading;

namespace PlayerShell
{
    // r53: 站点熔断 + 探测自适应的规则。
    // 判断本身是纯函数（AppRules.SelfTest 覆盖）；状态按「源|站点」记在内存，并落一份小文件
    // （site_breaker.json）让下次启动直接沿用，不用每次都撞满三次才发现站点坏了。
    // 文件里只有站点键和几个计数，没有地址、片名或任何账号信息。
    internal static class SiteBreaker
    {
        public const int InitFailThreshold = 3;      // 连续初始化失败 3 次才跳过
        public const int SearchFailThreshold = 3;    // 连续搜索失败 3 次才跳过
        public const int ResolveFailThreshold = 3;   // 连续解析不出播放地址 3 次才算慢站
        public static readonly TimeSpan InitCooldown = TimeSpan.FromMinutes(30);
        public static readonly TimeSpan SearchCooldown = TimeSpan.FromMinutes(10);
        public static readonly TimeSpan ResolveCooldown = TimeSpan.FromMinutes(30);
        public static readonly TimeSpan StaleAfter = TimeSpan.FromHours(12); // 上次失败超过 12 小时，累计清零
        public const int ResolveBudgetMs = 12000;
        public const int ResolveBudgetSlowMs = 5000;
        public const int ResolveBudgetManualMs = 15000;

        public sealed class Health
        {
            public int InitFails { get; set; }
            public int SearchFails { get; set; }
            public int ResolveFails { get; set; }
            public long InitSkipUntilTicks { get; set; }
            public long SearchSkipUntilTicks { get; set; }
            public long LastFailUtcTicks { get; set; }
            public long LastResolveFailUtcTicks { get; set; }
            internal readonly object Gate = new object();
        }

        // ---------------- 纯规则（自测覆盖） ----------------
        public static bool ShouldTrip(int consecutiveFails, int threshold) => threshold > 0 && consecutiveFails >= threshold;

        public static bool IsSkipping(long skipUntilTicks, long nowTicks) => skipUntilTicks > nowTicks;

        public static bool IsStale(long lastFailTicks, long nowTicks) => lastFailTicks <= 0 || (nowTicks - lastFailTicks) > StaleAfter.Ticks;

        public static int ResolveBudgetFor(bool slowSite, bool manual) => manual ? ResolveBudgetManualMs : (slowSite ? ResolveBudgetSlowMs : ResolveBudgetMs);

        public static bool IsSlowSite(int resolveFails, long lastResolveFailTicks, long nowTicks)
            => ShouldTrip(resolveFails, ResolveFailThreshold) && lastResolveFailTicks > 0
               && nowTicks >= lastResolveFailTicks && (nowTicks - lastResolveFailTicks) < ResolveCooldown.Ticks;

        // ---------------- 运行状态 ----------------
        private static readonly ConcurrentDictionary<string, Health> _map = new ConcurrentDictionary<string, Health>(StringComparer.Ordinal);
        private static readonly object _fileLock = new object();
        private static int _loaded = 0;
        private static bool _persist = true;
        private static string FilePath => System.IO.Path.Combine(Storage.DataDir, "site_breaker.json");

        internal static void SetPersistForTest(bool on) { _persist = on; }
        internal static void ClearForTest(string key) { EnsureLoaded(); _map.TryRemove(key, out _); }

        private static void EnsureLoaded()
        {
            if (Interlocked.CompareExchange(ref _loaded, 1, 0) != 0) return;
            try
            {
                if (!System.IO.File.Exists(FilePath)) return;
                var obj = JsonSerializer.Deserialize<Dictionary<string, Health>>(System.IO.File.ReadAllText(FilePath));
                if (obj == null) return;
                long now = DateTime.UtcNow.Ticks;
                foreach (var kv in obj)
                {
                    if (string.IsNullOrEmpty(kv.Key) || kv.Value == null) continue;
                    var h = kv.Value;
                    if (IsStale(h.LastFailUtcTicks, now)) { h.InitFails = 0; h.SearchFails = 0; h.ResolveFails = 0; }
                    if (h.InitFails == 0 && h.SearchFails == 0 && h.ResolveFails == 0
                        && !IsSkipping(h.InitSkipUntilTicks, now) && !IsSkipping(h.SearchSkipUntilTicks, now)) continue;
                    _map[kv.Key] = h;
                }
            }
            catch (Exception ex) { Storage.Log("Site breaker load err: " + ex.Message); }
        }

        private static Health Get(string key)
        {
            EnsureLoaded();
            return _map.GetOrAdd(key, _ => new Health());
        }

        private static bool Have(string key, out Health h)
        {
            EnsureLoaded();
            return _map.TryGetValue(key, out h);
        }

        private static void Save()
        {
            if (!_persist) return;
            try
            {
                lock (_fileLock)
                {
                    var snap = _map.ToDictionary(kv => kv.Key, kv => kv.Value, StringComparer.Ordinal);
                    Storage.WriteCacheFileAtomic(FilePath, JsonSerializer.Serialize(snap));
                }
            }
            catch (Exception ex) { Storage.Log("Site breaker save err: " + ex.Message); }
        }

        public static void RecordInitFail(string key, string label = null)
        {
            if (string.IsNullOrEmpty(key)) return;
            var h = Get(key);
            lock (h.Gate)
            {
                long now = DateTime.UtcNow.Ticks;
                bool first = h.InitFails == 0 || IsStale(h.LastFailUtcTicks, now);
                if (IsStale(h.LastFailUtcTicks, now)) { h.InitFails = 0; h.SearchFails = 0; h.ResolveFails = 0; }
                h.LastFailUtcTicks = now;
                h.InitFails++;
                bool save = first;
                if (ShouldTrip(h.InitFails, InitFailThreshold) && !IsSkipping(h.InitSkipUntilTicks, now))
                {
                    h.InitSkipUntilTicks = now + InitCooldown.Ticks;
                    save = true;
                    if (label != null) Storage.Log("Site breaker: skip " + label + " for " + (int)InitCooldown.TotalMinutes + "min (" + h.InitFails + " init fails in a row)");
                }
                if (save) Save();
            }
        }

        public static void RecordInitOk(string key)
        {
            if (string.IsNullOrEmpty(key) || !Have(key, out var h)) return;
            lock (h.Gate)
            {
                if (h.InitFails == 0 && h.InitSkipUntilTicks == 0) return;
                h.InitFails = 0; h.InitSkipUntilTicks = 0;
                Save();
            }
        }

        public static void RecordSearchFail(string key, string label = null)
        {
            if (string.IsNullOrEmpty(key)) return;
            var h = Get(key);
            lock (h.Gate)
            {
                long now = DateTime.UtcNow.Ticks;
                bool first = h.SearchFails == 0 || IsStale(h.LastFailUtcTicks, now);
                if (IsStale(h.LastFailUtcTicks, now)) { h.InitFails = 0; h.SearchFails = 0; h.ResolveFails = 0; }
                h.LastFailUtcTicks = now;
                h.SearchFails++;
                bool save = first;
                if (ShouldTrip(h.SearchFails, SearchFailThreshold) && !IsSkipping(h.SearchSkipUntilTicks, now))
                {
                    h.SearchSkipUntilTicks = now + SearchCooldown.Ticks;
                    save = true;
                    if (label != null) Storage.Log("Site breaker: skip " + label + " for " + (int)SearchCooldown.TotalMinutes + "min (" + h.SearchFails + " search fails in a row)");
                }
                if (save) Save();
            }
        }

        public static void RecordSearchOk(string key)
        {
            if (string.IsNullOrEmpty(key) || !Have(key, out var h)) return;
            lock (h.Gate)
            {
                if (h.SearchFails == 0 && h.SearchSkipUntilTicks == 0) return;
                h.SearchFails = 0; h.SearchSkipUntilTicks = 0;
                Save();
            }
        }

        public static void RecordResolveFail(string key, string label = null)
        {
            if (string.IsNullOrEmpty(key)) return;
            var h = Get(key);
            lock (h.Gate)
            {
                long now = DateTime.UtcNow.Ticks;
                bool wasSlow = IsSlowSite(h.ResolveFails, h.LastResolveFailUtcTicks, now); // 这次失败之前的状态
                if (IsStale(h.LastFailUtcTicks, now)) { h.InitFails = 0; h.SearchFails = 0; h.ResolveFails = 0; }
                h.LastFailUtcTicks = now;
                h.ResolveFails++;
                h.LastResolveFailUtcTicks = now;
                // 已经是慢站的后续失败不重复落盘、不重复记日志；只在刚变成慢站那一刻记一行
                if (!wasSlow) Save();
                if (!wasSlow && IsSlowSite(h.ResolveFails, h.LastResolveFailUtcTicks, now) && label != null)
                    Storage.Log("Site breaker: slow site " + label + " — auto-probe resolve budget " + ResolveBudgetSlowMs + "ms, queued last (" + h.ResolveFails + " resolve fails in a row)");
            }
        }

        public static void RecordResolveOk(string key)
        {
            if (string.IsNullOrEmpty(key) || !Have(key, out var h)) return;
            lock (h.Gate)
            {
                if (h.ResolveFails == 0) return;
                h.ResolveFails = 0; h.LastResolveFailUtcTicks = 0;
                Save();
            }
        }

        public static bool IsInitSkipped(string key)
            => !string.IsNullOrEmpty(key) && Have(key, out var h) && IsSkipping(h.InitSkipUntilTicks, DateTime.UtcNow.Ticks);

        public static bool IsSearchSkipped(string key)
        {
            if (string.IsNullOrEmpty(key) || !Have(key, out var h)) return false;
            long now = DateTime.UtcNow.Ticks;
            return IsSkipping(h.InitSkipUntilTicks, now) || IsSkipping(h.SearchSkipUntilTicks, now);
        }

        public static bool IsSlowSite(string key)
            => !string.IsNullOrEmpty(key) && Have(key, out var h) && IsSlowSite(h.ResolveFails, h.LastResolveFailUtcTicks, DateTime.UtcNow.Ticks);
    }
}
