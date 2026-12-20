# SoulLink RDP 软件 GFX 原生补丁

## 1.0.15 剪贴板重定向

以 1.0.14 位图和 GFX 的各自源树为基线。将补丁涉及的文本统一为 LF，分别用 `git -c core.autocrlf=false apply --check` 核对和 `git -c core.autocrlf=false apply` 应用 `cpu-clipboard.patch`、`gfx-clipboard.patch`。将本目录的 `clipboard.rs`、`clipboard_wire.rs` 同时复制到两份源树的 `src`。沿用各自的工具链与构建选项。运行 `cargo test --locked --offline --release --lib --target x86_64-pc-windows-gnullvm -- --test-threads=1 clipboard`，GFX 在双短线前增加 `--features a3-gpu-tab`。

新宿主按连接启用 CLIPRDR，默认关闭。工作进程在登录前注册一次回调，只有前台接管并收到确认后才能交换 Unicode 文本（最多 1 MiB）和位图（CF_DIB，最多 16 MiB）。释放接管、焦点转移、切换会话后立即撤销授权。旧宿主不注册回调时不协商此通道。测试使用合成内容，不操作系统剪贴板。

## 1.0.14 图形指令与兼容回退

在下节的 1.0.13 源码基础上，将补丁和涉及的 Rust 文件统一为 LF，依次运行 `git -c core.autocrlf=false apply --check gfx-command-batches.patch` 与 `git -c core.autocrlf=false apply gfx-command-batches.patch`。构建命令沿用 1.0.13，仅重建 GFX 动态库。补丁也包含 CPU 位图丢帧测试，保留原来的 `cpu_auto_tests.rs` 作为应用补丁的基线。

- GPU 每组处理 256 条指令，组间让出执行时间。同一条消息最多 64 组，压缩和解压后均保留 4 MiB 限额。跨组延续缓存和帧状态，只在收到真实的 EndFrame 时确认帧。超限、损坏或不支持的消息仍触发失败。
- 持续显示的 CPU 图形通道首次丢失位图更新时，撤销原画面和输入授权，向支持刷新请求的对端申请完整重绘。只允许在 1500 毫秒内以新的像素校验和完整提交恢复。局部更新不能恢复输入。首帧丢失、重复丢失和无法重绘时保留图形失败信号。原生终止码 0x14 的诊断路径 5 区分通道处理失败（class=1）和解码丢帧（class=2），后者通过 kind、flags 和 profile 记录编码、解码阶段及媒体框架阶段。
- 模块通过 `ISoulLinkRdpGraphicsPolicy.StartupRecoveryWindow` 提供 3 秒观察期。宿主只接受不超过 5 秒的值。旧模块默认零，旧宿主继续按原策略处理。手动操作仍受原有时限、最多两次切换、会话身份及连接授权限制。长期运行后的自动恢复仍须有后台授权。
- 通过 `RdpSessionOperationCheck` 检查原桌面身份、回退范围和退出流程。用 `SoulLink.MoraVerify --bitmap-present` 检查新旧签名测试载荷、工作进程原生组件和篡改拒绝。测试载荷不能直接安装或发布。

## 1.0.13 GPU 画面还原

在已应用 1.0.12 输入唤醒补丁的 GFX 源码根目录应用 `gpu-reveal-repaint.patch`。先将 `cpp/packed_present.hpp`、`cpp/gpu_tab_session.inc`、`src/gpu_gfx.rs`、`src/retained_gfx.rs` 和补丁统一为 LF，用 `git -c core.autocrlf=false apply --check` 核验。沿用下节的离线工具链和 `a3-gpu-tab` 构建参数。只重建 `soullink_official_login_a3_gpu.dll`，与同版插件一起按模块流程审核签名。

每次重新可见时，先尝试显示已完整提交的画面。交换链尚未就绪时，原生轮询每隔 100 毫秒可补绘本代次的保留画面，最多等待 1.5 秒。还原重试由模块负责，现有宿主不会重复请求同一次补绘。隐藏、图形重置或成功呈现会结束这轮重绘。补绘沿用既有 ABI，提交序号和输入授权由原有图形提交路径更新。原生状态 `mf_stage=52` 表示本轮补绘等待结束，`mf_stage=53` 表示补绘发生已确认的设备或呈现错误，日志同时保留原 HRESULT。

运行优化档 `cargo test --lib --tests --locked --offline --release --target x86_64-pc-windows-gnullvm --features a3-gpu-tab -- --test-threads=1`。回归覆盖暂态失败后补绘、超过预算、再次显示、图形重置、设备丢失及绘制序号。硬件验收在真实客户端窗口最小化和还原时核对静止桌面与 AVC444 或 AVC444v2 帧，分别覆盖协商支持远端停图与持续传输的场景。

## 1.0.12 按连接唤醒键鼠输入

桌面工作进程分别在位图和 GFX 组件中协商 `sl_native_input_wake_bind_v1` 与 `sl_native_input_wake_signal_v1`。前者只允许拥有会话的线程在首次轮询前调用，后者只接收一次绑定的通知编号。连接释放时销毁注册。通知不携带输入，也不改变登录、屏幕可见性、绘制序号、授权或凭据。读到部分网络数据时保留原 Framed 缓冲区。正在进行的解码、绘制和写操作仍按原顺序执行。

### 重建与测试

- 位图使用 1.0.8 正式位图源码（含 `active_bitmap_batch.rs`，沿用到 1.0.11）。GFX 使用已应用 1.0.11 区域复制和缓存补丁的源码。两份源码都要有完整的 `vendor` 和原来的 `Cargo.lock`。
- 分别准备干净的临时源码副本。将下面的 `$patches` 设为本目录绝对路径，`$src` 设为对应副本的绝对路径，`$kind` 取 `cpu` 或 `gfx`。`$buildRoot` 为独立构建目录，`$payload` 为待审核的原生组件目录。沿用 Rust 1.94、LLVM-MinGW 和离线 Cargo 缓存。
- 对两个副本各执行一次。补丁按 LF 应用，源码文件和 Windows 检出后的补丁都要处理换行。已有的独立 A3 测试唤醒组件保留原状。

```powershell
$utf8 = [Text.UTF8Encoding]::new($false)
$fields = @('Cargo.toml','src/lib.rs','src/windows_abi.rs','src/active_sustain.rs')
if ($kind -eq 'cpu') {
    $fields += 'src/active_output.rs'
    $dll = 'soullink_official_login.dll'
    $features = @()
} elseif ($kind -eq 'gfx') {
    $fields += 'src/retained_gfx.rs','src/rendered_gfx_probe.rs'
    $dll = 'soullink_official_login_a3_gpu.dll'
    $features = @('--features','a3-gpu-tab')
} else { throw 'Unknown renderer' }
foreach ($file in $fields) {
    $path = Join-Path $src $file
    [IO.File]::WriteAllText($path,[IO.File]::ReadAllText($path).Replace("`r`n","`n"),$utf8)
}
$diff = Join-Path $buildRoot "$kind-input-wake.patch"
$text = [IO.File]::ReadAllText((Join-Path $patches "$kind-input-wake.patch"))
[IO.File]::WriteAllText($diff,$text.Replace("`r`n","`n"),$utf8)
Push-Location $src
try {
    git -c core.autocrlf=false apply --check $diff
    if ($LASTEXITCODE) { throw 'Check source baseline' }
    git -c core.autocrlf=false apply $diff
    if ($LASTEXITCODE) { throw 'Patch failed' }
    Copy-Item -LiteralPath (Join-Path $patches 'input_wake.rs') -Destination 'src/input_wake.rs'
    $env:CARGO_TARGET_DIR = Join-Path $buildRoot "target-$kind"
    $env:SOULLINK_LOCAL_MF_ADAPTER = 'cpu'
    cargo build --release --lib --locked --offline --target x86_64-pc-windows-gnullvm @features
    if ($LASTEXITCODE) { throw 'Build failed' }
    cargo test --release --lib --tests --locked --offline --target x86_64-pc-windows-gnullvm @features -- --test-threads=1
    if ($LASTEXITCODE) { throw 'Tests failed' }
    $output = Join-Path $env:CARGO_TARGET_DIR 'x86_64-pc-windows-gnullvm/release/soullink_official_login.dll'
    Copy-Item -LiteralPath $output -Destination (Join-Path $payload $dll)
} finally { Pop-Location }
```

将 `SoulLinkRdpPayload` 指向已包含两个新 DLL、原有运行库、A3 测试组件和许可证的目录，使用配套宿主编译插件并检查模块暂存目录。两个新 DLL 均需包含上述两个导出，随同插件一起审核签名。未协商成功时回退到模块设定的短等待。`LOG` 的 `stage=input-ready` 记录本次连接实际协商结果，`wake=True` 表示工作进程已订阅独立唤醒事件。原生离线测试覆盖部分包、同一连接登录证明、重复唤醒合并、旧通知失效、真实软件解码帧和图形缓存。硬件验收沿用下节步骤。

## 1.0.11 GPU 区域复制和位图缓存

在 1.0.10 的 GFX 源码副本上应用 `gpu-surface-cache.patch`，先将涉及的四个文件统一为 LF。用 `git -c core.autocrlf=false apply --check` 核验后应用，沿用 1.0.10 的构建、测试和组件选择。模块只需更新插件和 GFX 组件，按原流程签名和核验。

自动和手选显卡共用同一能力声明。确认 V10.2 且标志为 `0x2` 时允许 AVC，实际编码仍以提交的帧为准。GPU 在同一已映射桌面内处理 SurfaceToSurface、SurfaceToCache、CacheToSurface 和 EvictCacheEntry。源区域须已有完整像素，重叠复制先在当前显卡上保存源图块。缓存按 SMALL_CACHE 限制为 4096 槽和 16 MiB 像素数据。设备重建后释放旧纹理，引用失效缓存时走兼容回退。未处理的 GFX 指令在原有工作进程日志中的 `mf_stage` 记为 `0x10000 | 指令编号`。

离屏验收沿用下方 retained-check.cpp 编译命令并增加 `-DSOULLINK_GFX_COPY_CHECK`，分别运行 WARP 和硬件测试。逐张显卡将 `SOULLINK_LOCAL_MF_ADAPTER` 设为本机 DXGI LUID（十六进制高位和低位用冒号分隔），执行 `cargo test --lib --locked --offline --release --target x86_64-pc-windows-gnullvm --features a3-gpu-tab auto_hardware_after_cache -- --test-threads=1`。测试在隐藏窗口中依次处理 ClearCodec、图块复制、缓存写入和恢复、AVC444v2，检查已解码单元和完整帧提交。未指定显卡或指定 cpu 时跳过硬件部分。

## 1.0.10 图形协商与兼容解码

在 1.0.8 GFX 源码副本应用 `cpu-auto-graphics.patch`（含 GPU、CPU、图形依赖及回归测试）。应用前将补丁涉及的已有源文件统一为 LF。使用 `git -c core.autocrlf=false apply --check` 核验后应用，沿用下文的工具链和隔离输出目录。执行 `cargo build --lib --locked --offline --release --target x86_64-pc-windows-gnullvm --features a3-gpu-tab` 和 `cargo test --lib --tests --locked --offline --release --target x86_64-pc-windows-gnullvm --features a3-gpu-tab -- --test-threads=1`。只替换模块包内的 `soullink_official_login_a3_gpu.dll`，保留 1.0.8 位图及输入唤醒组件。

GFX 首帧需要同一连接上的登录身份和该代次有效画面。GPU 编码掩码低三位仍代表 AVC，另用 `0x08`、`0x10`、`0x20` 表示 Progressive、ClearCodec 和未压缩图块。GPU 路径中，CPU 解码的图块只上传到当前 D3D 设备。可选导出 `sl_native_retained_gfx_codecs_v1` 在 CPU GFX 的有效画面上读取当前代次已提交的编码，位定义沿用 GPU 并增加 `0x40`（Planar）。旧组件缺少该导出时保留通用的 CPU GFX 标签。切换图形模式需要原连接完全释放，并再次核验同一 Windows 登录、对端及授权。原生码 `0x311` 表示缺少图形通道，`0x312` 表示已确认登录但首帧预算耗尽，`0x314` 表示登录确认后的图形处理失败。`0x313` 和 `0x315` 不触发图形重试。

## 1.0.8 NLA 初始协商兼容

在 1.0.7 的 CPU、输入唤醒与 GFX 原生源码上各应用一次 `nla-compatibility.patch`。先将 `src/lib.rs` 与 `src/windows_abi.rs` 的换行统一为 LF，使用 `git apply --check` 检查补丁，再按下文的独立输出目录与参数重建三个 DLL。GFX 继续使用 `a3-gpu-tab`。

X.224 请求声明 `SSL | HYBRID | HYBRID_EX`（`0x0B`）。TLS 开始前只接受对端精确选择 `HYBRID` 或 `HYBRID_EX`。收到 TLS-only、明文、混合选择或未知协议时结束本次连接。授权、证书验证和凭据释放顺序沿用原连接路径。

离线测试使用实际 X.224 编解码器和连接状态机核对请求与响应，不连接 RDP 会话。`0x30E` 表示对端显式返回协议协商失败，`0x30F` 表示 TLS 前还有多余数据，`0x310` 表示对端未选择有效的 NLA 协议。`0x305` 仍用于其他初始协商错误，也兼容旧版合并的状态。

## 1.0.7 硬解区域复制和主层转换

在 1.0.6 的 GFX 源码上应用 `gpu-nv12-regions.patch`，沿用 1.0.5 的 GFX 构建参数和位图 DLL。以下脚本从 1.0.5 开始依次应用三个补丁。仅重建 1.0.6 时使用该版本的测试文件和前两个补丁。

按 16 像素向外对齐，覆盖 AVC444 v1 的完整行带。v2 辅助层分别复制编码宽度左右两侧的色度条带。范围达到纹理一半时使用整张复制。主层所有矩形均覆盖完整 2×2 块时，四个采样点共享色度，可以在写历史纹理的同时转换颜色。其余 AVC444 更新保留两阶段重建。离屏测试对比全量复制和两阶段参考路径，覆盖奇数可见尺寸、编码填充、数组切片、多个区域和跳过呈现后的补绘。

## 1.0.6 硬解画面备份与重试

在下文的 1.0.5 GFX 源码上依次应用 `gpu-retained-damage.patch` 和 `gpu-live-retry.patch`，使用独立的输出目录重新构建 GFX。两个位图 DLL 继续使用 1.0.5 的已验证版本。

第一张成功呈现的画面完整复制。之后将所有写入矩形合并为一个外接矩形，计入 AVC444 第二阶段向左上方扩展的像素。只有实时画面成功呈现并备份后才清空变化范围。降帧、后台解码、提交失败和冻结重绘均不能提前清空。着色器仍然处理原有区域，保留同一设备上的独立冻结纹理。

在显卡返回 `DXGI_ERROR_WAS_STILL_DRAWING` 时，已验证的可见完整帧在当前轮询内最多额外重试一次。重试沿用原定的 16 毫秒间隔，等待期间继续接收数据。遮挡、降帧、隐藏和未提交的修改不触发额外重试。

在配置好 LLVM-MinGW 的 PowerShell 终端运行以下离屏验证。测试只创建独立纹理，不连接账号。分别核对 WARP 和本机 D3D11 设备的结果。

```powershell
$patches = Join-Path $repo 'Plugins/SoulLinkRdp/native'
$files = 'cpp/avc444_gpu.hpp','cpp/packed_present.hpp','cpp/gpu_tab_session.inc','src/retained_gfx.rs','src/gpu_gfx.rs'
foreach ($file in $files) {
    $path = Join-Path "$root/gfx" $file
    [IO.File]::WriteAllText($path, [IO.File]::ReadAllText($path).Replace("`r`n","`n"))
}
foreach ($patch in 'gpu-retained-damage.patch','gpu-live-retry.patch','gpu-nv12-regions.patch') {
    git -C "$root/gfx" -c core.autocrlf=false apply "$patches/$patch"
    if ($LASTEXITCODE) { throw $patch }
}
& $env:CXX_x86_64_pc_windows_gnullvm -std=c++20 -O2 "-I$root/gfx/cpp" "$patches/retained-check.cpp" -ld3d11 -ld3dcompiler -ldxgi -o "$root/retained-check.exe"
if ($LASTEXITCODE) { throw 'D3D11 fixture build' }
& "$root/retained-check.exe"
if ($LASTEXITCODE) { throw 'WARP' }
& "$root/retained-check.exe" hardware
if ($LASTEXITCODE) { throw 'D3D11 hardware' }
```

## 1.0.5 构建和验收

以 1.0.4 的三份独立原生源码为起点。仅在 GFX 工程应用 `cpu-gfx-remote-output.patch` 和 `avc420-region-conversion.patch`。三个工程的 `src/windows_abi.rs` 各引入一次同目录的 `session_disconnect.rs`。以下脚本在新的构建目录中执行，`$repo` 指向桌面仓库，`$root` 下分别是 `cpu`、`wake`、`gfx` 的源码副本。沿用下文的离线工具链和依赖。

```powershell
$patches = Join-Path $repo 'Plugins/SoulLinkRdp/native'
foreach ($patch in 'cpu-gfx-remote-output.patch','avc420-region-conversion.patch') {
    git -C "$root/gfx" apply "$patches/$patch"
    if ($LASTEXITCODE) { throw $patch }
}
foreach ($mode in 'cpu','wake','gfx') {
    $source = Join-Path $root $mode
    Copy-Item -LiteralPath "$patches/session_disconnect.rs" -Destination "$source/src"
    Add-Content -LiteralPath "$source/src/windows_abi.rs" -Encoding utf8 -Value '
#[path="session_disconnect.rs"]
mod session_disconnect;'
    $env:CARGO_TARGET_DIR = Join-Path $root "build-$mode"
    $options = @('--manifest-path',"$source/Cargo.toml",'--target','x86_64-pc-windows-gnullvm','--locked','--offline','--release')
    if ($mode -eq 'gfx') { $options += @('--features','a3-gpu-tab') }
    cargo build --lib @options
    if ($LASTEXITCODE) { throw "$mode build" }
    cargo test --lib --tests @options
    if ($LASTEXITCODE) { throw "$mode tests" }
}
```

位图与输入唤醒工程的 C++ 位图更新函数参数不同。每个工程必须使用独立的 Cargo 输出目录，禁止复用另一工程的静态库。核对三个 DLL 均导出 `sl_native_session_disconnect_v1`，并与对应宿主固定摘要比对。主动 Stop 在原连接线程释放输入、限时写入用户断开通知，随后释放句柄。终端错误和管道断开仅清理资源。日志中 `mcs=sent` 只表示写入成功。

CPU GFX 仅在协商支持停传、核实会话和 BetterGI 空闲、没有画面需求时请求暂停。恢复前丢弃排队的旧画面，取得新提交的完整画面后才允许呈现。AVC420 仍解码完整参考图像，仅对裁剪后的更新区域转换颜色。验收包括奇数坐标、带填充的行跨度、区域越界、暂停恢复、写入超时及两个独立连接的轮换。

## 早期基线

`retained-cpu-gfx-a2-a3.patch` 以 SoulLink RDP 1.0.2 的完整键鼠原生源码为基线。将双列 GPU 重绘归档中的 `gpu-keyboard-native-baseline.zip` 解包到独立目录，进入解出的 `native/`，依次应用同批 `gpu-layout-repaint.patch` 和模块仓库中的 `full-input-gpu.patch`。

| 基线文件 | SHA-256 |
| --- | --- |
| `gpu-keyboard-native-baseline.zip` | `A56845BE8BDDA4A46C24C042A19F39F60140F70F622F2024317E88F52CF45483` |
| `gpu-layout-repaint.patch` | `5F47C4454DF7A34F86F4A8B2775A2DE31978996D2D0772F6D61E5B61AE20E017` |
| `full-input-gpu.patch` | `5557E52796BD328EE6A6597A52FDA101C4BE0BA74EE68121BA89F06175A087D1` |
| 1.0.2 发布 GPU DLL | `9912F590DFB5ACF146CF35B528817D9E593FB9210A353E1323BA5C84871C6915` |
| 合并补丁 | `B7D91842266FA6FA8DE9157E2EE726789962BF8BBDEEE7D89A5FFB84C5914833` |
| `cpu-hash-once-per-generation.patch` | `9AA252F6CFA53583059D8E100AF480C0831BAF9E3D792EF0B182178410E89781` |
| `gpu-first-present-retry-and-region-merge.patch` | `7BD0EA8F2BB8E530692343D53D888D04508B23D7E5BB14F364110D23160FEFBC` |

用离线环境重建的未修改 1.0.2 DLL 为 `C2A4B7487142397D80D7842A4B4B2883C3B66638B5584325226C164366B012BE`。合并后的 PE 校验直接与上表中的发布 DLL 比对。

沿用归档里的 Rust 1.94.0、LLVM-MinGW 20261202 UCRT x64、Windows `x86_64-pc-windows-gnullvm` 标准库及离线 Cargo 依赖。`$buildRoot` 指向独立构建目录。将 LLVM-MinGW 的 `bin` 加入 `PATH`，并为目标设置 `CARGO_TARGET_X86_64_PC_WINDOWS_GNULLVM_LINKER`、`CC_x86_64_pc_windows_gnullvm`、`CXX_x86_64_pc_windows_gnullvm` 与 `AR_x86_64_pc_windows_gnullvm`。

```powershell
git apply --ignore-space-change "$repo/Plugins/SoulLinkRdp/full-input-gpu.patch"
git apply --check "$repo/Plugins/SoulLinkRdp/native/retained-cpu-gfx-a2-a3.patch"
git apply "$repo/Plugins/SoulLinkRdp/native/retained-cpu-gfx-a2-a3.patch"
$env:CARGO_TARGET_DIR = Join-Path $buildRoot 'dev-target'
$env:CARGO_PROFILE_DEV_DEBUG = '0'
cargo test --lib --locked --offline --target x86_64-pc-windows-gnullvm --features a3-gpu-tab
cargo build --lib --locked --offline --target x86_64-pc-windows-gnullvm --features a3-gpu-tab
```

用同一源码构建集成测试和发包使用的优化版。`release` 配置由原生工程的 Cargo 配置提供。

```powershell
$env:CARGO_TARGET_DIR = Join-Path $buildRoot 'release-target'
cargo build --release --lib --locked --offline --target x86_64-pc-windows-gnullvm --features a3-gpu-tab
$env:SOULLINK_LOCAL_MF_ADAPTER = 'cpu'
cargo test --release --lib --tests --locked --offline --target x86_64-pc-windows-gnullvm --features a3-gpu-tab
```

将隔离产物 `soullink_official_login.dll` 复制为模块已有的 `soullink_official_login_a3_gpu.dll`。合并 DLL 保留正式版的 43 个导出和 25 个导入库，仅新增 A2 软件 GFX 入口。软件绘制复用同连接的 SLF1/BGRA 租约。输入需要当前图形代次内的已发布序号，由宿主核对实际绘制。原会话号继续使用同连接证明。

- `sl_native_login_local_a2_retained_gfx_v1` 和 `sl_native_login_local_a3_retained_gfx_v1`
- `sl_native_active_output_poll_v1` 和 `sl_native_login_session_release_v1`
- `sl_native_retained_gfx_manual_input_policy_v1`、`sl_native_retained_gfx_manual_evidence_size_v1`（56 字节）及 `sl_native_retained_gfx_manual_evidence_v1`
- `sl_native_local_manual_input_request_size_v1`（64 字节）及 `sl_native_local_manual_input_v1`
- `sl_native_local_session_evidence_size_v1`（32 字节）及 `sl_native_local_session_evidence_v1`

优化档通过 78 项原生单元测试和 2 项本地集成测试，覆盖 GPU 回归、真实 AVC444 软件帧、后续网络数据已排队时出帧、部分帧、Reset 后旧画面和输入授权失效，以及锁定键、小键盘、长按连发、Pause、鼠标侧键和同连接释放。软件 GFX 使用单个匹配授权尺寸的桌面表面。宿主应使用软件 GFX 的实际远程停传和输入唤醒能力。

CPU 路径使用 SSSE3 直接写入宿主租约，保留不支持该指令集时的标量路径。1920×1080 的离线单项微基准每组 12 次，共 13 组，逐像素结果一致。开发档转换中位耗时从 57.871 ms 降到 22.801 ms，优化档从 2.601 ms 降到 1.623 ms。数据只覆盖颜色通道转换。

| Windows x64 合并候选 | 字节 | SHA-256 |
| --- | ---: | --- |
| 合并基线 `release` | 9,040,384 | `034CD57EF69EBDA73DE4FAE33B7922B8942525EA41347538E31ED690E4BCF04C` |
| 软件哈希优化 `release` | 9,038,336 | `75FB4000BECCBC41960CC7EB83E0B69AAC75D319786EDAA18D32C865305E1557` |
| GPU 首帧与区域合并 `release` | 9,057,280 | `0F03391776CCD36689F4D0B5AB05C86E852EEDF8FC01D54B280509339D6A183D` |
| `dev` | 30,395,904 | `092AA9E8EF94ED0D6C1DCA9D01EE794775161C4813EEC77AFDB12957AE6EA99E` |

## 1.0.4 本机账号支持

在 1.0.3 最终候选源码上执行 `git apply --check "$repo/Plugins/SoulLinkRdp/native/configured-local-gfx.patch"` 和 `git apply "$repo/Plugins/SoulLinkRdp/native/configured-local-gfx.patch"`，再按下节的 Cargo 命令构建并运行测试。补丁 SHA-256 为 `1969597A957686D3C2D9324A64A0D17887177FF7ADFC38D666BB3748058B081E`。本机候选 DLL 为 9,055,232 字节，SHA-256 为 `55A957B42AD33A9136B3B0686ADF4EAF39C9A9094B7420D12DF4836F248DB0FA`。

本机已配置用户沿用位图连接的本机身份和监听证书核验，在同一传输上复核授权。CPU 与 GPU 各自增加独立入口。旧版运行库和远程主机连接保留原有适用范围。

## 重建最终候选

应用合并补丁后，在同一 `native/` 源码根应用以下增量，并使用独立的构建目录保留基线产物。

```powershell
git apply --check "$repo/Plugins/SoulLinkRdp/native/cpu-hash-once-per-generation.patch"
git apply "$repo/Plugins/SoulLinkRdp/native/cpu-hash-once-per-generation.patch"
git apply --check "$repo/Plugins/SoulLinkRdp/native/gpu-first-present-retry-and-region-merge.patch"
git apply "$repo/Plugins/SoulLinkRdp/native/gpu-first-present-retry-and-region-merge.patch"
$env:CARGO_TARGET_DIR = Join-Path $buildRoot 'release-gpu-merge-target'
cargo build --release --lib --locked --offline --target x86_64-pc-windows-gnullvm --features a3-gpu-tab
$env:SOULLINK_LOCAL_MF_ADAPTER = 'cpu'
cargo test --release --lib --tests --locked --offline --target x86_64-pc-windows-gnullvm --features a3-gpu-tab
```

最终候选保留 AVC444 协商和逐帧 `EndFrame` 提交检查。常驻软件 GFX 在每个图形代次的首个有效 AVC 提交仍进行源像素与合成像素的 SHA-256 比对，同代后续已提交帧跳过重复哈希。重置、重新映射或通道关闭后重新验收像素。诊断路径保持全量校验。

用优化档对 1920×1080 的完整 RGBA 帧测量一次源像素哈希和一次逐行合成像素哈希，13 组、每组 12 次，中位耗时 9.909 ms。

GPU 候选保持原有呈现模式。只重试已经完整提交的首帧，同一个 AVC 单元内按层合并矩形，不跨帧、不填补间隙。81 项原生单元测试和 2 项本地集成测试通过，包含 384 组随机逐像素对照。相对合并基线保留 44 个导出、25 个导入库和同会话输入 ABI。可用环境变量 `SOULLINK_RDP_OUTPUT_SAMPLE=1` 在可见且持续出帧时每 10 秒记录一次累计计数。
