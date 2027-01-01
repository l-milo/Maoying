using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace PlayerShell
{
    public class Bridge
    {
        private readonly MainForm _main;
        private int _searchPushSeq = 0;
        private readonly object _taskGate = new object();
        private CancellationTokenSource _activeSearchCts;
        private CancellationTokenSource _activeIncSearchCts;
        private CancellationTokenSource _activeDetailCts;
        private CancellationTokenSource _activeShelfCts;

        public Bridge(MainForm main) { _main = main; AppServices.PostToMainWeb = (m) => _main.PostToWeb(m); AppServices.EnsureProbeHubWired(); }

        // Cancel + replace active CTS without disposing it synchronously (avoids ObjectDisposedException
        // in downstream CreateLinkedTokenSource / Register racing on worker threads; GC reclaims it safely).
        private CancellationToken NewTaskToken(ref CancellationTokenSource field)
        {
            lock (_taskGate)
            {
                try { field?.Cancel(); } catch { }
                var cts = new CancellationTokenSource();
                field = cts;
                return cts.Token;
            }
        }

        private void CancelRef(ref CancellationTokenSource field)
        {
            lock (_taskGate)
            {
                try { field?.Cancel(); } catch { }
            }
        }

        private string S(JsonElement arr, int i, string def = "")
        {
            try
            {
                if (arr.ValueKind == JsonValueKind.Array && i < arr.GetArrayLength())
                {
                    var el = arr[i];
                    if (el.ValueKind == JsonValueKind.String) return el.GetString() ?? def;
                    if (el.ValueKind == JsonValueKind.Number || el.ValueKind == JsonValueKind.True || el.ValueKind == JsonValueKind.False)
                        return el.ToString();
                    if (el.ValueKind == JsonValueKind.Null) return def;
                }
            }
            catch { }
            return def;
        }

        private int I(JsonElement arr, int i, int def = 0)
        {
            string s = S(arr, i, "");
            if (int.TryParse(s, out int v)) return v;
            try { return (int)Math.Round(double.Parse(s, System.Globalization.CultureInfo.InvariantCulture)); } catch { return def; }
        }

        private double D(JsonElement arr, int i, double def = 0)
        {
            string s = S(arr, i, "");
            if (double.TryParse(s, System.Globalization.NumberStyles.Any, System.Globalization.CultureInfo.InvariantCulture, out double v)) return v;
            return def;
        }

        private bool B(JsonElement arr, int i, bool def = false)
        {
            string s = S(arr, i, "").ToLowerInvariant();
            if (s == "true" || s == "1") return true;
            if (s == "false" || s == "0") return false;
            return def;
        }

        public void OnRawMessage(string raw)
        {
            if (string.IsNullOrWhiteSpace(raw)) return;
            string reqId = "";
            string action = "";
            JsonElement args = default;
            try
            {
                using (var doc = JsonDocument.Parse(raw))
                {
                    var root = doc.RootElement;
                    if (root.TryGetProperty("id", out var idEl)) reqId = idEl.ToString();
                    if (root.TryGetProperty("action", out var acEl)) action = acEl.GetString() ?? "";
                    if (root.TryGetProperty("args", out var arEl)) args = arEl.Clone();
                }
            }
            catch (Exception ex)
            {
                Storage.Log("Bridge parse err: " + ex.Message);
                return;
            }

            if (string.IsNullOrEmpty(action)) return;
            // Task cancel & token assignment run INLINE in WebMessage arrival order (FIFO),
            // preventing cross-Task.Run scheduling races between cancelDetail and buildDetail.
            if (action == "cancelDetail") { CancelRef(ref _activeDetailCts); return; }
            if (action == "cancelSearch") { CancelRef(ref _activeSearchCts); CancelRef(ref _activeIncSearchCts); try { AppServices.ClearSearchCardProbes(); } catch { } return; }
            if (action == "cancelShelf") { CancelRef(ref _activeShelfCts); return; }
            // Window chrome commands run inline for zero-latency drag & button response.
            if (action == "winMin") { _main.WinMinimize(); return; }
            if (action == "winToggleMax") { _main.WinToggleMaximize(); return; }
            if (action == "winClose") { _main.WinClose(); return; }
            if (action == "winDragStart") { _main.StartNativeDrag(); return; }
            if (action == "mainFirstPaint") { _main.OnMainFirstPaint(); return; }
            CancellationToken taskTok = CancellationToken.None;
            if (action == "buildDetail" || action == "buildSiteDetail") taskTok = NewTaskToken(ref _activeDetailCts);
            else if (action == "globalSearch")
            {
                CancelRef(ref _activeShelfCts);
                bool isInc = args.ValueKind == JsonValueKind.Array && args.GetArrayLength() > 2 && args[2].ValueKind == JsonValueKind.True;
                if (isInc) taskTok = NewTaskToken(ref _activeIncSearchCts);
                else { CancelRef(ref _activeIncSearchCts); taskTok = NewTaskToken(ref _activeSearchCts); }
            }
            _ = Task.Run(() => DispatchAsync(reqId, action, args, taskTok));
        }

        private async Task DispatchAsync(string reqId, string action, JsonElement args, CancellationToken taskTok = default)
        {
            try
            {
                object data = null;
                switch (action)
                {
                    case "getSettings":
                        _main.ApplyTitleBarTheme(Storage.Settings.Theme);
                        data = AppServices.GetSettingsView();
                        break;
                    case "getSources":
                        data = AppServices.GetSourcesView();
                        break;
                    case "saveTheme":
                        Storage.Settings.Theme = S(args, 0, "light") == "dark" ? "dark" : "light";
                        Storage.SaveSettings();
                        _main.ApplyTitleBarTheme(Storage.Settings.Theme);
                        data = new { ok = true, theme = Storage.Settings.Theme };
                        break;
                    case "getHomeTab":
                        data = await AppServices.GetHomeTabAsync(I(args, 0, 0));
                        break;
                    case "getHomeMore":
                        data = await AppServices.GetHomeMoreAsync(I(args, 0, 0), I(args, 1, 30));
                        break;
                    case "getSitesOfSource":
                        data = await AppServices.GetSitesOfSourceAsync(S(args, 0));
                        break;
                    case "getSitePage":
                        data = await AppServices.GetSitePageAsync(S(args, 0), S(args, 1), S(args, 2), S(args, 3), I(args, 4, 1));
                        break;
                    case "getShelfHeroes":
                        data = await AppServices.GetShelfHeroesAsync(S(args, 0), S(args, 1), S(args, 2));
                        break;
                    case "cancelSearch":
                        data = new { ok = true };
                        break;
                    case "cancelDetail":
                        data = new { ok = true };
                        break;
                    case "getDetailEps":
                        data = AppServices.GetLineEpsLite(S(args, 0), S(args, 1), S(args, 2), I(args, 3, -1), S(args, 4, ""));
                        break;
                    case "globalSearch":
                        data = await HandleGlobalSearchAsync(reqId, args, taskTok);
                        break;
                    case "buildDetail":
                        data = await HandleBuildDetailAsync(reqId, args, taskTok);
                        break;
                    case "buildSiteDetail":
                    {
                        UnifiedItem item = null;
                        try
                        {
                            string arrJson = args[0].GetRawText();
                            item = JsonSerializer.Deserialize<UnifiedItem>(arrJson, AppServices.Camel);
                        }
                        catch (Exception ex) { throw new Exception("详情参数解析失败：" + ex.Message); }
                        int pEpS = I(args, 1, -1);
                        double resSecS = D(args, 2, 0);
                        CancellationToken tokS = taskTok;
                        var sessS = await AppServices.BuildDirectSiteDetailAsync(item, pEpS, resSecS, tokS);
                        try { AppServices.SubmitSessionLinesForProbe(sessS.SessionId, sessS.DefaultCandidateId); } catch { }
                        data = AppServices.BuildSessionView(sessS);
                        break;
                    }
                    case "enrichShelf":
                        // Removed: search page never runs network pixel probes (only local nominal badges).
                        data = new { ok = true, deprecated = true };
                        break;
                    case "openPlayer":
                    {
                        string sid = S(args, 0), cid = S(args, 1), lf = S(args, 2);
                        int ei = I(args, 3, 0);
                        double rs = D(args, 4, 0);
                        int li = I(args, 5, -1);
                        string luid = S(args, 6, "");
                        // User started watching -> pause pixel/speed probing (keeps queue + results), stop remaining detail text search
                        CancelRef(ref _activeDetailCts);
                        _main.OpenPlayerFromBridge(sid, cid, lf, ei, rs, li, luid);
                        data = new { opened = true };
                        break;
                    }
                    case "probeCandidate":
                    {
                        AppServices.SubmitSessionLinesForProbe(S(args, 0), S(args, 1, ""), B(args, 2, false), S(args, 3, ""));
                        data = new { ok = true };
                        break;
                    }
                    case "probeSingleLine":
                    {
                        bool foundSL = AppServices.ProbeSingleLine(S(args, 0), S(args, 1, ""), S(args, 2, ""));
                        data = new { ok = true, found = foundSL };
                        break;
                    }
                    case "probeSearchCards":
                    {
                        List<UnifiedItem> citems = new List<UnifiedItem>();
                        if (args.ValueKind == JsonValueKind.Array && args.GetArrayLength() > 0 && args[0].ValueKind == JsonValueKind.Array)
                        {
                            try { citems = JsonSerializer.Deserialize<List<UnifiedItem>>(args[0].GetRawText(), AppServices.Camel) ?? new List<UnifiedItem>(); } catch { }
                        }
                        int acc = AppServices.SubmitSearchCardProbes(citems);
                        data = new { ok = true, accepted = acc };
                        break;
                    }
                    case "getSearchHistory":
                    {
                        data = AppServices.GetSearchHistory();
                        break;
                    }
                    case "saveSearchHistory":
                    {
                        List<string> hlist = null;
                        if (args.ValueKind == JsonValueKind.Array && args.GetArrayLength() > 0 && args[0].ValueKind == JsonValueKind.Array)
                        {
                            try { hlist = JsonSerializer.Deserialize<List<string>>(args[0].GetRawText(), AppServices.Camel); } catch { }
                        }
                        data = new { ok = true, searchHistory = AppServices.SaveSearchHistory(hlist) };
                        break;
                    }
                    case "getSearchCache":
                    {
                        string qc = S(args, 0);
                        List<string> srcIdsC = null;
                        if (args.ValueKind == JsonValueKind.Array && args.GetArrayLength() > 1 && args[1].ValueKind == JsonValueKind.Array)
                        {
                            srcIdsC = new List<string>();
                            foreach (var el in args[1].EnumerateArray()) { var sv = el.ToString(); if (!string.IsNullOrEmpty(sv)) srcIdsC.Add(sv); }
                        }
                        data = AppServices.GetSearchCacheForQuery(qc, srcIdsC);
                        break;
                    }
                    case "toggleFav":
                    {
                        UnifiedItem item = null;
                        if (args.ValueKind == JsonValueKind.Array && args.GetArrayLength() > 0 && args[0].ValueKind == JsonValueKind.Object)
                            item = JsonSerializer.Deserialize<UnifiedItem>(args[0].GetRawText(), AppServices.Camel);
                        if (item == null) throw new Exception("收藏参数为空");
                        data = AppServices.ToggleFav(item);
                        break;
                    }
                    case "getFavs":
                        data = AppServices.GetFavsView();
                        break;
                    case "getHistory":
                        data = AppServices.GetHistoryView();
                        break;
                    case "clearHistory":
                        data = AppServices.ClearHistory();
                        break;
                    case "testAndSaveSource":
                        data = await AppServices.TestAndSaveSourceAsync(S(args, 0), S(args, 1), S(args, 2), S(args, 3), S(args, 4), S(args, 5), S(args, 6), B(args, 7, false));
                        break;
                    case "toggleSourceOn":
                        data = AppServices.ToggleSourceOn(S(args, 0), B(args, 1, true));
                        break;
                    case "testSource":
                        data = await AppServices.TestSourceAsync(S(args, 0));
                        break;
                    case "deleteSource":
                        data = AppServices.DeleteSource(S(args, 0));
                        break;
                    case "saveStorageClean":
                        data = AppServices.SaveStorageCleanSettings(B(args, 0, false), B(args, 1, false));
                        break;
                    case "savePlaySettings":
                        data = AppServices.SavePlaySettings(B(args, 0, true), I(args, 1, 90), I(args, 2, 120), B(args, 3, true), I(args, 4, 80));
                        break;
                    case "saveNetdiskBlock":
                        data = AppServices.SaveNetdiskBlockSettings(B(args, 0, true));
                        break;
                    case "saveCatFastStart":
                        data = AppServices.SaveCatFastStartSettings(B(args, 0, true));
                        break;
                    case "saveAutoUpdateSettings":
                        data = AppServices.SaveAutoUpdateSettings(B(args, 0, false));
                        break;
                    case "getAutoUpdateState":
                        data = AppUpdater.GetState();
                        break;
                    case "checkAppUpdate":
                        data = await AppUpdater.CheckAsync(_main.PostToWeb, false);
                        break;
                    case "downloadAppUpdate":
                        data = await AppUpdater.DownloadAsync(S(args, 0, ""), _main.PostToWeb);
                        break;
                    case "applyAppUpdate":
                        data = AppUpdater.ApplyStagedAndRestart(() => _main.WinClose());
                        break;
                    case "openAppReleasePage":
                        System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(AppUpdater.ReleasesPageUrl) { UseShellExecute = true });
                        data = new { ok = true };
                        break;
                    case "saveDmSettings":
                        {
                            int aP = I(args, 0, 60), oP = I(args, 1, 100), fS = I(args, 3, 100);
                            double sM = (args.ValueKind == JsonValueKind.Array && args.GetArrayLength() > 2 && args[2].ValueKind == JsonValueKind.Number) ? args[2].GetDouble() : 1.0;
                            data = AppServices.SaveDmSettings(aP, oP, sM, fS);
                            break;
                        }
                    case "getStorageInfo":
                        data = AppServices.GetStorageInfo();
                        break;
                    case "clearCache":
                        AppServices.ClearCache();
                        data = AppServices.GetStorageInfo();
                        break;
                    default:
                        throw new Exception("未知操作: " + action);
                }

                _main.PostToWeb(new { id = reqId, ok = true, data });
            }
            catch (OperationCanceledException)
            {
                // Superseded task (new search / new detail / left page / started playing): resolve cleanly without error UI.
                Storage.Log("Bridge task superseded/canceled: " + action);
                try { _main.PostToWeb(new { id = reqId, ok = true, data = new { canceled = true, ok = false, message = "" } }); } catch { }
            }
            catch (Exception ex)
            {
                Storage.Log("Bridge action " + action + " err: " + ex.Message);
                _main.PostToWeb(new { id = reqId, ok = false, error = ex.Message });
            }
        }

        // globalSearch 桥接：解析筛选源/增量补搜参数，并把流式进度按 (源|站|片) 去重后推给前端。
        private async Task<object> HandleGlobalSearchAsync(string reqId, JsonElement args, CancellationToken taskTok)
        {
            string q0 = S(args, 0);
            List<string> srcIdsG = null;
            if (args.ValueKind == JsonValueKind.Array && args.GetArrayLength() > 1 && args[1].ValueKind == JsonValueKind.Array)
            {
                srcIdsG = new List<string>();
                foreach (var el in args[1].EnumerateArray()) { var sv = el.ToString(); if (!string.IsNullOrEmpty(sv)) srcIdsG.Add(sv); }
            }
            List<string> onlyUnitsG = null;
            if (args.ValueKind == JsonValueKind.Array && args.GetArrayLength() > 3 && args[3].ValueKind == JsonValueKind.Array)
            {
                onlyUnitsG = new List<string>();
                foreach (var el in args[3].EnumerateArray()) { var sv = el.ToString(); if (!string.IsNullOrEmpty(sv)) onlyUnitsG.Add(sv); }
            }
            string ridG = reqId;
            bool isIncG = (args.ValueKind == JsonValueKind.Array && args.GetArrayLength() > 2 && args[2].ValueKind == JsonValueKind.True)
                || (onlyUnitsG != null && onlyUnitsG.Count > 0);
            CancellationToken tok = taskTok;
            // `onProgress` is invoked serially by GlobalSearchAsync under its pushLock
            var sent = new HashSet<string>(StringComparer.Ordinal);
            int lastFin = -1;
            var data = await AppServices.GlobalSearchAsync(q0, (items, fin, tot, doneFlag, failCount) =>
            {
                if (string.IsNullOrEmpty(ridG) || tok.IsCancellationRequested) return;
                var added = new List<UnifiedItem>();
                int totalFound = 0;
                lock (sent)
                {
                    if (items != null)
                    {
                        foreach (var it in items)
                        {
                            if (it == null || string.IsNullOrEmpty(it.VodId)) continue;
                            string k = (it.SourceId ?? "") + "|" + (it.SiteKey ?? "") + "|" + (it.VodId ?? "");
                            if (sent.Add(k)) added.Add(it);
                        }
                    }
                    totalFound = items != null ? items.Count : 0;
                    if (added.Count == 0 && !doneFlag && fin == lastFin) return;
                    lastFin = fin;
                }
                int sq = Interlocked.Increment(ref _searchPushSeq);
                try
                {
                    _main.PostToWeb(new { type = "searchProgress", reqId = ridG, q = q0, added = added, count = totalFound, finishedSites = fin, totalSites = tot, done = doneFlag, seq = sq, failedCount = failCount, inc = isIncG });
                }
                catch { }
            }, tok, srcIdsG, onlyUnitsG);
            return data;
        }

        // buildDetail 桥接：解析条目/预设列表，转发进度与增量快照，结束后立即提交本会话测速队列。
        private async Task<object> HandleBuildDetailAsync(string reqId, JsonElement args, CancellationToken taskTok)
        {
            UnifiedItem item = null;
            try
            {
                string arrJson = args[0].GetRawText();
                item = JsonSerializer.Deserialize<UnifiedItem>(arrJson, AppServices.Camel);
            }
            catch (Exception ex) { throw new Exception("详情参数解析失败：" + ex.Message); }
            string ps = S(args, 1), pSite = S(args, 2), pLine = S(args, 3);
            int pEp = I(args, 4, -1);
            double resSec = D(args, 5, 0);
            List<UnifiedItem> presetItems = null;
            if (args.ValueKind == JsonValueKind.Array && args.GetArrayLength() > 6 && args[6].ValueKind == JsonValueKind.Array)
            {
                try { presetItems = JsonSerializer.Deserialize<List<UnifiedItem>>(args[6].GetRawText(), AppServices.Camel); } catch { }
            }
            bool directProbe = B(args, 7, false);
            string rid = reqId;
            CancellationToken tok = taskTok;
            // sentIds only touched inside onPartial, which BuildDetailAsync invokes under session.SyncRoot -> strictly serialized.
            var sentIds = new HashSet<string>(StringComparer.Ordinal);
            var sess = await AppServices.BuildDetailAsync(item, ps, pSite, pLine, pEp, resSec, prog =>
            {
                if (!string.IsNullOrEmpty(rid) && !tok.IsCancellationRequested)
                    _main.PostToWeb(new { type = "progress", reqId = rid, text = prog });
            }, (ss, isDone) =>
            {
                if (string.IsNullOrEmpty(rid) || tok.IsCancellationRequested) return;
                try
                {
                    var delta = AppServices.BuildDeltaView(ss, sentIds, isDone);
                    _main.PostToWeb(new { type = "detailPartial", reqId = rid, done = isDone, data = delta });
                }
                catch (Exception pex)
                {
                    Storage.Log("detailPartial push err: " + pex.Message);
                }
            }, tok, presetItems, directProbe);
            try { AppServices.SubmitSessionLinesForProbe(sess.SessionId, sess.DefaultCandidateId); } catch { }
            var data = AppServices.BuildSessionView(sess);
            return data;
        }

    }
}
