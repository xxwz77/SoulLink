using System.Collections.Generic;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using SoulLink.Models;
using SoulLink.Services;

namespace SoulLink.Views;

public partial class ConsolePage
{
    private sealed record NativeDeviceOption(string Key,string Label,bool Available=true);
    private bool _loadingNativeGraphics;

    private bool IsNativeGpuAccount(Account account)
    {
#if NATIVE_A3_RETAINED_GPU
        return account.RdpBackend==RdpClientBackend.SoulLink && _normalDevRdpEnrollment!=null &&
            ManualDevTarget(account) is {} raw && ExactNativeTabTarget(raw) is {} exact &&
            A3TabGraphicsDiagnostic.SupportsGraphicsDevice(exact.Target, _nativeRdpModule?.SupportsConfiguredLocalGfx == true);
#else
        return false;
#endif
    }

    private bool HasNativeGpuRuntime(Account account)
    {
#if NATIVE_A3_RETAINED_GPU
        return IsNativeGpuAccount(account) && _normalDevRdpEnrollment is { } enrollment &&
            A3PinnedNativeBundle.HasStagedGpu(enrollment.PackageRoot);
#else
        return false;
#endif
    }

    private string RefreshNativeGraphicsChoices(Account account,bool scoped)
    {
        var available=new List<NativeDeviceOption> {new("","兼容 CPU 位图")};
        string selection=account.RdpNativeGraphicsAdapter??"";
        bool canUseGpu=HasNativeGpuRuntime(account);
        bool gpuAvailable=false;
        bool softwareAvailable=false,softwareSelected=false;
#if NATIVE_A3_RETAINED_GPU
        softwareSelected=selection==A3TabGraphicsDiagnostic.SoftwareDevice;
        softwareAvailable=canUseGpu && _nativeRdpModule?.SupportsCpuGfx==true;
        if(softwareAvailable || softwareSelected)
            available.Add(new(A3TabGraphicsDiagnostic.SoftwareDevice,
                softwareAvailable?"CPU · GFX 软件解码（实验性）":"CPU · GFX（需更新 SoulLink RDP）",softwareAvailable));
        if(canUseGpu)
        {
            var adapters=NativeGpuAdapter.Enumerate();
            gpuAvailable=adapters.Count>0;
            available.Add(new(A3TabGraphicsDiagnostic.AutomaticDevice,"自动选择 GPU",gpuAvailable));
            var devices=adapters.GroupBy(adapter=>adapter.PreferenceKey).Select(group=>group.First()).ToArray();
            foreach(var adapter in devices)
            {
                string label=adapter.Name;
                if(devices.Count(item=>item.Name==adapter.Name)>1)
                    label+=$"（{(adapter.SinglePciDevice?adapter.HardwareId:adapter.NodeLabel)}）";
                available.Add(new(adapter.PreferenceKey,label));
            }
            if(!available.Any(item=>item.Key==selection) &&
                A3TabGraphicsDiagnostic.SavedGraphics(selection,account.RdpNativeGraphicsCodec) is {} saved &&
                NativeGpuAdapter.Resolve(saved,adapters) is {} current)
                selection=current.PreferenceKey;
        }
#endif
        if(!available.Any(item=>item.Key==selection))available.Add(new(selection,"已保存的 GPU 当前不可用",false));
        var selected=available.First(item=>item.Key==selection);
        _loadingNativeGraphics=true;
        try
        {
            NativeGraphicsDeviceCombo.ItemsSource=available;
            NativeGraphicsDeviceCombo.SelectedItem=selected;
            NativeGraphicsDeviceCombo.IsEnabled=IsNativeGpuAccount(account) && (softwareAvailable || gpuAvailable || selection.Length!=0);
            NativeGraphicsCodecPanel.Visibility=canUseGpu && selection.Length!=0 && !softwareSelected?Visibility.Visible:Visibility.Collapsed;
        }
        finally{_loadingNativeGraphics=false;}
        RefreshNativeGraphicsCurrent(account);
        if(softwareSelected)return softwareAvailable
            ?"重新连接后使用 GFX 完整帧。连接前组件校验失败时使用兼容 CPU 位图。"
            :"请更新 SoulLink RDP 模块。当前连接将使用兼容 CPU 位图。";
        if(canUseGpu)
            return gpuAvailable?"重新连接此账号后生效。自动选择优先唯一连接显示器的设备，其次选 RTX 或 Intel。启动自动连接将使用此处已保存的 GPU 选择。":
                "未检测到当前版本支持的 Intel 或 RTX GPU，可使用兼容 CPU。";
        if (scoped && _nativeRdpModule is { SupportsConfiguredLocalGfx: false })
            return "请将 SoulLink RDP 更新至 1.0.4 或更高版本，以选择本机账号的图形设备。";
        return scoped?"当前没有可用的 SoulLink GPU 运行时，可使用兼容 CPU 位图。":"当前账号的连接范围不支持 SoulLink GPU。";
    }

    private void RefreshNativeGraphicsCurrent(Account account)
    {
        if(!ReferenceEquals(_editing?.Account,account))return;
        var live=_nativeTabs.TryGetValue(account.Id,out var tab) && OwnsNativeTab(tab)?tab.Live:null;
        string? active=live?.ReadGraphicsDescription();
        NativeGraphicsCurrent.Text=active!=null?$"当前连接：{active}":
            live?.ReadStatus().State==NativeTabState.GraphicsCandidateUnavailable?"GPU 画面未建立。可重新连接使用兼容 CPU。":"当前未连接画面。";
    }

    private void NativeGraphicsDevice_SelectionChanged(object sender,SelectionChangedEventArgs e)
    {
        if(_loadingNativeGraphics || _loadingConfig || _editing?.Account is not {} account || !IsNativeGpuAccount(account) ||
            NativeGraphicsDeviceCombo.SelectedItem is not NativeDeviceOption {Available:true} option)return;
        string? value=option.Key.Length==0?null:option.Key;
        if(account.RdpNativeGraphicsAdapter==value)return;
        account.RdpNativeGraphicsAdapter=value;
        SaveNativeGraphicsPreference(account);
    }

    private void SaveNativeGraphicsPreference(Account account)
    {
#if NATIVE_A3_RETAINED_GPU
        A3TabGraphicsDiagnostic.ResetSavedGpuFault(account.Id);
#endif
        ConfigStore.Save(App.Config);
        RefreshNativeAccountVideoSettings(account);
        RefreshAccountAutoConnectCheck();
        CfgSub.Text="已保存。重新连接此账号后生效。";
    }
}
