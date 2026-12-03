using System.Windows.Controls;

namespace SoulLink.Plugins.Notifications;

internal static class ChannelSetupGuide
{
    internal static Border Create()
    {
        (string Heading, string Body)[] setup = ChannelProvider.Id switch
        {
            "notify-bark" =>
            [
                ("获取设备密钥", "在 Bark App 中查看设备的推送地址。把服务地址和设备密钥分别填入，使用默认 Bark 服务时只需填设备密钥。"),
                ("多台设备", "多个设备密钥用逗号、分号或空格分开。通知分组、铃声和重要级别在可选设置中调整。"),
            ],
            "notify-dingtalk" =>
            [
                ("添加群机器人", "在要接收通知的钉钉群添加自定义机器人，选择加签作为安全设置。"),
                ("复制凭据", "完整复制 Webhook 地址和加签密钥，分别填入左侧。"),
            ],
            "notify-discord-bot" =>
            [
                ("准备机器人", "在 Discord 开发者门户获取机器人 Token，并将机器人添加到目标服务器。确认机器人在目标频道有发送消息的权限。"),
                ("选择目标", "填好 Token 后点击「选择 Discord 推送目标」，也可以在 Discord 开发者模式下复制频道或用户 ID。私信还取决于对方的隐私设置。"),
            ],
            "notify-discord-webhook" =>
            [
                ("创建频道 Webhook", "在 Discord 的目标频道配置 Webhook，并复制完整地址。通知会发到创建 Webhook 时所选的频道。"),
                ("自定义显示", "可选设置中的名称和头像只影响这条通知的显示。"),
            ],
            "notify-email" =>
            [
                ("获取 SMTP 设置", "在发件邮箱的帮助页查找 SMTP 主机名、端口和加密方式。有些服务要求先开启 SMTP 并生成授权码。"),
                ("填写邮箱和凭据", "填写发件人和收件人。需要认证的邮箱还要填写 SMTP 用户名与授权码。端口和加密方式应与邮箱服务的配置对应。"),
            ],
            "notify-feishu" =>
            [
                ("添加自定义机器人", "在目标飞书群添加自定义机器人，复制 Webhook 地址。若配置了关键词，通知内容需要符合该条件。"),
                ("发送截图", "文字通知只需要 Webhook。要上传截图，可在可选设置填写具有图片上传权限的飞书应用凭据。"),
            ],
            "notify-gotify" =>
            [
                ("新建应用", "在 Gotify 中创建一个应用，复制该应用的 Token。"),
                ("填写服务地址", "填写 Gotify 服务根地址，保留部署时使用的路径前缀。应用 Token 填在独立字段里。"),
            ],
            "notify-meow" =>
            [
                ("确认推送昵称", "在 MeoW 客户端里查看接收通知的昵称，将该昵称填入左侧。"),
                ("自定义标题", "需要固定标题时填写可选标题，否则使用 SoulLink 传入的通知标题。"),
            ],
            "notify-onebot" =>
            [
                ("开启 OneBot HTTP API", "填写已运行的 OneBot 实现的 HTTP 地址。配置了访问 Token 时，把同一 Token 填入左侧。"),
                ("选择接收方", "填写私聊 QQ 号、QQ群号或两者。机器人需要能向所填的会话发送消息。"),
            ],
            "notify-serverchan" =>
            [
                ("获取 SendKey", "在 Server酱控制台复制当前账号的 SendKey，填入左侧。"),
                ("确认推送渠道", "实际接收位置由 Server酱控制台中启用的渠道决定。"),
            ],
            "notify-telegram" =>
            [
                ("准备机器人", "从 Telegram BotFather 获取机器人 Token。私聊先对机器人发送 /start，群或频道需把机器人添加进去并允许发消息。"),
                ("填写目标", "使用聊天 ID 或公开频道的 @频道名。只有需要自定义 Bot API 或代理时，才展开可选设置。"),
            ],
            "notify-webhook" =>
            [
                ("提供接收地址", "填写能接收 SoulLink 通知请求的 Webhook URL。使用机器人专用接口时，客户端和接收端的数据格式需要一致。"),
                ("检查接收端", "需要路由时填写 send_to。测试后在接收端核对请求内容以及该目标是否生效。"),
            ],
            "notify-websocket" =>
            [
                ("提供接收地址", "准备允许 SoulLink 连接的 WebSocket 通知接收端，填写 ws:// 或 wss:// 地址。"),
                ("核对消息", "测试后查看接收端是否收到了通知消息，或检查接收服务记录的连接错误。"),
            ],
            "notify-wechat-clawbot" =>
            [
                ("扫码绑定", "点击「扫码绑定微信」，用接收通知的微信扫描界面二维码并确认。扫码成功后会保存本次绑定。"),
                ("接收测试", "使用已绑定的微信核对测试通知。绑定失效时可再次扫码。"),
            ],
            "notify-windows" =>
            [
                ("检查 Windows 通知", "此渠道使用当前 Windows 会话的通知中心。打开 Windows 通知权限，并检查勿扰模式是否隐藏了提示。"),
                ("确认接收位置", "点击「发送测试通知」后，在当前会话的通知中心查看。"),
            ],
            "notify-work-weixin" =>
            [
                ("添加群机器人", "在目标企业微信群添加群机器人，把完整 Webhook 地址复制到左侧。"),
                ("确认目标群", "地址与创建机器人的群关联。更换目标群时，使用新群机器人的地址。"),
            ],
            "notify-xxtui" =>
            [
                ("获取 API Key", "在 xxtui 控制台复制 API Key，并确认服务端已启用需要的接收渠道。"),
                ("选择渠道", "按控制台中的渠道标识填写，多个渠道用逗号分隔。默认值 WX_MP 对应微信渠道。"),
            ],
            _ => [("填写配置", "从服务端取得连接信息和凭据，填入左侧的对应字段。")],
        };
        string test = ChannelProvider.Id switch
        {
            "notify-windows" => "测试发出后可在当前会话查看。",
            "notify-wechat-clawbot" => "绑定成功后点击「发送测试通知」。",
            _ => "完成配置后点击「发送测试通知」，确认目标收到了，再保存配置。",
        };
        return ModuleSettingsColumns.CreateGuide("设置指引", [
            .. setup, ("测试和使用", test + " 在「消息订阅」选择需要推送的事件后生效。"),
        ]);
    }
}
