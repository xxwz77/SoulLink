# SoulLink 社区模块 SDK v1

使用 .NET 11 SDK 开发社区模块。桌面端和独立的 Windows AppContainer 模块运行器均使用 .NET 11。已审核的模块可从桌面模块仓库安装和启用。公共接口包同时提供 `net11.0` 和 `net8.0` 程序集，已有 .NET 8 模块可以继续使用 SDK v1 接口。

## 离线创建和运行

从 SoulLink 源码根目录运行以下 PowerShell 命令。示例和新建项目使用 `global.json` 选用本机安装的 .NET 11 SDK。以下命令生成供本地开发使用的 `net11.0` SDK 包。

```powershell
$repo = (Get-Location).Path
$work = Join-Path $env:TEMP ("soullink-module-" + [Guid]::NewGuid().ToString("N"))
$feed = Join-Path $work "feed"
$emptyFeed = Join-Path $work "empty-feed"
$moduleProject = Join-Path $work "Acme.TaskStatus"
New-Item -ItemType Directory -Path $emptyFeed | Out-Null

Push-Location ModuleSdk/Samples/StatusExample
try {
    dotnet pack ../../SoulLink.ModuleSdk/SoulLink.ModuleSdk.csproj -c Release -o $feed --artifacts-path "$work/sdk-build" -p:TargetFrameworks=net11.0 -p:RestoreSources=$emptyFeed -p:NuGetAudit=false
    dotnet pack ../../Templates/SoulLink.ModuleTemplates.csproj -c Release -o $feed --artifacts-path "$work/template-build" -p:RestoreSources=$emptyFeed -p:NuGetAudit=false
    dotnet new install "$feed/SoulLink.ModuleTemplates.1.0.0.nupkg"
    dotnet new soullink-module --name Acme.TaskStatus --moduleId acme-task-status --output $moduleProject
}
finally { Pop-Location }

Push-Location $moduleProject
try {
    dotnet restore --source $feed -p:NuGetAudit=false
    dotnet run --no-restore -c Release
}
finally { Pop-Location }
```

示例会先显示零条事件，再传入一个结构化模拟任务完成事件。第二次显示的完成次数为 1，最近任务为「模拟任务」，结果为「成功」。

## 清单和入口实现

`module.json` 使用 UTF-8，位于模块 ZIP 根目录。模板生成的 `entryAssembly` 和 `entryType` 与项目的程序集名和类型名一致。调整程序集名、命名空间或入口类型时，同步更新清单。

| 字段 | 内容 |
| --- | --- |
| `id` | 独立的模块标识。以小写 ASCII 字母开头，后续使用小写 ASCII 字母、数字或短横线，最多 64 个字符。 |
| `version` | 三段数字版本，例如 `1.0.0`。 |
| `name`、`description` | 模块仓库展示文案，分别最多 64 和 240 个字符。 |
| `category` | `soullink`、`official-data`、`bgi` 或 `communications`。 |
| `sdkVersion` | 数字 `1`。 |
| `entryAssembly` | ZIP 内入口 DLL 的相对路径。子目录之间使用 `/`。 |
| `entryType` | 实现 `IDesktopModule` 的公开类型全名。类型须提供公开的无参构造函数。 |
| `capabilities` | 按需填写 `ui.status`、`events.taskCompleted`。 |
| `experimental` | SDK v1 的社区模块使用 `false`。 |

`InitializeAsync` 接收模块 ID 和版本。声明 `ui.status` 后，`GetStatusPageAsync` 返回标题和最多 32 行标签及文本值，由桌面端绘制。声明 `events.taskCompleted` 后，`OnTaskCompletedAsync` 接收由用户选定账号的实时完成事件，包含运行 ID、任务名称、结果和完成时间。用户在桌面模块页选择共享账号。用 `StopAsync` 释放资源并结束后台工作。

应用和工作进程通过继承的匿名管道交换消息。每帧先写 4 字节小端 JSON 长度，再写对应字节数的 UTF-8 JSON。有效负载最大 256 KiB。消息字段为 `kind`、`requestId` 和 `payload`。工作进程用相同的 `requestId` 返回 `result` 或 `error`。状态查询返回 `ModuleStatusPage`，其余成功请求返回空对象。错误负载含 `code` 和 `message`。模块通过 SDK 回调收发数据。

## 打包和审核

在 SoulLink 源码根目录使用本地打包工具。打包输入使用构建输出目录，包含清单、模块 DLL 和模块自身的依赖。运行器提供 `SoulLink.ModuleSdk.dll`。仓库接受最多 32 MiB 的 ZIP，解压后最多 64 MiB，最多 256 个条目。

```powershell
Set-Location $repo
$repositoryTool = "tools/module-repository/SoulLink.ModuleRepository.csproj"
$package = Join-Path $work "acme-task-status-1.0.0.zip"
dotnet run --project $repositoryTool --artifacts-path "$work/repository-tool-build" -p:TargetFrameworks=net11.0 -p:RestoreSources=$emptyFeed -p:NuGetAudit=false -- pack "$moduleProject/bin/Release/net11.0" $package
dotnet run --project $repositoryTool --artifacts-path "$work/repository-tool-build" --no-restore -p:TargetFrameworks=net11.0 -- inspect $package
```

提交 ZIP 供仓库维护者审核。`inspect` 会显示模块清单、文件大小和 SHA-256。

## 本地验证

从源码根目录运行以下命令。验证脚本将打包 SDK 和模板、生成并运行示例模块，最后检查 ZIP 清单、大小和 SHA-256。验证使用模拟任务事件。

```powershell
pwsh -NoProfile -File tools/layout-check/CommunitySdkSmokeCheck.ps1
```
