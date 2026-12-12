#if NATIVE_A3_RETAINED_GPU
using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using Vortice.DXGI;

namespace SoulLink.Services;

internal readonly record struct NativeGpuAdapter(string Name,uint Low,int High,string HardwareId,bool Intel,bool HasOutput,
    bool SinglePciDevice=false)
{
    internal string NodeLabel=>$"{unchecked((uint)High):X8}-{Low:X8}";
    internal string SettingKey=>$"{HardwareId}:{NodeLabel}";
    internal string PreferenceKey=>SinglePciDevice?HardwareId:SettingKey;

    private (string HardwareId,uint Low,int High) PhysicalKey=>SinglePciDevice?(HardwareId,0,0):("",Low,High);
    private static readonly object ReservationLock=new();
    private static readonly Dictionary<(string HardwareId,uint Low,int High),int> Reservations=[];

    internal static Reservation? Reserve(A3TabGraphicsDiagnostic.GpuChoice choice) => Reserve(choice,Enumerate());

    internal static Reservation? Reserve(A3TabGraphicsDiagnostic.GpuChoice choice,IReadOnlyList<NativeGpuAdapter> available)
    {
        lock(ReservationLock)
        {
            if(Resolve(choice,available) is not {} adapter)return null;
            var key=adapter.PhysicalKey;
            Reservations[key]=Reservations.GetValueOrDefault(key)+1;
            return new(adapter);
        }
    }

    internal sealed class Reservation(NativeGpuAdapter adapter) : IDisposable
    {
        private int _disposed;
        internal NativeGpuAdapter Adapter=>adapter;

        public void Dispose()
        {
            if(Interlocked.Exchange(ref _disposed,1)!=0)return;
            lock(ReservationLock)
            {
                var key=adapter.PhysicalKey;
                int remaining=Reservations[key]-1;
                if(remaining==0)Reservations.Remove(key);
                else Reservations[key]=remaining;
            }
        }
    }

    internal static NativeGpuAdapter? Resolve(A3TabGraphicsDiagnostic.GpuChoice choice,IReadOnlyList<NativeGpuAdapter> available)
    {
        if(choice.SavedDevice==A3TabGraphicsDiagnostic.AutomaticDevice)
        {
            lock(ReservationLock) return ResolveAutomatic(available);
        }
        var found=available.Where(adapter=>adapter.Intel==choice.Intel).ToArray();
        if(choice.Exact is {} exact)
            return FindSingle(found.Where(adapter=>adapter.Low==exact.Low && adapter.High==exact.High));
        if(choice.SavedDevice is {} saved)
        {
            if(FindSingle(found.Where(adapter=>adapter.SettingKey==saved)) is {} live)return live;
            int end=saved.IndexOf(':');
            string hardware=end>=0?saved[..end]:saved;
            found=found.Where(adapter=>adapter.HardwareId==hardware).ToArray();
            if(found.Length>1 && found.All(adapter=>adapter.SinglePciDevice))
                return FindSingle(found.Where(adapter=>adapter.HasOutput)) ??
                    found.OrderBy(adapter=>adapter.High).ThenBy(adapter=>adapter.Low).First();
            if(found is [var sameHardware])return sameHardware;
            return null;
        }
        if(found is [var only])return only;
        if(FindSingle(found.Where(adapter=>adapter.HasOutput)) is {} display)return display;
        if(found.Length>1)
            ApplicationLog.Write("rdp-native-startup","gfx_gpu stage=adapter-ambiguous luids="+
                string.Join(',',found.Select(adapter=>$"{unchecked((uint)adapter.High):X8}-{adapter.Low:X8}")));
        return null;
    }

    private static NativeGpuAdapter? ResolveAutomatic(IReadOnlyList<NativeGpuAdapter> available)
    {
        var attached=available.Where(adapter=>adapter.HasOutput).DistinctBy(adapter=>adapter.PhysicalKey).ToArray();
        if(attached is [var display])return display;
        if(attached.Length==0)
            return FindSingle(available.Where(adapter=>!adapter.Intel)) ?? FindSingle(available.Where(adapter=>adapter.Intel));

        // Keep the adapter preference tiers and only balance peers with an attached display.
        // Pending opens count alongside established RDP connections. A tie keeps DXGI order.
        bool intel=attached.All(adapter=>adapter.Intel);
        return attached.Where(adapter=>adapter.Intel==intel)
            .MinBy(adapter=>Reservations.GetValueOrDefault(adapter.PhysicalKey));
    }

    private static NativeGpuAdapter? FindSingle(IEnumerable<NativeGpuAdapter> adapters)=>
        adapters.Take(2).ToArray() is [var single]?single:null;

    internal static IReadOnlyList<NativeGpuAdapter> Enumerate()
    {
        try{return ReadAdapters();}
        catch(Exception error)
        {
            ApplicationLog.Write("rdp-native-startup",$"gfx_gpu stage=adapters-unavailable error={error.GetType().Name}");
            return [];
        }
    }

    private static IReadOnlyList<NativeGpuAdapter> ReadAdapters()
    {
        using var factory = DXGI.CreateDXGIFactory1<IDXGIFactory1>();
        var found = new List<NativeGpuAdapter>();
        for (uint index = 0; factory.EnumAdapters1(index, out var item).Success && item != null; ++index)
        {
            using (item)
            {
                var adapter = item.Description1;
                bool intel=adapter.VendorId==0x8086;
                bool matches=intel || adapter.VendorId == 0x10DE &&
                    adapter.Description.Contains("RTX", StringComparison.OrdinalIgnoreCase);
                if (!matches || adapter.Flags.HasFlag(AdapterFlags.Software)) continue;
                var luid = adapter.Luid;
                if(luid.LowPart==0 && luid.HighPart==0)continue;
                bool hasOutput=false;
                for(uint outputIndex=0;item.EnumOutputs(outputIndex,out var output).Success && output!=null;outputIndex++)
                {
                    using(output)
                        if(output.Description.AttachedToDesktop)hasOutput=true;
                    if(hasOutput)break;
                }
                string hardware=$"{adapter.VendorId:X4}-{adapter.DeviceId:X8}-{adapter.SubsystemId:X8}-{adapter.Revision:X8}";
                found.Add(new(adapter.Description.Trim(),unchecked((uint)luid.LowPart),luid.HighPart,hardware,intel,hasOutput));
            }
        }
        var duplicateIntel=found.Where(adapter=>adapter.Intel).GroupBy(adapter=>adapter.HardwareId)
            .Where(group=>group.Skip(1).Any()).Select(group=>group.Key).ToArray();
        if(duplicateIntel.Length==0)return found;

        string[] pci=PresentPciDevices();
        for(int i=0;i<found.Count;i++)
        {
            var adapter=found[i];
            if(!duplicateIntel.Contains(adapter.HardwareId,StringComparer.Ordinal))continue;
            var fields=adapter.HardwareId.Split('-');
            string prefix=$"PCI\\VEN_{fields[0]}&DEV_{fields[1][4..]}&SUBSYS_{fields[2]}&REV_{fields[3][6..]}\\";
            if(pci.Where(id=>id.StartsWith(prefix,StringComparison.OrdinalIgnoreCase)).Take(2).Count()==1)
                found[i]=adapter with{SinglePciDevice=true};
        }
        return found;
    }

    private static string[] PresentPciDevices()
    {
        const uint presentOnEnumerator=0x100 | 0x1;
        if(CM_Get_Device_ID_List_SizeW(out uint length,"PCI",presentOnEnumerator)!=0 || length is 0 or > 1_048_576)
            return [];
        var ids=new char[length];
        return CM_Get_Device_ID_ListW("PCI",ids,length,presentOnEnumerator)==0
            ?new string(ids).Split('\0',StringSplitOptions.RemoveEmptyEntries):[];
    }

    [DllImport("cfgmgr32.dll",CharSet=CharSet.Unicode,ExactSpelling=true)]
    private static extern uint CM_Get_Device_ID_List_SizeW(out uint length,string filter,uint flags);

    [DllImport("cfgmgr32.dll",CharSet=CharSet.Unicode,ExactSpelling=true)]
    private static extern uint CM_Get_Device_ID_ListW(string filter,[Out] char[] ids,uint length,uint flags);
}

#endif
