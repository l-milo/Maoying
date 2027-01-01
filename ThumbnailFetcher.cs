using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;

namespace PlayerShell
{
    public class ThumbnailFetcher : IDisposable
    {
        private class Job
        {
            public long JobSeq;
            public string Url;
            public Dictionary<string, string> Headers;
            public double TimeSec;
            public string VideoKey;
            public string OutPath;
            public string SmallPath;
            public TaskCompletionSource<string> Tcs;
        }

        private class NearCacheEntry
        {
            public string Url;
            public double Sec;
            public string Path;
            public long Ticks;
        }

        // Latest hover position always wins: queued jobs are replaced by newest, and an in-flight seek
        // for an older position aborts its wait immediately so the worker never sits blocked on stale hovers.
        private readonly object _qLock = new object();
        private readonly List<Job> _pending = new List<Job>();
        private long _latestJobSeq = 0;
        private Thread _worker;
        private IntPtr _mpv = IntPtr.Zero;
        private Form _hostWnd;
        private volatile bool _disposed = false;
        private volatile bool _initFailed = false;
        private readonly string _tmpDir;
        private readonly ConcurrentDictionary<string, NearCacheEntry> _nearCache = new ConcurrentDictionary<string, NearCacheEntry>();
        // r39 P0: persistent preview-tile store + progressive pre-generation context.
        private string _pvKey, _pvUrl; private Dictionary<string, string> _pvHeaders;
        private double _pvDur, _pvPos; private bool _pvPlaying, _pregenLoopStarted;
        private readonly List<Job> _prePending = new List<Job>();
        private long _pregenLastUtc = 0;

        private string _loadedUrl = null;
        private string _loadedHdr = null;
        private ulong _reqSeq = 1000;

        // libmpv event ids (mpv_event.h)
        private const int MPV_EVENT_NONE = 0;
        private const int MPV_EVENT_COMMAND_REPLY = 5;
        private const int MPV_EVENT_END_FILE = 7;
        private const int MPV_EVENT_FILE_LOADED = 8;

        public long CompletedCount = 0;
        public long DroppedCount = 0;
        public long ReusedStreamCount = 0;
        public long FullReloadCount = 0;
        public volatile string LastLoadDiag = "";
        public volatile string LastFailStage = "";
        public volatile bool LastFailLooksLikeBadUrl = false;

        public ThumbnailFetcher()
        {
            _tmpDir = Path.Combine(Path.GetTempPath(), "PlayerShell_thumbs");
            try { Directory.CreateDirectory(_tmpDir); } catch { }
            CleanupOldTempFiles();
        }

        private void CleanupOldTempFiles()
        {
            try
            {
                if (!Directory.Exists(_tmpDir)) return;
                DateTime cutoff = DateTime.Now.AddHours(-24);
                foreach (var f in new DirectoryInfo(_tmpDir).GetFiles("*.jpg"))
                {
                    try { if (f.LastWriteTime < cutoff) f.Delete(); } catch { }
                }
            }
            catch { }
        }

        [DllImport("user32.dll")]
        private static extern bool SetWindowPos(IntPtr hWnd, IntPtr hWndInsertAfter, int X, int Y, int cx, int cy, uint uFlags);
        [DllImport("user32.dll")]
        private static extern bool ShowWindow(IntPtr hWnd, int nCmdShow);
        [DllImport("user32.dll")]
        private static extern int GetWindowLong(IntPtr hWnd, int nIndex);
        [DllImport("user32.dll")]
        private static extern int SetWindowLong(IntPtr hWnd, int nIndex, int dwNewLong);

        private bool EnsureInitOnUI()
        {
            if (_mpv != IntPtr.Zero) return true;
            if (_initFailed) return false;
            try
            {
                // Normal non-layered window parked offscreen: D3D11 GPU renders real frames here without stealing focus.
                _hostWnd = new Form
                {
                    FormBorderStyle = FormBorderStyle.None,
                    StartPosition = FormStartPosition.Manual,
                    Location = new System.Drawing.Point(-3200, 0),
                    Size = new System.Drawing.Size(640, 360),
                    ShowInTaskbar = false,
                    Opacity = 1.0
                };
                _hostWnd.CreateControl();
                try
                {
                    int ex = GetWindowLong(_hostWnd.Handle, -20);
                    SetWindowLong(_hostWnd.Handle, -20, ex | 0x08000000 | 0x80); // WS_EX_NOACTIVATE | WS_EX_TOOLWINDOW
                }
                catch { }
                ShowWindow(_hostWnd.Handle, 8); // SW_SHOWNA: visible without activation
                SetWindowPos(_hostWnd.Handle, IntPtr.Zero, -3200, 0, 640, 360, 0x0040 | 0x0010 | 0x0004); // NOACTIVATE too

                _mpv = MpvApi.mpv_create();
                if (_mpv == IntPtr.Zero) { _initFailed = true; return false; }
                MpvApi.mpv_set_option_string(_mpv, "input-default-bindings", "no");
                MpvApi.mpv_set_option_string(_mpv, "wid", _hostWnd.Handle.ToInt64().ToString(CultureInfo.InvariantCulture));
                MpvApi.mpv_set_option_string(_mpv, "vo", "gpu");
                // Keyframe seek only decodes the target I-frame (1 frame instead of dozens/hundreds of 4K frames),
                // so software decode stays fast while remaining reliable for offscreen screenshots (no d3d11 black-frame issue).
                MpvApi.mpv_set_option_string(_mpv, "hwdec", "no");
                MpvApi.mpv_set_option_string(_mpv, "aid", "no");
                MpvApi.mpv_set_option_string(_mpv, "pause", "yes");
                MpvApi.mpv_set_option_string(_mpv, "keep-open", "yes");
                MpvApi.mpv_set_option_string(_mpv, "ytdl", "no");
                MpvApi.mpv_set_option_string(_mpv, "cache", "yes");
                // 60s forward + generous backward cache capped by hard memory ceilings (64MiB forward / 32MiB backward).
                MpvApi.mpv_set_option_string(_mpv, "cache-secs", "60");
                MpvApi.mpv_set_option_string(_mpv, "demuxer-max-bytes", "64MiB");
                MpvApi.mpv_set_option_string(_mpv, "demuxer-max-back-bytes", "32MiB");
                MpvApi.mpv_set_option_string(_mpv, "hr-seek", "no");
                MpvApi.mpv_set_option_string(_mpv, "network-timeout", "10");
                MpvApi.mpv_set_option_string(_mpv, "sub-auto", "no");
                MpvApi.mpv_set_option_string(_mpv, "sub-visibility", "no");
                MpvApi.mpv_set_option_string(_mpv, "image-format", "jpg");
                MpvApi.mpv_set_option_string(_mpv, "image-jpeg-quality", "75");
                try
                {
                    string logDir = Path.Combine(Storage.DataDir, "logs");
                    Directory.CreateDirectory(logDir);
                    MpvApi.mpv_set_option_string(_mpv, "log-file", Path.Combine(logDir, "thumb_mpv.log"));
                    MpvApi.mpv_set_option_string(_mpv, "msg-level", "all=warn,ffmpeg=warn");
                }
                catch { }
                if (MpvApi.mpv_initialize(_mpv) < 0)
                {
                    MpvApi.mpv_terminate_destroy(_mpv);
                    _mpv = IntPtr.Zero;
                    _initFailed = true;
                    return false;
                }
                return true;
            }
            catch (Exception ex)
            {
                Storage.Log("Thumb init failed: " + ex.Message);
                _initFailed = true;
                return false;
            }
        }

        public void Start()
        {
            if (_worker != null) return;
            _worker = new Thread(WorkerLoop) { IsBackground = true, Name = "ThumbWorker" };
            _worker.SetApartmentState(ApartmentState.STA);
            _worker.Start();
        }

        // Non-blocking pump of thumbnail mpv's own event queue. Never touches WinForms DoEvents or the main player mpv.
        private void PumpEvents(ref bool sawFileLoaded, ref bool sawEndFile)
        {
            try
            {
                for (int i = 0; i < 200; i++)
                {
                    IntPtr ep = MpvApi.mpv_wait_event(_mpv, 0.0);
                    if (ep == IntPtr.Zero) break;
                    int evId = Marshal.ReadInt32(ep, 0);
                    if (evId == MPV_EVENT_NONE) break;
                    if (evId == MPV_EVENT_FILE_LOADED) sawFileLoaded = true;
                    else if (evId == MPV_EVENT_END_FILE) { IntPtr dPtr = Marshal.ReadIntPtr(ep, 16); int endReason = dPtr != IntPtr.Zero ? Marshal.ReadInt32(dPtr, 0) : -1; if (endReason == 4) sawEndFile = true; }
                }
            }
            catch { }
        }

        // Waits (on the thumbnail worker thread only) until the async command with reqId returns COMMAND_REPLY.
        private bool IsSuperseded(Job job)
        {
            return job == null || job.JobSeq < Interlocked.Read(ref _latestJobSeq);
        }

        private bool IsDifferentUrlPending(string curUrl, string curHdr)
        {
            lock (_qLock)
            {
                if (_pending.Count == 0) return false;
                Job last = _pending[_pending.Count - 1];
                string lastHdr = BuildHeaderStr(last.Headers);
                return !string.Equals(last.Url, curUrl, StringComparison.Ordinal) || !string.Equals(lastHdr, curHdr ?? "", StringComparison.Ordinal);
            }
        }

        private bool WaitCmd(ulong reqId, int timeoutMs, out int errCode, Job job = null, bool abortIfSuperseded = false)
        {
            errCode = -1;
            var sw = System.Diagnostics.Stopwatch.StartNew();
            while (sw.ElapsedMilliseconds < timeoutMs)
            {
                if (_disposed) return false;
                if (abortIfSuperseded && IsSuperseded(job)) return false;
                IntPtr ep = MpvApi.mpv_wait_event(_mpv, 0.03);
                while (ep != IntPtr.Zero)
                {
                    int id = Marshal.ReadInt32(ep, 0);
                    if (id == MPV_EVENT_NONE) break;
                    if (id == MPV_EVENT_COMMAND_REPLY && unchecked((ulong)Marshal.ReadInt64(ep, 8)) == reqId)
                    {
                        errCode = Marshal.ReadInt32(ep, 4);
                        return true;
                    }
                    ep = MpvApi.mpv_wait_event(_mpv, 0.0);
                }
            }
            return false;
        }

        private void DrainMpvEvents()
        {
            bool b1 = false, b2 = false;
            PumpEvents(ref b1, ref b2);
        }

        private void WorkerLoop()
        {
            if (!EnsureInitOnUI())
            {
                lock (_qLock)
                {
                    foreach (var j in _pending) j.Tcs.TrySetResult(null);
                    _pending.Clear();
                }
                return;
            }
            try
            {
                while (!_disposed)
                {
                    Job job = null;
                    lock (_qLock)
                    {
                        while (_pending.Count == 0 && _prePending.Count == 0 && !_disposed) Monitor.Wait(_qLock, 800);
                        if (_disposed) break;
                        if (_pending.Count > 0)
                        {
                            // r39 P0: user hover jobs always win; pregen jobs wait behind them.
                            job = _pending[_pending.Count - 1];
                            _pending.RemoveAt(_pending.Count - 1); foreach (var leftover in _pending) { Interlocked.Increment(ref DroppedCount); leftover.Tcs.TrySetResult(null); }
                        }
                        else
                        {
                            job = _prePending[0];
                            _prePending.RemoveAt(0);
                        }
                    }
                    if (job == null) continue;
                    RunJob(job);
                }
            }
            finally
            {
                lock (_qLock)
                {
                    foreach (var j in _pending) j.Tcs.TrySetResult(null);
                    _pending.Clear();
                }
                try { if (_mpv != IntPtr.Zero) { MpvApi.mpv_terminate_destroy(_mpv); _mpv = IntPtr.Zero; } } catch { }
                try { if (_hostWnd != null && !_hostWnd.IsDisposed) { _hostWnd.Close(); _hostWnd.Dispose(); } } catch { }
                try { Application.ExitThread(); } catch { }
            }
        }
        private static string BuildHeaderStr(Dictionary<string, string> headers)
        {
            if (headers == null || headers.Count == 0) return "";
            var sb = new System.Text.StringBuilder();
            foreach (var kv in headers)
            {
                if (kv.Key.Equals("User-Agent", StringComparison.OrdinalIgnoreCase)) continue;
                if (kv.Key.Equals("Host", StringComparison.OrdinalIgnoreCase)) continue;
                sb.Append(kv.Key).Append(": ").Append(kv.Value).Append("\r\n");
            }
            return sb.ToString().TrimEnd('\r', '\n');
        }

        internal static string GetProxyForUrl(string url)
        {
            try
            {
                if (string.IsNullOrEmpty(url)) return "";
                var uri = new Uri(url);
                System.Net.IPAddress ipAddr;
                if (uri.Host.Equals("localhost", StringComparison.OrdinalIgnoreCase) || (System.Net.IPAddress.TryParse(uri.Host, out ipAddr) && System.Net.IPAddress.IsLoopback(ipAddr))) return "";
                using (var key = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Internet Settings"))
                {
                    if (key == null) return "";
                    int enabled = 0;
                    object ev = key.GetValue("ProxyEnable");
                    if (ev is int) enabled = (int)ev; else if (ev != null) int.TryParse(ev.ToString(), out enabled);
                    string ps = key.GetValue("ProxyServer") as string;
                    if (enabled == 1 && !string.IsNullOrWhiteSpace(ps))
                    {
                        string chosen = null;
                        if (ps.IndexOf('=') >= 0)
                        {
                            string wantProto = uri.Scheme.Equals("https", StringComparison.OrdinalIgnoreCase) ? "https" : "http";
                            foreach (var seg in ps.Split(';'))
                            {
                                var kv = seg.Split(new char[] { '=' }, 2);
                                if (kv.Length == 2 && kv[0].Trim().Equals(wantProto, StringComparison.OrdinalIgnoreCase)) { chosen = kv[1].Trim(); break; }
                            }
                            if (string.IsNullOrEmpty(chosen)) { var first = ps.Split(';')[0].Split('='); if (first.Length == 2) chosen = first[1].Trim(); }
                        }
                        else chosen = ps.Trim();
                        if (!string.IsNullOrWhiteSpace(chosen))
                        {
                            if (!chosen.StartsWith("http://", StringComparison.OrdinalIgnoreCase) && !chosen.StartsWith("socks", StringComparison.OrdinalIgnoreCase)) chosen = "http://" + chosen;
                            return chosen;
                        }
                    }
                }
            }
            catch { }
            return "";
        }
        private void ApplyStreamHeaders(Job job, string hdr)
        {
            MpvApi.Set(_mpv, "http-header-fields", hdr ?? "");
            string ua = "Maoying/1.0";
            if (job.Headers != null)
            {
                foreach (var kv in job.Headers)
                {
                    if (kv.Key.Equals("User-Agent", StringComparison.OrdinalIgnoreCase) && !string.IsNullOrEmpty(kv.Value)) { ua = kv.Value; break; }
                }
            }
            MpvApi.Set(_mpv, "user-agent", ua);
            MpvApi.Set(_mpv, "http-proxy", GetProxyForUrl(job.Url));
            MpvApi.Set(_mpv, "sub-auto", "no");
            MpvApi.Set(_mpv, "pause", "yes");
        }

        private bool LoadStreamFresh(Job job, string hdr)
        {
            try { File.Delete(job.OutPath); } catch { }
            try { File.Delete(job.SmallPath); } catch { }
            // Critical: clear loaded URL first so a failed/slow load can NEVER reuse the previous file's duration/width.
            _loadedUrl = null;
            ApplyStreamHeaders(job, hdr);
            DrainMpvEvents();

            ulong reqId = ++_reqSeq;
            int lrc = MpvApi.CmdAsync(_mpv, reqId, "loadfile", job.Url, "replace");
            var sw = System.Diagnostics.Stopwatch.StartNew();
            bool sawFileLoaded = false, sawEndFile = false;
            double lastD = 0, lastVw = 0;
            // Preview must give up quickly on dead links: 12s cap on initial stream open (was 30s).
            const int loadTimeoutMs = 12000;
            bool abortedBySupersede = false;
            LastLoadDiag = "";
            LastFailLooksLikeBadUrl = false;
            LastFailStage = "loading";
            if (lrc >= 0)
            {
                while (sw.ElapsedMilliseconds < loadTimeoutMs)
                {
                    if (_disposed) return false;
                    // If user moved on to a completely different URL while this one is still opening, stop wasting bandwidth.
                    if (IsSuperseded(job) && IsDifferentUrlPending(job.Url, hdr)) { abortedBySupersede = true; break; }
                    PumpEvents(ref sawFileLoaded, ref sawEndFile);
                    lastD = MpvApi.GetDoubleFast(_mpv, "duration");
                    lastVw = MpvApi.GetDoubleFast(_mpv, "video-params/w");
                    // Only accept the NEW file's dimensions once MPV_EVENT_FILE_LOADED for this load has fired.
                    if (sawFileLoaded && lastD > 0 && lastVw > 0)
                    {
                        MpvApi.Set(_mpv, "pause", "yes");
                        _loadedUrl = job.Url;
                        _loadedHdr = hdr;
                        Interlocked.Increment(ref FullReloadCount);
                        LastFailStage = "";
                        return true;
                    }
                    if (sawEndFile && sw.ElapsedMilliseconds >= 150)
                    {
                        LastLoadDiag = "loadfile ended early (end-file event) dur=" + lastD.ToString("0.##", CultureInfo.InvariantCulture) + " vw=" + lastVw.ToString("0", CultureInfo.InvariantCulture) + " ms=" + sw.ElapsedMilliseconds;
                        break;
                    }
                    Thread.Sleep(35);
                }
            }
            try { MpvApi.CmdAsync(_mpv, ++_reqSeq, "stop"); } catch { }
            if (abortedBySupersede)
            {
                LastLoadDiag = "superseded by newer stream";
                LastFailLooksLikeBadUrl = false;
                LastFailStage = "superseded";
                return false;
            }
            if (lrc < 0)
                LastLoadDiag = "loadfile enqueue rc=" + lrc.ToString(CultureInfo.InvariantCulture);
            else if (string.IsNullOrEmpty(LastLoadDiag))
                LastLoadDiag = "loadfile timeout loadedFlag=" + sawFileLoaded + " dur=" + lastD.ToString("0.##", CultureInfo.InvariantCulture) + " vw=" + lastVw.ToString("0", CultureInfo.InvariantCulture) + " ms=" + sw.ElapsedMilliseconds;
            Storage.Log("Thumb stream load failed: " + LastLoadDiag);
            LastFailLooksLikeBadUrl = sawEndFile && lastD <= 0.5;
            LastFailStage = "load_failed";
            return false;
        }
        private void RunJob(Job job)
        {
            try
            {
                if (_disposed) { job.Tcs.TrySetResult(null); return; }

                string key = BucketKey(job.TimeSec, job.Url);
                if (TryGetCachedThumb(job.Url, job.TimeSec, job.VideoKey, out string cached))
                {
                    job.Tcs.TrySetResult(cached);
                    return;
                }

                string hdr = BuildHeaderStr(job.Headers);
                if (_mpv != IntPtr.Zero && job.Url == _loadedUrl && hdr == _loadedHdr && MpvApi.GetDoubleFast(_mpv, "duration") > 0 && MpvApi.GetDoubleFast(_mpv, "video-params/w") > 0)
                {
                    MpvApi.Set(_mpv, "pause", "yes");
                    Interlocked.Increment(ref ReusedStreamCount);
                }
                else
                {
                    if (!LoadStreamFresh(job, hdr)) { job.Tcs.TrySetResult(null); return; }
                    // Stream opened, but cursor already moved to another position -> let newest job run on this loaded stream.
                    if (IsSuperseded(job)) { LastFailStage = "superseded"; LastFailLooksLikeBadUrl = false; job.Tcs.TrySetResult(null); return; }
                }

                bool ok = SeekAndCapture(job, key);
                if (!ok && !_disposed && !IsSuperseded(job))
                {
                    // Only retry via full reopen on explicit seek command error AND no newer hover position waiting.
                    // Never stall the worker re-capturing an old mouse position the cursor already left.
                    bool hasQueuedNewer;
                    lock (_qLock) { hasQueuedNewer = _pending.Count > 0; }
                    bool retryAllowed = !hasQueuedNewer && LastFailStage == "seek_reply_err";
                    if (retryAllowed)
                    {
                        if (LoadStreamFresh(job, hdr) && !IsSuperseded(job)) SeekAndCapture(job, key);
                    }
                }

                if (!job.Tcs.Task.IsCompleted) job.Tcs.TrySetResult(null);
            }
            catch (Exception ex)
            {
                Storage.Log("Thumb job err: " + ex.Message);
                job.Tcs.TrySetResult(null);
            }
        }

        private bool SeekAndCapture(Job job, string key)
        {
            double dur = MpvApi.GetDoubleFast(_mpv, "duration");
            double target = job.TimeSec;
            if (dur > 2 && target > dur - 1.0) target = Math.Max(0, dur - 1.0);

            LastFailLooksLikeBadUrl = false;
            LastFailStage = "seeking";
            ulong seekReq = ++_reqSeq;
            // Keyframe seek: jump straight to nearest keyframe instead of decoding dozens of 4K frames for exact frame match.
            int sr = MpvApi.CmdAsync(_mpv, seekReq, "seek", target.ToString("0.##", CultureInfo.InvariantCulture), "absolute+keyframes");
            if (sr < 0)
            {
                LastFailStage = "seek_enqueue";
                Storage.Log("Thumb seek enqueue failed rc=" + sr + " sec=" + job.TimeSec.ToString("0.#", CultureInfo.InvariantCulture));
                return false;
            }

            // Wait for this seek command's reply, but bail out immediately if the cursor already moved elsewhere.
            int seekErr = -1;
            bool seekReplied = WaitCmd(seekReq, 4000, out seekErr, job, true);
            if (!seekReplied && IsSuperseded(job))
            {
                LastFailStage = "superseded";
                LastFailLooksLikeBadUrl = false;
                return false;
            }
            if (!seekReplied || seekErr < 0)
            {
                LastFailStage = "seek_reply_err";
                Storage.Log("Thumb seek reply failed ok=" + seekErr + " sec=" + target.ToString("0.#", CultureInfo.InvariantCulture));
                return false;
            }

            var sw = System.Diagnostics.Stopwatch.StartNew();
            bool sawSeeking = false;
            bool converged = false;
            double tp = 0;
            // Keyframe seek may legitimately land several seconds away from target -> check seeking flag & video width, not |tp-target|.
            while (sw.ElapsedMilliseconds < AppRules.ThumbSeekConvergeTimeoutMs)
            {
                if (_disposed) return false;
                if (IsSuperseded(job))
                {
                    LastFailStage = "superseded";
                    LastFailLooksLikeBadUrl = false;
                    return false;
                }
                bool f1 = false, f2 = false;
                PumpEvents(ref f1, ref f2);
                bool sk = MpvApi.Get(_mpv, "seeking") == "yes";
                if (sk) sawSeeking = true;
                tp = MpvApi.GetDoubleFast(_mpv, "time-pos");
                double vw = MpvApi.GetDoubleFast(_mpv, "video-params/w");
                if (!sk && vw > 0 && (sawSeeking || sw.ElapsedMilliseconds > 150))
                {
                    converged = true;
                    break;
                }
                Thread.Sleep(25);
            }
            if (!converged)
            {
                LastFailStage = "seek_timeout";
                Storage.Log("Thumb seek did not converge sec=" + target.ToString("0.#", CultureInfo.InvariantCulture) + " tp=" + tp.ToString("0.##", CultureInfo.InvariantCulture));
                return false;
            }
            // Adaptive short settle for VO to present decoded frame (usually ~60ms instead of fixed 300ms).
            var settleSw = System.Diagnostics.Stopwatch.StartNew();
            int stableChecks = 0;
            while (settleSw.ElapsedMilliseconds < 160)
            {
                if (_disposed) return false;
                bool f1 = false, f2 = false;
                PumpEvents(ref f1, ref f2);
                if (MpvApi.Get(_mpv, "seeking") != "yes") { if (++stableChecks >= 3) break; }
                else stableChecks = 0;
                Thread.Sleep(20);
            }
            DrainMpvEvents();
            if (IsSuperseded(job))
            {
                LastFailStage = "superseded";
                LastFailLooksLikeBadUrl = false;
                return false;
            }

            for (int shotTry = 0; shotTry < 2; shotTry++)
            {
                if (_disposed) return false;
                try { File.Delete(job.OutPath); } catch { }
                ulong shotReq = ++_reqSeq;
                string outArg = job.OutPath.Replace('\\', '/');
                int srr = MpvApi.CmdAsync(_mpv, shotReq, "screenshot-to-file", outArg, "video");
                if (srr < 0)
                {
                    Storage.Log("Thumb screenshot enqueue rc=" + srr);
                    return false;
                }
                int shotErr = -1;
                bool gotReply = WaitCmd(shotReq, 5000, out shotErr);
                bool shotOk = gotReply && shotErr >= 0;                if (!shotOk && !File.Exists(job.OutPath)) continue;
                if (TryBuildSmallThumb(job.OutPath, job.SmallPath))
                {
                    try { File.Delete(job.OutPath); } catch { }
                    StoreInCache(key, job.Url, job.TimeSec, job.SmallPath);
                    LastFailStage = "";
                    Interlocked.Increment(ref CompletedCount);
                    job.Tcs.TrySetResult(job.SmallPath);
                    return true;
                }
                try { File.Delete(job.OutPath); } catch { }
                Thread.Sleep(250);
            }
            LastFailStage = "screenshot_missing";
            Storage.Log("Thumb screenshot produced black/missing image sec=" + target.ToString("0.#", CultureInfo.InvariantCulture));
            return false;
        }

        private static ImageCodecInfo GetJpegCodec()
        {
            foreach (var c in ImageCodecInfo.GetImageEncoders())
                if (c.FormatID == ImageFormat.Jpeg.Guid) return c;
            return null;
        }

        private static bool TryBuildSmallThumb(string rawPath, string smallPath)
        {
            try
            {
                using (var src = new Bitmap(rawPath))
                {
                    if (src.Width < 16 || src.Height < 16) return false;
                    // Reject only genuinely black frames (avoid rejecting normal dark scenes).
                    // r36 C2: one LockBits pass instead of 256 GetPixel interop calls on the full-size frame.
                    double mean = 0; int nonBlack = 0;
                    var bd = src.LockBits(new Rectangle(0, 0, src.Width, src.Height), ImageLockMode.ReadOnly, PixelFormat.Format32bppArgb);
                    try
                    {
                        if (bd.Stride > 0)
                        {
                            int stride = bd.Stride;
                            var row = new byte[src.Width * 4];
                            for (int y = 0; y < 16; y++)
                            {
                                System.Runtime.InteropServices.Marshal.Copy((IntPtr)((long)bd.Scan0 + (long)(y * src.Height / 16) * stride), row, 0, row.Length);
                                for (int x = 0; x < 16; x++)
                                {
                                    int o = (x * src.Width / 16) * 4;
                                    int sum = row[o] + row[o + 1] + row[o + 2]; // B,G,R in Format32bppArgb
                                    mean += sum / 3.0;
                                    if (sum > 24) nonBlack++;
                                }
                            }
                        }
                        else
                        {
                            for (int y = 0; y < 16; y++)
                                for (int x = 0; x < 16; x++)
                                {
                                    var c = src.GetPixel(x * src.Width / 16, y * src.Height / 16);
                                    mean += (c.R + c.G + c.B) / 3.0;
                                    if (c.R + c.G + c.B > 24) nonBlack++;
                                }
                        }
                    }
                    finally { src.UnlockBits(bd); }
                    mean /= 256.0;
                    if (mean < 1.5 && nonBlack == 0) return false;

                    int w = Math.Min(336, src.Width);
                    int h = Math.Max(1, (int)Math.Round(src.Height * (w / (double)src.Width)));
                    using (var dst = new Bitmap(w, h, PixelFormat.Format24bppRgb))
                    using (var g = Graphics.FromImage(dst))
                    {
                        g.Clear(Color.Black);
                        g.InterpolationMode = InterpolationMode.HighQualityBicubic;
                        g.PixelOffsetMode = PixelOffsetMode.HighQuality;
                        g.DrawImage(src, new Rectangle(0, 0, w, h));
                        using (var ms = new MemoryStream())
                        {
                            var codec = GetJpegCodec();
                            if (codec != null)
                            {
                                using (var ep = new EncoderParameters(1))
                                {
                                    ep.Param[0] = new EncoderParameter(Encoder.Quality, 80L);
                                    dst.Save(ms, codec, ep);
                                }
                            }
                            else dst.Save(ms, ImageFormat.Jpeg);
                            File.WriteAllBytes(smallPath, ms.ToArray());
                        }
                    }
                }
                return File.Exists(smallPath) && new FileInfo(smallPath).Length > 1000;
            }
            catch (Exception ex)
            {
                Storage.Log("Thumb resize err: " + ex.Message);
                return false;
            }
        }

        private static int HashCode(string s)
        {
            unchecked { int h = 17; foreach (char c in s ?? "") h = h * 31 + c; return h; }
        }

        // r39 P0: persistent preview tiles live under DataDir\cache\thumbs\<videoKeyHash>\<bucket>.jpg
        private static string DiskDir(string videoKey)
        {
            return Path.Combine(Storage.DataDir, "cache", "thumbs", "v" + HashCode(videoKey ?? "").ToString("x"));
        }

        private static string DiskPath(string videoKey, double timeSec)
        {
            double b = Math.Floor(timeSec / 2.0 + 0.5);
            return Path.Combine(DiskDir(videoKey), b.ToString("0", CultureInfo.InvariantCulture) + ".jpg");
        }

        // Match JS Math.round(sec / 2) bucket so frontend dedupe and backend cache always agree.
        private static string BucketKey(double timeSec, string url)
        {
            double b = Math.Floor(timeSec / 2.0 + 0.5);
            return b.ToString("0", CultureInfo.InvariantCulture) + "|" + HashCode(url);
        }

        private bool TryGetCachedThumb(string url, double timeSec, string videoKey, out string path)
        {
            path = null;
            string key = BucketKey(timeSec, url);
            if (_nearCache.TryGetValue(key, out var exact) && exact != null && File.Exists(exact.Path))
            {
                exact.Ticks = DateTime.UtcNow.Ticks;
                path = exact.Path;
                return true;
            }
            // r39 P0: persistent disk tiles — exact bucket first, then nearest within the ±8s window (2s buckets).
            if (!string.IsNullOrEmpty(videoKey))
            {
                double b0 = Math.Floor(timeSec / 2.0 + 0.5);
                string dpath = Path.Combine(DiskDir(videoKey), b0.ToString("0", CultureInfo.InvariantCulture) + ".jpg");
                if (!File.Exists(dpath))
                {
                    for (int k = 1; k <= 4 && !File.Exists(dpath); k++)
                    {
                        string c1 = Path.Combine(DiskDir(videoKey), (b0 + k).ToString("0", CultureInfo.InvariantCulture) + ".jpg");
                        string c2 = Path.Combine(DiskDir(videoKey), (b0 - k).ToString("0", CultureInfo.InvariantCulture) + ".jpg");
                        if (File.Exists(c1)) dpath = c1; else if (File.Exists(c2)) dpath = c2;
                    }
                }
                if (File.Exists(dpath))
                {
                    _nearCache[key] = new NearCacheEntry { Url = url, Sec = timeSec, Path = dpath, Ticks = DateTime.UtcNow.Ticks };
                    path = dpath;
                    return true;
                }
            }
            // Same stream already has a frame within the near-cache window -> return instantly (0ms, zero seek).
            NearCacheEntry best = null;
            double bestDist = double.MaxValue;
            foreach (var kv in _nearCache)
            {
                var ent = kv.Value;
                if (ent == null || !string.Equals(ent.Url, url, StringComparison.Ordinal)) continue;
                if (!AppRules.ShouldServeNearThumb(ent.Sec, timeSec, AppRules.ThumbNearCacheWindowSec)) continue;
                double dist = Math.Abs(ent.Sec - timeSec);
                if (dist < bestDist) { bestDist = dist; best = ent; }
            }
            if (best != null && File.Exists(best.Path))
            {
                best.Ticks = DateTime.UtcNow.Ticks;
                path = best.Path;
                return true;
            }
            return false;
        }

        private void StoreInCache(string key, string url, double timeSec, string smallPath)
        {
            _nearCache[key] = new NearCacheEntry { Url = url, Sec = timeSec, Path = smallPath, Ticks = DateTime.UtcNow.Ticks };
            if (_nearCache.Count > 300)
            {
                var victims = _nearCache.OrderBy(kv => kv.Value.Ticks).Take(120).Select(kv => kv.Key).ToList();
                foreach (var vk in victims)
                {
                    if (_nearCache.TryRemove(vk, out var old))
                    {
                        // r39 P0: persistent tiles outside _tmpDir survive eviction — only legacy temp files are deleted.
                        if (old.Path != null && old.Path.StartsWith(_tmpDir, StringComparison.OrdinalIgnoreCase)) { try { File.Delete(old.Path); } catch { } }
                    }
                }
            }
        }

        public Task<string> GetThumbnailAsync(string url, Dictionary<string, string> headers, double timeSec, string videoKey = null)
        {
            if (_disposed || _initFailed || _worker == null || string.IsNullOrEmpty(url)) return Task.FromResult<string>(null);
            if (double.IsNaN(timeSec) || double.IsInfinity(timeSec) || timeSec < 0) timeSec = 0;
            if (TryGetCachedThumb(url, timeSec, videoKey ?? _pvKey, out string cached)) return Task.FromResult(cached);

            string outPath = Path.Combine(_tmpDir, "t_" + Guid.NewGuid().ToString("N").Substring(0, 10) + ".jpg");
            string smallPath;
            if (!string.IsNullOrEmpty(videoKey ?? _pvKey))
            {
                // r39 P0: generated tiles land in the persistent per-video directory (survive eviction and restarts).
                double b = Math.Floor(timeSec / 2.0 + 0.5);
                string ddir = Path.Combine(Storage.DataDir, "cache", "thumbs", "v" + HashCode(videoKey ?? _pvKey).ToString("x"));
                try { Directory.CreateDirectory(ddir); } catch { }
                smallPath = Path.Combine(ddir, b.ToString("0", CultureInfo.InvariantCulture) + ".jpg");
            }
            else smallPath = Path.Combine(_tmpDir, "s_" + Guid.NewGuid().ToString("N").Substring(0, 10) + ".jpg");
            var tcs = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
            long jobSeq = Interlocked.Increment(ref _latestJobSeq);
            lock (_qLock)
            {
                if (_disposed) return Task.FromResult<string>(null);
                // Newest hover position replaces all unstarted jobs immediately.
                foreach (var old in _pending)
                {
                    Interlocked.Increment(ref DroppedCount);
                    old.Tcs.TrySetResult(null);
                }
                _pending.Clear();
                _pending.Add(new Job { JobSeq = jobSeq, Url = url, Headers = headers, TimeSec = timeSec, VideoKey = videoKey ?? _pvKey, OutPath = outPath, SmallPath = smallPath, Tcs = tcs });
                Monitor.Pulse(_qLock);
            }
            return tcs.Task;
        }

        // r39 P0: progressive pre-generation — background loop receives live playback context from the player form,
        // then generates one 10s-granularity tile per idle window (5s while playing, 1.5s while paused), ring-expanding
        // from the current playhead so the next hover is almost always a cache hit.
        public void NotifyPlaybackContext(string videoKey, string url, Dictionary<string, string> headers, double duration, double positionSec, bool playing)
        {
            if (_disposed || _initFailed) return;
            _pvKey = videoKey; _pvUrl = url; _pvHeaders = headers; _pvDur = duration; _pvPos = positionSec; _pvPlaying = playing;
            if (!_pregenLoopStarted && !string.IsNullOrEmpty(videoKey) && duration > 60)
            {
                _pregenLoopStarted = true;
                Task.Run(() => PregenLoop());
            }
            else
            {
                // Wake the pregen loop right away so the 5s/1.5s idle-gap clock re-evaluates on the newest context.
                lock (_qLock) { Monitor.Pulse(_qLock); }
            }
        }

        private void PregenLoop()
        {
            while (!_disposed)
            {
                // r44+: pulse-wake instead of a blind 1s poll — playback context updates / pregen enqueues wake the
                // loop immediately, with the 1s wait kept as a fallback heartbeat.
                lock (_qLock)
                {
                    if (!_disposed) Monitor.Wait(_qLock, 1000);
                }
                if (_disposed || _initFailed) return;
                try { PregenStep(); } catch { }
            }
        }

        private void PregenStep()
        {
            if (string.IsNullOrEmpty(_pvKey) || string.IsNullOrEmpty(_pvUrl) || _pvDur < 60 || _pvPos <= 0) return;
            lock (_qLock)
            {
                if (_prePending.Count > 0 || _pending.Count > 0) return; // user hover jobs first; one pregen queued at a time
            }
            long gapTicks = (_pvPlaying ? 5000 : 1500) * TimeSpan.TicksPerMillisecond;
            if (DateTime.UtcNow.Ticks - _pregenLastUtc < gapTicks) return;
            int totalTiles = (int)Math.Min(200, Math.Floor(_pvDur / 10.0));
            if (totalTiles < 1) return;
            int curTile = (int)Math.Floor(_pvPos / 10.0);
            for (int ring = 0; ring <= totalTiles; ring++)
            {
                if (curTile + ring < totalTiles && TryEnqueuePregenTile(curTile + ring)) return;
                if (ring > 0 && curTile - ring >= 0 && TryEnqueuePregenTile(curTile - ring)) return;
            }
        }

        private bool TryEnqueuePregenTile(int tileIdx)
        {
            double sec = tileIdx * 10.0 + 5.0;
            if (sec >= _pvDur) return false;
            if (_nearCache.ContainsKey(BucketKey(sec, _pvUrl))) return false;
            string dpath = DiskPath(_pvKey, sec);
            if (File.Exists(dpath)) return false;
            try { Directory.CreateDirectory(Path.GetDirectoryName(dpath)); } catch { }
            _pregenLastUtc = DateTime.UtcNow.Ticks;
            var tcs = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
            lock (_qLock)
            {
                if (_disposed) return true;
                _prePending.Add(new Job { JobSeq = Interlocked.Increment(ref _latestJobSeq), Url = _pvUrl, Headers = _pvHeaders, TimeSec = sec, VideoKey = _pvKey, OutPath = Path.Combine(_tmpDir, "t_" + Guid.NewGuid().ToString("N").Substring(0, 10) + ".jpg"), SmallPath = dpath, Tcs = tcs });
                Monitor.Pulse(_qLock);
            }
            return true;
        }

        public void Dispose()
        {
            _disposed = true;
            Interlocked.Increment(ref _latestJobSeq);
            lock (_qLock)
            {
                foreach (var j in _pending) j.Tcs.TrySetResult(null);
                _pending.Clear();
                foreach (var j in _prePending) j.Tcs.TrySetResult(null);
                _prePending.Clear();
                Monitor.PulseAll(_qLock);
            }
        }
    }
}
