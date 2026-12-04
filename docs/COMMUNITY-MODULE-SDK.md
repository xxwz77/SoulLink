# SoulLink 社区模块 SDK 1.2

在桌面端打开「模块仓库 → SoulLink 拓展 → 第三方模块开发」，按需下载并打开资料目录。也可以自行解压 `SoulLink-Module-SDK-1.2.0.zip`。开发需要 .NET 11 SDK。资料包含本地 NuGet 包、项目模板、可运行示例和打包校验工具，可以离线完成下列步骤。英文指南见 `README.en.md`。

## 创建并试运行

在 SDK 解压目录打开 PowerShell，执行以下命令。

```powershell
$sdk = (Get-Location).Path
$feed = Join-Path $sdk 'packages'
$work = Join-Path ([Environment]::GetFolderPath('MyDocuments')) 'SoulLinkModules'
$project = Join-Path $work 'Acme.TaskStatus'
New-Item -ItemType Directory -Path $work -Force | Out-Null

dotnet new install (Join-Path $feed 'SoulLink.ModuleTemplates.1.2.0.nupkg')
dotnet new soullink-module --name Acme.TaskStatus --moduleId acme-task-status --moduleAuthor 'Acme' --output $project
Set-Location $project
dotnet restore --source $feed -p:NuGetAudit=false
dotnet run -c Release --no-restore
```

默认项目会先显示完成次数为 0，再接收一个模拟的任务完成事件。第二次显示完成次数为 1，最近任务为「模拟任务」，结果为「成功」。`Program.cs` 负责模拟事件和打印状态，模块逻辑写在 `StatusExampleModule.cs` 中。

若要直接验证自带示例，将它复制到可写目录，然后使用同一个本地源还原并运行。

```powershell
$sample = Join-Path $work 'StatusExample'
Copy-Item -LiteralPath (Join-Path $sdk 'samples/StatusExample') -Destination $sample -Recurse
Set-Location $sample
dotnet restore --source $feed -p:NuGetAudit=false
dotnet run -c Release --no-restore
```

在 `module.json` 中填写模块名称、说明和分类，再按需要修改回调。修改后重新运行 `dotnet run -c Release --no-restore`。`Acme.TaskStatus` 和 `acme-task-status` 是示例名称与 ID，创建自己的模块时换成独立的名称和 ID。

## 模块清单和公开接口

`module.json` 使用 UTF-8，位于模块 ZIP 根目录。模板生成的程序集和入口类型与清单一致。调整程序集名、命名空间或入口类型时，同步更新清单和示例测试入口。

| 字段 | 内容 |
| --- | --- |
| `id` | 模块的永久标识。以小写 ASCII 字母开头，后续使用小写 ASCII 字母、数字或短横线，最多 64 个字符。 |
| `version` | 三段数字版本，例如 `1.0.0`。更新包使用更高的版本。 |
| `name`、`description` | 模块仓库的展示名称和说明，分别最多 64 和 240 个字符。 |
| `category` | `soullink`、`official-data`、`bgi` 或 `communications`。 |
| `sdkVersion` | 数字 `1`。 |
| `entryAssembly` | ZIP 内入口 DLL 的相对路径。子目录之间使用 `/`。 |
| `entryType` | 实现 `IDesktopModule` 的公开类型全名。类型须提供公开的无参构造函数。 |
| `capabilities` | 按需填写 `ui.status`、`events.taskCompleted`。 |
| `uiPlacement` | 可选。指定启用后入口所在的 `slot` 和整数 `order`，要求桌面版 5.5.1 或更高。 |
| `experimental` | SDK v1 社区模块使用 `false`。 |

`InitializeAsync` 接收模块 ID 和版本。声明 `ui.status` 后，`GetStatusPageAsync` 返回标题及最多 32 行标签和文本值，由桌面端绘制。声明 `events.taskCompleted` 后，`OnTaskCompletedAsync` 接收用户选择共享的账号的实时任务完成事件，包含运行 ID、任务名称、结果和完成时间。用 `StopAsync` 释放资源并结束后台工作。

桌面端在 Windows AppContainer 中运行社区模块。用本地模拟样例验证回调和状态输出，审核通过后在桌面端验证实际的模块权限和启停。公共接口包提供 `net11.0` 和 `net8.0` 程序集，已有 .NET 8 模块可以继续使用 SDK v1 接口。

## 选择桌面入口

随包示例在概览的「常用模块」区域显示入口。

```json
"uiPlacement": { "slot": "overview.actions", "order": 20 }
```

| `slot` | 入口位置 |
| --- | --- |
| `sidebar.before-overview` | 侧栏的「概览」之前 |
| `sidebar.before-remote` | 侧栏的「远程控制」之前 |
| `sidebar.before-update` | 侧栏的「更新」之前 |
| `sidebar.before-command` | 侧栏的「命令行」之前 |
| `overview.actions` | 概览的「常用模块」 |
| `bgi-update.actions` | BetterGI 更新页的操作区域 |
| `settings.actions` | 设置页的操作区域 |
| `repository` | 模块仓库中该模块自己的页面 |

省略 `uiPlacement` 时，入口默认显示在「命令行」之前。省略 `order` 时按 `0` 处理。同一位置按 `order` 升序排列，相同值按模块 ID 排列。用户可以调整本地排序，并将常用模块固定在概览。模块始终可在模块仓库管理。

### 仓库卡片的点击行为

在 `description` 中说明用户能用这个模块做什么，并用 `uiPlacement` 声明实际入口。带设置的模块在可用时显示「点击打开设置」，通讯渠道须直达本渠道的配置。集成在其他页面的功能显示「点击查看详情」，详情给出启用后的页面、标签和用途。未下载或已停用时仍可查看详情。请用鼠标和 Tab、Enter 分别验收卡片和独立的管理按钮。

## 作者签名与打包

在模块项目根目录用 UTF-8 编写 `CHANGELOG.md`，大小上限为 64 KiB。每个版本用 `## v1.1.0` 这样的标题，下面用列表写该模块的改动，新版本放在前面。打包时将文件与 `module.json` 一起放在 ZIP 根目录并签名。支持模块日志的桌面版会在该模块的详情中显示所选版本及更早的记录。

试运行成功后，在模块项目目录执行以下命令。`$sdk` 是解压目录的绝对路径。

```powershell
Set-Location $project
$tool = Join-Path $sdk 'tools/SoulLink.ModuleRepository.dll'
$keyDirectory = Join-Path $env:LOCALAPPDATA 'SoulLinkAuthorKeys'
New-Item -ItemType Directory -Path $keyDirectory -Force | Out-Null
$authorKey = Join-Path $keyDirectory 'acme.pem'
$authorPublicKey = Join-Path $keyDirectory 'acme.spki'
if (!(Test-Path -LiteralPath $authorKey)) { dotnet $tool author-key $authorKey $authorPublicKey }
$package = Join-Path (Split-Path -Parent $project) 'acme-task-status-1.0.0.zip'
dotnet $tool pack './bin/Release/net11.0' $package $authorKey
dotnet $tool inspect $package
```

`module.json` 的 `author` 是面向用户显示的作者名。升级旧项目时先填写自己的作者名并重新构建。将 PEM 私钥和备份保存在个人权限目录，保留同一把密钥签署后续版本。提交审核时提供模块 ZIP、源码和公钥指纹。PEM 私钥留在本机。

作者工具为清单和每个文件名、大小及 SHA-256 签名。`inspect` 验证作者签名，显示公钥指纹和整包 SHA-256。工具会跳过由运行器提供的 `SoulLink.ModuleSdk.dll`。归档最多 32 MiB，解压后最多 64 MiB，最多 256 个条目。更新前增加清单中的版本号，并使用新的输出文件名。

## 审核与安装

维护者核对公开指纹与作者身份，再用仓库密钥签署作者、公钥指纹和对应包的绑定。通过审核的模块可上架，也可以生成用于离线安装的 `.soullink-module` 文件。带作者签名的新包需要 SoulLink 5.5.4 或更高版本。

收到签名文件后，在支持该功能的 Windows 桌面版打开「模块仓库」，点击「从文件导入」并选择文件。应用验证签名、文件和版本，随后尝试启用首次安装的模块。启动失败时保留已安装版本，可在模块仓库再次启用。更新沿用模块原来的启用状态。

## 试验热更新和回退

1. 把已审核的示例 `1.0.0` 导入桌面端。在概览的「常用模块」中打开它并查看状态页。
2. 在同一个模块项目里保留 `id`，将清单中的 `version` 改为 `1.1.0`，并将 `uiPlacement.slot` 改为 `settings.actions`。执行 `dotnet run -c Release --no-restore`，再将新的构建目录打包为 `acme-task-status-1.1.0.zip`，提交审核。
3. 导入新版签名文件。SoulLink 会验证新版能否启动，然后把入口移动到设置页。切换期间保留旧版本。若新版启动失败，旧模块继续运行。
4. 在模块仓库对应卡片点击「回退到 1.0.0」。成功后，示例恢复旧版本，入口回到概览页。更新和回退可以使用本地签名包，无需重新启动 SoulLink。
