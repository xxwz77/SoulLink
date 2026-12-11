## v1.0.2

- 接管画面时同步 Num Lock、Caps Lock 和 Scroll Lock，支持小键盘、Pause、长按连发及鼠标两枚侧键。
- 保留已按下键鼠的释放保护，丢弃限速的鼠标采样时继续接管。

## v1.0.1

- 支持按配置连接本机、局域网或远程 Windows 账号。远程连接需要指定 RDP 证书 SHA-256 指纹，新接入的账号使用 CPU 位图模式。
- 需要 SoulLink DEV 6.11.2 或更高且支持该模块的主程序。

## v1.0.0

- 在「模块仓库 → SoulLink 拓展」安装并启用 SoulLink RDP 和 Experimental。
- 在「远程控制 → 用户配置 → RDP 客户端」选择 SoulLink RDP，再到对应账号点击「打开画面」。连接在独立进程中运行。
- 试用版支持符合配置要求的本机 A2、A3 回环连接。请使用标准 64 位 SoulLink 桌面程序并以管理员身份运行。
