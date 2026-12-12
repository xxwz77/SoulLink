using System.Collections.Generic;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using SoulLink.Models;
using SoulLink.Services;

namespace SoulLink.Views;

public partial class ConsolePage
{
    private sealed record NativeDeviceOption(string Key,string Label,bool Available=true,string? Description=null);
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
        var available=new List<NativeDeviceOption>();
        string selection=account.RdpNativeGraphicsAdapter??"";
        bool canUseGpu=HasNativeGpuRuntime(account);
        var policy=_nativeRdpModule as Plugins.ISoulLinkRdpDevicePolicy;
#if NATIVE_A3_RETAINED_GPU
        var adapters=canUseGpu?NativeGpuAdapter.Enumerate():[];
        var devices=NativeGpuAdapter.PhysicalDevices(adapters);
        if(A3TabGraphicsDiagnostic.SavedGraphics(selection,account.RdpNativeGraphicsCodec) is { } saved &&
            saved.SavedDevice!=A3TabGraphicsDiagnostic.AutomaticDevice &&
            NativeGpuAdapter.Resolve(saved,adapters) is { } current)
            selection=current.PreferenceKey;
        if(policy!=null && canUseGpu)
        {
            selection=policy.ResolveDevice(selection);
            var models=devices.Select(d=>new Plugins.RdpGraphicsDevice(d.PreferenceKey,d.Name)).ToArray();
            foreach(var item in policy.DeviceOptions(models))
                available.Add(new(item.Key,item.Label,Description:item.Description));
        }
        else
        {
            // Keep both CPU paths selectable when a legacy module exposes them separately.
            var previous=_nativeRdpModule as Plugins.ISoulLinkRdpGraphicsPolicy;
            available.Add(new("","CPU（兼容位图）"));
            bool software=canUseGpu && _nativeRdpModule?.SupportsCpuGfx==true;
            if(software || selection==A3TabGraphicsDiagnostic.SoftwareDevice)
                available.Add(new(A3TabGraphicsDiagnostic.SoftwareDevice,previous?.CpuOptionName??"CPU（GFX 软件解码）",
                    software,previous?.CpuOptionDescription));
            if(canUseGpu)
            {
                available.Add(new(A3TabGraphicsDiagnostic.AutomaticDevice,"自动选择 GPU",devices.Length>0));
                foreach(var group in devices.GroupBy(device=>device.Name))
                {
                    int index=0;
                    foreach(var device in group.OrderBy(d=>d.PreferenceKey))
                        available.Add(new(device.PreferenceKey,group.Count()>1?$"{device.Name} #{++index}":device.Name));
                }
            }
        }
#else
        available.Add(new("","CPU"));
#endif
        if(!available.Any(item=>item.Key==selection))
            available.Add(new(selection,"已保存的设备当前不可用",false,
                policy==null?null:"已保留原设备设置，连接时将尝试其他可用的解码方式。"));
        var selected=available.First(item=>item.Key==selection);
        _loadingNativeGraphics=true;
        try
        {
            NativeGraphicsDeviceCombo.ItemsSource=available;
            NativeGraphicsDeviceCombo.SelectedItem=selected;
            NativeGraphicsDeviceCombo.IsEnabled=IsNativeGpuAccount(account) &&
                available.Any(item=>item.Available && item.Key!=selection);
        }
        finally{_loadingNativeGraphics=false;}
        RefreshNativeGraphicsCurrent(account);
        if(canUseGpu)return selected.Description??"使用当前模块提供的图形模式。重新连接此账号后生效。";
        if (scoped && _nativeRdpModule is { SupportsConfiguredLocalGfx: false })
            return "请更新 SoulLink RDP 模块，以选择本机账号的图形设备。";
        return scoped?"当前没有可用的图形运行时，可使用兼容位图。":"当前账号的连接范围不支持选择图形设备。";
    }

    private void RefreshNativeGraphicsCurrent(Account account)
    {
        if(!ReferenceEquals(_editing?.Account,account))return;
        var live=_nativeTabs.TryGetValue(account.Id,out var tab) && OwnsNativeTab(tab)?tab.Live:null;
        string? active=live?.ReadGraphicsDescription();
        NativeGraphicsCurrent.Text=active!=null?$"当前连接：{active}":
            live?.ReadStatus().State==NativeTabState.GraphicsCandidateUnavailable?"画面未建立，请检查解码设备设置后重新连接。":"当前未连接画面。";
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
