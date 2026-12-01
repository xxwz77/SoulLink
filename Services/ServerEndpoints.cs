using System;

namespace SoulLink.Services
{
    /// <summary>
    /// 从用户设置读取 SoulLink 互联与路线更新使用的地址。
    /// </summary>
    public static class ServerEndpoints
    {
        /// <summary>归一化基地址：去首尾空白、去末尾 '/'。空串原样返回。</summary>
        public static string NormalizeBase(string? value)
        {
            string v = (value ?? "").Trim();
            while (v.EndsWith("/") && v.Length > 0)
                v = v.Substring(0, v.Length - 1);
            return v;
        }

        /// <summary>当前生效的服务器基地址（未配置 = 空串）。</summary>
        public static string Base
        {
            get
            {
                try { return NormalizeBase(App.Config?.Settings?.ServerBaseUrl); }
                catch { return ""; }
            }
        }

        /// <summary>是否已配置服务器地址。</summary>
        public static bool IsConfigured => Base.Length > 0;

        // ── 联机大厅：直接用 Base，路径前缀 /api/… ──

        /// <summary>从 SoulLink 中转服务器读取路线清单。</summary>
        public static string RouteManifest => RemoteLink.UpdateEndpoint is { } endpoint
            ? new Uri(endpoint, "/pathing/update.txt").AbsoluteUri : "";
    }
}
