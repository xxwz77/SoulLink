using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.Linq;
using SoulLink.CoopSeat;
using SoulLink.Services;

namespace SoulLink.Plugins.GameAutomation;

public sealed partial class GameAutomation
{
    // Records from this worker have no BetterGI log file. Persist only terminal rows so the
    // native collector cannot restore our in-flight runs as open BetterGI configuration groups.
    private sealed class ExecutionRecords(string account, Job job, string run)
    {
        private const string Finished = "Finished";
        private const string Interrupted = "Interrupted";
        private const string Route = "route";
        private const string Script = "script";
        private const string GuestLegStart = "guest-leg-start-";
        private const string GuestLegEnd = "guest-leg-end-";
        private readonly long startedAt = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        private readonly long startedTick = Stopwatch.GetTimestamp();
        private readonly string runId = "game-automation/" + run;
        private readonly List<RouteRecord> closedRoutes = [];
        private RouteRecord? script;
        private RouteRecord? route;
        private int routeOrdinal;
        private char guestRoundSeat;
        private int confirmedGuestLegs;
        private bool persisted;

        private long Now => startedAt + (long)Stopwatch.GetElapsedTime(startedTick).TotalMilliseconds;

        internal void Diagnostic(string code)
        {
            if (job.Seat != 0)
            {
                if (code == "guest-script")
                {
                    script ??= NewRoute(Script, "轻量化团购占位脚本");
                    return;
                }
                if (script == null) return;
                if (StartingGuestLeg(code) is { } starting)
                {
                    if (code[^1] == '1' && route?.Name != starting)
                    {
                        guestRoundSeat = code[^3];
                        confirmedGuestLegs = 0;
                    }
                    StartRoute(starting);
                }
                else if (code.StartsWith(GuestLegEnd, StringComparison.Ordinal) &&
                    GuestLeg(code.AsSpan(GuestLegEnd.Length)) is { } ending && route?.Name == ending)
                {
                    int leg = code[^1] - '0';
                    confirmedGuestLegs = code[^3] == guestRoundSeat && confirmedGuestLegs == leg - 1
                        ? leg : -1;
                    FinishRoute(ending);
                }
                return;
            }

            if (job.TestGuest)
            {
                RouteDiagnostic(code, "guest-route-", "guest-route-end-", " 占位路线");
                return;
            }
            RouteDiagnostic(code, "route-", "route-end-", " 线");
        }

        private void RouteDiagnostic(string code, string prefix, string endPrefix, string label)
        {
            if (code.StartsWith(endPrefix, StringComparison.Ordinal))
            {
                string id = code[endPrefix.Length..];
                if (job.Routes.Contains(id, StringComparer.Ordinal)) FinishRoute(id + label);
            }
            else if (code.StartsWith(prefix, StringComparison.Ordinal))
            {
                string id = code[prefix.Length..];
                if (job.Routes.Contains(id, StringComparer.Ordinal)) StartRoute(id + label);
            }
        }

        internal static string? StartingGuestLeg(string code)
            => code.StartsWith(GuestLegStart, StringComparison.Ordinal) ? GuestLeg(code.AsSpan(GuestLegStart.Length)) : null;

        private static string? GuestLeg(ReadOnlySpan<char> code)
        {
            // The worker emits the verified actual party position and the index in its signed bundle.
            if (code.Length != 3 || code[0] is < '2' or > '4' || code[1] != '-' ||
                code[2] is < '1' or > '3' || code[0] != '2' && code[2] == '3') return null;
            return $"{code[0]}P 占位第 {code[2]} 段";
        }

        private RouteRecord NewRoute(string kind, string name)
        {
            long at = Now;
            string ordinal = (++routeOrdinal).ToString(CultureInfo.InvariantCulture);
            return new()
            {
                RunId = runId,
                RouteId = RunRecordStore.MakeRouteId(runId, kind, ordinal, at),
                Kind = kind,
                Name = name,
                StartAtMs = at,
                ParentRouteId = script?.RouteId
            };
        }

        private void StartRoute(string name)
        {
            // A recovery can announce the same route again. Keep a single actual route interval.
            if (route?.Name == name) return;
            if (route != null) CloseRoute(route, Now, Interrupted, "开始下一段前未确认本段完成");
            route = NewRoute(Route, name);
        }

        private void FinishRoute(string name)
        {
            if (route?.Name != name) return;
            CloseRoute(route, Now, Finished, "已确认完成此段");
            route = null;
        }

        private void CloseRoute(RouteRecord row, long end, string status, string detail)
            => closedRoutes.Add(row with
            {
                EndAtMs = end, DurMs = end - row.StartAtMs, State = status, OutcomeDetail = detail
            });

        private bool AllRoutesConfirmed() => job.Seat != 0
            ? script != null && route == null && guestRoundSeat is >= '2' and <= '4' &&
                confirmedGuestLegs == (guestRoundSeat == '2' ? 3 : 2)
            : closedRoutes.Count(item => item.State == Finished) == job.Routes.Length;

        internal void Persist(string status, string detail, string? failureCode)
        {
            if (persisted) return;
            persisted = true;
            long end = Now;
            if (status == Finished && !AllRoutesConfirmed())
            {
                status = Interrupted;
                detail = "工作进程已结束，计划路线缺少完成确认";
            }
            var offendingRoute = route ?? script;
            if (route != null) CloseRoute(route, end, status, detail);
            if (script != null) CloseRoute(script, end, status, detail);

            string group = job.Seat != 0 ? "联机狗粮 · 轻量化正式占位" :
                job.TestGuest ? "联机狗粮 · 占位调试" :
                job.Solo ? "联机盗罐 · 单人调试" : "联机盗罐 · 正式";
            string role = job.Solo || job.Seat != 0 ? "" :
                job.Self == job.Host ? " · 本轮房主" : " · 本轮队员";
            bool crossDay = DateTimeOffset.FromUnixTimeMilliseconds(startedAt).LocalDateTime.Date !=
                DateTimeOffset.FromUnixTimeMilliseconds(end).LocalDateTime.Date;
            RunRecordStore.AddRun(new()
            {
                RunId = runId, Account = account, GroupName = group, StartAtMs = startedAt, EndAtMs = end,
                State = status, ScriptCount = script == null ? 0 : 1, IsCrossDay = crossDay,
                PlannedRoutes = job.Seat == 0 ? job.Routes.Length : 0, Detail = detail + role
            });
            if (script != null)
                RunRecordStore.AddRoute(closedRoutes[^1]);
            foreach (var closed in closedRoutes)
                if (closed.Kind == Route) RunRecordStore.AddRoute(closed);

            if (status == "Failed")
                RunRecordStore.AddError(new()
                {
                    RunId = runId, RouteId = offendingRoute?.RouteId, TsMs = end, Message = detail,
                    ExceptionType = failureCode ?? "failed", Source = "game-automation", Detail = detail
                });
        }
    }
}
