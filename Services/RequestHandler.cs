using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using SoulLink.Models;

namespace SoulLink.Services
{
    /// <summary>把 IPC / 命令行请求翻译成动作并执行（服务端执行，调用方无感）。</summary>
    public static class RequestHandler
    {
        private static readonly SemaphoreSlim Gate = new SemaphoreSlim(1, 1);

        public static Task<IpcResponse> HandleAsync(InvokeRequest req, AppConfig shared)
            => HandleAsync(req, shared, sameWindowsUser: true);

        internal static async Task<IpcResponse> HandleAsync(InvokeRequest req, AppConfig shared, bool sameWindowsUser)
        {
            await Gate.WaitAsync().ConfigureAwait(false);
            try
            {
                return await HandleCoreAsync(req, shared, sameWindowsUser).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                LogBus.Error("执行异常：" + ex.Message);
                return new IpcResponse { Ok = false, Message = ex.Message };
            }
            finally
            {
                Gate.Release();
            }
        }

        private static async Task<IpcResponse> HandleCoreAsync(InvokeRequest req, AppConfig cfg, bool sameWindowsUser)
        {
            if (req.Show && string.IsNullOrEmpty(req.Action) && string.IsNullOrEmpty(req.Process)
                && string.IsNullOrEmpty(req.User) && string.IsNullOrEmpty(req.Account))
                return new IpcResponse { Ok = true, Message = "已唤起界面。" };

            // 1) 优先按保存好的动作执行
            string? name = req.Action;
            ActionItem? saved = null;
            if (!string.IsNullOrWhiteSpace(name))
                saved = cfg.Actions.FirstOrDefault(a => string.Equals(a?.Id, name, StringComparison.OrdinalIgnoreCase))
                    ?? cfg.Actions.FirstOrDefault(a => string.Equals(a?.Name, name, StringComparison.OrdinalIgnoreCase));

            if (saved != null)
                return await ExecuteSavedAsync(saved, req, cfg, sameWindowsUser).ConfigureAwait(false);

            // --action 也可能是 open / close / restart 这类类型关键字（兼容写法）
            if (!string.IsNullOrWhiteSpace(name) && IsKindKeyword(name!))
            {
                req.Kind = name!.ToLowerInvariant() switch
                {
                    "close" or "stop" or "kill" => ActionKind.Close,
                    "restart" => ActionKind.Restart,
                    _ => ActionKind.Launch
                };
                name = null;
            }

            // 指定了 --action 但没匹配到：直接报清楚，不要继续按临时目标猜
            if (!string.IsNullOrWhiteSpace(name) && string.IsNullOrEmpty(req.Process))
            {
                var names = cfg.Actions.Select(a => a.Name).Take(12).ToList();
                return new IpcResponse
                {
                    Ok = false,
                    ExitCode = 2,
                    Message = "找不到名叫「" + name + "」的动作。" +
                              (names.Count > 0
                                  ? "现有动作：" + string.Join("、", names) + "（名字里带空格时要用英文引号包起来）"
                                  : "请先在界面里新建一个动作。")
                };
            }

            // 2) 账号名也可能是动作名
            if (string.IsNullOrEmpty(req.Process) && !string.IsNullOrWhiteSpace(req.Account))
            {
                var byAccountAction = cfg.Actions.FirstOrDefault(a =>
                    string.Equals(a.Name, req.Account, StringComparison.OrdinalIgnoreCase));
                if (byAccountAction != null)
                    return await ExecuteSavedAsync(byAccountAction, req, cfg, sameWindowsUser, accountIsAction: true)
                        .ConfigureAwait(false);
            }

            // 3) 临时目标：--user / --account / 位置参数
            //   （密码已废弃：投送走 SYSTEM 计划任务 + WTSQueryUserToken，不需要凭据）
            string userName = "";
            Account? account = null;

            if (!string.IsNullOrWhiteSpace(req.Account))
            {
                var matches = cfg.Accounts.Where(a => string.Equals(a.Id, req.Account,
                    StringComparison.OrdinalIgnoreCase)).Take(2).ToArray();
                if (matches.Length == 0)
                {
                    string bare = SessionService.BareName(req.Account);
                    var named = cfg.Accounts.Where(a => string.Equals(a.UserName, req.Account, StringComparison.OrdinalIgnoreCase)
                        || string.Equals(a.UserName, bare, StringComparison.OrdinalIgnoreCase)).ToArray();
                    matches = named.Where(AccountScope.UsesLocalDelivery).Take(2).ToArray();
                    if (matches.Length == 0 && named.Length > 0)
                        return new IpcResponse { Ok = false, Message = "该账号未配置本机 Windows 会话。" };
                }
                if (matches.Length > 1)
                    return new IpcResponse { Ok = false, Message = "找到多个同名本机账号，请指定账号 ID。" };
                account = matches.SingleOrDefault();
                if (account != null && !AccountScope.UsesLocalDelivery(account))
                    return new IpcResponse { Ok = false, Message = "该账号未配置本机 Windows 会话。" };
            }

            if (account != null)
            {
                userName = account.UserName;
            }
            else if (!string.IsNullOrWhiteSpace(req.User))
            {
                userName = req.User!;
            }
            else if (!string.IsNullOrWhiteSpace(req.Account))
            {
                userName = req.Account!;
            }

            if (string.IsNullOrWhiteSpace(userName))
                return new IpcResponse { Ok = false, Message = "缺少目标账号：请用 --user <用户名> 或指定已保存的动作名。" };

            if (string.IsNullOrWhiteSpace(req.Process))
                return new IpcResponse { Ok = false, Message = "缺少程序路径：请用 --exe <完整路径> 或在界面里保存一个快捷动作。" };

            int? sessionOverride = req.Session ?? (account != null && account.SessionId > 0 ? account.SessionId : (int?)null);

            if (!AccountScope.Allows(userName,cfg)) return new IpcResponse { Ok=false,Message="主用户已被全局挂机账号模式排除" };
            var targetAccount = account ?? new Account { UserName = userName };
            var sessions = SessionService.FilterUsers(await SessionService.QueryAsync().ConfigureAwait(false));
            SessionInfo? session = sessionOverride.HasValue
                ? sessions.FirstOrDefault(s => s.Id == sessionOverride.Value && string.Equals(
                    SessionService.BareName(s.UserName), SessionService.BareName(userName), StringComparison.OrdinalIgnoreCase))
                : SessionService.Find(sessions, userName);

            if (session == null)
                return new IpcResponse
                {
                    Ok = false,
                    Message = "找不到用户 " + userName + " 的登录会话，请确认该用户已登录。",
                    ExitCode = 3
                };

            if (!await ActionService.EnsureToolAsync(cfg).ConfigureAwait(false))
                return new IpcResponse { Ok = false, Message = "需要管理员权限才能跨会话投送进程。" };

            var target = new ActionService.Target
            {
                Account = targetAccount,
                Session = session
            };

            if (req.Delay > 0)
            {
                LogBus.Info("延时 " + req.Delay + " 秒后执行");
                await Task.Delay(TimeSpan.FromSeconds(req.Delay)).ConfigureAwait(false);
            }

            ExecResult result;
            switch (req.Kind)
            {
                case ActionKind.Close:
                    result = await ActionService.CloseAsync(target, req.Process).ConfigureAwait(false);
                    break;
                case ActionKind.Restart:
                    result = await ActionService.RestartAsync(target, req.Process, req.Arguments).ConfigureAwait(false);
                    break;
                default:
                    result = await ActionService.LaunchAsync(target, req.Process, req.Arguments).ConfigureAwait(false);
                    break;
            }

            var detail = new List<string>
            {
                "用户：" + userName,
                "会话：" + session.Id + " (" + session.State + ")",
                "程序：" + req.Process
            };
            return ToResponse(result, detail);
        }

        private static async Task<IpcResponse> ExecuteSavedAsync(ActionItem action, InvokeRequest request, AppConfig config,
            bool sameWindowsUser, bool accountIsAction = false)
        {
            var targets = QuickActionPlan.Targets(action).ToArray();
            bool expanded = QuickActionPlan.IsBatch(action) || QuickActionPlan.IncludesTarget(action, QuickActionPlan.PrimaryId);
            if (expanded && !sameWindowsUser)
                return new IpcResponse { Ok = false, ExitCode = 2, Message = "此快捷动作要求命令发自 SoulLink 所在的 Windows 账号。" };

            string? accountSelector = accountIsAction ? null : request.Account;
            bool hasScope = !string.IsNullOrWhiteSpace(accountSelector) || !string.IsNullOrWhiteSpace(request.User)
                || request.Session.HasValue;
            if (hasScope && (targets.Length != 1 || !MatchesAccount(targets[0], accountSelector, config)
                || !MatchesAccount(targets[0], request.User, config)))
                return SavedTargetError();

            bool CheckScope() => QuickActionPlan.Targets(action).SequenceEqual(targets)
                && MatchesAccount(targets[0], accountSelector, config) && MatchesAccount(targets[0], request.User, config)
                && (request.Session is not { } id || MatchesSession(targets[0], id, config));
            if (request.Session.HasValue)
            {
                if (!sameWindowsUser || !CheckScope()) return SavedTargetError();
            }

            LogBus.Write(LogLevel.Run, "命令执行动作「" + action.Name + "」");
            var result = sameWindowsUser
                ? await ActionService.ExecuteQuickActionAsync(action, config, authorize: hasScope ? CheckScope : null).ConfigureAwait(false)
                : await ActionService.ExecuteAsync(action, config).ConfigureAwait(false);
            return ToResponse(result, new List<string> { "动作：" + action.Name });
        }

        private static IpcResponse SavedTargetError()
            => new() { Ok = false, ExitCode = 2, Message = "快捷动作的目标超出命令指定的账号或会话范围。" };

        private static bool MatchesAccount(string targetId, string? selector, AppConfig config)
        {
            if (string.IsNullOrWhiteSpace(selector)) return true;
            selector = selector.Trim();
            if (string.Equals(targetId, selector, StringComparison.OrdinalIgnoreCase)) return true;
            if (targetId == QuickActionPlan.PrimaryId)
                return selector is "主账号" or "主会话" || AccountScope.IsPrimaryUser(selector, config);

            var account = config.Accounts.FirstOrDefault(candidate => candidate.Id == targetId);
            return account != null && string.Equals(SessionService.BareName(account.UserName),
                SessionService.BareName(selector), StringComparison.OrdinalIgnoreCase);
        }

        private static bool MatchesSession(string targetId, int sessionId, AppConfig config)
        {
            if (sessionId <= 0) return false;
            if (targetId == QuickActionPlan.PrimaryId)
                return QuickActionPlan.ResolveCurrentPrimarySession()?.Id == sessionId;
            var account = config.Accounts.FirstOrDefault(candidate => candidate.Id == targetId);
            if (account == null || WtsSessionQuery.Enumerate(includeDomain: true) is not { } sessions) return false;
            var candidates = sessions.Select(session => new SessionInfo
            {
                Id = session.Id, UserName = session.UserName, SessionName = session.Station, State = session.State
            });
            return ActionService.Resolve(account, candidates, config, out _)?.Session.Id == sessionId;
        }

        private static bool IsKindKeyword(string s) => s.ToLowerInvariant() is
            "open" or "launch" or "start" or "close" or "stop" or "kill" or "restart";

        private static IpcResponse ToResponse(ExecResult r, List<string> detail)
        {
            LogBus.Write(r.Ok ? LogLevel.Ok : LogLevel.Error, r.Message);
            return new IpcResponse
            {
                Ok = r.Ok,
                Message = r.Message,
                Command = r.Command,
                ExitCode = r.Ok ? 0 : r.ExitCode == 0 ? 1 : r.ExitCode,
                ElapsedMs = r.ElapsedMs,
                AffectedCount = r.AffectedCount,
                Detail = detail
            };
        }
    }
}
