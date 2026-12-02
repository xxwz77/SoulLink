using System;
using System.Collections.Generic;
using System.IO;

namespace SoulLink.Services
{
    /// <summary>单条导入结果。**只含字段名与掩码 uid，永不含 cookie 原文**。</summary>
    public sealed record MiyousheImportItem(
        string Account, bool Ok, string SourceKind, string SourceFile,
        IReadOnlyList<string> FoundFields, string MaskedUid, string Message,
        string SelfCheck, IReadOnlyList<string> Probed);

    /// <summary>一次导入的结果汇总。</summary>
    public sealed record MiyousheImportOutcome(
        bool Ok, string Path, string SourceKind, int OkCount, int FailedCount,
        IReadOnlyList<MiyousheImportItem> Items, string Detail, IReadOnlyList<string> Probed);

    // ── 1. 路径识别 ─────────────────────────────────────────────────────

    /// <summary>
    /// 从本地 BetterGI 配置导入米游社凭据。
    ///
    ///   · 支持 BetterGI 根目录、User 目录或配置 JSON 文件。
    ///   · 凭据从 `otherConfig.miyousheConfig.cookie` 读取。
    ///   · path 留空或 `@bound` = 用该账号已绑定的 BetterGI 路径（BgiPathResolver）
    ///
    /// ── 关键：旧键名 → 新键名 双向兼容 ─────────────────────────────────
    ///   真实来源里的 cookie 是**旧键名**（ltoken/ltuid/cookie_token/account_id/mid），
    ///   而 MiyousheCatalog 的 cn 区域期望 v2 键名。若把 v1 值挂在 v2 名下，服务端判为无效。
    ///   所以这里同时做两件事：① 映射进结构化字段（状态展示/掩码/角色查询）；
    ///   ② 把**原始 cookie 原文**存进 MiyousheCredential.RawCookie，发请求时原样回放。
    ///
    /// ── 安全 ───────────────────────────────────────────────────────────
    ///   本类不写日志、不在异常消息里拼 cookie；返回值只给字段名与掩码。
    /// </summary>
    internal static partial class MiyousheImporter
    {
        internal const string KindBetterGi = "bettergi";

        internal sealed record Target(string FilePath, string CookieText);

        /// <summary>
        /// 识别 BetterGI 配置并返回该次探测的详情。
        /// </summary>
        private static (Target? Source, List<string> Probed, string Detail) Resolve(
            string inputPath, string account)
        {
            var probed = new List<string>();
            string input = (inputPath ?? "").Trim().Trim('"');
            if (input.Length == 0 || string.Equals(input, "@bound", StringComparison.OrdinalIgnoreCase))
            {
                string bound = "";
                try { bound = BgiPathResolver.GetBoundPath(account); } catch { }
                if (bound.Length == 0)
                {
                    probed.Add("账号「" + account + "」没有已绑定的 BetterGI 路径");
                    return (null, probed, "未指定路径，且该账号没有已绑定的 BetterGI 路径");
                }
                if (BgiPathResolver.HasSharedBoundDirectory(account, bound))
                    return (null, probed, "多个账号共用该 BetterGI 目录，请为所选账号绑定独立目录");
                input = string.Equals(Path.GetExtension(bound), ".exe", StringComparison.OrdinalIgnoreCase)
                    ? Path.GetDirectoryName(bound) ?? bound : bound;
                probed.Add("使用已绑定路径：" + bound);
            }

            if (!IsLocalPath(input))
                return (null, probed, "请选择本机 BetterGI 目录或配置 JSON 的绝对路径");
            if (File.Exists(input)) return ResolveFile(input, probed);
            if (!Directory.Exists(input))
            {
                probed.Add("路径不存在：" + input);
                return (null, probed, "路径不存在（既不是文件也不是目录）");
            }
            string config = Path.Combine(input, "User", "config.json");
            bool hasRootConfig = File.Exists(config);
            probed.Add("User/config.json：" + (hasRootConfig ? "存在" : "不存在"));
            if (!hasRootConfig)
            {
                config = Path.Combine(input, "config.json");
                if (!File.Exists(config)) return (null, probed, "该目录没有 BetterGI 配置文件");
                probed.Add("config.json：存在（同级）");
            }
            return ResolveFile(config, probed);
        }

        private static bool IsLocalPath(string path)
        {
            if (!Path.IsPathFullyQualified(path) || path.StartsWith(@"\\", StringComparison.Ordinal)) return false;
            string? root = Path.GetPathRoot(path);
            try { return root != null && new DriveInfo(root).DriveType is DriveType.Fixed or DriveType.Removable or DriveType.Ram; }
            catch (Exception error) when (error is ArgumentException or IOException or UnauthorizedAccessException) { return false; }
        }

        private static (Target?, List<string>, string) ResolveFile(string input, List<string> probed)
        {
            string name = Path.GetFileName(input);
            if (!string.Equals(Path.GetExtension(name), ".json", StringComparison.OrdinalIgnoreCase))
            {
                probed.Add(name + "：需要 BetterGI 配置 JSON 文件");
                return (null, probed, "请选择 BetterGI 目录或配置 JSON 文件");
            }
            string cookie = ReadBetterGiCookie(SafeRead(input), out string detail);
            probed.Add(name + "：" + detail);
            return cookie.Length == 0
                ? (null, probed, "无法从 BetterGI 配置读取米游社凭据（" + detail + "）")
                : (new Target(input, cookie), probed, "识别为 BetterGI 配置");
        }
    }
}
