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
        mouse.Message = 0x0208;
        Check(HotkeySpec.Parse("MouseMiddle")!.MatchesMouseRelease(mouse), "中键抬起与中键配对");

        string console = FindSource("Controls", "RdpConsole.cs");
        string page = FindSource("Views", "ConsolePage.xaml.cs");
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
