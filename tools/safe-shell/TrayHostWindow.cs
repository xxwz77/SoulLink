using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;
using static SoulLink.SafeShell.NativeMethods;

namespace SoulLink.SafeShell;

internal sealed class TrayIconEntry
{
    public IntPtr HWnd { get; set; }
    public uint UID { get; set; }
    public uint CallbackMessage { get; set; }
    public IntPtr HIcon { get; set; }
    public string Tip { get; set; } = string.Empty;
    public uint Version { get; set; }
    public bool IsHidden { get; set; }
    public Guid GuidItem { get; set; }
    public bool HasGuid { get; set; }

    public string GetDisplayText()
    {
        if (!string.IsNullOrWhiteSpace(Tip))
        {
            return Tip.Trim();
        }

        // 兜底：若程序未设置 szTip，则仅在展示时读取目标窗口标题或进程名。
        if (IsWindow(HWnd))
        {
            var titleBuf = new char[256];
            int titleLen = GetWindowTextW(HWnd, titleBuf, titleBuf.Length);
            if (titleLen > 0)
            {
                string title = new string(titleBuf, 0, titleLen).Trim();
                if (!string.IsNullOrEmpty(title))
                {
                    return title;
                }
            }

            GetWindowThreadProcessId(HWnd, out uint pid);
            if (pid != 0)
            {
                IntPtr hProcess = OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION, false, pid);
                if (hProcess != IntPtr.Zero)
                {
                    try
                    {
                        var pathBuf = new char[512];
                        uint size = (uint)pathBuf.Length;
                        if (QueryFullProcessImageNameW(hProcess, 0, pathBuf, ref size) && size > 0)
                        {
                            string exeName = Path.GetFileNameWithoutExtension(new string(pathBuf, 0, (int)size));
                            if (!string.IsNullOrEmpty(exeName))
                            {
                                return exeName;
                            }
                        }
                    }
                    finally
                    {
                        CloseHandle(hProcess);
                    }
                }
            }
        }

        return $"托盘项 (0x{HWnd.ToInt64():X}:{UID})";
    }
}

/// <summary>
/// 极简 Shell_TrayWnd 宿主：
/// - 作为隐藏顶级窗口（WS_POPUP，不带 WS_VISIBLE）接收全会话 WM_COPYDATA 托盘消息；
/// - 平时零绘制、零图形表面，仅在内存维护托盘项状态；
/// - 启动后异步广播 TaskbarCreated，唤醒先启动的托盘程序重注册。
/// </summary>
internal sealed class TrayHostWindow : IDisposable
{
    internal const uint WM_APP_SHOW_POPUP = WM_APP + 1;

    private readonly List<TrayIconEntry> _entries = new();
    private readonly Action _onShowPopupRequested;
    private WndProcDelegate? _trayWndProcKeepAlive;
    private WndProcDelegate? _notifyWndProcKeepAlive;
    private IntPtr _trayHwnd;
    private IntPtr _notifySubHwnd;
    private bool _disposed;

    public IntPtr Handle => _trayHwnd;

    public TrayHostWindow(Action onShowPopupRequested)
    {
        _onShowPopupRequested = onShowPopupRequested;
        CreateTrayWindows();
        BroadcastTaskbarCreated();
    }

    private void CreateTrayWindows()
    {
        IntPtr hInstance = GetModuleHandleW(null);
        _trayWndProcKeepAlive = TrayWndProc;

        var trayWc = new WNDCLASSEXW
        {
            cbSize = (uint)Marshal.SizeOf<WNDCLASSEXW>(),
            lpfnWndProc = Marshal.GetFunctionPointerForDelegate(_trayWndProcKeepAlive),
            hInstance = hInstance,
            lpszClassName = "Shell_TrayWnd",
        };
        RegisterClassExW(ref trayWc);

        // 必须是顶级窗口（hWndParent = Zero），FindWindowW("Shell_TrayWnd", null) 才能找到。
        // 不设 WS_VISIBLE、不调用 ShowWindow，平时零绘制、无图形表面。
        _trayHwnd = CreateWindowExW(
            WS_EX_TOOLWINDOW,
            "Shell_TrayWnd",
            string.Empty,
            WS_POPUP,
            0, 0, 0, 0,
            IntPtr.Zero,
            IntPtr.Zero,
            hInstance,
            IntPtr.Zero);

        if (_trayHwnd != IntPtr.Zero)
        {
            _notifyWndProcKeepAlive = DefChildWndProc;
            var notifyWc = new WNDCLASSEXW
            {
                cbSize = (uint)Marshal.SizeOf<WNDCLASSEXW>(),
                lpfnWndProc = Marshal.GetFunctionPointerForDelegate(_notifyWndProcKeepAlive),
                hInstance = hInstance,
                lpszClassName = "TrayNotifyWnd",
            };
            RegisterClassExW(ref notifyWc);

            _notifySubHwnd = CreateWindowExW(
                0,
                "TrayNotifyWnd",
                string.Empty,
                WS_CHILD,
                0, 0, 0, 0,
                _trayHwnd,
                IntPtr.Zero,
                hInstance,
                IntPtr.Zero);
        }
    }

    private static void BroadcastTaskbarCreated()
    {
        uint msg = RegisterWindowMessageW("TaskbarCreated");
        if (msg != 0)
        {
            PostMessageW(HWND_BROADCAST, msg, IntPtr.Zero, IntPtr.Zero);
        }
    }

    public List<TrayIconEntry> GetVisibleEntriesSnapshot()
    {
        PruneDeadWindows();
        var result = new List<TrayIconEntry>(_entries.Count);
        foreach (var entry in _entries)
        {
            if (!entry.IsHidden)
            {
                result.Add(entry);
            }
        }
        return result;
    }

    public static void SendIconCallback(TrayIconEntry entry, bool isRightClick, int screenX, int screenY)
    {
        if (entry.HWnd == IntPtr.Zero || entry.CallbackMessage == 0 || !IsWindow(entry.HWnd))
        {
            return;
        }

        GetWindowThreadProcessId(entry.HWnd, out uint pid);
        if (pid != 0)
        {
            AllowSetForegroundWindow(pid);
        }

        if (entry.Version >= NOTIFYICON_VERSION_4)
        {
            IntPtr xyParam = MakeWordParam(screenX, screenY);
            if (isRightClick)
            {
                PostMessageW(entry.HWnd, entry.CallbackMessage, xyParam, MakeWordParam((int)WM_RBUTTONUP, (int)(entry.UID & 0xFFFF)));
                PostMessageW(entry.HWnd, entry.CallbackMessage, xyParam, MakeWordParam((int)WM_CONTEXTMENU, (int)(entry.UID & 0xFFFF)));
            }
            else
            {
                PostMessageW(entry.HWnd, entry.CallbackMessage, xyParam, MakeWordParam((int)NIN_SELECT, (int)(entry.UID & 0xFFFF)));
            }
        }
        else
        {
            IntPtr idParam = new((long)entry.UID);
            uint mouseMsg = isRightClick ? WM_RBUTTONUP : WM_LBUTTONDBLCLK;
            PostMessageW(entry.HWnd, entry.CallbackMessage, idParam, new IntPtr(mouseMsg));
        }
    }

    private IntPtr TrayWndProc(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam)
    {
        switch (msg)
        {
            case WM_QUERYENDSESSION:
                return new IntPtr(1);
            case WM_ENDSESSION:
                if (wParam != IntPtr.Zero)
                {
                    PostQuitMessage(0);
                }
                return IntPtr.Zero;
            case WM_COPYDATA:
                return HandleCopyData(lParam);
            case WM_APP_SHOW_POPUP:
                _onShowPopupRequested();
                return IntPtr.Zero;
            case WM_CLOSE:
                DestroyWindow(hWnd);
                return IntPtr.Zero;
            case WM_DESTROY:
                PostQuitMessage(0);
                return IntPtr.Zero;
            default:
                return DefWindowProcW(hWnd, msg, wParam, lParam);
        }
    }

    private static IntPtr DefChildWndProc(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam)
        => DefWindowProcW(hWnd, msg, wParam, lParam);

    private IntPtr HandleCopyData(IntPtr lParam)
    {
        if (lParam == IntPtr.Zero)
        {
            return IntPtr.Zero;
        }

        var cds = Marshal.PtrToStructure<COPYDATASTRUCT>(lParam);
        if ((ulong)cds.dwData.ToInt64() != SH_TRAYICON || cds.lpData == IntPtr.Zero || cds.cbData < 16)
        {
            return IntPtr.Zero;
        }

        uint signature = unchecked((uint)Marshal.ReadInt32(cds.lpData, 0));
        if (signature != SHELLTRAYDATA_SIGNATURE)
        {
            return IntPtr.Zero;
        }

        uint nimMessage = unchecked((uint)Marshal.ReadInt32(cds.lpData, 4));
        IntPtr nidPtr = IntPtr.Add(cds.lpData, 8);
        int nidLen = cds.cbData - 8;

        if (!TryParseNotifyIconData(nidPtr, nidLen, out ParsedNotifyIconData data))
        {
            return IntPtr.Zero;
        }

        switch (nimMessage)
        {
            case NIM_ADD:
                UpsertEntry(data, isAdd: true);
                return new IntPtr(1);
            case NIM_MODIFY:
                UpsertEntry(data, isAdd: false);
                return new IntPtr(1);
            case NIM_DELETE:
                DeleteEntry(data);
                return new IntPtr(1);
            case NIM_SETVERSION:
                SetEntryVersion(data);
                return new IntPtr(1);
            case NIM_SETFOCUS:
                return new IntPtr(1);
            default:
                return IntPtr.Zero;
        }
    }

    private void UpsertEntry(ParsedNotifyIconData data, bool isAdd)
    {
        if (data.HWnd == IntPtr.Zero)
        {
            return;
        }

        PruneDeadWindows();
        int idx = FindEntryIndex(data.HWnd, data.UID, data.HasGuid ? data.GuidItem : null);
        TrayIconEntry entry;
        if (idx >= 0)
        {
            entry = _entries[idx];
        }
        else
        {
            if (!isAdd && !IsWindow(data.HWnd))
            {
                return;
            }
            entry = new TrayIconEntry
            {
                HWnd = data.HWnd,
                UID = data.UID
            };
            _entries.Add(entry);
        }

        if ((data.UFlags & NIF_MESSAGE) != 0)
        {
            entry.CallbackMessage = data.CallbackMessage;
        }
        if ((data.UFlags & NIF_ICON) != 0)
        {
            IntPtr copied = data.HIcon != IntPtr.Zero ? CopyIcon(data.HIcon) : IntPtr.Zero;
            if (entry.HIcon != IntPtr.Zero)
            {
                DestroyIcon(entry.HIcon);
            }
            entry.HIcon = copied;
        }
        if ((data.UFlags & NIF_TIP) != 0)
        {
            entry.Tip = data.Tip;
        }
        if ((data.UFlags & NIF_STATE) != 0 && (data.DwStateMask & NIS_HIDDEN) != 0)
        {
            entry.IsHidden = (data.DwState & NIS_HIDDEN) != 0;
        }
        if (data.HasGuid)
        {
            entry.HasGuid = true;
            entry.GuidItem = data.GuidItem;
        }
    }

    private void DeleteEntry(ParsedNotifyIconData data)
    {
        int idx = FindEntryIndex(data.HWnd, data.UID, data.HasGuid ? data.GuidItem : null);
        if (idx >= 0)
        {
            if (_entries[idx].HIcon != IntPtr.Zero)
            {
                DestroyIcon(_entries[idx].HIcon);
            }
            _entries.RemoveAt(idx);
        }
    }

    private void SetEntryVersion(ParsedNotifyIconData data)
    {
        int idx = FindEntryIndex(data.HWnd, data.UID, data.HasGuid ? data.GuidItem : null);
        if (idx >= 0)
        {
            _entries[idx].Version = data.UVersion;
        }
    }

    private int FindEntryIndex(IntPtr hWnd, uint uId, Guid? guid)
    {
        for (int i = 0; i < _entries.Count; i++)
        {
            var e = _entries[i];
            if (guid.HasValue && guid.Value != Guid.Empty && e.HasGuid && e.GuidItem == guid.Value)
            {
                return i;
            }
            if (e.HWnd == hWnd && e.UID == uId)
            {
                return i;
            }
        }
        return -1;
    }

    private void PruneDeadWindows()
    {
        for (int i = _entries.Count - 1; i >= 0; i--)
        {
            if (!IsWindow(_entries[i].HWnd))
            {
                if (_entries[i].HIcon != IntPtr.Zero)
                {
                    DestroyIcon(_entries[i].HIcon);
                }
                _entries.RemoveAt(i);
            }
        }
    }

    private bool TryParseNotifyIconData(IntPtr ptr, int maxLen, out ParsedNotifyIconData parsed)
    {
        parsed = default;
        if (maxLen < 24)
        {
            return false;
        }

        uint cbSize = unchecked((uint)Marshal.ReadInt32(ptr, 0));
        int effectiveLen = (int)Math.Min(cbSize > 0 ? cbSize : (uint)maxLen, (uint)maxLen);

        // 在 64 位 Windows 上，shell32 传给 Shell_TrayWnd 的结构通常为 32 位紧缩布局（WOW64 兼容），
        // 但也兼容原生 64 位布局。通过窗口句柄有效性及已知条目匹配自动选择正确布局。
        bool try32First = cbSize is 152 or 936 or 940 or 956 || cbSize < 168;
        if (try32First)
        {
            if (TryRead32(ptr, effectiveLen, out var d32) && IsPlausibleHandle(d32.HWnd, d32.UID))
            {
                parsed = d32;
                return true;
            }
            if (TryRead64(ptr, effectiveLen, out var d64) && IsPlausibleHandle(d64.HWnd, d64.UID))
            {
                parsed = d64;
                return true;
            }
            if (TryRead32(ptr, effectiveLen, out d32) && d32.HWnd != IntPtr.Zero)
            {
                parsed = d32;
                return true;
            }
        }
        else
        {
            if (TryRead64(ptr, effectiveLen, out var d64) && IsPlausibleHandle(d64.HWnd, d64.UID))
            {
                parsed = d64;
                return true;
            }
            if (TryRead32(ptr, effectiveLen, out var d32) && IsPlausibleHandle(d32.HWnd, d32.UID))
            {
                parsed = d32;
                return true;
            }
            if (TryRead64(ptr, effectiveLen, out d64) && d64.HWnd != IntPtr.Zero)
            {
                parsed = d64;
                return true;
            }
        }

        return false;
    }

    private bool IsPlausibleHandle(IntPtr hWnd, uint uId)
    {
        if (hWnd == IntPtr.Zero)
        {
            return false;
        }
        if (IsWindow(hWnd))
        {
            return true;
        }
        return FindEntryIndex(hWnd, uId, null) >= 0;
    }

    private static bool TryRead32(IntPtr ptr, int len, out ParsedNotifyIconData data)
    {
        data = default;
        if (len < 24)
        {
            return false;
        }

        data.HWnd = new IntPtr(Marshal.ReadInt32(ptr, 4));
        data.UID = unchecked((uint)Marshal.ReadInt32(ptr, 8));
        data.UFlags = unchecked((uint)Marshal.ReadInt32(ptr, 12));
        data.CallbackMessage = unchecked((uint)Marshal.ReadInt32(ptr, 16));
        data.HIcon = new IntPtr(Marshal.ReadInt32(ptr, 20));

        if ((data.UFlags & NIF_TIP) != 0 && len > 24)
        {
            int maxChars = Math.Min(len <= 152 ? 64 : 128, (len - 24) / 2);
            data.Tip = ReadNullTerminatedUnicode(IntPtr.Add(ptr, 24), maxChars);
        }

        if (len >= 288)
        {
            data.DwState = unchecked((uint)Marshal.ReadInt32(ptr, 280));
            data.DwStateMask = unchecked((uint)Marshal.ReadInt32(ptr, 284));
        }

        if (len >= 804)
        {
            data.UVersion = unchecked((uint)Marshal.ReadInt32(ptr, 800));
        }

        if ((data.UFlags & NIF_GUID) != 0 && len >= 952)
        {
            data.HasGuid = true;
            data.GuidItem = ReadGuid(IntPtr.Add(ptr, 936));
        }

        return true;
    }

    private static bool TryRead64(IntPtr ptr, int len, out ParsedNotifyIconData data)
    {
        data = default;
        if (len < 40)
        {
            return false;
        }

        data.HWnd = new IntPtr(Marshal.ReadInt64(ptr, 8));
        data.UID = unchecked((uint)Marshal.ReadInt32(ptr, 16));
        data.UFlags = unchecked((uint)Marshal.ReadInt32(ptr, 20));
        data.CallbackMessage = unchecked((uint)Marshal.ReadInt32(ptr, 24));
        data.HIcon = new IntPtr(Marshal.ReadInt64(ptr, 32));

        if ((data.UFlags & NIF_TIP) != 0 && len > 40)
        {
            int maxChars = Math.Min(len <= 168 ? 64 : 128, (len - 40) / 2);
            data.Tip = ReadNullTerminatedUnicode(IntPtr.Add(ptr, 40), maxChars);
        }

        if (len >= 304)
        {
            data.DwState = unchecked((uint)Marshal.ReadInt32(ptr, 296));
            data.DwStateMask = unchecked((uint)Marshal.ReadInt32(ptr, 300));
        }

        if (len >= 820)
        {
            data.UVersion = unchecked((uint)Marshal.ReadInt32(ptr, 816));
        }

        if ((data.UFlags & NIF_GUID) != 0 && len >= 968)
        {
            data.HasGuid = true;
            data.GuidItem = ReadGuid(IntPtr.Add(ptr, 952));
        }

        return true;
    }

    private static string ReadNullTerminatedUnicode(IntPtr ptr, int maxChars)
    {
        if (maxChars <= 0)
        {
            return string.Empty;
        }

        var buf = new char[maxChars];
        Marshal.Copy(ptr, buf, 0, maxChars);
        int end = Array.IndexOf(buf, '\0');
        return end >= 0 ? new string(buf, 0, end) : new string(buf);
    }

    private static Guid ReadGuid(IntPtr ptr)
    {
        var bytes = new byte[16];
        Marshal.Copy(ptr, bytes, 0, 16);
        return new Guid(bytes);
    }

    private static IntPtr MakeWordParam(int low, int high)
        => new(((long)(high & 0xFFFF) << 16) | (uint)(low & 0xFFFF));

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }
        _disposed = true;

        foreach (var entry in _entries)
        {
            if (entry.HIcon != IntPtr.Zero)
            {
                DestroyIcon(entry.HIcon);
                entry.HIcon = IntPtr.Zero;
            }
        }
        _entries.Clear();

        if (_notifySubHwnd != IntPtr.Zero)
        {
            DestroyWindow(_notifySubHwnd);
            _notifySubHwnd = IntPtr.Zero;
        }
        if (_trayHwnd != IntPtr.Zero)
        {
            DestroyWindow(_trayHwnd);
            _trayHwnd = IntPtr.Zero;
        }
    }

    private struct ParsedNotifyIconData
    {
        public IntPtr HWnd;
        public uint UID;
        public uint UFlags;
        public uint CallbackMessage;
        public IntPtr HIcon;
        public string Tip;
        public uint DwState;
        public uint DwStateMask;
        public uint UVersion;
        public Guid GuidItem;
        public bool HasGuid;
    }
}
