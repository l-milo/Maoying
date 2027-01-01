using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;
using System.Xml;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.WinForms;

namespace PlayerShell
{
    /// <summary>
    /// Native libmpv renders 4K video onto _videoPanel (HWND).
    /// Transparent WebView2 (_uiWeb) covers the window and draws reference-style white SVG line icons,
    /// thin timeline with node ticks, dark translucent popups and Canvas danmaku.
    /// </summary>
    public class MpvPlayerForm : Form
    {
        [DllImport("user32.dll")] private static extern short GetAsyncKeyState(int vKey);
        [DllImport("dwmapi.dll")] private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int attrValue, int attrSize);

        private readonly string _sessionId;
        private readonly string _candId;
        private DetailCandidate _candidate;
        private readonly Func<string, int, double, int, string, Task<PlayInfo>> _resolve;

        private Panel _videoPanel;
        private WebView2 _uiWeb;
        private bool _uiReady = false;
        private bool _uiNavDone = false;

        private static MpvPlayerForm _liveInstance = null;
        private IntPtr _mpv = IntPtr.Zero;

        public static bool TryReadCurrentPlayingDims(string lineUid, out int w, out int h)
        {
            w = 0; h = 0;
            var f = _liveInstance;
            if (f == null || f._closing || !f._mpvReady || f._mpv == IntPtr.Zero || f._candidate == null || f._candidate.Lines == null) return false;
            try
            {
                if (f._curLineIdx < 0 || f._curLineIdx >= f._candidate.Lines.Count) return false;
                string curUid = f._candidate.Lines[f._curLineIdx] != null ? (f._candidate.Lines[f._curLineIdx].LineUid ?? "") : "";
                if (!string.IsNullOrEmpty(lineUid) && !string.Equals(curUid, lineUid, StringComparison.Ordinal)) return false;
                w = (int)Math.Round(f.MpvGetDoubleBg(f._mpv, "video-params/w"));
                h = (int)Math.Round(f.MpvGetDoubleBg(f._mpv, "video-params/h"));
                if (w < 240 || h < 200)
                {
                    w = (int)Math.Round(f.MpvGetDoubleBg(f._mpv, "width"));
                    h = (int)Math.Round(f.MpvGetDoubleBg(f._mpv, "height"));
                }
                return w >= 240 && h >= 200;
            }
            catch { return false; }
        }
        private bool _mpvReady = false;
        private bool _closing = false;

        private System.Windows.Forms.Timer _timer;
        private System.Windows.Forms.Timer _winOpTimer;
        private string _winOpMode = "";
        private Point _winOpCursor;
        private Rectangle _winOpBounds;

        private PlayInfo _cur;
        private int _curLineIdx = 0;
        private readonly int _startEpIndex;
        private readonly double _startSeekSec;
        private double _pendingSeek = 0;
        private bool _seekIssued = false;
        private double _userSeekAfterLoad = 0; // r49 R1 A-04: user seek issued while resolving, applied to the new file
        private bool _advanceInProgress = false; // r49 R1 A-01: one EOF/片尾 advance per episode until first frame or user action
        private DateTime _epStartUtc = DateTime.MinValue; // r49 R1 F-01: entry → first-frame end-to-end baseline
        // r59 播放反馈：per-episode sample-bookkeeping flags (ledger keyed by current line's ProbeKey).
        private bool _fbEofDone = false;      // this episode already recorded a completion sample
        private bool _fbStartSampled = false; // start-cost sample already recorded for this segment (kept across stall auto-reload)
        private DateTime _fbStartUtc = DateTime.MinValue; // first-frame moment → watch-length bucketing
        private readonly object _mpvGate = new object(); // r49 R1 E-01: background mpv users vs mpv_terminate_destroy
        private int _loadSeq = 0;
        private ulong _asyncCmdSeq = 0;
        private bool _resolving = false;
        private string _statusText = "正在启动播放器…";
        private DateTime _loadStart = DateTime.UtcNow;
        private bool _gotFrame = false;
        private readonly HashSet<string> _triedLineEp = new HashSet<string>();
        // Continuous playback stall tracking: covers mid-play black-screen / frozen picture, not only startup.
        // Tiered thresholds: 5s on near-zero download speed, 8s before first frame, 10s on mid-play freeze.
        private const double ZeroSpeedStallSec = 5.0;
        private const double NoFrameStallSec = 12.0; // r49 R2 #2: connect/header phase budget (P1-07)
        private const double MidPlayStallSec = 10.0;
        private const double PfcStallSec = 20.0; // mid-play grace while paused-for-cache (server buffering)
        private const double LowSpeedBytesPerSec = 10.0 * 1024.0; // below 10 KB/s treated as near-zero throughput
        private DateTime _lastPosAdvanceUtc = DateTime.UtcNow;
        private double _lastTrackedPos = -1;
        private bool _wasSeeking = false;
        private bool _watchdogBusy = false;
        private bool _stallWarnLogged = false;
        private bool _bytesPhase2 = false; // r49 R2 #2: real buffering reached (>=1.5s cached or first frame) — low-speed rule armed
        private bool _pfcHudShown = false; // r49 R2 #2: buffering HUD shown once per stall episode
        private bool? _diagPause = null, _diagPfc = null, _diagSeeking = null;
        private int _diagVideoW = -1;
        private bool _trackFetchRunning = false;
        private DateTime _lowSpeedSinceUtc = DateTime.MinValue;
        private bool _rescueAutoReloadTried = false;
        private bool _rescueOffer = false;

        private bool _introSkippedThisEp = false;
        private bool _outroSkippedThisEp = false;
        private DateTime _lastHistSave = DateTime.UtcNow;
        private DateTime _nextTrackAt = DateTime.MinValue;
        private DateTime _lastSettingsSave = DateTime.MinValue;
        private double _lastVol = -1, _lastBri = 0, _lastNonZeroVol = 80;
        private DateTime _lastMove = DateTime.UtcNow;

        private bool _fullScreen = false;
        private Rectangle _normalBounds;
        private FormWindowState _normalWinState = FormWindowState.Normal;

        private ThumbnailFetcher _thumb;
        private double _lastSec = 0, _lastDur = 0;
        private readonly Stopwatch _stateSw = Stopwatch.StartNew();
        private string _lastPushedStateSig = null;
        private bool _sidEverRead = false;
        private string _curSidCached = "no", _curSecSidCached = "no";
        private DateTime _nextSidAt = DateTime.MinValue;
        private string _hwStrCache = null, _codecCache = "";
        private int _codecCacheW = -1, _codecCacheH = -1;
        private string _codecCacheUrl = "";
        private DateTime _lastCodecRefresh = DateTime.MinValue;
        private object _subDtoCache = null;
        private List<SubTrackInfo> _subDtoSrc = null;
        public long StatePushesSent = 0, StatePushesSkipped = 0;

        private List<SubTrackInfo> _subsCache = new List<SubTrackInfo>();
        // r38 P0: audio track cache for the switcher panel + auto-next / next-episode pre-resolve state.
        private List<object> _audioCache = new List<object>();
        private int _curAid = 0;
        private bool _autoNextFired = false;
        private bool _preNextStarted = false;
        private Task<PlayInfo> _preNextTask = null;
        private int _preNextEp = -1;
        private int _preNextLine = -1;
        private bool _firstFrameLogged = false;
        private string _subsSigCache = "";
        private List<object> _linesCache = new List<object>();
        private string _rawDmJsonCache = null;

        // User explicit subtitle-off intent: kept for this player window so reloads/sub-add never auto-reselect a subtitle.
        private bool _userClosedSub = false;
        private bool _userPickedSub = false;
        private string _defaultSubPos = "", _defaultSecSubPos = "";
        // 双语字幕布局：
        // _subZhTop=false（默认）「中英都在下面」：英文（主轨）在上行、中文（副轨）在下行，两条都贴画面底部；
        // _subZhTop=true「上面中文，下面英文」：中文那条挪到画面上方（顶栏下方），英文留在画面底部。
        private bool _subZhTop = false;
        private double _subFontSize = 30.0;
        private double _subTopOffsetPct = 4.0;
        private double _subBotAnchorPct = 97.0;
        private int _lastHoverSeq = 0;
        private long _thumbLastResolveMs = 0;
        private string _thumbLastResolveKey = "";
        private bool _bilingualLayoutOn = false;
        private string _subLayoutKey = "";
        private int _lastMainSubLines = 0, _lastSecSubLines = 0;
        // 以下 4 个比例是 sub-font-size=44 时用 libmpv 实测校准的（640x360 截图量像素行）：
        private const double SubLineAdvancePct = 6.1;        // 每多一行，整块上移的屏高百分比
        private const double SubGlyphHeightPct = 2.6;        // 一行字形自身高度
        private const double SubGlyphBottomOffsetPct = 5.0;  // 最后一行字形底边在锚点上方的距离
        private const double SubBottomAnchorPct = 89.0;      // 下方那条的底边锚点（与原来 secondary-sub-pos 一致）
        private const double SubTrackGapPct = 3.0;           // 上英下中时两条之间留的空隙
        private const double SubTopMarginPx = 96.0;          // 中文放顶部时的上边距（顶栏 92px + 4px）
        private CancellationTokenSource _mtCts = null;
        private bool _mtRunning = false;

        private static readonly HttpClient DmHttp = new HttpClient { Timeout = TimeSpan.FromSeconds(12) };

        public bool GoHomeOnClose { get; set; } = false;

        private class SubTrackInfo
        {
            public int Id { get; set; }
            public string Label { get; set; } = "";
            public string Title { get; set; } = "";
            public string Lang { get; set; } = "";
            public string ExternalFile { get; set; } = "";
            public bool External { get; set; }
        }

        public MpvPlayerForm(string sessionId, string candId, DetailCandidate cand, int startLineIdx, int startEpIndex, double resumeSec, Func<string, int, double, int, string, Task<PlayInfo>> resolve)
        {
            _sessionId = sessionId;
            _candId = candId;
            // Independent line-list snapshot for the player: background session updates can never mutate player line order/indices.
            if (cand != null)
            {
                _candidate = new DetailCandidate
                {
                    Id = cand.Id, SourceId = cand.SourceId, SourceKind = cand.SourceKind, SourceName = cand.SourceName,
                    SiteKey = cand.SiteKey, SiteName = cand.SiteName, Group = cand.Group, GroupLabel = cand.GroupLabel,
                    VodId = cand.VodId, Poster = cand.Poster, Remarks = cand.Remarks, TotalHint = cand.TotalHint, ItemKind = cand.ItemKind,
                    Lines = (cand.Lines ?? new List<CandLineView>()).Where(l => l != null).Select(l => new CandLineView
                    {
                        LineUid = l.LineUid, Flag = l.Flag, Name = l.Name, IsFree = l.IsFree,
                        EpCount = l.EpCount, Eps = l.Eps ?? new List<RawEp>(), Quality = l.Quality, NominalQuality = l.NominalQuality, ProbeKey = l.ProbeKey
                    }).ToList()
                };
            }
            else _candidate = new DetailCandidate();
            _curLineIdx = Math.Max(0, Math.Min(startLineIdx, Math.Max(0, _candidate.Lines.Count - 1)));
            _startEpIndex = Math.Max(0, startEpIndex);
            _startSeekSec = resumeSec;
            _resolve = resolve;
            try
            {
                if (Storage.Settings != null)
                {
                    _subZhTop = Storage.Settings.SubZhTop;
                    if (Storage.Settings.SubFontSize > 0) _subFontSize = Math.Max(18.0, Math.Min(48.0, Storage.Settings.SubFontSize));
                    if (Storage.Settings.SubTopOffsetPct > 0) _subTopOffsetPct = Math.Max(1.0, Math.Min(35.0, Storage.Settings.SubTopOffsetPct));
                    if (Storage.Settings.SubBotAnchorPct > 0) _subBotAnchorPct = Math.Max(55.0, Math.Min(99.0, Storage.Settings.SubBotAnchorPct));
                }
            }
            catch { }

            Text = "猫影";
            FormBorderStyle = FormBorderStyle.None;
            AutoScaleMode = AutoScaleMode.None;
            BackColor = Color.Black;
            Size = new Size(1280, 780);
            MinimumSize = new Size(920, 560);
            StartPosition = FormStartPosition.CenterScreen;
            KeyPreview = true;
            DoubleBuffered = true;
            try { Icon = System.Drawing.Icon.ExtractAssociatedIcon(Application.ExecutablePath); } catch { }

            _videoPanel = new Panel { Dock = DockStyle.Fill, BackColor = Color.Black, TabStop = false };
            Controls.Add(_videoPanel);
            _videoPanel.CreateControl();

            _uiWeb = new WebView2 { Dock = DockStyle.Fill, TabStop = false };
            try { _uiWeb.DefaultBackgroundColor = Color.Transparent; } catch { }
            Controls.Add(_uiWeb);
            _uiWeb.BringToFront();

            BuildLinesCache();

            _timer = new System.Windows.Forms.Timer { Interval = 120 };
            _timer.Tick += TimerTick;

            _winOpTimer = new System.Windows.Forms.Timer { Interval = 12 };
            _winOpTimer.Tick += WinOpTimerTick;

            Shown += async (s, e) =>
            {
                try
                {
                    _normalBounds = Bounds;
                    _normalWinState = WindowState;

                    // r36 B1: first-episode resolve starts NOW, in parallel with WebView2 init (resolve is UI-independent).
                    Task<PlayInfo> preResolve = StartFirstResolveAsync();

                    // 1) Transparent WebView2 UI initialized FIRST on STA thread (verified recipe)
                    string udf = Path.Combine(Storage.DataDir, "webview2_player");
                    Directory.CreateDirectory(udf);
                    string uiDir = ResolveUiDir();

                    // r49 R2 #3: WebView2 env creation and native mpv init overlap — env create is background
                    // I/O and mpv init touches no WebView2 state; both used to run serially (~0.5-1s each).
                    var envTask = CoreWebView2Environment.CreateAsync(null, udf);
                    DateTime mpvInitStart = DateTime.UtcNow;
                    InitMpv();
                    Storage.Log($"Player init: mpv {(DateTime.UtcNow - mpvInitStart).TotalMilliseconds:0}ms (overlapped with WebView2 env create)");
                    var env = await envTask;
                    _uiWeb.DefaultBackgroundColor = Color.Transparent;
                    await _uiWeb.EnsureCoreWebView2Async(env);
                    _uiWeb.DefaultBackgroundColor = Color.Transparent;

                    var cs = _uiWeb.CoreWebView2;
                    cs.Settings.IsStatusBarEnabled = false;
                    cs.Settings.AreBrowserAcceleratorKeysEnabled = false;
                    cs.Settings.AreDevToolsEnabled = false;
                    cs.Settings.IsZoomControlEnabled = false;
                    cs.Settings.AreDefaultContextMenusEnabled = false;
                    cs.Settings.IsSwipeNavigationEnabled = false;
                    cs.NewWindowRequested += (s2, e2) => { e2.Handled = true; };
                    // r52: same allow-list as the main window — only our own player.local page may drive the player or navigate.
                    try { _uiWeb.AllowExternalDrop = false; } catch { }
                    cs.NavigationStarting += (s2, e2) => { if (!AppRules.IsAllowedWebOrigin(e2.Uri, "player.local")) e2.Cancel = true; };
                    cs.FrameNavigationStarting += (s2, e2) => { if (!AppRules.IsAllowedWebOrigin(e2.Uri, "player.local")) e2.Cancel = true; };
                    cs.WebMessageReceived += (s2, e2) =>
                    {
                        if (!AppRules.IsAllowedWebOrigin(e2.Source, "player.local")) return;
                        string raw = e2.WebMessageAsJson;
                        try { OnUiMessage(raw); } catch (Exception ex) { Storage.Log("Ui msg err: " + ex.Message); }
                    };
                    cs.NavigationCompleted += (s2, e2) =>
                    {
                        _uiNavDone = e2.IsSuccess;
                        if (e2.IsSuccess) PushDmCfgToUi();
                        Storage.Log("Player UI nav completed ok=" + e2.IsSuccess);
                    };
                    cs.SetVirtualHostNameToFolderMapping("player.local", uiDir, CoreWebView2HostResourceAccessKind.Allow);
                    cs.Navigate("https://player.local/player.html");

                    // Keep overlay on top on any layout pass
                    _uiWeb.BringToFront();
                    _uiWeb.Focus();

                    _thumb = new ThumbnailFetcher();
                    _thumb.Start();

                    _timer.Start();
                    ApplyRatioInternal(Storage.Settings.VideoRatio);
                    await LoadEpisodeAsync(_curLineIdx, _startEpIndex, _startSeekSec, false, preResolve);
                }
                catch (Exception ex)
                {
                    Storage.Log("Player Shown init fatal: " + ex);
                    MessageBox.Show(this, "播放器界面启动失败：\n" + ex.Message, "播放器错误", MessageBoxButtons.OK, MessageBoxIcon.Error);
                }
            };
        }

        private static string ResolveUiDir()
        {
            string direct = Path.Combine(AppContext.BaseDirectory, "ui");
            if (File.Exists(Path.Combine(direct, "player.html"))) return direct;
            var p = new DirectoryInfo(AppContext.BaseDirectory);
            for (int i = 0; i < 6 && p != null; i++, p = p.Parent)
            {
                string c = Path.Combine(p.FullName, "ui");
                if (File.Exists(Path.Combine(c, "player.html"))) return c;
            }
            return direct;
        }

        private static string Fmt(double sec)
        {
            if (sec < 0 || double.IsNaN(sec) || double.IsInfinity(sec)) sec = 0;
            int t = (int)Math.Floor(sec);
            int h = t / 3600, m = (t % 3600) / 60, s = t % 60;
            return h > 0 ? h.ToString() + ":" + m.ToString("00") + ":" + s.ToString("00") : m.ToString("00") + ":" + s.ToString("00");
        }

        // ---------------- WebView2 push helpers ----------------
        private void PushDmCfgToUi()
        {
            PostToUi(new
            {
                type = "dmCfg",
                areaPct = Storage.Settings.DmAreaPct,
                opacityPct = Storage.Settings.DmOpacityPct,
                speedMul = Storage.Settings.DmSpeedMul,
                fontScalePct = Storage.Settings.DmFontScalePct
            });
        }

        private void PostToUi(object obj)
        {
            if (obj == null) return;
            try
            {
                string json = JsonSerializer.Serialize(obj, AppServices.Camel);
                PostRawJsonToUi(json);
            }
            catch (Exception ex)
            {
                if (!_closing) Storage.Log("PostToUi serialize err: " + ex.Message);
            }
        }

        // Must hop to UI thread BEFORE reading _uiWeb or its CoreWebView2 property:
        // CoreWebView2 throws "CoreWebView2 can only be accessed from the UI thread" when read on a background thread.
        private void PostRawJsonToUi(string json)
        {
            if (string.IsNullOrEmpty(json)) return;
            try
            {
                if (_closing || IsDisposed) return;
                if (InvokeRequired)
                {
                    BeginInvoke(new Action(() => PostRawJsonToUi(json)));
                    return;
                }
                if (_closing || IsDisposed || _uiWeb == null || _uiWeb.IsDisposed) return;
                var cv = _uiWeb.CoreWebView2;
                if (cv == null) return;
                cv.PostWebMessageAsJson(json);
            }
            catch (Exception ex)
            {
                if (!_closing) Storage.Log("PostToUi dispatch err: " + ex.Message);
            }
        }

        private void ShowHud(string text, int ms = 1800)
        {
            PostToUi(new { type = "hud", text = text, ms = ms });
        }

        public void ShowBarsTemporarily()
        {
            _lastMove = DateTime.UtcNow;
            PostToUi(new { type = "showUi" });
        }

        // Public popup hooks (used by smoke tests; HTML handles exact anchoring)
        public void CloseActivePopup() { PostToUi(new { type = "closePopup" }); }

        // ---------------- Init libmpv (same proven 4K config, input handled by HTML overlay) ----------------
        private void InitMpv()
        {
            try
            {
                _mpv = MpvApi.mpv_create();
                if (_mpv == IntPtr.Zero) throw new Exception("mpv_create 失败");
                MpvApi.mpv_set_option_string(_mpv, "input-default-bindings", "no");
                MpvApi.mpv_set_option_string(_mpv, "wid", _videoPanel.Handle.ToInt64().ToString(CultureInfo.InvariantCulture));
                MpvApi.mpv_set_option_string(_mpv, "hwdec", "auto-safe");
                MpvApi.mpv_set_option_string(_mpv, "keep-open", "yes");
                MpvApi.mpv_set_option_string(_mpv, "cache", "yes");
                MpvApi.mpv_set_option_string(_mpv, "cache-secs", "120");
                MpvApi.mpv_set_option_string(_mpv, "demuxer-max-bytes", "512MiB");
                MpvApi.mpv_set_option_string(_mpv, "demuxer-max-back-bytes", "128MiB");
                // r37 B4: pull speed — mpv defaults read only ~1s ahead with a 128KB stream buffer, which throttles
                // high-RTT direct links to a fraction of line speed (other shells set these big and buffer several times faster).
                MpvApi.mpv_set_option_string(_mpv, "demuxer-readahead-secs", "120");
                MpvApi.mpv_set_option_string(_mpv, "stream-buffer-size", "4MiB");
                MpvApi.mpv_set_option_string(_mpv, "stream-lavf-o", "reconnect=1,reconnect_streamed=1,reconnect_delay_max=4");
                MpvApi.mpv_set_option_string(_mpv, "ytdl", "no");
                MpvApi.mpv_set_option_string(_mpv, "osc", "no");
                MpvApi.mpv_set_option_string(_mpv, "osd-level", "0");
                MpvApi.mpv_set_option_string(_mpv, "sub-auto", "all");
                MpvApi.mpv_set_option_string(_mpv, "sub-font-size", _subFontSize.ToString("0.##", CultureInfo.InvariantCulture));
                MpvApi.mpv_set_option_string(_mpv, "blend-subtitles", "no");
                try
                {
                    string ldir = Path.Combine(Storage.DataDir, "logs");
                    Directory.CreateDirectory(ldir);
                    int logRc = MpvApi.mpv_set_option_string(_mpv, "log-file", Path.Combine(ldir, "mpv_main.log"));
                    // NOTE (r52, verified headless): mpv's log-file ignores msg-level and always records verbose/debug lines,
                    // including full stream urls. Secrets are removed by Storage.ScrubLogFile (player close + every startup).
                    MpvApi.mpv_set_option_string(_mpv, "msg-level", "all=info,cplayer=info,vo=info,vd=info,ffmpeg=warn,demux=warn");
                    if (logRc < 0) Storage.Log("mpv log-file set failed rc=" + logRc);
                }
                catch { }

                int r = MpvApi.mpv_initialize(_mpv);
                if (r < 0) throw new Exception("mpv_initialize 返回 " + r);

                MpvApi.Set(_mpv, "volume", Storage.Settings.Volume.ToString(CultureInfo.InvariantCulture));
                _lastVol = Storage.Settings.Volume;
                _lastNonZeroVol = Math.Max(5, Storage.Settings.Volume);
                _mpvReady = true;
                try
                {
                    _defaultSubPos = MpvApi.Get(_mpv, "sub-pos");
                    _defaultSecSubPos = MpvApi.Get(_mpv, "secondary-sub-pos");
                    if (string.IsNullOrEmpty(_defaultSubPos)) _defaultSubPos = "100";
                    if (string.IsNullOrEmpty(_defaultSecSubPos)) _defaultSecSubPos = "100";
                }
                catch { }
                Storage.Log("Main player libmpv initialized (HTML overlay mode)");
            }
            catch (Exception ex)
            {
                MessageBox.Show(this, "播放器内核启动失败：\n" + ex.Message, "播放器错误", MessageBoxButtons.OK, MessageBoxIcon.Error);
                Storage.Log("mpv init failed: " + ex);
            }
        }

        // ---------------- Episode loading (preserves resolve, headers, proxy, resume, auto-line fallback) ----------------
        public async Task LoadEpisodeAsync(int lineIdx, int epIndex, double seekSec, bool fromAutoStall = false, Task<PlayInfo> preResolve = null)
        {
            if (_closing || _mpv == IntPtr.Zero) return;
            CancelMtJob();
            _bilingualLayoutOn = false;
            _subLayoutKey = "";
            _lastMainSubLines = 0; _lastSecSubLines = 0;
            _curLineIdx = Math.Max(0, Math.Min(lineIdx, Math.Max(0, _candidate.Lines.Count - 1)));
            var ln = _candidate.Lines.Count > 0 ? _candidate.Lines[_curLineIdx] : null;
            // r59: 结束上一播放段的记账（换线/换集；卡顿自动重载同线同集不结段、不重复记起播）
            if (!fromAutoStall)
            {
                FbCloseSegment();
                _fbEofDone = false;
                _fbStartSampled = false;
                _fbStartUtc = DateTime.MinValue;
            }
            int mySeq = ++_loadSeq;
            _resolving = true;
            _gotFrame = false;
            _autoNextFired = false;
            _preNextStarted = false;
            _preNextTask = null;
            _preNextEp = -1;
            _preNextLine = -1;
            _firstFrameLogged = false;
            _lowSpeedSinceUtc = DateTime.MinValue;
            _bytesPhase2 = false;
            _pfcHudShown = false;
            _rescueOffer = false;
            if (!fromAutoStall) _rescueAutoReloadTried = false;
            _loadStart = DateTime.UtcNow;
            _epStartUtc = DateTime.UtcNow;
            _lastPosAdvanceUtc = DateTime.UtcNow;
            _stallWarnLogged = false;
            _introSkippedThisEp = false;
            _outroSkippedThisEp = false;
            // r49 R1 A-04: a user seek issued while resolving wins over the resume position.
            if (_userSeekAfterLoad > 3) { _pendingSeek = _userSeekAfterLoad; _userSeekAfterLoad = 0; }
            else { _pendingSeek = seekSec; }
            _seekIssued = false;
            _nextTrackAt = DateTime.MinValue;
            ShowBarsTemporarily();

            // Clear old danmaku immediately so new episode never shows previous episode's bullets
            _rawDmJsonCache = null;
            PostDanmakuUnavailable();

            Storage.Log("State: resolving seq=" + mySeq + " line=" + _curLineIdx + " ep=" + (epIndex + 1));
            _statusText = "正在解析线路「" + (ln != null ? ln.Name : "") + "」…";
            PushStateNow();

            try
            {
                var resolveSw = System.Diagnostics.Stopwatch.StartNew();
                PlayInfo pi = preResolve != null
                    ? await preResolve
                    : await _resolve(ln != null ? ln.Flag : "", epIndex, seekSec, _curLineIdx, ln != null ? (ln.LineUid ?? "") : "");
                resolveSw.Stop();
                Storage.Log("Load timing: playId=" + mySeq + " resolve=" + resolveSw.ElapsedMilliseconds + "ms ep=" + (epIndex + 1) + " pre=" + (preResolve != null));
                if (mySeq != _loadSeq || _closing || IsDisposed) return;
                if (pi == null || string.IsNullOrEmpty(pi.Url))
                    throw new Exception("解析返回为空");

                _cur = pi;
                string hf = "";
                string uaVal = "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/126.0.0.0 Safari/537.36";
                if (pi.Headers != null && pi.Headers.Count > 0)
                {
                    var keep = pi.Headers.Where(kv => !kv.Key.Equals("User-Agent", StringComparison.OrdinalIgnoreCase) && !kv.Key.Equals("Host", StringComparison.OrdinalIgnoreCase)).ToList();
                    hf = string.Join("\r\n", keep.Select(kv => kv.Key + ": " + kv.Value));
                    var uaKv = pi.Headers.FirstOrDefault(kv => kv.Key.Equals("User-Agent", StringComparison.OrdinalIgnoreCase));
                    if (!string.IsNullOrEmpty(uaKv.Value)) uaVal = uaKv.Value;
                }
                // Always overwrite UA, headers and proxy so previous stream settings NEVER leak into the next stream
                MpvApi.Set(_mpv, "http-header-fields", hf);
                MpvApi.Set(_mpv, "user-agent", uaVal);
                MpvApi.Set(_mpv, "http-proxy", "");

                // Do not auto-load random local subtitle files beside the media
                MpvApi.Set(_mpv, "sub-auto", "no");
                MpvApi.Set(_mpv, "pause", "no");
                // Async dispatch: mpv's loadfile/sub-add on a hung network stream can block for ~60s when
                // called synchronously, which froze the whole WinForms app. Queue both commands instead so
                // the UI thread stays responsive and the stall watchdog can switch lines after 8s.
                int loadRc = MpvApi.CmdAsync(_mpv, ++_asyncCmdSeq, "loadfile", pi.Url, "replace");
                _lastPosAdvanceUtc = DateTime.UtcNow;
                _lastTrackedPos = -1;

                // Attach THIS episode's external subtitles AFTER loadfile so mpv binds them to the new file (not the old one)
                foreach (var su in pi.Subtitles)
                {
                    if (!string.IsNullOrEmpty(su.Url))
                        MpvApi.CmdAsync(_mpv, ++_asyncCmdSeq, "sub-add", su.Url, "auto", su.Name ?? "");
                }
                // Reset per-episode manual-track choice so auto-pick can steer Traditional/foreign auto-selected tracks to Simplified Chinese.
                _userPickedSub = false;
                if (_userClosedSub)
                {
                    // sub-add with "auto" can re-select a subtitle even when user turned subtitles off.
                    MpvApi.Set(_mpv, "sid", "no");
                    MpvApi.Set(_mpv, "secondary-sid", "no");
                    LogSubStateNow("keep-off-after-sub-add");
                }
                ApplySubLayoutInternal();
                ApplyRatioInternal(Storage.Settings.VideoRatio);
                Storage.Log($"mpv loadfile rc={loadRc} playId={mySeq} hfLen={hf.Length} dmUrl={(string.IsNullOrEmpty(pi.DanmakuUrl) ? "none" : "yes")}");
                Storage.Log("State: connecting seq=" + mySeq);
                _loadStart = DateTime.UtcNow;
                _resolving = false;
                _statusText = null;
                Text = _cur.Title + (_cur.IsMovie ? "" : " " + _cur.EpLabel);
                _nextTrackAt = DateTime.UtcNow.AddSeconds(2.5); // allow embedded tracks to load

                // Fetch danmaku asynchronously in background
                _ = FetchDanmakuAsync(pi.DanmakuUrl, mySeq);
                // r49 R2 #1: parallel probe of the resolved URL — dead lines fail in ~1.5s instead of watchdog time.
                _ = ProbeResolvedUrlAsync(pi.Url, pi.Headers, uaVal, mySeq, epIndex, seekSec);
                ScheduleThumbWarmup(mySeq);
                PushStateNow();
            }
            catch (Exception ex)
            {
                if (mySeq != _loadSeq || _closing) return;
                _resolving = false;
                _statusText = "解析失败：" + ex.Message + "（正在尝试下一条线路…）";
                PushStateNow();
                Storage.Log("Resolve ep failed: " + ex.Message);
                ShowHud("当前线路解析失败，自动换下一条…", 2800);
                await AutoNextLineAsync(epIndex, false, seekSec);
            }
        }

        // r49 R2 #1: dead-line fast fail — fire one 2-byte ranged GET at the resolved URL with mpv's exact
        // headers/UA right after loadfile. HTTP 4xx/5xx or connect failure => line is dead: switch in ~1.5s
        // instead of waiting for the watchdog. Timeout carries no verdict (slow server) — watchdog owns it.
        private async Task ProbeResolvedUrlAsync(string url, IEnumerable<KeyValuePair<string, string>> headers, string ua, int mySeq, int epIndex, double seekSec)
        {
            if (string.IsNullOrEmpty(url)) return;
            int code = 0;
            string connErr = null;
            try
            {
                using (var req = new HttpRequestMessage(HttpMethod.Get, url))
                using (var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(1500)))
                {
                    req.Headers.TryAddWithoutValidation("Range", "bytes=0-1");
                    req.Headers.TryAddWithoutValidation("User-Agent", string.IsNullOrEmpty(ua) ? "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/126.0.0.0 Safari/537.36" : ua);
                    if (headers != null)
                    {
                        foreach (var kv in headers)
                        {
                            if (string.IsNullOrEmpty(kv.Key)
                                || kv.Key.Equals("User-Agent", StringComparison.OrdinalIgnoreCase)
                                || kv.Key.Equals("Host", StringComparison.OrdinalIgnoreCase)
                                || kv.Key.Equals("Range", StringComparison.OrdinalIgnoreCase)) continue;
                            req.Headers.TryAddWithoutValidation(kv.Key, kv.Value ?? "");
                        }
                    }
                    using (var resp = await HttpUtil.Shared.SendAsync(req, cts.Token))
                        code = (int)resp.StatusCode;
                }
            }
            catch (HttpRequestException hex) { connErr = hex.Message; }
            catch (OperationCanceledException) { return; } // timeout: no verdict, the staged watchdog decides
            catch (Exception ex) { Storage.Log("Probe skipped: " + ex.Message); return; }

            if (connErr == null && code < 400) return; // 2xx/3xx: line alive, mpv keeps loading
            if (mySeq != _loadSeq || _closing || _gotFrame || _resolving || _watchdogBusy) return; // 首帧已出绝不误杀
            if (connErr != null)
            {
                Storage.Log($"LoadError kind=connect playId={mySeq} probe=1 err={connErr}");
                ShowHud("该线路连接失败，自动换下一条…", 2200);
            }
            else
            {
                Storage.Log($"LoadError kind=http code={code} playId={mySeq} probe=1");
                ShowHud("该线路返回 " + code + "，自动换下一条…", 2200);
            }
            try { await AutoNextLineAsync(epIndex, false, seekSec); }
            catch (Exception ex) { Storage.Log("Probe next-line err: " + ex.Message); }
        }

        // r36 B1: first-episode resolve kicked off during Shown, in parallel with WebView2 init;
        // consumed by LoadEpisodeAsync(preResolve): a fault lands in the same auto-next-line path.
        private Task<PlayInfo> StartFirstResolveAsync()
        {
            try
            {
                var ln = _candidate.Lines.Count > 0 ? _candidate.Lines[_curLineIdx] : null;
                int lineIdx = _curLineIdx, epIdx = _startEpIndex;
                double seek = _startSeekSec;
                string flag = ln != null ? ln.Flag : "";
                string uid = ln != null ? (ln.LineUid ?? "") : "";
                return Task.Run(() => _resolve(flag, epIdx, seek, lineIdx, uid));
            }
            catch (Exception ex) { Storage.Log("r36 preResolve start err: " + ex.Message); return Task.FromResult<PlayInfo>(null); }
        }

        // r36 B3-1: ~9s after an episode settles, silently pre-open the preview stream at the current
        // position so the FIRST hover on this line no longer pays the full cold-open cost. Skipped once
        // the user has hovered this session (a hover itself warms the stream).
        private void ScheduleThumbWarmup(int mySeq)
        {
            _ = Task.Run(async () =>
            {
                try
                {
                    await Task.Delay(9000);
                    if (_closing || IsDisposed || !_mpvReady) return;
                    var cur = _cur;
                    if (cur == null || !cur.ThumbPreview || _thumb == null) return;
                    if (_loadSeq != mySeq) return;
                    if (_lastHoverSeq != 0) return;
                    double sec = _lastSec > 1 ? _lastSec : 30;
                    await _thumb.GetThumbnailAsync(cur.Url, cur.Headers, sec);
                }
                catch { }
            });
        }

        private async Task<bool> AutoNextLineAsync(int targetEpIndex, bool sameEpisodeRetry, double resumeSec = 0)
        {
            if (_closing || _candidate.Lines.Count <= 1)
            {
                _statusText = "播放异常（仅一条线路，可返回详情换站）";
                PushStateNow();
                return false;
            }
            string key = _curLineIdx + ":" + targetEpIndex;
            if (!_triedLineEp.Contains(key)) _triedLineEp.Add(key);

            for (int step = 1; step < _candidate.Lines.Count; step++)
            {
                int ni = (_curLineIdx + step) % _candidate.Lines.Count;
                var ln = _candidate.Lines[ni];
                if (ln.Eps.Count == 0) continue;
                if (_triedLineEp.Contains(ni + ":" + Math.Min(targetEpIndex, ln.Eps.Count - 1))) continue;
                if (targetEpIndex >= ln.Eps.Count) continue;
                ShowHud("正在自动换到「" + ln.Name + "」…", 2200);
                await LoadEpisodeAsync(ni, Math.Min(targetEpIndex, ln.Eps.Count - 1), resumeSec);
                return true;
            }
            _statusText = "多条线路均未能起播，请点顶部「站点|线路」手动切换";
            ShowHud("自动换线未成功，请手动换线路或返回详情换站", 4200);
            PushStateNow();
            return false;
        }

        private bool HasUntriedLineFor(int targetEpIndex)
        {
            if (_candidate == null || _candidate.Lines == null || _candidate.Lines.Count <= 1) return false;
            for (int step = 1; step < _candidate.Lines.Count; step++)
            {
                int ni = (_curLineIdx + step) % _candidate.Lines.Count;
                var ln = _candidate.Lines[ni];
                if (ln == null || ln.Eps == null || ln.Eps.Count == 0) continue;
                if (targetEpIndex >= ln.Eps.Count) continue;
                int te = Math.Min(targetEpIndex, ln.Eps.Count - 1);
                if (_triedLineEp.Contains(ni + ":" + te)) continue;
                return true;
            }
            return false;
        }

        private async Task HandleStallWatchdogAsync(double resumePos, bool hadFrame, double cacheSpd = -1, double cacheDur = -1, string reason = "stall", double stallSec = 0)
        {
            try
            {
                int epIdx = _cur != null ? _cur.EpIndex : _startEpIndex;
                int curLine = _curLineIdx;
                int lineCnt = (_candidate != null && _candidate.Lines != null) ? _candidate.Lines.Count : 0;
                Storage.Log("Playback stall trigger: reason=" + reason + " stallSec=" + stallSec.ToString("0.0", CultureInfo.InvariantCulture) + " hadFrame=" + hadFrame + " pos=" + resumePos.ToString("0.0", CultureInfo.InvariantCulture) + " curLine=" + curLine + " lines=" + lineCnt + " cacheSpeedKBps=" + (cacheSpd / 1024.0).ToString("0.0", CultureInfo.InvariantCulture) + " cacheDurSec=" + cacheDur.ToString("0.0", CultureInfo.InvariantCulture));
                try { string fbk = FbKey(); if (fbk.Length > 0) PlayFeedback.Record(fbk, PlayFeedback.KindStall, 0); } catch { } // r59: 卡顿重连负样本（记给卡住的那条线）

                bool switched = false;
                if (HasUntriedLineFor(epIdx))
                {
                    _statusText = "线路卡住，正在自动换到未试过的线路并接着当前进度…";
                    PushStateNow();
                    switched = await AutoNextLineAsync(epIdx, true, resumePos);
                    if (switched)
                    {
                        _rescueAutoReloadTried = false;
                        ShowHud("线路卡住，已自动换线并接着当前进度播放", 2600);
                        return;
                    }
                }

                // Single line or all lines tried: reload ONCE, and if it still stalls afterwards offer one-click back to detail.
                // No 3-minute lockout anymore.
                if (!_rescueAutoReloadTried)
                {
                    _rescueAutoReloadTried = true;
                    _statusText = "线路卡住（" + reason + "），正在重新连接当前线路…";
                    PushStateNow();
                    ShowHud("正在重新连接当前线路（接着当前进度）…", 2200);
                    Storage.Log("P2 auto-reload current stream at pos=" + resumePos.ToString("0.0", CultureInfo.InvariantCulture) + " line=" + _curLineIdx);
                    await LoadEpisodeAsync(_curLineIdx, epIdx, resumePos, true);
                }
                else
                {
                    _rescueOffer = true;
                    _statusText = "当前源多次无响应，已停止原地重连";
                    PushStateNow();
                    ShowHud("点屏幕上方横幅一键回详情页换源", 3800);
                    Storage.Log("P2 auto-reload already failed, offering one-click source switch banner");
                    // r51c: 播放失败反馈闭环——该线路 30min 排序降权 + 详情页徽章转失败态
                    try { AppServices.ReportPlaybackLineFailure(_cur != null ? _cur.LineUid : "", _cur != null ? _cur.SourceId : "", _cur != null ? _cur.SiteKey : ""); } catch { }
                    try { string fbk = FbKey(); if (fbk.Length > 0) PlayFeedback.Record(fbk, PlayFeedback.KindFail, 0); } catch { } // r59: 重负样本
                }
            }
            catch (Exception ex)
            {
                Storage.Log("Stall watchdog recover err: " + ex.Message);
            }
            finally
            {
                _watchdogBusy = false;
            }
        }

        protected override void OnShown(EventArgs e)
        {
            _liveInstance = this;
            base.OnShown(e);
        }

        protected override void OnFormClosed(FormClosedEventArgs e)
        {
            if (_liveInstance == this) _liveInstance = null;
            base.OnFormClosed(e);
        }

        private void BuildLinesCache()
        {
            var list = new List<object>();
            foreach (var ln in _candidate.Lines)
            {
                var eps = new List<object>();
                for (int i = 0; i < ln.Eps.Count; i++)
                {
                    eps.Add(new { number = ln.Eps[i].Number ?? (i + 1).ToString(), name = ln.Eps[i].Name ?? "" });
                }
                list.Add(new { name = ln.Name ?? ln.Flag, lineUid = ln.LineUid ?? "", epCount = ln.Eps.Count, eps = eps });
            }
            _linesCache = list;
        }

        // ---------------- Danmaku fetch & XML parse (from cat source /danmu-proxy) ----------------
        private void PostDanmakuUnavailable()
        {
            PostToUi(new { type = "danmaku", available = false, count = 0, on = Storage.Settings.DanmakuOn, items = Array.Empty<object>() });
        }

        private async Task FetchDanmakuAsync(string dmUrl, int seq)
        {
            if (string.IsNullOrEmpty(dmUrl)) return;
            try
            {
                byte[] bytes;
                using (var cts = new CancellationTokenSource(10000))
                {
                    bytes = await DmHttp.GetByteArrayAsync(dmUrl, cts.Token);
                }
                if (seq != _loadSeq || _closing) return;

                // Parse XML off UI thread
                var parsed = await Task.Run(() => ParseDanmakuXml(bytes));
                if (seq != _loadSeq || _closing) return;

                double tMax = 0;
                var secSet = new HashSet<int>();
                foreach (var it in parsed)
                {
                    double t = (double)it[0];
                    if (t > tMax) tMax = t;
                    secSet.Add((int)Math.Floor(t));
                }
                // Filter keepalive/renewal marker XMLs (e.g. ~50 items packed at 0~1s with dm2-B-0 / 每日续期弹幕)
                if (parsed.Count < 80 || tMax < 60 || secSet.Count < 20)
                {
                    Storage.Log($"Danmaku ignored as marker-only/too sparse: count={parsed.Count}, tMax={tMax:F1}s, distinctSec={secSet.Count}");
                    PostDanmakuUnavailable();
                    return;
                }

                // Sort & cap at 12000 items
                parsed.Sort((a, b) => ((double)a[0]).CompareTo((double)b[0]));
                List<object[]> finalList = parsed;
                if (parsed.Count > 12000)
                {
                    finalList = new List<object[]>(12000);
                    double step = parsed.Count / 12000.0;
                    for (int i = 0; i < 12000; i++)
                    {
                        int idx = (int)(i * step);
                        if (idx >= parsed.Count) idx = parsed.Count - 1;
                        finalList.Add(parsed[idx]);
                    }
                }

                string rawJson = await Task.Run(() =>
                    JsonSerializer.Serialize(new
                    {
                        type = "danmaku",
                        available = true,
                        count = finalList.Count,
                        on = Storage.Settings.DanmakuOn,
                        items = finalList
                    }, AppServices.Camel));

                if (seq != _loadSeq || _closing) return;
                _rawDmJsonCache = rawJson;
                PostRawJsonToUi(rawJson);
                Storage.Log($"Danmaku loaded: {finalList.Count} items from cat /danmu-proxy");
            }
            catch (Exception ex)
            {
                Storage.Log("FetchDanmaku err: " + ex.Message);
                if (seq == _loadSeq && !_closing) PostDanmakuUnavailable();
            }
        }

        private static List<object[]> ParseDanmakuXml(byte[] bytes)
        {
            var list = new List<object[]>();
            if (bytes == null || bytes.Length == 0) return list;
            try
            {
                var settings = new XmlReaderSettings { DtdProcessing = DtdProcessing.Prohibit, IgnoreComments = true, IgnoreWhitespace = true };
                using (var ms = new MemoryStream(bytes))
                using (var xr = XmlReader.Create(ms, settings))
                {
                    var doc = new XmlDocument();
                    doc.XmlResolver = null;
                    doc.Load(xr);
                    var nodes = doc.SelectNodes("//*[local-name()='d']");
                    if (nodes == null) return list;
                    foreach (XmlNode n in nodes)
                    {
                        try
                        {
                            string p = n.Attributes != null && n.Attributes["p"] != null ? n.Attributes["p"].Value : "";
                            string txt = n.InnerText ?? "";
                            if (string.IsNullOrWhiteSpace(txt) || txt.Length > 160 || string.IsNullOrEmpty(p)) continue;
                            string[] parts = p.Split(',');
                            double t;
                            if (!double.TryParse(parts[0], NumberStyles.Float, CultureInfo.InvariantCulture, out t)) continue;
                            if (t < 0 || double.IsNaN(t) || double.IsInfinity(t)) continue;
                            int mode = 1;
                            long color = 16777215;
                            if (parts.Length > 1) int.TryParse(parts[1], out mode);
                            if (parts.Length > 2) long.TryParse(parts[2], out color);
                            if (mode < 0 || mode > 9) mode = 1;
                            list.Add(new object[] { Math.Round(t, 2), mode, color, txt });
                        }
                        catch { }
                    }
                }
            }
            catch (Exception ex) { Storage.Log("ParseDanmakuXml err: " + ex.Message); }
            return list;
        }

        // ---------------- Controls ----------------
        private void TogglePause()
        {
            if (!_mpvReady) return;
            string p = MpvApi.Get(_mpv, "pause");
            MpvApi.Set(_mpv, "pause", p == "yes" ? "no" : "yes");
            PushStateNow();
        }

        // r49 R1 E-01: background-thread mpv access helpers — bounded-wait gate + closing check, so
        // mpv_terminate_destroy (OnFormClosing) can never land under an in-flight native call.
        internal string MpvGetBg(IntPtr h, string prop)
        {
            if (_closing) return "";
            if (!System.Threading.Monitor.TryEnter(_mpvGate, 250)) return "";
            try { if (_closing || _mpv == IntPtr.Zero || h != _mpv) return ""; return MpvApi.Get(h, prop); }
            finally { System.Threading.Monitor.Exit(_mpvGate); }
        }
        internal double MpvGetDoubleBg(IntPtr h, string prop)
        {
            if (_closing) return 0;
            if (!System.Threading.Monitor.TryEnter(_mpvGate, 250)) return 0;
            try { if (_closing || _mpv == IntPtr.Zero || h != _mpv) return 0; return MpvApi.GetDoubleFast(h, prop); }
            finally { System.Threading.Monitor.Exit(_mpvGate); }
        }
        internal int MpvCmdBg(IntPtr h, params string[] args)
        {
            if (_closing) return -1;
            if (!System.Threading.Monitor.TryEnter(_mpvGate, 250)) return -1;
            try { if (_closing || _mpv == IntPtr.Zero || h != _mpv) return -1; return MpvApi.Cmd(h, args); }
            finally { System.Threading.Monitor.Exit(_mpvGate); }
        }

        // r49 R1 A-01: single gated advance for every EOF/片尾 path (AutoNext branch, natural-EOF fallback,
        // manual-marked skip-outro). LoadEpisodeAsync resets the per-episode EOF flags synchronously before the
        // old file is replaced, so the EOF paths could re-fire every 120ms tick (up to 8 resolves/sec). The guard
        // clears on the new episode's first frame. Natural-advance semantics (approved r38/批次2) unchanged.
        // r59 播放反馈：当前线路的账本键（与画质缓存同键口径：站点|线路|集摘要）。
        private string FbKey()
        {
            var c = _candidate;
            if (c == null || c.Lines == null || _curLineIdx < 0 || _curLineIdx >= c.Lines.Count) return "";
            var ln = c.Lines[_curLineIdx];
            return ln != null ? (ln.ProbeKey ?? "") : "";
        }

        // r59 播放反馈：换线/换集/退出播放器时给上一播放段收尾记账——按已看时长分档
        // （≥5min=longWatch 中性偏正，否则 shortWatch 轻负）；已记完播或没出过画面则不记。
        private void FbCloseSegment()
        {
            try
            {
                if (_fbEofDone || !_gotFrame || _fbStartUtc == DateTime.MinValue) return;
                string k = FbKey();
                if (k.Length == 0) return;
                double watchedMin = (DateTime.UtcNow - _fbStartUtc).TotalMinutes;
                PlayFeedback.Record(k, watchedMin >= 5.0 ? PlayFeedback.KindLongWatch : PlayFeedback.KindShortWatch, 0);
            }
            catch { }
        }

        private void TryAdvanceEpisode(string reason)
        {
            if (_advanceInProgress || _resolving || _closing || _cur == null) return;
            if (_cur.IsMovie || _cur.EpIndex + 1 >= _cur.EpCount) return;
            if (MpvApi.GetBoolFast(_mpv, "seeking")) return;
            _advanceInProgress = true;
            try { SaveProgress(true); } catch { }
            Storage.Log("State: ended->advance seq=" + _loadSeq + " reason=" + reason + " nextEp=" + (_cur.EpIndex + 2) + "/" + _cur.EpCount);
            StepEpisode(1);
        }

        private void StepEpisode(int delta)
        {
            if (_cur == null || _cur.IsMovie) return;
            int ni = _cur.EpIndex + delta;
            if (ni < 0 || ni >= _cur.EpCount) return;
            _triedLineEp.Clear();
            // r38 P0: consume the pre-resolved next-episode task when it matches this line+episode.
            Task<PlayInfo> pre = (delta == 1 && _preNextTask != null && _preNextEp == ni && _preNextLine == _curLineIdx) ? _preNextTask : null;
            _preNextTask = null;
            _ = LoadEpisodeAsync(_curLineIdx, ni, 0, false, pre);
        }

        private void SeekAbs(double sec)
        {
            if (!_mpvReady) return;
            sec = Math.Max(0, sec);
            // r49 R1 A-04: user seek takes over — consume any pending auto-resume seek; while resolving, park the
            // intent and apply it to the new file after loadfile instead of seeking the dying old stream.
            _pendingSeek = 0;
            _seekIssued = true;
            if (_resolving)
            {
                _userSeekAfterLoad = sec;
                Storage.Log("Seek: deferred(resolving) target=" + sec.ToString("0.###", CultureInfo.InvariantCulture));
                PushStateNow();
                return;
            }
            // r49 R1 A-03: async dispatch — mpv seek on a remote stream can block the UI thread for seconds.
            int rc = MpvApi.CmdAsync(_mpv, ++_asyncCmdSeq, "seek", sec.ToString("0.###", CultureInfo.InvariantCulture), "absolute+exact");
            Storage.Log("Seek: target=" + sec.ToString("0.###", CultureInfo.InvariantCulture) + " rc=" + rc);
            _lastMove = DateTime.UtcNow;
            _lastPosAdvanceUtc = DateTime.UtcNow;
            PushStateNow();
        }

        private void ToggleFullscreen()
        {
            if (_closing) return;
            if (!_fullScreen)
            {
                _normalBounds = Bounds;
                _normalWinState = WindowState;
                WindowState = FormWindowState.Normal;
                Bounds = Screen.FromControl(this).Bounds;
                _fullScreen = true;
                SetRoundedCorners(false);
            }
            else
            {
                _fullScreen = false;
                WindowState = FormWindowState.Normal;
                Bounds = _normalBounds.Width >= 400 ? _normalBounds : new Rectangle(100, 60, 1280, 780);
                SetRoundedCorners(true);
            }
            ShowBarsTemporarily();
            _uiWeb.BringToFront();
            PushStateNow();
        }

        private void ToggleMaxRestore()
        {
            if (_fullScreen)
            {
                ToggleFullscreen();
                return;
            }
            WindowState = WindowState == FormWindowState.Maximized ? FormWindowState.Normal : FormWindowState.Maximized;
            SetRoundedCorners(WindowState != FormWindowState.Maximized);
            ShowBarsTemporarily();
            PushStateNow();
        }

        private void ApplyRatioInternal(string mode)
        {
            if (!_mpvReady || _mpv == IntPtr.Zero) return;
            mode = (mode ?? "orig").Trim();
            MpvApi.Set(_mpv, "panscan", mode == "fill" ? "1.0" : "0");
            string aspect = "-1";
            if (mode == "16:9") aspect = (16.0 / 9.0).ToString("0.######", CultureInfo.InvariantCulture);
            else if (mode == "4:3") aspect = (4.0 / 3.0).ToString("0.######", CultureInfo.InvariantCulture);
            else if (mode == "21:9") aspect = (21.0 / 9.0).ToString("0.######", CultureInfo.InvariantCulture);
            MpvApi.Set(_mpv, "video-aspect-override", aspect);
        }

        private void ToggleMute()
        {
            if (!_mpvReady) return;
            double vol = MpvApi.GetDouble(_mpv, "volume");
            if (vol > 0.5)
            {
                _lastNonZeroVol = vol;
                MpvApi.Set(_mpv, "volume", "0");
            }
            else
            {
                double back = _lastNonZeroVol > 0 ? _lastNonZeroVol : Math.Max(20, Storage.Settings.Volume);
                MpvApi.Set(_mpv, "volume", back.ToString("0.#", CultureInfo.InvariantCulture));
            }
            PushStateNow();
        }

        // Only Simplified Chinese and English tracks are kept for display/pairing (Traditional Chinese & other languages filtered out).
        private static List<SubTrackInfo> SortSubtitleTracks(List<SubTrackInfo> list)
        {
            return SubLangRules.FilterAndSort(list, x => x.Lang, x => x.Label, x => x.Title);
        }

        private static bool IsSubActiveId(string s) => !string.IsNullOrEmpty(s) && s != "no" && s != "0";

        private static bool IsEnglishTrack(SubTrackInfo t)
        {
            return t != null && SubLangRules.IsEnglish(t.Lang, t.Label, t.Title);
        }

        private static bool IsChineseTrack(SubTrackInfo t)
        {
            return t != null && SubLangRules.IsSimplifiedChinese(t.Lang, t.Label, t.Title);
        }

        // If mpv (or sub-add "auto") auto-selected a track we filtered out (e.g. Traditional Chinese / Japanese),
        // steer it to the first Simplified Chinese (or English) track so the popup never hides the currently playing track.
        private void EnsurePreferredSubSelected()
        {
            try
            {
                if (!_mpvReady || _closing || _userClosedSub || _userPickedSub || _subsCache.Count == 0) return;
                string sid = MpvApi.Get(_mpv, "sid") ?? "no";
                if (!IsSubActiveId(sid)) return;
                if (_subsCache.Any(t => t.Id.ToString(CultureInfo.InvariantCulture) == sid)) return;
                var best = _subsCache.FirstOrDefault(t => IsChineseTrack(t)) ?? _subsCache[0];
                MpvApi.Set(_mpv, "sid", best.Id.ToString(CultureInfo.InvariantCulture));
                LogSubStateNow("auto-pick supported zh/en track");
            }
            catch { }
        }

        private void FindLangPair(out string engId, out string zhId)
        {
            engId = null; zhId = null;
            try
            {
                var list = _subsCache.ToList();
                var eng = list.FirstOrDefault(IsEnglishTrack);
                if (eng != null) engId = eng.Id.ToString(CultureInfo.InvariantCulture);
                var zh = list.FirstOrDefault(s => IsChineseTrack(s) && (eng == null || s.Id != eng.Id));
                if (zh != null) zhId = zh.Id.ToString(CultureInfo.InvariantCulture);
            }
            catch { }
        }

        private bool IsTrackChineseId(string id)
        {
            if (string.IsNullOrEmpty(id)) return false;
            var list = _subsCache.ToList();
            for (int i = 0; i < list.Count; i++)
                if (list[i] != null && list[i].Id.ToString(CultureInfo.InvariantCulture) == id) return IsChineseTrack(list[i]);
            return false;
        }

        private static int CountSubLines(string text)
        {
            if (string.IsNullOrEmpty(text)) return 0;
            int n = 1;
            for (int i = 0; i < text.Length; i++) if (text[i] == '\n') n++;
            return n;
        }

        // 双语布局入口：两条都开时按当前行数动态算位置；单条/关闭时恢复 mpv 默认位置（100）。
        private void ApplySubLayoutInternal()
        {
            if (!_mpvReady || _closing || _mpv == IntPtr.Zero) return;
            try
            {
                string fs = _subFontSize.ToString("0.##", CultureInfo.InvariantCulture);
                MpvApi.Set(_mpv, "sub-font-size", fs);
                try { MpvApi.Set(_mpv, "secondary-sub-font-size", fs); } catch { }
                string sid = MpvApi.Get(_mpv, "sid");
                string sec = MpvApi.Get(_mpv, "secondary-sid");
                bool mainOn = IsSubActiveId(sid);
                bool secOn = IsSubActiveId(sec);
                if (mainOn && secOn)
                {
                    _bilingualLayoutOn = true;
                    UpdateBilingualSubPositions(true);
                }
                else
                {
                    _bilingualLayoutOn = false;
                    _subLayoutKey = "";
                    string bp = _subBotAnchorPct.ToString("0.##", CultureInfo.InvariantCulture);
                    MpvApi.Set(_mpv, "sub-pos", bp);
                    MpvApi.Set(_mpv, "secondary-sub-pos", bp);
                }
            }
            catch { }
        }

        // 按两条字幕当前行数（mpv 的 sub-text / secondary-sub-text 里的换行数）算上下位置，字幕文字变化时由计时器调用：
        // - 默认「上英下中」：下轨锚点固定 89%，上轨锚点 = 89 - (下行数-1)×6.1% - 字形高 2.6% - 空隙 3.0%，多行自动让位不重叠；
        // - 「下英上中」（_subZhTop）：中文那条锚点 = 顶栏下方 + 字形底偏移 5.0% + (行数-1)×6.1% + 字形高 2.6%（块顶部贴住顶栏下沿），另一条留在 89%。
        private void UpdateBilingualSubPositions(bool force = false)
        {
            if (!_mpvReady || _closing || _mpv == IntPtr.Zero) return;
            try
            {
                string sid = MpvApi.Get(_mpv, "sid");
                string sec = MpvApi.Get(_mpv, "secondary-sid");
                if (!IsSubActiveId(sid) || !IsSubActiveId(sec)) { _bilingualLayoutOn = false; _subLayoutKey = ""; return; }
                _bilingualLayoutOn = true;

                int mainLines = CountSubLines(MpvApi.Get(_mpv, "sub-text"));
                int secLines = CountSubLines(MpvApi.Get(_mpv, "secondary-sub-text"));
                if (mainLines > 0) _lastMainSubLines = mainLines;
                if (secLines > 0) _lastSecSubLines = secLines;
                int ml = _lastMainSubLines > 0 ? _lastMainSubLines : 1;
                int sl = _lastSecSubLines > 0 ? _lastSecSubLines : 1;

                double mainPos, secPos;
                bool mainZh = IsTrackChineseId(sid);
                SubLangRules.ComputeSubLayout(true, _subZhTop, mainZh, ml, sl, _subFontSize, _subTopOffsetPct, _subBotAnchorPct, out mainPos, out secPos);

                string mStr = mainPos.ToString("0.##", CultureInfo.InvariantCulture);
                string sStr = secPos.ToString("0.##", CultureInfo.InvariantCulture);
                string key = mStr + "|" + sStr + "|" + _subFontSize.ToString("0.##", CultureInfo.InvariantCulture) + "|" + (_subZhTop ? "1" : "0");
                if (!force && key == _subLayoutKey) return;
                _subLayoutKey = key;
                MpvApi.Set(_mpv, "sub-pos", mStr);
                MpvApi.Set(_mpv, "secondary-sub-pos", sStr);
            }
            catch { }
        }

        private void LogSubStateNow(string tag)
        {
            try
            {
                if (!_mpvReady || _mpv == IntPtr.Zero) return;
                Storage.Log("SubState [" + tag + "]: sid=" + MpvApi.Get(_mpv, "sid") + " secondary-sid=" + MpvApi.Get(_mpv, "secondary-sid"));
            }
            catch { }
        }

        private void CancelMtJob()
        {
            try { _mtCts?.Cancel(); } catch { }
        }

        private void StartMtTranslateAsync(string reqId)
        {
            if (_closing || !_mpvReady || _mpv == IntPtr.Zero) return;
            if (_mtRunning)
            {
                PostToUi(new { type = "hud", text = "英文机翻正在进行中，请稍候…", ms = 2000 });
                return;
            }

            SubTrackInfo track = null;
            if (!string.IsNullOrEmpty(reqId) && reqId != "auto")
                track = _subsCache.FirstOrDefault(x => x.Id.ToString(CultureInfo.InvariantCulture) == reqId);
            if (track == null)
            {
                string engId, zhId;
                FindLangPair(out engId, out zhId);
                if (engId != null) track = _subsCache.FirstOrDefault(x => x.Id.ToString(CultureInfo.InvariantCulture) == engId);
            }
            if (track == null)
            {
                PostToUi(new { type = "mtProgress", status = "error", text = "当前片源未识别到英文字幕轨" });
                PostToUi(new { type = "hud", text = "当前片源没有识别到英文字幕轨，无法机翻", ms = 3600 });
                return;
            }
            if ((track.Label ?? "").Contains("[机翻中文]"))
            {
                PostToUi(new { type = "hud", text = "这条已经是机翻中文字幕了", ms = 1800 });
                return;
            }
            if (!IsEnglishTrack(track))
            {
                string msg = "所选字幕「" + track.Label + "」未识别为英文轨，未启动机翻";
                PostToUi(new { type = "mtProgress", status = "error", text = msg });
                PostToUi(new { type = "hud", text = msg, ms = 3800 });
                return;
            }

            var prevCts = _mtCts;
            var cts = new CancellationTokenSource();
            _mtCts = cts;
            _mtRunning = true;
            try { prevCts?.Dispose(); } catch { }

            IntPtr mpvSnap = _mpv;
            int myLoadSeq = _loadSeq;
            int targetId = track.Id;
            string trackLabel = track.Label ?? "";
            string trackTitle = track.Title ?? "";
            string trackLang = track.Lang ?? "";
            string cachedExtFile = track.ExternalFile ?? "";
            var beforeIds = new HashSet<int>(_subsCache.Select(x => x.Id));
            var subHeaders = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            if (_cur != null && _cur.Headers != null)
            {
                foreach (var kv in _cur.Headers)
                    if (!kv.Key.Equals("Host", StringComparison.OrdinalIgnoreCase)) subHeaders[kv.Key] = kv.Value;
            }
            string mediaUrl = _cur != null ? (_cur.Url ?? "") : "";
            var subItems = new List<string>();
            if (_cur != null && _cur.Subtitles != null)
                foreach (var su in _cur.Subtitles) if (!string.IsNullOrEmpty(su.Url)) subItems.Add(su.Url);

            int extOrdinal = -1;
            var extTracks = _subsCache.Where(x => x.External).ToList();
            int idxInExt = extTracks.FindIndex(x => x.Id == targetId);
            if (idxInExt >= 0 && idxInExt < subItems.Count) extOrdinal = idxInExt;

            PostToUi(new { type = "mtProgress", status = "running", done = 0, total = 0, text = "正在提取英文字幕…" });
            Storage.Log("MT subtitle start: trackId=" + targetId + " label=" + trackLabel + " extFile=" + cachedExtFile);

            _ = Task.Run(async () =>
            {
                try
                {
                    CancellationToken ct = cts.Token;
                    ct.ThrowIfCancellationRequested();

                    // 1) Refresh external-filename directly from track-list on background thread
                    string extFile = cachedExtFile;
                    try
                    {
                        string tl = MpvGetBg(mpvSnap, "track-list");
                        using var tdoc = JsonDocument.Parse(string.IsNullOrEmpty(tl) ? "[]" : tl);
                        if (tdoc.RootElement.ValueKind == JsonValueKind.Array)
                        {
                            foreach (var el in tdoc.RootElement.EnumerateArray())
                            {
                                string ty = el.TryGetProperty("type", out var tp) ? tp.ToString() : "";
                                if (ty != "sub") continue;
                                int id = el.TryGetProperty("id", out var idp) ? idp.GetInt32() : -1;
                                if (id != targetId) continue;
                                if (el.TryGetProperty("external-filename", out var efp)) extFile = efp.ToString();
                                break;
                            }
                        }
                    }
                    catch { }

                    var urlCands = new List<string>();
                    if (!string.IsNullOrWhiteSpace(extFile) && (extFile.StartsWith("http://", StringComparison.OrdinalIgnoreCase) || extFile.StartsWith("https://", StringComparison.OrdinalIgnoreCase) || File.Exists(extFile)))
                        urlCands.Add(extFile);
                    if (extOrdinal >= 0 && !urlCands.Contains(subItems[extOrdinal])) urlCands.Add(subItems[extOrdinal]);

                    List<SubtitleCue> cues = null;
                    foreach (string u in urlCands)
                    {
                        ct.ThrowIfCancellationRequested();
                        try
                        {
                            string raw = await SubtitleTranslator.DownloadTextAsync(u, subHeaders, ct).ConfigureAwait(false);
                            var parsed = SubtitleTranslator.ParseCues(raw);
                            if (parsed != null && parsed.Count > 0) { cues = parsed; break; }
                        }
                        catch (OperationCanceledException) { throw; }
                        catch (Exception fex) { Storage.Log("MT subtitle download candidate failed: " + fex.Message); }
                    }
                    if (cues == null || cues.Count == 0)
                    {
                        try { cues = await SubtitleTranslator.TryExtractHlsCuesAsync(mediaUrl, trackLang, trackTitle, subHeaders, ct).ConfigureAwait(false); }
                        catch (OperationCanceledException) { throw; }
                        catch (Exception hex) { Storage.Log("MT HLS sub extract err: " + hex.Message); }
                    }
                    if (cues == null || cues.Count == 0)
                        throw new Exception("该字幕轨是内嵌流字幕或没有独立字幕文本，暂时只支持外挂字幕轨的机翻");

                    string hash = SubtitleTranslator.ComputeContentHash(cues);
                    string mtDir = Path.Combine(Storage.DataDir, "cache", "mtsub");
                    Directory.CreateDirectory(mtDir);
                    string vttPath = Path.Combine(mtDir, "zh_" + hash.Substring(0, 32) + ".vtt");
                    string[] translated;
                    bool fromCache = File.Exists(vttPath) && new FileInfo(vttPath).Length > 20;

                    if (fromCache)
                    {
                        Storage.Log("MT subtitle cache hit: " + vttPath);
                        PostToUi(new { type = "mtProgress", status = "running", done = cues.Count, total = cues.Count, text = "读取本地机翻缓存…" });
                    }
                    else
                    {
                        translated = await SubtitleTranslator.TranslateCuesAsync(cues, (done, tot) =>
                        {
                            if (!ct.IsCancellationRequested)
                                PostToUi(new { type = "mtProgress", status = "running", done = done, total = tot, text = "机翻中 " + done + "/" + tot });
                            return Task.CompletedTask;
                        }, ct).ConfigureAwait(false);

                        var outCues = new List<SubtitleCue>(cues.Count);
                        for (int i = 0; i < cues.Count; i++)
                            { string tr = i < translated.Length ? translated[i] : null; outCues.Add(new SubtitleCue { Start = cues[i].Start, End = cues[i].End, Text = string.IsNullOrWhiteSpace(tr) ? cues[i].Text : tr }); }
                        ct.ThrowIfCancellationRequested();
                        string tmpPath = vttPath + ".tmp";
                        await File.WriteAllTextAsync(tmpPath, SubtitleTranslator.FormatVtt(outCues), new System.Text.UTF8Encoding(false), ct).ConfigureAwait(false);
                        File.Move(tmpPath, vttPath, true);
                        Storage.Log("MT subtitle vtt saved: " + vttPath + " cues=" + outCues.Count);
                    }

                    // 2) Attach generated VTT to mpv off UI thread and locate its new track id
                    ct.ThrowIfCancellationRequested();
                    MpvCmdBg(mpvSnap, "sub-add", vttPath, "auto", "[机翻中文]");
                    int newZhId = -1;
                    for (int poll = 0; poll < 12; poll++)
                    {
                        ct.ThrowIfCancellationRequested();
                        try
                        {
                            string tl = MpvGetBg(mpvSnap, "track-list");
                            using var tdoc = JsonDocument.Parse(string.IsNullOrEmpty(tl) ? "[]" : tl);
                            if (tdoc.RootElement.ValueKind == JsonValueKind.Array)
                            {
                                foreach (var el in tdoc.RootElement.EnumerateArray())
                                {
                                    string ty = el.TryGetProperty("type", out var tp) ? tp.ToString() : "";
                                    if (ty != "sub") continue;
                                    int id = el.TryGetProperty("id", out var idp) ? idp.GetInt32() : -1;
                                    string ef = el.TryGetProperty("external-filename", out var efp) ? efp.ToString() : "";
                                    string ti = el.TryGetProperty("title", out var tip) ? tip.ToString() : "";
                                    bool pathMatch = !string.IsNullOrEmpty(ef) && string.Equals(ef.Replace('/', '\\'), vttPath.Replace('/', '\\'), StringComparison.OrdinalIgnoreCase);
                                    bool newMtTag = id > 0 && !beforeIds.Contains(id) && ti.Contains("机翻中文");
                                    if (pathMatch || newMtTag) { newZhId = id; break; }
                                }
                            }
                        }
                        catch { }
                        if (newZhId > 0) break;
                        await Task.Delay(250, ct).ConfigureAwait(false);
                    }

                    try
                    {
                        BeginInvoke(new Action(() =>
                        {
                            try
                            {
                                if (_closing || IsDisposed || !_mpvReady || mpvSnap != _mpv || _loadSeq != myLoadSeq)
                                {
                                    PostToUi(new { type = "mtProgress", status = "cancelled", text = "" });
                                    return;
                                }
                                MpvApi.Set(_mpv, "sid", targetId.ToString(CultureInfo.InvariantCulture));
                                if (newZhId > 0) MpvApi.Set(_mpv, "secondary-sid", newZhId.ToString(CultureInfo.InvariantCulture));
                                _userClosedSub = false;
                                ApplySubLayoutInternal();
                                _nextTrackAt = DateTime.MinValue;
                                _nextSidAt = DateTime.MinValue;
                                RefreshTracksIfNeeded();
                                LogSubStateNow("mt-attach done (newZhId=" + newZhId + ")");
                                PushStateNow();
                                PostToUi(new { type = "mtProgress", status = "done", text = "机翻完成，已开启双语字幕" });
                                PostToUi(new { type = "hud", text = fromCache ? "已加载缓存中文，开启双语字幕" : ("机翻完成：" + (_subZhTop ? "中文在顶部 · 英文在下面" : "上面英文 · 下面中文")), ms = 3600 });
                            }
                            catch (Exception iex) { Storage.Log("MT attach ui err: " + iex.Message); }
                        }));
                    }
                    catch { }
                }
                catch (OperationCanceledException)
                {
                    PostToUi(new { type = "mtProgress", status = "cancelled", text = "" });
                    Storage.Log("MT subtitle cancelled.");
                }
                catch (Exception ex)
                {
                    Storage.Log("MT subtitle err: " + ex.Message);
                    PostToUi(new { type = "mtProgress", status = "error", text = ex.Message });
                    PostToUi(new { type = "hud", text = "机翻失败：" + ex.Message, ms = 5200 });
                }
                finally
                {
                    try { BeginInvoke(new Action(() => { _mtRunning = false; })); } catch { _mtRunning = false; }
                }
            });
        }

        private void RefreshTracksIfNeeded()
        {
            if (!_mpvReady || _closing) return;
            if (DateTime.UtcNow < _nextTrackAt || _trackFetchRunning) return;
            _nextTrackAt = DateTime.UtcNow.AddSeconds(2.5);
            IntPtr mpvSnap = _mpv;
            if (mpvSnap == IntPtr.Zero) return;
            // track-list acquires mpv's internal demuxer lock; run it off the UI thread so a stalled network
            // demuxer never freezes the window's message loop.
            _trackFetchRunning = true;
            Task.Run(() =>
            {
                var subs = new List<SubTrackInfo>();
                var audioList = new List<object>();
                int curAid = 0;
                try
                {
                    string tl = MpvGetBg(mpvSnap, "track-list");
                    using var doc = JsonDocument.Parse(string.IsNullOrEmpty(tl) ? "[]" : tl);
                    if (doc.RootElement.ValueKind == JsonValueKind.Array)
                    {
                        foreach (var t in doc.RootElement.EnumerateArray())
                        {
                            string ty = t.TryGetProperty("type", out var tp) ? tp.ToString() : "";
                            if (ty == "audio")
                            {
                                // r38 P0: audio track entries for the audio switcher panel.
                                int aid = t.TryGetProperty("id", out var aidP) ? aidP.GetInt32() : 0;
                                string atitle = t.TryGetProperty("title", out var atp) ? atp.ToString() : "";
                                string alang = t.TryGetProperty("lang", out var alp) ? alp.ToString() : "";
                                bool asel = t.TryGetProperty("selected", out var asp) && asp.ValueKind == JsonValueKind.True;
                                string alabel = (alang.Length > 0 ? "[" + alang + "] " : "") + (atitle.Length > 0 ? atitle : "音轨 " + aid);
                                audioList.Add(new { id = aid, label = alabel, on = asel });
                                if (asel) curAid = aid;
                                continue;
                            }
                            if (ty != "sub") continue;
                            int id = t.TryGetProperty("id", out var idp) ? idp.GetInt32() : 0;
                            string title = t.TryGetProperty("title", out var ttp) ? ttp.ToString() : "";
                            string lang = t.TryGetProperty("lang", out var lg) ? lg.ToString() : "";
                            string extFile = t.TryGetProperty("external-filename", out var efp) ? efp.ToString() : "";
                            bool isExt = t.TryGetProperty("external", out var ep) && ep.ValueKind == JsonValueKind.True;
                            string label = (lang.Length > 0 ? "[" + lang + "] " : "") + (title.Length > 0 ? title : ("字幕轨 " + id));
                            subs.Add(new SubTrackInfo { Id = id, Label = label, Title = title, Lang = lang, ExternalFile = extFile, External = isExt });
                        }
                    }
                }
                catch { }
                try
                {
                    if (InvokeRequired)
                    {
                        BeginInvoke(new Action(() =>
                        {
                            _trackFetchRunning = false;
                            if (_closing || IsDisposed || !_mpvReady || mpvSnap != _mpv) return;
                            _subsCache = SortSubtitleTracks(subs);
                            _subsSigCache = string.Join(",", _subsCache.Select(t => t.Id));
                            EnsurePreferredSubSelected();
                            _audioCache = audioList; _curAid = curAid;
                        }));
                    }
                    else
                    {
                        _trackFetchRunning = false;
                        if (!_closing && _mpvReady && mpvSnap == _mpv)
                        {
                            _audioCache = audioList; _curAid = curAid;
                            _subsCache = SortSubtitleTracks(subs);
                            _subsSigCache = string.Join(",", _subsCache.Select(t => t.Id));
                            EnsurePreferredSubSelected();
                        }
                    }
                }
                catch { _trackFetchRunning = false; }
            });
        }

        // ---------------- Web -> C# messages ----------------
        private static double JD(JsonElement e, string name, double def = 0)
        {
            if (e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var p))
            {
                if (p.ValueKind == JsonValueKind.Number && p.TryGetDouble(out double d)) return d;
                double d2; if (double.TryParse(p.ToString(), out d2)) return d2;
            }
            return def;
        }

        private static string JS(JsonElement e, string name)
        {
            if (e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var p))
                return p.ValueKind == JsonValueKind.String ? (p.GetString() ?? "") : p.ToString();
            return "";
        }

        private void OnUiMessage(string rawJson)
        {
            if (string.IsNullOrEmpty(rawJson) || _closing) return;
            using var doc = JsonDocument.Parse(rawJson);
            var root = doc.RootElement;
            string act = JS(root, "act");

            switch (act)
            {
                case "ready":
                    _uiReady = true;
                    PostToUi(new { type = "lines", lines = _linesCache });
                    PushStateNow();
                    if (!string.IsNullOrEmpty(_rawDmJsonCache)) PostRawJsonToUi(_rawDmJsonCache);
                    break;
                case "closeWin":
                    Close();
                    break;
                case "goHome":
                    GoHomeOnClose = true;
                    Close();
                    break;
                case "minimize":
                    WindowState = FormWindowState.Minimized;
                    break;
                case "maxRestore":
                    ToggleMaxRestore();
                    break;
                case "toggleFs":
                    ToggleFullscreen();
                    break;
                case "togglePin":
                    TopMost = !TopMost;
                    PushStateNow();
                    break;
                case "togglePause":
                    TogglePause();
                    break;
                case "prevEp":
                    StepEpisode(-1);
                    break;
                case "nextEp":
                    StepEpisode(1);
                    break;
                case "seekAbs":
                    SeekAbs(JD(root, "sec", 0));
                    break;
                case "seekRel":
                    if (_mpvReady)
                    {
                        double relDelta = JD(root, "d", 0);
                        _pendingSeek = 0; _seekIssued = true; // r49 R1 A-04 user takeover
                        int relRc = MpvApi.CmdAsync(_mpv, ++_asyncCmdSeq, "seek", relDelta.ToString("0.###", CultureInfo.InvariantCulture), "relative");
                        Storage.Log("Seek: rel=" + relDelta.ToString("0.###") + " rc=" + relRc);
                    }
                    _lastPosAdvanceUtc = DateTime.UtcNow;
                    PushStateNow();
                    break;
                case "wheelVol":
                    if (_mpvReady) MpvApi.Cmd(_mpv, "add", "volume", JD(root, "d", 5).ToString("0.#", CultureInfo.InvariantCulture));
                    break;
                case "addBri":
                    if (_mpvReady) MpvApi.Cmd(_mpv, "add", "brightness", JD(root, "d", 5).ToString("0.#", CultureInfo.InvariantCulture));
                    break;
                case "setVol":
                    if (_mpvReady) MpvApi.Set(_mpv, "volume", Math.Max(0, Math.Min(130, JD(root, "v", 80))).ToString("0.#", CultureInfo.InvariantCulture));
                    break;
                case "setAudioTrack":
                    if (_mpvReady)
                    {
                        int aidSel = (int)JD(root, "id", 0);
                        if (aidSel > 0) MpvApi.Cmd(_mpv, "set", "aid", aidSel.ToString(CultureInfo.InvariantCulture));
                        _nextTrackAt = DateTime.MinValue; // refresh track cache promptly so the panel marks the new track
                    }
                    PushStateNow();
                    break;
                case "addAudioDelay":
                    if (_mpvReady) MpvApi.Cmd(_mpv, "add", "audio-delay", JD(root, "d", 0).ToString("0.###", CultureInfo.InvariantCulture));
                    PushStateNow();
                    break;
                case "addSubDelay":
                    if (_mpvReady) MpvApi.Cmd(_mpv, "add", "sub-delay", JD(root, "d", 0).ToString("0.###", CultureInfo.InvariantCulture));
                    PushStateNow();
                    break;
                case "screenshot":
                    if (_mpvReady)
                    {
                        try
                        {
                            string dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyPictures), "猫影截图");
                            try { Directory.CreateDirectory(dir); } catch { }
                            string file = Path.Combine(dir, "猫影_" + DateTime.Now.ToString("yyyyMMdd_HHmmss", CultureInfo.InvariantCulture) + ".png");
                            MpvApi.Cmd(_mpv, "screenshot-to-file", file, "subtitles");
                            ShowHud("截图已保存", 1600);
                        }
                        catch { ShowHud("截图失败", 1600); }
                    }
                    break;
                case "toggleAutoNext":
                    Storage.Settings.AutoNext = !Storage.Settings.AutoNext;
                    Storage.SaveSettings();
                    PushStateNow();
                    break;
                case "togglePreloadNext":
                    Storage.Settings.PreloadNext = !Storage.Settings.PreloadNext;
                    Storage.SaveSettings();
                    PushStateNow();
                    break;
                case "toggleMute":
                    ToggleMute();
                    break;
                case "setSpeed":
                    if (_mpvReady)
                    {
                        double sp = JD(root, "v", 1.0);
                        if (double.IsNaN(sp) || double.IsInfinity(sp) || sp < 0.25 || sp > 3.0) sp = 1.0;
                        MpvApi.Set(_mpv, "speed", sp.ToString("0.##", CultureInfo.InvariantCulture));
                    }
                    PushStateNow();
                    break;
                case "setRatio":
                    string rmode = JS(root, "mode");
                    Storage.Settings.VideoRatio = rmode;
                    Storage.SaveSettings();
                    ApplyRatioInternal(rmode);
                    PushStateNow();
                    break;
                case "setDanmaku":
                    bool dmOn = root.TryGetProperty("on", out var don) && don.ValueKind == JsonValueKind.True;
                    Storage.Settings.DanmakuOn = dmOn;
                    Storage.SaveSettings();
                    break;
                case "getDmCfg":
                    PushDmCfgToUi();
                    break;
                case "setDmCfg":
                    if (root.TryGetProperty("areaPct", out var aPe) && aPe.ValueKind == JsonValueKind.Number) Storage.Settings.DmAreaPct = Math.Max(5, Math.Min(100, aPe.GetInt32()));
                    if (root.TryGetProperty("opacityPct", out var oPe) && oPe.ValueKind == JsonValueKind.Number) Storage.Settings.DmOpacityPct = Math.Max(20, Math.Min(100, oPe.GetInt32()));
                    if (root.TryGetProperty("speedMul", out var sMe) && sMe.ValueKind == JsonValueKind.Number) Storage.Settings.DmSpeedMul = Math.Max(0.5, Math.Min(2.5, Math.Round(sMe.GetDouble(), 2)));
                    if (root.TryGetProperty("fontScalePct", out var fPe) && fPe.ValueKind == JsonValueKind.Number) Storage.Settings.DmFontScalePct = Math.Max(80, Math.Min(140, fPe.GetInt32()));
                    Storage.SaveSettings();
                    break;
                case "setSub":
                    if (_mpvReady)
                    {
                        string sid = JS(root, "id");
                        if (string.IsNullOrEmpty(sid)) sid = "no";
                        if (sid == "no")
                        {
                            MpvApi.Set(_mpv, "sid", "no");
                            MpvApi.Set(_mpv, "secondary-sid", "no");
                            _userClosedSub = true;
                            LogSubStateNow("setSub:no(both closed)");
                        }
                        else
                        {
                            _userClosedSub = false;
                            _userPickedSub = true;
                            // Clear secondary-sid BEFORE setting sid: mpv forbids sid == secondary-sid and rejects a
                            // duplicate sid (leaving old main track selected) if we switch sid to the current secondary track.
                            MpvApi.Set(_mpv, "secondary-sid", "no");
                            MpvApi.Set(_mpv, "sid", sid);
                            string secId = JS(root, "secId");
                            if (!string.IsNullOrEmpty(secId) && secId != "no" && secId != "0" && secId != sid)
                                MpvApi.Set(_mpv, "secondary-sid", secId);
                            LogSubStateNow("setSub:" + sid);
                        }
                        ApplySubLayoutInternal();
                    }
                    PushStateNow();
                    break;
                case "setSecSub":
                    if (_mpvReady)
                    {
                        string csid = JS(root, "id");
                        if (string.IsNullOrEmpty(csid)) csid = "no";
                        MpvApi.Set(_mpv, "secondary-sid", csid);
                        if (csid != "no" && csid != "0") _userClosedSub = false;
                        ApplySubLayoutInternal();
                        LogSubStateNow("setSecSub:" + csid);
                    }
                    PushStateNow();
                    break;
                case "setSubMode":
                    if (_mpvReady)
                    {
                        string mode = JS(root, "mode") ?? "";
                        if (mode == "off")
                        {
                            MpvApi.Set(_mpv, "sid", "no");
                            MpvApi.Set(_mpv, "secondary-sid", "no");
                            _userClosedSub = true;
                        }
                        else if (mode == "main")
                        {
                            _userClosedSub = false;
                            _userPickedSub = true;
                            string mid = JS(root, "mainId");
                            if (string.IsNullOrEmpty(mid) || mid == "no") mid = MpvApi.Get(_mpv, "sid");
                            if (string.IsNullOrEmpty(mid) || mid == "no" || mid == "0")
                                mid = _subsCache.Count > 0 ? _subsCache[0].Id.ToString(CultureInfo.InvariantCulture) : "no";
                            MpvApi.Set(_mpv, "secondary-sid", "no");
                            MpvApi.Set(_mpv, "sid", mid);
                        }
                        else if (mode == "bi")
                        {
                            _userClosedSub = false;
                            _userPickedSub = true;
                            if (root.TryGetProperty("zhTop", out var ztProp))
                            {
                                string zts = ztProp.ValueKind == JsonValueKind.True ? "true" : (ztProp.ValueKind == JsonValueKind.False ? "false" : ztProp.ToString());
                                _subZhTop = zts.Equals("true", StringComparison.OrdinalIgnoreCase) || zts == "1";
                                try { Storage.Settings.SubZhTop = _subZhTop; Storage.SaveSettings(); } catch { }
                            }
                            string mid = JS(root, "mainId");
                            string sid2 = JS(root, "secId");
                            if (string.IsNullOrEmpty(mid) || string.IsNullOrEmpty(sid2) || mid == "no" || sid2 == "no")
                            {
                                string engId, zhId;
                                FindLangPair(out engId, out zhId);
                                if (string.IsNullOrEmpty(mid) || mid == "no") mid = engId;
                                if (string.IsNullOrEmpty(sid2) || sid2 == "no") sid2 = zhId;
                            }
                            MpvApi.Set(_mpv, "secondary-sid", "no");
                            if (!string.IsNullOrEmpty(mid) && mid != "no") MpvApi.Set(_mpv, "sid", mid);
                            if (!string.IsNullOrEmpty(sid2) && sid2 != "no") MpvApi.Set(_mpv, "secondary-sid", sid2);
                        }
                        ApplySubLayoutInternal();
                        LogSubStateNow("setSubMode:" + mode);
                    }
                    PushStateNow();
                    break;
                case "setSubOrder":
                    {
                        // 双语排列：zhTop=true → 上面中文、下面英文（中文在画面顶部，英文在底部）；
                        // zhTop=false → 中英都在下面（英文在上行、中文在下行，都贴底部）。
                        string zt = JS(root, "zhTop");
                        _subZhTop = zt.Equals("true", StringComparison.OrdinalIgnoreCase) || zt == "1";
                        try { Storage.Settings.SubZhTop = _subZhTop; Storage.SaveSettings(); } catch { }
                        ApplySubLayoutInternal();
                        PushStateNow();
                    }
                    break;
                case "setSubStyle":
                    {
                        try
                        {
                            if (root.TryGetProperty("fontSize", out var fsEl) && fsEl.ValueKind == JsonValueKind.Number)
                                _subFontSize = Math.Max(18.0, Math.Min(48.0, fsEl.GetDouble()));
                            if (root.TryGetProperty("topPct", out var tpEl) && tpEl.ValueKind == JsonValueKind.Number)
                                _subTopOffsetPct = Math.Max(1.0, Math.Min(35.0, tpEl.GetDouble()));
                            if (root.TryGetProperty("botPct", out var bpEl) && bpEl.ValueKind == JsonValueKind.Number)
                                _subBotAnchorPct = Math.Max(55.0, Math.Min(99.0, bpEl.GetDouble()));
                            bool saveNow = root.TryGetProperty("save", out var svEl) && svEl.ValueKind == JsonValueKind.True;
                            Storage.Settings.SubFontSize = _subFontSize;
                            Storage.Settings.SubTopOffsetPct = _subTopOffsetPct;
                            Storage.Settings.SubBotAnchorPct = _subBotAnchorPct;
                            if (saveNow) Storage.SaveSettings();
                        }
                        catch { }
                        ApplySubLayoutInternal();
                        PushStateNow();
                    }
                    break;
                case "startMtSub":
                    StartMtTranslateAsync(JS(root, "id"));
                    break;
                case "cancelMtSub":
                    CancelMtJob();
                    break;
                case "playEp":
                    {
                        int lIdx = (int)JD(root, "lineIdx", _curLineIdx);
                        string lUid = JS(root, "lineUid");
                        if (!string.IsNullOrEmpty(lUid))
                        {
                            int byUid = _candidate.Lines.FindIndex(x => x != null && x.LineUid == lUid);
                            if (byUid >= 0) lIdx = byUid;
                        }
                        int eIdx = (int)JD(root, "epIndex", 0);
                        _triedLineEp.Clear();
                        _ = LoadEpisodeAsync(lIdx, eIdx, 0);
                        break;
                    }
                case "recordIntro":
                    if (_cur != null)
                    {
                        double nowT = _lastSec;
                        AppServices.SetSkip(_cur.RecordKey, nowT, _cur.SkipOutroSec);
                        _cur.SkipIntroSec = nowT;
                        _introSkippedThisEp = true;
                        ShowHud("已记片头节点：" + Fmt(nowT) + "，下次自动跳过", 2200);
                        PushStateNow();
                    }
                    break;
                case "clearIntro":
                    if (_cur != null)
                    {
                        AppServices.SetSkip(_cur.RecordKey, 0, _cur.SkipOutroSec);
                        _cur.SkipIntroSec = 0;
                        PushStateNow();
                    }
                    break;
                case "recordOutro":
                    if (_cur != null)
                    {
                        double nowT = _lastSec;
                        AppServices.SetSkip(_cur.RecordKey, _cur.SkipIntroSec, nowT);
                        _cur.SkipOutroSec = nowT;
                        _outroSkippedThisEp = true;
                        ShowHud("已记片尾节点：" + Fmt(nowT), 2200);
                        PushStateNow();
                    }
                    break;
                case "clearOutro":
                    if (_cur != null)
                    {
                        AppServices.SetSkip(_cur.RecordKey, _cur.SkipIntroSec, 0);
                        _cur.SkipOutroSec = 0;
                        PushStateNow();
                    }
                    break;
                case "toggleAutoSkip":
                    Storage.Settings.AutoSkip = !Storage.Settings.AutoSkip;
                    Storage.SaveSettings();
                    if (_cur != null) _cur.AutoSkip = Storage.Settings.AutoSkip;
                    PushStateNow();
                    break;
                case "jumpIntro":
                    if (_cur != null && _cur.SkipIntroSec > 0) { SeekAbs(_cur.SkipIntroSec); CloseActivePopup(); }
                    else if (_cur != null && _cur.DefaultSkipIn > 0) { SeekAbs(_cur.DefaultSkipIn); CloseActivePopup(); ShowHud("手动跳到片头 " + Fmt(_cur.DefaultSkipIn), 1500); }
                    else ShowHud("还没记片头节点，先点「记当前位置」", 1700);
                    break;
                case "jumpOutro":
                    if (_cur != null && _cur.SkipOutroSec > 0) { SeekAbs(_cur.SkipOutroSec); CloseActivePopup(); }
                    else if (_cur != null && _lastDur > 0) { SeekAbs(Math.Max(0, _lastDur - _cur.DefaultSkipOut)); CloseActivePopup(); }
                    else ShowHud("播放启动后才能跳转", 1600);
                    break;
                case "hoverThumb":
                    HandleHoverThumb((int)JD(root, "seq", 0), JD(root, "sec", 0));
                    break;
                case "beginDrag":
                    if (!_fullScreen)
                    {
                        Point startCur = Cursor.Position;
                        if (WindowState == FormWindowState.Maximized)
                        {
                            // Restore to Normal under cursor proportionally, then continue moving seamlessly
                            var wa = Screen.FromPoint(startCur).WorkingArea;
                            double ratioX = Bounds.Width > 0 ? (double)(startCur.X - Bounds.Left) / Bounds.Width : 0.5;
                            int nw = _normalBounds.Width >= MinimumSize.Width ? _normalBounds.Width : (int)(wa.Width * 0.72);
                            int nh = _normalBounds.Height >= MinimumSize.Height ? _normalBounds.Height : (int)(wa.Height * 0.8);
                            WindowState = FormWindowState.Normal;
                            SetRoundedCorners(true);
                            int nx = startCur.X - (int)(nw * ratioX);
                            int ny = Math.Max(wa.Top, startCur.Y - 18);
                            Bounds = new Rectangle(nx, ny, nw, nh);
                            _normalBounds = Bounds;
                        }
                        _winOpMode = "move";
                        _winOpCursor = Cursor.Position;
                        _winOpBounds = Bounds;
                        _winOpTimer.Start();
                    }
                    break;
                case "beginResize":
                    if (!_fullScreen && WindowState == FormWindowState.Normal)
                    {
                        _winOpMode = JS(root, "dir");
                        _winOpCursor = Cursor.Position;
                        _winOpBounds = Bounds;
                        _winOpTimer.Start();
                    }
                    break;
            }
        }

        private void WinOpTimerTick(object sender, EventArgs e)
        {
            try
            {
                short ks = GetAsyncKeyState(0x01);
                if ((ks & 0x8000) == 0 || (_winOpMode != "move" && WindowState != FormWindowState.Normal))
                {
                    _winOpTimer.Stop();
                    return;
                }
                Point cur = Cursor.Position;
                int dx = cur.X - _winOpCursor.X;
                int dy = cur.Y - _winOpCursor.Y;
                Rectangle b = _winOpBounds;
                int minW = MinimumSize.Width, minH = MinimumSize.Height;

                if (_winOpMode == "move")
                {
                    int ny = b.Y + dy;
                    int waTop = Screen.FromPoint(cur).WorkingArea.Top;
                    if (ny < waTop) ny = waTop;
                    Location = new Point(b.X + dx, ny);
                    return;
                }

                int newL = b.Left, newT = b.Top, newW = b.Width, newH = b.Height;
                if (_winOpMode.Contains("l")) { newW = Math.Max(minW, b.Width - dx); newL = b.Right - newW; }
                if (_winOpMode.Contains("r")) { newW = Math.Max(minW, b.Width + dx); }
                if (_winOpMode.Contains("t")) { newH = Math.Max(minH, b.Height - dy); newT = b.Bottom - newH; }
                if (_winOpMode.Contains("b")) { newH = Math.Max(minH, b.Height + dy); }
                Bounds = new Rectangle(newL, newT, newW, newH);
            }
            catch { _winOpTimer.Stop(); }
        }

        private int _thumbReqSeq = 0;
        // 进度条预览「一次性解析地址」回退缓存：部分线路（如 NS蓝光）的播放地址是一次性解析入口，
        // 主播放器用过后再请求会被服务器拒绝（返回 JSON 错误），预览 mpv 复用同一地址必然失败。
        // 此时用 _resolve 为当前集重新解析一次拿新地址（主播放不受影响），成功结果按「线路|集」缓存。
        private readonly object _thumbUrlLock = new object();
        private string _thumbFreshKey = "";
        private string _thumbFreshUrl = "";
        private Dictionary<string, string> _thumbFreshHeaders = null;
        private readonly HashSet<string> _thumbNeedFreshLines = new HashSet<string>(StringComparer.Ordinal);
        private int _thumbResolveBusy = 0;
        // r35: master m3u8 -> low-bitrate preview variant failed-low fallback memory (per baseUrl, per player instance).
        private readonly HashSet<string> _thumbLowFailed = new HashSet<string>(StringComparer.Ordinal);

        private long _lastThumbFailLogMs = 0;

        private void HandleHoverThumb(int seqFromJs, double sec)
        {
            if (_cur == null || !_cur.ThumbPreview || _thumb == null) return;
            if (double.IsNaN(sec) || double.IsInfinity(sec) || sec < 0) return;
            _thumbReqSeq++;
            _lastHoverSeq = seqFromJs;
            int loadSeqSnap = _loadSeq;
            var cur = _cur;
            int lineIdxSnap = _curLineIdx;
            string epKey = (cur.LineUid ?? "") + "|" + (cur.LineFlag ?? "") + "|" + cur.EpIndex;
            _ = Task.Run(async () =>
            {
                try
                {
                    string url = null;
                    Dictionary<string, string> headers = null;
                    bool haveFresh = false;
                    lock (_thumbUrlLock)
                    {
                        if (_thumbFreshKey == epKey && !string.IsNullOrEmpty(_thumbFreshUrl))
                        {
                            url = _thumbFreshUrl; headers = _thumbFreshHeaders; haveFresh = true;
                        }
                    }
                    bool triedFreshFailed = false;
                    if (haveFresh)
                    {
                        string pf = await RequestThumbWithLowAsync(url, headers, sec, loadSeqSnap, seqFromJs);
                        if (_loadSeq != loadSeqSnap || seqFromJs != _lastHoverSeq) return;
                        if (!string.IsNullOrEmpty(pf)) { PostThumbResult(seqFromJs, pf); return; }
                        triedFreshFailed = true;
                    }
                    bool needFresh;
                    lock (_thumbUrlLock) needFresh = triedFreshFailed || _thumbNeedFreshLines.Contains(cur.LineUid ?? "");
                    if (!needFresh)
                    {
                        string p0 = await RequestThumbWithLowAsync(cur.Url, cur.Headers, sec, loadSeqSnap, seqFromJs);
                        if (_loadSeq != loadSeqSnap || seqFromJs != _lastHoverSeq) return;
                        if (!string.IsNullOrEmpty(p0))
                        {
                            PostThumbResult(seqFromJs, p0);
                            return;
                        }
                        // Normal (non one-time-parse) lines: do NOT re-resolve on timeout/bandwidth hiccups.
                        // Only if server actually returned a non-video early EOF (expired link JSON) do we refresh URL.
                        if (!(_thumb != null && _thumb.LastFailLooksLikeBadUrl))
                        {
                            if (seqFromJs == _lastHoverSeq) LogThumbFailThrottled(cur, sec);
                            PostThumbFail(seqFromJs);
                            return;
                        }
                    }
                    // Fallback (one-time-parse lines or expired link): resolve fresh URL with 15s per-episode cooldown.
                    if (_loadSeq != loadSeqSnap || seqFromJs != _lastHoverSeq) return;
                    lock (_thumbUrlLock)
                    {
                        long nowMs = Environment.TickCount64;
                        if (_thumbLastResolveKey == epKey && nowMs - _thumbLastResolveMs < 15000)
                        {
                            if (seqFromJs == _lastHoverSeq) LogThumbFailThrottled(cur, sec);
                            PostThumbFail(seqFromJs);
                            return;
                        }
                        _thumbLastResolveKey = epKey;
                        _thumbLastResolveMs = nowMs;
                    }
                    if (Interlocked.CompareExchange(ref _thumbResolveBusy, 1, 0) != 0)
                    {
                        PostThumbFail(seqFromJs);
                        return;
                    }
                    string freshUrl = null; Dictionary<string, string> freshHdr = null;
                    try
                    {
                        var pi = await _resolve(cur.LineFlag, cur.EpIndex, 0, lineIdxSnap, cur.LineUid);
                        if (pi != null && !string.IsNullOrEmpty(pi.Url)) { freshUrl = pi.Url; freshHdr = pi.Headers; }
                    }
                    catch { }
                    finally { Interlocked.Exchange(ref _thumbResolveBusy, 0); }
                    if (_loadSeq != loadSeqSnap || seqFromJs != _lastHoverSeq) return;
                    if (string.IsNullOrEmpty(freshUrl))
                    {
                        if (seqFromJs == _lastHoverSeq) LogThumbFailThrottled(cur, sec);
                        PostThumbFail(seqFromJs);
                        return;
                    }
                    lock (_thumbUrlLock)
                    {
                        _thumbNeedFreshLines.Add(cur.LineUid ?? "");
                        _thumbFreshKey = epKey; _thumbFreshUrl = freshUrl; _thumbFreshHeaders = freshHdr;
                    }
                    string p1 = await RequestThumbWithLowAsync(freshUrl, freshHdr, sec, loadSeqSnap, seqFromJs);
                    if (_loadSeq != loadSeqSnap || seqFromJs != _lastHoverSeq) return;
                    if (!string.IsNullOrEmpty(p1)) PostThumbResult(seqFromJs, p1);
                    else
                    {
                        if (seqFromJs == _lastHoverSeq) LogThumbFailThrottled(cur, sec);
                        PostThumbFail(seqFromJs);
                    }
                }
                catch (Exception ex)
                {
                    if (_loadSeq == loadSeqSnap && seqFromJs == _lastHoverSeq)
                    {
                        try { Storage.Log("HandleHoverThumb err: " + ex.Message); } catch { }
                        PostThumbFail(seqFromJs);
                    }
                }
            });
        }

        // Tries a low-bitrate m3u8 variant first when available (much smaller download, zero extra load on main player);
        // falls back to original URL transparently if low variant fails (and remembers to skip low for rest of episode/player session).
        private async Task<string> RequestThumbWithLowAsync(string baseUrl, Dictionary<string, string> headers, double sec, int loadSeqSnap, int seqFromJs)
        {
            if (string.IsNullOrEmpty(baseUrl)) return null;
            bool isM3u8 = baseUrl.IndexOf(".m3u8", StringComparison.OrdinalIgnoreCase) >= 0;
            if (isM3u8)
            {
                bool lowBroken;
                lock (_thumbUrlLock) lowBroken = _thumbLowFailed.Contains(baseUrl);
                if (!lowBroken)
                {
                    string lowUrl = await GetLowPreviewStreamUrlAsync(baseUrl, headers);
                    if (_loadSeq != loadSeqSnap || seqFromJs != _lastHoverSeq) return null;
                    if (!string.IsNullOrEmpty(lowUrl) && !string.Equals(lowUrl, baseUrl, StringComparison.Ordinal))
                    {
                        string pl = await RequestThumbAsync(lowUrl, headers, sec, 9000);
                        if (!string.IsNullOrEmpty(pl)) return pl;
                        if (_loadSeq != loadSeqSnap || seqFromJs != _lastHoverSeq) return null;
                        lock (_thumbUrlLock) _thumbLowFailed.Add(baseUrl);
                    }
                }
            }
            return await RequestThumbAsync(baseUrl, headers, sec, 14000);
        }

        // Per baseUrl: shared in-flight/completed task so rapid consecutive hovers never issue duplicate playlist fetches.
        private readonly System.Collections.Concurrent.ConcurrentDictionary<string, System.Lazy<Task<string>>> _thumbLowLazy =
            new System.Collections.Concurrent.ConcurrentDictionary<string, System.Lazy<Task<string>>>(StringComparer.Ordinal);

        private async Task<string> GetLowPreviewStreamUrlAsync(string baseUrl, Dictionary<string, string> headers)
        {
            var lazy = _thumbLowLazy.GetOrAdd(baseUrl, k => new System.Lazy<Task<string>>(() => FetchLowPreviewStreamUrlCoreAsync(k, headers), true));
            try { return await lazy.Value; } catch { return ""; }
        }

        private async Task<string> FetchLowPreviewStreamUrlCoreAsync(string baseUrl, Dictionary<string, string> headers)
        {
            string resultLow = "";
            try
            {
                string proxyUrl = ThumbnailFetcher.GetProxyForUrl(baseUrl);
                var handler = new System.Net.Http.HttpClientHandler();
                if (!string.IsNullOrEmpty(proxyUrl)) handler.Proxy = new System.Net.WebProxy(proxyUrl, true);
                else handler.UseProxy = false; // loopback/local cat proxy must connect directly
                using (var http = new System.Net.Http.HttpClient(handler))
                using (var cts = new System.Threading.CancellationTokenSource(4000))
                {
                    var req = new System.Net.Http.HttpRequestMessage(System.Net.Http.HttpMethod.Get, baseUrl);
                    string ua = "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/126.0.0.0 Safari/537.36";
                    if (headers != null)
                    {
                        foreach (var kv in headers)
                        {
                            if (kv.Key.Equals("User-Agent", StringComparison.OrdinalIgnoreCase)) { if (!string.IsNullOrEmpty(kv.Value)) ua = kv.Value; continue; }
                            if (kv.Key.Equals("Host", StringComparison.OrdinalIgnoreCase)) continue;
                            req.Headers.TryAddWithoutValidation(kv.Key, kv.Value);
                        }
                    }
                    req.Headers.TryAddWithoutValidation("User-Agent", ua);
                    using (var resp = await http.SendAsync(req, System.Net.Http.HttpCompletionOption.ResponseContentRead, cts.Token))
                    {
                        if (resp.IsSuccessStatusCode)
                        {
                            byte[] raw = await resp.Content.ReadAsByteArrayAsync();
                            if (raw != null && raw.Length > 0 && raw.Length < 524288)
                            {
                                string txt = System.Text.Encoding.UTF8.GetString(raw);
                                resultLow = AppRules.PickPreviewVariantUrl(txt, baseUrl) ?? "";
                            }
                        }
                    }
                }
            }
            catch { resultLow = ""; }
            return resultLow;
        }

        private void LogThumbFailThrottled(PlayInfo cur, double sec)
        {
            try
            {
                long now = Environment.TickCount64;
                if (now - Interlocked.Read(ref _lastThumbFailLogMs) < 8000) return;
                Interlocked.Exchange(ref _lastThumbFailLogMs, now);
                Storage.Log("Thumb preview failed line=" + (cur.LineUid ?? "") + " sec=" + sec.ToString("0.0", CultureInfo.InvariantCulture) + " stage=" + (_thumb != null ? _thumb.LastFailStage : "") + " diag=" + (_thumb != null ? _thumb.LastLoadDiag : ""));
            }
            catch { }
        }

        private async Task<string> RequestThumbAsync(string url, Dictionary<string, string> headers, double sec, int timeoutMs = 14000)
        {
            try
            {
                if (string.IsNullOrEmpty(url)) return null;
                var swServe = System.Diagnostics.Stopwatch.StartNew();
                var pTask = _thumb.GetThumbnailAsync(url, headers, sec);
                // r35: never make user stare at a loading card for 38s (was 38000ms). Newer hovers supersede stuck tasks automatically.
                var done = await Task.WhenAny(pTask, Task.Delay(timeoutMs));
                string p = done == pTask ? await pTask : null;
                swServe.Stop();
                if (!string.IsNullOrEmpty(p)) Storage.Log("Thumb serve: ms=" + swServe.ElapsedMilliseconds + " sec=" + sec.ToString("0.0", CultureInfo.InvariantCulture));
                if (string.IsNullOrEmpty(p) || !File.Exists(p)) return null;
                return p;
            }
            catch { return null; }
        }

        private void PostThumbResult(int seqFromJs, string path)
        {
            if (string.IsNullOrEmpty(path) || !File.Exists(path)) return;
            try
            {
                byte[] b = File.ReadAllBytes(path);
                string b64 = Convert.ToBase64String(b);
                if (seqFromJs != 0 && seqFromJs == _lastHoverSeq) PostToUi(new { type = "thumb", seq = seqFromJs, b64 = b64 });
            }
            catch { }
        }

        private void PostThumbFail(int seqFromJs)
        {
            try
            {
                if (seqFromJs != 0 && seqFromJs == _lastHoverSeq && !_closing) PostToUi(new { type = "thumbFail", seq = seqFromJs });
            }
            catch { }
        }
        // ---------------- State push & timer logic ----------------
        private void PushStateNow()
        {
            _stateSw.Restart();
            PushStateInternal(true);
        }

        private void PushStateInternal(bool force = false)
        {
            if (!_uiReady || _uiWeb == null || _uiWeb.CoreWebView2 == null) return;

            double pos = _mpvReady ? MpvApi.GetDoubleFast(_mpv, "time-pos") : 0;
            double dur = _mpvReady ? MpvApi.GetDoubleFast(_mpv, "duration") : 0;
            double cdur = _mpvReady ? MpvApi.GetDoubleFast(_mpv, "demuxer-cache-duration") : 0;
            if (cdur < 0) cdur = 0;
            int w = _mpvReady ? (int)MpvApi.GetDoubleFast(_mpv, "width") : 0;
            int h = _mpvReady ? (int)MpvApi.GetDoubleFast(_mpv, "height") : 0;
            double sp = _mpvReady ? MpvApi.GetDoubleFast(_mpv, "speed") : 1.0;
            if (Math.Abs(sp) < 0.01) sp = 1.0;
            bool paused = _mpvReady && MpvApi.GetBoolFast(_mpv, "pause");
            bool buffering = _mpvReady && MpvApi.GetBoolFast(_mpv, "paused-for-cache");
            bool seekingNow = _mpvReady && MpvApi.GetBoolFast(_mpv, "seeking");
            double vol = _mpvReady ? MpvApi.GetDoubleFast(_mpv, "volume") : Storage.Settings.Volume;

            string curUrl = (_cur != null && _cur.Url != null) ? _cur.Url : "";
            if (_hwStrCache == null || w != _codecCacheW || h != _codecCacheH || curUrl != _codecCacheUrl || (DateTime.UtcNow - _lastCodecRefresh).TotalSeconds > 5.0)
            {
                string hwStr = _mpvReady ? (MpvApi.Get(_mpv, "hwdec-current") ?? "") : "";
                bool isHw = !string.IsNullOrEmpty(hwStr) && hwStr != "no" && hwStr != "off" && hwStr != "false";
                string codecRaw = _mpvReady ? (MpvApi.Get(_mpv, "video-codec") ?? "").ToLowerInvariant() : "";
                string codecTmp = "";
                if (codecRaw.Contains("hevc") || codecRaw.Contains("265")) codecTmp = "H265";
                else if (codecRaw.Contains("264")) codecTmp = "H264";
                else if (codecRaw.Contains("av1")) codecTmp = "AV1";
                else if (codecRaw.Contains("vp9")) codecTmp = "VP9";
                _hwStrCache = isHw ? "HW" : "SW";
                _codecCache = codecTmp;
                _codecCacheW = w; _codecCacheH = h; _codecCacheUrl = curUrl;
                _lastCodecRefresh = DateTime.UtcNow;
            }

            string qual = "";
            if (w >= 3800 || h >= 2000) qual = "4K";
            else if (w >= 2500 || h >= 1400) qual = "2K";
            else if (w >= 1900 || h >= 1000) qual = "1080P";
            else if (w >= 1200 || h >= 700) qual = "720P";
            else if (h > 0) qual = h + "P";

            double fps = _mpvReady ? MpvApi.GetDoubleFast(_mpv, "estimated-vf-fps") : 0;
            if (fps < 1 && _mpvReady) fps = MpvApi.GetDoubleFast(_mpv, "container-fps");
            string fpsTxt = fps >= 10 ? ((int)Math.Round(fps)).ToString(CultureInfo.InvariantCulture) + "FPS" : "";

            double cs = _mpvReady ? MpvApi.GetDoubleFast(_mpv, "cache-speed") : 0;
            if (cs < 0) cs = 0;
            string net = cs >= 1048576 ? (cs / 1048576.0).ToString("0.0") + " MB/s" : (cs >= 1024 ? (cs / 1024.0).ToString("0") + " KB/s" : "0 B/s");

            string curSid, curSecSid;
            if (!_sidEverRead || force || DateTime.UtcNow >= _nextSidAt)
            {
                _curSidCached = _mpvReady ? (MpvApi.Get(_mpv, "sid") ?? "no") : "no";
                _curSecSidCached = _mpvReady ? (MpvApi.Get(_mpv, "secondary-sid") ?? "no") : "no";
                _sidEverRead = true;
                _nextSidAt = DateTime.UtcNow.AddSeconds(2.5);
            }
            curSid = _curSidCached;
            curSecSid = _curSecSidCached;

            RefreshTracksIfNeeded();

            if (!ReferenceEquals(_subDtoSrc, _subsCache))
            {
                _subDtoSrc = _subsCache;
                int zhIdx = 0, enIdx = 0;
                var dtoList = new List<object>();
                foreach (var s in _subsCache)
                {
                    bool isEn = IsEnglishTrack(s);
                    string cleanLabel;
                    if (isEn) { enIdx++; cleanLabel = enIdx > 1 ? "English " + enIdx : "English"; }
                    else { zhIdx++; cleanLabel = zhIdx > 1 ? "简体中文 " + zhIdx : "简体中文"; }
                    dtoList.Add(new { id = s.Id.ToString(CultureInfo.InvariantCulture), label = cleanLabel, lang = isEn ? "en" : "zh", orig = s.Label });
                }
                _subDtoCache = dtoList;
            }
            object subDtos = _subDtoCache;

            string siteName = _cur != null && !string.IsNullOrEmpty(_cur.SiteName) ? _cur.SiteName : (_candidate.SiteName ?? "");
            string lineName = _cur != null && !string.IsNullOrEmpty(_cur.LineName) ? _cur.LineName : (_candidate.Lines.Count > _curLineIdx ? _candidate.Lines[_curLineIdx].Name : "");
            if (lineName.Length > 14) lineName = lineName.Substring(0, 14) + "…";

            bool canPrev = _cur != null && !_cur.IsMovie && _cur.EpIndex > 0;
            bool canNext = _cur != null && !_cur.IsMovie && _cur.EpIndex < _cur.EpCount - 1;
            int epTotal = _cur != null ? _cur.EpCount : (_candidate.Lines.Count > _curLineIdx ? _candidate.Lines[_curLineIdx].Eps.Count : 1);
            int curEp = _cur != null ? _cur.EpIndex : 0;
            bool isMovie = _cur != null && _cur.IsMovie;
            string epLabel = _cur != null ? _cur.EpLabel : ("第" + (curEp + 1) + "集");
            string title = _cur != null ? _cur.Title : (_statusText == null ? "猫影" : (_statusText.StartsWith("正在") ? _statusText : "猫影"));
            if (_resolving && _cur == null) title = "猫影";
            bool thumbPrev = _cur != null ? _cur.ThumbPreview : Storage.Settings.ThumbPreview;
            bool rescueOffer = _rescueOffer;

            double buf = dur > 0 ? Math.Min(dur, pos + cdur) : 0;
            string hw = _hwStrCache ?? "SW";
            string codec = _codecCache ?? "";
            string ratio = Storage.Settings.VideoRatio ?? "orig";
            bool autoSkip = _cur != null ? _cur.AutoSkip : Storage.Settings.AutoSkip;
            double skipIntro = _cur != null ? _cur.SkipIntroSec : 0;
            double skipOutro = _cur != null ? _cur.SkipOutroSec : 0;
            double defSkipIn = _cur != null ? _cur.DefaultSkipIn : Storage.Settings.DefaultSkipIn;
            string epKey = (_cur != null ? _cur.LineUid + ":" + _cur.LineFlag + ":" + _cur.EpIndex : _curLineIdx.ToString() + ":init") + ":" + _loadSeq.ToString();

            // Position rounded to 0.5s: paused or tiny jitter produces identical sig -> 0 redundant pushes.
            // buffering/seeking included verbatim so transitions push immediately.
            string sig = string.Format(CultureInfo.InvariantCulture,
                "{0:F1}|{1:F1}|{2:F1}|{3}|{4}|{5:F1}|{6}x{7}|{8}|{9}|{10}|{11}|{12}|{13}|{14}|{15}|{16}|{17}|{18}|{19}|{20}|{21}|{22}|{23}|{24}|{25}|{26}|{27}|{28}|{29}|{30}|{31}|{32}|{33}|{34}|{35}|{36}|{37}|{38}|{39}|{40}",
                Math.Round(pos * 2) / 2.0, dur, buf, paused, sp, vol, w, h, hw, codec, qual, fpsTxt, net, siteName, lineName, title,
                _statusText, _resolving, epLabel, isMovie, curEp, epTotal, canPrev, canNext, _curLineIdx, epKey, _fullScreen,
                WindowState, TopMost, ratio, autoSkip, skipIntro, skipOutro, defSkipIn, curSid, curSecSid, _subsCache.Count, thumbPrev, buffering, seekingNow, rescueOffer) + "|" + _subsSigCache + "|" + (_subZhTop ? "1" : "0") + "|" + _subFontSize.ToString("0.##", CultureInfo.InvariantCulture) + "|" + _subTopOffsetPct.ToString("0.##", CultureInfo.InvariantCulture) + "|" + _subBotAnchorPct.ToString("0.##", CultureInfo.InvariantCulture);

            if (!force && sig == _lastPushedStateSig)
            {
                StatePushesSkipped++;
                return;
            }
            _lastPushedStateSig = sig;
            StatePushesSent++;

            PostToUi(new
            {
                type = "state",
                pos = pos,
                dur = dur,
                buf = buf,
                paused = paused,
                buffering = buffering,
                seeking = seekingNow,
                speed = sp,
                vol = vol,
                w = w,
                h = h,
                hw = hw,
                codec = codec,
                qual = qual,
                fpsTxt = fpsTxt,
                net = net,
                siteName = siteName,
                lineName = lineName,
                title = title,
                statusText = _statusText,
                rescueOffer = rescueOffer,
                resolving = _resolving,
                epLabel = epLabel,
                isMovie = isMovie,
                curEp = curEp,
                epTotal = epTotal,
                canPrev = canPrev,
                canNext = canNext,
                lineIdx = _curLineIdx,
                epKey = epKey,
                fullScreen = _fullScreen,
                maximized = WindowState == FormWindowState.Maximized,
                topMost = TopMost,
                ratio = ratio,
                autoSkip = autoSkip,
                skipIntro = skipIntro,
                skipOutro = skipOutro,
                defSkipIn = defSkipIn,
                curSid = curSid,
                curSecSid = curSecSid,
                subs = subDtos,
                thumbPreview = thumbPrev,
                subZhTop = _subZhTop,
                subFontSize = _subFontSize,
                subTopOffsetPct = _subTopOffsetPct,
                subBotAnchorPct = _subBotAnchorPct,
                autoNext = Storage.Settings.AutoNext,
                preloadNext = Storage.Settings.PreloadNext,
                audios = _audioCache,
                audioDelay = _mpvReady ? MpvApi.GetDoubleFast(_mpv, "audio-delay") : 0,
                subDelay = _mpvReady ? MpvApi.GetDoubleFast(_mpv, "sub-delay") : 0
            });
        }

        private void TimerTick(object sender, EventArgs e)
        {
            if (_closing || IsDisposed) return;
            try
            {
                if (_stateSw.ElapsedMilliseconds >= 500) { _stateSw.Restart(); PushStateInternal(false); }

                // Consume async command replies (loadfile / sub-add) so mpv's event queue never accumulates.
                if (_mpvReady) MpvApi.DrainEvents(_mpv);

                if (!_mpvReady || _cur == null) return;

                double pos = MpvApi.GetDoubleFast(_mpv, "time-pos");
                double dur = MpvApi.GetDoubleFast(_mpv, "duration");
                _lastSec = pos; _lastDur = dur;

                // r38 P0: optional next-episode pre-resolve (default OFF). Fires once per episode in the last 5 minutes.
                if (Storage.Settings.PreloadNext && !_preNextStarted && _cur != null && !_cur.IsMovie
                    && _cur.EpIndex + 1 < _cur.EpCount && dur > 0 && pos > 0 && dur - pos <= 300 && !_resolving)
                {
                    _preNextStarted = true;
                    try
                    {
                        var nln = _candidate != null && _candidate.Lines.Count > _curLineIdx ? _candidate.Lines[_curLineIdx] : null;
                        _preNextEp = _cur.EpIndex + 1; _preNextLine = _curLineIdx;
                        string nflag = nln != null ? (nln.Flag ?? "") : "";
                        string nuid = nln != null ? (nln.LineUid ?? "") : "";
                        _preNextTask = _resolve(nflag, _preNextEp, 0, _curLineIdx, nuid);
                    }
                    catch { _preNextTask = null; _preNextStarted = false; }
                }

                // 双语字幕防重叠：字幕文字/行数变化时重算上下位置（120ms 一次，数值不变时不写 mpv）
                if (_bilingualLayoutOn) UpdateBilingualSubPositions();

                // Pending resume seek once playback initialized
                if (!_seekIssued && _pendingSeek > 3)
                {
                    if (pos > 0.001 || MpvApi.Get(_mpv, "time-pos").Length > 0)
                    {
                        _seekIssued = true;
                        SeekAbs(_pendingSeek);
                        _pendingSeek = 0;
                    }
                }

                bool mpPaused = MpvApi.GetBoolFast(_mpv, "pause");
                bool pfc = MpvApi.GetBoolFast(_mpv, "paused-for-cache");
                bool seekingNow = MpvApi.GetBoolFast(_mpv, "seeking");
                bool eof = MpvApi.GetBoolFast(_mpv, "eof-reached");
                double videoW = MpvApi.GetDoubleFast(_mpv, "width");
                DateTime nowUtc = DateTime.UtcNow;

                // r38 P0 + r49 R1 A-01: AutoNext advance routed through the single guarded path.
                if (eof && !_fbEofDone && _gotFrame && !seekingNow && _cur != null) // r59: 完播样本（任意 EOF 路径，含跳片尾到尾）
                {
                    _fbEofDone = true;
                    string fbk = FbKey();
                    if (fbk.Length > 0) PlayFeedback.Record(fbk, PlayFeedback.KindComplete, 0);
                }
                if (eof && !_autoNextFired && _cur != null && !_cur.IsMovie
                    && Storage.Settings.AutoNext && _cur.EpIndex + 1 < _cur.EpCount && !seekingNow)
                {
                    _autoNextFired = true;
                    TryAdvanceEpisode("autoNext");
                }

                // r39 P0: feed live playback context to the thumbnail pre-generator (5s/tile playing, 1.5s paused).
                try
                {
                    _thumb?.NotifyPlaybackContext(
                        _cur != null ? ((_cur.LineUid ?? "") + "|" + (_cur.LineFlag ?? "") + "|" + _cur.EpIndex) : null,
                        _cur != null ? _cur.Url : null,
                        _cur != null ? _cur.Headers : null,
                        dur, pos, !mpPaused && !eof);
                }
                catch { }

                if (pos > 1.0 || videoW > 0)
                {
                    _gotFrame = true;
                    if (_advanceInProgress && videoW > 0 && pos < 2)
                        _advanceInProgress = false; // r49 R1 A-01: the NEW episode rendered (old one sits at pos≈dur) — guard released
                    if (!_firstFrameLogged && _loadStart != default && !_resolving)
                    {
                        // r39 P0 + r49 R1 F-01: first-frame latency, loadfile-based and end-to-end (playId-scoped).
                        _firstFrameLogged = true;
                        long ffMs = (long)(DateTime.UtcNow - _loadStart).TotalMilliseconds;
                        long totalMs = _epStartUtc == DateTime.MinValue ? ffMs : (long)(DateTime.UtcNow - _epStartUtc).TotalMilliseconds;
                        Storage.Log("Load timing: playId=" + _loadSeq + " firstFrame=" + ffMs + "ms total=" + totalMs + "ms");
                        Storage.Log("State: playing seq=" + _loadSeq);
                        if (!_fbStartSampled) // r59: 起播耗时入账本（≤8s 轻正 / ≥20s 轻负；中间档中性不记）
                        {
                            _fbStartSampled = true;
                            _fbStartUtc = DateTime.UtcNow;
                            string fbk = FbKey();
                            if (fbk.Length > 0)
                            {
                                if (totalMs <= 8000) PlayFeedback.Record(fbk, PlayFeedback.KindStartFast, (int)Math.Min(int.MaxValue, totalMs));
                                else if (totalMs >= 20000) PlayFeedback.Record(fbk, PlayFeedback.KindStartSlow, (int)Math.Min(int.MaxValue, totalMs));
                            }
                        }
                    }
                    if (!_resolving && _statusText != null && _statusText.Contains("加载")) _statusText = null;
                }

                // Track real time-pos advancement from mpv (never local extrapolated clock).
                if (_lastTrackedPos < 0 || Math.Abs(pos - _lastTrackedPos) > 0.08)
                {
                    _lastTrackedPos = pos;
                    _lastPosAdvanceUtc = nowUtc;
                    _stallWarnLogged = false;
                    _pfcHudShown = false;
                    _lowSpeedSinceUtc = DateTime.MinValue;
                    if (_gotFrame && videoW > 0 && !_watchdogBusy)
                    {
                        _rescueOffer = false;
                        _rescueAutoReloadTried = false;
                    }
                }
                if (seekingNow) _wasSeeking = true;
                else if (_wasSeeking) { _wasSeeking = false; _lastPosAdvanceUtc = nowUtc; }

                // Low-overhead state-transition diagnostics: pinpoints pause/cache/seek/video-loss timing in app log.
                if (_diagPause != mpPaused || _diagPfc != pfc || _diagSeeking != seekingNow || (int)videoW != _diagVideoW)
                {
                    Storage.Log("Playback flags: pause=" + mpPaused + " pfc=" + pfc + " seeking=" + seekingNow + " w=" + (int)videoW + " pos=" + pos.ToString("0.0", CultureInfo.InvariantCulture) + " line=" + _curLineIdx);
                    _diagPause = mpPaused; _diagPfc = pfc; _diagSeeking = seekingNow; _diagVideoW = (int)videoW;
                }

                // Volume & brightness HUD (only after startup settles)
                double vol = MpvApi.GetDoubleFast(_mpv, "volume");
                double bri = MpvApi.GetDoubleFast(_mpv, "brightness");
                bool settled = (nowUtc - _loadStart).TotalSeconds > 2.0;
                if (settled && _lastVol >= 0 && Math.Abs(vol - _lastVol) > 0.1)
                {
                    ShowHud("音量 " + Math.Round(vol), 1200);
                    // r48 P3-01: mute is a temporary state (mpv volume=0). Persisting 0 made every
                    // restart start silent; only persist real (non-mute) volume changes.
                    if (vol >= 0.5)
                    {
                        Storage.Settings.Volume = (int)Math.Round(Math.Max(0, Math.Min(130, vol)));
                        if ((nowUtc - _lastSettingsSave).TotalSeconds > 2) { Storage.SaveSettings(); _lastSettingsSave = nowUtc; }
                    }
                }
                else if (settled && Math.Abs(bri - _lastBri) > 0.1)
                {
                    ShowHud("亮度 " + Math.Round(bri), 1200);
                }
                _lastVol = vol; _lastBri = bri;

                // Tiered stall watchdog:
                //  - near-zero download (<10KB/s) continuously + pos frozen for >=5s -> trigger
                //  - download normal: >8s before first frame or >10s mid-play -> trigger
                // Once one-click change-source banner is shown (_rescueOffer), stop re-triggering until playback recovers or user changes ep/line.
                double stallSec = (nowUtc - _lastPosAdvanceUtc).TotalSeconds;
                bool atEnd = eof || (dur > 0 && pos >= dur - 0.5);
                bool stallEligible = !_resolving && !_watchdogBusy && !mpPaused && !seekingNow && !atEnd;
                double cacheSpd = _mpvReady ? MpvApi.GetDoubleFast(_mpv, "cache-speed") : 0;
                if (double.IsNaN(cacheSpd) || cacheSpd < 0) cacheSpd = 0;
                // r49 R2 #2 (P1-07): phase gate — the 5s low-speed rule only arms once real buffering happened
                // (>=1.5s cached or first frame). Before that, only the connect-phase budget applies.
                double wDur = _mpvReady ? MpvApi.GetDoubleFast(_mpv, "demuxer-cache-duration") : 0;
                if (double.IsNaN(wDur) || wDur < 0) wDur = 0;
                if (!_bytesPhase2 && (wDur >= 1.5 || _gotFrame)) _bytesPhase2 = true;
                if (stallEligible && cacheSpd < LowSpeedBytesPerSec)
                {
                    if (_lowSpeedSinceUtc == DateTime.MinValue) _lowSpeedSinceUtc = nowUtc;
                }
                else
                {
                    _lowSpeedSinceUtc = DateTime.MinValue;
                }
                bool lowSpeedDead = stallEligible && _bytesPhase2 && stallSec >= ZeroSpeedStallSec && _lowSpeedSinceUtc != DateTime.MinValue && (nowUtc - _lowSpeedSinceUtc).TotalSeconds >= ZeroSpeedStallSec;
                double activeThresh = (_gotFrame || videoW > 0) ? (pfc ? PfcStallSec : MidPlayStallSec) : NoFrameStallSec;
                bool thresholdStall = stallEligible && stallSec > activeThresh;
                if (stallEligible && stallSec >= 4.0 && !_stallWarnLogged)
                {
                    _stallWarnLogged = true;
                    Storage.Log("Playback stall warn: time-pos frozen " + stallSec.ToString("0.0", CultureInfo.InvariantCulture) + "s pfc=" + pfc + " gotFrame=" + _gotFrame + " w=" + (int)videoW + " pos=" + pos.ToString("0.0", CultureInfo.InvariantCulture) + " line=" + _curLineIdx + " cacheSpeedKBps=" + (cacheSpd / 1024.0).ToString("0.0", CultureInfo.InvariantCulture) + " cacheDurSec=" + wDur.ToString("0.0", CultureInfo.InvariantCulture) + " phase2=" + _bytesPhase2);
                }
                if (stallEligible && pfc && _gotFrame && stallSec >= 10.0 && !_pfcHudShown)
                {
                    _pfcHudShown = true;
                    ShowHud("网络缓冲中，已自动等待（持续无进展将自动换线）", 2600);
                }
                if ((lowSpeedDead || thresholdStall) && !_rescueOffer)
                {
                    double resumePos = Math.Max(pos, !_seekIssued ? _pendingSeek : 0);
                    if (resumePos < 0) resumePos = 0;
                    string reason = lowSpeedDead ? "下载速度近0持续" + (int)ZeroSpeedStallSec + "秒" : ((_gotFrame || videoW > 0) ? "中途画面卡住" + (int)activeThresh + "秒" : "开播" + (int)NoFrameStallSec + "秒未出画面");
                    _watchdogBusy = true;
                    _lastPosAdvanceUtc = nowUtc;
                    _lowSpeedSinceUtc = DateTime.MinValue;
                    _ = HandleStallWatchdogAsync(resumePos, _gotFrame, cacheSpd, wDur, reason, stallSec);
                }

                // Auto skip intro/outro ONLY for titles the user manually marked (PeekSkip-fed SkipIntroSec/SkipOutroSec).
                // Never marked -> starts at 0:00 and plays through normally. Manual buttons still work with defaults.
                if (_cur.AutoSkip && dur > 60)
                {
                    double introTarget = _cur.SkipIntroSec;
                    double outroStart = _cur.SkipOutroSec;
                    if (!_introSkippedThisEp && pos >= 2 && introTarget > 5 && pos < introTarget - 1)
                    {
                        _introSkippedThisEp = true;
                        SeekAbs(introTarget);
                        ShowHud("已跳过手动标记片头至 " + Fmt(introTarget), 1800);
                    }
                    if (!_outroSkippedThisEp && outroStart > 10 && pos >= outroStart && pos <= dur + 5)
                    {
                        _outroSkippedThisEp = true;
                        if (!_cur.IsMovie && _cur.EpIndex < _cur.EpCount - 1)
                        {
                            ShowHud("已跳过片尾，自动播放下一集", 2200);
                            TryAdvanceEpisode("skip-outro");
                        }
                    }
                }

                // r49 R1 A-01: natural-EOF fallback advance (approved behavior: advances even with AutoNext off;
                // the 片尾 card's cancel only cancels its early jump) — now guarded against re-entry.
                if (eof && !_outroSkippedThisEp && !_advanceInProgress)
                {
                    _outroSkippedThisEp = true;
                    if (_cur == null || _cur.IsMovie || _cur.EpIndex + 1 >= _cur.EpCount)
                    {
                        try { SaveProgress(true); } catch { } // movie/last-episode: keep the EOF progress save
                    }
                    TryAdvanceEpisode("natural-eof");
                }

                if ((DateTime.UtcNow - _lastHistSave).TotalSeconds >= 4)
                {
                    SaveProgress(false);
                    _lastHistSave = DateTime.UtcNow;
                }
            }
            catch (Exception ex)
            {
                Storage.Log("Player tick err: " + ex.Message);
            }
        }

        private void SaveProgress(bool forceReadMpv = false)
        {
            if (_cur == null) return;
            try
            {
                double dur = (!forceReadMpv && _lastDur > 0) ? _lastDur : (_mpvReady ? MpvApi.GetDoubleFast(_mpv, "duration") : 0);
                double pos = (!forceReadMpv && _lastSec > 0) ? _lastSec : (_mpvReady ? MpvApi.GetDoubleFast(_mpv, "time-pos") : 0);
                if (pos < 4) return;
                AppServices.SaveHistoryItem(new HistoryItem
                {
                    Key = "hist_" + _cur.Title,
                    Title = _cur.Title,
                    Pic = _cur.Pic,
                    Kind = _cur.IsMovie ? "movie" : "series",
                    SourceId = _cur.SourceId,
                    SiteKey = _cur.SiteKey,
                    SiteName = _cur.SiteName,
                    LineFlag = _cur.LineFlag,
                    EpIndex = _cur.EpIndex,
                    EpLabel = _cur.EpLabel,
                    Sec = pos,
                    Dur = dur,
                    VodId = _cur.VodId,
                    At = DateTime.Now.ToString("MM-dd HH:mm")
                });
            }
            catch (Exception ex) { Storage.Log("SaveProgress err: " + ex.Message); }
        }

        // ---------------- Window chrome helpers ----------------
        private void SetRoundedCorners(bool rounded)
        {
            try
            {
                if (IsHandleCreated)
                {
                    int pref = rounded ? 2 : 1;
                    DwmSetWindowAttribute(Handle, 33, ref pref, sizeof(int));
                    int borderCol = 0; // black border, no gray outline
                    DwmSetWindowAttribute(Handle, 34, ref borderCol, sizeof(int));
                }
            }
            catch { }
        }

        protected override void OnHandleCreated(EventArgs e)
        {
            base.OnHandleCreated(e);
            SetRoundedCorners(true);
        }

        protected override void WndProc(ref Message m)
        {
            const int WM_GETMINMAXINFO = 0x0024;
            if (m.Msg == WM_GETMINMAXINFO)
            {
                base.WndProc(ref m);
                try
                {
                    Rectangle wa = Screen.FromHandle(Handle).WorkingArea;
                    IntPtr ptr = m.LParam;
                    MINMAXINFO mmi = (MINMAXINFO)Marshal.PtrToStructure(ptr, typeof(MINMAXINFO));
                    mmi.ptMaxPosition.x = wa.Left;
                    mmi.ptMaxPosition.y = wa.Top;
                    mmi.ptMaxSize.x = wa.Width;
                    mmi.ptMaxSize.y = wa.Height;
                    Marshal.StructureToPtr(mmi, ptr, true);
                }
                catch { }
                return;
            }
            base.WndProc(ref m);
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct POINT { public int x; public int y; }
        [StructLayout(LayoutKind.Sequential)]
        private struct MINMAXINFO
        {
            public POINT ptReserved;
            public POINT ptMaxSize;
            public POINT ptMaxPosition;
            public POINT ptMinTrackSize;
            public POINT ptMaxTrackSize;
        }

        protected override bool ProcessCmdKey(ref Message msg, Keys keyData)
        {
            if (keyData == Keys.F11) { ToggleFullscreen(); return true; }
            if (keyData == Keys.Escape)
            {
                CloseActivePopup();
                if (_fullScreen) ToggleFullscreen();
                return true;
            }
            return base.ProcessCmdKey(ref msg, keyData);
        }

        protected override void OnFormClosing(FormClosingEventArgs e)
        {
            _closing = true;
            try { FbCloseSegment(); } catch { } // r59: 退出播放器按已看时长给当前线记账
            // r49 R1 E-01: drain in-flight background mpv calls before the destroy task starts (use-after-free guard).
            bool gateHeld = false;
            try { gateHeld = System.Threading.Monitor.TryEnter(_mpvGate, 1500); } finally { if (gateHeld) System.Threading.Monitor.Exit(_mpvGate); }
            try { CancelMtJob(); } catch { }
            try { _timer?.Stop(); } catch { }
            try { _winOpTimer?.Stop(); } catch { }
            // Use cached progress only (never call mpv getters synchronously on closing UI thread)
            try { SaveProgress(false); } catch { }
            try { Storage.FlushAll(); } catch { }
            try { _thumb?.Dispose(); } catch { }
            // Detach libmpv handle immediately and destroy it on a background thread: mpv_terminate_destroy blocks
            // until demuxer/network threads exit, and doing it on the shared WinForms UI thread caused "未响应".
            IntPtr mpvToDestroy = _mpv;
            _mpv = IntPtr.Zero;
            _mpvReady = false;
            if (mpvToDestroy != IntPtr.Zero)
            {
                try
                {
                    Task.Run(() =>
                    {
                        var sw = Stopwatch.StartNew();
                        try
                        {
                            MpvApi.mpv_terminate_destroy(mpvToDestroy);
                            Storage.Log("mpv_terminate_destroy done on background thread in " + sw.ElapsedMilliseconds + "ms");
                            // r52: mpv's own log holds full stream urls (api_key); with the handle gone the file is closed, so scrub it now.
                            try { Storage.ScrubLogFile(Path.Combine(Storage.LogDir, "mpv_main.log")); } catch { }
                        }
                        catch (Exception ex) { Storage.Log("bg mpv destroy err: " + ex.Message); }
                    });
                }
                catch (Exception ex)
                {
                    try { MpvApi.mpv_terminate_destroy(mpvToDestroy); } catch { }
                    try { Storage.ScrubLogFile(Path.Combine(Storage.LogDir, "mpv_main.log")); } catch { }
                    Storage.Log("mpv destroy schedule err (fallback done sync): " + ex.Message);
                }
            }
            try { if (_uiWeb != null) { _uiWeb.Dispose(); _uiWeb = null; } } catch { }
            base.OnFormClosing(e);
        }
    }
}
