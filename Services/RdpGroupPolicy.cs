using System;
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
    private const string WddmDriver = "fEnableWddmDriver";
    private const string DenyConnections = "fDenyTSConnections";
    private const uint LoadRegistry = 1;
    private const uint MachineSection = 2;
    private const uint DisableMachinePolicy = 2;
    private static readonly Guid GroupPolicyClassId = new("EA502722-A23D-11D1-A7D3-0000F87571E3");
    private static readonly Guid RegistryExtensionId = new("35378EAC-683F-11D2-A89A-00C04FBBCFA2");
    private static readonly Guid AdministrativeTemplatesId = new("0F6B957E-509E-11D1-A7CC-0000F87571E3");

    // Snapshot of the reference PC's effective computer policies for the RDP Session Host.
    private static readonly (string Name, int Value)[] Recommended =
    [
        ("MaxInstanceCount", 10),
        ("fNoRemoteDesktopWallpaper", 1),
        ("fDisableAutoReconnect", 0),
        ("ColorDepth", 999), // Client-compatible color depth for legacy RDP clients.
        ("bEnumerateHWBeforeSW", 1),
        ("fEnableRemoteFXAdvancedRemoteApp", 1),
        ("AVC444ModePreferred", 1),
        ("AVCHardwareEncodePreferred", 1),
        (WddmDriver, 1),
        ("ImageQuality", 3),
        ("GraphicsProfile", 2),
        ("MaxCompressionLevel", 2),
        ("SelectTransport", 1), // TCP only.
        ("fDisableCam", 0),
        ("fEnableMultipleAudioDevices", 1),
        ("fDisableAudioCapture", 0),
    ];

    internal static Task<(bool ok, string message)> ApplyRecommendedAsync()
    {
        if (!LocalUserService.IsElevated())
            return Task.FromResult((false, "修改本机远程桌面组策略需要管理员权限。"));

        // gpedit.dll's COM class is apartment-threaded. Keep it off the WPF dispatcher.
        var completion = new TaskCompletionSource<(bool, string)>(TaskCreationOptions.RunContinuationsAsynchronously);
        var worker = new Thread(() =>
        {
            try
            {
                completion.SetResult(ApplyRecommended());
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

    private static (bool ok, string message) ApplyRecommended()
    {
        using var machine = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64);
        var recommended = Recommended;
        string wddmNotice = "";
        bool refreshNeeded;
        using (var effective = machine.OpenSubKey(PolicyPath))
        {
            // Unconfigured WDDM defaults to enabled. Changing an explicitly different value needs a reboot.
            if (effective?.GetValue(WddmDriver) is { } currentWddm && !Equals(currentWddm, 1))
            {
                recommended = Recommended.Where(setting => setting.Name != WddmDriver).ToArray();
                wddmNotice = " 当前 WDDM 驱动策略已保留，修改此项需要重启 Windows。";
            }

            refreshNeeded = GetMismatches(effective, recommended).Length != 0;
            if (refreshNeeded && Equals(effective?.GetValue(DenyConnections), 0))
            {
                // Windows can briefly fall back to the base setting while reapplying policy (KB 2083411).
                using var terminalServer = machine.OpenSubKey(TerminalServerPath);
                if (!Equals(terminalServer?.GetValue(DenyConnections), 0))
                    return (false, "此电脑依赖组策略开放远程桌面。刷新可能断开现有会话，已取消应用。");
            }
        }

        int changed = SaveLocalPolicy(recommended, refreshNeeded);
        if (!refreshNeeded)
        {
            string status = changed == 0 ? "已符合推荐配置" : "已保存推荐配置，当前系统设置已匹配";
            return (true, $"{status}（{recommended.Length} 项）。{wddmNotice}");
        }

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
            string[] mismatches = GetMismatches(refreshed, recommended);
            if (mismatches.Length != 0)
                return (false, $"本机组策略已保存。{refreshDetail}，{mismatches.Length} 项尚未匹配："
                    + string.Join("、", mismatches) + "。上级策略可能覆盖本机设置。" + wddmNotice);

            return (true, $"已保存并核验 {recommended.Length} 项远程桌面组策略。"
                + (refreshCode == 0 ? "" : refreshDetail + "。")
                + " 图形和设备重定向设置请在新建的远程桌面会话中确认。" + wddmNotice);
        }
        catch (Exception ex)
        {
            return (false, $"本机组策略已保存。{refreshDetail}，无法复核系统设置（0x{ex.HResult:X8}）：{ex.Message}" + wddmNotice);
        }
    }

    private static string[] GetMismatches(RegistryKey? key, (string Name, int Value)[] settings) =>
        settings.Where(setting => !Equals(
                key?.GetValue(setting.Name) ?? (setting.Name == WddmDriver ? 1 : (int?)null),
                setting.Value))
            .Select(setting => setting.Name).ToArray();

    private static int SaveLocalPolicy((string Name, int Value)[] settings, bool refreshNeeded)
    {
        var gpo = (IGroupPolicyObject)Activator.CreateInstance(Type.GetTypeFromCLSID(GroupPolicyClassId, throwOnError: true)!)!;
        try
        {
            gpo.OpenLocalMachineGPO(LoadRegistry);
            gpo.GetOptions(out uint options);
            if ((options & DisableMachinePolicy) != 0)
                throw new InvalidOperationException("本机组策略的计算机配置已禁用。");

            int changed = 0;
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
                    key.SetValue(setting.Name, setting.Value, RegistryValueKind.DWord);
                    changed++;
                }
            }

            // Bump the local GPO revision on retry if the stored settings match but the registry does not.
            if (changed != 0 || refreshNeeded)
            {
                var registryExtension = RegistryExtensionId;
                var editor = AdministrativeTemplatesId;
                gpo.Save(machine: true, add: true, ref registryExtension, ref editor);
            }
            return changed;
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
