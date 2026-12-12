# 社区模块作者工具

公开作者工具包 `SoulLink-Module-SDK-1.2.0.zip` 由 `scripts/build-module-sdk.ps1` 生成。脚本在临时目录装配本地 NuGet 源、示例和作者工具，最后输出 ZIP 路径。默认产物目录为 `artifacts`，可用 `-OutputDirectory` 指定其他路径。

## 作者签名

在 `module.json` 填写自己的 `author`。生成和保管作者密钥时，使用模块输出目录之外的个人权限目录。保留同一把密钥签署后续版本，审核时提交 ZIP、源码和公钥指纹。

```powershell
$tool = 'C:\sdk\tools\SoulLink.ModuleRepository.dll'
$authorKey = 'C:\keys\acme.pem'
dotnet $tool author-key $authorKey 'C:\keys\acme.spki'
dotnet $tool pack '.\bin\Release\net11.0' 'C:\review\acme-task-status-1.0.0.zip' $authorKey
dotnet $tool inspect 'C:\review\acme-task-status-1.0.0.zip'
```

## SoulLink RDP 官方模块

先构建 6.11.2 或更新的桌面宿主。构建 `Plugins/SoulLinkRdp/SoulLink.Rdp.Plugin.csproj` 时，使用 `SoulLinkHostAssembly` 指定宿主 DLL，使用 `SoulLinkRdpPayload` 指定经过审核的原生组件目录，使用 `SoulLinkRdpModuleStage` 指定空的模块暂存目录。

1.0.1 原生修复见 `Plugins/SoulLinkRdp/configured-targets.patch`。将补丁应用于构建出 1.0.0 CPU 位图 DLL 的 Rust 源码（原 DLL SHA-256 为 `397b2fe2b9b0ef6da9f28b26a48052a917474fb6b1601e127855940a402e4d5b`），用锁定依赖构建 `x86_64-pc-windows-gnullvm` 的 Release DLL。将同目录的 GPU、唤醒、运行库和许可证与新 CPU DLL 一起放入原生组件目录。1.0.1 发布条目的最低宿主版本填 `6.11.2`。

使用 `pack-soullink-rdp <module-output-directory> <package.zip> <author-private-key.pem>` 创建作者签名包。发布条目使用模块标识 `soullink-rdp`、分类 `soullink` 和独立模块版本，并由仓库签署包散列、最低宿主版本、展示信息及作者绑定。作者私钥和仓库密钥分别管理。

## BGI 任务编辑官方模块

构建 `Plugins/BgiTaskEdit/SoulLink.BgiTaskEdit.Plugin.csproj`，用 `SoulLinkHostAssembly` 指向 6.16.20 或更新的桌面宿主 DLL，`BgiTaskEditModuleStage` 指向空暂存目录。暂存目录只应包含 `plugin.dll`。

使用 `pack-bgi-task-edit <module-output-directory> <package.zip> <author-private-key.pem>` 创建作者签名包。命令输出供审核的 JSON，包含版本、最低宿主版本、`bgi` 分类、展示说明和作者公钥指纹。核对指纹和 ZIP 后由仓库独立签署发布条目、展示信息和作者绑定，未签署的 JSON 不能导入或上架。
