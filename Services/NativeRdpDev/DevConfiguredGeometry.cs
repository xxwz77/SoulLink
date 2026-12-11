using System;
using System.Text;
using System.Text.Json;

namespace SoulLink.Services;

// Request allowlist mirrors the additive Bitmap24 native pilot ABI, not the larger
// historical GUI range. Never normalize, silently default, round, or infer a pair.
internal readonly record struct DevRdpRasterSize(ushort Width,ushort Height)
{
    internal bool EligibleForRequest=>Width is >=200 and <=1920 && (Width&1)==0 && Height is >=200 and <=1080;
    internal bool MatchesBgi1080=>Width==1920 && Height==1080;
    internal static DevRdpRasterSize? Explicit(int width,int height)
    {
        if(width is <200 or >1920 || (width&1)!=0 || height is <200 or >1080)return null;
        return new((ushort)width,(ushort)height);
    }
    internal static DevRdpRasterSize? Observed(int width,int height)=>
        width is >0 and <=ushort.MaxValue && height is >0 and <=ushort.MaxValue
            ?new((ushort)width,(ushort)height):null;
    public override string ToString()=>$"{Width} × {Height}";
}

internal enum DevGeometryState
{
    WaitingForReview, MissingOrUnsupportedConfiguredSize, ModuleUnverified, Reviewed,
    Starting, InvalidRequest, NegotiationUnprovenOrDifferent, NativeStartFailed, ExactNegotiated
}

internal sealed record DevGeometryStatus(DevGeometryState State,DevRdpRasterSize? Requested=null,
    DevRdpRasterSize? Negotiated=null);

internal interface IDevEnduranceGeometryStatus
{
    bool UsesExplicitGeometry {get;}
    DevGeometryStatus ReadGeometryStatus();
}

internal static class DevNativeGeometryOutcome
{
    internal static DevGeometryStatus Map(DevRdpRasterSize requested,uint status,uint echoedStatus,int width,int height,bool owned)
    {
        if(!requested.EligibleForRequest || (status==0x30b && echoedStatus==status))
            return new(DevGeometryState.InvalidRequest,requested);
        if(status!=echoedStatus)return new(DevGeometryState.NativeStartFailed,requested);
        var observed=DevRdpRasterSize.Observed(width,height);
        if(status==0x30c || (status==0x200 && observed!=requested))
            return new(DevGeometryState.NegotiationUnprovenOrDifferent,requested,observed);
        return status==0x200 && owned && observed==requested
            ?new(DevGeometryState.ExactNegotiated,requested,observed)
            :new(DevGeometryState.NativeStartFailed,requested);
    }
}

// Caller has already selected a unique verified account in the same byte snapshot.
// This extra pass only materializes the two numeric properties of that account.
internal static class DevConfiguredGeometry
{
    internal static DevRdpRasterSize? Project(ReadOnlySpan<byte> input,string profile,string accountId)
    {
        if(profile is not ("A2" or "A3") || string.IsNullOrEmpty(accountId)) return null;
        if(input.StartsWith(new byte[]{0xef,0xbb,0xbf}))input=input[3..];
        try
        {
            byte[] account=Encoding.UTF8.GetBytes(accountId);
            byte[] upper=Encoding.UTF8.GetBytes(profile);
            byte[] lower=Encoding.UTF8.GetBytes(profile.ToLowerInvariant());
            var inputReader=new Utf8JsonReader(input,new JsonReaderOptions{MaxDepth=64});
            if(!inputReader.Read() || inputReader.TokenType!=JsonTokenType.StartObject)return null;
            bool saw=false,found=false;
            DevRdpRasterSize? result=null;
            while(inputReader.Read() && inputReader.TokenType==JsonTokenType.PropertyName)
            {
                bool accepts=inputReader.ValueTextEquals("Accounts"u8);
                if(!inputReader.Read())return null;
                if(!accepts){inputReader.Skip();continue;}
                if(saw || inputReader.TokenType!=JsonTokenType.StartArray)return null;
                saw=true;
                while(inputReader.Read() && inputReader.TokenType==JsonTokenType.StartObject)
                {
                    var row=inputReader;
                    if(!IsExact(ref inputReader,account,upper,lower))continue;
                    if(found)return null;
                    found=true;result=ReadSize(ref row);
                }
                if(inputReader.TokenType!=JsonTokenType.EndArray)return null;
            }
            return saw && found && inputReader.TokenType==JsonTokenType.EndObject && !inputReader.Read()?result:null;
        }
        catch(JsonException){return null;}
    }

    private static bool IsExact(ref Utf8JsonReader input,ReadOnlySpan<byte> account,ReadOnlySpan<byte> upper,
        ReadOnlySpan<byte> lower)
    {
        bool seenId=false,seenUser=false,id=false,user=false,duplicate=false;
        while(input.Read() && input.TokenType==JsonTokenType.PropertyName)
        {
            bool isId=input.ValueTextEquals("Id"u8),isUser=input.ValueTextEquals("UserName"u8);
            if(!input.Read())return false;
            if(isId)
            {
                duplicate|=seenId;seenId=true;
                id=input.TokenType==JsonTokenType.String && input.ValueTextEquals(account);
            }
            if(isUser)
            {
                duplicate|=seenUser;seenUser=true;
                user=input.TokenType==JsonTokenType.String && (input.ValueTextEquals(upper) || input.ValueTextEquals(lower));
            }
            input.Skip();
        }
        return input.TokenType==JsonTokenType.EndObject && !duplicate && id && user;
    }

    private static DevRdpRasterSize? ReadSize(ref Utf8JsonReader row)
    {
        int width=0,height=0;
        bool w=false,h=false;
        while(row.Read() && row.TokenType==JsonTokenType.PropertyName)
        {
            string? name=row.GetString();
            if(!row.Read())return null;
            if(string.Equals(name,"RdpWidth",StringComparison.OrdinalIgnoreCase))
            {
                if(w || name!="RdpWidth" || row.TokenType!=JsonTokenType.Number || !row.TryGetInt32(out width))return null;
                w=true;
            }
            if(string.Equals(name,"RdpHeight",StringComparison.OrdinalIgnoreCase))
            {
                if(h || name!="RdpHeight" || row.TokenType!=JsonTokenType.Number || !row.TryGetInt32(out height))return null;
                h=true;
            }
            row.Skip();
        }
        return w && h && row.TokenType==JsonTokenType.EndObject ? DevRdpRasterSize.Explicit(width,height) : null;
    }
}
