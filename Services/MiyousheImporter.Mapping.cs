using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;

namespace SoulLink.Services
{
    // ── 2. 解析 + 3. 映射存储 + 4. 导入后自检 ────────────────────────────

    internal static partial class MiyousheImporter
    {
        /// <summary>`k1=v1; k2=v2` / 换行分隔 / 尾部 `; ` 都能吃下；值里允许 `=`。</summary>
        internal static List<KeyValuePair<string, string>> ParseCookiePairs(string text)
        {
            var list = new List<KeyValuePair<string, string>>();
            if (string.IsNullOrWhiteSpace(text)) return list;
            foreach (string part in text.Split(new[] { ';', '\n', '\r' }, StringSplitOptions.RemoveEmptyEntries))
            {
                string item = part.Trim();
                if (item.Length == 0) continue;
                int eq = item.IndexOf('=');
                if (eq <= 0) continue;
                string name = item.Substring(0, eq).Trim();
                string value = item.Substring(eq + 1).Trim().Trim('"');
                if (name.Length == 0 || value.Length == 0) continue;
                if (!list.Any(p => string.Equals(p.Key, name, StringComparison.OrdinalIgnoreCase)))
                    list.Add(new KeyValuePair<string, string>(name, value));
            }
            return list;
        }

        /// <summary>读 BetterGI config.json 的 otherConfig.miyousheConfig.cookie。</summary>
        internal static string ReadBetterGiCookie(string json, out string detail)
        {
            detail = "未找到该节点";
            if (string.IsNullOrWhiteSpace(json)) { detail = "文件为空"; return ""; }
            try
            {
                using var doc = JsonDocument.Parse(json);
                var root = doc.RootElement;
                if (!root.TryGetProperty("otherConfig", out var other)) { detail = "没有 otherConfig 节点"; return ""; }
                if (!other.TryGetProperty("miyousheConfig", out var mys)) { detail = "没有 otherConfig.miyousheConfig 节点"; return ""; }
                if (!mys.TryGetProperty("cookie", out var cookie)) { detail = "miyousheConfig 里没有 cookie 字段"; return ""; }
                string value = cookie.ValueKind == JsonValueKind.String ? cookie.GetString() ?? "" : "";
                detail = value.Length > 0 ? "存在且非空" : "字段存在但为空";
                return value.Trim();
            }
            catch (Exception) { detail = "JSON 格式无效"; return ""; }
        }

        internal static string SafeRead(string path)
        {
            try
            {
                using var input = File.OpenRead(path);
                long length = input.Length;
                if (length is <= 0 or > 4 * 1024 * 1024) return "";
                byte[] bytes = new byte[(int)length];
                input.ReadExactly(bytes);
                using var reader = new StreamReader(new MemoryStream(bytes), Encoding.UTF8);
                return reader.ReadToEnd();
            }
            catch { return ""; }
        }

        // ── 键名映射（旧 → 新）──────────────────────────────────────────

        /// <summary>
        /// 把一份 cookie 文本映射成 MiyousheCredential。
        /// **同时**写入 RawCookie（原文回放用）与 v2 名别名，确保 CookieHeader 不会残缺。
        /// </summary>
        internal static MiyousheCredential BuildCredential(Target target, string region = "cn")
        {
            var credential = new MiyousheCredential { Region = region };
            var all = ParseCookiePairs(target.CookieText);

            // 旧名 → 字段；同时接受 v2 旧数据（如果用户之前扫码存的）
            credential.LToken = FirstOf(all, "ltoken_v2", "ltoken");
            credential.LtUid = FirstOf(all, "ltuid_v2", "ltuid");
            credential.CookieToken = FirstOf(all, "cookie_token_v2", "cookie_token");
            credential.AccountId = FirstOf(all, "account_id_v2", "account_id", "ltuid_v2", "ltuid");
            credential.LtMid = FirstOf(all, "ltmid_v2", "mid");
            credential.AccountMid = FirstOf(all, "account_mid_v2");
            credential.Mid = FirstOf(all, "mid", "account_mid_v2", "ltmid_v2");
            credential.SToken = FirstOf(all, "stoken_v2", "stoken");
            credential.StUid = FirstOf(all, "stuid", "stuid_v2");
            credential.Aid = FirstOf(all, "aid");
            credential.DeviceId = FirstOf(all, "device_id");
            if (credential.DeviceId.Length == 0) credential.DeviceId = Guid.NewGuid().ToString("D");

            // ★ 原文回放：请求时优先用它，避免"v1 值挂 v2 名"导致服务端判无效。
            credential.RawCookie = Canonical(target.CookieText);
            credential.UpdatedAt = DateTimeOffset.Now;
            return credential;
        }

        /// <summary>把 cookie 规范成 `k=v; k=v`（去重、去空、保序）。</summary>
        internal static string Canonical(string cookieText)
        {
            var pairs = ParseCookiePairs(cookieText);
            if (pairs.Count == 0) return "";
            return string.Join("; ", pairs.Select(p => p.Key + "=" + p.Value));
        }

        internal static IReadOnlyList<string> DescribeFields(string cookieText)
        {
            var names = new List<string>();
            foreach (var pair in ParseCookiePairs(cookieText))
            {
                string key = pair.Key;
                string tag = key.ToLowerInvariant();
                if (tag is "ltoken" or "ltuid" or "cookie_token" or "account_id" or "mid")
                    names.Add(key + " (v1→已映射)");
                else if (tag.EndsWith("_v2", StringComparison.Ordinal))
                    names.Add(key + " (v2)");
                else
                    names.Add(key);
            }
            return names;
        }

        private static string FirstOf(List<KeyValuePair<string, string>> pairs, params string[] names)
        {
            foreach (string name in names)
                foreach (var pair in pairs)
                    if (string.Equals(pair.Key, name, StringComparison.OrdinalIgnoreCase) && pair.Value.Length > 0)
                        return pair.Value;
            return "";
        }
    }
}
