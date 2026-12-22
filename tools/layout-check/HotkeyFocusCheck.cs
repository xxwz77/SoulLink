using System;
using System.IO;
using SoulLink.Services;

public static class HotkeyFocusCheck
{
    private const uint F11 = 0x7A;
    private static int _fails;

    public static int Main()
    {
        var matcher = new HotkeyMatcher(HotkeySpec.Parse("F11"));
        CheckKey(matcher, down: true, onSurface: false, swallow: false, hit: false,
            "后台按下放行");
        CheckKey(matcher, down: true, onSurface: true, swallow: false, hit: false,
            "按住键切回画面，重复按下仍放行");
        CheckKey(matcher, down: false, onSurface: true, swallow: false, hit: false,
            "后台按下的键在画面内抬起也放行");
        CheckKey(matcher, down: true, onSurface: true, swallow: true, hit: true,
            "画面内新的按下触发一次");
        matcher.SynchronizeModifiers(0, preserveKeyPress: true);
        CheckKey(matcher, down: true, onSurface: false, swallow: true, hit: false,
            "前台命中后失焦并重挂，重复按下仍归原按键");
        CheckKey(matcher, down: false, onSurface: false, swallow: true, hit: false,
            "前台命中后失焦抬起，仍配对吞掉");
        CheckKey(matcher, down: true, onSurface: false, swallow: false, hit: false,
            "下一次后台按下继续放行");

        var mouse = new MouseHookEvent { Message = 0x020C, IsXButton1 = true };
        Check(HotkeySpec.Parse("X1")!.MatchesMouseRelease(mouse), "X1 抬起与 X1 配对");
        Check(!HotkeySpec.Parse("X2")!.MatchesMouseRelease(mouse), "X1 抬起与 X2 无关");
        mouse.XButton = 2;
        Check(HotkeySpec.Parse("X2")!.MatchesMouseRelease(mouse), "X2 抬起与 X2 配对");
        mouse.XButton = 3;
        Check(!HotkeySpec.Parse("X1")!.MatchesMouseRelease(mouse) && !HotkeySpec.Parse("X2")!.MatchesMouseRelease(mouse),
            "不明确的侧键标志不能结束任何单键绑定");
        mouse.Message = 0x020B;
        Check(!HotkeySpec.Parse("X2")!.MatchesMouse(mouse), "非 X2 高位字不会被当作 X2 按下");
        mouse.XButton = 2;
        Check(HotkeySpec.Parse("X2")!.MatchesMouse(mouse), "标准 X2 按下可触发已录制的侧键");
        Check(HotkeySpec.Parse("鼠标侧键4") is { MouseButton: "X1" }
            && HotkeySpec.Parse("鼠标侧键5") is { MouseButton: "X2" },
            "两个标准侧键都可按原录制格式加载");
        Check(HotkeySpec.Parse(HotkeySpec.KeyName(0xA6)) is { Key: 0xA6, IsMouse: false }
            && HotkeySpec.Parse("VK_A7") is { Key: 0xA7, IsMouse: false },
            "浏览器后退和前进键可保存、重载并识别旧的虚拟键写法");
        mouse.Message = 0x0208;
        Check(HotkeySpec.Parse("MouseMiddle")!.MatchesMouseRelease(mouse), "中键抬起与中键配对");
        mouse.Message = 0x0200;
        foreach (var button in new[] { "MouseLeft", "MouseRight", "MouseMiddle", "X1", "X2" })
        {
            var spec = HotkeySpec.Parse(button);
            Check(spec is { IsMouse: true } && !spec.MatchesMouse(mouse) && !spec.MatchesMouseRelease(mouse),
                $"{button} 的按下和抬起均不匹配鼠标移动");
        }

        var desktop = typeof(HotkeySpec).Assembly;
        var launcher = desktop.GetType("SoulLink.Services.LaunchForeground", throwOnError: true)!;
        var methods = launcher.GetMethods(System.Reflection.BindingFlags.Static |
            System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Public);
        Check(desktop.GetType("SoulLink.Services.StartupDesktopShortcut") == null &&
              Array.TrueForAll(methods, m => m.Name != "TryShowDesktopForBgi" && m.Name != "SendInput"),
              "BGI 启动与前台确认不能向整个桌面发送快捷键");

        string console = FindSource("Controls", "RdpConsole.cs");
        string page = FindSource("Views", "ConsolePage.xaml.cs");
        string mouseHook = FindSource("Services", "LowLevelMouseHook.cs");
        var constructor = page[..page.IndexOf("private void AttachRdpWindowState", StringComparison.Ordinal)];
        Check(!constructor.Contains("InstallFullScreenHooks();") &&
              constructor.Contains("ViewPage.IsVisibleChanged += (_, _) => RefreshLocalRdpInput();"),
              "构造与隐藏页面不提前安装全局输入钩子");
        Check(page.Contains("IsLoaded && IsVisible && ViewPage.IsVisible &&") &&
              page.Contains("_rdpStateOwner is { IsActive: true, WindowState: not WindowState.Minimized }") &&
              page.Contains("_viewing?.Console is { IsConnected: true }") &&
              page.Split("if (!CanOwnLocalRdpInput()) { ReleaseLocalRdpInput(); return; }").Length == 4,
              "后台重连、配置变更及窗口激活都要核对前台画面");
        Check(page.Contains("owner.Deactivated += OnRdpOwnerDeactivated;") &&
              page.Contains("owner.Deactivated -= OnRdpOwnerDeactivated;") &&
              page.Contains("owner.Activated -= OnRdpOwnerActivated;") &&
              page.Contains("FullScreenHotkeysChanged -= OnFullScreenHotkeysChanged;"),
              "离开窗口后解除热键并解绑窗口事件");
        int skipMovement = mouseHook.IndexOf("if (msg == WM_MOUSEMOVE && !ObserveMovement)", StringComparison.Ordinal);
        int readMessage = mouseHook.IndexOf("Marshal.PtrToStructure<MSLLHOOKSTRUCT>", StringComparison.Ordinal);
        Check(page.Contains("new LowLevelMouseHook { ObserveMovement = false }") &&
              skipMovement >= 0 && readMessage > skipMovement, "全屏快捷键在读取原生坐标前放行鼠标移动");
        Check(console.Contains("GetGUIThreadInfo(0, ref gui)") && console.Contains("GetForegroundWindow()")
              && console.Contains("IsChild(Surface, window)"), "键盘焦点读取前台输入队列和 ActiveX 子窗口");
        Check(console.Contains("WindowFromPoint(new ScreenPoint") && page.Contains("RdpSurfaceContainsPoint(point.X, point.Y)"),
            "鼠标全屏快捷键检查命中的原生窗口");
        Check(console.Contains("if (!overSurface) return;") && console.Contains("OnToggleHotkey(OwnsShortcut)"),
            "Relay 通知在接收和执行时检查画面");
        Check(page.Contains("ReferenceEquals(target, GetRdpHotkeyTarget(position))"), "排队的全屏动作复核原画面");

        Console.WriteLine(_fails == 0 ? "RESULT=OK" : "RESULT=FAIL " + _fails);
        return _fails;
    }

    private static void CheckKey(HotkeyMatcher matcher, bool down, bool onSurface, bool swallow, bool hit, string name)
    {
        bool result = matcher.Key(F11, down, injected: false, canTrigger: onSurface, suppressModifiers: false, out bool matched);
        Check(result == swallow && matched == hit, name);
    }

    private static void Check(bool ok, string name)
    {
        Console.WriteLine((ok ? "ok   " : "FAIL ") + name);
        if (!ok) _fails++;
    }

    private static string FindSource(string folder, string name)
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir != null; dir = dir.Parent)
        {
            string path = Path.Combine(dir.FullName, folder, name);
            if (File.Exists(path)) return File.ReadAllText(path);
        }
        throw new FileNotFoundException(name);
    }
}
