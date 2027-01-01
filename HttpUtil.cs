using System;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace PlayerShell
{
    public static class HttpUtil
    {
        public static readonly HttpClient Shared = Create(false);
        public static readonly HttpClient Insecure = Create(true);

        private static HttpClient Create(bool skipCert)
        {
            var handler = new HttpClientHandler
            {
                AutomaticDecompression = DecompressionMethods.All,
                AllowAutoRedirect = true,
                MaxConnectionsPerServer = 32
            };
            if (skipCert)
            {
                handler.ServerCertificateCustomValidationCallback = HttpClientHandler.DangerousAcceptAnyServerCertificateValidator;
            }
            var c = new HttpClient(handler, true)
            {
                Timeout = TimeSpan.FromSeconds(25)
            };
            c.DefaultRequestHeaders.TryAddWithoutValidation("User-Agent", "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/126.0.0.0 Safari/537.36");
            return c;
        }

        private static readonly System.Text.RegularExpressions.Regex CleanBracketRe =
            new System.Text.RegularExpressions.Regex(@"[\(（【\[].*?[\)）】\]]", System.Text.RegularExpressions.RegexOptions.Compiled);
        private static readonly System.Text.RegularExpressions.Regex CleanSeasonRe =
            new System.Text.RegularExpressions.Regex(@"(第[一二三四五六七八九十百\d]+季|Season\s*\d+|Part\s*\d+)$", System.Text.RegularExpressions.RegexOptions.Compiled | System.Text.RegularExpressions.RegexOptions.IgnoreCase);
        private static readonly System.Text.RegularExpressions.Regex CleanSpaceRe =
            new System.Text.RegularExpressions.Regex(@"\s+", System.Text.RegularExpressions.RegexOptions.Compiled);

        public static string CleanTitleForSearch(string title)
        {
            if (string.IsNullOrWhiteSpace(title)) return "";
            string s = title.Trim();
            s = CleanBracketRe.Replace(s, " ");
            s = CleanSeasonRe.Replace(s, "").Trim();
            s = CleanSpaceRe.Replace(s, " ").Trim();
            return s;
        }
    }

    public static class JsonExt
    {
        public static string Str(System.Text.Json.JsonElement el, string prop)
        {
            try
            {
                if (el.ValueKind == System.Text.Json.JsonValueKind.Object && el.TryGetProperty(prop, out var v))
                {
                    if (v.ValueKind == System.Text.Json.JsonValueKind.String) return v.GetString() ?? "";
                    if (v.ValueKind == System.Text.Json.JsonValueKind.Null || v.ValueKind == System.Text.Json.JsonValueKind.Undefined) return "";
                    return v.GetRawText().Trim('"');
                }
            }
            catch { }
            return "";
        }

        public static int Int(System.Text.Json.JsonElement el, string prop, int def = 0)
        {
            try
            {
                if (el.ValueKind == System.Text.Json.JsonValueKind.Object && el.TryGetProperty(prop, out var v))
                {
                    if (v.ValueKind == System.Text.Json.JsonValueKind.Number && v.TryGetInt32(out int n)) return n;
                    if (int.TryParse(v.ToString(), out int m)) return m;
                }
            }
            catch { }
            return def;
        }
    }
}
