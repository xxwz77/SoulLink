using System.Collections.Immutable;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Win32.SafeHandles;

namespace SoulLink.CoopDogfood.Native;

// Optional interoperability only. No old service, executable, JS, assets,
// scheduling, launcher, or upload. These values are never first-party outcomes.
internal enum MojangScript { Group276, Bulk265 }
internal enum MojangCompatibilityStatus { Disabled, OwnershipConflict, Refused, Attached, Staged, AlreadyStaged, Armed, NoNewObservation, Unstable, Stale, Malformed, Duplicate, LocalHints }
internal enum MojangCrashHint { HostExpectedCountTimeout, GuestJoinTimeout, ScriptTimeoutUnspecified }
internal readonly record struct MojangHints(bool OnlineRequested, bool GainReported, MojangCrashHint? ScriptSymptom)
{
    internal bool Any => OnlineRequested || GainReported || ScriptSymptom is not null;
}
internal readonly record struct MojangResult(MojangCompatibilityStatus Status, MojangHints Hints = default);

// These values may include game identifiers; pass only from an already
// authenticated local host and keep them in this account's local boundary.
internal sealed record MojangBinding(CoopSelection Local, string Directory, MojangScript Script, string PinnedRevision,
    Guid ExclusiveOwnerGeneration, bool ExplicitOptIn, string? BulkOnlineLabel = null)
{ public override string ToString()=>nameof(MojangBinding); }
internal sealed record MojangMember(int Position, Guid Account, Guid Room, Guid Seat, string Uid, string Name)
{ public override string ToString()=>nameof(MojangMember); }
internal sealed record MojangAttempt(Guid AttemptId, Guid RideNonce, Guid LocalRoomNonce, Guid VerifiedMainRoom,
    SeatGrant Grant, ImmutableArray<MojangMember> Members)
{ public override string ToString()=>nameof(MojangAttempt); }
internal sealed record MojangObservationWindow(Guid AttemptId, Guid NativeInstance, DateTimeOffset From, DateTimeOffset Until);

// Does not accept raw paths/UID as identity; a production owner must prove
// valid protected profile, resolved canonical account, exclusive existing
// installation, dedicated file ownership, entitlement and actual attempt.
internal interface IMojangBindingAuthority
{
    bool IsCurrent(MojangBinding exact);
    bool AuthorizesRoster(MojangBinding exact, MojangAttempt attempt);
    bool IsCurrentRun(MojangBinding exact, MojangAttempt attempt, MojangObservationWindow window);
}

internal sealed class MojangFileBridge : IDisposable
{
    internal const string Revision = "bc8767bfaa96cc3076d7d366cd03b0c9488ded73";
    internal const string MatchFile = "匹配信息.json";
    internal const string CommandFile = "command.json";
    private const int MaxBytes = 32 * 1024, MaxCommands = 8;
    private static readonly TimeSpan StableDelay = TimeSpan.FromMilliseconds(75);
    private readonly MojangBinding _bound;
    private readonly IMojangBindingAuthority _authority;
    private readonly FileStream _lease;
    private readonly TimeProvider _clock;
    private readonly Lock _gate = new();
    private bool _closed;
    private int _cancelRequested;
    private Staged? _staged;
    private Armed? _armed;
    private Candidate? _candidate;
    private readonly HashSet<string> _seen = new(StringComparer.Ordinal);
    private MojangFileBridge(MojangBinding bound, IMojangBindingAuthority authority, FileStream lease, TimeProvider clock)
    { _bound=bound; _authority=authority; _lease=lease; _clock=clock; }

    internal static MojangFileBridge? TryAttach(MojangBinding bound, IMojangBindingAuthority? authority, TimeProvider clock,
        out MojangCompatibilityStatus status)
    {
        status=MojangCompatibilityStatus.Disabled;
        if (!OperatingSystem.IsWindows() || authority is null || !bound.ExplicitOptIn ||
            !Enum.IsDefined(bound.Script) || bound.PinnedRevision!=Revision || bound.ExclusiveOwnerGeneration==Guid.Empty ||
            bound.Local.Account==Guid.Empty || bound.Local.BindingGeneration==Guid.Empty || bound.Local.Room==Guid.Empty ||
            bound.Local.Seat==Guid.Empty || bound.Local.EntitlementGeneration==Guid.Empty ||
            (bound.Local.Role,bound.Local.RoomCategory) is not ((LocalRole.Main,LobbyRoomCategory.Main) or
                (LocalRole.Alternate,LobbyRoomCategory.Alternate)) ||
            (bound.Local.Role==LocalRole.Alternate&&!bound.Local.AlternateEnabled)) return null;
        FileStream? lease = null;
        try
        {
            if (!authority.IsCurrent(bound) || !SafeDirectory(bound.Directory))
            {status=MojangCompatibilityStatus.Refused;return null;}
            // The local lock serializes cooperating SoulLink instances. Only
            // the trusted provider can attest absence of an old companion
            // writer that doesn't cooperate with this lock.
            var lockPath=Path.Combine(bound.Directory,".soullink-coop-local.lock");
            lease=new FileStream(lockPath, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None, 512, FileOptions.DeleteOnClose);
            if (!FileStamp.TryRead(lease,lockPath,out _) || !authority.IsCurrent(bound))
            {status=MojangCompatibilityStatus.Refused;return null;}
            var bridge=new MojangFileBridge(bound,authority,lease,clock);
            lease=null;
            status=MojangCompatibilityStatus.Attached;
            return bridge;
        }
        catch (IOException) {status=MojangCompatibilityStatus.OwnershipConflict;return null;}
        catch (Exception e) when (e is UnauthorizedAccessException or ArgumentException or InvalidOperationException)
        {status=MojangCompatibilityStatus.Refused;return null;}
        finally {lease?.Dispose();}
    }

    // Called only for an explicit authorized handoff. This never launches
    // BetterGI. Existing match files, even byte-identical ones from an existing
    // program or previous process, are never overwritten or adopted.
    internal MojangResult StageMatch(MojangAttempt attempt, Func<bool> authorize)
    {
        lock(_gate)
        {
            string? temporary=null;
            FileStamp? temporaryIdentity=null;
            try
            {
                if (_bound.Script!=MojangScript.Group276 || !Current() || !authorize() ||
                    !Validate(attempt,out var members,out var self) || !Authorized(()=>_authority.AuthorizesRoster(_bound,attempt)))
                    return new(MojangCompatibilityStatus.Refused);
                byte[] payload=SerializeMatch(attempt,members,self);
                string hash=Hash(payload);
                if (_staged is { } had)
                {
                    var (known, file)=Read(MatchFile);
                    return had.Attempt==attempt.AttemptId && had.Hash==hash && known==FileState.Found &&
                        file!.Stamp==had.Stamp && file.Hash==hash
                            ? new(MojangCompatibilityStatus.AlreadyStaged) : new(MojangCompatibilityStatus.OwnershipConflict);
                }
                if (!IsAbsent(Path.Combine(_bound.Directory,MatchFile))) return new(MojangCompatibilityStatus.OwnershipConflict);
                temporary=Path.Combine(_bound.Directory,$".soullink-coop-{Guid.NewGuid():N}.tmp");
                FileStamp stamp;
                using(var fs=new FileStream(temporary,FileMode.CreateNew,FileAccess.Write,FileShare.None))
                {
                    if(!FileStamp.TryRead(fs,temporary,out var initial))return new(MojangCompatibilityStatus.Refused);
                    temporaryIdentity=initial;
                    fs.Write(payload); fs.Flush(flushToDisk:true);
                    if(!FileStamp.TryRead(fs,temporary,out stamp))return new(MojangCompatibilityStatus.Refused);
                }
                if(!Current() || !authorize() || !Authorized(()=>_authority.AuthorizesRoster(_bound,attempt)))
                    return new(MojangCompatibilityStatus.Refused);
                File.Move(temporary,Path.Combine(_bound.Directory,MatchFile),overwrite:false);
                temporary=null;
                // Store identity from the actual created file, not its basename.
                _staged=new(attempt.AttemptId,hash,stamp);
                var (observed, actual)=Read(MatchFile);
                if(observed!=FileState.Found || !actual!.Stamp.SameFile(stamp) || actual.Hash!=hash)
                    return new(MojangCompatibilityStatus.Unstable);
                _staged=new(attempt.AttemptId,hash,actual.Stamp);
                return new(MojangCompatibilityStatus.Staged);
            }
            catch (IOException) {return new(MojangCompatibilityStatus.OwnershipConflict);}
            catch (Exception ex) when(ex is UnauthorizedAccessException or ArgumentException or InvalidOperationException)
            {return new(MojangCompatibilityStatus.Refused);}
            finally
            {
                // Only this attempt's freshly generated staging path, never
                // the matching file, existing commands, or user assets.
                if(temporary is not null && temporaryIdentity is { } original && SafeDirectory(_bound.Directory))
                    TryDeleteOwnStaging(temporary,original);
            }
        }
    }

    internal MojangResult Arm(MojangAttempt attempt, MojangObservationWindow window)
    {
        lock(_gate)
        {
            if(!Current() || _armed is not null || !Validate(attempt,out var roster,out var self) ||
                window.AttemptId!=attempt.AttemptId || window.NativeInstance==Guid.Empty ||
                window.From>_clock.GetUtcNow() || window.Until<=_clock.GetUtcNow() ||
                window.Until<=window.From || window.Until-window.From>TimeSpan.FromHours(3) ||
                !Authorized(()=>_authority.AuthorizesRoster(_bound,attempt)) || !Authorized(()=>_authority.IsCurrentRun(_bound,attempt,window)))
                return new(MojangCompatibilityStatus.Refused);
            if(_bound.Script==MojangScript.Group276 && (_staged is not { } own || own.Attempt!=attempt.AttemptId ||
                own.Hash!=Hash(SerializeMatch(attempt,roster,self)) || !StillOurMatch(own)))
                return new(MojangCompatibilityStatus.OwnershipConflict);
            if(_bound.Script==MojangScript.Bulk265 && !ValidLocalText(_bound.BulkOnlineLabel))
                return new(MojangCompatibilityStatus.Refused);
            var baseline=Read(CommandFile);
            if(baseline.State is not (FileState.Missing or FileState.Found)) return new(MojangCompatibilityStatus.Unstable);
            if(!Current() || !Authorized(()=>_authority.IsCurrentRun(_bound,attempt,window)))
                return new(MojangCompatibilityStatus.Refused);
            _armed=new(attempt,window,roster,self,baseline.Value?.Hash);
            _candidate=null;
            _seen.Clear();
            return new(MojangCompatibilityStatus.Armed);
        }
    }

    internal MojangResult Observe()
    {
        lock(_gate)
        {
            var active=_armed;
            if(active is null || !CurrentRun(active)) return new(MojangCompatibilityStatus.Refused);
            var (state,file)=Read(CommandFile);
            if(state!=FileState.Found || file is null)
            {
                _candidate=null;
                return new(state==FileState.Missing?MojangCompatibilityStatus.NoNewObservation:MojangCompatibilityStatus.Unstable);
            }
            var now=_clock.GetUtcNow();
            if(file.Hash==active.BaselineHash || file.Stamp.Written<active.Window.From ||
                file.Stamp.Written>now.AddSeconds(2) || file.Stamp.Written>active.Window.Until)
            { _candidate=null; return new(MojangCompatibilityStatus.Stale); }
            if(_seen.Contains(file.Hash))return new(MojangCompatibilityStatus.Duplicate);
            if(_seen.Count>=64) return new(MojangCompatibilityStatus.Unstable);
            var tick=_clock.GetTimestamp();
            if(_candidate is not { } old || old.Stamp!=file.Stamp || old.Hash!=file.Hash)
            {
                _candidate=new(file.Stamp,file.Hash,tick);
                return new(MojangCompatibilityStatus.Unstable);
            }
            if(_clock.GetElapsedTime(old.SeenAt,tick)<StableDelay)return new(MojangCompatibilityStatus.Unstable);
            var hints=Parse(file.Bytes,active);
            if(!CurrentRun(active))return new(MojangCompatibilityStatus.Refused); // do not publish after cancellation/rebind
            _seen.Add(file.Hash);
            return hints;
        }
    }

    internal void Cancel()
    {
        Interlocked.Exchange(ref _cancelRequested,1);
        lock(_gate){_armed=null;_candidate=null;_seen.Clear();}
    }

    private bool Current() => !_closed && Volatile.Read(ref _cancelRequested)==0 && Authorized(()=>_authority.IsCurrent(_bound)) && SafeDirectory(_bound.Directory);
    private bool CurrentRun(Armed a) => Current() && a.Window.Until>_clock.GetUtcNow() &&
        Authorized(()=>_authority.AuthorizesRoster(_bound,a.Attempt) && _authority.IsCurrentRun(_bound,a.Attempt,a.Window)) &&
        (_bound.Script!=MojangScript.Group276 || _staged is { } own && StillOurMatch(own));
    private bool StillOurMatch(Staged own)
    {
        var (status,match)=Read(MatchFile);
        return status==FileState.Found && match!.Stamp==own.Stamp && match.Hash==own.Hash;
    }

    private bool Validate(MojangAttempt a,out MojangMember[] members,out MojangMember own)
    {
        members=[]; own=null!;
        var selection=_bound.Local; var grant=a.Grant;
        if (grant is null || a.AttemptId==Guid.Empty || a.RideNonce==Guid.Empty || a.LocalRoomNonce==Guid.Empty ||
            a.RideNonce==a.AttemptId || a.RideNonce==a.LocalRoomNonce || a.VerifiedMainRoom==Guid.Empty ||
            grant.AttemptId!=a.AttemptId || grant.Seat!=selection.Seat || grant.Room!=selection.Room ||
            grant.Role!=selection.Role || grant.ClaimId==Guid.Empty || grant.LeaseId==Guid.Empty ||
            grant.RosterRevision<=0 || grant.AuthoritySequence<=0 || grant.ExpiresAt<=_clock.GetUtcNow() ||
            a.Members.IsDefault || a.Members.Length!=4 ||
            a.Members.Any(x=>x is null || x.Account==Guid.Empty || x.Room==Guid.Empty || x.Seat==Guid.Empty ||
                !Uid(x.Uid) || !ValidLocalText(x.Name)))return false;
        members=a.Members.OrderBy(x=>x.Position).ToArray();
        if(members[0].Room!=a.VerifiedMainRoom || !members.Select(x=>x.Position).SequenceEqual([1,2,3,4]) ||
            members.Select(x=>x.Account).Distinct().Count()!=4 || members.Select(x=>x.Seat).Distinct().Count()!=4 ||
            members.Select(x=>x.Uid).Distinct(StringComparer.Ordinal).Count()!=4 ||
            members.Select(x=>x.Name).Distinct(StringComparer.OrdinalIgnoreCase).Count()!=4)return false;
        own=members.SingleOrDefault(x=>x.Account==selection.Account && x.Room==selection.Room && x.Seat==selection.Seat)!;
        return own is not null && (selection.Role!=LocalRole.Alternate || selection.AlternateEnabled && own.Position!=1);
    }

    private MojangResult Parse(byte[] bytes,Armed a)
    {
        try
        {
            ReadOnlyMemory<byte> utf=bytes;
            if(bytes.AsSpan().StartsWith(new byte[]{0xef,0xbb,0xbf}))utf=utf[3..];
            using var parsed=JsonDocument.Parse(utf,new JsonDocumentOptions{MaxDepth=10});
            if(!Fields(parsed.RootElement,out var root) || !root.TryGetValue("mojiang-command",out var marker) ||
                marker.ValueKind!=JsonValueKind.True || root.Count<3 || root.Count>1+2*MaxCommands ||
                (root.Count-1)%2!=0)return new(MojangCompatibilityStatus.Malformed);
            var commands=new HashSet<string>(StringComparer.Ordinal); bool online=false,gain=false; MojangCrashHint? symptom=null;
            for(int i=0;i<(root.Count-1)/2;i++)
            {
                string suffix=new('*',i);
                if(!StringField(root,"command"+suffix,out var action) || !commands.Add(action) ||
                    !root.TryGetValue("params"+suffix,out var raw) || !Fields(raw,out var values))
                    return new(MojangCompatibilityStatus.Malformed);
                if(action=="online")
                {
                    var room=_bound.Script==MojangScript.Group276?RoomLabel(a.Attempt):_bound.BulkOnlineLabel;
                    online=Exact(values,"username",a.Self.Name) && Exact(values,"uid",a.Self.Uid) &&
                        Exact(values,"room",room!) && values.TryGetValue("notHost",out var flag) &&
                        flag.ValueKind is JsonValueKind.True or JsonValueKind.False;
                    if(!online)return new(MojangCompatibilityStatus.Stale);
                }
                else if(action=="report-gain")
                {
                    gain=(_bound.Script==MojangScript.Bulk265 || a.Self.Position==1) && Exact(values,"gameAccount",a.Self.Name) &&
                        NaturalNumber(values,"expGain") && NaturalNumber(values,"moraGain");
                    if(!gain)return new(MojangCompatibilityStatus.Stale);
                }
                else if(action=="report-crash" && _bound.Script==MojangScript.Group276)
                {
                    symptom=ParseSymptom(values,a);
                    if(symptom is null)return new(MojangCompatibilityStatus.Stale);
                }
                // All others, including start-dragon or a literal reonline,
                // are ignored. Nothing is executed, uploaded, scheduled, or acknowledged.
            }
            var hints=new MojangHints(online,gain,symptom);
            return new(hints.Any?MojangCompatibilityStatus.LocalHints:MojangCompatibilityStatus.NoNewObservation,hints);
        }
        catch(JsonException){return new(MojangCompatibilityStatus.Malformed);}
    }

    private MojangCrashHint? ParseSymptom(Dictionary<string,JsonElement> envelope,Armed a)
    {
        if(!Exact(envelope,"rideIdentifier",a.Attempt.RideNonce.ToString("N")) ||
            !envelope.TryGetValue("crashInfo",out var raw) || !Fields(raw,out var info) ||
            !StringField(info,"rideTime",out var time) || !time.EndsWith('Z') ||
            !DateTimeOffset.TryParseExact(time,"yyyy-MM-dd'T'HH:mm:ss.fff'Z'",CultureInfo.InvariantCulture,
                DateTimeStyles.AssumeUniversal|DateTimeStyles.AdjustToUniversal,out var started) ||
            started<a.Window.From.AddSeconds(-1) || started>_clock.GetUtcNow() ||
            !info.TryGetValue("reporter",out var person) || !Fields(person,out var reporter) ||
            !Exact(reporter,"position",Position(a.Self.Position)) || !Exact(reporter,"uid",a.Self.Uid) ||
            !Exact(reporter,"username",a.Self.Name) || !Exact(info,"myPosition",Position(a.Self.Position)) ||
            !info.TryGetValue("rideMembers",out var team) || team.ValueKind!=JsonValueKind.Array || team.GetArrayLength()!=4 ||
            !StringField(info,"crashType",out var reason))return null;
        var found=new bool[4];
        foreach(var member in team.EnumerateArray())
        {
            if(!Fields(member,out var row) || !StringField(row,"position",out var p) || p.Length!=1 || p[0] is <'1' or >'4')return null;
            int index=p[0]-'1';
            if(found[index] || !Exact(row,"uid",a.Roster[index].Uid) || !Exact(row,"username",a.Roster[index].Name))return null;
            found[index]=true;
        }
        return reason switch
        {
            "waitForExpectedPlayers" when a.Self.Position==1=>MojangCrashHint.HostExpectedCountTimeout,
            "playerTimeoutEnterWorld" when a.Self.Position!=1=>MojangCrashHint.GuestJoinTimeout,
            "超时"=>MojangCrashHint.ScriptTimeoutUnspecified,
            _=>null
        };
    }

    private static bool NaturalNumber(Dictionary<string,JsonElement> o,string key) =>
        o.TryGetValue(key,out var n) && n.ValueKind==JsonValueKind.Number && n.TryGetInt64(out long v) && v is >=0 and <= 100_000_000;
    private static bool Fields(JsonElement e,out Dictionary<string,JsonElement> fields)
    {
        fields=new(StringComparer.Ordinal);
        if(e.ValueKind!=JsonValueKind.Object)return false;
        foreach(var p in e.EnumerateObject())
            if(fields.Count>=32 || !fields.TryAdd(p.Name,p.Value))return false;
        return true;
    }
    private static bool Exact(Dictionary<string,JsonElement> o,string key,string v)=>StringField(o,key,out var actual)&&actual==v;
    private static bool StringField(Dictionary<string,JsonElement> o,string key,out string value)
    {
        value="";
        if(!o.TryGetValue(key,out var v)||v.ValueKind!=JsonValueKind.String || v.GetString() is not { Length: > 0 and <= 96 } bounded)return false;
        value=bounded;return true;
    }
    private static bool Uid(string? u)=>u is { Length: >= 8 and <= 10 } && u.All(char.IsAsciiDigit) && u[0]!='0';
    private static bool ValidLocalText(string? n)=>n is { Length: > 0 and <= 64 } && n==n.Trim() && !n.EndsWith('.') && !WindowsDeviceName(n) &&
        !n.Any(c=>char.IsControl(c)||c is '\\' or '/' or ':' or '*' or '?' or '"' or '<' or '>' or '|');
    private static bool WindowsDeviceName(string n)
    {
        string baseName=n.Split('.',2)[0].TrimEnd().ToUpperInvariant();
        if(baseName is "CON" or "PRN" or "AUX" or "NUL" or "CONIN$" or "CONOUT$") return true;
        return baseName.Length==4 && (baseName.StartsWith("COM",StringComparison.Ordinal) ||
            baseName.StartsWith("LPT",StringComparison.Ordinal)) && baseName[3] is >= '0' and <= '9' or '¹' or '²' or '³';
    }
    private static bool Authorized(Func<bool> read)
    {
        try {return read();}
        catch(Exception e) when(e is IOException or UnauthorizedAccessException or ArgumentException or InvalidOperationException){return false;}
    }
    private static string Position(int n)=>n.ToString(CultureInfo.InvariantCulture);
    private static string RoomLabel(MojangAttempt a)=>"sl-"+a.LocalRoomNonce.ToString("N");
    private static string Hash(byte[] bytes)=>Convert.ToHexString(SHA256.HashData(bytes));

    private static byte[] SerializeMatch(MojangAttempt attempt,MojangMember[] members,MojangMember self) =>
        JsonSerializer.SerializeToUtf8Bytes(new
        {
            myPosition=Position(self.Position),
            teamMembers=members.Select(m=>new {position=Position(m.Position),uid=m.Uid,username=m.Name}),
            onlineInfo=new {gameName=self.Name,uid=self.Uid,targetRoom=RoomLabel(attempt),notHost=self.Position!=1,
                rideIdentifier=attempt.RideNonce.ToString("N")}
        });

    private static bool IsAbsent(string path)
    {
        try { _=File.GetAttributes(path); return false; }
        catch(FileNotFoundException) {return true;}
        catch(Exception ex) when(ex is IOException or UnauthorizedAccessException or ArgumentException){return false;}
    }

    private enum FileState { Missing, Found, Invalid }
    private sealed record Scan(FileStamp Stamp,string Hash,byte[] Bytes);
    private (FileState State,Scan? Value) Read(string name)
    {
        string path=Path.Combine(_bound.Directory,name);
        try
        {
            if((File.GetAttributes(path)&(FileAttributes.ReparsePoint|FileAttributes.Directory))!=0)return (FileState.Invalid,null);
            using var fs=new FileStream(path,FileMode.Open,FileAccess.Read,FileShare.Read,4096,FileOptions.SequentialScan);
            if(!FileStamp.TryRead(fs,path,out var pre) || pre.Length is <1 or > MaxBytes)return(FileState.Invalid,null);
            var bytes=new byte[(int)pre.Length];
            fs.ReadExactly(bytes);
            if(fs.ReadByte()!=-1 || !FileStamp.TryRead(fs,path,out var after) || after!=pre)return (FileState.Invalid,null);
            return (FileState.Found,new(after,Hash(bytes),bytes));
        }
        catch(FileNotFoundException){return (FileState.Missing,null);}
        catch(Exception ex) when(ex is IOException or UnauthorizedAccessException or ArgumentException){return (FileState.Invalid,null);}
    }

    private static void TryDeleteOwnStaging(string path,FileStamp original)
    {
        try
        {
            // Refuse if identity drifted; the authenticated owner excludes
            // other consumers in this path. Never delete target/command names.
            using(var fs=new FileStream(path,FileMode.Open,FileAccess.Read,FileShare.Read))
                if(!FileStamp.TryRead(fs,path,out var live)||!live.SameFile(original))return;
            File.Delete(path);
        }
        catch(Exception e) when(e is IOException or UnauthorizedAccessException or ArgumentException) { }
    }

    private static bool SafeDirectory(string path)
    {
        try
        {
            if(path.Length<4 || !char.IsAsciiLetter(path[0]) || path[1]!=':' || path[2]!='\\' ||
                !Path.IsPathFullyQualified(path) || Path.GetFullPath(path)!=path || Path.TrimEndingDirectorySeparator(path)!=path ||
                path.AsSpan(2).Contains(':') || path.Any(c=>c is '/' or '"' || char.IsControl(c)))return false;
            for(var cursor=new DirectoryInfo(path);cursor is not null;cursor=cursor.Parent)
                if(!cursor.Exists || (cursor.Attributes&FileAttributes.ReparsePoint)!=0)return false;
            return true;
        }
        catch(Exception e) when(e is IOException or UnauthorizedAccessException or ArgumentException){return false;}
    }

    private readonly record struct FileStamp(uint Volume,ulong Index,ulong Length,DateTimeOffset Written)
    {
        internal bool SameFile(FileStamp other)=>Volume==other.Volume && Index==other.Index;
        internal static bool TryRead(FileStream file,string path,out FileStamp result)
        {
            result=default;
            if(!GetFileInformationByHandle(file.SafeFileHandle,out var i) || i.Links!=1 ||
                (i.Flags&((uint)FileAttributes.ReparsePoint|(uint)FileAttributes.Directory))!=0)return false;
            var name=new StringBuilder(1024);
            uint length=GetFinalPathNameByHandleW(file.SafeFileHandle,name,(uint)name.Capacity,0);
            if(length==0||length>=name.Capacity||!string.Equals(name.ToString(),@"\\?\"+path,StringComparison.OrdinalIgnoreCase))return false;
            long time=(long)(((ulong)i.WriteHigh<<32)|i.WriteLow);
            if(time<0)return false;
            result=new(i.VolumeId,((ulong)i.IndexHigh<<32)|i.IndexLow,((ulong)i.LengthHigh<<32)|i.LengthLow,DateTimeOffset.FromFileTime(time));
            return true;
        }
    }
    [StructLayout(LayoutKind.Sequential)]
    private struct FileInfoByHandle
    {
        public uint Flags,CreatedLow,CreatedHigh,AccessLow,AccessHigh,WriteLow,WriteHigh,VolumeId,
            LengthHigh,LengthLow,Links,IndexHigh,IndexLow;
    }
    [DllImport("kernel32.dll",ExactSpelling=true)]
    [return:MarshalAs(UnmanagedType.Bool)] private static extern bool GetFileInformationByHandle(SafeFileHandle h,out FileInfoByHandle f);
    [DllImport("kernel32.dll",ExactSpelling=true,CharSet=CharSet.Unicode)]
    private static extern uint GetFinalPathNameByHandleW(SafeFileHandle h,StringBuilder buffer,uint chars,uint flags);

    private sealed record Staged(Guid Attempt,string Hash,FileStamp Stamp);
    private sealed record Armed(MojangAttempt Attempt,MojangObservationWindow Window,MojangMember[] Roster,MojangMember Self,string? BaselineHash);
    private sealed record Candidate(FileStamp Stamp,string Hash,long SeenAt);
    public void Dispose()
    {
        lock(_gate){if(_closed)return;_closed=true;_armed=null;_candidate=null;_seen.Clear();_lease.Dispose();}
    }
}
