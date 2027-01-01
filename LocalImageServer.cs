using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace PlayerShell
{
    public class LocalImageServer : IDisposable
    {
        public int Port { get; private set; }
        public string BaseUrl => "http://127.0.0.1:" + Port;
        public string Token { get; } = Guid.NewGuid().ToString("N");
        private HttpListener _listener;
        private CancellationTokenSource _cts = new CancellationTokenSource();
        // r52: redirects are followed by hand (each hop re-validated) and the connect callback only dials addresses that passed
        // the private-range check for that exact host:port, which closes the DNS-rebinding gap between check and connect.
        private const long MaxImageBytes = 15L * 1024 * 1024;
        private const int MaxRedirects = 3;
        private static readonly TimeSpan PinTtl = TimeSpan.FromSeconds(20);
        private static readonly ConcurrentDictionary<string, (IPAddress[] ips, DateTime expiresUtc)> _pinnedHosts = new ConcurrentDictionary<string, (IPAddress[], DateTime)>();
        private readonly HttpClient _http = CreateImageClient();

        private static string HostPortKey(string host, int port) => host.Trim('[', ']').ToLowerInvariant() + ":" + port;

        // The system proxy (e.g. Clash) when one is configured: with a proxy the connect endpoint IS the proxy, not the image host.
        private static readonly Lazy<(string host, int port)?> SystemProxyEndpoint = new Lazy<(string host, int port)?>(() =>
        {
            try
            {
                var pu = HttpClient.DefaultProxy?.GetProxy(new Uri("https://example.invalid/"));
                return pu != null && !string.IsNullOrEmpty(pu.Host) ? (pu.Host.Trim('[', ']'), pu.Port) : ((string, int)?)null;
            }
            catch { return null; }
        });

        private static bool IsSystemProxyEndpoint(string host, int port)
        {
            var sp = SystemProxyEndpoint.Value;
            return sp.HasValue && sp.Value.Item2 == port && string.Equals(sp.Value.Item1, host.Trim('[', ']'), StringComparison.OrdinalIgnoreCase);
        }

        private static HttpClient CreateImageClient()
        {
            var handler = new SocketsHttpHandler
            {
                AllowAutoRedirect = false,
                AutomaticDecompression = DecompressionMethods.All,
                ConnectTimeout = TimeSpan.FromSeconds(10),
                ConnectCallback = async (ctx, ct) =>
                {
                    var ep = ctx.DnsEndPoint;
                    IPAddress[] targets;
                    if (_pinnedHosts.TryGetValue(HostPortKey(ep.Host, ep.Port), out var pin) && pin.expiresUtc > DateTime.UtcNow) targets = pin.ips;
                    else if (IsSystemProxyEndpoint(ep.Host, ep.Port)) targets = await Dns.GetHostAddressesAsync(ep.Host, ct).ConfigureAwait(false);
                    else throw new InvalidOperationException("image host was not validated: " + ep.Host);
                    Exception last = null;
                    foreach (var ip in targets)
                    {
                        var socket = new Socket(SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
                        try
                        {
                            await socket.ConnectAsync(new IPEndPoint(ip, ep.Port), ct).ConfigureAwait(false);
                            return new NetworkStream(socket, ownsSocket: true);
                        }
                        catch (Exception ex) { last = ex; socket.Dispose(); }
                    }
                    throw last ?? new SocketException((int)SocketError.HostNotFound);
                }
            };
            return new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(15) };
        }

        // Resolve the URL host, require every answer to be public, and remember the answers for the connect callback.
        private static async Task<bool> TryPinHostAsync(Uri uri)
        {
            string host = uri.Host.Trim('[', ']');
            IPAddress[] ips;
            if (IPAddress.TryParse(host, out var literal)) ips = new[] { literal };
            else
            {
                try { ips = await Dns.GetHostAddressesAsync(host).ConfigureAwait(false); }
                catch { return false; }
            }
            if (ips == null || ips.Length == 0) return false;
            foreach (var ip in ips) if (AppRules.IsPrivateOrLocalAddress(ip)) return false;
            Array.Sort(ips, (a, b) => a.AddressFamily == b.AddressFamily ? 0 : (a.AddressFamily == AddressFamily.InterNetwork ? -1 : 1)); // IPv4 first
            if (_pinnedHosts.Count > 1024)
                foreach (var kv in _pinnedHosts) if (kv.Value.expiresUtc <= DateTime.UtcNow) _pinnedHosts.TryRemove(kv.Key, out _);
            _pinnedHosts[HostPortKey(host, uri.Port)] = (ips, DateTime.UtcNow + PinTtl);
            return true;
        }

        // Stream to memory with a hard cap so a hostile url cannot balloon memory or the disk cache.
        private static async Task<byte[]> ReadLimitedAsync(HttpContent content, long max)
        {
            await using var s = await content.ReadAsStreamAsync().ConfigureAwait(false);
            using var ms = new MemoryStream(32768);
            var buf = new byte[81920];
            int n, total = 0;
            while ((n = await s.ReadAsync(buf, 0, buf.Length).ConfigureAwait(false)) > 0)
            {
                total += n;
                if (total > max) throw new Exception("img exceeds size cap");
                ms.Write(buf, 0, n);
            }
            return ms.ToArray();
        }
        private readonly ConcurrentDictionary<string, Lazy<Task<ImageEntry>>> _mem = new ConcurrentDictionary<string, Lazy<Task<ImageEntry>>>();
        private readonly Queue<string> _memOrder = new Queue<string>();
        private readonly ConcurrentDictionary<string, long> _failedAt = new ConcurrentDictionary<string, long>();
        private const int MaxMemEntries = 600;
        private const long DiskSoftCapBytes = 50L * 1024 * 1024;

        private class ImageEntry
        {
            public byte[] Data;
            public string ContentType;
        }

        public static int GetFreePort(int start = 23981)
        {
            for (int p = start; p < start + 100; p++)
            {
                try
                {
                    var l = new TcpListener(IPAddress.Loopback, p);
                    l.Start();
                    l.Stop();
                    return p;
                }
                catch { }
            }
            var l2 = new TcpListener(IPAddress.Loopback, 0);
            l2.Start();
            int port = ((IPEndPoint)l2.LocalEndpoint).Port;
            l2.Stop();
            return port;
        }

        public void Start()
        {
            Port = GetFreePort(23981);
            _http.Timeout = TimeSpan.FromSeconds(15);
            _listener = new HttpListener();
            _listener.Prefixes.Add(BaseUrl + "/");
            _listener.Start();
            Task.Run(AcceptLoop);
            Storage.Log("ImageServer listening at " + BaseUrl);
        }

        private async Task AcceptLoop()
        {
            while (!_cts.IsCancellationRequested)
            {
                HttpListenerContext ctx;
                try { ctx = await _listener.GetContextAsync(); }
                catch { break; }
                _ = Task.Run(() => Handle(ctx));
            }
        }

        private async Task Handle(HttpListenerContext ctx)
        {
            try
            {
                string path = ctx.Request.Url.AbsolutePath.ToLowerInvariant();
                if (path == "/ping")
                {
                    await WriteBytes(ctx, 200, "application/json; charset=utf-8", Encoding.UTF8.GetBytes("{\"ok\":true}"));
                    return;
                }
                if (path == "/img")
                {
                    // Require session token and only allow remote http/https images (no local/intranet fetch proxy).
                    if (!string.Equals(ctx.Request.QueryString["k"], Token, StringComparison.Ordinal))
                    {
                        await WriteBytes(ctx, 403, "text/plain", Encoding.UTF8.GetBytes("forbidden"));
                        return;
                    }
                    string u = ctx.Request.QueryString["u"];
                    if (string.IsNullOrWhiteSpace(u) || !AppRules.IsSafeRemoteImageUrl(u))
                    {
                        await WriteBytes(ctx, 400, "text/plain", Encoding.UTF8.GetBytes("bad u"));
                        return;
                    }

                    // Negative cache: recently failed URL -> fast 404, don't hammer upstream on every repaint
                    if (_failedAt.TryGetValue(u, out long ft) && (DateTime.UtcNow.Ticks - ft) < TimeSpan.FromSeconds(60).Ticks)
                    {
                        await WriteBytes(ctx, 404, "text/plain", Encoding.UTF8.GetBytes("nf"));
                        return;
                    }

                    string ct;
                    byte[] data;
                    try
                    {
                        var lazy = _mem.GetOrAdd(u, key =>
                        {
                            lock (_memOrder)
                            {
                                _memOrder.Enqueue(key);
                                while (_memOrder.Count > MaxMemEntries)
                                {
                                    string ev = _memOrder.Dequeue();
                                    if (!string.Equals(ev, key, StringComparison.Ordinal)) _mem.TryRemove(ev, out _);
                                }
                            }
                            return new Lazy<Task<ImageEntry>>(() => FetchCached(key));
                        });
                        var entry = await lazy.Value.ConfigureAwait(false);
                        ct = entry.ContentType;
                        data = entry.Data;
                        _failedAt.TryRemove(u, out _);
                    }
                    catch
                    {
                        // Crucial: remove failed lazy task from _mem, otherwise every retry returns the cached exception forever
                        _mem.TryRemove(u, out _);
                        _failedAt[u] = DateTime.UtcNow.Ticks;
                        if (_failedAt.Count > 5000)
                        {
                            foreach (var kv in _failedAt)
                                if (DateTime.UtcNow.Ticks - kv.Value > TimeSpan.FromMinutes(10).Ticks) _failedAt.TryRemove(kv.Key, out _);
                        }
                        await WriteBytes(ctx, 404, "text/plain", Encoding.UTF8.GetBytes("nf"));
                        return;
                    }
                    ctx.Response.Headers["Cache-Control"] = "public, max-age=86400";
                    ctx.Response.Headers["Access-Control-Allow-Origin"] = "*";
                    await WriteBytes(ctx, 200, ct, data);
                    return;
                }
                await WriteBytes(ctx, 404, "text/plain", Encoding.UTF8.GetBytes("nf"));
            }
            catch
            {
                try { ctx.Response.StatusCode = 500; ctx.Response.Close(); } catch { }
            }
        }

        private static async Task WriteBytes(HttpListenerContext ctx, int status, string ct, byte[] data)
        {
            try
            {
                ctx.Response.StatusCode = status;
                ctx.Response.ContentType = ct;
                ctx.Response.ContentLength64 = data.Length;
                await ctx.Response.OutputStream.WriteAsync(data, 0, data.Length);
                ctx.Response.Close();
            }
            catch { try { ctx.Response.Close(); } catch { } }
        }

        private async Task<ImageEntry> FetchCached(string url)
        {
            string hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(url)));
            string fData = Path.Combine(Storage.ImgCacheDir, hash + ".bin");
            string fCt = Path.Combine(Storage.ImgCacheDir, hash + ".ct");
            if (File.Exists(fData) && File.Exists(fCt))
            {
                try
                {
                    return new ImageEntry { Data = await File.ReadAllBytesAsync(fData), ContentType = (await File.ReadAllTextAsync(fCt)).Trim() };
                }
                catch { }
            }

            byte[] bytes;
            string ct;
            string current = url;
            for (int hop = 0; ; hop++)
            {
                var uri = new Uri(current, UriKind.Absolute);
                // Literal rules first, then DNS: a name that resolves into the intranet is refused just like a literal private IP.
                if (!AppRules.IsSafeRemoteImageUrl(current) || !await TryPinHostAsync(uri).ConfigureAwait(false))
                    throw new Exception("img url rejected");
                using var req = new HttpRequestMessage(HttpMethod.Get, uri);
                req.Headers.TryAddWithoutValidation("User-Agent", "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/126.0.0.0 Safari/537.36");
                if (uri.Host.EndsWith("doubanio.com", StringComparison.OrdinalIgnoreCase) || uri.Host.EndsWith("douban.com", StringComparison.OrdinalIgnoreCase))
                    req.Headers.TryAddWithoutValidation("Referer", "https://movie.douban.com/");

                using var resp = await _http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead).ConfigureAwait(false);
                int code = (int)resp.StatusCode;
                if (code >= 300 && code < 400)
                {
                    var loc = resp.Headers.Location;
                    if (loc == null || hop >= MaxRedirects) throw new Exception("img redirect rejected");
                    current = new Uri(uri, loc).ToString();
                    continue;
                }
                if (!resp.IsSuccessStatusCode) throw new Exception("img status " + code);
                if (resp.Content.Headers.ContentLength.HasValue && resp.Content.Headers.ContentLength.Value > MaxImageBytes)
                    throw new Exception("img too large");
                bytes = await ReadLimitedAsync(resp.Content, MaxImageBytes).ConfigureAwait(false);
                ct = resp.Content.Headers.ContentType != null ? resp.Content.Headers.ContentType.ToString() : "image/jpeg";
                break;
            }
            if (string.IsNullOrEmpty(ct) || !ct.StartsWith("image/", StringComparison.OrdinalIgnoreCase)) ct = "image/jpeg";

            try
            {
                await File.WriteAllBytesAsync(fData + ".part", bytes);
                File.Move(fData + ".part", fData, true);
                await File.WriteAllTextAsync(fCt, ct);
            }
            catch { }

            return new ImageEntry { Data = bytes, ContentType = ct };
        }

        public string ProxyUrl(string rawUrl)
        {
            if (string.IsNullOrWhiteSpace(rawUrl)) return "";
            rawUrl = rawUrl.Trim();
            if (rawUrl.StartsWith("//")) rawUrl = "https:" + rawUrl;
            if (!rawUrl.StartsWith("http", StringComparison.OrdinalIgnoreCase)) return rawUrl;
            return BaseUrl + "/img?k=" + Token + "&u=" + Uri.EscapeDataString(rawUrl);
        }

        // Clear in-memory and disk together so memory never serves entries deleted from disk.
        public void TrimDiskAndMemory(long maxBytes = DiskSoftCapBytes)
        {
            lock (_memOrder) { _memOrder.Clear(); }
            _mem.Clear();
            try
            {
                if (!Directory.Exists(Storage.ImgCacheDir)) return;
                var bins = Directory.GetFiles(Storage.ImgCacheDir, "*.bin").Select(f => new FileInfo(f)).ToList();
                long total = bins.Sum(f => f.Length);
                if (total <= maxBytes) return;
                foreach (var f in bins.OrderBy(f => f.LastWriteTimeUtc))
                {
                    if (total <= maxBytes * 3 / 4) break;
                    try
                    {
                        long len = f.Length;
                        File.Delete(f.FullName);
                        string ct = Path.Combine(Storage.ImgCacheDir, Path.GetFileNameWithoutExtension(f.Name) + ".ct");
                        if (File.Exists(ct)) File.Delete(ct);
                        total -= len;
                    }
                    catch { }
                }
            }
            catch { }
        }

        public void ClearAll()
        {
            lock (_memOrder) { _memOrder.Clear(); }
            _mem.Clear();
            _failedAt.Clear();
            try
            {
                foreach (var f in Directory.GetFiles(Storage.ImgCacheDir))
                {
                    try { File.Delete(f); } catch { }
                }
            }
            catch { }
        }

        public void Dispose()
        {
            try { _cts.Cancel(); _listener?.Stop(); _listener?.Close(); } catch { }
        }
    }
}
