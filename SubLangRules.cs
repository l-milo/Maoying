using System;
using System.Collections.Generic;
using System.Linq;

namespace PlayerShell
{
    // Subtitle language filter for the player popup:
    // only Simplified Chinese and English tracks are shown/paired; Traditional Chinese and other
    // languages are hidden from the popup and never auto-picked as a bilingual pair.
    internal static class SubLangRules
    {
        public static bool IsMachineTranslated(string lang, string label, string title)
        {
            string lb = (label ?? "").ToLowerInvariant();
            string ti = (title ?? "").ToLowerInvariant();
            return lb.Contains("机翻中文") || ti.Contains("机翻中文");
        }

        public static bool IsTraditionalChinese(string lang, string label, string title)
        {
            string lg = (lang ?? "").Trim().ToLowerInvariant();
            string lb = (label ?? "").ToLowerInvariant();
            string ti = (title ?? "").ToLowerInvariant();
            if (lg.Contains("hant") || lg == "zh-tw" || lg == "zh-hk" || lg == "zh-mo" || lg.StartsWith("zh-hant") || lg.StartsWith("zh-tw") || lg.StartsWith("zh-hk") || lg.StartsWith("zh-mo")) return true;
            foreach (var s in new[] { lb, ti })
            {
                if (string.IsNullOrEmpty(s)) continue;
                if (s.Contains("繁体") || s.Contains("繁體") || s.Contains("正体") || s.Contains("正體") || s.Contains("hant") || s.Contains("traditional") || s.Contains("[cht]") || s.Contains("cht_")) return true;
            }
            return false;
        }

        public static bool IsSimplifiedChinese(string lang, string label, string title)
        {
            string lg = (lang ?? "").Trim().ToLowerInvariant();
            string lb = (label ?? "").ToLowerInvariant();
            string ti = (title ?? "").ToLowerInvariant();
            if (IsTraditionalChinese(lang, label, title)) return false;
            if (IsMachineTranslated(lang, label, title)) return true;
            if (lg == "zh" || lg.StartsWith("zh-") || lg.StartsWith("zh_") || lg == "chi" || lg.StartsWith("chi-") || lg == "zho" || lg == "cmn" || lg.StartsWith("cmn-")) return true;
            foreach (var s in new[] { lb, ti })
            {
                if (string.IsNullOrEmpty(s)) continue;
                if (s.Contains("简体") || s.Contains("简中") || s.Contains("中文") || s.Contains("中字") || s.Contains("chinese") || s.Contains("[zh") || s.Contains("[chi") || s.Contains("zhcn")) return true;
            }
            return false;
        }

        public static bool IsEnglish(string lang, string label, string title)
        {
            string lg = (lang ?? "").Trim().ToLowerInvariant();
            string lb = (label ?? "").ToLowerInvariant();
            string ti = (title ?? "").ToLowerInvariant();
            if (IsMachineTranslated(lang, label, title)) return false;
            if (lg == "en" || lg.StartsWith("en-") || lg.StartsWith("en_") || lg == "eng" || lg.StartsWith("eng-")) return true;
            foreach (var s in new[] { lb, ti })
            {
                if (string.IsNullOrEmpty(s)) continue;
                if (s.Contains("english") || s.Contains("英文") || s.Contains("[en]") || s.Contains("[eng]")) return true;
            }
            return false;
        }

        // Lower = preferred order: 0 explicit Simplified Chinese, 1 generic Chinese (zh), 2 MT Chinese, 3 English, 99 unsupported.
        public static int Priority(string lang, string label, string title)
        {
            string lg = (lang ?? "").Trim().ToLowerInvariant();
            string lb = (label ?? "").ToLowerInvariant();
            string ti = (title ?? "").ToLowerInvariant();
            if (IsMachineTranslated(lang, label, title)) return 2;
            if (IsSimplifiedChinese(lang, label, title))
            {
                if (lg.Contains("hans") || lg.Contains("zh-cn") || lg.Contains("zh_sg") || lb.Contains("简体") || ti.Contains("简体") || lb.Contains("简中") || ti.Contains("简中")) return 0;
                return 1;
            }
            if (IsEnglish(lang, label, title)) return 3;
            return 99;
        }

        public static bool IsSupported(string lang, string label, string title) => Priority(lang, label, title) < 99;

        // Returns list sorted into simplified-Chinese buckets then English, filtered to supported tracks only.
        // Generic helper so MpvPlayerForm can pass SubTrackInfo items via selector lambdas.
        public static List<T> FilterAndSort<T>(IEnumerable<T> items, Func<T, string> langOf, Func<T, string> labelOf, Func<T, string> titleOf)
        {
            if (items == null) return new List<T>();
            return items.Where(x => x != null && IsSupported(langOf(x), labelOf(x), titleOf(x)))
                .OrderBy(x => Priority(langOf(x), labelOf(x), titleOf(x)))
                .ToList();
        }

        // r34 pure subtitle position math (baseline font=44; vertical metrics scale linearly with fontSize).
        // zhTop=true -> Chinese at TOP, English at BOTTOM (one top, one bottom).
        // zhTop=false -> Both at BOTTOM: English upper line, Chinese lower line (or swapped if tracks swapped).
        public static void ComputeSubLayout(
            bool bilingual, bool zhTop, bool mainIsZh,
            int mainLines, int secLines,
            double fontSize, double topOffsetPct, double botAnchorPct,
            out double mainPos, out double secPos)
        {
            fontSize = Math.Max(18.0, Math.Min(48.0, fontSize));
            topOffsetPct = Math.Max(1.0, Math.Min(35.0, topOffsetPct));
            botAnchorPct = Math.Max(55.0, Math.Min(99.0, botAnchorPct));
            double k = fontSize / 44.0;
            double lineAdv = 6.1 * k;
            double glyphH = 2.6 * k;
            double botOff = 5.0 * k;
            double gap = 3.0 * k;
            if (mainLines < 1) mainLines = 1; if (mainLines > 8) mainLines = 8;
            if (secLines < 1) secLines = 1; if (secLines > 8) secLines = 8;

            if (!bilingual)
            {
                mainPos = ClampNum(botAnchorPct, 2, 99);
                secPos = ClampNum(botAnchorPct, 2, 99);
                return;
            }

            if (zhTop)
            {
                int zhLines = mainIsZh ? mainLines : secLines;
                double zhAnchor = topOffsetPct + botOff + (zhLines - 1) * lineAdv + glyphH;
                double enAnchor = botAnchorPct;
                double minEnAnchor = zhAnchor + botOff + glyphH + gap;
                if (enAnchor < minEnAnchor) enAnchor = Math.Min(99.0, minEnAnchor);
                if (mainIsZh) { mainPos = zhAnchor; secPos = enAnchor; }
                else { mainPos = enAnchor; secPos = zhAnchor; }
            }
            else
            {
                if (!mainIsZh)
                {
                    secPos = botAnchorPct;
                    mainPos = secPos - (secLines - 1) * lineAdv - glyphH - gap;
                    double minMain = 1.0 + botOff + (mainLines - 1) * lineAdv + glyphH;
                    if (mainPos < minMain) mainPos = minMain;
                }
                else
                {
                    mainPos = botAnchorPct;
                    secPos = mainPos - (mainLines - 1) * lineAdv - glyphH - gap;
                    double minSec = 1.0 + botOff + (secLines - 1) * lineAdv + glyphH;
                    if (secPos < minSec) secPos = minSec;
                }
            }
            mainPos = ClampNum(mainPos, 2, 99);
            secPos = ClampNum(secPos, 2, 99);
        }

        private static double ClampNum(double v, double lo, double hi) => v < lo ? lo : (v > hi ? hi : v);
    }
}
