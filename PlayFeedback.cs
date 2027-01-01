using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;

namespace PlayerShell
{
    // r59 智能选源第一步：线路级播放反馈账本（内存 + 落盘），喂出信任分参与线路排序。
    // 键 = ProbeKey（站点|线路|集摘要），与画质缓存同口径：无片名、无地址、无账号，纯本地数字。
    // 打分铁律：画质档优先级不变，信任分只在同画质档内决定先后；样本不足 2 条一律中性。
    internal static class PlayFeedback
    {
        public const int KindComplete = 0;   // 看到片尾（含跳片尾后到尾）/自然进集
        public const int KindLongWatch = 1;  // ≥5min 后主动退出（中性偏正）
        public const int KindShortWatch = 2; // <5min 主动退出（轻负：可能只是不看了）
        public const int KindStall = 3;      // 看门狗卡顿重连（负）
        public const int KindFail = 4;       // 多次重连救不回（重负）
        public const int KindStartSlow = 5;  // 起播 >20s（轻负）
        public const int KindStartFast = 6;  // 起播 ≤8s（轻正）

        public sealed class Sample { public int K { get; set; } public int Ms { get; set; } public long T { get; set; } }

        private sealed class LineStat { public readonly List<Sample> Samples = new List<Sample>(); }

        private const int MaxSamples = 12;
        private const int DiskVersion = 1;
        private static readonly long WindowTicks = 7L * 24 * 3600 * TimeSpan.TicksPerSecond;
        private static readonly ConcurrentDictionary<string, LineStat> _book = new ConcurrentDictionary<string, LineStat>(StringComparer.Ordinal);
        private static readonly object _saveGate = new object();
        private static System.Threading.Timer _saveTimer;
        private static int _loaded;

        private static string FeedbackPath { get { try { return Path.Combine(Storage.DataDir, "play_feedback.json"); } catch { return ""; } } }

        public static void Record(string probeKey, int kind, int startMs)
        {
            if (string.IsNullOrEmpty(probeKey) || kind < 0 || kind > 6) return;
            EnsureLoaded();
            var st = _book.GetOrAdd(probeKey, _ => new LineStat());
            lock (st)
            {
                st.Samples.Add(new Sample { K = kind, Ms = Math.Max(0, startMs), T = DateTime.UtcNow.Ticks });
                if (st.Samples.Count > MaxSamples) st.Samples.RemoveRange(0, st.Samples.Count - MaxSamples);
            }
            ScheduleSave();
        }

        // 每条播放会话最多记两个信号（起播 + 结局），换线/退出时按已看时长收尾。
        // 样本 <2 条 → -1（中性）；否则 0~100。均值口径：单条坏样本不毁线。
        public static int TrustScore(string probeKey)
        {
            if (string.IsNullOrEmpty(probeKey)) return -1;
            EnsureLoaded();
            if (!_book.TryGetValue(probeKey, out var st) || st == null) return -1;
            Sample[] snap;
            lock (st)
            {
                long now = DateTime.UtcNow.Ticks;
                snap = st.Samples.Where(s => s != null && s.T <= now && now - s.T <= WindowTicks).ToArray();
            }
            if (snap.Length < 2) return -1;
            int pts = 0;
            foreach (var s in snap)
            {
                switch (s.K)
                {
                    case KindComplete: pts += 36; break;
                    case KindLongWatch: pts += 16; break;
                    case KindShortWatch: pts -= 12; break;
                    case KindStall: pts -= 20; break;
                    case KindFail: pts -= 40; break;
                    case KindStartSlow: pts -= 8; break;
                    case KindStartFast: pts += 8; break;
                }
            }
            int score = 50 + pts / snap.Length;
            return Math.Max(0, Math.Min(100, score));
        }

        internal static int SampleCount(string probeKey)
        {
            if (string.IsNullOrEmpty(probeKey)) return 0;
            EnsureLoaded();
            return _book.TryGetValue(probeKey, out var st) && st != null ? st.Samples.Count : 0;
        }

        internal static void Wipe(string probeKey) { if (!string.IsNullOrEmpty(probeKey)) _book.TryRemove(probeKey, out _); }
        internal static void WipeAll() { _book.Clear(); }
        // r59 selftest hook: push every stored sample to a fixed age so window-expiry can be asserted.
        internal static void AgeAllForTest(long ageTicks)
        {
            long now = DateTime.UtcNow.Ticks;
            foreach (var kv in _book)
            {
                if (kv.Value == null) continue;
                lock (kv.Value) foreach (var s in kv.Value.Samples) s.T = now - ageTicks;
            }
        }

        // ---------------- 落盘（与 probe_cache 同模式：脏标记 + 4s 延迟合并写） ----------------
        private static void EnsureLoaded()
        {
            if (Interlocked.CompareExchange(ref _loaded, 1, 0) != 0) return;
            try
            {
                string p = FeedbackPath;
                if (string.IsNullOrEmpty(p) || !File.Exists(p)) return;
                var d = JsonSerializer.Deserialize<DiskFile>(File.ReadAllText(p));
                if (d == null || d.V != DiskVersion || d.Lines == null) return;
                long now = DateTime.UtcNow.Ticks;
                foreach (var kv in d.Lines)
                {
                    if (string.IsNullOrEmpty(kv.Key) || kv.Value == null) continue;
                    var fresh = kv.Value.Where(s => s != null && s.T <= now && now - s.T <= WindowTicks).ToList();
                    if (fresh.Count == 0) continue;
                    if (fresh.Count > MaxSamples) fresh.RemoveRange(0, fresh.Count - MaxSamples);
                    var st = _book.GetOrAdd(kv.Key, _ => new LineStat());
                    lock (st) st.Samples.AddRange(fresh);
                }
            }
            catch { }
        }

        private static void ScheduleSave()
        {
            lock (_saveGate)
            {
                if (_saveTimer == null) _saveTimer = new System.Threading.Timer(_ => FlushSave(), null, 4000, System.Threading.Timeout.Infinite);
                else _saveTimer.Change(4000, System.Threading.Timeout.Infinite);
            }
        }

        private static void FlushSave()
        {
            try
            {
                string p = FeedbackPath;
                if (string.IsNullOrEmpty(p)) return;
                string json = DumpJson();
                var dir = Path.GetDirectoryName(p);
                if (!string.IsNullOrEmpty(dir) && !Directory.Exists(dir)) Directory.CreateDirectory(dir);
                File.WriteAllText(p, json);
            }
            catch { }
        }

        public sealed class DiskFile { public int V { get; set; } public Dictionary<string, List<Sample>> Lines { get; set; } = new Dictionary<string, List<Sample>>(); }

        public static string DumpJson()
        {
            EnsureLoaded();
            var d = new DiskFile { V = DiskVersion };
            long now = DateTime.UtcNow.Ticks;
            foreach (var kv in _book)
            {
                if (string.IsNullOrEmpty(kv.Key) || kv.Value == null) continue;
                List<Sample> snap;
                lock (kv.Value) snap = kv.Value.Samples.Where(s => s != null && s.T <= now && now - s.T <= WindowTicks).ToList();
                if (snap.Count > 0) d.Lines[kv.Key] = snap;
            }
            return JsonSerializer.Serialize(d);
        }

        public static void LoadJson(string json)
        {
            if (string.IsNullOrEmpty(json)) return;
            var d = JsonSerializer.Deserialize<DiskFile>(json);
            if (d == null || d.V != DiskVersion || d.Lines == null) return;
            long now = DateTime.UtcNow.Ticks;
            foreach (var kv in d.Lines)
            {
                if (string.IsNullOrEmpty(kv.Key) || kv.Value == null) continue;
                var fresh = kv.Value.Where(s => s != null && s.T <= now && now - s.T <= WindowTicks).ToList();
                if (fresh.Count == 0) continue;
                var st = _book.GetOrAdd(kv.Key, _ => new LineStat());
                lock (st)
                {
                    st.Samples.AddRange(fresh);
                    if (st.Samples.Count > MaxSamples) st.Samples.RemoveRange(0, st.Samples.Count - MaxSamples);
                }
            }
        }
    }
}
