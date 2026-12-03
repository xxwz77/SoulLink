using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using SoulLink.Models;

namespace SoulLink.Services;

public sealed record MessagingGroupStatus(string Name, string Status, DateTime StartedAt, DateTime EndedAt);
public sealed record MessagingOverview(string Name, bool Online, bool BgiRunning, string Group, string Task,
    string Route, string Elapsed, string DogfoodRoute, long? DogfoodExp, long? DogfoodMora,
    long? Primogems, long? MoraIncome, bool MoraPartial, MessagingGroupStatus[] Groups, bool GroupsAvailable);

public static partial class ModuleMessaging
{
    public static async Task<MessagingOverview?> ReadOverviewAsync(MessagingTarget requested, bool includeDiary,
        Func<bool> authorized, CancellationToken cancellationToken)
    {
        var dispatcher = Application.Current.Dispatcher;
        var config = App.Config;
        bool Allowed() => !cancellationToken.IsCancellationRequested && ReferenceEquals(config, App.Config)
            && authorized() && Targets().Any(target => target.Id == requested.Id &&
                target.User == requested.User && target.RdpTargetStamp == requested.RdpTargetStamp);

        var input = await dispatcher.InvokeAsync(() =>
        {
            if (!Allowed()) return null;
            var account = AccountScope.Accounts(config).FirstOrDefault(item => item.Id == requested.Id);
            if (account == null && requested.Id == PrimarySessionRemote.AccountId)
                account = AccountScope.Accounts(config).FirstOrDefault(item => AccountScope.IsPrimaryUser(item, config))
                    ?? new Account { Id = requested.Id, UserName = requested.User };
            return account;
        }).Task.ConfigureAwait(false);
        if (input == null) return null;

        var day = DogfoodRecordReader.CurrentBusinessDay();
        AccountOverviewData.Diary? diary = null;
        if (includeDiary)
        {
            var key = AccountOverviewData.DiaryKey(input);
            var diaries = await AccountOverviewData.ReadDiaryAsync([key], day).WaitAsync(cancellationToken).ConfigureAwait(false);
            diaries.TryGetValue(key, out diary);
        }
        return await dispatcher.InvokeAsync(() =>
        {
            if (!Allowed()) return null;
            var state = AccountStateCenter.Get(input.Id);
            var runtime = BgiRuntimeStatus.ForDisplay(state);
            bool running = state?.BgiRunning == true;
            var progress = running && runtime is not { Running: false } ? BgiLogCenter.SessionProgressFor(input.Id) : null;
            if (progress is { ProcessId: > 0 } && state?.BgiPid is > 0 && progress.ProcessId != state.BgiPid)
                progress = null;
            var group = running && runtime is not { Running: false }
                ? BgiLogCenter.CurrentRunForDisplay(state)?.Group ?? progress?.Group ?? "" : "";
            var dogfood = AccountOverviewData.ReadDogfood(state, day);
            var groups = (BgiLogCenter.Snapshot(input.Id)?.Groups ?? state?.Groups ?? Array.Empty<ScriptGroupRun>())
                .Select(item => new MessagingGroupStatus(item.Name, item.State switch
                {
                    ScriptGroupState.Running => "运行中",
                    ScriptGroupState.Finished => "已完成",
                    ScriptGroupState.Failed => "失败",
                    ScriptGroupState.Cancelled => "已取消",
                    ScriptGroupState.Interrupted => "已中断",
                    _ => "尚未运行",
                }, item.StartedAt, item.EndedAt)).ToArray();
            var target = Targets().Single(item => item.Id == requested.Id);
            var route = string.Join(" · ", new[] { progress?.RouteProgress, progress?.Route }.Where(value => !string.IsNullOrWhiteSpace(value)));
            return new MessagingOverview(target.Name, target.Online, running, group,
                running && runtime is { Running: true, TaskName: { Length: > 0 } task } ? task : progress?.Task ?? "",
                route, BgiLogCenter.TaskElapsedForDisplay(state, progress, runtime) ?? "",
                dogfood.RouteLabel, dogfood.Exp, dogfood.Mora, diary?.Primogems, diary?.Mora?.Amount,
                diary?.Mora?.IsPartial == true, groups, state?.Bound == true && string.IsNullOrEmpty(state.GroupsReadError));
        }).Task.ConfigureAwait(false);
    }
}
