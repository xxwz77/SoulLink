#if !A3_COMPOSED_FIXTURE
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Runtime.InteropServices;

namespace SoulLink.Services;

// Exact installed DEV test gate only. No service changes, token borrowing, broad action,
// forced logout, flavor override or shell launch. The ordinary Windows API enforces privilege.
internal sealed class WindowsDevA3ColdScope : IDevA3ColdScope
{
    private static readonly string[] KnownTestFamily=["A1","A2","A3","A4"];

    public int OrdinaryHostSessionId
    {
        get
        {
            using var process=Process.GetCurrentProcess();
            return process.SessionId;
        }
    }

    public RdpRosterWitness Observe()
    {
        var observation=new List<RdpLoginWitness>();
        var rows=WtsSessionQuery.Enumerate(includeDomain:true);
        if(rows==null)return new(false,observation);
        var physicalConsole=WtsSessionQuery.WTSGetActiveConsoleSessionId();
        foreach(var row in rows)
        {
            int family=Array.FindIndex(KnownTestFamily,label=>string.Equals(label,row.UserName,StringComparison.OrdinalIgnoreCase));
            if(family<0)continue;
            if(!string.Equals(row.Domain,Environment.MachineName,StringComparison.OrdinalIgnoreCase) ||
                RdpSessionOperation.ResolveOwner($@"{Environment.MachineName}\{KnownTestFamily[family]}") is not {} owner ||
                RdpSessionOperation.Inspect(row.Id,requireActualDisconnectedState:true) is not {} current ||
                !string.Equals(current.OwnerSid,owner,StringComparison.Ordinal))
                return new(false,observation);
            var state=current.State switch
            {
                "Active"=>RdpWitnessState.Active,
                "Disc"=>RdpWitnessState.Disconnected,
                _=>RdpWitnessState.Other
            };
            bool nonConsole=current.Id>0 && (uint)current.Id!=physicalConsole &&
                !current.Station.StartsWith("Console",StringComparison.OrdinalIgnoreCase);
            var slot=(RdpAcceptanceSlot)family;
            observation.Add(new(slot,current.OwnerSid,current.Id,current.LogonTime,true,nonConsole,
                RdpSessionOperation.IsSafeRdp(current,physicalConsole),state));
        }
        return new(true,observation);
    }

    public bool RequestExactA3Logoff(RdpLoginWitness expected,Func<bool> stillApproved)
    {
        if(expected.Slot!=RdpAcceptanceSlot.A3 || !BoundDevA3.IsInstalledAcceptanceHost || !stillApproved() ||
            !ExactA3LogoffPlan.StillExact(expected,Observe(),OrdinaryHostSessionId) ||
            RdpSessionOperation.Inspect(expected.SessionId,requireActualDisconnectedState:true) is not {} same ||
            same.Id!=expected.SessionId || same.OwnerSid!=expected.OwnerSid || same.LogonTime!=expected.WindowsLogonTime)
            return false;
        bool final()=>stillApproved() && ExactA3LogoffPlan.StillExact(expected,Observe(),OrdinaryHostSessionId);
        // Established first-party implementation rechecks exact ID/SID/logon and safe RDP
        // just before its documented WTSLogoffSession call. The scope has no generic path.
        return RdpSessionOperation.RequestLogoff(same,final).ok;
    }

    public bool? IsSystemSlotOccupied(int sessionId)
    {
        if(sessionId<=0 || !WTSEnumerateSessionsW(IntPtr.Zero,0,1,out var rows,out int count) || rows==IntPtr.Zero)
            return null;
        try
        {
            if(count is <0 or >4096)return null;
            int size=Marshal.SizeOf<WtsRow>();
            for(int i=0;i<count;i++)
                if(Marshal.PtrToStructure<WtsRow>(IntPtr.Add(rows,i*size)).SessionId==sessionId)return true;
            return false;
        }
        finally{WTSFreeMemory(rows);}
    }

    [StructLayout(LayoutKind.Sequential)] private struct WtsRow
    { internal int SessionId; internal IntPtr StationName; internal int State; }
    [DllImport("wtsapi32.dll",SetLastError=true)]
    private static extern bool WTSEnumerateSessionsW(IntPtr server,int reserved,int version,out IntPtr rows,out int count);
    [DllImport("wtsapi32.dll")]private static extern void WTSFreeMemory(IntPtr rows);
}
#endif
