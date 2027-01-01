using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace PlayerShell
{
    public class CatSite
    {
        public string Key { get; set; } = "";
        public string RawName { get; set; } = "";
        public string CleanName { get; set; } = "";
        public string SubTag { get; set; } = "";
        public string ApiPath { get; set; } = ""; // /spider/muou/3
        public string Group { get; set; } = "netfree"; // netfree | ol
        public bool DefaultSearch { get; set; } // participates in default netfree auto-search
        public bool FallbackSearch { get; set; } // participates in online fallback search
    }

    public class CatHost : IDisposable
    {
        public string BaseUrl { get; private set; } = "";
        public int Port { get; private set; }
        public bool Running { get; private set; }
        public string StatusText { get; private set; } = "未启动";
        public List<CatSite> Sites { get; private set; } = new List<CatSite>();
        public int NodePid => _proc != null && !_proc.HasExited ? _proc.Id : 0;

        private Process _proc;
        private readonly SemaphoreSlim _startLock = new SemaphoreSlim(1, 1);
        private readonly HashSet<string> _inited = new HashSet<string>();
        private readonly ConcurrentDictionary<string, (DateTime at, List<UnifiedItem> items)> _searchCache = new ConcurrentDictionary<string, (DateTime, List<UnifiedItem>)>();
        private readonly string _workDir;
        public string WorkDir => _workDir;
        public string SourceId { get; private set; } = "";
        private string _nodeExe;
        private string _packagedIndex;

        // Patched-mode detail concurrency limiter (removes global serial lock while bounding upstream burst)
        private readonly SemaphoreSlim _detailGate = new SemaphoreSlim(10, 10);
        private readonly ConcurrentDictionary<string, SemaphoreSlim> _dmRefreshLocks = new ConcurrentDictionary<string, SemaphoreSlim>();
        private readonly ConcurrentDictionary<string, long> _dmWarmAt = new ConcurrentDictionary<string, long>();

        // Node log batched async writer (no per-line File.AppendAllText, bounded 8MB file)
        private readonly ConcurrentQueue<string> _nodeLogQ = new ConcurrentQueue<string>();
        private string _httpToken = "";
        private System.Threading.Timer _nodeLogTimer;
        private readonly object _nodeLogFlushLock = new object();
        private string _nodeLogPath;
        private int _nodeLogFlushBusy;

        /// <summary>True only when current Node process runs the verified patched index.js working copy.</summary>
        public bool PerfPatchActive { get; private set; }
        public bool UseLegacyDmGate => !(Storage.Settings != null && Storage.Settings.CatPerfPatch && PerfPatchActive);

        public CatHost(string workDir = null, string sourceId = null)
        {
            _workDir = string.IsNullOrEmpty(workDir) ? Storage.CatRunDir : workDir;
            SourceId = sourceId ?? "";
            Directory.CreateDirectory(_workDir);
        }

        public string GetActiveSourceUrl()
        {
            SourceConfig cfg = null;
            if (!string.IsNullOrEmpty(SourceId))
                cfg = Storage.Settings.Sources.FirstOrDefault(s => s.Kind == "cat" && s.Id == SourceId);
            if (cfg == null)
                cfg = Storage.Settings.Sources.FirstOrDefault(s => s.Kind == "cat" && s.On) ?? Storage.Settings.Sources.FirstOrDefault(s => s.Kind == "cat");
            return cfg?.Url ?? Storage.PureMumaoUrl;
        }

        public async Task EnsureStartedAsync(string overrideUrl = null)
        {
            await _startLock.WaitAsync();
            try
            {
                if (Running && _proc != null && !_proc.HasExited && !string.IsNullOrEmpty(BaseUrl))
                {
                    try
                    {
                        using var cts = new CancellationTokenSource(2500);
                        var r = await HttpUtil.Shared.SendAsync(CatReq(BaseUrl + "/check"), cts.Token);
                        if (r.IsSuccessStatusCode) return;
                    }
                    catch { }
                    // stale process, restart below
                    StopProcess();
                }

                // Locate node.exe and package index.js relative to AppContext.BaseDirectory
                string baseDir = AppContext.BaseDirectory;
                _nodeExe = Path.Combine(baseDir, "runtime", "node", "node.exe");
                if (!File.Exists(_nodeExe))
                {
                    var p = new DirectoryInfo(baseDir);
                    for (int i = 0; i < 5 && p != null; i++, p = p.Parent)
                    {
                        string cand = Path.Combine(p.FullName, "runtime", "node", "node.exe");
                        if (File.Exists(cand)) { _nodeExe = cand; break; }
                    }
                }
                if (!File.Exists(_nodeExe)) throw new Exception("未找到内置 Node 运行环境: " + _nodeExe);
                KillOrphanCatNodes(_nodeExe);

                _packagedIndex = Path.Combine(baseDir, "runtime", "cat-host", "index.js");
                if (!File.Exists(_packagedIndex))
                {
                    var p = new DirectoryInfo(baseDir);
                    for (int i = 0; i < 5 && p != null; i++, p = p.Parent)
                    {
                        string cand = Path.Combine(p.FullName, "runtime", "cat-host", "index.js");
                        if (File.Exists(cand)) { _packagedIndex = cand; break; }
                    }
                }

                string dstIndex = Path.Combine(_workDir, "index.js");
                string srcBundle = Path.Combine(_workDir, "index.bundle.js");
                string dstRunner = Path.Combine(_workDir, "runner.cjs");
                string md5File = Path.Combine(_workDir, "cat.md5");

                // Separate pristine bundle from patched working copy so patched dstIndex MD5 != remoteMd5
                // NEVER triggers a false "upstream updated" re-download on every app launch.
                if (!File.Exists(srcBundle) || new FileInfo(srcBundle).Length < 100000)
                {
                    if (File.Exists(dstIndex) && new FileInfo(dstIndex).Length > 100000)
                    {
                        string dm = ComputeMd5(dstIndex);
                        string fm = File.Exists(md5File) ? File.ReadAllText(md5File).Trim().ToLowerInvariant() : "";
                        if (dm == fm || File.Exists(Path.Combine(_workDir, "cat_patch_state.json")) == false)
                            File.Copy(dstIndex, srcBundle, true);
                    }
                    if (!File.Exists(srcBundle) && !string.IsNullOrEmpty(_packagedIndex) && File.Exists(_packagedIndex))
                        File.Copy(_packagedIndex, srcBundle, true);
                }

                string md5Url = overrideUrl ?? GetActiveSourceUrl();
                bool gotMd5 = false;
                bool hasLocalBundle = File.Exists(srcBundle) && new FileInfo(srcBundle).Length >= 100000;
                bool fastStart = Storage.Settings == null || Storage.Settings.CatFastStart;

                if (fastStart && hasLocalBundle)
                {
                    // 本地已有完整包：先用本地包起服务，远程 md5 放到后台异步比对（新版下次启动生效）
                    gotMd5 = true;
                    StatusText = "使用本地缓存猫源包启动";
                    Storage.Log("Cat fast start: using local bundle, remote md5 check moved to background");
                    StartBackgroundMd5Check(md5Url, srcBundle, md5File);
                }
                else if (!string.IsNullOrEmpty(md5Url))
                {
                    // 非快速启动或本地无缓存：保持原同步校验（8s md5 + 按需下载）
                    try
                    {
                        gotMd5 = await SyncBundleFromRemoteAsync(md5Url, srcBundle, md5File, 8000, false).ConfigureAwait(false);
                    }
                    catch (Exception ex)
                    {
                        Storage.Log("Cat md5 check failed: " + ex.Message);
                    }
                }

                // Fallback to local pristine bundle or packaged offline bundle
                if (!gotMd5)
                {
                    if (!File.Exists(srcBundle) || new FileInfo(srcBundle).Length < 100000)
                    {
                        if (string.IsNullOrEmpty(_packagedIndex) || !File.Exists(_packagedIndex))
                            throw new Exception("猫源代码尚未下载成功，请检查网络后重试");
                        File.Copy(_packagedIndex, srcBundle, true);
                    }
                    StatusText = "使用内置/本地猫源包启动";
                }

                // 2) Produce working copy index.js: verified patched copy (default) or pristine copy (switch off / fallback)
                PerfPatchActive = false;
                bool wantPatch = Storage.Settings != null && Storage.Settings.CatPerfPatch;
                var bundleSem = GetBundleSem();
                await bundleSem.WaitAsync().ConfigureAwait(false);
                try
                {
                    if (wantPatch)
                    {
                        var pr = await CatBundlePatcher.EnsurePatchedAsync(_nodeExe, srcBundle, dstIndex, _workDir).ConfigureAwait(false);
                        PerfPatchActive = pr.ok;
                        Storage.Log("CatPerfPatch active=" + pr.ok + " (" + pr.message + ")");
                    }
                    else
                    {
                        await CatBundlePatcher.EnsureUnpatchedCopyAsync(srcBundle, dstIndex).ConfigureAwait(false);
                        Storage.Log("CatPerfPatch disabled by settings.CatPerfPatch=false, using serial dmGate");
                    }
                }
                finally { bundleSem.Release(); }

                File.WriteAllText(dstRunner,
                    "const path=require('path'),http=require('http'),fs=require('fs');" +
                    "const RUN_DIR=__dirname;process.chdir(RUN_DIR);process.env.NODE_PATH=RUN_DIR;" +
                    "process.env.CATPAW_DB_FILE=path.join(RUN_DIR,'default.db.json');" +
                    "process.env.CATPAW_CUSTOM_SPIDER_DIR=path.join(RUN_DIR,'custom-spiders');" +
                    "process.env.DANMU_DATA_DIR=path.join(RUN_DIR,'danmu');" +
                    "process.env.DANMU_ENV_STORE_FILE=path.join(RUN_DIR,'danmu_env.json');" +
                    "globalThis.catDartServerPort=()=>0;" +
                    // r48 P1-03 (1/2): force every listen() in the bundle (main API server, danmu server,
                    // anything else) onto 127.0.0.1 — the local cat service must never face the LAN.
                    "(function(){var _listen=http.Server.prototype.listen;http.Server.prototype.listen=function(){" +
                    "var a=Array.prototype.slice.call(arguments);try{var hasHost=false,portIdx=-1;" +
                    "for(var i=0;i<a.length;i++){var x=a[i];" +
                    "if(x&&typeof x==='object'&&!Buffer.isBuffer(x)&&!Array.isArray(x)){x.host='127.0.0.1';hasHost=true;}" +
                    "else if(typeof x==='string'&&(x==='0.0.0.0'||x==='::')){a[i]='127.0.0.1';hasHost=true;}" +
                    "else if(typeof x==='number'||(typeof x==='string'&&/^\\d+$/.test(x)))portIdx=i;}" +
                    "if(!hasHost){if(portIdx>=0)a.splice(portIdx+1,0,'127.0.0.1');" +
                    "else if(a.length===1&&typeof a[0]==='function'){return _listen.call(this,0,'127.0.0.1',a[0]);}}}" +
                    "catch(e){}return _listen.apply(this,a);};})();" +
                    // r48 P1-03 (2/2): main API server rejects any request without the per-launch random
                    // token (X-Cat-Token header / Authorization Bearer / ?cat_token= for mpv-fetched URLs).
                    "globalThis.catServerFactory=(h)=>{var TOK=process.env.CAT_HTTP_TOKEN||'';return http.createServer(function(req,res){" +
                    "if(TOK){var hdr='',qt='';try{hdr=String((req.headers&&(req.headers['x-cat-token']||req.headers['authorization']))||'')}catch(e){}" +
                    "try{var u=String(req.url||''),i=u.indexOf('cat_token=');if(i>=0)qt=decodeURIComponent(u.slice(i+10).split('&')[0])}catch(e){}" +
                    "if(hdr!==TOK&&hdr!==('Bearer '+TOK)&&qt!==TOK){res.statusCode=401;res.setHeader('Content-Type','application/json');res.end(JSON.stringify({code:401,msg:'unauthorized'}));return}}" +
                    "h(req,res);});};" +
                    "globalThis.messageToDart=async()=>null;" +
                    "globalThis.__TmnPerfStats={tmnCalls:0,tmnCacheHit:0,tmnJoined:0,tmnNetRuns:0,lxtSet:0,lxtHit:0};" +
                    "try{fs.writeFileSync(path.join(RUN_DIR,'tmn_perf_stats.json'),JSON.stringify(globalThis.__TmnPerfStats))}catch(e){}" +
                    "const __psStT=setInterval(()=>{try{fs.writeFileSync(path.join(RUN_DIR,'tmn_perf_stats.json'),JSON.stringify(globalThis.__TmnPerfStats))}catch(e){}},1000);__psStT.unref();" +
                    "const __psLog=console.log.bind(console);" +
                    "console.log=(...a)=>{const s=String(a[0]||'');if(s.startsWith('[tmn]')||s.startsWith('[baidu]')||s.startsWith('[bdFix]'))return;return __psLog(...a)};" +
                    "process.on('uncaughtException',e=>{try{fs.appendFileSync(path.join(RUN_DIR,'runner_error.log'),String(e.stack||e)+'\\n')}catch{}});" +
                    "(async()=>{const m=require(path.join(RUN_DIR,'index.js'));await m.start({});})().catch(e=>{try{fs.appendFileSync(path.join(RUN_DIR,'runner_error.log'),String(e.stack||e)+'\\n')}catch{}process.exit(1)});\n",
                    new UTF8Encoding(false));

                // Start node on a free port
                for (int attempt = 0; attempt < 4; attempt++)
                {
                    int port = LocalImageServer.GetFreePort(23980 + attempt * 7);
                    StatusText = "启动猫源本地服务...";
                    var psi = new ProcessStartInfo
                    {
                        FileName = _nodeExe,
                        Arguments = "\"" + dstRunner + "\"",
                        WorkingDirectory = _workDir,
                        UseShellExecute = false,
                        CreateNoWindow = true,
                        RedirectStandardOutput = true,
                        RedirectStandardError = true,
                        StandardOutputEncoding = Encoding.UTF8,
                        StandardErrorEncoding = Encoding.UTF8
                    };
                    psi.Environment["DEV_HTTP_PORT"] = port.ToString();
                    psi.Environment["NODE_PATH"] = _workDir;
                    // r48 P1-03: per-launch random token shared only with this node child process
                    _httpToken = Guid.NewGuid().ToString("N") + Guid.NewGuid().ToString("N");
                    psi.Environment["CAT_HTTP_TOKEN"] = _httpToken;

                    var proc = new Process { StartInfo = psi, EnableRaisingEvents = true };
                    StartNodeLogWriter(string.IsNullOrEmpty(SourceId) ? Path.Combine(Storage.LogDir, "cat_node.log") : Path.Combine(Storage.LogDir, "cat_node_" + SourceId + ".log"));
                    proc.OutputDataReceived += (s, e) => EnqueueNodeLog(e.Data);
                    proc.ErrorDataReceived += (s, e) => EnqueueNodeLog(e.Data);
                    proc.Exited += (s, e) =>
                    {
                        try { Storage.Log("Cat node exited pid=" + proc.Id + " exitCode=" + proc.ExitCode); } catch { }
                    };

                    proc.Start();
                    try { File.WriteAllText(Path.Combine(_workDir, "cat_node.pid"), proc.Id.ToString()); } catch { }
                    proc.BeginOutputReadLine();
                    proc.BeginErrorReadLine();
                    _proc = proc;
                    _inited.Clear();
                    _initFlights.Clear();

                    string candidateBase = "http://127.0.0.1:" + port;
                    bool ok = false;
                    var deadline = DateTime.UtcNow.AddSeconds(26);
                    using var hc = new HttpClient { Timeout = TimeSpan.FromSeconds(2) };
                    try { hc.DefaultRequestHeaders.TryAddWithoutValidation("X-Cat-Token", _httpToken); } catch { }
                    while (DateTime.UtcNow < deadline)
                    {
                        if (proc.HasExited) break;
                        try
                        {
                            var resp = await hc.GetAsync(candidateBase + "/check");
                            if (resp.IsSuccessStatusCode)
                            {
                                string txt = await resp.Content.ReadAsStringAsync();
                                if (txt.Contains("run")) { ok = true; break; }
                            }
                        }
                        catch { }
                        await Task.Delay(400);
                    }

                    if (ok)
                    {
                        BaseUrl = candidateBase;
                        Port = port;
                        Running = true;
                        StatusText = "运行中 (127.0.0.1:" + port + ")";
                        bool cfgLoaded = false;
                        for (int cfgTry = 0; cfgTry < 3; cfgTry++)
                        {
                            try
                            {
                                await LoadConfigAsync();
                                cfgLoaded = true;
                                break;
                            }
                            catch (Exception cfgEx)
                            {
                                bool exited = proc.HasExited;
                                Storage.Log("Cat /config attempt " + (cfgTry + 1) + " failed (port=" + port + ", exited=" + exited + "): " + cfgEx.Message);
                                if (exited) break;
                                if (cfgTry < 2)
                                {
                                    StatusText = "猫源接口重试中...";
                                    await Task.Delay(cfgTry == 0 ? 500 : 1500);
                                }
                            }
                        }
                        if (cfgLoaded)
                        {
                            KickOffWarmInit();
                            return;
                        }
                        Running = false;
                        StatusText = "猫源服务重连中...";
                    }

                    Storage.Log("Cat node failed attempt on port " + port + " exited=" + proc.HasExited);
                    try { if (!proc.HasExited) proc.Kill(true); } catch { }
                }

                throw new Exception("猫源本地服务启动超时，请查看日志 " + Path.Combine(Storage.LogDir, "cat_node.log"));
            }
            finally
            {
                _startLock.Release();
            }
        }

        private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, SemaphoreSlim> _bundleSemByDir =
            new System.Collections.Concurrent.ConcurrentDictionary<string, SemaphoreSlim>();
        private int _bgUpdateRunning;

        private SemaphoreSlim GetBundleSem()
        {
            string key = _workDir ?? "";
            return _bundleSemByDir.GetOrAdd(key, _ => new SemaphoreSlim(1, 1));
        }

        private async Task<bool> SyncBundleFromRemoteAsync(string md5Url, string srcBundle, string md5File, int md5TimeoutMs, bool background)
        {
            if (string.IsNullOrEmpty(md5Url)) return false;
            using (var cts = new CancellationTokenSource(md5TimeoutMs))
            {
                if (md5Url.EndsWith(".md5", StringComparison.OrdinalIgnoreCase))
                {
                    string md5Txt = (await HttpUtil.Shared.GetStringAsync(md5Url, cts.Token)).Trim();
                    var m = Regex.Match(md5Txt, @"[0-9a-fA-F]{32}");
                    if (m.Success)
                    {
                        string remoteMd5 = m.Value.ToLowerInvariant();
                        string localBundleMd5 = File.Exists(srcBundle) ? ComputeMd5(srcBundle) : "";
                        if (localBundleMd5 != remoteMd5)
                        {
                            if (!background) StatusText = "正在更新猫源...";
                            string jsUrl = md5Url.Substring(0, md5Url.Length - 4);
                            byte[] bytes;
                            using (var ctsDl = new CancellationTokenSource(25000))
                                bytes = await HttpUtil.Shared.GetByteArrayAsync(jsUrl, ctsDl.Token);
                            string dlMd5 = Convert.ToHexString(MD5.HashData(bytes)).ToLowerInvariant();
                            if (dlMd5 == remoteMd5 && bytes.Length > 100000)
                            {
                                var sem = GetBundleSem();
                                await sem.WaitAsync().ConfigureAwait(false);
                                try
                                {
                                    string tmpBundle = srcBundle + "." + Guid.NewGuid().ToString("N") + ".tmp";
                                    await File.WriteAllBytesAsync(tmpBundle, bytes).ConfigureAwait(false);
                                    File.Move(tmpBundle, srcBundle, true);
                                    File.WriteAllText(md5File, remoteMd5);
                                }
                                finally { sem.Release(); }
                                Storage.Log(background
                                    ? "Cat background bundle updated to md5=" + remoteMd5 + " (下次启动生效)"
                                    : "Cat pristine bundle updated to md5=" + remoteMd5);
                            }
                            else Storage.Log("Cat md5 mismatch dl=" + dlMd5 + " expect=" + remoteMd5);
                        }
                    }
                }
                else
                {
                    byte[] bytes = await HttpUtil.Shared.GetByteArrayAsync(md5Url, cts.Token);
                    string h = Convert.ToHexString(MD5.HashData(bytes)).ToLowerInvariant();
                    string localBundleMd5 = File.Exists(srcBundle) ? ComputeMd5(srcBundle) : "";
                    if (h != localBundleMd5 && bytes.Length > 100000)
                    {
                        var sem = GetBundleSem();
                        await sem.WaitAsync().ConfigureAwait(false);
                        try
                        {
                            string tmpBundle = srcBundle + "." + Guid.NewGuid().ToString("N") + ".tmp";
                            await File.WriteAllBytesAsync(tmpBundle, bytes).ConfigureAwait(false);
                            File.Move(tmpBundle, srcBundle, true);
                            File.WriteAllText(md5File, h);
                        }
                        finally { sem.Release(); }
                        if (background) Storage.Log("Cat background bundle updated (non-md5 url, 下次启动生效)");
                    }
                }
            }
            return File.Exists(srcBundle) && new FileInfo(srcBundle).Length > 100000;
        }

        private void StartBackgroundMd5Check(string md5Url, string srcBundle, string md5File)
        {
            if (string.IsNullOrEmpty(md5Url)) return;
            if (Interlocked.CompareExchange(ref _bgUpdateRunning, 1, 0) != 0) return;
            _ = Task.Run(async () =>
            {
                try
                {
                    await Task.Delay(1500).ConfigureAwait(false);
                    await SyncBundleFromRemoteAsync(md5Url, srcBundle, md5File, 12000, true).ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    Storage.Log("Cat background md5 check skipped: " + ex.Message);
                }
                finally
                {
                    Interlocked.Exchange(ref _bgUpdateRunning, 0);
                }
            });
        }

        private static string ComputeMd5(string file)
        {
            using var fs = File.OpenRead(file);
            return Convert.ToHexString(MD5.HashData(fs)).ToLowerInvariant();
        }

        // r48 P1-03: cat node now only speaks to this process. Every C# -> node HTTP call carries
        // the per-launch random token (X-Cat-Token header); the node runner rejects anything else.
        // mpv-facing stream/danmaku URLs rewritten from relative paths carry ?cat_token= instead.
        private HttpRequestMessage CatReq(string url, HttpMethod method = null, HttpContent content = null)
        {
            var req = new HttpRequestMessage(method ?? HttpMethod.Get, url);
            if (content != null) req.Content = content;
            try { req.Headers.TryAddWithoutValidation("X-Cat-Token", _httpToken); } catch { }
            return req;
        }

        private string WithCatToken(string url)
        {
            if (string.IsNullOrEmpty(url) || string.IsNullOrEmpty(_httpToken)) return url;
            return url + (url.Contains('?') ? "&" : "?") + "cat_token=" + Uri.EscapeDataString(_httpToken);
        }

        // r48b: token-protect any URL that points at OUR OWN cat host — spiders may return proxy
        // links as absolute loopback URLs (they know DEV_HTTP_PORT). No-op for real media hosts.
        private string EnsureCatToken(string url)
        {
            if (string.IsNullOrEmpty(url) || string.IsNullOrEmpty(_httpToken) || url.Contains("cat_token=", StringComparison.OrdinalIgnoreCase)) return url;
            try
            {
                if (Uri.TryCreate(url, UriKind.Absolute, out var u)
                    && (string.Equals(u.Host, "127.0.0.1", StringComparison.OrdinalIgnoreCase)
                        || string.Equals(u.Host, "localhost", StringComparison.OrdinalIgnoreCase))
                    && u.Port == Port)
                {
                    return WithCatToken(url);
                }
            }
            catch { }
            return url;
        }

        public async Task LoadConfigAsync()
        {
            using var cts = new CancellationTokenSource(12000);
            using var cfgResp = await HttpUtil.Shared.SendAsync(CatReq(BaseUrl + "/config"), cts.Token);
            cfgResp.EnsureSuccessStatusCode();
            string txt = await cfgResp.Content.ReadAsStringAsync(cts.Token);
            using var doc = JsonDocument.Parse(txt);
            var list = new List<CatSite>();
            if (doc.RootElement.TryGetProperty("video", out var video) && video.TryGetProperty("sites", out var sites) && sites.ValueKind == JsonValueKind.Array)
            {
                foreach (var s in sites.EnumerateArray())
                {
                    string rawName = JsonExt.Str(s, "name");
                    string key = JsonExt.Str(s, "key");
                    string api = JsonExt.Str(s, "api");
                    if (string.IsNullOrEmpty(api)) continue;
                    string clean = CleanSiteName(rawName);
                    string sub = SubTagOf(rawName);

                    bool isMeta = clean == "豆瓣" || clean == "配置" || clean == "更新" || key == "nodejs_douban" || key == "nodejs_upinfo" || key == "nodejs_baseset";
                    bool isPersonal = clean.Contains("我的") || key == "nodejs_mycloud";
                    if (isMeta || isPersonal) continue;

                    bool isSearchAgg = clean.Contains("搜") || clean.StartsWith("TG") || key == "nodejs_jjsou" || key == "nodejs_pikasou" || key == "nodejs_quanpansou" || key == "nodejs_pansou" || key == "nodejs_tgchannel" || key == "nodejs_tgsou";
                    bool isCloud = sub.Contains("网盘");
                    string group = isCloud ? "netfree" : "ol";

                    bool defaultSearch = group == "netfree" && !isSearchAgg;
                    bool fallbackSearch = group == "ol" && !isSearchAgg && !sub.Contains("分享") && !clean.Contains("豆瓣");
                    list.Add(new CatSite
                    {
                        Key = key,
                        RawName = rawName,
                        CleanName = clean,
                        SubTag = sub,
                        ApiPath = api.StartsWith("http") ? new Uri(api).PathAndQuery : api,
                        Group = group,
                        DefaultSearch = defaultSearch,
                        FallbackSearch = fallbackSearch
                    });
                }
            }
            Sites = list;
            Storage.Log("Cat /config loaded sites=" + list.Count + " defaultSearch=" + list.Count(x => x.DefaultSearch));
        }

        private static readonly Regex ReNonAlnumCn = new Regex(@"[^\u4e00-\u9fa5a-zA-Z0-9]", RegexOptions.Compiled);
        private static readonly Regex ReDigitOnly = new Regex(@"^\d+$", RegexOptions.Compiled);
        private static readonly Regex ReEpText = new Regex(@"(\d+)\s*集", RegexOptions.Compiled);
        private static readonly Regex ReEpCnNum = new Regex(@"第\s*(\d+)\s*集", RegexOptions.Compiled);
        private static readonly Regex ReEOnly = new Regex(@"^E(\d+)$", RegexOptions.Compiled | RegexOptions.IgnoreCase);
        private static readonly Regex ReSeasonEp = new Regex(@"(?i)S\d{1,2}[\s._\-]*E\s*(\d{1,4})(?!\d)", RegexOptions.Compiled);
        private static readonly Regex ReEPrefix = new Regex(@"(?i)(?:^|[\s._\-\[\(])E\s*(\d{1,4})(?!\d)", RegexOptions.Compiled);
        private static readonly Regex ReLeadNum = new Regex(@"^(\d{1,3})(?:\s|第|[集话.]|$)", RegexOptions.Compiled);
        private static readonly Regex ReHtmlTag = new Regex(@"<[^>]+>", RegexOptions.Compiled);
        private static readonly Regex ReHttpUrl = new Regex(@"https?://[^\s,""<>\\]+", RegexOptions.Compiled | RegexOptions.IgnoreCase);

        public static string CleanSiteName(string raw)
        {
            if (string.IsNullOrWhiteSpace(raw)) return "站点";
            string p0 = raw.Split('|')[0];
            string s = ReNonAlnumCn.Replace(p0, "");
            return string.IsNullOrEmpty(s) ? "站点" : s;
        }

        private static string SubTagOf(string raw)
        {
            if (string.IsNullOrWhiteSpace(raw)) return "";
            var parts = raw.Split('|');
            return parts.Length >= 2 ? ReNonAlnumCn.Replace(parts[1], "") : "";
        }

        public List<CatSite> GetSitesForSource(SourceConfig src)
        {
            // Each CatHost instance belongs to ONE source's bundle; never lend its site list to another cat source.
            if (src != null && !string.IsNullOrEmpty(SourceId) && !string.Equals(src.Id, SourceId, StringComparison.Ordinal)) return new List<CatSite>();
            return Sites;
        }

        private static readonly HashSet<string> ShortDramaNames = new HashSet<string>(StringComparer.Ordinal) { "红果", "星芽", "小马", "火龙", "小喜", "红果短剧" };

        public static bool IsShortDramaSite(CatSite s)
        {
            if (s == null) return true;
            if (ShortDramaNames.Contains(s.CleanName)) return true;
            return s.CleanName.Contains("短剧") || s.SubTag.Contains("短剧");
        }

        public List<CatSite> GetOnlineSearchSites(SourceConfig src)
        {
            return GetSitesForSource(src).Where(s => s.Group == "ol" && s.FallbackSearch && !IsShortDramaSite(s) && (src == null || src.EnabledSites == null || src.EnabledSites.Contains(s.Key))).ToList();
        }

        public List<CatSite> GetDefaultSearchSites(SourceConfig src)
        {
            var all = GetSitesForSource(src);
            // When user explicitly picked a custom list, honor it for search; otherwise default netfree non-aggregator sites
            if (src != null && src.EnabledSites != null)
            {
                return all.Where(s => src.EnabledSites.Contains(s.Key) && s.Group == "netfree").ToList();
            }
            return all.Where(s => s.DefaultSearch).ToList();
        }

        private readonly System.Collections.Concurrent.ConcurrentDictionary<string, System.Lazy<Task<bool>>> _initFlights =
            new System.Collections.Concurrent.ConcurrentDictionary<string, System.Lazy<Task<bool>>>();

        public Task WarmTask { get; private set; } = Task.CompletedTask;
        public long LastWarmInitMs { get; private set; } = 0;
        private volatile bool _warmScheduled = false;

        // r53: 熔断键 = 源|站点（两个猫源里的同名站点互不影响）
        private string BreakerKey(CatSite site) => (SourceId ?? "") + "|" + (site != null ? site.Key : "");
        public bool IsSiteSearchSkipped(CatSite site) => SiteBreaker.IsSearchSkipped(BreakerKey(site));

        private Task<bool> EnsureSiteInitAsync(CatSite site, bool userInitiated = false)
        {
            lock (_inited)
            {
                if (_inited.Contains(site.Key)) return Task.FromResult(true);
            }
            // r53: 连续初始化失败的站点在熔断期内不再发请求（搜索/预热直接当失败，不占时间）；
            // 用户主动打开详情、播放、站点首页（userInitiated）不受限——相当于冷却后的放行重试。
            if (!userInitiated && SiteBreaker.IsInitSkipped(BreakerKey(site))) return Task.FromResult(false);
            var lazy = _initFlights.GetOrAdd(site.Key, k => new System.Lazy<Task<bool>>(() => DoInitSiteAsync(site), LazyThreadSafetyMode.ExecutionAndPublication));
            Task<bool> t = lazy.Value;
            t.ContinueWith(x =>
            {
                if (x.IsFaulted || x.IsCanceled || !x.Result)
                    _initFlights.TryRemove(site.Key, out System.Lazy<Task<bool>> _);
            }, System.Threading.CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
            return t;
        }

        private async Task<bool> DoInitSiteAsync(CatSite site)
        {
            try
            {
                using var cts = new CancellationTokenSource(3500);
                var content = new StringContent("{}", Encoding.UTF8, "application/json");
                var resp = await HttpUtil.Shared.SendAsync(CatReq(BaseUrl + site.ApiPath + "/init", HttpMethod.Post, content), cts.Token);
                if (resp.IsSuccessStatusCode)
                {
                    lock (_inited) { _inited.Add(site.Key); }
                    SiteBreaker.RecordInitOk(BreakerKey(site));
                    return true;
                }
                SiteBreaker.RecordInitFail(BreakerKey(site), site.CleanName);
                return false;
            }
            catch (Exception ex)
            {
                Storage.Log("Cat init fail " + site.CleanName + ": " + ex.Message);
                SiteBreaker.RecordInitFail(BreakerKey(site), site.CleanName);
                return false;
            }
        }

        private void KickOffWarmInit()
        {
            if (_warmScheduled) return;
            _warmScheduled = true;
            WarmTask = Task.Run(async () =>
            {
                var sw = Stopwatch.StartNew();
                try
                {
                    // r48d P2-11: warm-init must use THIS host's own source config. FirstOrDefault picked
                    // the first cat source for every CatHost instance, so the 2nd+ cat source warmed 0 sites.
                    var catSrc = Storage.Settings.Sources.FirstOrDefault(s => s.Kind == "cat" && s.Id == SourceId)
                              ?? Storage.Settings.Sources.FirstOrDefault(s => s.Kind == "cat" && s.On);
                    if (catSrc == null || !Running) return;
                    var sites = GetDefaultSearchSites(catSrc).ToList();
                    using var sem = new SemaphoreSlim(12);
                    int okCnt = 0;
                    var tasks = sites.Select(async s =>
                    {
                        await sem.WaitAsync().ConfigureAwait(false);
                        try { if (await EnsureSiteInitAsync(s)) System.Threading.Interlocked.Increment(ref okCnt); }
                        finally { sem.Release(); }
                    }).ToList();
                    await Task.WhenAll(tasks).ConfigureAwait(false);
                    sw.Stop();
                    LastWarmInitMs = sw.ElapsedMilliseconds;
                    Storage.Log($"Cat warm-init done: {okCnt}/{sites.Count} in {LastWarmInitMs}ms");
                }
                catch (Exception ex) { Storage.Log("Cat warm-init err: " + ex.Message); }
            });
        }

        public async Task<List<UnifiedItem>> SearchSiteAsync(SourceConfig src, CatSite site, string wd, int timeoutMs = 16000, CancellationToken ct = default)
        {
            var r = await SearchSiteStatusAsync(src, site, wd, timeoutMs, ct);
            return r.items;
        }

        public async Task<(List<UnifiedItem> items, bool failed)> SearchSiteStatusAsync(SourceConfig src, CatSite site, string wd, int timeoutMs = 16000, CancellationToken ct = default)
        {
            string cacheKey = src.Id + "|" + site.Key + "|" + wd;
            if (_searchCache.TryGetValue(cacheKey, out var cached) && (DateTime.UtcNow - cached.at).TotalSeconds < 90)
                return (cached.items, false);

            if (!Running) await EnsureStartedAsync();
            var res = new List<UnifiedItem>();
            try
            {
                // r48d P1-09: site init and search get SEPARATE budgets. One shared 3.5s token meant a
                // cold site's init could eat the whole budget and the search request never fired (nine
                // sites canceled at once on a cold first detail open). Warm-init state is cached, so
                // only the first search after launch pays the init wait.
                Task<bool> initT = EnsureSiteInitAsync(site);
                if (!initT.IsCompletedSuccessfully)
                {
                    using var initCts = new CancellationTokenSource(3500);
                    using var initLinked = CancellationTokenSource.CreateLinkedTokenSource(ct, initCts.Token);
                    try
                    {
                        if (!await initT.WaitAsync(initLinked.Token).ConfigureAwait(false)) return (res, true);
                    }
                    catch (OperationCanceledException) when (!ct.IsCancellationRequested) { return (res, true); }
                }
                using var timeoutCts = new CancellationTokenSource(timeoutMs);
                using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, timeoutCts.Token);
                // init was awaited above with its own budget; by here the flight is completed (or failed fast)
                if (!await EnsureSiteInitAsync(site).ConfigureAwait(false)) return (res, true);
                string body = JsonSerializer.Serialize(new { wd = wd, page = 1 });
                using var content = new StringContent(body, Encoding.UTF8, "application/json");
                using var resp = await HttpUtil.Shared.SendAsync(CatReq(BaseUrl + site.ApiPath + "/search", HttpMethod.Post, content), linked.Token).ConfigureAwait(false);
                if (!resp.IsSuccessStatusCode) { SiteBreaker.RecordSearchFail(BreakerKey(site), site.CleanName); return (res, true); }
                string txt = await resp.Content.ReadAsStringAsync(linked.Token).ConfigureAwait(false);
                using var doc = JsonDocument.Parse(txt);
                if (!doc.RootElement.TryGetProperty("list", out var arr) || arr.ValueKind != JsonValueKind.Array) return (res, false);

                foreach (var v in arr.EnumerateArray())
                {
                    string vid = JsonExt.Str(v, "vod_id");
                    string name = JsonExt.Str(v, "vod_name");
                    if (string.IsNullOrEmpty(vid) || string.IsNullOrEmpty(name)) continue;
                    string pic = JsonExt.Str(v, "vod_pic");
                    if (!string.IsNullOrEmpty(pic) && pic.StartsWith("//")) pic = "https:" + pic;
                    string rem = JsonExt.Str(v, "vod_remarks");
                    bool isMovie = rem.Contains("正片") || rem.Contains("HD") || (!ReEpText.IsMatch(rem) && !name.Contains("季") && !name.Contains("更新"));
                    int totalEp = 1;
                    var mEp = ReEpText.Match(rem);
                    if (mEp.Success) { int.TryParse(mEp.Groups[1].Value, out totalEp); isMovie = false; }
                    if (totalEp <= 1 && name.Contains("第")) isMovie = false;

                    res.Add(new UnifiedItem
                    {
                        Key = src.Id + "|" + site.Key + "|" + vid,
                        Title = name,
                        Name = name,
                        Pic = AppServices.Img.ProxyUrl(pic),
                        Poster = AppServices.Img.ProxyUrl(pic),
                        Backdrop = AppServices.Img.ProxyUrl(pic),
                        Sub = rem,
                        Rem = rem,
                        Year = JsonExt.Str(v, "vod_year"),
                        Badge = rem,
                        Kind = isMovie ? "movie" : "series",
                        TotalEp = Math.Max(1, totalEp),
                        SourceId = src.Id,
                        SiteKey = site.Key,
                        SiteName = site.CleanName,
                        SiteGroup = site.Group,
                        VodId = vid,
                        Cat = ""
                    });
                }
                if (_searchCache.Count > 256)
                {
                    var cutoff = DateTime.UtcNow.AddSeconds(-90);
                    foreach (var kv in _searchCache)
                        if (kv.Value.at < cutoff) _searchCache.TryRemove(kv.Key, out _);
                }
                _searchCache[cacheKey] = (DateTime.UtcNow, res);
                SiteBreaker.RecordSearchOk(BreakerKey(site));
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                // r53: 调用方取消（用户换了关键词）会走上面重新抛出，到这里的都是站点自己的问题
                //（内部超时、HTTP 错误、返回坏数据），计入熔断。日志不再写搜索词。
                Storage.Log("Cat search err " + site.CleanName + ": " + ex.Message);
                SiteBreaker.RecordSearchFail(BreakerKey(site), site.CleanName);
                return (res, true);
            }
            return (res, false);
        }

        private readonly SemaphoreSlim _dmGate = new SemaphoreSlim(1, 1);

        public async Task<VodDetail> DetailSiteAsync(CatSite site, string vodId, int timeoutMs = 20000, CancellationToken ct = default)
        {
            if (!Running) await EnsureStartedAsync();
            string api = BaseUrl + site.ApiPath;
            if (!await EnsureSiteInitAsync(site, userInitiated: true).WaitAsync(ct).ConfigureAwait(false)) throw new Exception("站点初始化失败：" + site.CleanName);

            bool legacy = UseLegacyDmGate;
            var gate = legacy ? _dmGate : _detailGate;
            // Semaphore queue wait uses ONLY caller cancellation; per-request timeout starts AFTER slot acquired.
            await gate.WaitAsync(ct).ConfigureAwait(false);
            JsonElement? first = null;
            try
            {
                using var timeoutCts = new CancellationTokenSource(timeoutMs);
                using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, timeoutCts.Token);
                // One single body carrying both id (string) and ids (string[]) — verified compatible with all cat bridges
                string vidJson = JsonSerializer.Serialize(vodId);
                string payload = "{\"id\":" + vidJson + ",\"ids\":[" + vidJson + "]}";
                using var content = new StringContent(payload, Encoding.UTF8, "application/json");
                using var resp = await HttpUtil.Shared.SendAsync(CatReq(api + "/detail", HttpMethod.Post, content), linked.Token).ConfigureAwait(false);
                if (resp.IsSuccessStatusCode)
                {
                    string txt = await resp.Content.ReadAsStringAsync(linked.Token).ConfigureAwait(false);
                    using var doc = JsonDocument.Parse(txt);
                    if (doc.RootElement.TryGetProperty("list", out var arr) && arr.ValueKind == JsonValueKind.Array && arr.GetArrayLength() > 0)
                        first = arr[0].Clone();
                }
            }
            catch (OperationCanceledException) { throw; }
            catch { }
            finally { gate.Release(); }
            if (!first.HasValue) throw new Exception(site.CleanName + " 详情解析为空");

            var d = first.Value;
            var vd = new VodDetail
            {
                VodId = JsonExt.Str(d, "vod_id") is string s && !string.IsNullOrEmpty(s) ? s : vodId,
                Name = JsonExt.Str(d, "vod_name"),
                Pic = JsonExt.Str(d, "vod_pic"),
                Remarks = JsonExt.Str(d, "vod_remarks"),
                Intro = ReHtmlTag.Replace(JsonExt.Str(d, "vod_content") != "" ? JsonExt.Str(d, "vod_content") : JsonExt.Str(d, "vod_blurb"), "").Trim(),
                Actor = JsonExt.Str(d, "vod_actor"),
                Year = JsonExt.Str(d, "vod_year")
            };

            string playFrom = JsonExt.Str(d, "vod_play_from");
            string playUrl = JsonExt.Str(d, "vod_play_url");
            if (!string.IsNullOrEmpty(playUrl))
            {
                string[] froms = string.IsNullOrEmpty(playFrom) ? new[] { "线路1" } : playFrom.Split("$$$");
                string[] urls = playUrl.Split("$$$");
                for (int i = 0; i < Math.Max(froms.Length, urls.Length); i++)
                {
                    string flag = i < froms.Length ? froms[i] : (i < urls.Length ? "线路" + (i + 1) : "线路");
                    string uStr = i < urls.Length ? urls[i] : "";
                    var line = new RawLine { Flag = flag, Name = flag, IsFree = flag.Contains("免登") };
                    var seenPid = new HashSet<string>(StringComparer.Ordinal);
                    foreach (var seg in uStr.Split('#', StringSplitOptions.RemoveEmptyEntries))
                    {
                        int dIdx = seg.IndexOf('$');
                        string epName = dIdx >= 0 ? seg.Substring(0, dIdx) : ("第" + (line.Eps.Count + 1) + "集");
                        string pid = dIdx >= 0 ? seg.Substring(dIdx + 1) : seg;
                        // r50: 同一 playId 在一个播放组里出现两次（站点把多组拼一起）只算一次，防集数虚标
                        if (!seenPid.Add(pid)) continue;
                        // r50: 预告/花絮/特典不是正片集数——不剔除会虚增集数，劫持"集数最多档"资格与显示排序
                        if (IsExtraEpName(epName)) continue;
                        line.Eps.Add(new RawEp { Name = epName, PlayId = pid, Number = EpNumberText(epName, line.Eps.Count + 1) });
                    }
                    if (line.Eps.Count > 0) vd.Lines.Add(line);
                }
            }
            // Also support alternative playlists format
            if (vd.Lines.Count == 0 && d.TryGetProperty("playlists", out var pls) && pls.ValueKind == JsonValueKind.Array)
            {
                foreach (var p in pls.EnumerateArray())
                {
                    string name = JsonExt.Str(p, "name");
                    if (string.IsNullOrEmpty(name)) name = JsonExt.Str(p, "flag");
                    var line = new RawLine { Flag = name, Name = name, IsFree = name.Contains("免登") };
                    if (p.TryGetProperty("urls", out var uarr) && uarr.ValueKind == JsonValueKind.Array)
                    {
                        int idx = 1;
                        foreach (var u in uarr.EnumerateArray())
                        {
                            string us = u.ValueKind == JsonValueKind.String ? u.GetString() : JsonExt.Str(u, "url");
                            if (string.IsNullOrWhiteSpace(us)) continue;
                            line.Eps.Add(new RawEp { Name = "第" + idx + "集", PlayId = us, Number = idx.ToString() });
                            idx++;
                        }
                    }
                    if (line.Eps.Count > 0) vd.Lines.Add(line);
                }
            }
            return vd;
        }

        // r50: 播放列表里的「预告/花絮/特典/幕后/广告/菜单」等不是正片集数——混进集数列表会虚增集数，
        // 劫持"集数最多档"资格与显示排序，也把不存在的"第5集"标到电影上。
        internal static bool IsExtraEpName(string name)
        {
            if (string.IsNullOrWhiteSpace(name)) return false;
            string s = name.Trim().ToLowerInvariant();
            if (s.Length == 0) return false;
            if (s.Contains("预告") || s.Contains("片花") || s.Contains("花絮") || s.Contains("幕后")
                || s.Contains("特典") || s.Contains("先导") || s.Contains("广告") || s.Contains("菜单")
                || s.Contains("合集") || s.Contains("访问")) return true;
            if (s == "特别篇" || s.StartsWith("特别篇") || s == "sp" || s.StartsWith("sp ")) return true;
            if (Regex.IsMatch(s, @"^(pv|trailer|teaser|extra|extras|sample|menu|ost|cm)([\s\-_.0-9]*)?$")) return true;
            return false;
        }

        public static string EpNumberText(string name, int fallbackIdx)
        {
            if (string.IsNullOrWhiteSpace(name)) return fallbackIdx.ToString();
            string s = name.Trim();
            if (ReDigitOnly.IsMatch(s)) return s;
            var m = ReEpCnNum.Match(s);
            if (m.Success) return m.Groups[1].Value;
            string clean = Regex.Replace(s, @"\s*\[[^\]]*\]\s*$", "").Trim();
            clean = Regex.Replace(clean, @"\.(mp4|mkv|avi|ts|mov|flv|wmv|m4v)$", "", RegexOptions.IgnoreCase).Trim();
            var ms = ReSeasonEp.Match(clean);
            if (ms.Success) return ms.Groups[1].Value;
            var me = ReEPrefix.Match(clean);
            if (me.Success) return me.Groups[1].Value;
            var ml = ReLeadNum.Match(clean);
            if (ml.Success) return ml.Groups[1].Value;
            var m2 = ReEOnly.Match(clean);
            if (m2.Success) return m2.Groups[1].Value;
            return clean.Length <= 5 ? clean : fallbackIdx.ToString();
        }

        public async Task<ResolvedPlay> PlaySiteAsync(CatSite site, string flag, string playId, int timeoutMs = 30000, string vodIdForDm = null, CancellationToken ct = default, bool forProbe = false)
        {
            if (!Running) await EnsureStartedAsync();
            if (!await EnsureSiteInitAsync(site, userInitiated: !forProbe).WaitAsync(ct).ConfigureAwait(false)) throw new Exception("站点初始化失败");
            string api = BaseUrl + site.ApiPath;
            string body = JsonSerializer.Serialize(new { flag = flag, id = playId });

            if (UseLegacyDmGate)
            {
                await _dmGate.WaitAsync(ct).ConfigureAwait(false);
                try
                {
                    // Legacy unpatched bundle clears Lxt on /detail -> refresh inside global lock before /play.
                    if (!string.IsNullOrEmpty(vodIdForDm) && !ct.IsCancellationRequested)
                    {
                        try
                        {
                            using var dCts = new CancellationTokenSource(Math.Max(1500, Math.Min(7000, timeoutMs - 1000)));
                            using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, dCts.Token);
                            string dPayload = "{\"id\":" + JsonSerializer.Serialize(vodIdForDm) + ",\"ids\":[" + JsonSerializer.Serialize(vodIdForDm) + "]}";
                            using var dContent = new StringContent(dPayload, Encoding.UTF8, "application/json");
                            using var dResp = await HttpUtil.Shared.SendAsync(CatReq(api + "/detail", HttpMethod.Post, dContent), linked.Token).ConfigureAwait(false);
                            _ = await dResp.Content.ReadAsStringAsync(linked.Token).ConfigureAwait(false);
                        }
                        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
                        catch (Exception dex) { Storage.Log("Pre-play dm detail refresh skipped: " + dex.Message); }
                    }
                    var (lrp, _) = await PostPlayCoreAsync(site, body, timeoutMs, ct).ConfigureAwait(false);
                    return lrp;
                }
                finally { _dmGate.Release(); }
            }

            // Patched mode: Lxt is scoped & persistent across sites, so /play goes DIRECTLY with zero pre-detail and zero global lock.
            var (rp, noDanmu) = await PostPlayCoreAsync(site, body, timeoutMs, ct).ConfigureAwait(false);

            // Lazy fallback ONLY when play lacks danmaku metadata (e.g. cold resume from history where /detail wasn't run for this site):
            // warm Lxt for THIS spider via per-site lock (once per vod per 30s — one /detail populates ALL episodes of that vod) then retry /play once.
            if (!noDanmu && string.IsNullOrEmpty(rp.DanmakuUrl) && !string.IsNullOrEmpty(vodIdForDm) && !ct.IsCancellationRequested)
            {
                string warmKey = site.ApiPath + "|" + vodIdForDm;
                long nowMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
                bool recentlyWarmed = _dmWarmAt.TryGetValue(warmKey, out long wt) && (nowMs - wt) < 30000;
                if (!recentlyWarmed)
                {
                    var sem = _dmRefreshLocks.GetOrAdd(site.ApiPath, _ => new SemaphoreSlim(1, 1));
                    await sem.WaitAsync(ct).ConfigureAwait(false);
                    bool didWarm = false;
                    try
                    {
                        nowMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
                        if (!_dmWarmAt.TryGetValue(warmKey, out wt) || (nowMs - wt) >= 30000)
                        {
                            using var dCts = new CancellationTokenSource(Math.Max(1500, Math.Min(8000, timeoutMs)));
                            using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, dCts.Token);
                            string dPayload = "{\"id\":" + JsonSerializer.Serialize(vodIdForDm) + ",\"ids\":[" + JsonSerializer.Serialize(vodIdForDm) + "]}";
                            using var dContent = new StringContent(dPayload, Encoding.UTF8, "application/json");
                            using var dResp = await HttpUtil.Shared.SendAsync(CatReq(api + "/detail", HttpMethod.Post, dContent), linked.Token).ConfigureAwait(false);
                            _ = await dResp.Content.ReadAsStringAsync(linked.Token).ConfigureAwait(false);
                            _dmWarmAt[warmKey] = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
                            didWarm = true;
                        }
                    }
                    catch (OperationCanceledException) when (ct.IsCancellationRequested)
                    {
                        sem.Release();
                        throw;
                    }
                    catch (Exception dex) { Storage.Log("Lazy dm detail warm skipped: " + dex.Message); }
                    finally { sem.Release(); }

                    if (didWarm)
                    {
                        var (rp2, _) = await PostPlayCoreAsync(site, body, timeoutMs, ct).ConfigureAwait(false);
                        return rp2;
                    }
                }
            }
            return rp;
        }

        private async Task<(ResolvedPlay rp, bool noDanmu)> PostPlayCoreAsync(CatSite site, string body, int timeoutMs, CancellationToken ct)
        {
            string api = BaseUrl + site.ApiPath;
            string txt;
            string flagForLog = "";
            try { using var bdoc = JsonDocument.Parse(body); flagForLog = JsonExt.Str(bdoc.RootElement, "flag"); } catch { }

            using (var cts = new CancellationTokenSource(timeoutMs))
            using (var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, cts.Token))
            using (var content = new StringContent(body, Encoding.UTF8, "application/json"))
            using (var resp = await HttpUtil.Shared.SendAsync(CatReq(api + "/play", HttpMethod.Post, content), linked.Token).ConfigureAwait(false))
            {
                txt = await resp.Content.ReadAsStringAsync(linked.Token).ConfigureAwait(false);
                if (!resp.IsSuccessStatusCode)
                    throw new Exception("解析失败 HTTP " + (int)resp.StatusCode + ": " + ExtractMsg(txt));
            }

            using var doc = JsonDocument.Parse(txt);
            var root = doc.RootElement;
            string urlRaw = JsonExt.Str(root, "url");
            int parseFlag = JsonExt.Int(root, "parse", 0);
            var rp = new ResolvedPlay { ParseFlag = parseFlag == 1 };

            // Extract http(s) URL (handles "原画,http://..." prefix)
            string cleanUrl = ExtractHttpUrl(urlRaw);
            if (string.IsNullOrEmpty(cleanUrl) && urlRaw.TrimStart().StartsWith("/"))
                cleanUrl = BaseUrl + urlRaw.Trim();
            if (string.IsNullOrEmpty(cleanUrl))
                throw new Exception("播放地址为空：" + ExtractMsg(txt));

            // r48b fix: spiders may return proxy URLs as ABSOLUTE loopback URLs (the node bundle
            // knows its own port). Any URL pointing at our own cat host must carry the launch
            // token, otherwise mpv/probe gets 401 and the stream/probe dies.
            rp.Url = EnsureCatToken(cleanUrl);
            bool noDanmu = false;

            // Source-supplied danmaku proxy URL from extra.danmaku / danmu / danmuku (or top-level), skip nodanmu
            JsonDocument extraDoc = null;
            try
            {
                JsonElement exObj = default;
                bool haveEx = false;
                if (root.TryGetProperty("extra", out var exElRaw))
                {
                    if (exElRaw.ValueKind == JsonValueKind.Object) { exObj = exElRaw; haveEx = true; }
                    else if (exElRaw.ValueKind == JsonValueKind.String)
                    {
                        string rawS = exElRaw.GetString() ?? "";
                        if (rawS.TrimStart().StartsWith("{"))
                        {
                            extraDoc = JsonDocument.Parse(rawS);
                            exObj = extraDoc.RootElement;
                            haveEx = true;
                        }
                    }
                }
                if (haveEx && exObj.TryGetProperty("nodanmu", out var ndEl))
                {
                    if (ndEl.ValueKind == JsonValueKind.True) noDanmu = true;
                    else if (string.Equals(ndEl.ToString(), "true", StringComparison.OrdinalIgnoreCase)) noDanmu = true;
                }
                string dmUrl = haveEx ? ExtractDmUrlFrom(exObj) : "";
                if (string.IsNullOrEmpty(dmUrl)) dmUrl = ExtractDmUrlFrom(root);
                if (!noDanmu && !string.IsNullOrEmpty(dmUrl))
                {
                    if (dmUrl.StartsWith("/")) dmUrl = WithCatToken(BaseUrl.TrimEnd('/') + dmUrl);
                    if (dmUrl.StartsWith("http", StringComparison.OrdinalIgnoreCase)) rp.DanmakuUrl = EnsureCatToken(dmUrl);
                }
                Storage.Log($"PlaySite flag={flagForLog} dm={(string.IsNullOrEmpty(rp.DanmakuUrl) ? "none" : "ok")}");
            }
            catch (Exception dmEx) { Storage.Log("Parse extra danmaku err: " + dmEx.Message); }
            finally { extraDoc?.Dispose(); }

            if (root.TryGetProperty("header", out var hEl))
            {
                if (hEl.ValueKind == JsonValueKind.Object)
                {
                    foreach (var p in hEl.EnumerateObject())
                    {
                        string v = p.Value.ValueKind == JsonValueKind.String ? p.Value.GetString() : p.Value.ToString();
                        if (!string.IsNullOrWhiteSpace(v)) rp.Headers[p.Name] = v;
                    }
                }
                else if (hEl.ValueKind == JsonValueKind.String)
                {
                    string hs = hEl.GetString() ?? "";
                    foreach (Match m in Regex.Matches(hs, @"([^&;=]+)=([^&]+)"))
                    {
                        if (m.Groups[1].Value.Trim().Length > 1) rp.Headers[m.Groups[1].Value.Trim()] = m.Groups[2].Value.Trim();
                    }
                }
            }

            // Optional external subtitles
            string sub = JsonExt.Str(root, "subtitle");
            if (!string.IsNullOrEmpty(sub) && sub.StartsWith("http")) rp.Subtitles.Add(new SubTitleItem { Name = "源字幕", Url = sub });
            return (rp, noDanmu);
        }

        private static string ExtractDmUrlFrom(JsonElement obj)
        {
            if (obj.ValueKind != JsonValueKind.Object) return "";
            foreach (string k in new string[] { "danmaku", "danmuku", "danmu" })
            {
                if (obj.TryGetProperty(k, out var v) && v.ValueKind == JsonValueKind.String)
                {
                    string s = (v.GetString() ?? "").Trim();
                    if (s.StartsWith("http", StringComparison.OrdinalIgnoreCase) || s.StartsWith("/")) return s;
                }
            }
            return "";
        }

        public static string ExtractHttpUrl(string raw)
        {
            if (string.IsNullOrWhiteSpace(raw)) return "";
            var m = ReHttpUrl.Match(raw);
            return m.Success ? m.Value.TrimEnd(',', '.', ';') : "";
        }

        private void EnqueueNodeLog(string line)
        {
            if (string.IsNullOrEmpty(line)) return;
            // Drop pure debug chatter before queueing (runner also filters console.log)
            if (line.StartsWith("[tmn]") || line.StartsWith("[baidu]") || line.StartsWith("[bdFix]")) return;
            // r52: node output goes to cat_node*.log — same redaction as app logs (site urls / tokens must not land on disk).
            _nodeLogQ.Enqueue(AppRules.RedactLogText(line));
            // Hard backpressure guard: never allow unbounded memory queue if disk stalls
            while (_nodeLogQ.Count > 20000 && _nodeLogQ.TryDequeue(out _)) { }
        }

        private void StartNodeLogWriter(string logFile)
        {
            _nodeLogPath = logFile;
            try { _nodeLogTimer?.Dispose(); } catch { }
            _nodeLogTimer = new System.Threading.Timer(_ => FlushNodeLogs(false), null, 500, 500);
        }

        public void FlushNodeLogs(bool force)
        {
            if (_nodeLogPath == null) return;
            if (!force && Interlocked.Exchange(ref _nodeLogFlushBusy, 1) != 0) return;
            lock (_nodeLogFlushLock)
            {
                try
                {
                    if (_nodeLogQ.IsEmpty && !File.Exists(_nodeLogPath)) return;
                    var sb = new StringBuilder(65536);
                    string line;
                    int n = 0;
                    while (n < 5000 && _nodeLogQ.TryDequeue(out line))
                    {
                        sb.Append(line).Append('\n');
                        n++;
                    }
                    if (File.Exists(_nodeLogPath) && new FileInfo(_nodeLogPath).Length > 8 * 1024 * 1024)
                    {
                        // Roll oversized log: keep last ~4MB tail
                        using (var fs = new FileStream(_nodeLogPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
                        {
                            long skip = Math.Max(0, fs.Length - 4 * 1024 * 1024);
                            fs.Seek(skip, SeekOrigin.Begin);
                            using var sr = new StreamReader(fs, Encoding.UTF8);
                            string tail = sr.ReadToEnd();
                            int nl = tail.IndexOf('\n');
                            if (nl > 0) tail = tail.Substring(nl + 1);
                            File.WriteAllText(_nodeLogPath, tail, new UTF8Encoding(false));
                        }
                    }
                    if (sb.Length > 0)
                        File.AppendAllText(_nodeLogPath, sb.ToString(), new UTF8Encoding(false));
                }
                catch { }
            }
            if (!force) Interlocked.Exchange(ref _nodeLogFlushBusy, 0);
        }

        private static string ExtractMsg(string body)
        {
            try { using var d = JsonDocument.Parse(body); return JsonExt.Str(d.RootElement, "message") is string s && s.Length > 0 ? s : JsonExt.Str(d.RootElement, "msg"); }
            catch { return body.Length > 80 ? body.Substring(0, 80) : body; }
        }

        public async Task<(List<(string id, string name)> cats, string curCatId, List<UnifiedItem> list, bool hasMore)> GetSiteHomeAsync(SourceConfig src, CatSite site, string catId, int page = 1)
        {
            if (!Running) await EnsureStartedAsync();
            await EnsureSiteInitAsync(site, userInitiated: true);
            if (page < 1) page = 1;
            string api = BaseUrl + site.ApiPath;

            List<(string id, string name)> cats = new List<(string, string)>();
            string cacheKey = "cats:" + src.Id + ":" + site.Key;
            bool haveCats = _homeCatsCache.TryGetValue(cacheKey, out var cc) && cc.Count > 0;
            bool catIdKnown = !string.IsNullOrWhiteSpace(catId) && haveCats && cc.Exists(x => x.id == catId || x.name == catId);
            if (haveCats) cats = cc;

            // Skip /home entirely when category list + requested catId are already known (saves 1 full round-trip).
            if (!catIdKnown)
            {
                string homeTxt = await PostWithRetryAsync(api + "/home", "{}", 10000, "home " + site.CleanName).ConfigureAwait(false);
                if (!string.IsNullOrEmpty(homeTxt))
                {
                    var freshCats = new List<(string, string)>();
                    try
                    {
                        using var doc = JsonDocument.Parse(homeTxt);
                        if (doc.RootElement.TryGetProperty("class", out var cl) && cl.ValueKind == JsonValueKind.Array)
                        {
                            foreach (var c in cl.EnumerateArray())
                            {
                                string tid = JsonExt.Str(c, "type_id");
                                string tname = JsonExt.Str(c, "type_name");
                                if (!string.IsNullOrEmpty(tid) && !string.IsNullOrEmpty(tname)) freshCats.Add((tid, tname));
                            }
                        }
                    }
                    catch { }
                    if (freshCats.Count > 0)
                    {
                        _homeCatsCache[cacheKey] = freshCats;
                        cats = freshCats;
                    }
                }
            }

            var items = new List<UnifiedItem>();
            bool hasMore = false;
            string curCatId = catId ?? "";
            if (string.IsNullOrEmpty(curCatId) || curCatId == "推荐" || !cats.Exists(c => c.id == curCatId || c.name == curCatId))
                curCatId = cats.Count > 0 ? cats[0].id : "";

            string tidParam = curCatId;
            var found = cats.FirstOrDefault(x => x.id == curCatId || x.name == curCatId);
            if (!string.IsNullOrEmpty(found.id)) { tidParam = found.id; curCatId = found.id; }

            string payload = JsonSerializer.Serialize(new { id = tidParam, pg = page });
            string catTxt = await PostWithRetryAsync(api + "/category", payload, 10000, "category " + site.CleanName + "/" + curCatId).ConfigureAwait(false);
            if (!string.IsNullOrEmpty(catTxt))
            {
                using var doc = JsonDocument.Parse(catTxt);
                int pageCount = 0;
                if (doc.RootElement.TryGetProperty("pagecount", out var pc) && pc.ValueKind == JsonValueKind.Number) int.TryParse(pc.ToString(), out pageCount);
                if (doc.RootElement.TryGetProperty("pagecount", out var pc2) && pc2.ValueKind == JsonValueKind.String) int.TryParse(pc2.ToString(), out pageCount);
                hasMore = pageCount > 0 ? page < pageCount : false;
                if (doc.RootElement.TryGetProperty("list", out var arr) && arr.ValueKind == JsonValueKind.Array)
                {
                    foreach (var v in arr.EnumerateArray())
                    {
                        string vid = JsonExt.Str(v, "vod_id");
                        string name = JsonExt.Str(v, "vod_name");
                        if (string.IsNullOrEmpty(vid) || string.IsNullOrEmpty(name)) continue;
                        string pic = JsonExt.Str(v, "vod_pic");
                        if (!string.IsNullOrEmpty(pic) && pic.StartsWith("//")) pic = "https:" + pic;
                        string rem = JsonExt.Str(v, "vod_remarks");
                        bool isMovie = !Regex.IsMatch(rem + " " + name, @"(\d+\s*集|更新至|全\d+集)");
                        int totalEp = 1;
                        var mEp = Regex.Match(rem, @"(\d+)");
                        if (mEp.Success && !isMovie) int.TryParse(mEp.Groups[1].Value, out totalEp);

                        items.Add(new UnifiedItem
                        {
                            Key = src.Id + "|" + site.Key + "|" + vid,
                            Title = name, Name = name,
                            Pic = AppServices.Img.ProxyUrl(pic), Poster = AppServices.Img.ProxyUrl(pic), Backdrop = AppServices.Img.ProxyUrl(pic),
                            Sub = rem, Rem = rem, Year = JsonExt.Str(v, "vod_year"), Rate = JsonExt.Str(v, "vod_score"), Badge = rem, Kind = isMovie ? "movie" : "series", TotalEp = Math.Max(1, totalEp),
                            SourceId = src.Id, SiteKey = site.Key, SiteName = site.CleanName, SiteGroup = site.Group, VodId = vid
                        });
                    }
                }
                if (pageCount == 0) hasMore = items.Count >= 20;
            }
            return (cats, curCatId, items, hasMore);
        }

        // Local cat bridge POST with fast retry (2 retries: 300ms / 800ms) for connection-reset (Socket 10054) & transient timeouts.
        private async Task<string> PostWithRetryAsync(string url, string jsonBody, int timeoutMs, string tagForLog)
        {
            for (int attempt = 0; attempt < 3; attempt++)
            {
                try
                {
                    using var cts = new CancellationTokenSource(timeoutMs);
                    using var resp = await HttpUtil.Shared.SendAsync(CatReq(url, HttpMethod.Post, new StringContent(jsonBody, Encoding.UTF8, "application/json")), cts.Token).ConfigureAwait(false);
                    if (resp.IsSuccessStatusCode) return await resp.Content.ReadAsStringAsync(cts.Token).ConfigureAwait(false);
                    Storage.Log($"SiteHome HTTP {(int)resp.StatusCode} ({tagForLog}) attempt {attempt + 1}");
                }
                catch (Exception ex)
                {
                    Storage.Log($"SiteHome err ({tagForLog}) attempt {attempt + 1}: {ex.GetType().Name} {ex.Message}");
                }
                if (attempt < 2) await Task.Delay(attempt == 0 ? 300 : 800).ConfigureAwait(false);
            }
            return "";
        }

        private readonly ConcurrentDictionary<string, List<(string id, string name)>> _homeCatsCache = new ConcurrentDictionary<string, List<(string, string)>>();

        [System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Sequential, CharSet = System.Runtime.InteropServices.CharSet.Auto)]
        private struct ProcessEntry32
        {
            public uint dwSize;
            public uint cntUsage;
            public uint th32ProcessID;
            public IntPtr th32DefaultHeapID;
            public uint th32ModuleID;
            public uint cntThreads;
            public uint th32ParentProcessID;
            public int pcPriClassBase;
            public uint dwFlags;
            [System.Runtime.InteropServices.MarshalAs(System.Runtime.InteropServices.UnmanagedType.ByValTStr, SizeConst = 260)]
            public string szExeFile;
        }

        [System.Runtime.InteropServices.DllImport("kernel32.dll", SetLastError = true)]
        private static extern IntPtr CreateToolhelp32Snapshot(uint dwFlags, uint th32ProcessID);
        [System.Runtime.InteropServices.DllImport("kernel32.dll", CharSet = System.Runtime.InteropServices.CharSet.Auto, SetLastError = true)]
        private static extern bool Process32First(IntPtr hSnapshot, ref ProcessEntry32 lppe);
        [System.Runtime.InteropServices.DllImport("kernel32.dll", CharSet = System.Runtime.InteropServices.CharSet.Auto, SetLastError = true)]
        private static extern bool Process32Next(IntPtr hSnapshot, ref ProcessEntry32 lppe);
        [System.Runtime.InteropServices.DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool CloseHandle(IntPtr hObject);

        private static HashSet<int> SnapshotPidsAndParents(Dictionary<int, int> pidToPpid)
        {
            pidToPpid.Clear();
            IntPtr snap = CreateToolhelp32Snapshot(2, 0);
            if (snap == new IntPtr(-1) || snap == IntPtr.Zero) return new HashSet<int>();
            try
            {
                var pe = new ProcessEntry32 { dwSize = (uint)System.Runtime.InteropServices.Marshal.SizeOf(typeof(ProcessEntry32)) };
                if (Process32First(snap, ref pe))
                {
                    do { pidToPpid[(int)pe.th32ProcessID] = (int)pe.th32ParentProcessID; } while (Process32Next(snap, ref pe));
                }
            }
            finally { CloseHandle(snap); }
            return new HashSet<int>(pidToPpid.Keys);
        }

        // Only touches node.exe processes whose binary path matches our private runtime node; never touches Doubao/CapCut node.
        private static int KillOwnedNodesByExe(string nodeExeFullPath, int onlyOrphansOfMissingParents, bool killAllOwners)
        {
            int killed = 0;
            var pidToPpid = new Dictionary<int, int>();
            var allPids = SnapshotPidsAndParents(pidToPpid);
            string targetExe = Path.GetFullPath(nodeExeFullPath);
            foreach (int pid in allPids.ToList())
            {
                if (pid == Process.GetCurrentProcess().Id) continue;
                string exePath = null;
                try { using (var p = Process.GetProcessById(pid)) { exePath = p.MainModule != null ? p.MainModule.FileName : null; } } catch { continue; }
                if (string.IsNullOrEmpty(exePath) || !string.Equals(Path.GetFullPath(exePath), targetExe, StringComparison.OrdinalIgnoreCase)) continue;
                int ppid = pidToPpid.TryGetValue(pid, out int pv) ? pv : 0;
                bool isOrphan = ppid <= 0 || !allPids.Contains(ppid);
                if (!killAllOwners && !(onlyOrphansOfMissingParents == 1 && isOrphan)) continue;
                try
                {
                    using (var proc = Process.GetProcessById(pid))
                    {
                        if (!proc.HasExited) { proc.Kill(true); proc.WaitForExit(2000); killed++; }
                    }
                }
                catch { }
            }
            return killed;
        }

        private static void KillOrphanCatNodes(string nodeExeFullPath)
        {
            try
            {
                int n = KillOwnedNodesByExe(nodeExeFullPath, 1, false);
                if (n > 0) Storage.Log("Cleaned " + n + " orphan cat node process(es)");
            }
            catch (Exception ex) { Storage.Log("KillOrphanCatNodes err: " + ex.Message); }
        }

        public void StopProcess()
        {
            Running = false;
            PerfPatchActive = false;
            try
            {
                if (_proc != null && !_proc.HasExited)
                {
                    _proc.Kill(true);
                    _proc.WaitForExit(3000);
                }
            }
            catch (Exception ex) { Storage.Log("Stop cat process err: " + ex.Message); }
            finally { try { _proc?.Dispose(); } catch { } _proc = null; }
            // Only kill this instance's own child process — never killAllOwners across other cat instances.
            try { File.Delete(Path.Combine(_workDir, "cat_node.pid")); } catch { }
            try { _nodeLogTimer?.Dispose(); _nodeLogTimer = null; } catch { }
            try { FlushNodeLogs(true); } catch { }
        }

        public void Dispose()
        {
            StopProcess();
        }
    }
}
