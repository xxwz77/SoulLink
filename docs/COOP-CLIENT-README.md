# SoulLink 联机狗粮独立客户端 1.0.0

适用于 Windows 10 及以上的 x64 系统。打开 `SoulLink.CoopClient.exe` 即可使用。每个挂机会话运行自己的独立客户端，保持 Windows 登录和客户端运行。

## 首次打开

1. 在「联机服务器地址」填写 SoulLink 主程序「设置 → 网络设置 → SoulLink 互联服务器地址」里的地址。
2. 在「SoulLink 中转服务器 HTTPS 地址」填写用于登录的中转地址。
3. 输入 SoulLink 账号和密码。客户端会核验联机狗粮使用权限并下载经签名验证的模块。之后启动会自动恢复登录并重新核验权限。
4. 登录后，在窗口顶部「BetterGI 路径」旁点击「选择 BetterGI.exe」，选择当前 Windows 会话中实际使用的程序。
5. 在「角色与配置组」绑定当前会话的角色，选择 BetterGI 里现有的配置组。发车沿用已安装的原版联机狗粮脚本，按所选配置组更新匹配字段。

## 挂机和排程

- 在「状态与联机控制」手动上线、下线或发车。在「日志」查看指令接收、配置准备、错峰等待和 BetterGI 启动结果。
- 在「狗粮排程」保存当前角色的排程。大号、小号的排程由独立客户端执行。
- 「发车前关闭原神」按 Windows 会话单独保存，默认关闭。开启后，当前会话发车时会确认原神退出，再启动 BetterGI。
- 小号启用「发车结束并释放席位后继续上线」后，按排程规则复排。房主中断或占位超时后，服务端释放仍在该车的小号席位。
- 登录后开启顶部的「启动时最小化到托盘」，下次启动会在通知区域后台运行。双击托盘图标打开窗口。通过托盘菜单「退出」结束程序。

## 命令上线、下线

在独立客户端已经运行、登录并完成角色绑定的同一个 Windows 会话里执行。PowerShell 可以用 `Start-Process -Wait -PassThru` 等待并读取返回值。

```powershell
(Start-Process .\SoulLink.CoopClient.exe -ArgumentList '--online' -Wait -PassThru).ExitCode
(Start-Process .\SoulLink.CoopClient.exe -ArgumentList '--offline' -Wait -PassThru).ExitCode
```

退出码 `0` 表示成功，`1` 表示操作失败、服务端暂未确认或客户端尚未就绪，`2` 表示参数无效。用 `--help` 查看命令帮助。

## 下载与更新

在 SoulLink 主程序的「模块仓库 → SoulLink 拓展」下载独立客户端 EXE。独立客户端里的「更新狗粮模块」用于检查并安装已发布的兼容模块。更换独立客户端 EXE 时，先退出当前实例，再用新 EXE 启动。配置和加密登录会话保存在当前 Windows 用户的 `%LOCALAPPDATA%\SoulLink.CoopClient`。
