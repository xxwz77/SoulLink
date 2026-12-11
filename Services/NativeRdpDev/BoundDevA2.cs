using System;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Security.Cryptography;
using System.Text.Json;
using SoulLink.Models;

namespace SoulLink.Services;

// Called only by ConfigStore and SoulLink's deliberate first-party App preview startup.
// No alternate process, profile override, arbitrary path or shadow credential source.
// No password UI, credential enumeration, output, profile migration or write.
internal static class BoundDevA2
{
    // The machine-bound acceptance harness stays disabled in distributed builds.
    private static string ExistingProfilePath => Path.Combine(AppIdentity.DataDir, "config.json");
    private static bool ExistingAppHostIsBound() => false;
    private const int MaxConfigBytes=4*1024*1024;
    internal sealed record Selection(SoulLinkNativeTarget Target,long Bytes,DateTime LastWrite,DevRdpRasterSize? Geometry=null)
    {
        public override string ToString()=>nameof(Selection);
    }

    internal static Selection? ReadBoundSelection()
    {
        var info=CurrentMetadata();
        var parsed=Read(false,null);
        return info==CurrentMetadata() && parsed.Target is { } target && info is { } stamp
            ? new(target,stamp.Bytes,stamp.Write,parsed.Geometry) : null;
    }

    internal static bool Current(Selection saved)=>CurrentMetadata()==(saved.Bytes,saved.LastWrite);

    // This is not an alternative password source. The serialized DPAPI envelope is accessed
    // only for the exact current A2 identity, inside the already-gated in-process callback.
    internal static string ConsumeBoundExistingCredential(Selection expected)
    {
        if(!Current(expected)) return "";
        var parsed=Read(true,expected.Target);
        if(parsed.Target!=expected.Target || string.IsNullOrEmpty(parsed.Protected) || !Current(expected) ||
            expected.Geometry!=null && parsed.Geometry!=expected.Geometry)return "";
        return ConfigStore.GetPassword(new Account{PasswordCipher=parsed.Protected});
    }

    private static (long Bytes,DateTime Write)? CurrentMetadata()
    {
        try
        {
            if(!ExistingAppHostIsBound()) return null;
            for(string? path=ExistingProfilePath;path!=null;path=Path.GetDirectoryName(path))
                if((File.GetAttributes(path)&FileAttributes.ReparsePoint)!=0) return null;
            var info=new FileInfo(ExistingProfilePath);
            return info.Exists && info.Length is >0 and <=MaxConfigBytes ? (info.Length,info.LastWriteTimeUtc) : null;
        }
        catch(Exception e) when(e is IOException or UnauthorizedAccessException) {return null;}
    }

    private static (SoulLinkNativeTarget? Target,string? Protected,DevRdpRasterSize? Geometry) Read(bool withSecret,SoulLinkNativeTarget? expected)
    {
        if(CurrentMetadata() is not { } stamp) return default;
        byte[] bytes=new byte[(int)stamp.Bytes];
        try
        {
            using var stream=new FileStream(ExistingProfilePath,FileMode.Open,FileAccess.Read,FileShare.Read);
            if(stream.Length!=bytes.Length) return default;
            stream.ReadExactly(bytes);
            var projection=Project(bytes,Environment.MachineName,withSecret,expected);
            return (projection.Target,projection.Protected,
                projection.Target is {} exact?DevConfiguredGeometry.Project(bytes,exact.Profile,exact.AccountId):null);
        }
        catch(Exception e) when(e is IOException or UnauthorizedAccessException or JsonException) {return default;}
        finally {CryptographicOperations.ZeroMemory(bytes);}
    }

    // All other account values are skipped lexically and never materialized; the first pass
    // checks only the UserName label to allow the second pass for that single selected A2 row.
    internal static (SoulLinkNativeTarget? Target,string? Protected) Project(ReadOnlySpan<byte> input,string machine,
        bool withSecret=false,SoulLinkNativeTarget? expected=null)
    {
        if(input.Length is <=0 or >MaxConfigBytes || withSecret && expected==null) return default;
        try
        {
            if(input.StartsWith(new byte[]{0xef,0xbb,0xbf})) input=input[3..];
            var r=new Utf8JsonReader(input,new JsonReaderOptions{MaxDepth=64});
            if(!r.Read() || r.TokenType!=JsonTokenType.StartObject) return default;
            bool accounts=false,matched=false;
            SoulLinkNativeTarget? chosen=null;
            string? selectedProtected=null;
            while(r.Read() && r.TokenType==JsonTokenType.PropertyName)
            {
                bool peers=r.ValueTextEquals("Accounts"u8);
                if(!r.Read()) return default;
                if(!peers){r.Skip();continue;}
                if(accounts || r.TokenType!=JsonTokenType.StartArray) return default;
                accounts=true;
                while(r.Read() && r.TokenType==JsonTokenType.StartObject)
                {
                    var copy=r;
                    int isA2=Label(ref r);
                    if(isA2<0) return default;
                    if(isA2==0) continue;
                    if(matched) return default;
                    matched=true;
                    (chosen,selectedProtected)=Selected(ref copy,machine,withSecret,expected);
                }
                if(r.TokenType!=JsonTokenType.EndArray) return default;
            }
            return accounts && r.TokenType==JsonTokenType.EndObject && !r.Read() &&
                chosen is {} selected && HasOnlyOneOccurrenceOfSelectedId(input,selected.AccountId)
                ? (selected,selectedProtected) : default;
        }
        catch(JsonException){return default;}
    }

    // Compare the requested immutable account id without materializing other profiles.
    private static bool HasOnlyOneOccurrenceOfSelectedId(ReadOnlySpan<byte> document,string id)
    {
        var value=Encoding.UTF8.GetBytes(id);
        int count=0;
        var r=new Utf8JsonReader(document,new JsonReaderOptions{MaxDepth=64});
        if(!r.Read() || r.TokenType!=JsonTokenType.StartObject) return false;
        while(r.Read() && r.TokenType==JsonTokenType.PropertyName)
        {
            bool accounts=r.ValueTextEquals("Accounts"u8);
            if(!r.Read()) return false;
            if(!accounts){r.Skip();continue;}
            if(r.TokenType!=JsonTokenType.StartArray) return false;
            while(r.Read() && r.TokenType==JsonTokenType.StartObject)
            {
                while(r.Read() && r.TokenType==JsonTokenType.PropertyName)
                {
                    bool accountId=r.ValueTextEquals("Id"u8);
                    if(!r.Read()) return false;
                    if(accountId && r.TokenType==JsonTokenType.String && r.ValueTextEquals(value) && ++count>1)
                        return false;
                    r.Skip();
                }
                if(r.TokenType!=JsonTokenType.EndObject) return false;
            }
            return r.TokenType==JsonTokenType.EndArray && count==1;
        }
        return false;
    }

    internal static bool IsLiteralLocalTarget(string? host,int port) =>
        port is >0 and <=65535 && IPAddress.TryParse(host,out var ip) &&
        ip.AddressFamily==AddressFamily.InterNetwork && IPAddress.IsLoopback(ip) &&
        string.Equals(ip.ToString(),host,StringComparison.Ordinal) &&
        !ip.Equals(IPAddress.Parse("127.255.255.255"));

    internal static bool Exact(SoulLinkNativeTarget target) =>
        !string.IsNullOrWhiteSpace(target.AccountId) && target.LocalDelivery &&
        string.Equals(target.Profile,"A2",StringComparison.OrdinalIgnoreCase) &&
        string.Equals(target.Login,"A2",StringComparison.OrdinalIgnoreCase) &&
        IsLiteralLocalTarget(target.Host,target.Port);

    private static int Label(ref Utf8JsonReader r)
    {
        bool saw=false,a3=false;
        while(r.Read() && r.TokenType==JsonTokenType.PropertyName)
        {
            bool tag=r.ValueTextEquals("UserName"u8);
            if(!r.Read()) return -1;
            if(tag)
            {
                if(saw || r.TokenType!=JsonTokenType.String) return -1;
                saw=true;
                a3=r.ValueTextEquals("A2"u8)||r.ValueTextEquals("a2"u8);
            }
            r.Skip();
        }
        return r.TokenType!=JsonTokenType.EndObject ? -1 : a3 ? 1 : 0;
    }

    private static (SoulLinkNativeTarget?,string?) Selected(ref Utf8JsonReader r,string machine,bool withSecret,
        SoulLinkNativeTarget? expected)
    {
        string? id=null,login=null,host=null,display=null;
        bool paired=false; int port=0,seen=0;
        var opaque=r;
        bool protectedSeen=false;
        while(r.Read() && r.TokenType==JsonTokenType.PropertyName)
        {
            string? field=r.GetString();
            int flag=field switch{"Id"=>1,"RdpUserName"=>2,"RdpHost"=>4,"DisplayName"=>8,
                "RdpPort"=>16,"LanAgentBinding"=>32,"PasswordCipher"=>64,_=>0};
            if((seen&flag)!=0 || !r.Read()) return default;
            seen|=flag;
            if(flag is 1 or 2 or 4 or 8 or 32)
            {
                if(r.TokenType is not (JsonTokenType.Null or JsonTokenType.String)) return default;
                string? value=r.GetString();
                switch(flag){case 1:id=value;break;case 2:login=value;break;case 4:host=value;break;
                    case 8:display=value;break;case 32:paired=!string.IsNullOrEmpty(value);break;}
            }
            if(flag==16 && (r.TokenType!=JsonTokenType.Number || !r.TryGetInt32(out port))) return default;
            if(flag==64 && withSecret) {opaque=r;protectedSeen=true;}
            r.Skip();
        }
        if(r.TokenType!=JsonTokenType.EndObject || string.IsNullOrWhiteSpace(id) || id.Length>64 || paired ||
            !IsLiteralLocalTarget(host,port) || display is not null &&
            (string.Equals(display,"A1",StringComparison.OrdinalIgnoreCase) ||
             string.Equals(display,"A3",StringComparison.OrdinalIgnoreCase) ||
             string.Equals(display,"A4",StringComparison.OrdinalIgnoreCase))) return default;
        if(!string.IsNullOrWhiteSpace(login) && !string.Equals(login,"A2",StringComparison.OrdinalIgnoreCase) &&
            !string.Equals(login,@".\A2",StringComparison.OrdinalIgnoreCase) &&
            !string.Equals(login,machine+@"\A2",StringComparison.OrdinalIgnoreCase)) return default;
        // Missing host/port are not expanded from defaults, DNS or session IDs.
        // EffectiveRdpUserName uses the exact stored UserName when no explicit override exists.
        var chosen=new SoulLinkNativeTarget(id,"A2","A2",host!,port,true);
        if(!withSecret) return (chosen,null);
        if(chosen!=expected || !protectedSeen || opaque.TokenType!=JsonTokenType.String || opaque.ValueSpan.Length>16384)
            return default;
        return (chosen,opaque.GetString());
    }
}