using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Text;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using SoulLink.Services;   // ★ 临时诊断：InputTrace（交接文档 4.1 取证，结论后连同文件一起删除）

namespace SoulLink.Relay
{
    /// <summary>
    /// 目标会话内的注入代理。
    ///
    /// 为什么需要它：输入队列按会话隔离，必须**在目标会话内部**调用 mouse_event / SetCursorPos
    /// 才能真正作用到那个会话的窗口（HANDOFF 3.1）。
    ///
    /// 宿主通过 SYSTEM 计划任务把它投进目标会话（免安装），它连回宿主的命名管道收指令。
    /// 本程序就是 SoulLink.exe 自己，用 --relay 进入此模式，不需要额外打包。
    /// </summary>
    internal static partial class RelayAgent
    {
        private static string? _deploymentNonce;

        /// <summary>录屏默认参数（可用环境变量覆盖，主程序也能通过 record 命令改）。</summary>
        private static int RecordingDefaultFps
            => int.TryParse(Environment.GetEnvironmentVariable("SOULLINK_REC_FPS"), out int v) && v > 0 ? v : 10;
        private static int RecordingDefaultQuality
            => int.TryParse(Environment.GetEnvironmentVariable("SOULLINK_REC_QUALITY"), out int v) && v > 0 ? v : 75;
        private static int RecordingDefaultKeepSeconds
            => int.TryParse(Environment.GetEnvironmentVariable("SOULLINK_REC_KEEP"), out int v) && v > 0 ? v : 30;
        // ── Win32 ────────────────────────────────────────────────────────────
        [DllImport("user32.dll")]
        private static extern void mouse_event(uint dwFlags, int dx, int dy, uint dwData, IntPtr dwExtraInfo);

        [DllImport("user32.dll", SetLastError = true)]
        private static extern bool SetCursorPos(int x, int y);

        [DllImport("user32.dll")]
        private static extern bool GetCursorPos(out POINT p);

        [DllImport("user32.dll")]
        private static extern int GetSystemMetrics(int nIndex);

        [DllImport("user32.dll")]
        private static extern IntPtr GetForegroundWindow();

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        private static extern int GetWindowTextLength(IntPtr hWnd);

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        private static extern int GetWindowText(IntPtr hWnd, StringBuilder lpString, int nMaxCount);

        [DllImport("user32.dll")]
        private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint pid);

        [DllImport("user32.dll")]
        private static extern bool EnumWindows(EnumProc lpEnumFunc, IntPtr lParam);

        [DllImport("user32.dll")]
        private static extern bool IsWindowVisible(IntPtr hWnd);

        [DllImport("user32.dll")]
        private static extern bool IsWindowEnabled(IntPtr hWnd);

        [DllImport("user32.dll")]
        private static extern bool GetWindowRect(IntPtr hWnd, out RECT r);

        [DllImport("user32.dll")]
        private static extern bool SetProcessDPIAware();

        [StructLayout(LayoutKind.Sequential)]
        private struct POINT { public int X; public int Y; }

        [StructLayout(LayoutKind.Sequential)]
        private struct RECT { public int Left, Top, Right, Bottom; }

        private delegate bool EnumProc(IntPtr hWnd, IntPtr lParam);

        // mouse_event 标志位
        private const uint MOUSEEVENTF_MOVE = 0x0001;
        private const uint MOUSEEVENTF_LEFTDOWN = 0x0002;
        private const uint MOUSEEVENTF_LEFTUP = 0x0004;
        private const uint MOUSEEVENTF_RIGHTDOWN = 0x0008;
        private const uint MOUSEEVENTF_RIGHTUP = 0x0010;
        private const uint MOUSEEVENTF_MIDDLEDOWN = 0x0020;
        private const uint MOUSEEVENTF_MIDDLEUP = 0x0040;
        private const uint MOUSEEVENTF_WHEEL = 0x0800;
        private const uint MOUSEEVENTF_HWHEEL = 0x01000;
        private const uint MOUSEEVENTF_ABSOLUTE = 0x8000;
        private const uint MOUSEEVENTF_XDOWN = 0x0080;
        private const uint MOUSEEVENTF_XUP = 0x0100;
        private const uint XBUTTON1 = 0x0001;
        private const uint XBUTTON2 = 0x0002;

        /// <summary>当前处于按下状态的鼠标键。只在真正 down 过之后才记录。</summary>
        private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, bool> PressedButtons
            = new System.Collections.Concurrent.ConcurrentDictionary<string, bool>(StringComparer.OrdinalIgnoreCase);

        /// <summary>
        /// 当前处于按下状态的**键盘虚拟键**（keydown 按下后记录，keyup/释放后移除）。
        ///
        /// ★ 会话隔离：代理进程只在**一个目标会话**内运行（宿主按会话各投一个代理），
        ///   所以这份静态集合天然就是"该会话按住的所有键"；不同会话各有一个代理进程，
        ///   互不共享。断线释放（ReleaseAllKeys）就靠它。
        /// </summary>
        private static readonly System.Collections.Concurrent.ConcurrentDictionary<ushort, bool> PressedKeys
            = new System.Collections.Concurrent.ConcurrentDictionary<ushort, bool>();

        private static long _lastWebActivity = Environment.TickCount64;
        private static readonly object WebInputGate = new();
        private static readonly System.Collections.Generic.HashSet<string> WebHeldButtons = new(StringComparer.OrdinalIgnoreCase);
        private static readonly System.Collections.Generic.HashSet<ushort> WebHeldKeys = new();

        // ── 键盘模拟（自动化流程用）──────────────────────────────

        [StructLayout(LayoutKind.Sequential)]
        private struct KEYBDINPUT
        {
            public ushort wVk;
            public ushort wScan;
            public uint dwFlags;
            public uint time;
            public IntPtr dwExtraInfo;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct MOUSEINPUT
        {
            public int dx;
            public int dy;
            public uint mouseData;
            public uint dwFlags;
            public uint time;
            public IntPtr dwExtraInfo;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct HARDWAREINPUT
        {
            public uint uMsg;
            public ushort wParamL;
            public ushort wParamH;
        }

        // ★★ 联合体必须含 MOUSEINPUT —— 它是三个成员里最大的。
        //
        //   Windows 的 sizeof(INPUT) 是 40（x64），它按联合体里**最大**的成员算。
        //   原来这里只有 KEYBDINPUT（24），Marshal.SizeOf 得出 32，
        //   于是 SendInput 收到 cbSize=32 ≠ 40，直接返回 0 并置
        //   ERROR_INVALID_PARAMETER(87)，**一个键都不会被注入**。
        //   更糟的是调用方从不检查返回值 —— 代理照样回「按键完成」，
        //   用户看到"成功"而目标窗口什么都没收到（2026-11-20 实测坐实）。
        [StructLayout(LayoutKind.Explicit)]
        private struct INPUTUNION
        {
            [FieldOffset(0)] public MOUSEINPUT mi;
            [FieldOffset(0)] public KEYBDINPUT ki;
            [FieldOffset(0)] public HARDWAREINPUT hi;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct KEYINPUT
        {
            public uint type;
            public INPUTUNION u;
        }

        [DllImport("user32.dll", SetLastError = true)]
        private static extern uint SendInput(uint nInputs, KEYINPUT[] pInputs, int cbSize);

        private static readonly Response RelativeMoveSent = new() { Ok = true };
        private const uint INPUT_KEYBOARD = 1;
        private const uint KEYEVENTF_EXTENDEDKEY = 0x0001;   // ★ FIX-KEYBOARD-TOGGLE-SYNC：扩展键（E0 前缀）
        private const uint KEYEVENTF_KEYUP = 0x0002;
        private const uint KEYEVENTF_UNICODE = 0x0004;

        [DllImport("user32.dll")]
        private static extern uint MapVirtualKeyEx(uint wCode, uint wMapType, IntPtr hkl);

        [DllImport("user32.dll")]
        private static extern IntPtr GetKeyboardLayout(uint idThread);

        /// <summary>发送 "F12" / "Ctrl+A" / "Alt+F4" 这类按键组合。</summary>
        private static bool SendKeyCombo(string spec, out string error)
        {
            error = "";
            try
            {
                var parts = spec.Split('+', StringSplitOptions.RemoveEmptyEntries);
                if (parts.Length == 0) { error = "没有按键"; return false; }

                var vks = new List<ushort>();
                foreach (var raw in parts)
                {
                    ushort vk = ParseVk(raw.Trim());
                    if (vk == 0) { error = "无法解析按键名：" + raw.Trim(); return false; }
                    vks.Add(vk);
                }

                foreach (var vk in vks)
                    if (!SendVk(vk, false)) { error = "按下 " + spec + " 失败（SendInput 被系统拒绝）"; return false; }

                // ★★ 2026-11-24（t24 P0-1）：不再在本线程 Thread.Sleep(20) ★★
                //
                //   原实现：按下 → Thread.Sleep(20) → 抬起。
                //   问题：本方法跑在 AgentWebServer 的 **WebSocket 串行处理循环**里
                //   （AgentWebServer.cs:757 ExecuteInput → 逐条 await SendAsync），
                //   睡 20ms 等于**整条输入链路停 20ms**。
                //
                //   实测（A2 直连 ws/input，见 docs/research/T24）：
                //     key      往返 = 28.6 ms      ← 含这 20ms Sleep
                //     keydown  往返 =  0.3 ms      ← 不含
                //     病态验证：浏览器长按 repeat 间隔 < 处理时间时，积压线性增长
                //       repeat=30ms → 积压 1 条；repeat=15ms → 积压 9 条；repeat=5ms → 积压 11 条
                //   → 长按方向键时键盘把队列塞满，**排在后面的 up 出不去**，
                //     表现就是「松手很久才判定松开」。
                //
                //   改法：**去掉这 20ms 的 Sleep**，保持「全部按下 → 逆序全部抬起」的原子结构不变。
                //
                //   ★ 为什么敢去掉（有实测支撑，不是拍脑袋）：
                //     ① 前端已有 keydown/keyup 分离动作，需要"按住"的场景本就该走它们；
                //        实测 0ms 间隔的 keydown + keyup，远端**两者都返回 ok**
                //        （见报告 §验证「零间隔 keydown+keyup」）。
                //     ② key 的语义是「点按一次」，20ms 与 0ms 对远端 Windows 而言
                //        都是一次完整的按下-抬起，不改变可观察结果。
                //     ③ 这 20ms 原本是为了"组合键要按住" —— 但组合键的按下与抬起
                //        在同一个 SendInput 序列里，中间不睡也不会漏掉任何一次注入。
                //
                //   ★ 未改变的东西（任务硬要求）：
                //     · 组合键顺序：先按顺序全按下，再**逆序**全抬起（Ctrl+C 不会变成 C 先松）；
                //     · 失败处理：任一 SendVk 失败即 return false（不吞错）；
                //     · 方法签名与返回值语义完全不变。
                for (int i = vks.Count - 1; i >= 0; i--)
                    if (!SendVk(vks[i], true)) { error = "抬起 " + spec + " 失败（SendInput 被系统拒绝）"; return false; }
                return true;
            }
            catch (Exception ex) { error = ex.Message; return false; }
        }

        /// <summary>
        /// VK → Set1 扫描码（低字节；高位 0xE0 表示扩展键）。失败返回 0。
        /// ★ 用 MAPVK_VK_TO_VSC_EX(=4) 而不是 MAPVK_VK_TO_VSC(=0)：后者不带 E0 信息，
        ///   无法区分「方向键」与「小键盘数字」（两者扫描码完全相同）。
        /// </summary>
        private static uint MapVkToScanEx(ushort vk)
        {
            try { return MapVirtualKeyEx(vk, 4, GetKeyboardLayout(0)); }
            catch { return 0; }
        }

        /// <summary>
        /// 发送一个虚拟键；返回是否真的被系统接受。
        ///
        /// ★★ FIX-2026-11-24（KEYBOARD-TOGGLE-SYNC）：旧实现只填 <c>wVk</c>，
        ///   <c>wScan</c> 恒 0、<c>dwFlags</c> 不带 <c>KEYEVENTF_EXTENDEDKEY</c>。
        ///   本会话用「低级键盘钩子 + 隐藏窗口消息」两路实测坐实其后果：
        ///   目标程序收到的 **lParam 扫描码恒为 0、扩展位恒为 0**，于是
        ///   ① 方向键与同扫描码的小键盘数字在消息层完全无法区分；
        ///   ② 右 Ctrl / 右 Alt / 小键盘除号丢失扩展位，被当成左修饰键或主键盘键；
        ///   ③ 依赖扫描码的程序（Raw Input / DirectInput 游戏、终端、部分 IME）行为异常。
        ///   现按 MAPVK_VK_TO_VSC_EX 取出真实扫描码并显式携带扩展位。
        /// </summary>
        private static bool SendVk(ushort vk, bool up)
        {
            uint vscEx = MapVkToScanEx(vk);
            ushort scan = (ushort)(vscEx & 0xFF);
            bool extended = (vscEx >> 8) == 0xE0 || Services.InputKeys.IsExtendedVk(vk);

            uint flags = up ? KEYEVENTF_KEYUP : 0;
            if (extended) flags |= KEYEVENTF_EXTENDEDKEY;

            var input = new KEYINPUT
            {
                type = INPUT_KEYBOARD,
                u = new INPUTUNION
                {
                    ki = new KEYBDINPUT
                    {
                        wVk = vk,
                        wScan = scan,
                        dwFlags = flags,
                        dwExtraInfo = IntPtr.Zero
                    }
                }
            };
            // ★ 必须检查返回值：0 表示一个事件都没注入（cbSize 不符、UIPI 拦截、
            //   桌面不可交互等），而不是"发送成功"。
            uint sent = SendInput(1, new[] { input }, Marshal.SizeOf<KEYINPUT>());
            if (sent == 1) return true;
            int err = Marshal.GetLastWin32Error();
            Log("SendInput 失败 vk=0x" + vk.ToString("X2") + " up=" + up
                + " cbSize=" + Marshal.SizeOf<KEYINPUT>() + " err=" + err);
            return false;
        }

        [DllImport("user32.dll")]
        private static extern short GetKeyState(int nVirtKey);

        /// <summary>
        /// 读本会话当前的 CapsLock / NumLock / ScrollLock 状态。
        /// ★ GetKeyState 的低位 = toggle 状态（1 = ON），必须在**有消息泵的线程**上读才有意义；
        ///   agent 的 ServePipe / Web 线程都是普通线程，GetKeyState 仍会返回该桌面
        ///   的当前 toggle 状态（实测有效，见 FIX 报告 §实测）。
        /// </summary>
        private static Services.ToggleKeys.State ReadToggleState()
        {
            const int VK_CAPITAL = 0x14, VK_NUMLOCK = 0x90, VK_SCROLL = 0x91;
            try
            {
                return new Services.ToggleKeys.State(
                    caps: (GetKeyState(VK_CAPITAL) & 1) != 0,
                    num: (GetKeyState(VK_NUMLOCK) & 1) != 0,
                    scroll: (GetKeyState(VK_SCROLL) & 1) != 0);
            }
            catch
            {
                return new Services.ToggleKeys.State(false, false, false);
            }
        }

        /// <summary>
        /// 按一次 toggle 键（按下 + 抬起，中间 20ms）。
        /// ★ toggle 键按一次翻转一次，所以调用方必须先 Diff 再逐个按，**绝不能无脑全按**。
        /// </summary>
        private static bool TapToggle(ushort vk)
        {
            if (!SendVk(vk, up: false)) return false;
            Thread.Sleep(20);
            return SendVk(vk, up: true);
        }

        /// <summary>
        /// 解析 <c>"1,0,1"</c> 简写（caps,num,scroll，1=ON / 0=off）。
        /// 字段数不是 3、或有非 0/1 值 → 返回 false（不猜）。
        /// </summary>
        private static bool TryParseToggleTriple(string? text, out Services.ToggleKeys.State state)
        {
            state = default;
            if (string.IsNullOrWhiteSpace(text)) return false;
            var parts = text.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            if (parts.Length != 3) return false;
            var on = new bool[3];
            for (int i = 0; i < 3; i++)
            {
                if (parts[i] == "1" || parts[i].Equals("on", StringComparison.OrdinalIgnoreCase)) on[i] = true;
                else if (parts[i] == "0" || parts[i].Equals("off", StringComparison.OrdinalIgnoreCase)) on[i] = false;
                else return false;
            }
            state = new Services.ToggleKeys.State(on[0], on[1], on[2]);
            return true;
        }

        /// <summary>
        /// 发送一个 Unicode 标量值（1 或 2 个 UTF-16 码元，成对的代理对）。
        ///
        /// ★ KEYEVENTF_UNICODE 必须与 KEYEVENTF_KEYUP 组合使用：
        ///   按下时 wScan 放 UTF-16 码元、dwFlags=KEYEVENTF_UNICODE；
        ///   抬起时再 OR KEYEVENTF_KEYUP。代理对要 down+up 连续发送，不拆开。
        /// </summary>
        private static bool SendUnicode(string unit)
        {
            for (int i = 0; i < unit.Length; i++)
            {
                for (int phase = 0; phase < 2; phase++)
                {
                    uint flags = KEYEVENTF_UNICODE | (phase == 1 ? KEYEVENTF_KEYUP : 0);
                    var input = new KEYINPUT
                    {
                        type = INPUT_KEYBOARD,
                        u = new INPUTUNION
                        {
                            ki = new KEYBDINPUT
                            {
                                wVk = 0,
                                wScan = unit[i],
                                dwFlags = flags,
                                dwExtraInfo = IntPtr.Zero
                            }
                        }
                    };
                    uint sent = SendInput(1, new[] { input }, Marshal.SizeOf<KEYINPUT>());
                    if (sent != 1)
                    {
                        int err = Marshal.GetLastWin32Error();
                        Log("SendUnicode 失败 index=" + i
                            + " phase=" + phase + " err=" + err);
                        return false;
                    }
                }
            }
            return true;
        }

        /// <summary>按键名 → 虚拟键码。统一走 Services.InputKeys.ParseVk，保证与编辑器词表一致。</summary>
        private static ushort ParseVk(string name) => Services.InputKeys.ParseVk(name);

        private static void MouseButton(string button, bool down)
        {
            button = (button ?? "left").ToLowerInvariant();
            uint flags;
            uint data = 0;
            switch (button)
            {
                case "right": flags = down ? MOUSEEVENTF_RIGHTDOWN : MOUSEEVENTF_RIGHTUP; break;
                case "middle": flags = down ? MOUSEEVENTF_MIDDLEDOWN : MOUSEEVENTF_MIDDLEUP; break;
                case "x1": flags = down ? MOUSEEVENTF_XDOWN : MOUSEEVENTF_XUP; data = XBUTTON1; break;
                case "x2": flags = down ? MOUSEEVENTF_XDOWN : MOUSEEVENTF_XUP; data = XBUTTON2; break;
                default: flags = down ? MOUSEEVENTF_LEFTDOWN : MOUSEEVENTF_LEFTUP; break;
            }
            mouse_event(flags, 0, 0, data, IntPtr.Zero);

            if (down) PressedButtons[button] = true;
            else PressedButtons.TryRemove(button, out _);
        }

        /// <summary>
        /// 兜底释放：**只抬起真正按下过的键**。
        ///
        /// ★ 原来无条件发送 5 个抬起事件（左/右/中/X1/X2）。
        ///   孤立的 RIGHTUP 会让目标窗口弹出右键菜单，孤立的 XUP 会被当成
        ///   "后退/前进"导航 —— 用户实测：每次退出自由视角，各会话桌面都会弹菜单。
        ///   而且这个代理在每个账号会话里都有一个，所以"所有用户都弹"。
        /// </summary>
        private static void ReleaseAllMouseButtons()
        {
            try
            {
                foreach (var kv in PressedButtons)
                {
                    if (!kv.Value) continue;
                    try { MouseButton(kv.Key, false); } catch { }
                }
                PressedButtons.Clear();
            }
            catch { }
        }

        /// <summary>
        /// 兜底释放：遍历「当前按住的键集合」，逐个发 KEYEVENTF_KEYUP。
        ///
        /// ★ 防「摇杆推着时手机断线，角色一直往前跑」：代理与宿主的管道断开
        ///   （ServePipe 退出）或进程退出时，这里把 keydown 期间按住的键全部抬起。
        ///   只抬真正按过的键，不无条件扫全键盘（孤立 KEYUP 可能误触别的窗口）。
        /// </summary>
        private static void ReleaseAllKeys()
        {
            try
            {
                foreach (var kv in PressedKeys)
                {
                    if (!kv.Value) continue;
                    try { SendVk(kv.Key, true); } catch { }
                }
                PressedKeys.Clear();
            }
            catch { }
        }

        /// <summary>
        /// 公开给 Web 直连层调用：网页前端断开时释放按键。
        /// 与管道断开（ServePipe 结束 / Run 结束）的 ReleaseAllMouseButtons/ReleaseAllKeys 同一语义，
        /// 只抬真正按过的键（PressedButtons/PressedKeys），不会误触别的窗口。
        /// </summary>
        public static void ReleaseAllInputs()
        {
            lock (WebInputGate)
            {
                ReleaseAllMouseButtons();
                ReleaseAllKeys();
                WebHeldButtons.Clear();
                WebHeldKeys.Clear();
            }
        }

        /// <summary>在目标会话执行网页输入，成功后通知该会话的采集线程。</summary>
        internal static Response ExecuteWeb(Request req)
        {
            if (!SessionRecorder.RemoteControlEnabled) return Fail("网页远控已关闭");
            string cmd = (req.Cmd ?? "").ToLowerInvariant();
            if (cmd is not ("move" or "moverel" or "wheel" or "down" or "up" or "click" or "noop" or
                "releaseall" or "key" or "keydown" or "keyup" or "text" or "keystate" or "keysync"))
                return Fail("网页输入不支持该操作");
            Volatile.Write(ref _lastWebActivity, Environment.TickCount64);
            var response = ApplyWebInput(req, cmd);
            if (response.Ok && cmd is ("move" or "moverel" or "wheel" or "down" or "up" or "click" or
                "releaseall" or "key" or "keydown" or "keyup" or "text"))
                SessionRecorder.NotifyInputActivity(cmd is "up" or "click" or "releaseall");
            return response;
        }

        private static Response ApplyWebInput(Request req, string cmd)
        {
            if (cmd is not ("down" or "up" or "keydown" or "keyup" or "releaseall"))
                return Execute(req);

            lock (WebInputGate)
            {
                if (cmd == "releaseall")
                {
                    ReleaseWebHeldInputs();
                    return new Response { Ok = true, Message = "网页按键已释放" };
                }

                var response = Execute(req);
                if (!response.Ok) return response;
                if (cmd == "keydown") WebHeldKeys.Add(ParseVk(req.Button));
                else if (cmd == "keyup") WebHeldKeys.Remove(ParseVk(req.Button));
                else if (cmd == "down") WebHeldButtons.Add(req.Button ?? "left");
                else WebHeldButtons.Remove(req.Button ?? "left");
                return response;
            }
        }

        private static void ReleaseWebHeldInputs()
        {
            foreach (string button in WebHeldButtons)
                if (PressedButtons.ContainsKey(button)) MouseButton(button, false);
            WebHeldButtons.Clear();
            foreach (ushort key in WebHeldKeys)
                if (PressedKeys.TryRemove(key, out _)) SendVk(key, true);
            WebHeldKeys.Clear();
        }

        private const int WebIdleReleaseMs = 5000;   // Web 无输入活动超过此值且仍有按键按下 → 释放
        private static Timer? _idleReleaseTimer;

        /// <summary>
        /// 启动「Web 前端断连」看门狗（代理进程级周期任务，非 WPF DispatcherTimer）。
        ///
        /// 为什么需要：网页 /api/input 是**无状态 HTTP POST**，没有持久连接；
        /// 前端刷新/关页/切后台时浏览器未必来得及发出 releaseall（keepalive 也有失败窗口）。
        /// 兜底：当 Web 来源的按键仍在按下且连续 5 秒无 Web 输入活动时，
        /// 判定前端已断开，释放按键。
        /// ★ 只对 Web 来源生效：桌面端（命名管道）长按右键/方向键几秒是正常操作，绝不误释放。
        /// </summary>
        private static void StartIdleReleaseWatchdog()
        {
            if (_idleReleaseTimer != null) return;
            _idleReleaseTimer = new Timer(_ => ReleaseIdleWebInputs(), null, WebIdleReleaseMs, WebIdleReleaseMs);
        }

        internal static void ReleaseIdleWebInputs()
        {
            try
            {
                if (Environment.TickCount64 - Volatile.Read(ref _lastWebActivity) < WebIdleReleaseMs) return;
                lock (WebInputGate)
                {
                    if (WebHeldButtons.Count == 0 && WebHeldKeys.Count == 0) return;
                    if (Environment.TickCount64 - Volatile.Read(ref _lastWebActivity) < WebIdleReleaseMs) return;
                    Log("Web 前端断连看门狗：无输入活动超时，释放按键");
                    ReleaseWebHeldInputs();
                }
            }
            catch { }
        }

        private const int SM_CXSCREEN = 0;
        private const int SM_CYSCREEN = 1;

        private static RelayHotkeyReceiver? _hotkeys;
        private static NamedPipeClientStream? _eventPipe;
        private static StreamWriter? _eventWriter;
        private static System.Collections.Concurrent.BlockingCollection<RelayEvent> AgentEvents
            = new(128);
        private static Task? _eventSender;
        private static int _pendingWindowObservations;
        private static bool _verifiedLogReceiver;

        private static void SendHotkey(string value)
        {
            // 钩子线程只入队，不执行序列化/管道 IO；队列满则丢弃过期通知，不阻塞系统输入。
            bool added = false;
            try { added = AgentEvents.TryAdd(new RelayEvent { Event = "hotkey", Value = value }); } catch { }
            // ★ 入队结果必须记录：以前这里静默丢弃，
            //   出现"代理已命中但宿主收不到"时完全看不出是哪一环断的。
            Log("热键入队 value=" + value + " ok=" + added
                + " writer=" + (_eventWriter != null) + " sender=" + (_eventSender != null));
        }

        private static async Task SendAgentEventsAsync()
        {
            try
            {
                foreach (var message in AgentEvents.GetConsumingEnumerable())
                {
                    try
                    {
                        if (message.Event == "appLog" && !Volatile.Read(ref _verifiedLogReceiver)) continue;
                        if (_eventWriter == null)
                        {
                            if (message.Event != "appLog") Log("代理事件发送跳过：_eventWriter 为空 event=" + message.Event);
                            continue;
                        }
                        await _eventWriter.WriteLineAsync(JsonSerializer.Serialize(message, Json)).ConfigureAwait(false);
                        if (message.Event == "hotkey") Log("热键已写入事件管道 value=" + message.Value);
                    }
                    catch (Exception ex) { if (message.Event != "appLog") Log("热键事件回传异常：" + ex.Message); }
                }
            }
            catch { }
        }

        private static void ObserveProgramWindow(BrokerProgramProtocol.Request request, int pid, long submittedAt, CancellationToken ct)
        {
            if (Interlocked.Increment(ref _pendingWindowObservations) > 4)
            {
                Interlocked.Decrement(ref _pendingWindowObservations);
                return;
            }
            _ = Task.Run(async () =>
            {
                try
                {
                    using var process = Process.GetProcessById(pid);
                    _ = process.SafeHandle;
                    if (process.SessionId != request.SessionId || !string.Equals(process.MainModule?.FileName,
                        request.ExePath, StringComparison.OrdinalIgnoreCase)) return;
                    foreach (int delay in new[] { 0, 50, 100, 200, 400, 800, 1600 })
                    {
                        await Task.Delay(delay, ct).ConfigureAwait(false);
                        process.Refresh();
                        if (process.HasExited) return;
                        IntPtr window = process.MainWindowHandle;
                        if (window == IntPtr.Zero || !IsWindowVisible(window) || !IsWindowEnabled(window)) continue;
                        AgentEvents.TryAdd(new RelayEvent { Event = "programWindow", Value = Path.GetFileName(request.ExePath)
                            + " · PID " + pid + " · " + (long)Stopwatch.GetElapsedTime(submittedAt).TotalMilliseconds + " ms" });
                        return;
                    }
                }
                catch (Exception ex) when (ex is InvalidOperationException or ArgumentException or OperationCanceledException
                    or System.ComponentModel.Win32Exception) { }
                finally { Interlocked.Decrement(ref _pendingWindowObservations); }
            });
        }

        private static readonly StringBuilder LogBuf = new StringBuilder();
        private static readonly Lock LogLock = new();

        private static void Log(string msg)
        {
            string line = DateTime.Now.ToString("HH:mm:ss.fff") + "  " + msg;
            lock (LogLock)
            {
                LogBuf.AppendLine(line);
                if (LogBuf.Length > 20000) LogBuf.Remove(0, LogBuf.Length - 16000);
            }
            // 不在低级钩子回调中打开/重写日志文件。
            SoulLink.Services.ApplicationLog.Write("relay", msg);
        }

        /// <summary>供 SessionSlimmer 等 Services 层在不引用 Relay 内部状态时安静记日志。</summary>
        internal static void LogQuiet(string msg)
        {
            try { Log(msg); } catch { }
        }

        /// <summary>
        /// 代理启动时按环境变量写用户级启动项策略（路径A）。
        ///
        /// ★ 环境变量 SOULLINK_SLIM_EDGE_POLICY：1=应用；0=撤销本工具的策略；缺失时不读取或修改策略。
        /// ★ 写失败静默降级：策略失败绝不能拖垮注入代理，只能记日志。
        /// </summary>
        private static void ApplyStartupUserPolicy()
        {
            try
            {
                string raw = Environment.GetEnvironmentVariable("SOULLINK_SLIM_EDGE_POLICY") ?? "";
                if (raw.Length == 0) { Log("用户级策略：未下发开关，跳过"); return; }
                bool enable = raw != "0";
                SoulLink.Services.EdgeStartupPolicy.ApplyUserPolicy(enable);
                Log("用户级策略：已" + (enable ? "写入禁用" : "删值恢复默认") + "（Edge 预启动/后台）");
            }
            catch (Exception ex)
            {
                Log("用户级策略写入异常（已忽略）：" + ex.Message);
            }
        }

        /// <summary>
        /// 起代理侧的网页直连服务（端口/口令来自主程序投送时下发的环境变量）。
        ///
        /// ★ 参数一律走环境变量，不走命令行：
        ///   命令行会出现在任务管理器/进程列表里，口令写在那儿等于公开。
        /// </summary>
        private static void StartWebDirect()
        {
            try
            {
                string portText = Environment.GetEnvironmentVariable("SOULLINK_WEB_PORT") ?? "";
                if (!int.TryParse(portText, out int port) || port <= 0)
                    int.TryParse(Environment.GetEnvironmentVariable("SOULLINK_WEB_REMOTE_PORT"), out port);
                if (port <= 0)
                {
                    Log("网页直连：未配置端口，跳过");
                    return;
                }

                string token = Environment.GetEnvironmentVariable("SOULLINK_WEB_TOKEN") ?? "";
                string accountId = Environment.GetEnvironmentVariable("SOULLINK_ACCOUNT_ID") ?? "";

                AgentWebServer.Start(port, token, accountId, Log);
            }
            catch (Exception ex) { Log("网页直连启动异常：" + ex.Message); }
        }

        // ── 消息协议 ─────────────────────────────────────────────────────────

        internal sealed record RemoteWebSettings(int Port, string AccountId, string Token, bool AllowNoToken);

        internal sealed class Request
        {
            public string Cmd { get; set; } = "";
            public Guid RecordingId { get; set; }
            public Guid RecordingKey { get; set; }
            public string RecordingOwner { get; set; } = "";
            public string RecordingAccount { get; set; } = "";
            public string RecordingSid { get; set; } = "";
            public long RecordingLogon { get; set; }
            public bool ExportRecording { get; set; }
            public int X { get; set; }
            public int Y { get; set; }
            public int Dx { get; set; }
            public int Dy { get; set; }
            public int Delta { get; set; }
            public string Button { get; set; } = "";
            public int Count { get; set; } = 1;
            public string Hotkey { get; set; } = "";
            public string FullScreenHotkey { get; set; } = "";
            public string ExitFullScreenHotkey { get; set; } = "";
            public bool Trace { get; set; }
            public bool WebInput { get; set; }
            public RemoteWebSettings? RemoteWeb { get; set; }
            public int VideoBitrateKbps { get; set; }
            public int NvencPreset { get; set; }
            public int VbvBufferIncreasePercent { get; set; }
            public int StreamFps { get; set; }
            public int RecordFps { get; set; }
            public int CaptureMode { get; set; }
            public string DropEndpoint { get; set; } = "";
            public string DropUserSid { get; set; } = "";
            public int DropSessionId { get; set; }
            public SessionStillCapture.Request? StillCapture { get; set; }
            public SessionExplorer.BgiRequest? RoleBgi { get; set; }
            public SessionExplorer.RemoteMaskRequest? RemoteMask { get; set; }
            public SessionExplorer.LaunchRequest? Explorer { get; set; }
            public BrokerProgramProtocol.Request? Program { get; set; }
            public BgiSessionLaunch.Bootstrap? BgiLaunch { get; set; }

            /// <summary>
            /// 非 0 表示"先定位到 X,Y 再点击"。
            /// ★ 合并成一条命令是为了省一次往返：RelayClient 是串行请求-响应，
            ///   拆成 move + click 要等两个 RTT（实测每次 45~64ms，双击就 200ms+）。
            /// </summary>
            public int Move { get; set; }
            public LookPointerTarget? LookTarget { get; set; }

            /// <summary>
            /// true = 单向指令：代理执行后**不回写一行回复**，宿主也不等待。
            ///
            /// ★ 用途：moverel 这类高频位移不需要确认，等回复纯属浪费一个 RTT。
            ///   协议对齐保证：宿主每条请求都写一行，代理每条都读一行；
            ///   代理只在非 NoReply 指令后写一行。NoReply 指令双方都不收发额外字节，
            ///   所以下一条指令的回复仍然是它自己的回复，通道不会错位。
            ///
            /// ⚠ 代理端 ServePipe 读到 NoReply 指令后必须跳过 WriteLine，
            ///   否则宿主读到的那行会错位（见 ServePipe 的 continue 分支）。
            /// </summary>
            public bool NoReply { get; set; }
        }

        private sealed class RelayEvent
        {
            public string Event { get; set; } = "";
            public string Value { get; set; } = "";
            [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
            public Services.ApplicationLog.AgentLine? Log { get; set; }
        }

        private static void ForwardApplicationLog(Services.ApplicationLog.AgentLine line)
        {
            // Keep space for incoming hotkeys and control notifications if the reader is slow.
            if (!Volatile.Read(ref _verifiedLogReceiver) || AgentEvents.Count >= 32) return;
            try { AgentEvents.TryAdd(new RelayEvent { Event = "appLog", Log = line }); }
            catch (InvalidOperationException) { }
        }

        internal sealed class Response
        {
            [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
            public bool RecordingJobs { get; set; }
            [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
            public bool RecordingV2 { get; set; }
            [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
            public bool RecordingNotOwned { get; set; }
            [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
            public Guid RecordingKey { get; set; }
            [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
            public RecordingSnapshot? Recording { get; set; }
            [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
            public Guid RecordingId { get; set; }
            [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
            public bool RecordingPending { get; set; }
            public bool Ok { get; set; }
            public string Message { get; set; } = "";
            public int X { get; set; }
            public int Y { get; set; }
            public int ScreenWidth { get; set; }
            public int ScreenHeight { get; set; }
            public int WebPort { get; set; }
            public string Info { get; set; } = "";
            public int SessionId { get; set; }
            public bool Elevated { get; set; }
            public bool DesktopOk { get; set; }
            public bool SoftwareLookSupported { get; set; }
            public string Nonce { get; set; } = "";
            [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
            public string? AppVersion { get; set; }
            public bool StillCapture { get; set; }
            public uint BgiChildPid { get; set; }
            public bool? BgiForegroundConfirmed { get; set; }
            [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
            public long? BgiReadyStartUtcTicks { get; set; }
            public bool ProgramLaunch { get; set; }
            [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
            public bool RemoteMaskSupported { get; set; }
            [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
            public uint RemoteMaskPid { get; set; }
            public bool BgiSessionLaunchSupported { get; set; }
            public bool BgiSessionRunAsAdminSupported { get; set; }
            [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
            public uint ExplorerPid { get; set; }
            [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
            public uint BgiHelperPid { get; set; }
            public BrokerProgramProtocol.Reply? ProgramResult { get; set; }
            /// <summary>通用计数（录制保存时回传帧数等）。</summary>
            public int Count { get; set; }
            public List<string> Windows { get; set; } = new List<string>();
        }

        private static readonly JsonSerializerOptions Json = new JsonSerializerOptions
        {
            PropertyNameCaseInsensitive = true
        };

        // ── 入口 ─────────────────────────────────────────────────────────────

        /// <summary>被 SoulLink.exe 以 --relay 启动时调用。参数：--relay &lt;管道名&gt;</summary>
        public static int Run(string[] args)
        {
            string pipeName = args.Length > 1 ? args[1] : "SoulLink.Relay";
            _deploymentNonce = Services.BrokerArguments.NonceFromArgs(args);

            try { SetProcessDPIAware(); } catch { }
            if (args.Any(a => a == "--require-elevated"))
            {
                using var self = Process.GetCurrentProcess();
                bool guard = args.Contains("--guard-v1");
                string? failure = AgentSecurity.Validate(self.SessionId, _deploymentNonce, out bool pending);
                // RDP can advertise Active before the input desktop is accessible. Never attach before validation.
                for (int retry = 0; guard && pending && retry < 6; retry++)
                {
                    if (retry == 0) Log("守护代理等待输入桌面就绪，错误 5");
                    System.Threading.Thread.Sleep(100 * (retry + 1));
                    failure = AgentSecurity.Validate(self.SessionId, _deploymentNonce, out pending);
                    if (failure == null) Log($"守护代理输入桌面已就绪，重试 {retry + 1} 次");
                }
                if (failure != null) { Log("拒绝启动：" + failure); return 5; }
            }

            if (args.Contains("--guard-v1"))
            {
                if (!args.Contains("--require-elevated")) return 5;
                return RunGuardAsync(pipeName, _deploymentNonce!).GetAwaiter().GetResult();
            }

            Log("relay 启动 pid=" + Process.GetCurrentProcess().Id + " pipe=" + pipeName
                + " session=" + Process.GetCurrentProcess().SessionId);

            // ★★ 3.3.x：代理启动时写当前会话（本账号）的用户级策略 ★★
            //
            //   宿主挂载已登录用户的 NTUSER.DAT 会因文件被独占而失败，所以
            //   class=User 的策略（Edge 预启动/后台）改由**代理**在目标会话内
            //   直接写自己的 HKCU —— 天然就是目标账号，绕开挂载死结（路径A）。
            //   是否执行由主程序投送时的环境变量 SOULLINK_SLIM_EDGE_POLICY 决定；
            //   写失败静默降级，绝不阻塞代理进入注入循环。
            ApplyStartupUserPolicy();

            // ★★ 3.3.5：网页直连代理 ★★
            //
            //   用户要求：「网页端尽量隔离主客户端」「模拟按键也有独立出来」。
            //   这里让代理自己开一个 HTTP 监听，网页直接连它取画面/录像/注入按键，
            //   主程序完全不参与流量（只提供"账号 → 端口"的映射表）。
            //
            //   端口和口令由主程序投送时通过环境变量下发（见 RelayClient.CaptureEnv）。
            //   账号远控关闭时使用保留端口，等宿主开启该账号后再允许访问。
            StartWebDirect();
            StartIdleReleaseWatchdog();

            _hotkeys = new RelayHotkeyReceiver(SendHotkey, Log);
            try
            {
                var eventPipe = new NamedPipeClientStream(".", pipeName + "_Events", PipeDirection.Out, PipeOptions.Asynchronous);
                eventPipe.Connect(3000);
                _eventPipe = eventPipe;
                _eventWriter = new StreamWriter(eventPipe, new UTF8Encoding(false), 4096, leaveOpen: true) { AutoFlush = true };
                _eventSender = Task.Run(SendAgentEventsAsync);
                Log("热键事件管道已连接");
            }
            catch (Exception ex) { Log("热键事件管道连接失败：" + ex.Message); }

            var stop = new ManualResetEventSlim(false);
            Console.CancelKeyPress += (_, e) => { e.Cancel = true; stop.Set(); };

            // ★★ 3.2.8：录屏由**用户在设置里按账号开启**，不在代理里无条件自动开始 ★★
            //
            //   用户明确纠正：
            //     「我不是说在 RDP 通用设置里增加选项吗？指定的用户开启。」
            //   所以代理启动时**不自动录**，等主程序下发 record 命令才开始。
            //
            //   ★ 生命周期语义（用户纠正过）：
            //     代理活 → 录；代理断开 → 停。
            //     断开就没有画面可言，不搞"脱离宿主继续录"。
            //
            //   ★ 只会录制**设置里勾选的账号**：主程序按配置决定要不要给这个会话
            //     下发 record 命令，代理本身不做账号判断。

            int idleRounds = 0;
            AppDomain.CurrentDomain.ProcessExit += (_, __) => { ReleaseAllMouseButtons(); ReleaseAllKeys(); };
            while (!stop.IsSet)
            {
                try
                {
                    using (var pipe = new NamedPipeClientStream(".", pipeName, PipeDirection.InOut, PipeOptions.None))
                    {
                        // 第一次连不上的话快速失败，交给宿主重试
                        pipe.Connect(3000);
                        _traceRelaySw = Stopwatch.StartNew();
                        Volatile.Write(ref _verifiedLogReceiver, CanForwardApplicationLog(pipe));
                        ApplicationLog.AgentLineWrittenOutsideHost += ForwardApplicationLog;
                        Log("已连上宿主管道");
                        InputTrace.Write("AGENT_CONNECT", "已连上宿主管道 pid=" + Process.GetCurrentProcess().Id
                            + " 会话=" + Process.GetCurrentProcess().SessionId + " 管道=" + pipeName);
                        idleRounds = 0;
                        try { ServePipe(pipe, pipeName, stop); }
                        finally
                        {
                            ApplicationLog.AgentLineWrittenOutsideHost -= ForwardApplicationLog;
                            Volatile.Write(ref _verifiedLogReceiver, false);
                        }
                        break; // 宿主消失后不保留孤儿代理和输入状态。
                    }
                }
                catch (TimeoutException)
                {
                    idleRounds++;
                    if (idleRounds > 40) { Log("连不上宿主，退出"); break; }
                    Thread.Sleep(500);
                }
                catch (Exception ex)
                {
                    Log("管道异常：" + ex.Message);
                    Thread.Sleep(500);
                }
            }

            InputTrace.Write("AGENT_EXIT", "relay 退出 pid=" + Process.GetCurrentProcess().Id
                + " 会话=" + Process.GetCurrentProcess().SessionId
                + " 握手后存活=" + _traceRelaySw.ElapsedMilliseconds + "ms");
            // ★ 代理退出前收掉录制线程：断开就没有画面，不该留孤儿线程
            try { SessionRecorder.Shutdown(); } catch { }
            ReleaseAllMouseButtons();
            ReleaseAllKeys();
            try { _hotkeys?.Dispose(); } catch { }
            _hotkeys = null;
            AgentEvents.CompleteAdding();
            try { _eventWriter?.Dispose(); } catch { }
            try { _eventPipe?.Dispose(); } catch { }
            _eventWriter = null;
            _eventPipe = null;
            Log("relay 退出");
            return 0;
        }

        private static bool CanForwardApplicationLog(NamedPipeClientStream commandPipe)
        {
            try
            {
                if (_eventPipe is not { IsConnected: true } events
                    || !BgiQueuePipe.GetNamedPipeServerProcessId(events.SafePipeHandle, out uint eventPid)
                    || !BgiQueuePipe.GetNamedPipeServerProcessId(commandPipe.SafePipeHandle, out uint commandPid)
                    || eventPid != commandPid || commandPid == 0) return false;

                // Auto-deployment supplies the desktop PID independently of the named pipes.
                if (uint.TryParse(Environment.GetEnvironmentVariable(ApplicationLog.AgentHostEnvironmentVariable), out uint expected))
                    return expected == commandPid;

                // Manual launch can use the main executable shipped beside this copy of the agent.
                using var host = Process.GetProcessById(checked((int)commandPid));
                string? image = host.MainModule?.FileName;
                return image is not null && string.Equals(image, Path.Combine(AppIdentity.ExeDir, AppIdentity.Name + ".exe"),
                    StringComparison.OrdinalIgnoreCase);
            }
            catch (Exception ex) when (ex is InvalidOperationException or ArgumentException or System.ComponentModel.Win32Exception)
            {
                return false;
            }
        }

        // ★ 临时诊断（交接文档 4.1 取证）：记录从"连上宿主"到"被断开"的真实时长。
        private static Stopwatch _traceRelaySw = Stopwatch.StartNew();
        private static int _traceCmdCount;

        private static void ServePipe(NamedPipeClientStream pipe, string pipeName, ManualResetEventSlim stop)
        {
            var reader = new StreamReader(pipe, new UTF8Encoding(false), false, 4096, leaveOpen: true);
            var writer = new StreamWriter(pipe, new UTF8Encoding(false), 4096, leaveOpen: true) { AutoFlush = true };
            using var relayLifetime = new CancellationTokenSource();
            using var recordings = new RecordingJobs(relayLifetime.Token);
            if (!BgiQueuePipe.GetNamedPipeServerProcessId(pipe.SafePipeHandle, out uint hostPid)) hostPid = 0;

            while (!stop.IsSet)
            {
                string? line = null;
                try { line = reader.ReadLine(); }
                catch (Exception rex)
                {
                    InputTrace.Write("AGENT_PIPE_ERR", "读管道异常 pid=" + Process.GetCurrentProcess().Id
                        + " 会话=" + Process.GetCurrentProcess().SessionId + " 异常=" + rex.GetType().Name + " " + rex.Message);
                    break;
                }
                if (line == null)
                {
                    InputTrace.Write("AGENT_EOF", "宿主关掉了管道（EOF）pid=" + Process.GetCurrentProcess().Id
                        + " 会话=" + Process.GetCurrentProcess().SessionId + " 握手后存活=" + _traceRelaySw.ElapsedMilliseconds + "ms");
                    break;
                }
                if (line.Length == 0) continue;
                // 降温：自由视角/探测期间指令会连着来，只记前若干条与收尾指令，避免日志被刷爆。
                bool traceAlways = line.IndexOf("releaseall", StringComparison.OrdinalIgnoreCase) >= 0
                                || line.IndexOf("\"exit\"", StringComparison.OrdinalIgnoreCase) >= 0;
                if (traceAlways || _traceCmdCount < 30)
                {
                    if (!traceAlways) _traceCmdCount++;
                    InputTrace.Write("AGENT_RECV_CMD", "收到指令 pid=" + Process.GetCurrentProcess().Id
                        + " cmd=" + (line.Contains("\"remoteControl\"", StringComparison.OrdinalIgnoreCase) ? "remoteControl"
                            : line.Contains("\"roleBgiStart", StringComparison.Ordinal) ? SessionExplorer.BgiCommand
                            : line.Contains("\"" + SessionExplorer.RemoteMaskCommand + "\"", StringComparison.Ordinal) ? SessionExplorer.RemoteMaskCommand
                            : line.Contains("\"launchProgram\"", StringComparison.Ordinal) ? "launchProgram"
                            : line.Contains("\"sessionBgiLaunch\"", StringComparison.Ordinal) ||
                              line.Contains("\"sessionBgiLaunchRunAsV1\"", StringComparison.Ordinal) ? BgiSessionLaunch.Command
                            : line.Contains("\"sessionExplorerPath\"", StringComparison.Ordinal) ? SessionExplorer.Command
                            : line.Contains("\"" + SessionStillCapture.Command + "\"", StringComparison.Ordinal) ? SessionStillCapture.Command
                            : line.Contains("\"save", StringComparison.OrdinalIgnoreCase) ? "save"
                            : line.Contains("\"recording", StringComparison.OrdinalIgnoreCase) ? "recording"
                            : (line.Length > 120 ? line.Substring(0, 120) : line))
                        + " 握手后=" + _traceRelaySw.ElapsedMilliseconds + "ms");
                }

                Response resp;
                bool noReply = false;
                bool exiting = false;
                try
                {
                    var req = JsonSerializer.Deserialize<Request>(line, Json);
                    if (req == null) resp = Fail("空指令");
                    else if (req.WebInput) resp = ExecuteWeb(req);
                    else if (req.Cmd == "ping" && !req.NoReply)
                    {
                        resp = Execute(req);
                        recordings.Negotiate(req, resp, hostPid);
                    }
                    else if (req.Cmd is "saveStartV1" or "saveStatusV1" or "saveCancelV1"
                        or "continuousStartV2" or "continuousStatusV2" or "continuousStopV2")
                        resp = recordings.Handle(req);
                    else if (req.Cmd is SessionExplorer.BgiCommand or SessionExplorer.PreviousBgiCommand &&
                        req.RoleBgi is { } roleBgi && !req.NoReply)
                    {
                        // The deployment supplies the desktop PID independently of this named pipe.
                        if (hostPid == 0 || _deploymentNonce is not { Length: 32 } ||
                            !uint.TryParse(Environment.GetEnvironmentVariable(ApplicationLog.AgentHostEnvironmentVariable),
                                out uint deployedHost) || hostPid != deployedHost)
                            resp = Fail("无法核实角色代理绑定的桌面宿主。");
                        else
                        {
                            try
                            {
                                var (pid, foreground, readyStart) = SessionExplorer.RunRoleBgi(roleBgi, relayLifetime.Token);
                                if (foreground is { } activation)
                                    ApplicationLog.Write("BGI", $"角色启动 PID {pid} · 前台确认 {activation.Confirmed} · {activation.Diagnostic}");
                                resp = new Response
                                {
                                    // Keep V4 Ok strict for older hosts. A positive stamp attests
                                    // window readiness independently of the focus request.
                                    Ok = roleBgi.CheckOnly || foreground is { Confirmed: true },
                                    Info = req.Cmd, BgiChildPid = pid,
                                    BgiReadyStartUtcTicks = readyStart,
                                    BgiForegroundConfirmed = foreground?.Confirmed,
                                    Message = foreground is { Confirmed: false } failed
                                        ? $"BetterGI 已创建（PID {pid}），未确认窗口取得前台。{failed.Diagnostic}" : ""
                                };
                            }
                            catch (SessionExplorer.BgiReadinessException ex) { resp = Fail(ex.Message); }
                            catch (System.ComponentModel.Win32Exception ex) when (ex.NativeErrorCode == 740)
                            { resp = Fail("当前角色代理的令牌无法启动要求提权的 BetterGI（Windows 740）。"); }
                            catch (System.ComponentModel.Win32Exception ex) { resp = Fail($"目标会话启动失败（Windows {ex.NativeErrorCode}）。"); }
                            catch (Exception ex) when (ex is UnauthorizedAccessException or InvalidOperationException or IOException)
                            { resp = Fail("无法核实角色代理的启动权限或 BetterGI 文件。"); }
                        }
                    }
                    else if (req.Cmd == SessionExplorer.RemoteMaskCommand)
                    {
                        uint child = 0;
                        if (!req.NoReply && req.RemoteMask is { } mask && _deploymentNonce is { Length: 32 })
                        {
                            try { child = SessionExplorer.StartRemoteMask(mask, hostPid, relayLifetime.Token); }
                            catch (System.ComponentModel.Win32Exception ex)
                            { ApplicationLog.Write("RDP", $"角色代理无法启动遮罩助手（Windows {ex.NativeErrorCode}）"); }
                            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or
                                InvalidOperationException or System.Security.SecurityException)
                            { ApplicationLog.Write("RDP", $"角色代理无法核验遮罩助手（{ex.GetType().Name}）"); }
                        }
                        resp = child == 0 ? Fail("角色代理未能核验或启动遮罩助手。")
                            : new Response { Ok = true, Info = SessionExplorer.RemoteMaskCommand, RemoteMaskPid = child };
                    }
                    else if (req.Cmd == "launchProgram" && req.Program is { } program)
                    {
                        long submittedAt = Stopwatch.GetTimestamp();
                        using var process = Process.GetCurrentProcess();
                        var result = hostPid != 0 && !string.IsNullOrEmpty(_deploymentNonce)
                            && Environment.IsPrivilegedProcess && process.SessionId == program.SessionId
                            ? BrokerProgramProtocol.RequestFromAgentAsync(program with { HostPid = hostPid, Nonce = _deploymentNonce },
                                relayLifetime.Token).GetAwaiter().GetResult()
                            : new BrokerProgramProtocol.Reply(program.Id, BrokerProgramProtocol.Denied, "本机已登记代理不可用。");
                        resp = new Response { Ok = result.Code == BrokerProgramProtocol.Launched, ProgramResult = result };
                        if (resp.Ok && program.Operation == BrokerProgramProtocol.StartCommand)
                            ObserveProgramWindow(program, result.Pid, submittedAt, relayLifetime.Token);
                    }
                    else if (req.Cmd == SessionStillCapture.Command && req.StillCapture is { } capture && !req.NoReply)
                    {
                        bool started = SessionStillCapture.TryStart(pipeName, hostPid, capture, relayLifetime.Token);
                        resp = started ? new Response { Ok = true } : Fail("目标会话无法受理截图，或已有截图正在进行。");
                    }
                    else if (string.Equals(req.Cmd, RdpFileDropProtocol.PreviewCommand, StringComparison.OrdinalIgnoreCase))
                    {
                        bool started = RdpFileDropReceiver.TryStart(pipeName, hostPid, req.DropEndpoint, req.DropSessionId,
                            req.DropUserSid, req.X, req.Y, relayLifetime.Token);
                        resp = started ? new Response { Ok = true } : Fail("目标会话已有拖放任务或文件通道不可用。");
                        resp.Info = RdpFileDropProtocol.PreviewCommand;
                    }
                    else if (string.Equals(req.Cmd, "rdpFileDrop", StringComparison.OrdinalIgnoreCase))
                        resp = Fail("请更新主程序，以在发送前确认拖放目录。");
                    else if (req.Cmd == SessionExplorer.Command && req.Explorer is { } explorer && !req.NoReply)
                    {
                        uint child = SessionExplorer.StartInCurrentDesktop(AppIdentity.ResolveSelfExe(), explorer, hostPid);
                        resp = child == 0 ? Fail("无法核实目标 Windows 会话。")
                            : new Response { Ok = true, Info = SessionExplorer.Command, ExplorerPid = child };
                    }
                    else if (req.Cmd is BgiSessionLaunch.Command or BgiSessionLaunch.RunAsCommand &&
                        req.BgiLaunch is { } bgi && !req.NoReply)
                    {
                        if (req.Cmd != BgiSessionLaunch.RelayCommand(bgi.RunAsAdmin))
                            resp = Fail(BgiSessionLaunch.RunAsUnsupported);
                        else
                        {
                            uint child = BgiSessionLaunch.StartHelper(AppIdentity.ResolveSelfExe(), bgi, hostPid, _deploymentNonce);
                            resp = child == 0 ? Fail(BgiSessionLaunch.Unavailable)
                                : new Response { Ok = true, Info = req.Cmd, BgiHelperPid = child };
                        }
                    }
                    else resp = Execute(req);
                    noReply = req != null && req.NoReply;
                    exiting = resp.Ok && req?.Cmd == "exit";
                }
                catch (Exception ex)
                {
                    resp = Fail("执行异常：" + ex.Message);
                }

                // ★ NoReply 指令：代理不回写任何字节，宿主也不等。
                //   若这里照常 WriteLine，宿主读到的行会错位（宿主根本没在等这一行）。
                if (!noReply)
                {
                    try { writer.WriteLine(JsonSerializer.Serialize(resp, Json)); }
                    catch { break; }
                }
                if (exiting) break;
            }

            relayLifetime.Cancel();
            ReleaseAllMouseButtons();
            ReleaseAllKeys();
            Log("宿主断开，已释放鼠标和键盘");
        }

        private static Response Fail(string message) => new Response { Ok = false, Message = message };

        private static Response RecordingResponse(SessionRecorder.RecordingResult result, int sid, Guid id = default)
            => new() { Ok = result.Ok, Message = result.Message, Info = result.Directory,
                Count = result.Frames, SessionId = sid, RecordingId = id };

        // Only the verified command connection can access its jobs. Never write unsolicited replies
        // to the line-oriented command stream. The reader remains available for input and pings.
        private sealed class RecordingJobs(CancellationToken lifetime) : IDisposable
        {
            private sealed class Job(CancellationTokenSource deadline)
            {
                internal readonly CancellationTokenSource Deadline = deadline;
                internal readonly TaskCompletionSource Authorize = new(TaskCreationOptions.RunContinuationsAsynchronously);
                internal Task<SessionRecorder.RecordingResult> Result = null!;
            }
            private readonly Dictionary<Guid, Job> _jobs = new();
            private readonly Queue<(long At, RecordingSnapshot Result)> _recent = new();
            private bool _handshakeSeen;
            private Guid _key;
            private long _login;
            private string _account = "";
            private Guid _current;
            private string _owner = "";
            private int _session;

            // Bind only the first handshake on this command pipe. A generic SendAsync("ping")
            // later on must never disclose the recording key or replace its account binding.
            internal void Negotiate(Request request, Response pong, uint hostPid)
            {
                pong.RecordingV2 = true;
                if (_handshakeSeen) return;
                _handshakeSeen = true;
                if (hostPid == 0 || string.IsNullOrWhiteSpace(request.RecordingAccount) ||
                    request.RecordingLogon <= 0 || string.IsNullOrEmpty(request.RecordingSid)) return;
                if (_deploymentNonce != null)
                {
                    if (!SessionStillCapture.IsLaunchHost(hostPid) ||
                        request.RecordingAccount != Environment.GetEnvironmentVariable(SessionStillCapture.AccountEnvironment))
                        return;
                }
                else if (!Volatile.Read(ref _verifiedLogReceiver)) return;
                using var identity = System.Security.Principal.WindowsIdentity.GetCurrent();
                if (identity.User?.Value != request.RecordingSid || pong.SessionId <= 0 ||
                    WtsSessionQuery.ReadIdentity(pong.SessionId)?.LogonTime != request.RecordingLogon) return;
                _session = pong.SessionId;
                _login = request.RecordingLogon;
                _account = request.RecordingAccount;
                pong.RecordingKey = _key = Guid.NewGuid();
            }

            private Response Continuous(Request request, int sid)
            {
                if (request.NoReply || request.WebInput || lifetime.IsCancellationRequested ||
                    _key == Guid.Empty || request.RecordingKey != _key || request.RecordingAccount != _account ||
                    sid != _session || WtsSessionQuery.ReadIdentity(sid)?.LogonTime != _login)
                    return Fail("持续录制授权或登录会话已变更");
                return HandleAuthorizedContinuous(request, sid);
            }

            // Only called by this pipe's serial reader after validating its login and key.
            private Response HandleAuthorizedContinuous(Request request, int sid)
            {
                Guid id = request.RecordingId;
                string owner = request.RecordingOwner;
                if (request.Cmd != "continuousStatusV2" && (id == Guid.Empty || string.IsNullOrWhiteSpace(owner)))
                    return Fail("缺少持续录制任务编号或归属");
                long now = Environment.TickCount64;
                while (_recent.TryPeek(out var first) && now - first.At >= 120000) _recent.Dequeue();

                Response Receipt(RecordingSnapshot snapshot) => new() { Ok = snapshot.Ok,
                    Message = snapshot.Message, SessionId = sid, RecordingId = snapshot.RecordingId, Recording = snapshot };
                Response NotOwned() => new() { Message = "录制任务已变更或不属于当前操作",
                    SessionId = sid, RecordingId = id, RecordingNotOwned = true };

                RecordingSnapshot state;
                if (request.Cmd == "continuousStartV2")
                {
                    if (request.X is < 0 or > 600 || request.Delta is < 1 or > 86400)
                        return Fail("持续录制时长超出范围");
                    var previous = SessionRecorder.RecordingStatus(sid);
                    if (previous.RecordingId == id || _recent.Any(entry => entry.Result.RecordingId == id))
                        return Fail("该录制任务编号已使用");
                    // If A is still finalizing, do not let it finish between this snapshot
                    // and StartContinuous(B) and thereby lose its final result.
                    if (previous.Active) return Fail("已有持续录制任务，请先停止并等待保存完成");
                    state = SessionRecorder.StartContinuous(id, owner, request.Button, request.Hotkey,
                        request.X, request.Delta, sid);
                    if (!state.Ok) return Fail(state.Message);
                    if (_current != Guid.Empty && previous.RecordingId == _current && previous.Owner == _owner &&
                        previous.State is "completed" or "failed")
                    {
                        if (_recent.Count >= 16) _recent.Dequeue();
                        _recent.Enqueue((now, previous));
                    }
                    _current = id;
                    _owner = owner;
                }
                else if (request.Cmd == "continuousStopV2")
                {
                    if (id != _current || owner != _owner) return NotOwned();
                    if (request.Delta is < 0 or > 600) return Fail("延迟停止时长超出范围");
                    state = SessionRecorder.StopContinuous(id, owner, request.Delta, sid);
                }
                else if (request.Cmd == "continuousStatusV2")
                {
                    if (id != Guid.Empty && (id != _current || owner != _owner))
                    {
                        foreach (var entry in _recent)
                            if (entry.Result.RecordingId == id && entry.Result.Owner == owner) return Receipt(entry.Result);
                        return NotOwned();
                    }
                    state = SessionRecorder.RecordingStatus(sid);
                    // A guard can outlive its previous command pipe. Never return another
                    // attachment's directory, label, owner or terminal receipt to the new host.
                    if (state.RecordingId != Guid.Empty && _current == Guid.Empty)
                        state = new() { Ok = true, BufferEnabled = state.BufferEnabled,
                            BufferedSeconds = state.BufferedSeconds, KeepSeconds = state.KeepSeconds };
                }
                else return Fail("未知的持续录制请求");
                if (state.RecordingId != _current || (_current != Guid.Empty && state.Owner != _owner))
                    return Fail("录制任务回执与当前连接不符");
                return Receipt(state);
            }

            internal Response Handle(Request request)
            {
                using var process = Process.GetCurrentProcess();
                int sid = process.SessionId;
                if (request.Cmd is "continuousStartV2" or "continuousStatusV2" or "continuousStopV2")
                    return Continuous(request, sid);
                Guid id = request.RecordingId;
                if (id == Guid.Empty || request.NoReply || request.WebInput || lifetime.IsCancellationRequested ||
                    request.Cmd is not ("saveStartV1" or "saveStatusV1" or "saveCancelV1"))
                    return Fail("录像请求无效");
                if (request.Cmd == "saveStartV1")
                {
                    foreach (var entry in _jobs.Where(x => x.Value.Result.IsCompleted &&
                        x.Value.Deadline.IsCancellationRequested).ToArray())
                    {
                        _jobs.Remove(entry.Key);
                        entry.Value.Deadline.Dispose();
                    }
                    if (_jobs.ContainsKey(id) || _jobs.Count >= 4) return Fail("已有录像任务，请稍后再试");
                    if (request.X is < 1 or > 600 || request.Delta is < 0 or > 600)
                        return Fail("录像时长超出范围");
                    var item = new Job(CancellationTokenSource.CreateLinkedTokenSource(lifetime));
                    item.Deadline.CancelAfter(TimeSpan.FromSeconds(request.Delta + 60));
                    item.Result = SessionRecorder.SaveRecordingAsync(request.Button, request.Hotkey,
                        request.X, request.Delta, sid, item.Authorize.Task, item.Deadline.Token);
                    _jobs.Add(id, item);
                }
                if (!_jobs.TryGetValue(id, out var job)) return Fail("录像任务已过期或不存在");
                if (request.Cmd == "saveCancelV1") job.Deadline.Cancel();
                if (request.Cmd == "saveStatusV1" && request.ExportRecording) job.Authorize.TrySetResult();
                if (!job.Result.IsCompleted)
                    return new() { Ok = true, SessionId = sid, RecordingId = id, RecordingPending = true };
                _jobs.Remove(id);
                job.Deadline.Dispose();
                return RecordingResponse(job.Result.GetAwaiter().GetResult(), sid, id);
            }

            public void Dispose()
            {
                foreach (var job in _jobs.Values)
                {
                    job.Deadline.Cancel();
                    job.Deadline.Dispose();
                }
                _jobs.Clear();
                _recent.Clear();
                if (_current != Guid.Empty) SessionRecorder.EndContinuousOnDisconnect(_session);
            }
        }

        // ★ shot 后台执行的串行锁：防止两张截图并发写同一时间戳目录（AUDIT-20261124-17）。
        private static readonly object _shotGate = new();

        // ── 指令实现 ─────────────────────────────────────────────────────────

        // Only a confirmed hidden pointer needs a supplemental game delta.
        // Visible, suppressed and unreadable pointers stay on Windows RDP's native path.
        internal static bool NeedsSoftwareLook(bool known, int flags) => known && flags == 0;

        private static bool AlignLookPointer(Request req)
        {
            if (req.WebInput || req.LookTarget is not { } target) return true;
            var cursor = new BitBltCapture.CURSORINFO { cbSize = Marshal.SizeOf<BitBltCapture.CURSORINFO>() };
            if (!BitBltCapture.GetCursorInfo(ref cursor)) return true;
            return target.Align((cursor.flags & BitBltCapture.CURSOR_SHOWING) != 0,
                GetSystemMetrics(SM_CXSCREEN), GetSystemMetrics(SM_CYSCREEN), SetCursorPos);
        }

        internal static Response Execute(Request req)
        {
            switch ((req.Cmd ?? "").ToLowerInvariant())
            {
                case "hotkey":
                    try
                    {
                        string message = _hotkeys?.Configure(req.Hotkey, req.FullScreenHotkey,
                            req.ExitFullScreenHotkey, req.Trace) ?? "接收器未启动";
                        return new Response { Ok = message == "已安装" || message.StartsWith("鼠标") || message == "配置已排队", Message = message };
                    }
                    catch (Exception ex) { return Fail("配置热键失败：" + ex.Message); }

                case "noop":
                    // Web 心跳只刷新活动时间。
                    return new Response { Ok = true, Message = "noop" };

                case "ping":
                    bool supportsBgiLaunch = BgiSessionLaunch.IsHelperImage(Environment.ProcessPath) &&
                        (!Environment.IsPrivilegedProcess || _deploymentNonce is { Length: 32 });
                    return new Response
                    {
                        Ok = true,
                        Message = "pong",
                        SessionId = Process.GetCurrentProcess().SessionId,
                        Elevated = Environment.IsPrivilegedProcess,
                        DesktopOk = AgentSecurity.Validate(Process.GetCurrentProcess().SessionId, _deploymentNonce) == null,
                        Nonce = _deploymentNonce ?? "",
                        AppVersion = typeof(RelayAgent).Assembly.GetName().Version?.ToString(3),
                        SoftwareLookSupported = true,
                        StillCapture = true,
                        RecordingJobs = true,
                        ProgramLaunch = Environment.IsPrivilegedProcess && !string.IsNullOrEmpty(_deploymentNonce),
                        RemoteMaskSupported = _deploymentNonce is { Length: 32 } &&
                            !string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable(SessionStillCapture.AccountEnvironment)),
                        BgiSessionLaunchSupported = supportsBgiLaunch,
                        BgiSessionRunAsAdminSupported = supportsBgiLaunch,
                        ScreenWidth = GetSystemMetrics(SM_CXSCREEN),
                        ScreenHeight = GetSystemMetrics(SM_CYSCREEN),
                        Info = "pid=" + Process.GetCurrentProcess().Id + " session=" + Process.GetCurrentProcess().SessionId
                    };

                case "cursor":
                    GetCursorPos(out POINT p0);
                    return new Response
                    {
                        Ok = true,
                        X = p0.X,
                        Y = p0.Y,
                        ScreenWidth = GetSystemMetrics(SM_CXSCREEN),
                        ScreenHeight = GetSystemMetrics(SM_CYSCREEN)
                    };

                case "inputready":
                    using (var process = Process.GetCurrentProcess())
                    {
                        int sessionId = process.SessionId;
                        bool ready = AgentSecurity.InputDesktopReady(sessionId) && GetCursorPos(out _);
                        return new Response
                        {
                            Ok = ready, SessionId = sessionId, DesktopOk = ready,
                            ScreenWidth = GetSystemMetrics(SM_CXSCREEN), ScreenHeight = GetSystemMetrics(SM_CYSCREEN),
                            Message = ready ? "就绪" : "当前没有可交互的输入桌面"
                        };
                    }

                // 绝对定位：点击/悬停都走这个
                case "move":
                    {
                        bool ok = SetCursorPos(req.X, req.Y);
                        GetCursorPos(out POINT p1);
                        return new Response
                        {
                            Ok = ok, X = p1.X, Y = p1.Y,
                            Message = ok ? ("已定位到 " + p1.X + "," + p1.Y) : "SetCursorPos 失败",
                            ScreenWidth = GetSystemMetrics(SM_CXSCREEN),
                            ScreenHeight = GetSystemMetrics(SM_CYSCREEN)
                        };
                    }

                // 相对位移：转游戏视角（游戏读 Raw Input，只有这个有用）
                case "lookrel":
                    {
                        if (req.WebInput || !req.NoReply) return Fail("仅支持本机会话的单向视角输入");
                        var cursor = new BitBltCapture.CURSORINFO { cbSize = Marshal.SizeOf<BitBltCapture.CURSORINFO>() };
                        if (!NeedsSoftwareLook(BitBltCapture.GetCursorInfo(ref cursor), cursor.flags))
                            return RelativeMoveSent;
                        goto case "moverel";
                    }

                case "moverel":
                    {
                        // ★ 原注释「大位移一次性给会被系统截断」经查证**不成立**：
                        //   MOUSEINPUT.dx/dy 是 LONG（32 位带符号），微软文档没有
                        //   任何"超过 N 像素被截断"的说明。文档明确的副作用只有
                        //   **指针加速**（相对位移按系统指针速度放大，最多 ×4），
                        //   方向与"截断"恰好相反。原实现的拆段 + if(steps>4) Sleep(6)
                        //   会给 20 段注入引入约 120ms 的人工延迟，是转视角手感的
                        //   最大单一延迟源，直接去掉。
                        //
                        //   保留单段直发：mouse_event 相对位移经系统"指针速度"加速，
                        //   与真实鼠标一致，游戏读 Raw Input 得到完整增量。
                        int totalDx = req.Dx, totalDy = req.Dy;
                        mouse_event(MOUSEEVENTF_MOVE, totalDx, totalDy, 0, IntPtr.Zero);
                        // Use the same injection as interactive relative input. The
                        // one-way free-look pipe has no consumer for a cursor readback.
                        if (req.NoReply && !req.WebInput) return RelativeMoveSent;

                        // ★ 不再做"贴边回中"。
                        //   原实现：远端光标一旦贴边就 SetCursorPos 到屏幕中心。
                        //   游戏看到光标位置突变，表现为"画面被猛地拽一下" —— 快速移动时最明显。
                        //   这与"给游戏真实鼠标数据"的原则冲突，已移除。
                        GetCursorPos(out POINT pNow);

                        return new Response
                        {
                            Ok = true,
                            X = pNow.X,
                            Y = pNow.Y,
                            Message = "相对移动 " + totalDx + "," + totalDy
                        };
                    }

                case "click":
                    {
                        // ★ Move=1：在同一条命令里先定位再点，省一次往返。
                        if (req.Move != 0) SetCursorPos(req.X, req.Y);

                        int count = req.Count <= 0 ? 1 : Math.Min(req.Count, 5);
                        for (int i = 0; i < count; i++)
                        {
                            MouseButton(req.Button, true);
                            Thread.Sleep(18);
                            MouseButton(req.Button, false);
                            if (i + 1 < count) Thread.Sleep(90);
                        }
                        GetCursorPos(out POINT pc);
                        return new Response { Ok = true, X = pc.X, Y = pc.Y, Message = (req.Button ?? "left") + " 点击 x" + count };
                    }

                // 按下/抬起分开控制：转视角时要「按住右键 + 相对移动 + 松开」
                // ★ 2026-11-24 修复（AUDIT-20261124-17）：req.Move!=0 时先定位再按键，
                //   让 up 的最终落点与松手位置一致（Move 由 AgentWebServer 对带坐标的 down/up 置 1）。
                case "down":
                    if (req.Move != 0) SetCursorPos(req.X, req.Y);
                    else if (!AlignLookPointer(req)) return Fail("自由视角点击位置已失效");
                    MouseButton(req.Button, true);
                    return new Response { Ok = true, Message = (req.Button ?? "left") + " 按下" };

                case "up":
                    if (req.Move != 0) SetCursorPos(req.X, req.Y);
                    else AlignLookPointer(req); // Always release, even across a resolution change.
                    MouseButton(req.Button, false);
                    return new Response { Ok = true, Message = (req.Button ?? "left") + " 抬起" };

                case "releaseall":
                    ReleaseAllMouseButtons();
                    ReleaseAllKeys();
                    return new Response { Ok = true, Message = "全部鼠标/键盘按键已释放" };

                case "wheel":
                    {
                        int delta = req.Delta == 0 ? 120 : req.Delta;
                        mouse_event(MOUSEEVENTF_WHEEL, 0, 0, unchecked((uint)delta), IntPtr.Zero);
                        return new Response { Ok = true, Message = "滚轮 " + delta };
                    }

                // ★ 模拟按键（自动化流程用）。
                //   req.Button 字段复用为"按键名"，支持单键（F12）和组合（Ctrl+A）。
                case "key":
                    {
                        string spec = req.Button ?? "";
                        if (string.IsNullOrWhiteSpace(spec)) return Fail("缺少按键");

                        int times = Math.Max(1, Math.Min(req.Count <= 0 ? 1 : req.Count, 10));
                        for (int i = 0; i < times; i++)
                        {
                            if (!SendKeyCombo(spec, out string keyError)) return Fail(keyError);
                            if (i + 1 < times) Thread.Sleep(80);
                        }
                        return new Response { Ok = true, Message = "按键 " + spec + " x" + times };
                    }

                // ★★ 3.3.x 手机端虚拟摇杆：键盘按下 / 抬起分开控制 ★★
                //   原来只有点按式 key（SendKeyCombo 全按下 → Sleep → 全抬起），
                //   无法表达"按住方向键不放"。keydown/keyup 复用 SendVk 的键码映射，
                //   由动作决定 KEYEVENTF_KEYUP 标志，按键名走 req.Button（与 key 一致）。
                case "keydown":
                case "keyup":
                    {
                        bool isDown = (req.Cmd ?? "").Equals("keydown", StringComparison.OrdinalIgnoreCase);
                        string spec = req.Button ?? "";
                        if (string.IsNullOrWhiteSpace(spec)) return Fail("缺少按键");

                        ushort vk = ParseVk(spec);
                        if (vk == 0) return Fail("无法解析按键名：" + spec);

                        if (!SendVk(vk, up: !isDown))
                            return Fail((isDown ? "按下 " : "抬起 ") + spec + " 失败（SendInput 被系统拒绝）");

                        if (isDown) PressedKeys[vk] = true;
                        else PressedKeys.TryRemove(vk, out _);

                        return new Response { Ok = true, Message = (isDown ? "按下 " : "抬起 ") + spec };
                    }

                // ★★ FIX-2026-11-24（KEYBOARD-TOGGLE-SYNC）：键盘三锁（Caps/Num/Scroll）同步 ★★
                //
                //   为什么要有这个动作：
                //     Caps/Num/Scroll 是**桌面/会话级状态**，观看端与宿主各有一份，天然会漂移。
                //     宿主 NumLock=ON、观看端 OFF 时，观看端按小键盘 4 期望 "4"，远端却按
                //     自己的 NumLock 解释成方向键。更糟的是：**只按「切换键」会把远端翻到
                //     相反值**，所以必须先读远端真实状态再算差集，不能盲按（见 ToggleKeys.Diff）。
                //
                //   请求体（两种写法都接受）：
                //     { "action":"keysync", "key":"caps=1,num=0,scroll=1" }   ← 目标状态（推荐）
                //     { "action":"keysync", "key":"1,0,1" }                   ← 同上的简写
                //   不带 key / 解析失败 → 只回报当前状态，不注入任何键（宁可不做也不猜）。
                case "keystate":
                    {
                        var st = ReadToggleState();
                        return new Response
                        {
                            Ok = true,
                            Message = st.ToString(),
                            Info = "mask=" + Services.ToggleKeys.ToMask(st)
                        };
                    }

                case "keysync":
                    {
                        var current = ReadToggleState();
                        string spec = req.Button ?? "";
                        Services.ToggleKeys.State target;
                        if (!Services.ToggleKeys.TryParse(spec, out target)
                            && !TryParseToggleTriple(spec, out target))
                        {
                            // 没有目标状态：只回报现状（幂等、零副作用）
                            return new Response
                            {
                                Ok = true,
                                Message = "当前 " + current + "（未提供目标状态，未注入）",
                                Info = "mask=" + Services.ToggleKeys.ToMask(current)
                            };
                        }

                        var todo = Services.ToggleKeys.Diff(current, target);
                        int tapped = 0;
                        foreach (ushort vk in todo)
                        {
                            if (!TapToggle(vk))
                                return Fail("同步 " + current + " → " + target + " 时按键失败（SendInput 被系统拒绝）");
                            tapped++;
                            Thread.Sleep(30);   // 三个锁之间留间隔，避免被合并
                        }
                        var after = ReadToggleState();
                        bool matched = Services.ToggleKeys.ToMask(after) == Services.ToggleKeys.ToMask(target);
                        return new Response
                        {
                            Ok = matched,      // ★ 读回不一致就如实报失败，不假装成功
                            Message = (tapped == 0 ? "已一致 " : ("按键 " + tapped + " 次 → "))
                                      + current + " → " + after,
                            Info = "mask=" + Services.ToggleKeys.ToMask(after)
                        };
                    }

                // ★★ 3.3.x 中文输入：KEYEVENTF_UNICODE 逐字符注入 ★★
                //   代理对（emoji）必须成对发送；长度上限由 UnicodeInput.TryValidate 把关。
                case "text":
                    {
                        string text = req.Button ?? "";
                        if (!Services.UnicodeInput.TryValidate(text, out string textError))
                            return Fail(textError);

                        var units = Services.UnicodeInput.SplitUtf16(text);
                        foreach (var unit in units)
                        {
                            if (!SendUnicode(unit))
                                return Fail("文本注入失败（SendInput 被系统拒绝）");
                        }
                        return new Response { Ok = true, Message = "已输入 " + units.Count + " 字符" };
                    }

                case "foreground":
                    {
                        IntPtr h = GetForegroundWindow();
                        if (h == IntPtr.Zero) return Fail("没有前台窗口");
                        int len = GetWindowTextLength(h);
                        var sb = new StringBuilder(len + 1);
                        GetWindowText(h, sb, sb.Capacity);
                        GetWindowThreadProcessId(h, out uint pid);
                        string title = sb.ToString();
                        GetWindowRect(h, out RECT r);
                        return new Response
                        {
                            Ok = true,
                            Message = title,
                            Info = "pid=" + pid + " rect=" + r.Left + "," + r.Top + "," + r.Right + "," + r.Bottom
                        };
                    }

                case "windows":
                    {
                        var list = new List<string>();
                        var seen = new HashSet<string>();
                        EnumWindows((h, l) =>
                        {
                            if (!IsWindowVisible(h)) return true;
                            int len = GetWindowTextLength(h);
                            if (len <= 0) return true;
                            var sb = new StringBuilder(len + 1);
                            GetWindowText(h, sb, sb.Capacity);
                            GetWindowThreadProcessId(h, out uint pid);
                            GetWindowRect(h, out RECT r);
                            string t = sb.ToString();
                            if (t.Length == 0) return true;

                            string entry = pid + "|" + r.Left + "," + r.Top + "," +
                                           (r.Right - r.Left) + "x" + (r.Bottom - r.Top) + "|" + t;
                            // 同一个窗口会被 EnumWindows 多次回报（不同 owner 层），去重
                            if (seen.Add(entry)) list.Add(entry);
                            return true;
                        }, IntPtr.Zero);
                        return new Response { Ok = true, Message = "共 " + list.Count + " 个窗口", Windows = list };
                    }

                // ★★ 3.2.8：屏幕录制 / 截图 ★★
                //   录屏必须由**目标会话内的代理**执行：别的会话截不到这个桌面，
                //   投 SYSTEM 计划任务也不行（会话 0 没有交互式桌面，全黑，实测）。
                //   录好的帧写进共享目录，主程序直接读文件，不走投送管道传二进制。
                // ══════════ 录屏 / 截图（3.2.8）══════════
                //
                //   ★ 尺寸取**代理所在会话**（目标 RDP 会话），不是主程序桌面。
                //   ★ 录制走内存环形缓冲，只留最近 N 秒；SSD 平时零写入。
                //   ★ 保存时才落盘到 <程序目录>\capture\s<会话>\...

                case "captureparams":
                    SessionRecorder.UpdateCaptureMode(req.CaptureMode);
                    return new Response { Ok = true, Message = "抓屏后端热切已排队，viewer 不重建" };

                case "remotecontrol":
                    {
                        bool enabled = req.Count == 1;
                        bool wasEnabled = SessionRecorder.RemoteControlEnabled;
                        if (enabled && req.RemoteWeb is { } web)
                        {
                            string accountId = Environment.GetEnvironmentVariable("SOULLINK_ACCOUNT_ID") ?? "";
                            if (accountId.Length == 0 || !string.Equals(web.AccountId, accountId, StringComparison.Ordinal))
                                return Fail("远控配置与代理所属账号不一致。");
                            if (!AgentWebServer.ConfigureDirect(web.Port, web.Token ?? "", accountId, web.AllowNoToken, Log))
                                return Fail("视频接口无法监听指定端口。");
                        }
                        else if (enabled && AgentWebServer.Port == 0)
                        {
                            StartWebDirect();
                        }
                        SessionRecorder.SetRemoteControl(enabled);
                        if (wasEnabled && !enabled)
                        {
                            AgentWebServer.CloseRemoteConnections();
                            ReleaseAllInputs();
                        }
                        return new Response { Ok = true, WebPort = AgentWebServer.Port };
                    }

                case "videoparams":
                    SessionRecorder.UpdateVideoParameters(req.VideoBitrateKbps, req.NvencPreset,
                        req.VbvBufferIncreasePercent, req.StreamFps, req.RecordFps);
                    return new Response { Ok = true, Message = "视频参数已接收，编码器将在视频线程内热更新" };

                case "record":
                    {
                        int sid = Process.GetCurrentProcess().SessionId;
                        string action = (req.Button ?? "").Trim().ToLowerInvariant();
                        if (action == "stop")
                        {
                            SessionRecorder.Stop();
                            return new Response { Ok = true, Message = "已请求停止录制", SessionId = sid };
                        }
                        // 参数复用：Count=fps，X=质量，Delta=环形保留秒数
                        bool ok = SessionRecorder.Start(
                            req.Count > 0 ? req.Count : 15,
                            req.X > 0 ? req.X : 75,
                            req.Delta > 0 ? req.Delta : 30,
                            sid, out string msg);
                        return new Response { Ok = ok, Message = msg, SessionId = sid };
                    }

                case "shot":
                    {
                        // 字段复用：Button = 用户名-昵称，Hotkey = 触发条件，X = 质量
                        // ★ 2026-11-24 修复（AUDIT-20261124-17 缺陷2 第一步）：
                        //   CaptureOnce（JPEG 抓屏 + 落盘，100ms~秒级）原来在本 ServePipe 线程同步执行，
                        //   会把后面排队的 move/down/up 全部堵住（松手迟钝的输入侧根因之一）。
                        //   现改为后台线程执行（SemaphoreSlim 串行防并发写同一目录），
                        //   ServePipe 立即回「已受理」，up/移动不再被截图卡住。
                        //   代价：调用方拿到的是「受理」而非「完成」，真实成败看 agent 日志
                        //   （现有调用方 FlowRunner 只判断 Ok/Message，语义兼容）。
                        int sid = Process.GetCurrentProcess().SessionId;
                        string btn = req.Button ?? "";
                        string trig = req.Hotkey ?? "";
                        int quality = req.X > 0 ? req.X : 75;
                        _ = System.Threading.Tasks.Task.Run(() =>
                        {
                            try
                            {
                                lock (_shotGate)
                                {
                                    bool okBg = SessionRecorder.CaptureOnce(btn, trig, quality, sid, out string pathBg, out string msgBg);
                                    RelayAgent.LogQuiet("[shot] 后台截图 " + (okBg ? "完成：" + pathBg : "失败：" + msgBg));
                                }
                            }
                            catch (Exception exBg) { RelayAgent.LogQuiet("[shot] 后台截图异常：" + exBg.Message); }
                        });
                        return new Response
                        {
                            Ok = true,
                            Message = "已受理（后台保存中）",
                            SessionId = sid
                        };
                    }

                case "save":
                    {
                        // Older hosts expect exactly one final reply and do not understand job receipts.
                        using var process = Process.GetCurrentProcess();
                        int sid = process.SessionId;
                        int after = Math.Max(0, req.Delta);
                        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(Math.Min(after, 600) + 60));
                        return RecordingResponse(SessionRecorder.SaveRecordingAsync(req.Button, req.Hotkey,
                            req.X > 0 ? req.X : 30, after, sid, Task.CompletedTask, deadline.Token)
                            .GetAwaiter().GetResult(), sid);
                    }

                case "recordstatus":
                    return new Response
                    {
                        Ok = true,
                        Message = SessionRecorder.StatusText(),
                        SessionId = Process.GetCurrentProcess().SessionId
                    };

                case "frame":
                    if (!SessionRecorder.RemoteControlEnabled) return new Response { Ok = false, Message = "网页远控已关闭" };
                    {
                        // 静态截图：独立一次性取帧，不读 H.264 实时 Ring。
                        int sid = Process.GetCurrentProcess().SessionId;
                        byte[]? jpeg = SessionRecorder.CaptureJpegOnce(req.X > 0 ? req.X : 75);
                        if (jpeg == null)
                            return new Response { Ok = false, Message = "缓冲里没有帧", SessionId = sid };
                        try
                        {
                            string dir = Path.Combine(SessionRecorder.CaptureRoot, "s" + sid, "live");
                            Directory.CreateDirectory(dir);
                            string file = Path.Combine(dir, "latest.jpg");
                            File.WriteAllBytes(file, jpeg);
                            return new Response
                            {
                                Ok = true,
                                Message = "已写出最新帧（" + jpeg.Length / 1024 + " KB）",
                                Info = file,
                                SessionId = sid
                            };
                        }
                        catch (Exception ex)
                        {
                            return new Response { Ok = false, Message = "写帧失败：" + ex.Message, SessionId = sid };
                        }
                    }

                case "exit":
                    InputTrace.Write("AGENT_RECV", "收到 exit 指令（宿主让我们退出）pid=" + Process.GetCurrentProcess().Id);
                    Log("收到退出指令");
                    ReleaseAllMouseButtons();
                    ReleaseAllKeys();
                    return new Response { Ok = true, Message = "bye" };

                default:
                    return Fail("未知指令：" + req.Cmd);
            }
        }
    }
}
