using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace PlayerShell
{
    // Multi-cat-source manager: every enabled cat source gets its own CatHost instance, workDir, port, cookie/db store and node log.
    // Routing is always by SourceConfig.Id (or SourceId on items/candidates), never by a single global Cat singleton.
    public static class CatManager
    {
        private static readonly ConcurrentDictionary<string, CatHost> _hosts = new ConcurrentDictionary<string, CatHost>(StringComparer.Ordinal);
        private static readonly SemaphoreSlim _startThrottle = new SemaphoreSlim(3, 3);

        public static CatHost GetExisting(string sourceId)
        {
            if (string.IsNullOrEmpty(sourceId)) return null;
            CatHost h;
            return _hosts.TryGetValue(sourceId, out h) ? h : null;
        }

        public static CatHost ForSource(SourceConfig src)
        {
            if (src == null || string.IsNullOrEmpty(src.Id)) return null;
            return _hosts.GetOrAdd(src.Id, id => new CatHost(Storage.GetCatWorkDir(id), id));
        }

        public static CatHost ForSourceId(string sourceId)
        {
            if (string.IsNullOrEmpty(sourceId)) return null;
            var src = Storage.Settings.Sources.FirstOrDefault(s => s.Kind == "cat" && s.Id == sourceId);
            if (src != null) return ForSource(src);
            CatHost h;
            return _hosts.TryGetValue(sourceId, out h) ? h : null;
        }

        public static async Task<bool> EnsureStartedAsync(SourceConfig src, CancellationToken ct = default)
        {
            if (src == null || src.Kind != "cat") return false;
            var host = ForSource(src);
            await _startThrottle.WaitAsync(ct);
            try
            {
                await host.EnsureStartedAsync(src.Url).WaitAsync(ct);
                return host.Running;
            }
            finally
            {
                _startThrottle.Release();
            }
        }

        public static async Task EnsureAllStartedAsync(CancellationToken ct = default)
        {
            var cats = Storage.Settings.Sources.Where(s => s.Kind == "cat" && s.On).ToList();
            if (cats.Count == 0) return;
            await Task.WhenAll(cats.Select(async src =>
            {
                try { await EnsureStartedAsync(src, ct); }
                catch (Exception ex) { Storage.Log("Cat start failed for " + src.Name + "(" + src.Id + "): " + ex.Message); }
            }));
        }

        public static async Task RestartSourceAsync(SourceConfig src)
        {
            if (src == null || string.IsNullOrEmpty(src.Id)) return;
            CatHost old;
            if (_hosts.TryRemove(src.Id, out old))
            {
                try { old.StopProcess(); old.Dispose(); } catch { }
            }
            Storage.GetCatWorkDir(src.Id);
            // Fresh instance reads its own workDir; clear stale bundle cache check by forcing EnsureStarted
            await EnsureStartedAsync(src);
        }

        public static void StopSource(string sourceId)
        {
            if (string.IsNullOrEmpty(sourceId)) return;
            CatHost h;
            if (_hosts.TryRemove(sourceId, out h))
            {
                try { h.StopProcess(); h.Dispose(); } catch { }
            }
        }

        public static List<CatHost> All => _hosts.Values.ToList();

        public static void DisposeAll()
        {
            foreach (var kv in _hosts.ToList())
            {
                try { kv.Value.StopProcess(); kv.Value.Dispose(); } catch { }
                _hosts.TryRemove(kv.Key, out _);
            }
        }
    }
}
