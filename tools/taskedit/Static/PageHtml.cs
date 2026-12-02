using System;
using System.Text;

namespace SoulLink.TaskEdit
{
    // 任务编辑页 HTML 外壳（按 §3.1 账号 + 分页编辑布局）。
    internal static partial class TaskEditStatic
    {
        internal static string Page(string? cloudDevice = null)
        {
            string devicePath = cloudDevice == null ? "" : "/api/remote/browser/devices/" + Uri.EscapeDataString(cloudDevice);
            string assetPath = cloudDevice == null ? "/taskedit/static/" : devicePath + "/tasks/static/";
            var sb = new StringBuilder(4096);
            sb.Append("<!DOCTYPE html><html lang=\"zh-CN\"");
            if (cloudDevice != null)
                sb.Append(" data-soullink-device=\"").Append(Uri.EscapeDataString(cloudDevice)).Append('"');
            sb.Append("><head><meta charset=\"utf-8\">");
            sb.Append("<meta name=\"viewport\" content=\"width=device-width,initial-scale=1,viewport-fit=cover\">");
            sb.Append("<title>SoulLink · 任务编辑</title>");
            sb.Append(Services.WebFavicon.Link);
            sb.Append("<script>").Append(ThemeBootstrap).Append("</script>");
            foreach (string css in Stylesheets)
                sb.Append("<link rel=\"stylesheet\" href=\"").Append(assetPath).Append(css).Append(AssetVersion).Append("\">");
            sb.Append("</head><body>");

            /* ── 顶栏 ── */
            sb.Append("<header class=\"top\">");
            sb.Append("<div class=\"editor-brand\"><span class=\"brand-mark\" aria-hidden=\"true\">S</span><span class=\"brand\">SoulLink</span>");
            if (cloudDevice != null)
                sb.Append("<a class=\"btn editor-overview\" href=\"").Append(devicePath).Append("/workspace/\">总览</a>");
            sb.Append("</div>");
            sb.Append("<nav class=\"tabs\" aria-label=\"任务编辑页面\">");
            sb.Append("<button class=\"tab on\" data-tab=\"dragon\" disabled>一条龙</button><button class=\"tab\" data-tab=\"group\" disabled>配置组</button>");
            sb.Append("<button class=\"tab\" data-tab=\"pick\" disabled>拾取名单</button>");
            sb.Append("</nav>");
            sb.Append("<div class=\"top-tools\"><button type=\"button\" class=\"btn account-choice\" id=\"accountLabel\" aria-haspopup=\"true\"></button><select id=\"accountSelect\" aria-label=\"选择账号\" hidden></select>");
            sb.Append("<button type=\"button\" class=\"btn icon-btn\" id=\"themeBtn\" aria-label=\"切换明暗主题\">🌙</button>");
            sb.Append("<button type=\"button\" class=\"btn icon-btn\" id=\"reloadBtn\" aria-label=\"重新加载\" title=\"重新加载\">↻</button></div>");
            sb.Append("</header>");

            /* ── 主体 ── */
            sb.Append("<div class=\"main\">");
            if (cloudDevice != null)
                sb.Append("<p id=\"cloudPermission\" role=\"status\" hidden></p>");
            sb.Append("<div class=\"canvas\" id=\"canvas\">");
            sb.Append("<div class=\"canvas-empty\">加载中…</div>");
            sb.Append("</div>");
            sb.Append("</div>");

            sb.Append("<footer class=\"editor-footer\"><span class=\"ver\" id=\"verBar\"></span><div class=\"editor-footer-actions\">");
            sb.Append("<button type=\"button\" class=\"btn\" id=\"saveBtn\" disabled>保存</button>");
            sb.Append("<button type=\"button\" class=\"btn pri\" id=\"dRun\" hidden>保存并执行</button></div></footer>");

            /* ── 能力集告警条（默认隐藏，由 app.js 按渠道填充）── */
            sb.Append("<div id=\"capBanner\" style=\"display:none;position:fixed;bottom:14px;right:14px;");
            sb.Append("max-width:420px;z-index:8000\"></div>");

            /* ── 右键菜单 / 弹窗 / toast ── */
            sb.Append("<div class=\"menu-backdrop\" id=\"menuBackdrop\" hidden></div>");
            sb.Append("<div class=\"menu\" id=\"ctxMenu\" role=\"menu\" aria-label=\"操作菜单\"></div>");
            sb.Append("<div class=\"mask\" id=\"modalMask\"><div class=\"modal\" id=\"modalBox\">");
            sb.Append("<div class=\"mh\" id=\"modalTitle\"></div>");
            sb.Append("<div class=\"mb\" id=\"modalBody\"></div>");
            sb.Append("<div class=\"mf\"><button class=\"btn\" id=\"modalCancel\">取消</button>");
            sb.Append("<button class=\"btn pri\" id=\"modalOk\">确定</button></div>");
            sb.Append("</div></div>");
            sb.Append("<div class=\"toast\" id=\"toast\"></div>");

            /* ── 脚本（顺序敏感：core 最先，app 最后）── */
            foreach (string js in Scripts)
                sb.Append("<script src=\"").Append(assetPath).Append(js).Append(AssetVersion).Append("\"></script>");

            sb.Append("</body></html>");
            return sb.ToString();
        }

        private const string ThemeBootstrap = """
(() => {
  const root = document.documentElement;
  if (window.frameElement?.id === 'taskEditorFrame') {
    root.dataset.embedded = '';
    root.dataset.theme = parent.document.documentElement.dataset.theme || 'dark';
    return;
  }
  let saved;
  try { saved = localStorage.getItem('soullink-theme'); } catch {}
  root.dataset.theme = saved === 'dark' || saved === 'light' ? saved :
    (matchMedia('(prefers-color-scheme: light)').matches ? 'light' : 'dark');
})();
""";
    }
}
