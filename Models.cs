using System;
using System.Collections.Generic;

namespace PlayerShell
{
    public static class BuiltinSourceIds
    {
        public const string PureMumao = "src_pure_builtin_mumao";
    }

    public class SourceConfig
    {
        public string Id { get; set; } = "";
        public string Kind { get; set; } = "cat"; // cat | json | emby
        public string Name { get; set; } = "";
        public string Url { get; set; } = "";
        public string Host { get; set; } = "";    // emby server url
        public string User { get; set; } = "";
        [System.Text.Json.Serialization.JsonIgnore]
        public string Pw { get; set; } = "";
        public string PwEnc { get; set; } = "";
        // Legacy settings.json had plaintext under "Pw": read on upgrade, NEVER write plaintext back.
        [System.Text.Json.Serialization.JsonPropertyName("Pw")]
        [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
        public string LegacyPwJson { get { return null; } set { if (!string.IsNullOrEmpty(value)) Pw = value; } }
        [System.Text.Json.Serialization.JsonIgnore]
        public string LastEncPlainPw { get; set; } = null;
        // r52: Emby access token is a login credential like the password -> DPAPI at rest (TokenEnc), plaintext only in memory.
        [System.Text.Json.Serialization.JsonIgnore]
        public string AccessToken { get; set; } = "";
        public string TokenEnc { get; set; } = "";
        // Legacy settings.json had the token in plaintext under "AccessToken": read on upgrade, NEVER write plaintext back.
        [System.Text.Json.Serialization.JsonPropertyName("AccessToken")]
        [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
        public string LegacyTokenJson { get { return null; } set { if (!string.IsNullOrEmpty(value)) AccessToken = value; } }
        [System.Text.Json.Serialization.JsonIgnore]
        public string LastEncPlainToken { get; set; } = null;
        public string EmbyUserId { get; set; } = "";
        public string ServerName { get; set; } = "";
        public bool On { get; set; } = true;
        public List<string> EnabledSites { get; set; } = null; // null = auto default
        public bool AllowInsecureCert { get; set; } = false; // Emby self-signed cert opt-in (public hosts rejected by default)
    }

    public class AppSettings
    {
        public string Theme { get; set; } = "light";
        public List<SourceConfig> Sources { get; set; } = new List<SourceConfig>();
        public bool AutoSkip { get; set; } = true;
        public bool AutoNext { get; set; } = true;
        public bool PreloadNext { get; set; } = false;
        public int DefaultSkipIn { get; set; } = 90;
        public int DefaultSkipOut { get; set; } = 120;
        public int Volume { get; set; } = 80;
        public bool ThumbPreview { get; set; } = true;
        // 双语字幕排布：true = 上面中文（画面顶部）、下面英文（画面底部）；false = 中英都在下面（英上中下）
        public bool SubZhTop { get; set; } = false;
        // r34: 字幕大小与位置滑条（自动记忆）。SubFontSize 18~48 默认30；SubTopOffsetPct 顶块距顶百分比 1~35 默认4；SubBotAnchorPct 底部锚点 55~99 默认97（越大越贴底）。
        public double SubFontSize { get; set; } = 30.0;
        public double SubTopOffsetPct { get; set; } = 4.0;
        public double SubBotAnchorPct { get; set; } = 97.0;
        public bool BlockLoginNetdisk { get; set; } = true;
        public List<string> SearchHistory { get; set; } = new List<string>();
        // r52: default ON for new installs (existing settings.json keeps whatever it already says). Only trims when the cover cache is over its soft cap.
        public bool CoverCacheAutoLimit { get; set; } = true;
        public bool ExitClearWebCache { get; set; } = false;
        public bool DanmakuOn { get; set; } = true;
        public int DmAreaPct { get; set; } = 60;
        public int DmOpacityPct { get; set; } = 100;
        public double DmSpeedMul { get; set; } = 1.0;
        public int DmFontScalePct { get; set; } = 100;
        public string VideoRatio { get; set; } = "orig";
        // Hidden rollback switch (no settings UI): set "CatPerfPatch": false in settings.json to revert to serial _dmGate mode
        public bool CatPerfPatch { get; set; } = true;
        // 猫源快速启动（默认开）：本地已有完整猫源包时先用本地包起服务，远程 md5 挪后台比对
        public bool CatFastStart { get; set; } = true;
        // 自动检查软件更新（默认关）：开启后每次开软件后台查一次 GitHub 新版本，只提示不自动下载
        public bool AutoCheckUpdate { get; set; } = false;
    }

    public class FavItem
    {
        public string Key { get; set; } = "";
        public string Title { get; set; } = "";
        public string Pic { get; set; } = "";
        public string Sub { get; set; } = "";
        public string Kind { get; set; } = "movie";
        public string Backdrop { get; set; } = "";
        public string Actor { get; set; } = "";
        public string Desc { get; set; } = "";
        public string SourceId { get; set; } = "";
        public string SiteKey { get; set; } = "";
        public string SiteName { get; set; } = "";
        public string VodId { get; set; } = "";
        public long AddedAt { get; set; }
    }

    public class HistoryItem
    {
        public string Key { get; set; } = "";
        public string Title { get; set; } = "";
        public string Pic { get; set; } = "";
        public string Kind { get; set; } = "movie";
        public string SourceId { get; set; } = "";
        public string SiteKey { get; set; } = "";   // internal site key (nodejs_muou)
        public string SiteName { get; set; } = "";  // clean display name (木偶)
        public string LineFlag { get; set; } = "";
        public int EpIndex { get; set; } = 0;       // 0-based index in line's episode list
        public string EpLabel { get; set; } = "第1集";
        public double Sec { get; set; }
        public double Dur { get; set; }
        public string VodId { get; set; } = "";
        public string At { get; set; } = "";
    }

    public class SkipRecord
    {
        public double IntroSec { get; set; } = 0;      // absolute second: end of intro
        public double OutroStartSec { get; set; } = 0; // absolute second: start of outro
    }

    public class RawEp
    {
        public string Name { get; set; } = "";
        public string PlayId { get; set; } = ""; // cat: segment after $, Emby: mediaSourceId or itemId
        public string Number { get; set; } = ""; // display number/title short
    }

    public class RawLine
    {
        public string Flag { get; set; } = ""; // /play flag or line name
        public string Name { get; set; } = "";
        public bool IsFree { get; set; }       // name contains 免登
        public List<RawEp> Eps { get; set; } = new List<RawEp>();
    }

    public class VodDetail
    {
        public string VodId { get; set; } = "";
        public string Name { get; set; } = "";
        public string Pic { get; set; } = "";
        public string Remarks { get; set; } = "";
        public string Intro { get; set; } = "";
        public string Actor { get; set; } = "";
        public string Year { get; set; } = "";
        public List<RawLine> Lines { get; set; } = new List<RawLine>();
        public bool HasFreeLines { get { return Lines.Exists(l => l.IsFree && l.Eps.Count > 0); } }
    }

    public class UnifiedItem
    {
        public string Key { get; set; } = "";
        public string Title { get; set; } = "";
        public string Name { get; set; } = "";
        public string Poster { get; set; } = "";   // proxied cover url
        public string Pic { get; set; } = "";      // alias
        public string Backdrop { get; set; } = ""; // proxied wide image
        public string Sub { get; set; } = "";
        public string Badge { get; set; } = "";
        public string Rem { get; set; } = "";
        public string Year { get; set; } = "";
        public string Rate { get; set; } = "";
        public string Kind { get; set; } = "movie"; // movie | series
        public int TotalEp { get; set; } = 1;
        public string Actor { get; set; } = "";
        public string Desc { get; set; } = "";
        public string SourceId { get; set; } = "";
        public string SiteKey { get; set; } = "";
        public string SiteName { get; set; } = "";
        public string SiteGroup { get; set; } = "netfree"; // netfree | ol
        public string VodId { get; set; } = "";
        public string Cat { get; set; } = "";
        public bool FuzzyMatch { get; set; } = false;
        public double FuzzyScore { get; set; } = 0;
    }

    public class ResolvedPlay
    {
        public string Url { get; set; } = "";
        public Dictionary<string, string> Headers { get; set; } = new Dictionary<string, string>();
        public List<SubTitleItem> Subtitles { get; set; } = new List<SubTitleItem>();
        public string EpName { get; set; } = "";
        public bool ParseFlag { get; set; } = false;
        public string DanmakuUrl { get; set; } = "";
        // r40: Emby lines carry the real file resolution/bitrate from MediaStreams — no stream probing needed.
        public int RealWidth { get; set; }
        public int RealHeight { get; set; }
        public double RealBitrateMbps { get; set; }
    }


    public class PlayInfo
    {
        public bool Ok { get; set; } = true;
        public string Url { get; set; } = "";
        public Dictionary<string, string> Headers { get; set; } = new Dictionary<string, string>();
        public List<SubTitleItem> Subtitles { get; set; } = new List<SubTitleItem>();
        public int EpIndex { get; set; } = 0;
        public int EpCount { get; set; } = 1;
        public string EpLabel { get; set; } = "正片";
        public string LineFlag { get; set; } = "";
        public string LineUid { get; set; } = "";
        public string LineName { get; set; } = "";
        public string CandId { get; set; } = "";
        public string RecordKey { get; set; } = "";
        public string Title { get; set; } = "";
        public string Pic { get; set; } = "";
        public string Kind { get; set; } = "movie";
        public bool IsMovie { get; set; } = false;
        public string SourceId { get; set; } = "";
        public string SiteKey { get; set; } = "";
        public string SiteName { get; set; } = "";
        public string VodId { get; set; } = "";
        public double SkipIntroSec { get; set; } = 0;
        public double SkipOutroSec { get; set; } = 0;
        public bool AutoSkip { get; set; } = true;
        public int DefaultSkipIn { get; set; } = 90;
        public int DefaultSkipOut { get; set; } = 120;
        public bool ThumbPreview { get; set; } = true;
        public int Volume { get; set; } = 80;
        public double StartSec { get; set; } = 0;
        public string DanmakuUrl { get; set; } = "";
    }

    public class SubTitleItem
    {
        public string Name { get; set; } = "";
        public string Url { get; set; } = "";
    }
}
