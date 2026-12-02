using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;
using Microsoft.Data.Sqlite;

namespace SoulLink.Services;

internal static class MessageSubscriptions
{
    internal const string ModuleId = "message-subscriptions";
    internal const string QqId = "qq-bot";
    internal sealed record Topic(string Id,string Label,string? Module = null);
    internal sealed record Rule(bool Enabled=false,string Account="",string Contains="",long MinMora=0,int CooldownSeconds=0);
    internal sealed record Notice(long Id,long At,string Kind,string Account,string Title,string Body);
    private sealed record Candidate(string Key,long At,string Kind,string Account,string Title,string Body,long Mora=0,string Match="");
    internal static readonly Topic[] Topics = [
        new("sign.cn.success","国服签到成功或今日已签",MiyousheModules.DomesticId),
        new("sign.cn.failed","国服签到失败或需要登录",MiyousheModules.DomesticId),
        new("sign.os.success","国际服签到成功或今日已签",MiyousheModules.OverseasId),
        new("sign.os.failed","国际服签到失败或需要登录",MiyousheModules.OverseasId),
        new("lobby.depart","联机大厅发车"), new("mojan.depart","莫酱发车",DesktopPlugins.MojanId),
        new("run.complete","配置组运行结束"),new("run.failed","配置组异常结束"),new("run.error","BGI 错误日志"),
        new("dogfood","狗粮收益结算") ];
    internal static bool Available(Topic topic) => topic.Module == null || DesktopPlugins.IsModuleRunning(topic.Module);
    internal static bool Enabled => DesktopPlugins.IsModuleRunning(ModuleId);
    private static Session? _active;
    private static Session Current => Volatile.Read(ref _active) is { IsCurrent:true } s && Enabled ? s :
        throw new InvalidOperationException("消息订阅模块尚未启用。");
    internal static Dictionary<string,Rule> ReadRules() => Current.Rules();
    internal static void SetRule(string kind, Rule rule) => Current.SetRule(kind,rule);
    internal static object Feed(long? after, HashSet<string> accounts)
    {
        if (!Enabled || Volatile.Read(ref _active) is not { IsCurrent:true } session)
            return new { ok=true,enabled=false,cursor=0,messages=Array.Empty<Notice>() };
        return session.Read(after,accounts);
    }
    internal static IDisposable Start()
    {
        var session = new Session();
        if (Interlocked.CompareExchange(ref _active,session,null) != null)
        {
            session.Dispose();
            throw new InvalidOperationException("通知订阅已经启动。");
        }
        session.Attach();
        return session;
    }
    internal static void MojanDeparted(string account,string ride) =>
        Volatile.Read(ref _active)?.Offer(new("mojan/"+ride+"/"+account.ToUpperInvariant(),Now(),"mojan.depart",account,"莫酱已发车","联机任务已启动。"));
    private static long Now() => DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();

    private sealed class Session : IDisposable
    {
        private readonly object _identity = RemoteLink.DesktopPluginSession ?? throw new InvalidOperationException("请先登录 SoulLink。");
        private readonly string _db;
        private readonly string _source;
        private readonly object _ruleGate = new();
        private Dictionary<string,Rule> _rules = new();
        private readonly Channel<Candidate> _events = Channel.CreateBounded<Candidate>(new BoundedChannelOptions(2048)
            { SingleReader=true, FullMode=BoundedChannelFullMode.Wait });
        private int _closed;
        internal bool IsCurrent => Volatile.Read(ref _closed)==0 && ReferenceEquals(_identity,RemoteLink.DesktopPluginSession);
        internal Session()
        {
            var profile=RemoteLink.State;
            string key=Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(profile.Endpoint+"\n"+profile.Username)));
            var folder=Path.Combine(AppIdentity.DataDir,"notification-history");
            Directory.CreateDirectory(folder);
            _db=new SqliteConnectionStringBuilder { DataSource=Path.Combine(folder,key+".db"),DefaultTimeout=3 }.ToString();
            using var db=Open();
            using var cmd=db.CreateCommand();
            cmd.CommandText="""
                PRAGMA journal_mode=WAL;
                CREATE TABLE IF NOT EXISTS rules(kind TEXT PRIMARY KEY, enabled INTEGER, account TEXT, keyword TEXT, amount INTEGER, cooldown INTEGER);
                CREATE TABLE IF NOT EXISTS messages(id INTEGER PRIMARY KEY AUTOINCREMENT,stamp TEXT NOT NULL UNIQUE,at INTEGER NOT NULL,
                    kind TEXT NOT NULL,account TEXT NOT NULL,title TEXT NOT NULL,body TEXT NOT NULL);
                CREATE INDEX IF NOT EXISTS messages_kind_windows_account_at ON messages(kind,account COLLATE WINDOWS_ACCOUNT,at);
                CREATE TABLE IF NOT EXISTS feed_identity(id INTEGER PRIMARY KEY CHECK(id=1), source TEXT NOT NULL);
                INSERT OR IGNORE INTO feed_identity VALUES(1,lower(hex(randomblob(16))));
                """;
            cmd.ExecuteNonQuery();
            cmd.CommandText="SELECT source FROM feed_identity WHERE id=1";
            _source=(string)cmd.ExecuteScalar()!;
            cmd.CommandText="SELECT kind,enabled,account,keyword,amount,cooldown FROM rules";
            using var reader=cmd.ExecuteReader();
            while(reader.Read()) _rules[reader.GetString(0)]=new(reader.GetBoolean(1),reader.GetString(2),reader.GetString(3),
                reader.GetInt64(4),reader.GetInt32(5));
        }
        private SqliteConnection Open()
        {
            var db = new SqliteConnection(_db);
            db.Open();
            db.CreateCollation("WINDOWS_ACCOUNT", StringComparer.OrdinalIgnoreCase.Compare);
            return db;
        }
        internal Dictionary<string,Rule> Rules() { lock (_ruleGate) return new(_rules); }
        internal void SetRule(string kind,Rule rule)
        {
            if (!Topics.Any(t=>t.Id==kind && Available(t)) || rule.Account.Length>128 || rule.Contains.Length>120 ||
                rule.MinMora<0 || rule.CooldownSeconds is <0 or >86400) throw new ArgumentException("订阅条件无效。");
            lock(_ruleGate)
            {
                using var db=Open();
                using var cmd=db.CreateCommand();
                cmd.CommandText="INSERT OR REPLACE INTO rules VALUES($k,$e,$a,$w,$m,$c)";
                cmd.Parameters.AddWithValue("$k",kind); cmd.Parameters.AddWithValue("$e",rule.Enabled);
                cmd.Parameters.AddWithValue("$a",rule.Account.Trim()); cmd.Parameters.AddWithValue("$w",rule.Contains.Trim());
                cmd.Parameters.AddWithValue("$m",rule.MinMora); cmd.Parameters.AddWithValue("$c",rule.CooldownSeconds);
                cmd.ExecuteNonQuery();
                _rules[kind]=rule with { Account=rule.Account.Trim(),Contains=rule.Contains.Trim() };
            }
        }
        internal void Attach()
        {
            MiyousheBatchService.SignBatchRecorded+=Sign;
            RunRecordStore.LiveErrorRecorded+=Error;
            RunRecordStore.LiveRunClosed+=Run;
            LobbyApi.RoomDeparted+=Depart;
            _=Task.Run(WriteLoop);
        }
        public void Dispose()
        {
            Interlocked.Exchange(ref _closed,1);
            Interlocked.CompareExchange(ref _active,null,this);
            MiyousheBatchService.SignBatchRecorded-=Sign;
            RunRecordStore.LiveErrorRecorded-=Error;
            RunRecordStore.LiveRunClosed-=Run;
            LobbyApi.RoomDeparted-=Depart;
            _events.Writer.TryComplete();
        }
        private void Sign(string batch,string account,string region,string status)
        {
            bool good=status is "success" or "already";
            string body=status switch { "already"=>"今日已签", "success"=>"签到成功","needs_login"=>"凭据失效，请重新登录。",_=>"签到失败，请查看签到记录。" };
            Offer(new(batch,Now(),$"sign.{region}.{(good?"success":"failed")}",account,region=="os"?"HoYoLAB 签到":"米游社签到",body));
        }
        private void Error(ErrorRecord error)
        {
            if (error.Account.Length==0) return;
            string text=error.Message.Length>240?error.Message[..240]:error.Message;
            Offer(new(error.Account.ToUpperInvariant()+"/"+error.ContentHash,error.TsMs,"run.error",error.Account,"BGI 运行异常",text,Match:error.Message));
        }
        private void Run(RunClose run)
        {
            bool success=run.State=="Finished";
            Offer(new(run.RunId,run.EndAtMs,success?"run.complete":"run.failed",run.LiveAccount,
                success?"配置组已完成":"配置组异常结束",run.GroupName+" · "+run.State,Match:run.GroupName));
            if(run.DogfoodExp>0 || run.DogfoodMora>0) Offer(new(run.RunId,run.EndAtMs,"dogfood",run.LiveAccount,
                "狗粮收益已结算",$"{run.GroupName} · 经验 {run.DogfoodExp:N0} · 摩拉 {run.DogfoodMora:N0}",run.DogfoodMora,run.GroupName));
        }
        private void Depart(string dispatch) => Offer(new(dispatch,Now(),"lobby.depart","","联机大厅已发车","房间已确认发车。"));
        private Rule? Match(Candidate item)
        {
            if (!Enabled || !IsCurrent || !Topics.Any(t=>t.Id==item.Kind && Available(t))) return null;
            lock (_ruleGate)
                return _rules.TryGetValue(item.Kind,out var r) && r.Enabled &&
                    (r.Account.Length==0 || string.Equals(r.Account,item.Account,StringComparison.OrdinalIgnoreCase)) &&
                    item.Mora>=r.MinMora && (r.Contains.Length==0 || (item.Match+" "+item.Body).Contains(r.Contains,StringComparison.OrdinalIgnoreCase))
                    ? r : null;
        }
        internal void Offer(Candidate item)
        {
            if (Match(item)!=null && !_events.Writer.TryWrite(item)) LogBus.Warn("消息订阅队列已满");
        }
        private async Task WriteLoop()
        {
            await foreach(var item in _events.Reader.ReadAllAsync())
            {
                try
                {
                    if(Match(item) is not { } rule) continue;
                    using var db=Open();
                    using var cmd=db.CreateCommand();
                    cmd.CommandText="""
                        INSERT OR IGNORE INTO messages(stamp,at,kind,account,title,body)
                        SELECT $stamp,$at,$kind,$a,$t,$b WHERE $cool=0 OR NOT EXISTS(
                            SELECT 1 FROM messages WHERE kind=$kind AND account=$a COLLATE WINDOWS_ACCOUNT AND at>$at-$cool);
                        """;
                    cmd.Parameters.AddWithValue("$stamp",item.Kind+"/"+item.Key);
                    cmd.Parameters.AddWithValue("$at",item.At); cmd.Parameters.AddWithValue("$kind",item.Kind);
                    cmd.Parameters.AddWithValue("$a",item.Account); cmd.Parameters.AddWithValue("$t",item.Title);
                    cmd.Parameters.AddWithValue("$b",item.Body); cmd.Parameters.AddWithValue("$cool",rule.CooldownSeconds*1000L);
                    if (cmd.ExecuteNonQuery() != 1) continue;
                    cmd.CommandText="DELETE FROM messages WHERE id <= (SELECT MAX(id)-2000 FROM messages)";
                    cmd.ExecuteNonQuery();
                    if (IsCurrent && Enabled) ModuleMessaging.Notify(item.Account,item.Title,item.Body);
                }
                catch(Exception ex) { App.AppendErrorLog("MessageSubscriptions.Write",ex); }
            }
        }
        internal object Read(long? after,HashSet<string> allowed)
        {
            using var db=Open();
            using var cmd=db.CreateCommand();
            cmd.CommandText="SELECT COALESCE(MAX(id),0) FROM messages";
            long end=Convert.ToInt64(cmd.ExecuteScalar(),CultureInfo.InvariantCulture);
            long cursor=after??end;
            if(cursor>end) cursor=end;
            cmd.CommandText="SELECT id,at,kind,account,title,body FROM messages WHERE id>$id ORDER BY id LIMIT 100";
            cmd.Parameters.AddWithValue("$id",cursor);
            using var reader=cmd.ExecuteReader();
            List<Notice> rows=[];
            while(reader.Read())
            {
                cursor=reader.GetInt64(0);
                string account=reader.GetString(3), kind=reader.GetString(2);
                if ((account.Length==0 || allowed.Contains(account)) && Topics.Any(t=>t.Id==kind && Available(t)))
                    rows.Add(new(cursor,reader.GetInt64(1),kind,account,reader.GetString(4),reader.GetString(5)));
            }
            var visible = IsCurrent ? rows : [];
            return new {ok=true,enabled=IsCurrent,source=_source,cursor,messages=visible.Select(m=>new {
                id=m.Id,at=m.At,kind=m.Kind,account=m.Account,title=m.Title,body=m.Body }).ToArray()};
        }
    }
}
