using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace SoulLink.Services
{
    internal sealed record MiyousheTaskExecution(
        string BatchId,string Account,string Region,string TaskId,string GameUid,
        string State,int Retcode,string Detail,int Attempts,long DurationMs,long TsMs);
    internal sealed record MiyousheBatch(string BatchId,string Account,string State,long StartedAtMs,long EndedAtMs);

    /// <summary>统一游戏/社区签到 HTTP；不实现任何验证码/挑战参数。</summary>
    internal interface IMiyousheTaskClient
    {
        Task<MiyousheTaskExecution> GameAsync(string batch,string account,MiyousheCredential credential,MiyousheGameProfile game,string date,CancellationToken ct);
        Task<MiyousheTaskExecution> CommunityAsync(string batch,string account,MiyousheCredential credential,MiyousheCommunityProfile task,IReadOnlyList<string> forums,int maxRetries,int baseBackoff,Func<int,Task> delay,CancellationToken ct);
    }
    internal partial class MiyousheTaskClient : IMiyousheTaskClient
    {
        private readonly HttpClient _http;
        private readonly string _region;
        private readonly Func<CancellationToken, Task<bool>>? _stillConfirmed;
        internal MiyousheTaskClient(HttpClient http, string region, Func<CancellationToken, Task<bool>>? stillConfirmed = null)
            => (_http, _region, _stillConfirmed) = (http, region, stillConfirmed);

        public virtual async Task<MiyousheTaskExecution> GameAsync(string batch,string account,MiyousheCredential credential,
            MiyousheGameProfile game,string date,CancellationToken ct)
        {
            long start=NowMs();string id=game.GameBiz+"@"+game.Region;
            if(!game.ActVerified || game.ActId.Length==0 || game.EndpointBase.Length==0)
                return new(batch,account,game.Region,id,"","skipped",0,"act_id/端点未核实，未发送请求",0,0,NowMs());
            string uid="",region="";
            try
            {
                string rolesUrl=MiyousheCatalog.Regions[game.Region].ApiBase+"/binding/api/getUserGameRolesByCookie?game_biz="+Uri.EscapeDataString(game.GameBiz);
                using var rolesRequest = new HttpRequestMessage(HttpMethod.Get, rolesUrl);
                var roles=await SendAsync(rolesRequest,credential,"game_biz="+Uri.EscapeDataString(game.GameBiz),null,ct).ConfigureAwait(false);
                if(!roles.TryGetProperty("list",out var list) || list.ValueKind!=JsonValueKind.Array || list.GetArrayLength()==0)
                    return new(batch,account,game.Region,id,"","skipped",0,"未绑定该游戏角色",1,NowMs()-start,NowMs());
                var first=list[0];uid=Text(first,"game_uid");region=Text(first,"region");
                string query="act_id="+Uri.EscapeDataString(game.ActId)+"&lang=zh-cn";
                if(uid.Length>0) query+="&uid="+Uri.EscapeDataString(uid)+"&region="+Uri.EscapeDataString(region);
                using(var infoRequest=new HttpRequestMessage(HttpMethod.Get,game.EndpointBase+"/info?"+query))
                {
                    var info=await SendAsync(infoRequest,credential,query,null,ct).ConfigureAwait(false);
                    if(Bool(info,"is_sign")) return new(batch,account,game.Region,id,uid,"already",0,"今日已签到",1,NowMs()-start,NowMs());
                }
                var bodyObject=game.Region=="os" ? new Dictionary<string,object>{{"act_id",game.ActId}}
                    : new Dictionary<string,object>{{"act_id",game.ActId},{"region",region},{"uid",uid}};
                string body=JsonSerializer.Serialize(bodyObject);
                using var signRequest=new HttpRequestMessage(HttpMethod.Post,game.EndpointBase+"/sign"+(game.Region=="os"?"?lang=zh-cn":""))
                { Content=new StringContent(body,Encoding.UTF8,"application/json") };
                await SendAsync(signRequest,credential,null,body,ct).ConfigureAwait(false);
                return new(batch,account,game.Region,id,uid,"success",0,"签到成功",1,NowMs()-start,NowMs());
            }
            catch(MiyousheRequestException ex) when(ex.Retcode==-5003)
            { return new(batch,account,game.Region,id,uid,"already",-5003,"今日已签到",1,NowMs()-start,NowMs()); }
            catch(Exception ex) when(!ct.IsCancellationRequested)
            { return new(batch,account,game.Region,id,uid,StateFor(ex),Code(ex),"游戏签到失败（详见安全错误码）",1,NowMs()-start,NowMs()); }
        }

        private async Task<JsonElement> SendAsync(HttpRequestMessage request,MiyousheCredential credential,
            string? query,string? body,CancellationToken ct)
        {
            var profile=MiyousheCatalog.Regions[_region];
            if (credential.Region != _region) throw new InvalidOperationException("登录区域与请求区域不一致");
            request.Headers.TryAddWithoutValidation("Cookie",new MiyousheClient("", _http, _region).CookieHeader(credential));
            request.Headers.TryAddWithoutValidation("x-rpc-device_id",credential.DeviceId);
            request.Headers.TryAddWithoutValidation("x-rpc-client_type",_region=="cn"?"5":"4");
            request.Headers.TryAddWithoutValidation("x-rpc-app_version","2.70.1");
            request.Headers.TryAddWithoutValidation("Referer",profile.Referer);
            request.Headers.TryAddWithoutValidation("User-Agent","SoulLink/3.3");
            string salt = MiyousheService.EffectiveDsSalt(App.Config.Settings, _region);
            if(salt.Length==0 && _region=="cn") throw new InvalidOperationException("该区域 DS salt 未配置");
            if(salt.Length>0) request.Headers.TryAddWithoutValidation("DS",MiyousheClient.CreateDs(salt,body,query));
            return await ReadResponseAsync(request,ct).ConfigureAwait(false);
        }

        private async Task<JsonElement> ReadResponseAsync(HttpRequestMessage request, CancellationToken ct)
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(20));
            ct = timeout.Token;
            using var response=await _http.SendAsync(request,HttpCompletionOption.ResponseHeadersRead,ct).ConfigureAwait(false);
            if(!response.IsSuccessStatusCode) throw new MiyousheRequestException((int)response.StatusCode,"请求失败");
            await response.Content.LoadIntoBufferAsync(1_000_000,ct).ConfigureAwait(false);
            string text=await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            try
            {
                using var doc = JsonDocument.Parse(text);
                if (doc.RootElement.ValueKind != JsonValueKind.Object || !int.TryParse(Text(doc.RootElement, "retcode"), out int code))
                    throw new InvalidDataException("缺少接口状态");
                if(code!=0) throw new MiyousheRequestException(code,"请求失败");
                if(!doc.RootElement.TryGetProperty("data",out var data)) throw new InvalidDataException("缺少 data");
                MiyousheClient.CheckVerification(data);
                return data.Clone();
            }
            catch(JsonException){throw new InvalidDataException("响应格式无效");}
        }

        private static string Text(JsonElement e,string name)=>e.TryGetProperty(name,out var v)?v.ValueKind==JsonValueKind.String?v.GetString()??"":v.GetRawText():"";
        private static bool Bool(JsonElement e,string name)=>e.TryGetProperty(name,out var v)&&(v.ValueKind==JsonValueKind.True||Text(e,name)=="1");
        private static int Code(Exception ex)=>ex is MiyousheRequestException r?r.Retcode:-1;
        private static string StateFor(Exception ex)=>MiyousheRequestException.StateFor(ex);
        private static long NowMs()=>DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
    }
}
