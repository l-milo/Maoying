using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace PlayerShell
{
    public sealed class SubtitleCue
    {
        public double Start { get; set; }
        public double End { get; set; }
        public string Text { get; set; } = "";
    }

    /// <summary>
    /// Offline subtitle parsing/formatting plus online free Bing (cn.bing.com) EN->ZH batch translation.
    /// No API key required; batches newline-joined lines and falls back to smaller batches on line-count mismatch.
    /// </summary>
    public static class SubtitleTranslator
    {
        static SubtitleTranslator()
        {
            try { Encoding.RegisterProvider(CodePagesEncodingProvider.Instance); } catch { }
        }

        private const string ChromeUa = "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/131.0.0.0 Safari/537.36";

        private static readonly HttpClient SubHttp = new HttpClient(new HttpClientHandler
        {
            // Direct connection: bypassing system proxy avoids Clash/VPN foreign-node IPs triggering empty-body blocks on subtitle CDNs.
            UseProxy = false,
            AllowAutoRedirect = true,
            AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate
        }) { Timeout = TimeSpan.FromSeconds(25) };

        private sealed class BingToken
        {
            public string Key = "";
            public string Token = "";
            public string Ig = "";
            public string Iid = "";
            public DateTime FetchedUtc = DateTime.MinValue;
        }

        private static readonly CookieContainer BingCookies = new CookieContainer();
        private static readonly HttpClient BingHttp = new HttpClient(new HttpClientHandler
        {
            // Must connect directly to cn.bing.com: via local proxy (Clash etc.) Bing returns 200 with an empty body.
            UseProxy = false,
            CookieContainer = BingCookies,
            UseCookies = true,
            AllowAutoRedirect = true,
            AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate
        }) { Timeout = TimeSpan.FromSeconds(22) };

        private static readonly object TokLock = new object();
        private static BingToken _cachedTok = null;

        private sealed class BingAuthException : Exception
        {
            public BingAuthException(string m) : base(m) { }
        }

        // ---------------- Subtitle parsing & formatting ----------------
        public static List<SubtitleCue> ParseCues(string raw)
        {
            var result = new List<SubtitleCue>();
            if (string.IsNullOrWhiteSpace(raw)) return result;
            string s = raw.Replace("\r\n", "\n").Replace('\r', '\n');

            if (s.IndexOf("Dialogue:", StringComparison.Ordinal) >= 0)
            {
                foreach (string line in s.Split('\n'))
                {
                    string ln = line.TrimStart();
                    if (!ln.StartsWith("Dialogue:", StringComparison.OrdinalIgnoreCase)) continue;
                    string payload = ln.Substring(ln.IndexOf(':') + 1).TrimStart();
                    string[] parts = payload.Split(new char[] { ',' }, 10);
                    if (parts.Length < 10) continue;
                    if (!TryParseTime(parts[1].Trim(), out double st) || !TryParseTime(parts[2].Trim(), out double en)) continue;
                    string txt = CleanText(parts[9]);
                    if (txt.Length > 0 && en > st) result.Add(new SubtitleCue { Start = st, End = en, Text = txt });
                }
                result.Sort((a, b) => a.Start.CompareTo(b.Start));
                return result;
            }

            string[] lines = s.Split('\n');
            for (int i = 0; i < lines.Length; i++)
            {
                string ln = lines[i].Trim();
                if (ln.StartsWith("NOTE", StringComparison.Ordinal)) { while (i + 1 < lines.Length && lines[i + 1].Trim().Length > 0) i++; continue; }
                if (ln.StartsWith("STYLE", StringComparison.Ordinal)) { while (i + 1 < lines.Length && lines[i + 1].Trim().Length > 0) i++; continue; }
                int arrow = ln.IndexOf("-->", StringComparison.Ordinal);
                if (arrow < 0) continue;
                string left = ln.Substring(0, arrow).Trim();
                string right = ln.Substring(arrow + 3).Trim();
                int sp = right.IndexOfAny(new char[] { ' ', '\t' });
                string endStr = sp > 0 ? right.Substring(0, sp) : right;
                if (!TryParseTime(left, out double st) || !TryParseTime(endStr, out double en) || en <= st) continue;
                var sb = new StringBuilder();
                for (int j = i + 1; j < lines.Length; j++)
                {
                    string body = lines[j].Trim();
                    if (body.Length == 0 || body.IndexOf("-->", StringComparison.Ordinal) >= 0) break;
                    if (body.StartsWith("NOTE", StringComparison.Ordinal)) break;
                    // Strip SRT numeric index line immediately after a block? (handled by block boundary check below)
                    if (sb.Length > 0) sb.Append(' ');
                    sb.Append(body);
                }
                string text = CleanText(sb.ToString());
                if (text.Length > 0) result.Add(new SubtitleCue { Start = st, End = en, Text = text });
            }
            // Drop accidental numeric-only phantom cues if block parser merged an index line (defensive)
            result.Sort((a, b) => a.Start.CompareTo(b.Start));
            return result;
        }

        private static bool TryParseTime(string s, out double sec)
        {
            sec = 0;
            s = s.Trim().Replace(',', '.');
            string[] parts = s.Split(':');
            if (parts.Length < 2 || parts.Length > 3) return false;
            double last; if (!double.TryParse(parts[parts.Length - 1], NumberStyles.Float, CultureInfo.InvariantCulture, out last)) return false;
            if (last < 0 || last >= 61) return false;
            if (parts.Length == 3)
            {
                int h, m;
                if (!int.TryParse(parts[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out h)) return false;
                if (!int.TryParse(parts[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out m)) return false;
                if (h < 0 || m < 0 || m >= 60) return false;
                sec = h * 3600 + m * 60 + last;
                return true;
            }
            else
            {
                int m; if (!int.TryParse(parts[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out m) || m < 0) return false;
                sec = m * 60 + last;
                return true;
            }
        }

        private static string CleanText(string s)
        {
            if (string.IsNullOrEmpty(s)) return "";
            string t = s.Replace("\\N", " ").Replace("\\n", " ");
            t = Regex.Replace(t, @"\{[^}]*\}", "");
            t = Regex.Replace(t, @"<[^>]+>", "");
            t = WebUtility.HtmlDecode(t);
            t = Regex.Replace(t, @"\s+", " ");
            return t.Trim();
        }

        private static string FormatTs(double sec)
        {
            if (sec < 0) sec = 0;
            long ms = (long)Math.Round(sec * 1000.0);
            long hh = ms / 3600000; ms %= 3600000;
            long mm = ms / 60000; ms %= 60000;
            long ss = ms / 1000; ms %= 1000;
            return string.Format(CultureInfo.InvariantCulture, "{0:00}:{1:00}:{2:00}.{3:000}", hh, mm, ss, ms);
        }

        public static string FormatVtt(IReadOnlyList<SubtitleCue> cues)
        {
            var sb = new StringBuilder();
            sb.Append("WEBVTT\n\n");
            for (int i = 0; i < cues.Count; i++)
            {
                var c = cues[i];
                sb.Append((i + 1).ToString(CultureInfo.InvariantCulture)).Append('\n');
                sb.Append(FormatTs(c.Start)).Append(" --> ").Append(FormatTs(c.End)).Append('\n');
                sb.Append(c.Text.Replace("\n", " ").Replace("\r", "")).Append("\n\n");
            }
            return sb.ToString();
        }

        public static string ComputeContentHash(IReadOnlyList<SubtitleCue> cues)
        {
            var sb = new StringBuilder();
            for (int i = 0; i < cues.Count; i++)
            {
                sb.Append(cues[i].Start.ToString("0.000", CultureInfo.InvariantCulture)).Append('|')
                  .Append(cues[i].End.ToString("0.000", CultureInfo.InvariantCulture)).Append('|')
                  .Append(cues[i].Text).Append('\n');
            }
            byte[] hash = System.Security.Cryptography.SHA256.HashData(Encoding.UTF8.GetBytes(sb.ToString()));
            return Convert.ToHexString(hash).ToLowerInvariant();
        }

        // ---------------- Subtitle text loading (external URL / local file / HLS playlist) ----------------
        public static async Task<string> DownloadTextAsync(string urlOrPath, Dictionary<string, string> headers, CancellationToken ct)
        {
            if (string.IsNullOrWhiteSpace(urlOrPath)) return null;
            byte[] bytes;
            if (urlOrPath.StartsWith("http://", StringComparison.OrdinalIgnoreCase) || urlOrPath.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
            {
                using var req = new HttpRequestMessage(HttpMethod.Get, urlOrPath);
                req.Headers.TryAddWithoutValidation("User-Agent", ChromeUa);
                if (headers != null)
                {
                    foreach (var kv in headers)
                    {
                        if (kv.Key.Equals("User-Agent", StringComparison.OrdinalIgnoreCase) || kv.Key.Equals("Referer", StringComparison.OrdinalIgnoreCase) || kv.Key.Equals("Origin", StringComparison.OrdinalIgnoreCase))
                            req.Headers.TryAddWithoutValidation(kv.Key, kv.Value);
                    }
                }
                using var resp = await SubHttp.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
                resp.EnsureSuccessStatusCode();
                using var ms = new MemoryStream();
                using (var st = await resp.Content.ReadAsStreamAsync(ct).ConfigureAwait(false))
                {
                    byte[] buf = new byte[65536]; int r;
                    while ((r = await st.ReadAsync(buf, 0, buf.Length, ct).ConfigureAwait(false)) > 0)
                    {
                        ms.Write(buf, 0, r);
                        if (ms.Length > 16L * 1024 * 1024) throw new Exception("字幕文件过大（>16MB），已停止读取");
                    }
                }
                bytes = ms.ToArray();
            }
            else
            {
                if (!File.Exists(urlOrPath)) return null;
                bytes = await File.ReadAllBytesAsync(urlOrPath, ct).ConfigureAwait(false);
            }
            return DecodeBytes(bytes);
        }

        private static string DecodeBytes(byte[] bytes)
        {
            if (bytes == null || bytes.Length == 0) return "";
            try
            {
                if (bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF)
                    return Encoding.UTF8.GetString(bytes, 3, bytes.Length - 3);
                if (bytes.Length >= 2 && bytes[0] == 0xFF && bytes[1] == 0xFE)
                    return Encoding.Unicode.GetString(bytes, 2, bytes.Length - 2);
                if (bytes.Length >= 2 && bytes[0] == 0xFE && bytes[1] == 0xFF)
                    return Encoding.BigEndianUnicode.GetString(bytes, 2, bytes.Length - 2);
                var strict = new UTF8Encoding(false, true);
                return strict.GetString(bytes);
            }
            catch (DecoderFallbackException)
            {
                try { return Encoding.GetEncoding("GB18030").GetString(bytes); }
                catch { return Encoding.UTF8.GetString(bytes); }
            }
        }

        public static async Task<List<SubtitleCue>> TryExtractHlsCuesAsync(string mediaUrl, string trackLang, string trackTitle, Dictionary<string, string> headers, CancellationToken ct)
        {
            if (string.IsNullOrEmpty(mediaUrl) || mediaUrl.IndexOf(".m3u8", StringComparison.OrdinalIgnoreCase) < 0) return null;
            string master = await DownloadTextAsync(mediaUrl, headers, ct).ConfigureAwait(false);
            if (string.IsNullOrEmpty(master) || master.IndexOf("#EXT-X-MEDIA", StringComparison.Ordinal) < 0) return null;

            var candidates = new List<(string name, string lang, string uri)>();
            foreach (string rawLine in master.Split('\n'))
            {
                string line = rawLine.Trim();
                if (!line.StartsWith("#EXT-X-MEDIA:", StringComparison.OrdinalIgnoreCase) || line.IndexOf("TYPE=SUBTITLES", StringComparison.OrdinalIgnoreCase) < 0) continue;
                string name = GetAttr(line, "NAME"), lang = GetAttr(line, "LANGUAGE"), uri = GetAttr(line, "URI");
                if (string.IsNullOrEmpty(uri)) continue;
                candidates.Add((name, lang, uri));
            }
            if (candidates.Count == 0) return null;
            string normLang = (trackLang ?? "").ToLowerInvariant();
            string prefix2 = normLang.Length >= 2 ? normLang.Substring(0, 2) : normLang;
            string matchedName = null, matchedLang = null, matchedUri = null;
            foreach (var c in candidates)
            {
                if (!string.IsNullOrEmpty(trackLang) && !string.IsNullOrEmpty(c.lang) &&
                    ((prefix2.Length >= 2 && c.lang.StartsWith(prefix2, StringComparison.OrdinalIgnoreCase)) || trackLang.StartsWith(c.lang, StringComparison.OrdinalIgnoreCase)))
                { matchedName = c.name; matchedLang = c.lang; matchedUri = c.uri; break; }
            }
            if (string.IsNullOrEmpty(matchedUri) && !string.IsNullOrEmpty(trackTitle))
            {
                string tClean = Regex.Replace(trackTitle.ToLowerInvariant(), @"\[[^\]]*\]|\s+", "");
                foreach (var c in candidates)
                {
                    if (!string.IsNullOrEmpty(c.name) && tClean.Contains(c.name.ToLowerInvariant()))
                    { matchedName = c.name; matchedLang = c.lang; matchedUri = c.uri; break; }
                }
            }
            if (string.IsNullOrEmpty(matchedUri) && candidates.Count == 1)
            { matchedName = candidates[0].name; matchedLang = candidates[0].lang; matchedUri = candidates[0].uri; }
            if (string.IsNullOrEmpty(matchedUri)) return null;
            string chosenUri = new Uri(new Uri(mediaUrl), matchedUri).ToString();

            string playlist = await DownloadTextAsync(chosenUri, headers, ct).ConfigureAwait(false);
            if (string.IsNullOrEmpty(playlist)) return null;
            var segUrls = new List<string>();
            string plNorm = playlist.Replace("\r\n", "\n");
            foreach (string rawLine in plNorm.Split('\n'))
            {
                string line = rawLine.Trim();
                if (line.StartsWith("#EXT-X-MAP:", StringComparison.OrdinalIgnoreCase)) continue;
                if (line.Length == 0 || line.StartsWith("#")) continue;
                segUrls.Add(new Uri(new Uri(chosenUri), line).ToString());
            }
            if (segUrls.Count == 0) return null;

            var texts = new string[segUrls.Count];
            var gates = new SemaphoreSlim(4, 4);
            var tasks = new Task[segUrls.Count];
            for (int i = 0; i < segUrls.Count; i++)
            {
                int idx = i;
                tasks[i] = Task.Run(async () =>
                {
                    await gates.WaitAsync(ct).ConfigureAwait(false);
                    try { texts[idx] = await DownloadTextAsync(segUrls[idx], headers, ct).ConfigureAwait(false); }
                    catch { texts[idx] = ""; }
                    finally { gates.Release(); }
                });
            }
            await Task.WhenAll(tasks).ConfigureAwait(false);
            gates.Dispose();

            double firstMapLocal = 0, firstMapTs = 0; bool haveFirstMap = false;
            var merged = new List<SubtitleCue>();
            for (int i = 0; i < texts.Length; i++)
            {
                string segTxt = texts[i];
                if (string.IsNullOrEmpty(segTxt)) continue;
                double delta = 0;
                var mm = Regex.Match(segTxt, @"X-TIMESTAMP-MAP\s*=\s*(?:LOCAL:([^,\r\n]+),\s*MPEGTS:(\d+)|MPEGTS:(\d+),\s*LOCAL:([^,\r\n]+))");
                if (mm.Success)
                {
                    string locS = mm.Groups[1].Success ? mm.Groups[1].Value : mm.Groups[4].Value;
                    string tsS = mm.Groups[2].Success ? mm.Groups[2].Value : mm.Groups[3].Value;
                    double.TryParse(tsS, NumberStyles.Float, CultureInfo.InvariantCulture, out double tsVal);
                    if (TryParseTime(locS, out double locVal))
                    {
                        if (!haveFirstMap) { firstMapLocal = locVal; firstMapTs = tsVal; haveFirstMap = true; }
                        delta = (tsVal - firstMapTs) / 90000.0 - (locVal - firstMapLocal);
                    }
                }
                foreach (var c in ParseCues(segTxt))
                {
                    c.Start += delta; c.End += delta;
                    if (c.End <= c.Start) continue;
                    if (merged.Count > 0)
                    {
                        var last = merged[merged.Count - 1];
                        if (last.Text == c.Text && Math.Abs(last.Start - c.Start) < 0.35) continue;
                    }
                    merged.Add(c);
                }
            }
            merged.Sort((a, b) => a.Start.CompareTo(b.Start));
            return merged.Count > 0 ? merged : null;
        }

        private static string GetAttr(string line, string key)
        {
            var m = Regex.Match(line, "(?:^|[,:\\s])" + Regex.Escape(key) + "=(?:\"([^\"]*)\"|([^,\\s]+))");
            if (!m.Success) return "";
            return m.Groups[1].Success ? m.Groups[1].Value : m.Groups[2].Value;
        }

        // ---------------- Bing online translation ----------------
        private static async Task<BingToken> EnsureTokenAsync(bool forceRefresh, CancellationToken ct)
        {
            lock (TokLock)
            {
                if (!forceRefresh && _cachedTok != null && (DateTime.UtcNow - _cachedTok.FetchedUtc).TotalMinutes < 40)
                    return _cachedTok;
            }
            using var req = new HttpRequestMessage(HttpMethod.Get, "https://cn.bing.com/translator");
            req.Headers.TryAddWithoutValidation("User-Agent", ChromeUa);
            req.Headers.TryAddWithoutValidation("Accept-Language", "zh-CN,zh;q=0.9");
            using var resp = await BingHttp.SendAsync(req, ct).ConfigureAwait(false);
            resp.EnsureSuccessStatusCode();
            string html = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);

            var ab = Regex.Match(html, @"params_AbusePreventionHelper\s*=\s*\[\s*(\d+)\s*,\s*""([^""]+)""\s*,\s*(\d+)\s*\]");
            var igm = Regex.Match(html, @"IG\s*:\s*""([A-Za-z0-9]+)""");
            var iidm = Regex.Match(html, @"data-iid=""([^""]+)""");
            if (!ab.Success || !igm.Success || !iidm.Success) throw new Exception("必应翻译令牌获取失败（页面格式变动或被拦截）");
            var tok = new BingToken { Key = ab.Groups[1].Value, Token = ab.Groups[2].Value, Ig = igm.Groups[1].Value, Iid = iidm.Groups[1].Value, FetchedUtc = DateTime.UtcNow };
            lock (TokLock) { _cachedTok = tok; }
            return tok;
        }

        private static async Task<string[]> TranslateOnceAsync(List<string> lines, bool forceToken, CancellationToken ct)
        {
            var tok = await EnsureTokenAsync(forceToken, ct).ConfigureAwait(false);
            string joined = string.Join("\n", lines);
            var kvps = new List<KeyValuePair<string, string>>
            {
                new KeyValuePair<string, string>("fromLang", "en"),
                new KeyValuePair<string, string>("to", "zh-Hans"),
                new KeyValuePair<string, string>("text", joined),
                new KeyValuePair<string, string>("key", tok.Key),
                new KeyValuePair<string, string>("token", tok.Token)
            };
            using var content = new FormUrlEncodedContent(kvps);
            using var req = new HttpRequestMessage(HttpMethod.Post, "https://cn.bing.com/ttranslatev3?isVertical=1&IG=" + Uri.EscapeDataString(tok.Ig) + "&IID=" + Uri.EscapeDataString(tok.Iid));
            req.Headers.TryAddWithoutValidation("User-Agent", ChromeUa);
            req.Headers.TryAddWithoutValidation("Referer", "https://cn.bing.com/translator");
            req.Headers.TryAddWithoutValidation("Origin", "https://cn.bing.com");
            req.Content = content;

            using var resp = await BingHttp.SendAsync(req, ct).ConfigureAwait(false);
            int code = (int)resp.StatusCode;
            if (code == 401 || code == 403)
            {
                lock (TokLock) { _cachedTok = null; }
                throw new BingAuthException("HTTP " + code);
            }
            string body = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            if (code != 200) throw new HttpRequestException("Bing 翻译接口返回 HTTP " + code + "（可能触发限流）");

            using var doc = JsonDocument.Parse(body);
            if (doc.RootElement.ValueKind != JsonValueKind.Array || doc.RootElement.GetArrayLength() == 0)
                throw new Exception("必应返回了非预期响应格式");
            var root0 = doc.RootElement[0];
            string outText = null;
            if (root0.TryGetProperty("translations", out var trs) && trs.ValueKind == JsonValueKind.Array && trs.GetArrayLength() > 0 &&
                trs[0].TryGetProperty("text", out var tp))
            {
                outText = tp.GetString() ?? "";
            }
            if (outText == null) throw new Exception("必应响应里缺少翻译文本");
            string[] arr = outText.Replace("\r\n", "\n").Split(new char[] { '\n' }, StringSplitOptions.None);
            for (int i = 0; i < arr.Length; i++) arr[i] = arr[i].Trim();
            return arr;
        }

        private static async Task<List<string>> TranslateBatchSmartAsync(List<string> lines, CancellationToken ct, int depth = 0)
        {
            const int maxAttempts = 5;
            for (int attempt = 1; attempt <= maxAttempts; attempt++)
            {
                ct.ThrowIfCancellationRequested();
                bool authFailed = false;
                try
                {
                    string[] outLines = await TranslateOnceAsync(lines, false, ct).ConfigureAwait(false);
                    if (outLines.Length == lines.Count)
                        return new List<string>(outLines);
                    if (lines.Count > 1 && depth < 6)
                        return await TranslateSplitAsync(lines, ct, depth).ConfigureAwait(false);
                    // single-line line-count mismatch: fall through to retry
                }
                catch (BingAuthException) { authFailed = true; }
                catch (OperationCanceledException) { throw; }
                catch (HttpRequestException) { }
                catch (Exception) { }

                if (authFailed)
                {
                    try { await EnsureTokenAsync(true, ct).ConfigureAwait(false); } catch { }
                }
                if (attempt < maxAttempts)
                    await Task.Delay(TimeSpan.FromMilliseconds(1200 * attempt), ct).ConfigureAwait(false);
            }
            if (lines.Count > 1) return await TranslateSplitAsync(lines, ct, depth).ConfigureAwait(false);
            // Single stubborn line after many retries: keep original text so one bad line never aborts the whole episode
            return new List<string>(lines);
        }

        private static async Task<List<string>> TranslateSplitAsync(List<string> lines, CancellationToken ct, int depth)
        {
            int mid = lines.Count / 2;
            var left = await TranslateBatchSmartAsync(lines.GetRange(0, mid), ct, depth + 1).ConfigureAwait(false);
            var right = await TranslateBatchSmartAsync(lines.GetRange(mid, lines.Count - mid), ct, depth + 1).ConfigureAwait(false);
            left.AddRange(right);
            return left;
        }

        public static async Task<string[]> TranslateCuesAsync(IReadOnlyList<SubtitleCue> cues, Func<int, int, Task> progress, CancellationToken ct)
        {
            int n = cues.Count;
            var result = new string[n];
            var indices = new List<int>();
            for (int i = 0; i < n; i++)
            {
                string t = cues[i].Text ?? "";
                if (t.IndexOfAny("abcdefghijklmnopqrstuvwxyzABCDEFGHIJKLMNOPQRSTUVWXYZ".ToCharArray()) >= 0) indices.Add(i);
                else result[i] = t;
            }
            int total = indices.Count;
            if (total == 0)
            {
                if (progress != null) await progress(0, 0).ConfigureAwait(false);
                return result;
            }

            // Flatten internal newlines and group into small batches (<=18 lines, <=900 chars) for fast & accurate line alignment.
            var batches = new List<List<int>>();
            var cur = new List<int>();
            int curChars = 0;
            foreach (int idx in indices)
            {
                string flat = Regex.Replace(cues[idx].Text ?? "", @"\s+", " ").Trim();
                int len = flat.Length + 1;
                if (cur.Count >= 18 || (cur.Count > 0 && curChars + len > 900))
                {
                    batches.Add(cur); cur = new List<int>(); curChars = 0;
                }
                cur.Add(idx); curChars += len;
            }
            if (cur.Count > 0) batches.Add(cur);

            int nextBatch = -1;
            int completed = 0;
            int workerCount = Math.Min(2, batches.Count);
            var workers = new List<Task>();
            for (int w = 0; w < workerCount; w++)
            {
                workers.Add(Task.Run(async () =>
                {
                    while (true)
                    {
                        ct.ThrowIfCancellationRequested();
                        int bIdx = Interlocked.Increment(ref nextBatch);
                        if (bIdx >= batches.Count) break;
                        var batch = batches[bIdx];
                        var inLines = batch.Select(i => Regex.Replace(cues[i].Text ?? "", @"\s+", " ").Trim()).ToList();
                        var translated = await TranslateBatchSmartAsync(inLines, ct, 0).ConfigureAwait(false);
                        for (int k = 0; k < batch.Count; k++)
                            result[batch[k]] = (k < translated.Count && !string.IsNullOrEmpty(translated[k])) ? translated[k] : inLines[Math.Min(k, inLines.Count - 1)];
                        int done = Interlocked.Add(ref completed, batch.Count);
                        if (progress != null) await progress(done, total).ConfigureAwait(false);
                        await Task.Delay(120, ct).ConfigureAwait(false);
                    }
                }));
            }
            await Task.WhenAll(workers).ConfigureAwait(false);
            return result;
        }
    }
}
