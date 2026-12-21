using System.Runtime.InteropServices;

namespace SoulLink.CoopSeat;

// Process counters include one instance per adapter. Restrict the query
// and its results to the worker PID. Missing telemetry is not zero usage.
internal sealed class WorkerGpuMemory : IDisposable
{
    private readonly string prefix=$"pid_{Environment.ProcessId}_";
    private nint query,dedicated,shared,engines;
    private const uint MoreData=0x800007d2, Large=0x400, Double=0x200;
    private long retry;

    internal string Read(long now)
    {
        const string absent="GPU 显存暂不可用";
        if (now<retry) return absent;
        try
        {
            if (query==0)
            {
                string path=$@"\GPU Process Memory({prefix}*)\";
                if (PdhOpenQueryW(null,0,out query)!=0 ||
                    PdhAddEnglishCounterW(query,path+"Dedicated Usage",0,out dedicated)!=0 ||
                    PdhAddEnglishCounterW(query,path+"Shared Usage",0,out shared)!=0)
                    return absent;
                // Utilization is a rate. Wait for a second collection before displaying it.
                PdhAddEnglishCounterW(query,$@"\GPU Engine({prefix}*)\Utilization Percentage",0,out engines);
            }
            if (PdhCollectQueryData(query)==0)
            {
                var peak=Counter(engines,true);
                var usage=peak.HasValue ? $"{peak.Value:F1}%" : "采样中";
                return Counter(dedicated) is double d && Counter(shared) is double s
                    ? $"GPU {usage}   显存 {d/1048576d:F1} MB   共享 {s/1048576d:F1} MB"
                    : $"GPU {usage}   显存暂不可用";
            }
        }
        catch (Exception e) when (e is DllNotFoundException or EntryPointNotFoundException) { }
        finally
        {
            if (query==0 || dedicated==0 || shared==0)
            {
                Dispose();
                retry=now+10000;
            }
        }
        return absent;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Item { public nint Name; public uint Status; public long Value; }

    private unsafe double? Counter(nint counter,bool utilization=false)
    {
        if(counter==0) return null;
        uint format=utilization ? Double : Large;
        uint bytes=0;
        if (PdhGetFormattedCounterArrayW(counter,format,ref bytes,out _,0)!=MoreData ||
            bytes==0 || bytes>65536) return null;
        byte* buffer=stackalloc byte[(int)bytes];
        if (PdhGetFormattedCounterArrayW(counter,format,ref bytes,out uint count,(nint)buffer)!=0 ||
            count>bytes/sizeof(Item)) return null;
        double? total=null;
        for(int i=0;i<count;i++)
        {
            var item=((Item*)buffer)[i];
            if (item.Status>1 || item.Value<0 ||
                Marshal.PtrToStringUni(item.Name)?.StartsWith(prefix,StringComparison.OrdinalIgnoreCase)!=true) continue;
            if (!utilization) total=(total??0)+item.Value;
            else
            {
                // Engine timelines overlap. Summing 3D and copy activity
                // would double-count time and can exceed 100 percent.
                double rate=BitConverter.Int64BitsToDouble(item.Value);
                if (double.IsFinite(rate)) total=Math.Max(total??0,Math.Clamp(rate,0,100));
            }
        }
        return total;
    }

    public void Dispose()
    {
        if(query!=0) PdhCloseQuery(query);
        query=dedicated=shared=engines=0;
    }

    [DllImport("pdh.dll",CharSet=CharSet.Unicode,ExactSpelling=true)]
    private static extern uint PdhOpenQueryW(string? source,nint data,out nint query);
    [DllImport("pdh.dll",CharSet=CharSet.Unicode,ExactSpelling=true)]
    private static extern uint PdhAddEnglishCounterW(nint query,string path,nint data,out nint counter);
    [DllImport("pdh.dll")] private static extern uint PdhCollectQueryData(nint query);
    [DllImport("pdh.dll")] private static extern uint PdhGetFormattedCounterArrayW(nint counter,uint format,ref uint bytes,out uint count,nint buffer);
    [DllImport("pdh.dll")] private static extern uint PdhCloseQuery(nint query);
}
