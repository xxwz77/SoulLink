using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Windows;
using System.Windows.Threading;
using System.Xml;
using System.Xml.Linq;
using Windows.UI.Notifications;
using ToastXml = Windows.Data.Xml.Dom.XmlDocument;

namespace SoulLink.Plugins.Notifications;

internal static class ChannelProvider
{
    internal const int MaxFlowScreenshotBytes = 0;
    public static string Id => "notify-windows";
    public static string Name => "Windows 通知";
    public static ChannelField[] Fields => [];

    public static Task SendAsync(ChannelContext c, string title, string body, CancellationToken ct)
    {
        if (c.IsFlowNotification)
        {
            try { XmlConvert.VerifyXmlChars(title); XmlConvert.VerifyXmlChars(body); }
            catch (XmlException) { throw new InvalidOperationException("通知包含 Windows 无法显示的字符，未发送。"); }
        }
        var dispatcher = Application.Current?.Dispatcher
            ?? throw new InvalidOperationException("Windows 通知需要在 SoulLink 桌面会话内运行。");
        return dispatcher.InvokeAsync(() => ShowToast(title, body, ct), DispatcherPriority.Background, ct).Task;
    }

    private static void ShowToast(string title, string body, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var executable = Environment.ProcessPath ?? throw new InvalidOperationException("无法找到 SoulLink 程序。");
        var appId = ToastShortcut.Ensure(executable);
        var notifier = ToastNotificationManager.CreateToastNotifier(appId);
        if (notifier.Setting != NotificationSetting.Enabled)
            throw new InvalidOperationException("请在 Windows 通知设置中启用 SoulLink 通知。");

        var content = new ToastXml();
        content.LoadXml(BuildXml(title, body));
        var toast = new ToastNotification(content)
        {
            Group = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(title)).AsSpan(0, 8)),
            ExpirationTime = DateTimeOffset.Now.AddHours(12)
        };
        ct.ThrowIfCancellationRequested();
        notifier.Show(toast);
    }

    internal static string BuildXml(string title, string body)
    {
        static string Text(string value) => string.Concat(value.EnumerateRunes()
            .Where(rune => rune.Value is 9 or 10 or 13 or (>= 32 and <= 0xD7FF) or (>= 0xE000 and <= 0xFFFD) or >= 0x10000)
            .Select(rune => rune.ToString()));

        return new XElement("toast",
            new XElement("visual", new XElement("binding",
                new XAttribute("template", "ToastGeneric"),
                new XElement("text", Text(title)),
                new XElement("text", Text(body))))).ToString(SaveOptions.DisableFormatting);
    }
}
