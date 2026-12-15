using System.IO;
using System.Text.Json;

namespace SoulLink.Plugins.Gathering;

internal delegate Task GatheringDispatch(string account, string operation, string request, Action<string> progress,
    Func<bool> authorized, CancellationToken ct);

internal enum GatheringRunResult { Completed, CompletedEdited, NotDue, Removed }

internal sealed class GatheringRunner(GatheringStore store, GatheringDispatch dispatch, TimeProvider clock)
{
    internal const string Operation = "bgi-file-route-v1";

    internal async Task<GatheringRunResult> RunAsync(Guid id, string account, Action<string> progress,
        Func<bool> authorized, CancellationToken ct)
    {
        if (!authorized()) throw new OperationCanceledException(ct);
        var plan = store.Read().SingleOrDefault(item => item.Id == id && item.AccountId == account);
        if (plan == null) return GatheringRunResult.Removed;
        if (!plan.IsDue(clock.GetUtcNow())) return GatheringRunResult.NotDue;
        byte[] route = await GatheringRoute.PrepareAsync(plan, ct).ConfigureAwait(false);
        ct.ThrowIfCancellationRequested();
        await dispatch(account, Operation, Request(plan.Uid, route), progress, authorized, ct).ConfigureAwait(false);
        ct.ThrowIfCancellationRequested();
        if (!authorized()) throw new OperationCanceledException(ct);
        try
        {
            return store.Complete(plan, clock.GetUtcNow()) ? GatheringRunResult.Completed : GatheringRunResult.CompletedEdited;
        }
        catch (Exception error) when (error is InvalidDataException or IOException or UnauthorizedAccessException or JsonException)
        {
            throw new IOException("路线已完成，但无法保存完成时间。请先检查任务配置再重试。", error);
        }
    }

    internal static string Request(string uid, byte[] route) => JsonSerializer.Serialize(new
    {
        Root = "", Seat = 0, Settings = "", Self = uid, Host = "", Members = Array.Empty<string>(),
        Avatar = "", Routes = new[] { "BGI" }, GamePath = (string?)null, Solo = true, TeamName = "", FileRoute = route,
    });
}
