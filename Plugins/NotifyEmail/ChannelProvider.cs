using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.Loader;
using MailKit.Net.Smtp;
using MailKit.Security;
using MimeKit;

namespace SoulLink.Plugins.Notifications;

internal static class ChannelProvider
{
    internal const int MaxFlowScreenshotBytes = 8 * 1024 * 1024;
    public static string Id => "notify-email";
    public static string Name => "邮件";
    public static ChannelField[] Fields =>
    [
        new("host", "SMTP 主机名"),
        new("port", "SMTP 端口", Default: "465"),
        new("security", "连接加密（自动 / SSL / STARTTLS / 无）", Default: "自动"),
        new("username", "SMTP 用户名", Required: false),
        new("password", "SMTP 密码或授权码", Secret: true, Required: false),
        new("from", "发件人地址"),
        new("fromName", "发件人名称", Default: "SoulLink", Required: false),
        new("to", "收件人地址")
    ];

    public static async Task SendAsync(ChannelContext c, string title, string body, CancellationToken ct)
    {
        var host = c.Get("host").Trim();
        if (Uri.CheckHostName(host) == UriHostNameType.Unknown)
            throw new InvalidOperationException("SMTP 主机名无效。");
        if (!int.TryParse(c.Get("port"), out var port) || port is < 1 or > 65535)
            throw new InvalidOperationException("SMTP 端口须为 1 到 65535 的整数。");
        ct.ThrowIfCancellationRequested();

        var context = AssemblyLoadContext.GetLoadContext(typeof(ChannelProvider).Assembly)!;
        context.Resolving += ResolveSmtpDependency;
        try
        {
            await SendEmailAsync(c, host, port, title, body, ct);
        }
        finally
        {
            context.Resolving -= ResolveSmtpDependency;
        }
    }

    private static Assembly? ResolveSmtpDependency(AssemblyLoadContext context, AssemblyName name)
    {
        if (name.Name is not ("MailKit" or "MimeKit.Core"))
            return null;
        using var stream = typeof(ChannelProvider).Assembly.GetManifestResourceStream($"{name.Name}.dll");
        return stream == null ? null : context.LoadFromStream(stream);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static async Task SendEmailAsync(ChannelContext c, string host, int port, string title, string body,
        CancellationToken ct)
    {
        var security = c.Get("security").Trim().ToUpperInvariant() switch
        {
            "SSL" => SecureSocketOptions.SslOnConnect,
            "STARTTLS" => SecureSocketOptions.StartTls,
            "无" => SecureSocketOptions.None,
            "" or "自动" or "AUTO" => AutomaticSecurity(host, port),
            _ => throw new InvalidOperationException("SMTP 加密方式须为自动、SSL、STARTTLS 或无。")
        };
        if (!MailboxAddress.TryParse(c.Get("from").Trim(), out var from))
            throw new InvalidOperationException("发件人地址无效。");
        if (!MailboxAddress.TryParse(c.Get("to").Trim(), out var to))
            throw new InvalidOperationException("收件人地址无效。");
        var user = c.Get("username").Trim();
        var password = c.Get("password");
        if (user.Length != 0 && password.Length == 0)
            throw new InvalidOperationException("请填写 SMTP 密码或授权码。");

        using var message = new MimeMessage { Subject = title };
        var fromName = c.Get("fromName").Trim();
        message.From.Add(fromName.Length == 0 ? from : new MailboxAddress(fromName, from.Address));
        message.To.Add(to);
        var mailBody = new BodyBuilder { TextBody = body };
        if (c.Image is { Length: > 0 } image)
        {
            mailBody.Attachments.Add(ChannelContext.ScreenshotFileName(image), image,
                new ContentType("image", ChannelContext.IsJpeg(image) ? "jpeg" : "png"));
        }
        message.Body = mailBody.ToMessageBody();

        using var smtp = new SmtpClient();
        try
        {
            await smtp.ConnectAsync(host, port, security, ct);
            if (user.Length != 0)
                await smtp.AuthenticateAsync(user, password, ct);
            var result = await smtp.SendAsync(FormatOptions.Default, new SmtpSendRequest(message), ct);
            if (result.AcceptedRecipients.Count == 0)
                throw new InvalidOperationException("SMTP 未接受收件人地址。");
            await smtp.DisconnectAsync(true, ct);
        }
        catch (SslHandshakeException)
        {
            throw new InvalidOperationException("SMTP TLS 握手失败，请核对端口、加密方式和证书。");
        }
        catch (AuthenticationException)
        {
            throw new InvalidOperationException("SMTP 认证失败，请核对用户名和授权码。");
        }
        catch (SmtpCommandException error)
        {
            throw new InvalidOperationException($"SMTP 返回状态码 {(int)error.StatusCode}。");
        }
    }

    private static SecureSocketOptions AutomaticSecurity(string host, int port)
    {
        if (port == 465)
            return SecureSocketOptions.SslOnConnect;
        if (port == 587)
        {
            var domain = host.TrimEnd('.');
            if (new[] { "163.com", "126.com", "yeah.net" }.Any(provider =>
                    domain.Equals(provider, StringComparison.OrdinalIgnoreCase) ||
                    domain.EndsWith("." + provider, StringComparison.OrdinalIgnoreCase)))
                return SecureSocketOptions.SslOnConnect;
            return SecureSocketOptions.StartTls;
        }
        return port == 25 ? SecureSocketOptions.None : SecureSocketOptions.Auto;
    }
}
