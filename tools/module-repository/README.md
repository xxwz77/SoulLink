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
