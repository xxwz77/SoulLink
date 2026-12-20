# 茶包小号启动器

可选桌面插件 `nexus-bgi-holder`，版本 `1.0.1`。需使用 SoulLink 7.7.0 或更高版本。插件默认不安装、不启用，本地构建不会上架。

本模块在 2026-12-17 适配了茶包接令代码，改由 SoulLink 核验并发起本机连接，使用桌面日志归档。茶包接令代码沿用 GNU GPL v3，许可证全文随程序集嵌入（`NexusBGI.LICENSE`）。[模块源码及构建说明](https://github.com/xxwz77/SoulLink/tree/main/Plugins/NexusBgiHolder)和下方标注的茶包源码共同对应此版本。

## 使用

1. 在「模块仓库 → BGI 功能拓展」安装并启用插件。点击卡片简介打开设置，或在左侧栏选择「茶包小号启动器」。
2. 每个 Windows 用户只能有一个接令端。若独立启动器仍在接令，先核对在途请求，退出独立启动器，再点「启动接令」。两端的配对和动作独立保存。
3. 填写地址、本机设备名称和房间生成的配对码。远程配对使用 HTTPS，回环 HTTP 仅供本机测试。选定房间和 SoulLink 已配置的本机子账号，填写游戏 UID 和动作名称，核对弹窗后保存。回到助手的小号管理页，将动作绑定到对应成员。
4. 房间只选择已登记的动作。宿主核对账号、Windows 身份和连接配置，已有活动登录时不重复连接。登录后由子用户自己的启动设置运行助手和 BGI。是否已在房间上线由助手确认。允许子助手自行注销还需在子助手本机授权，插件仅能请求宿主连接。
5. 切页后继续接令。停用插件会停止接令并保留已打开的桌面。切回独立版前先停用插件。热更新会等待正在处理的连接和设置操作结束。

账号、凭据、连接目标或重定向配置改变后，请刷新账号、重新选择并确认动作。结果待核对时不会自动重发。确认目标已退出且无在途连接后，选择「已核实退出，清除启动记录」。解除配对前先删除该房间的动作。若解除未获确认，房间会保持暂停，可重试或手动恢复。

## 本地构建与离线检查

使用 Windows 和 .NET 11 SDK。在仓库根目录运行以下 PowerShell 命令。先将环境变量 `NEXUS_BGI_SOURCE_ROOT` 指向[茶包源码 a0790de](https://github.com/kaedelcb/better-genshin-impact/tree/a0790de492d88dd71f7b60e5dad82c3120fd626e)的本地根目录。再将 `NEXUS_BGI_DEVICE_CONTRACTS` 指向该版本共享设备契约 `HostLaunchContracts.cs` 的完整路径。构建插件时仅链接 `Receiver.targets` 所列的三份启动器源码和共享设备契约。桌面主程序可单独构建。日志由 SoulLink 的 `ApplicationLog` 归档，插件不提供日志共享。

```powershell
dotnet build SoulLink.csproj -c Release -p:BuildReleaseTools=false
$hostDll = (Resolve-Path bin/Release/net11.0-windows/SoulLink.dll).Path
$inputs = @("-p:SoulLinkHostAssembly=$hostDll", "-p:NexusBgiSourceRoot=$env:NEXUS_BGI_SOURCE_ROOT", "-p:NexusBgiDeviceContracts=$env:NEXUS_BGI_DEVICE_CONTRACTS")
dotnet build Plugins/NexusBgiHolder/SoulLink.NexusBgiHolder.Plugin.csproj -c Release @inputs
dotnet run --project tools/nexus-bgi-holder-check -c Release @inputs
dotnet build tools/module-repository -c Release
```

离线检查使用内存传输和模拟连接回调，覆盖房间与 UID 校验、暂停和恢复、授权撤回、忙碌保护及重启防重，不连接真实房间或 Windows 会话。

## 审核与打包

默认暂存目录为 `Plugins/NexusBgiHolder/obj/Release/net11.0-windows/module`，也可以用 `NexusBgiHolderModuleStage` 指定空目录。目录只含 `plugin.dll`。签名工具会拒绝包含目录联接的路径。工作树使用联接时，请使用 `git rev-parse --show-toplevel` 返回的实际根目录拼接暂存路径。`*.unsigned.zip` 仅供本地检查。

维护者使用模块工具的 `pack-nexus-bgi-holder <暂存目录> <输出ZIP> <作者私钥>` 生成作者签名候选和审核信息。私钥与输出包均放在暂存目录之外。仓库仍须分别签署发布信息、展示信息和作者绑定。候选包不能直接安装。分发前核对组合授权，保留茶包源码的 GPL v3 声明并提供与二进制匹配的对应源码及构建说明。
