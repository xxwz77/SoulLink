using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using SoulLink.Models;

namespace SoulLink.Services
{
    /// <summary>
    /// 手动代理模式。
    ///
    /// ★ 设计目标就是"简单"：
    ///   开关打开 → 完全不自动投送，只在本机准备管道，等用户自己启动代理。
    ///   开关关闭 → 撤销等待，恢复自动投送。
    ///
    /// 为什么不再用"检测有没有手动代理"：
    ///   手动代理与 Broker 自动代理同名同进程（SoulLink.Agent.exe），
    ///   靠进程名/命令行反推既不可靠、也不可解释。开关是用户明确声明的状态，
    ///   程序只需照着执行，不需要猜。
    /// </summary>
    public static class ManualAgentMode
    {
        /// <summary>正在等待手动代理的通道（会话号 → 通道）。</summary>
        private static readonly Dictionary<int, RelayClient> Waiting = new Dictionary<int, RelayClient>();
        private static readonly HashSet<RelayClient> Connected = new();
        private static readonly Lock Gate = new();
        private static int _scanning;
        private static long _localDeliveryRevision;

        /// <summary>
        /// 手动代理接入后的事件（会话号, 通道）。
        /// 由界面层订阅并调用 RdpConsole.AttachManualRelay 完成挂接：
        /// 只有挂接之后宿主才会把热键配置推给代理、并订阅 HotkeyPressed，
        /// 否则会表现为"显示接入成功但侧键没反应"。
        /// </summary>
        public static event Action<int, RelayClient>? Attached;
        internal static event Action? LocalDeliveryChanged;
        internal static long LocalDeliveryRevision => Volatile.Read(ref _localDeliveryRevision);
        internal static void NotifyLocalDeliveryChanged()
        {
            Interlocked.Increment(ref _localDeliveryRevision);
            LocalDeliveryChanged?.Invoke();
        }

        public static bool Enabled => App.Config.Settings.ManualAgentMode;

        private static bool UsesManualDelivery(Account account)
            => AccountScope.UsesLocalDelivery(account) && !AccountScope.IsPrimaryUser(account);

        /// <summary>当前正在等待手动代理的会话号。</summary>
        public static List<int> WaitingSessions()
        {
            lock (Gate) return Waiting.Keys.OrderBy(x => x).ToList();
        }

        public static bool IsWaiting(int sessionId)
        {
            lock (Gate) return Waiting.ContainsKey(sessionId);
        }

        /// <summary>
        /// 打开或关闭手动模式。返回给用户看的说明。
        /// </summary>
        public static async Task<string> SetEnabledAsync(bool enabled)
        {
            App.Config.Settings.ManualAgentMode = enabled;
            AgentSync.RequestRecheck("手动代理模式已变更");
            try { ConfigStore.Save(App.Config); } catch { }

            if (!enabled)
            {
                await StopAllAsync().ConfigureAwait(false);
                NotifyLocalDeliveryChanged();
                return "本机账号已恢复自动投送。";
            }

            NotifyLocalDeliveryChanged();
            var started = await StartForOnlineAccountsAsync().ConfigureAwait(false);
            string detail = started.Count == 0
                ? "当前没有在线账号；账号上线后会自动开始等待。"
                : "已为会话 " + string.Join("、", started) + " 开始等待手动代理。";
            return "本机账号已切换到手动代理。" + detail
                 + "\n\n现在请在目标账号的桌面里运行 SoulLink.Agent.exe。";
        }

        /// <summary>
        /// 为所有在线且已配置的账号建立等待。
        /// 返回成功的会话号列表。
        /// </summary>
        public static async Task<List<int>> StartForOnlineAccountsAsync()
        {
            var started = new List<int>();
            if (!Enabled || Interlocked.CompareExchange(ref _scanning, 1, 0) != 0) return started;
            try
            {
                var localAccounts = AccountScope.Accounts().Where(UsesManualDelivery).ToArray();
                if (localAccounts.Length == 0) return started;
                List<SessionInfo> sessions;
                try { sessions = await SessionService.QueryAsync().ConfigureAwait(false); }
                catch { return started; }

                foreach (var acc in localAccounts)
                {
                    var s = SessionService.Find(sessions, acc.UserName);
                    if (s is { Id: > 0, State: "Active" } && await StartWaitingAsync(s.Id, acc.UserName, acc.Id).ConfigureAwait(false))
                        started.Add(s.Id);
                }
                return started;
            }
            finally { Volatile.Write(ref _scanning, 0); }
        }

        /// <summary>为指定会话建立"等待手动代理"，不投送任何进程。</summary>
        public static Task<bool> StartWaitingAsync(int sessionId, string userName, string? accountId = null)
            => Task.FromResult(StartWaiting(sessionId, userName, accountId));

        private static bool StartWaiting(int sessionId, string userName, string? accountId)
        {
            if (!Enabled || sessionId <= 0) return false;
            var matches = AccountScope.Accounts().Where(account => UsesManualDelivery(account) &&
                (accountId == null || account.Id == accountId) &&
                string.Equals(account.UserName, userName, StringComparison.OrdinalIgnoreCase)).Take(2).ToArray();
            if (matches.Length != 1) return false;
            var account = matches[0];
            if ((account.SessionId > 0 && account.SessionId != sessionId) ||
                RdpSessionOperation.Inspect(sessionId) is not { State: "Active" } login ||
                login.OwnerSid != RdpSessionOperation.ResolveOwner(account.UserName)) return false;
            long revision = LocalDeliveryRevision;
            bool StillSelected() => revision == LocalDeliveryRevision && Enabled &&
                App.Config.Accounts.Contains(account) && AccountScope.IsAllowed(account) &&
                UsesManualDelivery(account) &&
                (account.SessionId <= 0 || account.SessionId == sessionId) &&
                RdpSessionOperation.Inspect(sessionId) == login;

            RelayClient relay;
            RelayClient? stale = null;
            lock (Gate)
            {
                if (!Enabled || !UsesManualDelivery(account)) return false;
                if (Waiting.TryGetValue(sessionId, out var existing))
                {
                    if (!Connected.Contains(existing) || existing.IsDeliveryCommandAvailable()) return false;
                    Connected.Remove(existing);
                    stale = existing;
                }
                relay = new RelayClient(userName, sessionId, account.Id);
                Waiting[sessionId] = relay;
            }
            stale?.Dispose();

            LogBus.Info("手动代理模式：开始等待", "会话 " + sessionId + " · 管道 " + relay.PipeName
                + " · 请在目标会话运行 SoulLink.Agent.exe");

            // 后台等待，不阻塞调用方
            _ = Task.Run(async () =>
            {
                bool attached = false;
                try
                {
                    if (!StillSelected()) return;
                    var (ok, message) = await relay.ListenAsync(timeoutMs: 600000).ConfigureAwait(false);
                    if (!ok)
                    {
                        LogBus.Warn("手动代理等待结束", "会话 " + sessionId + " · " + message);
                        return;
                    }
                    if (!StillSelected()) return;
                    lock (Gate)
                    {
                        if (revision != LocalDeliveryRevision || !Enabled || !UsesManualDelivery(account) ||
                            !Waiting.TryGetValue(sessionId, out var current) || !ReferenceEquals(current, relay) ||
                            !RelayClient.TryRegister(sessionId, relay)) return;
                        Connected.Add(relay);
                        attached = true;
                    }
                    LogBus.Ok("手动代理已接入", "会话 " + sessionId + " · " + message);
                    Attached?.Invoke(sessionId, relay);
                }
                catch (Exception ex) { LogBus.Warn("手动代理等待异常", "会话 " + sessionId + " · " + ex.Message); }
                finally
                {
                    if (!attached)
                    {
                        lock (Gate)
                            if (Waiting.TryGetValue(sessionId, out var current) && ReferenceEquals(current, relay))
                                Waiting.Remove(sessionId);
                        relay.Dispose();
                    }
                }
            });

            return true;
        }

        /// <summary>停止等待并释放该会话的通道。</summary>
        public static void StopWaiting(int sessionId)
        {
            RelayClient? relay = null;
            lock (Gate)
            {
                if (Waiting.Remove(sessionId, out relay)) Connected.Remove(relay);
            }
            if (relay == null) return;
            try { RelayClient.Unregister(sessionId, relay); } catch { }
            try { relay.Dispose(); } catch { }
            LogBus.Info("手动代理模式：停止等待", "会话 " + sessionId);
        }

        public static Task StopAllAsync()
        {
            RelayClient[] relays;
            lock (Gate)
            {
                relays = Waiting.Values.ToArray();
                Waiting.Clear();
                Connected.Clear();
            }
            foreach (var relay in relays) relay.Dispose();
            return Task.CompletedTask;
        }
    }
}
