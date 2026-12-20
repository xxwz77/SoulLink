using OpenCvSharp;

namespace SoulLink.CoopSeat;

// The only entry to the map input sequence. A position prior is useful for
// comparing routes, but only a measured canvas may authorize selection.
internal sealed partial class SeatTeleport
{
    private async Task SelectCoreAsync(SeatTeleportPoint point, Action<string>? progress, WorldPoint? player, int retryIndex)
    {
        _ = MapIndex;
        if (!SeatMapDrag.Regions.TryGetValue(point.Country, out var destination))
            throw new NotSupportedException($"区域 {point.Country} 的大地图入口不受支持。");
        int slider = await PrepareMapAsync(progress, StartMiniLocate);
        player = await OpeningPriorAsync();
        MapRoute? candidate = null;
        var view = await TryReadMapAsync(player != null ? 1 : 2, slider, point,
            (fit, frame) => candidate = PlanRoute(fit, point, slider, frame: frame, player: player, retry: retryIndex));
        var plan = candidate ?? PlanRoute(view, point, slider, assumedCenter: player, player: player, retry: retryIndex);
        WorldPoint? hint = player;
        if (plan.Region is { } country)
        {
            var region = SeatMapDrag.Regions[country];
            progress?.Invoke($"切换至{country}");
            if (await SelectRegionAsync(country, region.Template) is int actual)
            {
                slider = actual;
                hint = region.Center;
                HintMapCenter(region.Center);
                // A zoom immediately invalidates the pre-zoom projection.
                // Reuse the calibrated region center for planning only.
                view = MapZoom.Reached(slider, plan.Travel) ? await TryReadMapAsync(1, slider, point) : null;
            }
            else
            {
                // A dismissed region drawer can move the map and change zoom.
                (view, slider) = await RecoverRegionAsync(progress);
                hint = null;
            }
            plan = PlanRoute(view, point, slider, allowSwitch: false, assumedCenter: hint, player: player, retry: retryIndex);
        }

        var drag = new SeatMapDrag(view is { } fix ? SeatMapDrag.Position(fix) :
            hint ?? throw new NavigationFailure("无法确定地图拖动起点") { ReasonCode = "map-reacquire" });
        try
        {
            await TravelAsync(drag, plan);
        }
        catch (NavigationFailure) when (!_confirmationStarted && (drag.Stalled || drag.LostProjection) &&
            _switches == 0)
        {
            ct.ThrowIfCancellationRequested();
            progress?.Invoke($"地图移动未确认 · 切换至{point.Country}重新定位");
            await CloseSidePanelAsync();
            if (await SelectRegionAsync(point.Country, destination.Template) is not int actual)
                throw new NavigationFailure("地图拖动未响应且未找到目标区域入口") { ReasonCode = "map-reacquire" };
            slider = actual;
            HintMapCenter(destination.Center);
            view = await TryReadMapAsync(1, slider, point);
            var retry = PlanRoute(view, point, slider, allowSwitch: false,
                assumedCenter: destination.Center, player: player, retry: Math.Max(1, retryIndex));
            await TravelAsync(new(view is { } observed ? SeatMapDrag.Position(observed) : destination.Center), retry);
        }

        async Task TravelAsync(SeatMapDrag current, MapRoute route)
        {
            progress?.Invoke($"距离 {current.Center.DistanceTo(point.Marker):F0} · 滑块 {slider} → {route.Travel} → {route.Final} · 预计拖动 {route.Pans} 次");
            Diagnostic?.Invoke($"map-plan-pan-{route.Pans}-zoom-{route.Zooms}-region-{_switches}");
            if (!MapZoom.Reached(slider, route.Travel))
            {
                double? limit = route.Travel <= route.MaxClick ? MapZoom.Level(route.MaxClick) + MapZoom.Precision : null;
                slider = await SetZoomAsync(route.Travel, limit);
                view = null;
            }
            await SelectFromMapAsync(point, progress, current, slider, view, route);
        }
    }

    private async Task SelectFromMapAsync(SeatTeleportPoint point, Action<string>? progress,
        SeatMapDrag drag, int slider, MapTransform? view, MapRoute? route = null)
    {
        var plan = route ?? new MapRoute(null, slider, slider, 0, 0, false, 0, slider, slider);
        // A distant pin may be invisible while panning at a wider scale.
        // Zooming invalidates the fit, even if the predicted centre was exact.
        if (MapZoom.Level(slider) > MapZoom.Level(plan.Final) + MapZoom.Precision)
        {
            await ApproachAsync(drag, point, slider, progress, view, plan.Final, wide: plan.Wide);
            view = null;
        }
        bool refocus = false;
        int tries = 0;
        string? lastFailure = null;
        int closest = int.MaxValue;
        bool offCenter = false;
        var levels = SelectionZooms(slider, point.Layer != null, plan.Final, plan.PrimaryLimit);
        for (int i = 0; i <= levels.Length && tries < 3; i++)
        {
            // At the tightest zoom an edge miss cannot be resolved by more
            // magnification. Give it one centered, freshly measured attempt.
            bool recenter = i == levels.Length;
            if (recenter && !(refocus && offCenter && closest <= 470)) break;
            int proposed = recenter ? 468 : levels[i];
            int requested = tries < 2 ? proposed : Math.Min(proposed, MapZoom.SliderY(2));
            if (!recenter && requested >= closest - 2) continue;
            bool secondary = tries == 0 && plan.Secondary;
            int ceiling = secondary ? plan.MaxClick : plan.PrimaryLimit;
            double cap = MapZoom.Level(ceiling) + MapZoom.Precision;
            if (!MapZoom.Reached(slider, requested, MapZoom.SliderTolerance, cap))
            {
                progress?.Invoke($"目标区域定位 · 缩放滑块 {requested}");
                slider = await SetZoomAsync(requested, cap);
                view = null;
            }
            tries++;
            closest = Math.Min(closest, slider);
            var measured = await ApproachAsync(drag, point, slider, progress, view, refocus: refocus, final: slider, wide: plan.Wide);
            view = null;
            if (measured is not { } map || !CanSelect(map, point.Marker, slider, ceiling, point.Country, plan.Wide)) continue;
            var projected = map.ToScreen(SeatMapFeatures.ImagePoint(point.Marker, 256));
            offCenter = !WithinLayerFocus(projected);
            if (slider > MapZoom.SliderY(2) && Crowded(point, map, projected))
            {
                lastFailure = "邻近同类锚点过密，放大后重新定位";
                progress?.Invoke(lastFailure);
                continue;
            }

            Diagnostic?.Invoke("map-target");
            if (await MarkerReadyAsync(point, projected, slider, map, plan.Wide) is not { } hit)
            {
                lastFailure = "未能定位可见的目标图标，检查遮挡、解锁状态与层级";
                progress?.Invoke(lastFailure);
                refocus = true;
                continue;
            }
            bool isolated = Destinations.Isolated(point, map, hit);
            var click = hit.Center;
            bool quick = CanConfirmDirectly(hit, isolated, secondary, point.Layer);
            if (!quick && click.X > 1370)
            {
                lastFailure = "目标图标将被右侧详情遮挡";
                // The expected clearance was too optimistic at the measured
                // scale, or a player covered this icon. Never hide it behind UI.
                refocus = true;
                continue;
            }
            progress?.Invoke(quick ? $"独立传送点 · 直达 ({click.X},{click.Y})" : $"核对传送目标 ({click.X},{click.Y})");
            long pressedAt = await ClickAsync(click.X, click.Y);
            Diagnostic?.Invoke("map-detail");
            lastFailure = await TryConfirmAsync(point, map, hit, isolated, secondary, pressedAt);
            if (lastFailure is "点选后未出现传送详情" or "传送候选菜单已关闭")
                lastFailure = await RetryMissedMarkerAsync(point, map, hit, slider, lastFailure);
            if (lastFailure == null) return;
            if (_confirmationStarted) throw new NavigationFailure(lastFailure);
            Diagnostic?.Invoke(lastFailure switch
            {
                "等待目标锚点的地下地图层级" => "map-reject-layer",
                "点选后无法复核地下地图位置" or "点选后无法复核地图位置" => "map-reject-projection",
                "点选后所显示的地图层级与目标不符" => "map-reject-badge",
                "目标点未检测到选中圆环" => "map-reject-ring",
                "已打开详情，未识别到传送操作" => "map-reject-action",
                "未能核实传送点类型" or "未能核实传送点所属区域" => "map-reject-header",
                _ => "map-reject-detail"
            });
            if (hit.Locked && lastFailure.StartsWith("灰色锚点", StringComparison.Ordinal))
                throw new NavigationFailure(lastFailure);
            // At full magnification a wrong panel, wrong ring or unrelated
            // action is positive evidence. Moving the same icon and clicking
            // it again at this scale cannot resolve that contradiction.
            if (tries >= 3 || closest <= 470) break;
            progress?.Invoke(lastFailure + " · 重新定位");
            refocus = true;
            slider = await ReturnMapToSurfaceAsync(slider, progress);
        }
        throw new NavigationFailure(lastFailure ?? "未能在目标区域确认地图位置") { ReasonCode = "map-reacquire" };
    }

    private async Task<string?> RetryMissedMarkerAsync(SeatTeleportPoint point, MapTransform selected,
        Marker hit, int slider, string reason)
    {
        var at = hit.Center;
        if (_confirmationStarted || hit.Locked || hit.Inferred ||
            at.X is < 420 or > 1500 || at.Y is < 180 or > 900) return reason;
        using var frame = CaptureMapFrame();
        if (!PanCanvas(frame, slider) || HasTeleportPanel(frame!) ||
            vision.TeleportChoice(frame!, point.Type, null, out bool ambiguous) != null || ambiguous ||
            ReadMap(frame!, slider, point, allowGlobal: false) is not { } current ||
            !SamePanelView(selected, current, SeatMapFeatures.ImagePoint(point.Marker, 256)) ||
            ProbeMarker(vision, frame!, at, point.Type) is not { Locked: false } visible ||
            visible.Center.DistanceTo(at) > 3) return reason;
        var retry = reason == "传送候选菜单已关闭" ? at : new Point(at.X, at.Y - 10);
        if (!SafeClick(frame!, retry, point.Country)) return reason;
        Diagnostic?.Invoke("map-marker-retry");
        long pressedAt = await ClickAsync(retry.X, retry.Y);
        // A missed click is evidence of ambiguity. Never skip identification
        // for the offset retry even when the catalogue had only one neighbour.
        return await TryConfirmAsync(point, current, visible, secondary: true, pressedAt: pressedAt);
    }

    private async Task<MapTransform?> ApproachAsync(SeatMapDrag drag, SeatTeleportPoint point, int slider,
        Action<string>? progress, MapTransform? initial, int final, bool refocus = false, bool wide = false)
    {
        var target = point.Marker;
        bool travel = MapZoom.Level(slider) > MapZoom.Level(final) + MapZoom.Precision;
        for (int attempt = 0; attempt <= 12; attempt++)
        {
            var map = initial ?? await TryReadMapAsync(1, slider, point);
            initial = null;
            var matched = map is { } fit && drag.Observe(fit, slider, target);
            if (!matched && map is { } unexpected && drag.BlindSteps > 0)
            {
                await TeleportTiming.Delay(TeleportTiming.BigMapInputReadyDelayMs, ct);
                if (await TryReadMapAsync(1, slider, point) is { } confirmed &&
                    drag.ConfirmReacquisition(unexpected, confirmed, slider))
                {
                    map = confirmed;
                    matched = true;
                    progress?.Invoke("按实测地图中心修正拖动偏差");
                }
            }
            if (!matched && map == null)
            {
                using var check = await ReadCanvasFrameAsync(slider);
                using var patch = MapStability.Snapshot(check);
                if (!MapStability.IsBlackTerrain(patch))
                {
                    map = ReadMap(check, slider, point);
                    matched = map is { } retry && drag.Observe(retry, slider, target);
                }
            }
            Shots?.Map(drag.Center, slider, matched);
            bool focus = point.Layer != null || refocus;
            if (matched && map is { } measured &&
                (travel ? FitsAfterZoom(measured, target, slider, final, point.Country, wide)
                        : CanSelect(measured, target, slider, final, point.Country, wide)))
            {
                var pin = measured.ToScreen(SeatMapFeatures.ImagePoint(target, 256));
                if (!focus || WithinLayerFocus(pin))
                {
                    if (travel || !TeleportSafeArea.NeedsScan(pin.X, pin.Y)) return measured;
                    using var verify = await ReadCanvasFrameAsync(slider);
                    if (SafeClick(verify, pin, point.Country, wide)) return measured;
                    focus = true;
                }
            }
            if (attempt == 12 || drag.BlindSteps >= 8) throw drag.Lost();
            using var canvas = await ReadCanvasFrameAsync(slider);
            var area = TeleportSafeArea.Detect(canvas);
            if (drag.Next(target, slider, matched, focus, final, point.Country, area, wide, features: ViewportFeatures) is not { } move)
                return null;

            using var terrain = MapStability.Snapshot(canvas);
            if (!matched)
            {
                if (map != null || !MapStability.IsBlackTerrain(terrain)) throw drag.Lost();
                if (drag.LimitBlind(move, target, slider) is not { } limited)
                {
                    if (travel) return null;
                    throw drag.Lost();
                }
                move = limited;
            }
            move = drag.Gesture(move.X, move.Y, slider);
            var start = SelectPanStart(canvas, drag, slider, ref move, point.Country, area);
            if (start == null)
            {
                move = (move.X * 3 / 4, move.Y * 3 / 4);
                start = SelectPanStart(canvas, drag, slider, ref move, point.Country, area);
            }
            if (start == null) throw new NavigationFailure("未找到避开图标的地图拖动位置");
            if (double.Hypot(move.X, move.Y) <= SeatMapDrag.Lead) return null;
            ++_pans;
            Diagnostic?.Invoke("map-pan");
            Shots?.Pan(start.Value, move.X, move.Y, drag.RetryGesture);
            var gesture = drag.RetryGesture ? "地图未移动，换起点重拖" : matched ? "实测拖动" : "推算拖动";
            progress?.Invoke($"{gesture} · 滑块 {slider} · 位移 ({move.X},{move.Y}) · 第 {_pans} 拖");
            // Do local registration during braking. It is never reused when the
            // last two snapshots disagree or the actual zoom has changed.
            var expected = drag.Expected(move.X, move.Y, slider);
            double scale = drag.Scale(slider);
            HintMapCenter(new(drag.Center.X + expected.X / scale, drag.Center.Y + expected.Y / scale));
            MapTransform? braking = null;
            var state = await DragPanAsync(start.Value.X, start.Value.Y, move.X, move.Y,
                drag.RetryGesture, slider, !matched, ReadLayerControls(vision, canvas).Underground,
                frame => braking = ReadMap(frame, slider, point, allowGlobal: false));
            var prior = drag.Center;
            drag.AdvanceGesture(start.Value, move.X, move.Y, slider, matched);
            if (state == PanState.NoMotion && matched)
            {
                // Refit at the last *measured* center without a second sleep.
                // Observe compares this new frame with the recorded gesture,
                // handles a late response and rejects a second missed drag.
                HintMapCenter(prior);
                initial = await TryReadMapAsync(1, slider, point);
                if (initial.HasValue) continue;
            }
            if (state == PanState.Settled && braking != null) initial = braking;
            else
            {
                HintMapCenter(drag.Center);
                if (state != PanState.Settled)
                    await WaitForMapAsync(MapRenderBudget, slider, beforePan: terrain,
                        responseWindow: TimeSpan.FromMilliseconds(TeleportTiming.NonTpDetectDelayMs));
            }
        }
        throw drag.Lost();
    }
}
