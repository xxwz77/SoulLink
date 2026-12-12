using System;
using System.Collections.Generic;
using System.Linq;
using System.IO;
using System.Threading.Tasks;

namespace SoulLink.Services;

/// <summary>Builds the route status index shared by the desktop and mobile run analysis.</summary>
internal static class RunRouteFilters
{
    internal sealed record Option(string Id, string Label, string Section, int Count);
    internal sealed record Match(string RunId, string RouteId, string[] FilterIds);
    internal sealed record Result(IReadOnlyList<Option> Filters, IReadOnlyList<Match> Matches);

    private static readonly (string Id, string Label, string Section)[] Labels =
    [
        ("zero_income", "0 收益", "reward"),
        ("error", "全部报错", "error"),
        ("missing_required_role", "角色缺失", "error"),
        ("combat_strategy", "战斗策略报错", "error"),
        ("teleport_retry", "传送重试", "error"),
        (BgiLogParser.CoopProhibitionErrorKind, "禁止联机", "error"),
        ("other_error", "未分类报错", "error"),
        ("revival", "角色复苏", "character"),
        ("death", "角色死亡", "character"),
        ("finished", "已完成", "state"),
        ("failed", "失败", "state"),
        ("interrupted", "中断", "state"),
        ("cancelled", "取消", "state"),
        ("running", "进行中", "state"),
        ("skipped", "跳过", "state")
    ];
    private const string ErrorTypePrefix = "error_type:";
    private static readonly string[] ZeroIncomeExcludedRouteMarkers = ["T人", "传送过渡", "激活", "复位", "清怪"];

    internal static async Task<Result> QueryAsync(string account, DateTime? day, int days)
    {
        var runs = day.HasValue ? await RunRecordStore.QueryRunDayAsync(account, day.Value).ConfigureAwait(false)
            : await RunRecordStore.QueryRunsAsync(account, days).ConfigureAwait(false);
        var matches = new List<Match>();
        var possibleZero = new HashSet<string>(StringComparer.Ordinal);
        var receiptDays = new SortedSet<DateTime>();
        string? currentRunId = BgiLogCenter.CurrentRunForDisplay(AccountStateCenter.GetByUser(account))?.RunId;

        foreach (var run in runs)
        {
            if (run.GroupName.Trim() == "合计") continue;
            var records = await RunRecordStore.QueryRoutesAsync(run.RunId).ConfigureAwait(false);
            var routes = records.Where(IsAnalysedRoute).ToArray();
            if (routes.Length == 0) continue;

            var errors = (await RunRecordStore.QueryErrorsAsync(run.RunId).ConfigureAwait(false)).ToLookup(row => row.RouteId);
            var events = (await RunRecordStore.QueryCharacterEventsAsync(run, records).ConfigureAwait(false)).ToLookup(row => row.RouteId);
            var candidates = routes.Where(CanHaveZeroIncome).ToArray();
            var signals = await RunRecordStore.QueryRunRouteSignalsAsync(run, records).ConfigureAwait(false)
                ?? throw new InvalidOperationException("路线日志状态查询失败");

            foreach (var route in routes)
                matches.Add(new(run.RunId, route.RouteId, FilterIds(route, errors[route.RouteId], events[route.RouteId],
                    signals.Diagnostics.GetValueOrDefault(route.RouteId))));
            foreach (var route in candidates)
            {
                if (signals.LoggedMora.Contains(route.RouteId)) continue;
                possibleZero.Add(route.RouteId);
                var start = DateTimeOffset.FromUnixTimeMilliseconds(route.StartAtMs).LocalDateTime.Date;
                var end = RunMoraDays.LastDay(run, currentRunId, route.EndAtMs!.Value);
                for (var date = start; date <= end; date = date.AddDays(1)) receiptDays.Add(date);
            }
        }

        var zeroRoutes = await FindZeroRoutesAsync(account, possibleZero, receiptDays).ConfigureAwait(false);
        for (int index = 0; index < matches.Count; index++)
        {
            var match = matches[index];
            if (zeroRoutes.Contains(match.RouteId))
                matches[index] = match with { FilterIds = [.. match.FilterIds, "zero_income"] };
        }

        var counts = matches.SelectMany(match => match.FilterIds).CountBy(id => id)
            .ToDictionary(pair => pair.Key, pair => pair.Value, StringComparer.Ordinal);
        var options = Labels.Where(pair => counts.ContainsKey(pair.Id)
                || pair.Id is "zero_income" or "error" or "missing_required_role" or "revival")
            .Select(pair => new Option(pair.Id, pair.Label, pair.Section, counts.GetValueOrDefault(pair.Id))).ToList();
        options.AddRange(BgiLogParser.RouteDiagnostics
            .Where(diagnostic => counts.ContainsKey(diagnostic.Id)
                || diagnostic.Id is BgiLogParser.PositionLostKind or BgiLogParser.RouteObstacleKind)
            .Select(diagnostic => new Option(diagnostic.Id, diagnostic.Label, "error", counts.GetValueOrDefault(diagnostic.Id)))
            .DistinctBy(option => option.Id));
        var known = options.Select(option => option.Id).ToHashSet(StringComparer.Ordinal);
        options.AddRange(counts.Where(pair => !known.Contains(pair.Key)).OrderBy(pair => pair.Key, StringComparer.Ordinal)
            .Select(pair => pair.Key.StartsWith(ErrorTypePrefix, StringComparison.Ordinal)
                ? new Option(pair.Key, ErrorTypeLabel(pair.Key[ErrorTypePrefix.Length..]), "error", pair.Value)
                : new Option(pair.Key, pair.Key, "state", pair.Value)));
        return new(options, matches);
    }

    private static string[] FilterIds(RouteRecord route, IEnumerable<ErrorRecord> errors,
        IEnumerable<RunRecordStore.RunCharacterEvent> events, HashSet<string>? diagnostics)
    {
        var ids = new HashSet<string>(StringComparer.Ordinal);
        if (route.State.Length > 0) ids.Add(route.State.ToLowerInvariant());
        if (diagnostics is { Count: > 0 })
        {
            ids.Add("error");
            ids.UnionWith(diagnostics);
        }
        foreach (var error in errors)
        {
            ids.Add("error");
            if (error.Kind.Length > 0) ids.Add(error.Kind);
            else if (error.ExceptionType.Trim() is { Length: > 0 } type) ids.Add(ErrorTypePrefix + type);
            else ids.Add("other_error");
        }
        foreach (var row in events)
            ids.Add(row.Event.Kind == BgiCharacterEventKind.Death ? "death" : "revival");
        return ids.ToArray();
    }

    private static string ErrorTypeLabel(string exceptionType)
    {
        string name = exceptionType[(exceptionType.LastIndexOf('.') + 1)..];
        return name switch
        {
            "HoeingStartupException" => "锄地启动失败",
            "HoeingIncompleteException" => "锄地未完成",
            "ExecutionNotStartedException" => "任务未启动",
            "HttpRequestException" => "网络请求报错",
            "ScriptEngineException" => "脚本引擎报错",
            "TaskCanceledException" => "任务取消异常",
            "COMException" => "组件调用报错",
            "OpenCVException" => "图像识别报错",
            "FileNotFoundException" => "文件不存在",
            "InvalidOperationException" => "无效操作",
            "TimeoutException" => "操作超时",
            _ => name
        };
    }

    private static bool IsAnalysedRoute(RouteRecord route)
    {
        if (route.Kind is not ("route" or "cd_line")) return false;
        string name = Path.GetFileNameWithoutExtension(route.Name.Trim());
        // Confirmed single-teleport files and their numbered copies. Other routes can legitimately contain 神像.
        return name is not ("合计" or "璃月-明蕴镇神像" or "ZZZZ996璃月-明蕴镇神像" or "ZZZ997璃月-明蕴镇神像"
            or "ZZZZ997璃月-明蕴镇神像" or "99-ZZZZ996璃月-明蕴镇神像" or "99-明蕴镇神像");
    }

    private static bool CanHaveZeroIncome(RouteRecord route)
    {
        if (route.PickCount != 0 || route.EndAtMs is not long end || end <= route.StartAtMs
            || route.State is "Running" or "Skipped") return false;

        string name = Path.GetFileName(route.Name);
        return !ZeroIncomeExcludedRouteMarkers.Any(marker => name.Contains(marker, StringComparison.OrdinalIgnoreCase));
    }

    private static async Task<HashSet<string>> FindZeroRoutesAsync(string account, HashSet<string> zeroRoutes, SortedSet<DateTime> dates)
    {
        foreach (var date in dates)
        {
            var history = await DailyMoraLedger.QueryAnalysisAsync(account, date).ConfigureAwait(false);
            zeroRoutes.ExceptWith(history.UncertainRouteIds);
            foreach (var row in history.Bins)
                if (row.TotalMorale != 0 || row.MissingAmountCount > 0) zeroRoutes.Remove(row.RouteId);
        }
        return zeroRoutes;
    }
}
