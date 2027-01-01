using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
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
    // Small-patch updater (toggle-gated, manual check always available).
    // Uses GitHub release web redirect + fixed asset download URL to avoid anonymous GitHub API 403 rate limits.
    public static class AppUpdater
    {
        // Local internal build number. Only remote tags with a larger number (e.g. r27 > 26) are offered as updates.
        public const int BuildRevision = 59;
        public const string RepoOwner = "l-milo";
        public const string RepoName = "Maoying";
        public const string PatchAssetName = "MaoyingPatch.zip";
        public const string ReleasesPageUrl = "https://github.com/l-milo/Maoying/releases";

        private const string DirectBase = "https://github.com/" + RepoOwner + "/" + RepoName;
        private const string MirrorBase = "https://gh-proxy.cc/https://github.com/" + RepoOwner + "/" + RepoName;

        private static readonly object _sync = new object();
        private static bool _checking = false;
        private static bool _downloading = false;
        private static int _percent = 0;
        private static string _statusText = "尚未检查更新";
        private static string _tag = "";
        private static int _latestVersion = 0;
        private static bool _hasUpdate = false;
        private static bool _patchAvailable = false;
        private static bool _stagedReady = false;
        private static string _stagedDir = "";
        private static List<PatchFileEntry> _stagedFiles = new List<PatchFileEntry>();

        private sealed class PatchFileEntry
        {
            public string Path { get; set; }
            public string Sha256 { get; set; }
        }

        private static HttpClient MakeClient(bool autoRedirect, int timeoutSeconds)
        {
            var h = new HttpClientHandler
            {
                AllowAutoRedirect = autoRedirect,
                UseProxy = true,
                DefaultProxyCredentials = CredentialCache.DefaultCredentials
            };
            return new HttpClient(h) { Timeout = TimeSpan.FromSeconds(timeoutSeconds) };
        }

        private static object Snapshot()
        {
            lock (_sync)
            {
                return new
                {
                    checking = _checking,
                    downloading = _downloading,
                    percent = _percent,
                    text = _statusText,
                    tag = _tag,
                    latestVersion = _latestVersion,
                    currentVersion = BuildRevision,
                    hasUpdate = _hasUpdate,
                    patchAvailable = _patchAvailable,
                    staged = _stagedReady
                };
            }
        }

        public static object GetState()
        {
            return Snapshot();
        }

        private static void PushState(Action<object> poster, bool fromAuto, bool notify)
        {
            if (poster == null) return;
            try { poster(new { type = "appUpdate", state = Snapshot(), fromAuto = fromAuto, notify = notify }); } catch { }
        }

        private static string BaseDirForWork()
        {
            return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "PlayerShell", "updates");
        }

        private static string Sha256Hex(string filePath)
        {
            using var sha = SHA256.Create();
            using var fs = File.OpenRead(filePath);
            byte[] b = sha.ComputeHash(fs);
            var sb = new StringBuilder(b.Length * 2);
            foreach (byte x in b) sb.Append(x.ToString("x2", System.Globalization.CultureInfo.InvariantCulture));
            return sb.ToString().ToUpperInvariant();
        }

        private static string ExtractTagFromLocation(string loc)
        {
            if (string.IsNullOrEmpty(loc)) return "";
            var m = Regex.Match(loc, @"/releases/tag/([A-Za-z0-9._-]+)");
            if (m.Success) return m.Groups[1].Value;
            return "";
        }

        private static async Task<string> FetchLatestTagAsync(CancellationToken ct)
        {
            string[] urls = { DirectBase + "/releases/latest", MirrorBase + "/releases/latest" };
            Exception lastErr = null;
            foreach (string u in urls)
            {
                try
                {
                    using var c = MakeClient(false, 15);
                    using var req = new HttpRequestMessage(HttpMethod.Get, u);
                    using var resp = await c.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
                    if (resp.Headers.Location != null)
                    {
                        string t = ExtractTagFromLocation(resp.Headers.Location.OriginalString ?? resp.Headers.Location.ToString());
                        if (!string.IsNullOrEmpty(t)) return t;
                    }
                    // Some proxies rewrite Location into query/redirect chains; try following manually once if not 3xx.
                    if ((int)resp.StatusCode >= 300 && (int)resp.StatusCode < 400)
                    {
                        string loc = resp.Headers.Location != null ? (resp.Headers.Location.OriginalString ?? resp.Headers.Location.ToString()) : "";
                        string t2 = ExtractTagFromLocation(loc);
                        if (!string.IsNullOrEmpty(t2)) return t2;
                    }
                    lastErr = new Exception("releases/latest 未返回跳转版本号（HTTP " + (int)resp.StatusCode + "）");
                }
                catch (Exception ex) { lastErr = ex; }
            }
            throw new Exception("获取线上最新版本失败：" + (lastErr != null ? lastErr.Message : "网络无响应"));
        }

        private static async Task<bool> HeadPatchExistsAsync(string tag, CancellationToken ct)
        {
            string[] urls =
            {
                DirectBase + "/releases/download/" + tag + "/" + PatchAssetName,
                MirrorBase + "/releases/download/" + tag + "/" + PatchAssetName
            };
            foreach (string u in urls)
            {
                try
                {
                    using var c = MakeClient(true, 12);
                    using var req = new HttpRequestMessage(HttpMethod.Head, u);
                    using var resp = await c.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
                    if (resp.IsSuccessStatusCode) return true;
                }
                catch { }
            }
            return false;
        }

        public static async Task<object> CheckAsync(Action<object> poster, bool fromAuto)
        {
            lock (_sync)
            {
                if (_checking || _downloading)
                {
                    if (fromAuto) return Snapshot();
                    throw new Exception("已有检查或下载任务正在进行，请稍候");
                }
                _checking = true;
                _statusText = "正在检查 GitHub 最新版本…";
            }
            PushState(poster, fromAuto, false);

            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(40));
            bool notifyUser = false;
            try
            {
                // r36 A3: per-step budgets inside the 40s total so a slow tag probe cannot starve the patch HEAD check
                string tag;
                using (var tagCts = CancellationTokenSource.CreateLinkedTokenSource(cts.Token))
                {
                    tagCts.CancelAfter(TimeSpan.FromSeconds(20));
                    tag = await FetchLatestTagAsync(tagCts.Token).ConfigureAwait(false);
                }
                var m = Regex.Match(tag, @"(\d+)$");
                if (!m.Success) throw new Exception("线上版本标签无法识别：" + tag);
                int remoteVer = int.Parse(m.Groups[1].Value, System.Globalization.CultureInfo.InvariantCulture);
                bool hasUpd = remoteVer > BuildRevision;
                bool patchOk = false;
                if (hasUpd)
                {
                    using (var headCts = CancellationTokenSource.CreateLinkedTokenSource(cts.Token))
                    {
                        headCts.CancelAfter(TimeSpan.FromSeconds(12));
                        patchOk = await HeadPatchExistsAsync(tag, headCts.Token).ConfigureAwait(false);
                    }
                }

                lock (_sync)
                {
                    _tag = tag;
                    _latestVersion = remoteVer;
                    _hasUpdate = hasUpd;
                    _patchAvailable = patchOk;
                    if (!hasUpd)
                    {
                        _statusText = "当前已是最新版本（本地构建 " + BuildRevision + "，线上最新 " + tag + "）";
                    }
                    else if (patchOk)
                    {
                        _statusText = "发现新版本 " + tag + "，可下载小补丁更新";
                        notifyUser = fromAuto; // auto check only toasts user when a real newer version exists
                    }
                    else
                    {
                        _statusText = "发现新版本 " + tag + "，但发布页未挂小补丁包，请打开 Releases 下载完整安装包";
                        notifyUser = fromAuto;
                    }
                }
            }
            catch (Exception ex)
            {
                lock (_sync)
                {
                    _statusText = "检查更新失败：" + (ex.Message ?? "网络异常");
                }
            }
            finally
            {
                lock (_sync) { _checking = false; }
                PushState(poster, fromAuto, notifyUser);
            }
            return Snapshot();
        }

        private static async Task DownloadOneAsync(string url, string partPath, long? expectedLen, Action<long, long?> onProgress, CancellationToken ct)
        {
            using var c = MakeClient(true, 120);
            using var resp = await c.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode) throw new HttpRequestException("HTTP " + (int)resp.StatusCode);
            long? total = expectedLen ?? resp.Content.Headers.ContentLength;
            using var src = await resp.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
            using var dst = new FileStream(partPath, FileMode.Create, FileAccess.Write, FileShare.None);
            byte[] buf = new byte[65536];
            long readTotal = 0;
            int n;
            while ((n = await src.ReadAsync(buf, 0, buf.Length, ct).ConfigureAwait(false)) > 0)
            {
                await dst.WriteAsync(buf, 0, n, ct).ConfigureAwait(false);
                readTotal += n;
                onProgress(readTotal, total);
            }
            dst.Flush(true);
        }

        public static async Task<object> DownloadAsync(string tag, Action<object> poster)
        {
            if (string.IsNullOrEmpty(tag) || !Regex.IsMatch(tag, @"^[A-Za-z0-9._-]+$"))
                throw new Exception("版本标签无效");
            var m = Regex.Match(tag, @"(\d+)$");
            if (!m.Success) throw new Exception("版本标签无法解析版本号");
            int remoteVer = int.Parse(m.Groups[1].Value, System.Globalization.CultureInfo.InvariantCulture);
            if (remoteVer <= BuildRevision) throw new Exception("目标版本不高于本地构建，已阻止降级安装");

            string workRoot = Path.GetFullPath(BaseDirForWork());
            string workDir = Path.GetFullPath(Path.Combine(workRoot, tag));
            if (!workDir.StartsWith(workRoot + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
                throw new Exception("更新目录路径异常");

            lock (_sync)
            {
                if (_downloading || _checking) throw new Exception("正在检查或下载中，请稍候");
                _downloading = true;
                _stagedReady = false;
                _percent = 0;
                _tag = tag;
                _statusText = "正在下载小补丁包…";
            }
            PushState(poster, false, false);

            string zipPath = Path.Combine(workDir, PatchAssetName);
            string partPath = zipPath + ".part";
            string stageDir = Path.Combine(workDir, "stage");
            var lastPush = DateTime.MinValue;
            Action<long, long?> prog = (read, total) =>
            {
                int pct = total.HasValue && total.Value > 0 ? (int)Math.Min(100, read * 100 / total.Value) : 50;
                lock (_sync) { _percent = pct; }
                if ((DateTime.UtcNow - lastPush).TotalMilliseconds >= 300)
                {
                    lastPush = DateTime.UtcNow;
                    PushState(poster, false, false);
                }
            };

            try
            {
                Directory.CreateDirectory(workDir);
                if (File.Exists(partPath)) File.Delete(partPath);

                using var dlCts = new CancellationTokenSource(TimeSpan.FromMinutes(5));
                string[] urls =
                {
                    DirectBase + "/releases/download/" + tag + "/" + PatchAssetName,
                    MirrorBase + "/releases/download/" + tag + "/" + PatchAssetName
                };
                Exception lastErr = null;
                bool ok = false;
                foreach (string u in urls)
                {
                    try
                    {
                        await DownloadOneAsync(u, partPath, null, prog, dlCts.Token).ConfigureAwait(false);
                        ok = true;
                        break;
                    }
                    catch (Exception ex) { lastErr = ex; }
                }
                if (!ok) throw new Exception("下载小补丁失败：" + (lastErr != null ? lastErr.Message : "未知错误"));

                if (File.Exists(zipPath)) File.Delete(zipPath);
                File.Move(partPath, zipPath);

                // Clean previous stage dir inside our own workDir only
                string stageFull = Path.GetFullPath(stageDir);
                if (!stageFull.StartsWith(workDir + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
                    throw new Exception("解压目录校验失败");
                if (Directory.Exists(stageDir)) Directory.Delete(stageDir, true);
                ZipFile.ExtractToDirectory(zipPath, stageDir);

                string manifestPath = Path.Combine(stageDir, "patch.json");
                if (!File.Exists(manifestPath)) throw new Exception("补丁包缺少 patch.json 清单文件");
                using var doc = JsonDocument.Parse(File.ReadAllText(manifestPath, Encoding.UTF8));
                var root = doc.RootElement;
                if (root.TryGetProperty("version", out var vp) && vp.ValueKind == JsonValueKind.Number)
                {
                    int mv = vp.GetInt32();
                    if (mv != remoteVer) throw new Exception("补丁包版本号与发布标签不一致");
                }
                if (!root.TryGetProperty("files", out var fa) || fa.ValueKind != JsonValueKind.Array || fa.GetArrayLength() == 0)
                    throw new Exception("补丁包文件清单为空");

                var entries = new List<PatchFileEntry>();
                foreach (var el in fa.EnumerateArray())
                {
                    string rel = el.TryGetProperty("path", out var pp) ? (pp.GetString() ?? "") : "";
                    string wantHash = el.TryGetProperty("sha256", out var hp) ? (hp.GetString() ?? "") : "";
                    rel = rel.Replace('\\', '/');
                    string[] segs = rel.Split('/');
                    if (rel.Length == 0 || rel.StartsWith("/") || rel.Contains(":") || segs.Any(s => s == ".." || s.Length == 0))
                        throw new Exception("补丁包含有非法路径：" + rel);
                    string ext = Path.GetExtension(rel).ToLowerInvariant();
                    if (ext != ".dll" && ext != ".exe" && ext != ".html")
                        throw new Exception("补丁包含有不允许覆盖的文件类型：" + rel);

                    string full = Path.GetFullPath(Path.Combine(stageDir, rel));
                    if (!full.StartsWith(stageFull + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
                        throw new Exception("补丁文件路径越界");
                    if (!File.Exists(full)) throw new Exception("补丁包缺少文件：" + rel);
                    string gotHash = Sha256Hex(full);
                    if (!gotHash.Equals(wantHash, StringComparison.OrdinalIgnoreCase))
                        throw new Exception("补丁文件校验失败（SHA256 不一致）：" + rel);

                    entries.Add(new PatchFileEntry { Path = rel, Sha256 = gotHash });
                }

                lock (_sync)
                {
                    _stagedDir = stageDir;
                    _stagedFiles = entries;
                    _stagedReady = true;
                    _percent = 100;
                    _statusText = tag + " 小补丁已下载并校验通过，点击「重启并安装」即可生效";
                }
            }
            catch (Exception ex)
            {
                lock (_sync)
                {
                    _stagedReady = false;
                    _statusText = "下载/校验小补丁失败：" + (ex.Message ?? "未知错误");
                }
            }
            finally
            {
                lock (_sync) { _downloading = false; }
                PushState(poster, false, false);
            }
            return Snapshot();
        }

        private static string PsQ(string s) => "'" + (s ?? "").Replace("'", "''") + "'";

        public static object ApplyStagedAndRestart(Action closeMainApp)
        {
            string stageDir, targetDir = AppContext.BaseDirectory.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            List<PatchFileEntry> files;
            lock (_sync)
            {
                if (!_stagedReady || string.IsNullOrEmpty(_stagedDir) || _stagedFiles.Count == 0)
                    throw new Exception("补丁尚未下载校验完成，请重新下载");
                stageDir = _stagedDir;
                files = new List<PatchFileEntry>(_stagedFiles);
            }

            string exePath = Path.Combine(targetDir, "猫影.exe");
            if (!File.Exists(exePath) || !File.Exists(Path.Combine(targetDir, "猫影.dll")))
                throw new Exception("未在正式安装目录中找到猫影.exe / 猫影.dll，取消覆盖以保护系统");

            string workDir = Path.Combine(BaseDirForWork(), "apply");
            Directory.CreateDirectory(workDir);
            string logPath = Path.Combine(workDir, "update-apply.log");
            string scriptPath = Path.Combine(workDir, "apply-update-" + DateTime.Now.ToString("yyyyMMddHHmmss") + ".ps1");

            var sb = new StringBuilder();
            sb.AppendLine("$ErrorActionPreference = 'Stop'");
            sb.AppendLine("$logFile = " + PsQ(logPath));
            sb.AppendLine("function Write-ULog([string]$m) { try { Add-Content -LiteralPath $logFile -Value ((Get-Date -Format 'yyyy-MM-dd HH:mm:ss.fff') + ' ' + $m) -Encoding UTF8 } catch {} }");
            sb.AppendLine("Write-ULog 'apply script started, waiting for parent pid " + Environment.ProcessId + " to exit'");
            sb.AppendLine("$deadline = (Get-Date).AddSeconds(35)");
            sb.AppendLine("while ((Get-Date) -lt $deadline) { $p = Get-Process -Id " + Environment.ProcessId + " -ErrorAction SilentlyContinue; if ($null -eq $p) { break }; Start-Sleep -Milliseconds 400 }");
            sb.AppendLine("if (Get-Process -Id " + Environment.ProcessId + " -ErrorAction SilentlyContinue) { Write-ULog 'parent still running after 35s, abort without killing'; exit 1 }");
            sb.AppendLine("Start-Sleep -Milliseconds 800");
            sb.AppendLine("$pairs = @(");
            for (int i = 0; i < files.Count; i++)
            {
                string src = Path.Combine(stageDir, files[i].Path.Replace('/', Path.DirectorySeparatorChar));
                string dst = Path.Combine(targetDir, files[i].Path.Replace('/', Path.DirectorySeparatorChar));
                sb.AppendLine("  @{ Src = " + PsQ(src) + "; Dst = " + PsQ(dst) + "; Hash = " + PsQ(files[i].Sha256) + " }" + (i < files.Count - 1 ? "," : ""));
            }
            sb.AppendLine(")");
            // r52: keep a copy of every file we are about to overwrite so a half-applied patch can be rolled back
            // (r37 showed a mixed state when some files were locked: new dll + old html).
            sb.AppendLine("$backups = @()");
            sb.AppendLine("foreach ($it in $pairs) { if (Test-Path -LiteralPath $it.Dst) { $b = $it.Dst + '.prev_update'; try { Copy-Item -LiteralPath $it.Dst -Destination $b -Force; $backups += ,@($it.Dst, $b) } catch { Write-ULog ('backup failed: ' + $it.Dst + ' ' + $_.Exception.Message) } } }");
            sb.AppendLine("$done = $false");
            sb.AppendLine("for ($try = 1; $try -le 30 -and -not $done; $try++) {");
            sb.AppendLine("  try {");
            sb.AppendLine("    foreach ($it in $pairs) {");
            sb.AppendLine("      $dir = [IO.Path]::GetDirectoryName($it.Dst)");
            sb.AppendLine("      if (-not (Test-Path -LiteralPath $dir)) { New-Item -ItemType Directory -Force -Path $dir | Out-Null }");
            sb.AppendLine("      Copy-Item -LiteralPath $it.Src -Destination $it.Dst -Force");
            sb.AppendLine("      $h = (Get-FileHash -LiteralPath $it.Dst -Algorithm SHA256).Hash.ToUpperInvariant()");
            sb.AppendLine("      if ($h -ne $it.Hash.ToUpperInvariant()) { throw ('hash mismatch after copy: ' + $it.Dst) }");
            sb.AppendLine("    }");
            sb.AppendLine("    $done = $true");
            sb.AppendLine("  } catch { Write-ULog ('copy retry ' + $try + ' err: ' + $_.Exception.Message); Start-Sleep -Milliseconds 500 }");
            sb.AppendLine("}");
            sb.AppendLine("if (-not $done) {");
            sb.AppendLine("  Write-ULog 'apply FAILED after retries, restoring previous files'");
            sb.AppendLine("  foreach ($x in $backups) { try { Copy-Item -LiteralPath $x[1] -Destination $x[0] -Force } catch { Write-ULog ('restore failed: ' + $x[0] + ' ' + $_.Exception.Message) } }");
            sb.AppendLine("  exit 1");
            sb.AppendLine("}");
            sb.AppendLine("foreach ($x in $backups) { try { Remove-Item -LiteralPath $x[1] -Force -ErrorAction SilentlyContinue } catch {} }");
            sb.AppendLine("foreach ($it in $pairs) { try { & compact.exe /c $it.Dst /exe:lzx 2>$null | Out-Null } catch {} }");
            sb.AppendLine("Write-ULog 'apply OK, restarting app'");
            sb.AppendLine("Start-Process -FilePath " + PsQ(exePath) + " -WorkingDirectory " + PsQ(targetDir));
            sb.AppendLine("Start-Sleep -Milliseconds 500");
            sb.AppendLine("try { Remove-Item -LiteralPath $PSCommandPath -Force -ErrorAction SilentlyContinue } catch {}");

            // UTF-8 BOM is REQUIRED so Windows PowerShell 5.1 parses Chinese paths like 猫影.dll as UTF-8, not ANSI/GBK.
            File.WriteAllText(scriptPath, sb.ToString(), new UTF8Encoding(true));

            var psi = new ProcessStartInfo
            {
                FileName = "powershell.exe",
                Arguments = "-NoProfile -ExecutionPolicy Bypass -WindowStyle Hidden -File \"" + scriptPath + "\"",
                UseShellExecute = false,
                CreateNoWindow = true,
                WindowStyle = ProcessWindowStyle.Hidden,
                WorkingDirectory = workDir
            };
            Process.Start(psi);

            Storage.Log("AppUpdater apply staged launched, closing main app to allow file replacement");
            _ = Task.Run(async () =>
            {
                await Task.Delay(800).ConfigureAwait(false);
                try { closeMainApp?.Invoke(); } catch { }
            });

            lock (_sync)
            {
                _statusText = "正在关闭软件并安装小补丁，完成后会自动重新打开猫影…";
            }
            return Snapshot();
        }
    }
}
