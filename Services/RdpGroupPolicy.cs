using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Win32;
using Microsoft.Win32.SafeHandles;

namespace SoulLink.Services;

internal static class RdpGroupPolicy
{
    private const string PolicyPath = @"SOFTWARE\Policies\Microsoft\Windows NT\Terminal Services";
    private const string TerminalServerPath = @"SYSTEM\CurrentControlSet\Control\Terminal Server";
    internal const string Frames = "DWMFRAMEINTERVAL";
    private const string LegacyFrames = "RDP-Tcp/DWMFRAMEINTERVAL";
    private const string Stations = TerminalServerPath + @"\WinStations";
    private const string WddmDriver = "fEnableWddmDriver";
    private const string DenyConnections = "fDenyTSConnections";
    private const uint LoadRegistry = 1;
    private const uint MachineSection = 2;
    private const uint DisableMachinePolicy = 2;
    private static readonly Guid GroupPolicyClassId = new("EA502722-A23D-11D1-A7D3-0000F87571E3");
    private static readonly Guid RegistryExtensionId = new("35378EAC-683F-11D2-A89A-00C04FBBCFA2");
    private static readonly Guid AdministrativeTemplatesId = new("0F6B957E-509E-11D1-A7CC-0000F87571E3");

    internal sealed record Option(int? Value, string Label);
    internal sealed record Setting(string Name, string Label, string Hint, Option[] Options, int? Min = null, int? Max = null);
    private static readonly Option Default = new(null, "未配置");
    private static Setting Toggle(string name, string label, string hint, bool inverted = false) =>
        new(name, label, hint, [Default, new(inverted ? 0 : 1, "启用"), new(inverted ? 1 : 0, "禁用")]);

    internal static IReadOnlyList<Setting> Items { get; } =
    [
        new("ImageQuality", "图像质量", "适用于 RemoteFX 自适应图形。无损会显著增加流量，实际画质取决于协商结果。",
            [Default, new(4, "低"), new(3, "中"), new(2, "高"), new(1, "无损")]),
        new("GraphicsProfile", "图形优化", "本机多开可优先容纳更多会话。网络较慢时可改为节省带宽。",
            [Default, new(1, "多会话优先"), new(2, "网络自适应"), new(3, "最低带宽")]),
        new("MaxCompressionLevel", "数据压缩", "低内存模式会增加传输量。节省带宽通常需要更多内存。",
            [Default, new(1, "较少内存"), new(2, "平衡"), new(3, "较少带宽"), new(0, "不使用 RDP 压缩")]),
        Toggle("AVC444ModePreferred", "优先 AVC 444", "双方都支持时优先保留色彩细节，可能增加编解码负担。"),
        new(Frames, "RDP 目标帧率（FPS）", "留空恢复系统默认。60 FPS 使用 Windows 推荐值，其余按帧间隔估算，实际表现取决于系统和负载。更改后需重启。",
            [new(null, "系统默认")], 1, 60),
        new(LegacyFrames, "历史帧率设置（RDP-Tcp）", "仅用于清理旧版写入的重复值。恢复默认时请同时检查上方帧率上限。",
            [new(null, "系统默认")]),
        Toggle("bEnumerateHWBeforeSW", "硬件图形适配器", "允许远程会话优先使用硬件图形适配器，多开时关注显存占用。"),
        Toggle("AVCHardwareEncodePreferred", "H.264 硬件编码", "有可用的硬件编码器时可减轻 CPU 负担，客户端解码设备需另选。"),
        Toggle(WddmDriver, "WDDM 显示驱动", "默认启用。切换驱动后需要手动重启 Windows。"),
        Toggle("fNoRemoteDesktopWallpaper", "强制移除壁纸", "减少加载桌面背景时的传输量。"),
        new("ColorDepth", "最大颜色深度", "主要用于旧版客户端。现代连接可能忽略此限制。",
            [Default, new(999, "客户端兼容"), new(2, "15 位"), new(3, "16 位"), new(4, "24 位"), new(5, "32 位")]),
        new("MaxMonitors", "监视器数量上限", "限制单个会话可用的显示器数量。", [Default], 1, 16),
        new("MaxXResolution", "最大宽度（像素）", "宽度和高度须同时设置或同时留空。", [Default], 640, 8192),
        new("MaxYResolution", "最大高度（像素）", "降低上限可能影响依赖固定分辨率的任务。", [Default], 480, 8192),
        Toggle("fEnableRemoteFXAdvancedRemoteApp", "RemoteApp 高级图形", "仅用于 RemoteApp 程序。"),
        Toggle("UseShellAppRuntimeRemoteApp", "RemoteApp 增强体验", "仅影响远程应用的外壳体验。"),
        new("MaxInstanceCount", "连接数上限", "只限制并发连接数量，仍受系统与许可限制。", [Default], 1, 999999),
        Toggle("fSingleSessionPerUser", "每个用户限一个会话", "相同账号再次连接时回到原来的会话。"),
        Toggle("fDisableAutoReconnect", "自动重新连接", "意外断开后允许客户端自动重连。", true),
        new("SelectTransport", "传输协议", "仅 TCP 可减少传输路径差异，也会影响其他远程连接。",
            [Default, new(1, "仅 TCP"), new(2, "UDP 或 TCP")]),
        new("SelectNetworkDetect", "网络检测", "影响会话按网络状况自动调节的能力。",
            [Default, new(0, "连接时和持续检测"), new(1, "仅持续检测"), new(2, "仅连接时检测"), new(3, "关闭检测")]),
        Toggle("KeepAliveEnable", "保持连接检测", "定期检测连接是否仍然有效，启用时请设置间隔。"),
        new("KeepAliveInterval", "检测间隔（分钟）", "仅在保持连接检测启用时生效。", [Default], 1, 999999),
        new("MaxDisconnectionTime", "断开后保留时间", "到期后注销并关闭后台程序。长期挂机建议不设上限。", TimeLimits()),
        new("MaxIdleTime", "会话空闲时限", "无键鼠输入时可能断开正在运行任务的会话。", TimeLimits()),
        new("MaxConnectionTime", "活动会话时限", "即使仍有操作，到期也会触发会话限制。", TimeLimits()),
        Toggle("fResetBroken", "达到时限后结束会话", "启用后，活动或空闲超时将注销会话，未保存的数据会丢失。"),
        Toggle("PerSessionTempDir", "每个会话使用独立临时目录", "建议保留系统默认的隔离，避免不同会话共用临时文件。"),
        Toggle("DeleteTempDirsOnExit", "注销后清理临时目录", "仅影响注销时的清理，断开连接不会触发注销。"),
    ];

    // The editor uses FPS. Snapshots keep exact registry intervals to preserve nonstandard values.
    // KB 2885213 specifies 15 for 60 FPS. Other rates are best-effort, rounded to whole milliseconds.
    internal static int FrameInterval(int fps) => fps switch
    {
        60 => 15,
        >= 1 and < 60 => (int)Math.Round(1000d / fps, MidpointRounding.AwayFromZero),
        _ => throw new ArgumentOutOfRangeException(nameof(fps)),
    };

    internal static int? FrameRate(int? interval) => interval switch
    {
        15 => 60,
        >= 17 and <= 1000 => (int)Math.Round(1000d / interval.Value, MidpointRounding.AwayFromZero),
        _ => null,
    };

    private static Option[] TimeLimits() =>
    [
        Default, new(0, "从不"),
        .. new[] { 1, 5, 10, 15, 30 }.Select(m => new Option(m * 60000, $"{m} 分钟")),
        .. new[] { 1, 2, 3, 6, 8, 12, 16, 18 }.Select(h => new Option(h * 3600000, $"{h} 小时")),
        .. Enumerable.Range(1, 5).Select(d => new Option(d * 86400000, $"{d} 天")),
    ];

    private static int? ReadValue(RegistryKey? key, string name) => key?.GetValue(name) switch
    {
        null => null,
        int value => value,
        "0" when name == "MaxDisconnectionTime" => 0, // Windows also writes REG_SZ for disabled.
        _ => throw new InvalidDataException($"无法识别策略 {name} 的值类型。"),
    };

    internal static Dictionary<string, int?> Preset(int level)
    {
        if (level is < 0 or > 2) throw new ArgumentOutOfRangeException(nameof(level));
        return new()
        {
            ["ImageQuality"] = level switch { 0 => 4, 1 => 3, _ => 1 },
            ["GraphicsProfile"] = level == 0 ? 1 : 2,
            ["MaxCompressionLevel"] = level == 0 ? 1 : 2,
            ["AVC444ModePreferred"] = level == 2 ? 1 : null,
        };
    }

    internal static Dictionary<string, int?> ReadCurrent()
    {
        using var machine = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64);
        using var key = machine.OpenSubKey(PolicyPath);
        using var stations = machine.OpenSubKey(Stations);
        using var legacy = machine.OpenSubKey(Stations + @"\RDP-Tcp");
        return Items.ToDictionary(i => i.Name, i => i.Name switch
        {
            Frames => ReadValue(stations, Frames),
            LegacyFrames => ReadValue(legacy, Frames),
            _ => ReadValue(key, i.Name),
        });
    }

    internal static bool NeedsRestart(IReadOnlyDictionary<string, int?> original, IReadOnlyDictionary<string, int?> desired) =>
        (original[WddmDriver] ?? 1) != (desired[WddmDriver] ?? 1)
        || original[Frames] != desired[Frames] || original[LegacyFrames] != desired[LegacyFrames];

    internal static (string Name, int? Value)[] Changes(IReadOnlyDictionary<string, int?> original, IReadOnlyDictionary<string, int?> desired)
    {
        var changes = Items.Where(item => original[item.Name] != desired[item.Name]).ToArray();
        foreach (var item in changes)
        {
            if (desired[item.Name] is not int value) continue;
            if (item.Name == Frames)
            {
                if (FrameRate(value) is not int fps || FrameInterval(fps) != value)
                    throw new ArgumentException("目标帧率须为 1 到 60 的整数，或留空恢复默认。");
                continue;
            }
            if (item.Min is int min ? value < min || value > item.Max : !item.Options.Any(o => o.Value == value))
                throw new ArgumentException($"请检查「{item.Label}」的取值。");
        }
        if (changes.Any(i => i.Name is "MaxXResolution" or "MaxYResolution")
            && desired["MaxXResolution"].HasValue != desired["MaxYResolution"].HasValue)
            throw new ArgumentException("最大宽度和高度须同时设置或同时留空。");
        if (changes.Any(i => i.Name is "KeepAliveEnable" or "KeepAliveInterval")
            && desired["KeepAliveEnable"] == 1 && !desired["KeepAliveInterval"].HasValue)
            throw new ArgumentException("启用保持连接检测时请填写间隔。");
        return changes.Select(i => (i.Name, desired[i.Name])).ToArray();
    }

    internal static Task<(bool ok, string message)> ApplyAsync(IReadOnlyDictionary<string, int?> original,
        IReadOnlyDictionary<string, int?> desired)
    {
        (string Name, int? Value)[] changes;
        try { changes = Changes(original, desired); }
        catch (ArgumentException ex) { return Task.FromResult((false, ex.Message)); }
        if (changes.Length == 0) return Task.FromResult((true, "没有需要同步的更改。"));
        var snapshot = new Dictionary<string, int?>(original);
        bool restart = (original[WddmDriver] ?? 1) != (desired[WddmDriver] ?? 1);
        if (!LocalUserService.IsElevated())
            return Task.FromResult((false, "修改本机远程桌面组策略需要管理员权限。"));

        // gpedit.dll's COM class is apartment-threaded. Keep it off the WPF dispatcher.
        var completion = new TaskCompletionSource<(bool, string)>(TaskCreationOptions.RunContinuationsAsynchronously);
        var worker = new Thread(() =>
        {
            try
            {
                completion.SetResult(Apply(snapshot, changes, restart));
            }
            catch (COMException ex) when (ex.HResult == unchecked((int)0x80040154))
            {
                completion.SetResult((false, "当前 Windows 版本未提供本机组策略编辑组件。"));
            }
            catch (Exception ex)
            {
                completion.SetResult((false, $"应用本机远程桌面组策略失败（0x{ex.HResult:X8}）：{ex.Message}"));
            }
        }) { IsBackground = true };
        worker.SetApartmentState(ApartmentState.STA);
        worker.Start();
        return completion.Task;
    }

    private static (bool ok, string message) Apply(Dictionary<string, int?> snapshot, (string Name, int? Value)[] changes, bool restart)
    {
        using var machine = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64);
        var current = ReadCurrent();
        if (snapshot.Any(pair => current[pair.Key] != pair.Value))
            return (false, "系统设置已变化，请重新读取后确认更改。");

        var policies = changes.Where(c => c.Name is not (Frames or LegacyFrames)).ToArray();
        var frames = changes.Where(c => c.Name is Frames or LegacyFrames).ToArray();
        string message = "";
        if (policies.Length != 0)
        {
            var result = ApplyPolicies(machine, policies, restart);
            if (!result.ok) return (false, result.message + (frames.Length == 0 ? "" : " 帧率设置未写入。"));
            message = result.message;
        }
        if (frames.Length == 0) return (true, message);

        try
        {
            foreach (var change in frames)
            {
                string path = change.Name == Frames ? Stations : Stations + @"\RDP-Tcp";
                using var key = machine.OpenSubKey(path, writable: true)
                    ?? throw new InvalidOperationException("未找到远程桌面帧率注册表项。");
                if (ReadValue(key, Frames) != snapshot[change.Name])
                    throw new InvalidOperationException("原值已变化。");
                if (change.Value is int interval)
                    key.SetValue(Frames, interval, RegistryValueKind.DWord);
                else
                    key.DeleteValue(Frames);
                if (ReadValue(key, Frames) != change.Value)
                    throw new InvalidOperationException("写入后的值不匹配。");
            }
            return (true, message + "已核验帧率设置，请手动重启 Windows 使更改生效。");
        }
        catch (Exception ex)
        {
            return (false, message + $"帧率设置未全部同步，请重读核对。已写入的帧率改动需手动重启 Windows。{ex.Message}");
        }
    }

    private static (bool ok, string message) ApplyPolicies(RegistryKey machine, (string Name, int? Value)[] changes, bool restart)
    {
        string wddmNotice = restart ? " 切换 WDDM 显示驱动需要手动重启 Windows。" : "";
        using (var effective = machine.OpenSubKey(PolicyPath))
        {
            if (Equals(effective?.GetValue(DenyConnections), 0))
            {
                // Windows can briefly fall back to the base setting while reapplying policy (KB 2083411).
                using var terminalServer = machine.OpenSubKey(TerminalServerPath);
                if (!Equals(terminalServer?.GetValue(DenyConnections), 0))
                    return (false, "此电脑依赖组策略开放远程桌面。刷新可能断开现有会话，已取消应用。");
            }
        }

        SaveLocalPolicy(changes);

        int? refreshCode = null;
        string refreshDetail;
        try
        {
            using var refresh = Process.Start(new ProcessStartInfo(
                Path.Combine(Environment.SystemDirectory, "gpupdate.exe"), "/target:computer /wait:30")
            {
                CreateNoWindow = true,
                UseShellExecute = false,
                RedirectStandardInput = true,
            });
            if (refresh == null)
                refreshDetail = "无法启动 Windows 组策略刷新";
            else
            {
                refresh.StandardInput.Close();
                if (!refresh.WaitForExit(35_000))
                    refreshDetail = "Windows 组策略刷新仍在进行";
                else
                {
                    refreshCode = refresh.ExitCode;
                    refreshDetail = refreshCode == 0 ? "Windows 已完成组策略刷新" : $"组策略刷新返回 {refreshCode}";
                }
            }
        }
        catch (Exception ex)
        {
            refreshDetail = $"组策略刷新失败（0x{ex.HResult:X8}）：{ex.Message}";
        }

        try
        {
            // Reopen the key because the Windows registry extension may have replaced it.
            using var refreshed = machine.OpenSubKey(PolicyPath);
            string[] mismatches = GetMismatches(refreshed, changes);
            if (mismatches.Length != 0)
                return (false, $"本机组策略已保存。{refreshDetail}，{mismatches.Length} 项尚未匹配："
                    + string.Join("、", mismatches) + "。上级策略可能覆盖本机设置。" + wddmNotice);

            return (true, $"已保存并核验 {changes.Length} 项远程桌面组策略。"
                + (refreshCode == 0 ? "" : refreshDetail + "。")
                + " 图形设置请在新建的远程桌面会话中确认。" + wddmNotice);
        }
        catch (Exception ex)
        {
            return (false, $"本机组策略已保存。{refreshDetail}，无法复核系统设置（0x{ex.HResult:X8}）：{ex.Message}" + wddmNotice);
        }
    }

    private static string[] GetMismatches(RegistryKey? key, (string Name, int? Value)[] settings) =>
        settings.Where(setting => ReadValue(key, setting.Name) != setting.Value)
            .Select(setting => Items.Single(i => i.Name == setting.Name).Label).ToArray();

    private static void SaveLocalPolicy((string Name, int? Value)[] settings)
    {
        var gpo = (IGroupPolicyObject)Activator.CreateInstance(Type.GetTypeFromCLSID(GroupPolicyClassId, throwOnError: true)!)!;
        try
        {
            gpo.OpenLocalMachineGPO(LoadRegistry);
            gpo.GetOptions(out uint options);
            if ((options & DisableMachinePolicy) != 0)
                throw new InvalidOperationException("本机组策略的计算机配置已禁用。");

            gpo.GetRegistryKey(MachineSection, out IntPtr handle);
            using (var safeHandle = new SafeRegistryHandle(handle, ownsHandle: true))
            using (var root = RegistryKey.FromHandle(safeHandle))
            using (var key = root.CreateSubKey(PolicyPath))
            {
                foreach (var setting in settings)
                {
                    bool hadDelete = key.GetValue("**del." + setting.Name) != null;
                    if (!hadDelete && Equals(key.GetValue(setting.Name), setting.Value))
                        continue;

                    if (hadDelete)
                        key.DeleteValue("**del." + setting.Name, throwOnMissingValue: false);
                    if (setting.Value is int value)
                        key.SetValue(setting.Name, value, RegistryValueKind.DWord);
                    else
                        key.DeleteValue(setting.Name, throwOnMissingValue: false);
                }
            }

            // Bump the local GPO revision on retry if the stored settings match but the registry does not.
            var registryExtension = RegistryExtensionId;
            var editor = AdministrativeTemplatesId;
            gpo.Save(machine: true, add: true, ref registryExtension, ref editor);
        }
        finally
        {
            Marshal.FinalReleaseComObject(gpo);
        }
    }

    [ComImport]
    [Guid("EA502723-A23D-11D1-A7D3-0000F87571E3")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IGroupPolicyObject
    {
        // Keep unused methods here to preserve the documented gpedit.h vtable order.
        void New(IntPtr domain, IntPtr displayName, uint flags);
        void OpenDSGPO(IntPtr path, uint flags);
        void OpenLocalMachineGPO(uint flags);
        void OpenRemoteMachineGPO(IntPtr computerName, uint flags);
        void Save([MarshalAs(UnmanagedType.Bool)] bool machine, [MarshalAs(UnmanagedType.Bool)] bool add,
            ref Guid extension, ref Guid editor);
        void Delete();
        void GetName(IntPtr name, int length);
        void GetDisplayName(IntPtr name, int length);
        void SetDisplayName(IntPtr name);
        void GetPath(IntPtr path, int length);
        void GetDSPath(uint section, IntPtr path, int length);
        void GetFileSysPath(uint section, IntPtr path, int length);
        void GetRegistryKey(uint section, out IntPtr key);
        void GetOptions(out uint options);
    }
}
