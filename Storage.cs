using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Threading;

namespace PlayerShell
{
    public static class Storage
    {
        private static readonly string TestDataDirEnv = Environment.GetEnvironmentVariable("PLAYER_SHELL_TEST_DATA_DIR");
        public static readonly string DataDir = !string.IsNullOrEmpty(TestDataDirEnv) ? TestDataDirEnv : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "PlayerShell");
        public static readonly string LogDir = Path.Combine(DataDir, "logs");
        public static readonly string CatRunDir = Path.Combine(DataDir, "cat-runtime");
        public static readonly string ImgCacheDir = Path.Combine(DataDir, "imgcache");
        public const string PureMumaoUrl = "https://gh-proxy.cc/https://raw.githubusercontent.com/aaaaa2780009/cat-bundle/main/cat/index.js.md5";
        private static bool? _pureDistFlagCache = null;
        public static List<SourceConfig> SanitizeSourcesForMode(List<SourceConfig> list, bool pureMode)
        {
            var res = new List<SourceConfig>();
            if (list == null) return res;
            foreach (var s in list)
            {
                if (s == null) continue;
                if (!pureMode && string.Equals(s.Id, BuiltinSourceIds.PureMumao, StringComparison.Ordinal)) continue;
                res.Add(s);
            }
            return res;
        }

        public static bool IsPureDistMode()
        {
            if (_pureDistFlagCache == null)
            {
                bool flag = false;
                try { flag = File.Exists(Path.Combine(AppContext.BaseDirectory, "pure_dist.flag")); } catch { }
                _pureDistFlagCache = flag;
            }
            return _pureDistFlagCache.Value;
        }

        private static readonly object _lock = new object();
        private static readonly object _diskLock = new object();
        private static readonly object _dirtyLock = new object();
        private static readonly JsonSerializerOptions JsonOpt = new JsonSerializerOptions
        {
            WriteIndented = true,
            Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
        };

        public static AppSettings Settings;
        public static List<FavItem> Favs = new List<FavItem>();
        public static List<HistoryItem> History = new List<HistoryItem>();
        public static Dictionary<string, SkipRecord> Skips = new Dictionary<string, SkipRecord>();
        public static string DeviceId;

        // Async batched persistence state (in-memory models always update immediately under _lock).
        private static int _initGen = 0;
        private static bool _dSettings, _dFavs, _dHistory, _dSkips;
        private static DateTime _firstDirtyAt = DateTime.MinValue;
        private static System.Threading.Timer _dirtyTimer;
        private static readonly object _dirtyTimerLock = new object();

        public static long SaveRequests = 0;
        public static long DiskWriteBatches = 0;
        public static long JsonFilesWritten = 0;

        // Batched log queue (no File.AppendAllText per line on hot threads).
        private static readonly ConcurrentQueue<string> _logQueue = new ConcurrentQueue<string>();
        private static readonly object _logFlushLock = new object();
        private static System.Threading.Timer _logTimer;
        private static int _logTimerArmed = 0;
        public static long LogLinesQueued = 0;
        public static long LogWriteBatches = 0;

        public static void Init()
        {
            // Flush any pending writes from a previous generation before re-reading from disk.
            try { FlushAll(); } catch { }

            lock (_lock)
            {
                _initGen++;
                lock (_dirtyLock)
                {
                    _dSettings = _dFavs = _dHistory = _dSkips = false;
                    _firstDirtyAt = DateTime.MinValue;
                }

                Directory.CreateDirectory(DataDir);
                Directory.CreateDirectory(LogDir);
                Directory.CreateDirectory(CatRunDir);
                Directory.CreateDirectory(ImgCacheDir);

                bool hasSettingsFile = File.Exists(Path.Combine(DataDir, "settings.json"));
                Settings = ReadJson<AppSettings>(Path.Combine(DataDir, "settings.json")) ?? new AppSettings();
                DeviceId = File.Exists(Path.Combine(DataDir, "device.id")) ? File.ReadAllText(Path.Combine(DataDir, "device.id")).Trim() : null;
                if (string.IsNullOrEmpty(DeviceId))
                {
                    DeviceId = Guid.NewGuid().ToString("N");
                    File.WriteAllText(Path.Combine(DataDir, "device.id"), DeviceId);
                }
                if (Settings.Sources == null) Settings.Sources = new List<SourceConfig>();
                // Restore DPAPI passwords / Emby tokens into memory, and migrate legacy plaintext ones to encrypted on disk right away.
                if (RestorePasswordsAfterLoad(Settings)) SaveSettings();

                // Pure distribution mode: exactly ONE built-in Mumao cat source, ZERO Emby/OkEmby defaults.
                if (IsPureDistMode())
                {
                    bool changedPure = false;
                    var existingPure = Settings.Sources.FirstOrDefault(x => x != null && x.Id == BuiltinSourceIds.PureMumao);
                    if (existingPure == null)
                    {
                        Settings.Sources.Add(new SourceConfig { Id = BuiltinSourceIds.PureMumao, Kind = "cat", Name = "沐猫源", Url = PureMumaoUrl, On = true });
                        changedPure = true;
                    }
                    else if (!existingPure.On || existingPure.Url != PureMumaoUrl || existingPure.Kind != "cat")
                    {
                        existingPure.Kind = "cat"; existingPure.Name = "沐猫源"; existingPure.Url = PureMumaoUrl; existingPure.On = true;
                        changedPure = true;
                    }
                    if (changedPure) SaveSettings();
                }
                else
                {
                    // r21: non-pure formal edition must never keep pure-package-only duplicate builtin source
                    int beforeSrcCnt = Settings.Sources.Count;
                    Settings.Sources = SanitizeSourcesForMode(Settings.Sources, false);
                    if (Settings.Sources.Count != beforeSrcCnt) SaveSettings();
                }

                string flagPath = Path.Combine(DataDir, "initialized.flag");
                if (!File.Exists(flagPath))
                {
                    try { File.WriteAllText(flagPath, "1"); } catch { }
                }
                if (!hasSettingsFile && Settings.Sources.Count == 0)
                {
                    Settings.Sources.Add(new SourceConfig
                    {
                        Id = "src_cat_main",
                        Kind = "cat",
                        Name = "沐猫源",
                        Url = PureMumaoUrl,
                        On = true
                    });
                    SaveSettings();
                }

                Favs = ReadJson<List<FavItem>>(Path.Combine(DataDir, "favorites.json")) ?? new List<FavItem>();
                History = ReadJson<List<HistoryItem>>(Path.Combine(DataDir, "history.json")) ?? new List<HistoryItem>();
                Skips = ReadJson<Dictionary<string, SkipRecord>>(Path.Combine(DataDir, "skips.json")) ?? new Dictionary<string, SkipRecord>();
            }
        }

        public static readonly object ModelLock = _lock;

        // Per-source isolated cat runtime directory so multiple cat bundles run concurrently.
        public static string GetCatWorkDir(string sourceId)
        {
            try
            {
                string firstId = null;
                lock (_lock)
                {
                    if (Settings != null && Settings.Sources != null)
                        foreach (var s in Settings.Sources) if (s.Kind == "cat") { firstId = s.Id; break; }
                }
                if (string.IsNullOrEmpty(firstId) || firstId == sourceId) return CatRunDir;
                string safe = string.Concat((sourceId ?? "src").Split(Path.GetInvalidFileNameChars()));
                string dir = Path.Combine(CatRunDir, safe);
                Directory.CreateDirectory(dir);
                string rootDb = Path.Combine(CatRunDir, "default.db.json");
                string subDb = Path.Combine(dir, "default.db.json");
                if (!File.Exists(subDb) && File.Exists(rootDb))
                {
                    try { File.Copy(rootDb, subDb, true); } catch { }
                }
                return dir;
            }
            catch { return CatRunDir; }
        }

        public static T ReadJson<T>(string path) where T : class
        {
            string raw = null;
            try
            {
                lock (_lock)
                {
                    if (File.Exists(path))
                    {
                        raw = File.ReadAllText(path);
                        if (!string.IsNullOrWhiteSpace(raw)) return JsonSerializer.Deserialize<T>(raw, JsonOpt);
                    }
                }
            }
            catch (Exception ex) { Log("ReadJson main corrupt " + Path.GetFileName(path) + ": " + ex.Message); }

            // Main missing or corrupt: try .bak WITHOUT overwriting the good .bak with corrupt main bytes
            try
            {
                string bak = path + ".bak";
                if (File.Exists(bak))
                {
                    string rawBak = File.ReadAllText(bak);
                    if (!string.IsNullOrWhiteSpace(rawBak))
                    {
                        var v = JsonSerializer.Deserialize<T>(rawBak, JsonOpt);
                        if (v != null)
                        {
                            try { File.Copy(path, path + ".corrupt_" + DateTime.Now.ToString("yyyyMMddHHmmss"), false); } catch { }
                            lock (_diskLock) { AtomicWriteFile(path, rawBak, false); }
                            Log("ReadJson recovered from .bak: " + Path.GetFileName(path));
                            return v;
                        }
                    }
                }
            }
            catch (Exception ex) { Log("ReadJson bak failed " + Path.GetFileName(path) + ": " + ex.Message); }
            return null;
        }

        private static void AtomicWriteFile(string path, string json, bool copyBackup = true)
        {
            string tmp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                File.WriteAllText(tmp, json);
                if (File.Exists(path) && copyBackup)
                {
                    try { File.Copy(path, path + ".bak", true); } catch { }
                }
                File.Move(tmp, path, true);
            }
            finally
            {
                try { if (File.Exists(tmp)) File.Delete(tmp); } catch { }
            }
        }

        public static void WriteCacheFileAtomic(string path, string json) => AtomicWriteFile(path, json, false);

        // Pure model-level helpers (safe to call from SelfTest on standalone AppSettings without touching Storage.Settings).
        public static bool EncryptPasswordsForPersistence(AppSettings settings)
        {
            if (settings == null || settings.Sources == null) return false;
            bool changed = false;
            foreach (var s in settings.Sources)
            {
                if (s == null) continue;
                if (!string.IsNullOrEmpty(s.Pw))
                {
                    if (s.Pw != s.LastEncPlainPw || string.IsNullOrEmpty(s.PwEnc) || !s.PwEnc.StartsWith("dpapi1:", StringComparison.Ordinal))
                    {
                        try
                        {
                            string enc = DpapiUtil.ProtectString(s.Pw);
                            if (!string.IsNullOrEmpty(enc) && enc != s.PwEnc)
                            {
                                s.PwEnc = enc;
                                s.LastEncPlainPw = s.Pw;
                                changed = true;
                            }
                            else { s.LastEncPlainPw = s.Pw; }
                        }
                        catch (Exception ex) { Log("DPAPI protect failed: " + ex.Message); }
                    }
                }
                else if (!string.IsNullOrEmpty(s.PwEnc) && s.LastEncPlainPw != null)
                {
                    s.PwEnc = ""; s.LastEncPlainPw = null; changed = true;
                }
                // r52: the Emby access token gets exactly the same treatment as the password.
                if (!string.IsNullOrEmpty(s.AccessToken))
                {
                    if (s.AccessToken != s.LastEncPlainToken || string.IsNullOrEmpty(s.TokenEnc) || !s.TokenEnc.StartsWith("dpapi1:", StringComparison.Ordinal))
                    {
                        try
                        {
                            string encT = DpapiUtil.ProtectString(s.AccessToken);
                            if (!string.IsNullOrEmpty(encT) && encT != s.TokenEnc)
                            {
                                s.TokenEnc = encT;
                                s.LastEncPlainToken = s.AccessToken;
                                changed = true;
                            }
                            else { s.LastEncPlainToken = s.AccessToken; }
                        }
                        catch (Exception ex) { Log("DPAPI protect token failed: " + ex.Message); }
                    }
                }
                else if (!string.IsNullOrEmpty(s.TokenEnc) && s.LastEncPlainToken != null)
                {
                    s.TokenEnc = ""; s.LastEncPlainToken = null; changed = true;
                }
            }
            return changed;
        }

        public static bool RestorePasswordsAfterLoad(AppSettings settings)
        {
            if (settings == null || settings.Sources == null) return false;
            bool migratedLegacy = false;
            foreach (var s in settings.Sources)
            {
                if (s == null) continue;
                if (!string.IsNullOrEmpty(s.PwEnc) && s.PwEnc.StartsWith("dpapi1:", StringComparison.Ordinal))
                {
                    try
                    {
                        s.Pw = DpapiUtil.UnprotectString(s.PwEnc) ?? "";
                        s.LastEncPlainPw = s.Pw.Length > 0 ? s.Pw : null;
                    }
                    catch (Exception ex)
                    {
                        // Never overwrite good ciphertext on disk just because decrypt failed (e.g. copied from another PC).
                        s.Pw = ""; s.LastEncPlainPw = null;
                        Log("DPAPI decrypt failed (kept ciphertext): " + ex.Message);
                    }
                }
                else if (!string.IsNullOrEmpty(s.Pw))
                {
                    s.LastEncPlainPw = null;
                    if (EncryptPasswordsForPersistence(settings)) { migratedLegacy = true; }
                }
                // r52: restore the token from DPAPI; a legacy plaintext token is migrated to ciphertext right away.
                if (!string.IsNullOrEmpty(s.TokenEnc) && s.TokenEnc.StartsWith("dpapi1:", StringComparison.Ordinal))
                {
                    try
                    {
                        s.AccessToken = DpapiUtil.UnprotectString(s.TokenEnc) ?? "";
                        s.LastEncPlainToken = s.AccessToken.Length > 0 ? s.AccessToken : null;
                    }
                    catch (Exception ex)
                    {
                        // Same rule as the password: never wipe good ciphertext just because decrypt failed (e.g. copied from another PC).
                        s.AccessToken = ""; s.LastEncPlainToken = null;
                        Log("DPAPI token decrypt failed (kept ciphertext): " + ex.Message);
                    }
                }
                else if (!string.IsNullOrEmpty(s.AccessToken))
                {
                    s.LastEncPlainToken = null;
                    if (EncryptPasswordsForPersistence(settings)) { migratedLegacy = true; }
                }
            }
            return migratedLegacy;
        }

        // Immediate JSON write (kept for explicit synchronous callers); shares _diskLock with batch writer so tmp names never collide.
        public static void WriteJson<T>(string path, T obj)
        {
            try
            {
                string json;
                lock (_lock) { json = JsonSerializer.Serialize(obj, JsonOpt); }
                lock (_diskLock)
                {
                    AtomicWriteFile(path, json);
                    Interlocked.Increment(ref JsonFilesWritten);
                }
            }
            catch (Exception ex)
            {
                Log("WriteJson failed " + path + ": " + ex.Message);
            }
        }

        private static void MarkDirty(int which)
        {
            Interlocked.Increment(ref SaveRequests);
            lock (_dirtyLock)
            {
                if (which == 0) _dSettings = true;
                else if (which == 1) _dFavs = true;
                else if (which == 2) _dHistory = true;
                else if (which == 3) _dSkips = true;

                DateTime now = DateTime.UtcNow;
                if (_firstDirtyAt == DateTime.MinValue) _firstDirtyAt = now;
                bool urgent = (now - _firstDirtyAt).TotalMilliseconds >= 2200;
                lock (_dirtyTimerLock)
                {
                    if (_dirtyTimer == null)
                        _dirtyTimer = new System.Threading.Timer(_ => OnDirtyTimer(), null, Timeout.Infinite, Timeout.Infinite);
                    // Debounce 650ms after last save call; cap latency at ~2.2s so continuous writes still batch.
                    _dirtyTimer.Change(urgent ? 60 : 650, Timeout.Infinite);
                }
            }
        }

        private static void OnDirtyTimer()
        {
            try { FlushDirty(false); } catch { }
        }

        private static void FlushDirty(bool force)
        {
            lock (_diskLock)
            {
                bool ds, df, dh, dk;
                lock (_dirtyLock)
                {
                    if (!_dSettings && !_dFavs && !_dHistory && !_dSkips) return;
                    ds = _dSettings; df = _dFavs; dh = _dHistory; dk = _dSkips;
                    _dSettings = _dFavs = _dHistory = _dSkips = false;
                    _firstDirtyAt = DateTime.MinValue;
                }

                // Snapshot JSON under model lock, write to disk outside model lock (UI never blocks on disk IO).
                string sJson = null, fJson = null, hJson = null, kJson = null;
                try
                {
                    lock (_lock)
                    {
                        if (ds && Settings != null) { EncryptPasswordsForPersistence(Settings); sJson = JsonSerializer.Serialize(Settings, JsonOpt); }
                        if (df && Favs != null) fJson = JsonSerializer.Serialize(Favs, JsonOpt);
                        if (dh && History != null) hJson = JsonSerializer.Serialize(History, JsonOpt);
                        if (dk && Skips != null) kJson = JsonSerializer.Serialize(Skips, JsonOpt);
                    }
                    int wrote = 0;
                    if (sJson != null) { AtomicWriteFile(Path.Combine(DataDir, "settings.json"), sJson); wrote++; }
                    if (fJson != null) { AtomicWriteFile(Path.Combine(DataDir, "favorites.json"), fJson); wrote++; }
                    if (hJson != null) { AtomicWriteFile(Path.Combine(DataDir, "history.json"), hJson); wrote++; }
                    if (kJson != null) { AtomicWriteFile(Path.Combine(DataDir, "skips.json"), kJson); wrote++; }
                    if (wrote > 0)
                    {
                        Interlocked.Increment(ref DiskWriteBatches);
                        Interlocked.Add(ref JsonFilesWritten, wrote);
                    }
                }
                catch (Exception ex)
                {
                    // Any failure (IOException/InvalidOperationException/etc.): keep dirty flags and retry shortly
                    lock (_dirtyLock)
                    {
                        _dSettings |= ds; _dFavs |= df; _dHistory |= dh; _dSkips |= dk;
                        if (_firstDirtyAt == DateTime.MinValue) _firstDirtyAt = DateTime.UtcNow;
                    }
                    lock (_dirtyTimerLock) { if (_dirtyTimer != null) _dirtyTimer.Change(2500, Timeout.Infinite); }
                    Log("FlushDirty failed (will retry): " + ex.Message);
                }
            }
        }

        public static void FlushAll()
        {
            try { FlushDirty(true); } catch { }
            try { FlushLogs(); } catch { }
        }

        public static void SaveSettings() => MarkDirty(0);
        public static void SaveFavs() => MarkDirty(1);
        public static void SaveHistory() => MarkDirty(2);
        public static void SaveSkips() => MarkDirty(3);

        public static void UpsertHistory(HistoryItem h)
        {
            lock (_lock)
            {
                if (h == null) return;
                History.RemoveAll(x => x.Key == h.Key);
                History.Insert(0, h);
                if (History.Count > 300) History.RemoveRange(300, History.Count - 300);
            }
            SaveHistory();
        }

        public static SkipRecord GetSkip(string key)
        {
            lock (_lock)
            {
                if (!Skips.TryGetValue(key, out var r) || r == null)
                {
                    r = new SkipRecord();
                    Skips[key] = r;
                }
                return r;
            }
        }

        // Read-only skip lookup (never inserts dummy {0,0} rows into skips.json during normal playback).
        public static SkipRecord PeekSkip(string key)
        {
            lock (_lock)
            {
                if (!string.IsNullOrEmpty(key) && Skips.TryGetValue(key, out var r) && r != null) return r;
                return new SkipRecord();
            }
        }

        public static void Log(string msg)
        {
            try
            {
                // r52: single choke point for every app log line -> secrets and private addresses never reach disk.
                _logQueue.Enqueue(DateTime.Now.ToString("HH:mm:ss.fff ") + AppRules.RedactLogText(msg) + Environment.NewLine);
                Interlocked.Increment(ref LogLinesQueued);
                // Simple backpressure: bound queue at 6000 lines so runaway logging can never exhaust RAM.
                if (_logQueue.Count > 6000)
                {
                    while (_logQueue.Count > 4500 && _logQueue.TryDequeue(out _)) { }
                }
                lock (_logFlushLock)
                {
                    if (_logTimerArmed == 0)
                    {
                        _logTimerArmed = 1;
                        if (_logTimer == null)
                            _logTimer = new System.Threading.Timer(_ => FlushLogs(), null, 450, Timeout.Infinite);
                        else
                            _logTimer.Change(450, Timeout.Infinite);
                    }
                }
            }
            catch { }
        }

        public static void FlushLogs()
        {
            try
            {
                lock (_logFlushLock)
                {
                    _logTimerArmed = 0;
                    if (_logQueue.IsEmpty) return;
                    var sb = new StringBuilder();
                    int n = 0;
                    while (_logQueue.TryDequeue(out var line))
                    {
                        sb.Append(line);
                        n++;
                        if (sb.Length > 512 * 1024) break;
                    }
                    if (n > 0)
                    {
                        Interlocked.Increment(ref LogWriteBatches);
                        string f = Path.Combine(LogDir, "app_" + DateTime.Now.ToString("yyyyMMdd") + ".log");
                        File.AppendAllText(f, sb.ToString(), Encoding.UTF8);
                    }
                    // If lines arrived while flushing, re-arm once more
                    if (!_logQueue.IsEmpty && _logTimer != null && _logTimerArmed == 0)
                    {
                        _logTimerArmed = 1;
                        _logTimer.Change(300, Timeout.Infinite);
                    }
                }
            }
            catch { }
        }

        // ---------------- r52: log hygiene ----------------
        public const int LogKeepDays = 30;
        private static readonly string[] MpvLogNames = { "mpv_main.log", "probe_mpv.log", "thumb_mpv.log" };

        public static bool ShouldDeleteOldLog(DateTime lastWriteUtc, DateTime nowUtc, int keepDays = LogKeepDays)
        {
            return lastWriteUtc < nowUtc.Date.AddDays(-keepDays);
        }

        // Startup housekeeping on a background thread (called from AppServices.InitBase): drop stale logs, and scrub the mpv log
        // files of the previous session. mpv writes those itself, ignores msg-level and records verbose/debug lines with full
        // stream urls (Emby ones carry api_key), which the Storage.Log redaction cannot see. Doing it at startup avoids touching
        // a file mpv still holds open; the main player log is additionally scrubbed when its window closes.
        public static void MaintainLogs()
        {
            try
            {
                if (!Directory.Exists(LogDir)) return;
                DateTime nowUtc = DateTime.UtcNow;
                foreach (var f in Directory.EnumerateFiles(LogDir, "*.log"))
                {
                    try
                    {
                        var fi = new FileInfo(f);
                        if (ShouldDeleteOldLog(fi.LastWriteTimeUtc, nowUtc, LogKeepDays)) { fi.Delete(); continue; }
                        string name = Path.GetFileName(f);
                        foreach (var m in MpvLogNames)
                            if (string.Equals(name, m, StringComparison.OrdinalIgnoreCase)) { ScrubLogFile(f); break; }
                    }
                    catch { }
                }
            }
            catch { }
        }

        // Rewrites a log file in place with secrets masked; returns true when something was actually redacted.
        // In place (same file object, no rename): mpv may still hold the log open for a newer player session.
        public static bool ScrubLogFile(string path)
        {
            try
            {
                if (!File.Exists(path)) return false;
                string text;
                using (var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
                {
                    if (fs.Length == 0) return false;
                    var raw = new byte[fs.Length];
                    fs.ReadExactly(raw);
                    text = Encoding.UTF8.GetString(raw);
                }
                string clean = AppRules.RedactLogText(text);
                if (clean == text) return false;
                byte[] outb = Encoding.UTF8.GetBytes(clean);
                using (var fs = new FileStream(path, FileMode.Open, FileAccess.Write, FileShare.ReadWrite))
                {
                    fs.Position = 0;
                    fs.Write(outb, 0, outb.Length);
                    fs.SetLength(outb.Length);
                    fs.Flush(true);
                }
                return true;
            }
            catch { return false; }
        }

        public static long DirSize(string path)
        {
            try
            {
                if (!Directory.Exists(path)) return 0;
                return new DirectoryInfo(path).EnumerateFiles("*", SearchOption.AllDirectories).Sum(f => { try { return f.Length; } catch { return 0; } });
            }
            catch { return 0; }
        }
    }
}
