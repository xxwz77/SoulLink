using System;
using System.Collections.Generic;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using SoulLink.Core;

namespace SoulLink.Services;

// A DPAPI-pinned local identity is NOT a dial grant. Only a fresh checked
// native-startup control may persist background permission.
internal sealed record ReviewedNativeEnrollment(int Version, Guid Id, Guid Owner, Guid CredentialRevision,
    SoulLinkNativeTarget Target, DeferredPeerEvidence Peer, bool PermitUnattended, bool CheckboxAuthority=false)
{
    internal bool AutoGranted=>PermitUnattended && CheckboxAuthority;
    public override string ToString()=>nameof(ReviewedNativeEnrollment);
}

internal readonly record struct NativeEnrollmentSelection(SoulLinkNativeTarget Target, Guid Owner,
    Guid CredentialRevision, DevRdpRasterSize Requested, Func<string> ConsumeExisting)
{
    internal string? DisplayName { get; init; }
    internal int AudioMode { get; init; } = 2;
    internal Func<bool>? ClipboardEnabled { get; init; }
    public override string ToString()=>nameof(NativeEnrollmentSelection);
    internal bool Matches(ReviewedNativeEnrollment? approval) => approval is
        {Version:1,Id:var id,Owner:var owner,CredentialRevision:var version,Target:var target,Peer:{Valid:true}} &&
        id!=Guid.Empty && Owner!=Guid.Empty && CredentialRevision!=Guid.Empty &&
        owner==Owner && version==CredentialRevision && target==Target && Requested.EligibleForRequest;
}

internal sealed class NativeEnrollmentStore
{
    private const string Purpose="SoulLink.NativeDeferred.AccountTrust.v1|";
    private readonly string _path;
    private readonly object _lock=new();
    private readonly Func<string,string> _protect,_unprotect;
    private readonly HashSet<string> _denied=new(StringComparer.Ordinal);

    internal NativeEnrollmentStore(string dataDirectory,Func<string,string>? protect=null,Func<string,string>? unprotect=null)
    {
        _path=Path.GetFullPath(Path.Combine(dataDirectory,"native-rdp-trust-v1"));
        (_protect,_unprotect)=(protect??SecretBox.Protect,unprotect??SecretBox.Unprotect);
    }

    internal ReviewedNativeEnrollment? Read(NativeEnrollmentSelection current)
    {
        lock(_lock)
        {
            if(_denied.Contains(current.Target.AccountId))return null;
            var prior=ReadPinLocked(current.Target.AccountId,current.Owner);
            return current.Matches(prior)?prior:null;
        }
    }

    internal bool TryReadPin(string accountId,Guid owner,out ReviewedNativeEnrollment? prior)
    {
        prior=null;
        lock(_lock)
        {
            if(owner==Guid.Empty || !SafeChain(_path))return false;
            if(!File.Exists(RecordPath(accountId)))return true;
            prior=ReadPinLocked(accountId,owner);
            return prior!=null; // existing bad/cross-owner data is not treated as a new host
        }
    }

    private ReviewedNativeEnrollment? ReadPinLocked(string accountId,Guid owner)
    {
        try
        {
            if(owner==Guid.Empty)return null;
            string p=RecordPath(accountId);
            if(!SafeChain(_path) || !File.Exists(p) || (File.GetAttributes(p)&FileAttributes.ReparsePoint)!=0)return null;
            using var f=new FileStream(p,FileMode.Open,FileAccess.Read,FileShare.Read);
            if(f.Length is <=0 or >16_384)return null;
            var bytes=new byte[(int)f.Length]; f.ReadExactly(bytes);
            string sealedText=new UTF8Encoding(false,true).GetString(bytes);
            if(!sealedText.StartsWith("dpapi:",StringComparison.Ordinal))return null;
            string text=_unprotect(sealedText);
            if(!text.StartsWith(Purpose,StringComparison.Ordinal))return null;
            var pin=JsonSerializer.Deserialize<ReviewedNativeEnrollment>(text[Purpose.Length..]);
            return pin is { Version:1,Peer:{Valid:true},Target:not null } && pin.Target.AccountId==accountId &&
                pin.Owner==owner && pin.Id!=Guid.Empty && pin.CredentialRevision!=Guid.Empty?pin:null;
        }
        catch(Exception){return null;}
    }

    internal bool Remember(ReviewedNativeEnrollment request,NativeEnrollmentSelection current,Func<bool> authorized)
    {
        lock(_lock)
        {
            if(!current.Matches(request) || !WriteLocked(request,authorized))return false;
            if(request.AutoGranted)_denied.Remove(current.Target.AccountId);
            return true;
        }
    }

    internal bool DisarmRetainingPin(string accountId,Guid owner,Func<bool> current)
    {
        lock(_lock)
        {
            if(!current())return false;
            _denied.Add(accountId);
            var old=ReadPinLocked(accountId,owner);
            return old==null || WriteLocked(old with{PermitUnattended=false,CheckboxAuthority=false},current);
        }
    }

    private bool WriteLocked(ReviewedNativeEnrollment value,Func<bool> authorized)
    {
        string? temp=null;
        try
        {
            if(!authorized() || !SafeChain(_path))return false;
            Directory.CreateDirectory(_path);
            if(!SafeChain(_path))return false;
            string destination=RecordPath(value.Target.AccountId);
            if(File.Exists(destination) && (File.GetAttributes(destination)&FileAttributes.ReparsePoint)!=0)return false;
            string cipher=_protect(Purpose+JsonSerializer.Serialize(value));
            if(!cipher.StartsWith("dpapi:",StringComparison.Ordinal) || cipher.Length>16_384)return false;
            temp=Path.Combine(_path,Guid.NewGuid().ToString("N")+".tmp");
            using(var f=new FileStream(temp,FileMode.CreateNew,FileAccess.Write,FileShare.None))
            {
                f.Write(Encoding.UTF8.GetBytes(cipher)); f.Flush(true);
            }
            if(!authorized() || !SafeChain(_path))return false;
            File.Move(temp,destination,true);temp=null;
            return true;
        }
        catch(Exception){return false;}
        finally{if(temp!=null)TryDelete(temp);}
    }

    private string RecordPath(string id)=>Path.Combine(_path,
        Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(id)))+".bin");
    private static bool SafeChain(string path)
    {
        for(string? p=path;p!=null;p=Path.GetDirectoryName(p))
        {
            var d=new DirectoryInfo(p);
            if(d.Exists && (d.Attributes&FileAttributes.ReparsePoint)!=0)return false;
            if(File.Exists(p))return false;
        }
        return true;
    }
    private static void TryDelete(string path){try{File.Delete(path);}catch(Exception){}}
    internal static Guid OwnerBinding(string sid,string absoluteConfigPath) =>
        BoundGeneration("owner",sid,Path.GetFullPath(absoluteConfigPath).ToUpperInvariant());
    internal static Guid CredentialRevision(string accountId,string opaqueCipher)
    {
        if(!opaqueCipher.StartsWith("dpapi:",StringComparison.Ordinal) || opaqueCipher.Length>20_000)return Guid.Empty;
        try
        {
            if(Convert.FromBase64String(opaqueCipher[6..]).Length<32)return Guid.Empty;
            return BoundGeneration("credential",accountId,opaqueCipher);
        }
        catch(FormatException){return Guid.Empty;}
    }
    private static Guid BoundGeneration(string purpose,string a,string b) => new(
        SHA256.HashData(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(new[]{Purpose,purpose,a,b}))).AsSpan(0,16));
}
