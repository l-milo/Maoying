using System;
using System.Diagnostics;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace PlayerShell
{
    /// <summary>
    /// Applies verified, reversible patches to the WORKING COPY of cat index.js only.
    /// Never touches the packaged runtime\cat-host\index.js.
    /// Every anchor must occur exactly once; patched file must pass `node --check` before atomic swap.
    /// Any failure restores the pristine bundle to index.js so Node runs unmodified upstream code.
    /// </summary>
    public static class CatBundlePatcher
    {
        private const string SidecarName = "cat_patch_state.json";

        private static string Md5OfFile(string file)
        {
            using var md5 = MD5.Create();
            using var fs = File.OpenRead(file);
            return Convert.ToHexString(md5.ComputeHash(fs)).ToLowerInvariant();
        }

        public static string PatchText(string s)
        {

            // 1) Do NOT wipe Lxt on /detail; bounded FIFO eviction above 80k keys (uses side counter, zero scan below threshold)
            s = ReplaceOne(s,
                "Lxt={};try{if(!globalThis.__TmnMatchWarm",
                "if(typeof Lxt!==\"object\"||!Lxt)Lxt={};" +
                "if((globalThis.__psLxtSz||0)>80000){try{let __psK=Object.keys(Lxt),__psN=20000;" +
                "for(let __psI=0;__psI<__psN&&__psI<__psK.length;__psI++)delete Lxt[__psK[__psI]];" +
                "globalThis.__psLxtSz=Math.max(0,Object.keys(Lxt).length)}catch{}}" +
                "try{if(!globalThis.__TmnMatchWarm");

            // 2) Split episode id by FIRST '$' only (matches C# string.Join("$", parts.Skip(1)))
            s = ReplaceOne(s,
                "let[Q,de]=a.split(\"$\");",
                "let __psD=a.indexOf(\"$\");if(__psD<0)return;let Q=a.slice(0,__psD),de=a.slice(__psD+1);");

            // 3) Write Lxt under spider-base-path|flag_id (no cross-site clobber), merge into existing map
            s = ReplaceOne(s,
                "Lxt[`${Le}_${de}`]={name:$e,originalName:ue,episodeNumber:Pe,tv:j?1:0,epName:String(Q||\"\"),total:Ne}",
                "let __psLxtK=String(n.url||\"\").replace(/\\/(detail|play)(\\?.*)?$/,\"\")+\"|\"+Le+\"_\"+de;" +
                "Lxt[__psLxtK]||(globalThis.__psLxtSz=(globalThis.__psLxtSz||0)+1);" +
                "Lxt[__psLxtK]={name:$e,originalName:ue,episodeNumber:Pe,tv:j?1:0,epName:String(Q||\"\"),total:Ne};" +
                "(globalThis.__TmnPerfStats&&(globalThis.__TmnPerfStats.lxtSet++))");

            // 4) Read Lxt at /play by spider-base-path|flag_id (fallback legacy key for compatibility)
            s = ReplaceOne(s,
                "let ne=n.body||{},R=`${ne.flag||\"\"}_${ne.id||\"\"}`,I=Lxt[R]||{},ue=gBr(C);",
                "let ne=n.body||{},R=`${ne.flag||\"\"}_${ne.id||\"\"}`," +
                "I=Lxt[String(n.url||\"\").replace(/\\/(detail|play)(\\?.*)?$/,\"\")+\"|\"+R]||Lxt[R]||{},ue=gBr(C);" +
                "if(I&&(I.episodeNumber!==undefined||I.name!==undefined)){(globalThis.__TmnPerfStats&&(globalThis.__TmnPerfStats.lxtHit++))}");

            // 5) Tmn_Pick single-flight: concurrent callers with same normalized key share ONE in-flight Promise.
            //    Exact same upstream request logic and result; zero change to Tmn_R output semantics.
            s = ReplaceOne(s,
                "async function Tmn_Pick(q){let key=Tmn_Lc(q);if(!key)return null;if(Tmn_Cache.has(key))return Tmn_Cache.get(key);if(Date.now()<Tmn_DeadUntil)return null;",
                "var Tmn_Inflight=new Map;" +
                "async function Tmn_Pick(q){(globalThis.__TmnPerfStats&&(globalThis.__TmnPerfStats.tmnCalls++));" +
                "let key=Tmn_Lc(q);if(!key)return null;" +
                "if(Tmn_Cache.has(key)){(globalThis.__TmnPerfStats&&(globalThis.__TmnPerfStats.tmnCacheHit++));return Tmn_Cache.get(key)}" +
                "if(Date.now()<Tmn_DeadUntil)return null;" +
                "let __psPend=Tmn_Inflight.get(key);" +
                "if(__psPend){(globalThis.__TmnPerfStats&&(globalThis.__TmnPerfStats.tmnJoined++));return __psPend}" +
                "let __psInTmn=(async()=>{");

            s = ReplaceOne(s,
                "Tmn_Cache.set(key,res);if(Tmn_Cache.size>300)Tmn_Cache.delete(Tmn_Cache.keys().next().value);return res}",
                "Tmn_Cache.set(key,res);if(Tmn_Cache.size>800){let __psR=Math.floor(Tmn_Cache.size*0.25);" +
                "for(let __psMk of Tmn_Cache.keys()){if(__psR--<=0)break;Tmn_Cache.delete(__psMk)}}" +
                "return res})();Tmn_Inflight.set(key,__psInTmn);" +
                "(globalThis.__TmnPerfStats&&(globalThis.__TmnPerfStats.tmnNetRuns++));" +
                "try{return await __psInTmn}finally{if(Tmn_Inflight.get(key)===__psInTmn)Tmn_Inflight.delete(key)}}");

            return s;
        }

        private static string ReplaceOne(string src, string oldStr, string newStr)
        {
            int cnt = 0, pos = 0;
            while (true)
            {
                int idx = src.IndexOf(oldStr, pos, StringComparison.Ordinal);
                if (idx < 0) break;
                cnt++; pos = idx + oldStr.Length;
                if (cnt > 1) break;
            }
            if (cnt != 1) throw new Exception($"补丁锚点计数异常({cnt}): {oldStr.Substring(0, Math.Min(60, oldStr.Length))}");
            return src.Replace(oldStr, newStr);
        }

        public static async Task<(bool ok, string message)> EnsurePatchedAsync(string nodeExe, string srcBundle, string dstIndex, string workDir)
        {
            string sidecarPath = Path.Combine(workDir, SidecarName);
            string tmpJs = Path.Combine(workDir, "index.ps_patch_tmp.js");
            try
            {
                string srcMd5 = Md5OfFile(srcBundle);
                string curDstMd5 = File.Exists(dstIndex) ? Md5OfFile(dstIndex) : "";

                // Fast path: sidecar matches both pristine source and existing patched dst -> nothing to do
                if (File.Exists(sidecarPath) && curDstMd5.Length > 0)
                {
                    try
                    {
                        using var sd = JsonDocument.Parse(File.ReadAllText(sidecarPath));
                        string sm = sd.RootElement.TryGetProperty("srcMd5", out var p1) && p1.ValueKind == JsonValueKind.String ? p1.GetString() : null;
                        string dm = sd.RootElement.TryGetProperty("dstMd5", out var p2) && p2.ValueKind == JsonValueKind.String ? p2.GetString() : null;
                        if (sm == srcMd5 && dm == curDstMd5)
                            return (true, "复用已校验补丁工作副本");
                    }
                    catch { }
                }

                string raw = await File.ReadAllTextAsync(srcBundle, Encoding.UTF8).ConfigureAwait(false);
                string patched = PatchText(raw);

                if (File.Exists(tmpJs)) { try { File.Delete(tmpJs); } catch { } }
                await File.WriteAllTextAsync(tmpJs, patched, new UTF8Encoding(false)).ConfigureAwait(false);

                // Syntax gate: node --check must exit 0 within 20s
                var psi = new ProcessStartInfo
                {
                    FileName = nodeExe,
                    Arguments = "--check \"" + tmpJs + "\"",
                    WorkingDirectory = workDir,
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    StandardOutputEncoding = Encoding.UTF8,
                    StandardErrorEncoding = Encoding.UTF8
                };
                using (var p = Process.Start(psi))
                {
                    if (p == null) throw new Exception("无法启动 node --check");
                    Task<string> errTask = p.StandardError.ReadToEndAsync();
                    Task<string> outTask = p.StandardOutput.ReadToEndAsync();
                    using var cts = new CancellationTokenSource(20000);
                    try
                    {
                        await p.WaitForExitAsync(cts.Token).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException)
                    {
                        try { p.Kill(true); } catch { }
                        throw new Exception("node --check 校验超时");
                    }
                    string err = await errTask.ConfigureAwait(false);
                    await outTask.ConfigureAwait(false);
                    if (p.ExitCode != 0)
                        throw new Exception("node --check 失败: " + (err.Length > 300 ? err.Substring(0, 300) : err));
                }

                string dstMd5 = Md5OfFile(tmpJs);
                File.Move(tmpJs, dstIndex, true);
                string sideJson = JsonSerializer.Serialize(new { srcMd5 = srcMd5, dstMd5 = dstMd5, at = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss") });
                string sdTmp = sidecarPath + ".tmp";
                await File.WriteAllTextAsync(sdTmp, sideJson, new UTF8Encoding(false)).ConfigureAwait(false);
                File.Move(sdTmp, sidecarPath, true);
                return (true, "已自动打补丁并通过 node --check");
            }
            catch (Exception ex)
            {
                try { if (File.Exists(tmpJs)) File.Delete(tmpJs); } catch { }
                // Restore pristine working copy so Node runs 100% unmodified upstream code
                try { File.Copy(srcBundle, dstIndex, true); } catch { }
                try { if (File.Exists(sidecarPath)) File.Delete(sidecarPath); } catch { }
                return (false, ex.Message);
            }
        }

        public static async Task EnsureUnpatchedCopyAsync(string srcBundle, string dstIndex)
        {
            string srcMd5 = Md5OfFile(srcBundle);
            if (File.Exists(dstIndex) && Md5OfFile(dstIndex) == srcMd5) return;
            string tmp = dstIndex + ".orig.tmp";
            File.Copy(srcBundle, tmp, true);
            File.Move(tmp, dstIndex, true);
            await Task.CompletedTask;
        }
    }
}
