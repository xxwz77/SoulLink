using SoulLink.Models;
using SoulLink.Services;

// Offline fixture. The test launcher creates only inert files and junctions below the specified D/E test root.
internal static class BgiTaskDirectoryCheck
{
    static void Main(string[] args)
    {
        string root=Path.GetFullPath(args.Single());
        if (!Directory.Exists(root) || !Path.GetFileName(root).StartsWith("bgi-dir-test-", StringComparison.Ordinal) ||
            Path.GetPathRoot(root) is not ("D:\\" or "E:\\")) throw new ArgumentException("Isolated fixture required.");
        string Exe(string rel)=>Path.Combine(root,rel,"BetterGI.exe");
        var a=Exe(@"real\a");var b=Exe("beta");var g=Exe("gamma");var x=Exe("other");
        int passed=0;
        void Run(string name,Action<Config> edit,bool logs,bool write)
        {
            var cfg=App.Config=new AppConfig();
            cfg.Accounts=[new("1","alpha"),new("2","beta"),new("3","gamma"),new("4","hidden")];
            BgiPathResolver.InvalidateCache();
            BgiLogWatcher.Active.Clear();
            AccountStateCenter.Snapshot=null;
            BgiPathResolver.Pin("alpha",a);
            BgiPathResolver.Pin("beta",b);
            BgiPathResolver.Pin("gamma",g);
            edit(cfg.Settings);
            bool Conflict(bool writable,bool refresh) =>
                BgiPathResolver.FindTaskDirectoryConflict(cfg,"1",a,writable,refresh,1)!=null;
            bool task=Conflict(false,true);
            bool group=Conflict(true,true);
            if(task!=logs||group!=write)
                throw new InvalidOperationException($"{name}: actual={task}/{group} expected={logs}/{write}");
            if(name=="after-clear" && (BgiPathResolver.GetBoundPath("hidden")!="" ||
                BgiPathResolver.GetPath("hidden")!=a || cfg.Settings.BgiPaths.ContainsKey("hidden")))
                throw new InvalidOperationException("Clear lost old path history or repinned it.");
            Console.WriteLine($"PASS {name} logConflict={task} writeConflict={group}");
            passed++;
        }
        void Active(string f)=>BgiLogWatcher.Active.Add(new(4,f,DateTime.Now));
        Run("no-binding",s=>{},false,false);
        Run("known-only",s=>s.BgiKnownPaths["hidden"]=[a],false,false);
        Run("after-clear",s=>{s.BgiPaths["hidden"]=a;s.BgiKnownPaths["hidden"]=[a];s.BgiPinnedUsers.Add("hidden");BgiPathResolver.ClearBinding("hidden");},false,false);
        Run("snapshot-only",s=>AccountStateCenter.Snapshot=new(a),false,false);
        Run("hidden-legacy",s=>s.BgiPaths["hidden"]=a,true,true);
        Run("hidden-pinned",s=>{s.BgiPinnedUsers.Add("hidden");s.BgiPaths["hidden"]=a;},true,true);
        Run("hidden-live",s=>Active(a),true,true);
        Run("different-live",s=>{s.BgiKnownPaths["hidden"]=[a];Active(x);},false,false);
        Run("pinned-elsewhere-live",s=>{BgiPathResolver.Pin("hidden",x); Active(a);},true,true);
        Run("second-instance-live",s=>{Active(x);Active(a);},true,true);
        Run("same-dir-junction",s=>s.BgiPaths["hidden"]=Exe("direct"),true,true);
        Run("parent-junction",s=>s.BgiPaths["hidden"]=Exe(@"parent\a"),true,true);
        Run("log-only-junction",s=>s.BgiPaths["hidden"]=Exe("log-share"),true,true);
        Run("user-only-junction",s=>s.BgiPaths["hidden"]=Exe("user-share"),false,true);
        Run("known-junction",s=>s.BgiKnownPaths["hidden"]=[Exe("direct")],false,false);
        Run("removed-binding",s=>{s.BgiPaths["hidden"]=a;App.Config.Accounts.RemoveAt(3);},false,false);
        Run("remote-only",s=>{s.BgiPaths["hidden"]=a;App.Config.Accounts[3]=new("4","hidden","nonlocal");},false,false);
        Run("hidden-overlap-live",s=>{s.BgiPaths["hidden"]=a;Active(x);},true,true);
        Run("stale-path-other-exe",s=>s.BgiPaths["hidden"]=Path.Combine(Path.GetDirectoryName(a)!,"old.exe"),true,true);
        Run("same-session",s=>BgiLogWatcher.Active.Add(new(1,a,DateTime.Now)),false,false);
        Run("unregistered-running-session",s=>BgiLogWatcher.Active.Add(new(20,a,DateTime.Now)),true,true);
        Run("hidden-live-different",s=>Active(x),false,false);
        int before=BgiLogWatcher.Scans;
        for (int i=0;i<8;i++)
            if (BgiPathResolver.FindTaskDirectoryConflict(App.Config,"1",a,sessionId:1)!=null)
                throw new InvalidOperationException("Repeated checks changed the outcome.");
        if (BgiLogWatcher.Scans-before>1) throw new InvalidOperationException("High-frequency rescans.");
        Active(a);
        if (BgiPathResolver.FindTaskDirectoryConflict(App.Config,"1",a,refresh:true,sessionId:1)==null)
            throw new InvalidOperationException("Did not recheck new peer before dispatch.");
        void CheckSession(string name,int sessionId,int[] instances,List<SessionInfo> fresh,bool blocked,int queries)
        {
            var cfg=App.Config;
            AccountStateCenter.Sessions.Clear();
            SessionService.Fresh=fresh;
            SessionService.Queries=0;
            BgiLogWatcher.Active.Clear();
            foreach(var instance in instances) BgiLogWatcher.Active.Add(new(instance,a,DateTime.Now));
            int scans=BgiLogWatcher.Scans;
            var result=BgiPathResolver.CheckInitialTaskDirectoryAsync(cfg,cfg.Accounts[0],a,true,sessionId)
                .GetAwaiter().GetResult();
            if((result!=null)!=blocked||SessionService.Queries!=queries||BgiLogWatcher.Scans!=scans+1)
                throw new InvalidOperationException(name);
            Console.WriteLine($"PASS {name} blocked={blocked} queries={queries} scans=1");
            passed++;
        }
        CheckSession("known session",1,[1,1],[],false,0);
        CheckSession("known foreign session",1,[1,4],[],true,0);
        CheckSession("no session or collision",0,[],[],false,0);
        CheckSession("restored same session",0,[1,1],[new(1,"alpha")],false,1);
        CheckSession("different live owner",0,[4],[new(1,"alpha"),new(4,"hidden")],true,1);
        CheckSession("missing mapping",0,[1],[],true,1);
        CheckSession("ambiguous mapping",0,[1],[new(1,"alpha"),new(7,"alpha")],true,1);
        CheckSession("ambiguous session ID",0,[1],[new(1,"alpha"),new(1,"hidden")],true,1);
        CheckSession("two competing live sessions",0,[1,4],[new(1,"alpha"),new(4,"hidden")],true,0);
        Console.WriteLine($"PASS {passed} cases and bounded polling with fresh recheck");
    }
}

namespace SoulLink.Models {
 public record Account(string Id,string UserName,string RdpHost="",string LanAgentBinding="");
 public record SessionInfo(int Id,string UserName);
 public record BgiAfterUpdateAction(bool StartsTask=false);
 public class AppConfig { public List<Account> Accounts=new();public Config Settings=new(); }
 public class Config {
   public bool OnlyAutomationAccounts=true,BgiMigrated=false;
   public Dictionary<string,string> BgiPaths=new(StringComparer.OrdinalIgnoreCase);
   public Dictionary<string,List<string>> BgiKnownPaths=new(StringComparer.OrdinalIgnoreCase);
   public List<string> BgiPinnedUsers=new();
   public BgiAfterUpdateAction GetBgiUpdateAction(string user,string path)=>new();
   public void SetBgiUpdateAction(string user,BgiAfterUpdateAction a){}
 }
}
namespace SoulLink.Services{
 static class App { public static AppConfig Config=new(); public static bool IsCoopClient => false; }
 static class ConfigStore {public static void Save(AppConfig c)=>throw new InvalidOperationException("No persisted data in fixture");}
 static class RdpSessionOperation{internal static bool UsesLocalSession(string h,bool paired)=>h==""&&!paired;}
 static class SessionService{
   public static string CurrentUser=>"hidden"; public static int CurrentSessionId => 4;
   public static string BareName(string user)=>user.Split('\\').Last();
   public static SessionInfo? Find(List<SessionInfo> s,string name)=>s.FirstOrDefault(x=>x.UserName==name);
   public static int Queries;
   public static List<SessionInfo> Fresh=[];
   public static Task<List<SessionInfo>> QueryAsync(){Queries++;return Task.FromResult(Fresh);}
 }
 public static class BgiLogWatcher{
   public record Instance(int SessionId,string ExePath,DateTime StartTime);
   public static List<Instance> Active=new();
   public static Dictionary<int,Instance> Discover()=>Active.GroupBy(x=>x.SessionId).ToDictionary(x=>x.Key,x=>x.First());
   public static int Scans; public static List<Instance> DiscoverAll(){Scans++;return Active;}
 }
 static class AccountStateCenter{
   internal record State(string BgiPath,bool HasSession=false,bool BgiRunning=false,int SessionId=4);
   internal static State? Snapshot;
   internal static State? GetByUser(string name)=>name=="hidden"?Snapshot:null;
   internal static DateTime LastRefresh=>DateTime.Now;
   internal static List<SessionInfo> Sessions=[new(1,"alpha"),new(2,"beta"),new(3,"gamma"),new(4,"hidden")];
 }
}
