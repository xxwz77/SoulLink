# SoulLink Community Module SDK 1.2

Open **Module Repository → SoulLink Extensions → Third-Party Module Development** to download and open the SDK folder. You can also extract `SoulLink-Module-SDK-1.2.0.zip` yourself. The SDK requires the .NET 11 SDK and contains a local NuGet feed, a project template, a runnable example, and a package tool. You can build, test, and package a module offline.

## Create and test a module

Open PowerShell in the extracted SDK directory.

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

The console first shows zero completions. It then injects a simulated successful task completion and displays a count of one and the latest task. Edit `StatusExampleModule.cs` for module behavior and `Program.cs` for the local test. To run the included example directly, copy it to a writable folder and restore it from the same local feed.

```powershell
$sample = Join-Path $work 'StatusExample'
Copy-Item -LiteralPath (Join-Path $sdk 'samples/StatusExample') -Destination $sample -Recurse
Set-Location $sample
dotnet restore --source $feed -p:NuGetAudit=false
dotnet run -c Release --no-restore
```

Use a unique module ID. Start it with a lowercase ASCII letter and use lowercase ASCII letters, digits and hyphens, up to 64 characters. Update the display name, description and category in `module.json`. Valid categories are `soullink`, `official-data`, `bgi`, and `communications`. Use a three-part version such as `1.0.0` and increment it for updates. SDK v1 modules use `sdkVersion: 1` and `experimental: false`.

The entry point implements `IDesktopModule` and has a public parameterless constructor. Keep its assembly and full type name in sync with the manifest. The `ui.status` capability returns a title and up to 32 text rows. With `events.taskCompleted`, the module receives live task completions for an account the user chooses to share. Release resources and stop background work in `StopAsync`. The Windows desktop app runs community modules in an AppContainer.

## Choose where the entry appears

The example declares an entry in the overview page's module actions. Declaring a placement requires desktop version 5.5.1 or later.

```json
"uiPlacement": { "slot": "overview.actions", "order": 20 }
```

| `slot` | Desktop location |
| --- | --- |
| `sidebar.before-overview` | Sidebar, before Overview |
| `sidebar.before-remote` | Sidebar, before Remote Control |
| `sidebar.before-update` | Sidebar, before Update |
| `sidebar.before-command` | Sidebar, before Command Line |
| `overview.actions` | Overview page module actions |
| `bgi-update.actions` | BetterGI Update page actions |
| `settings.actions` | Settings page actions |
| `repository` | The module's own page in the module repository |

Omitting `uiPlacement` keeps the default entry before Command Line. The optional integer `order` defaults to `0`. Within a slot, entries use ascending order and then module ID. Users can reorder entries locally and pin frequently used modules to Overview. The module repository always provides module management.

### Repository card behavior

Describe what people can do with the module in `description` and declare its actual entry in `uiPlacement`. A configurable module offers “Click to open settings” when available. A communication channel opens its own configuration. A feature integrated into another page offers “Click for details” and names the page, tab, and function it adds. Details remain accessible before installation and while the module is disabled. Check the card and the separate management buttons with a mouse and with Tab and Enter.

## Author signing and packaging

Keep a UTF-8 `CHANGELOG.md` of up to 64 KiB in the module project. Start each release with a heading such as `## v1.1.0` and list that module’s changes underneath, newest first. Include the file beside `module.json` at the root of the ZIP before signing. Desktop versions with module history show the selected release and earlier entries on the module’s details page.

After running the example, execute these commands in the module project directory.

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

Set `author` in `module.json` to the name users should see. Add it and rebuild when upgrading a project from an older SDK. Keep the PEM private key and its backup in a private directory, and use the same key for updates. Share your module ZIP, source and public key fingerprint for review. Keep the PEM file on your machine.

The signature covers the manifest and each file's name, size and SHA-256. `inspect` verifies the signature and reports the author key fingerprint and the ZIP's SHA-256. The runner supplies `SoulLink.ModuleSdk.dll`. The package can contain up to 256 entries, 32 MiB in the ZIP and 64 MiB expanded.

The maintainer verifies your identity and key fingerprint before signing the binding between the author, key and package. They can publish it in the repository or supply a signed `.soullink-module` file. Author-signed packages require SoulLink 5.5.4 or later. Open the module repository and choose **Import from file** (「从文件导入」). SoulLink verifies the signatures, package and version and tries to enable the module on first installation. If startup fails, you can retry from the module repository. Updates preserve the existing enabled or disabled state.

## Try a live update and rollback

1. Import the approved version `1.0.0` example and open it from the Overview module actions.
2. Keep the same `id`, set `version` to `1.1.0`, and change `uiPlacement.slot` to `settings.actions`. Run `dotnet run -c Release --no-restore`, create a new ZIP from the build output, and submit it for review.
3. Import the signed update. SoulLink verifies that the replacement can start, then moves the entry to Settings. The old version stays available if startup fails.
4. Choose **Roll back to 1.0.0** on the example's repository card. The original version and Overview entry return. Local updates and rollback can run while SoulLink stays open.
