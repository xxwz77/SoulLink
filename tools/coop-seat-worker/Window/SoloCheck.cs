using OpenCvSharp;

namespace SoulLink.CoopSeat;

// Offline frames constructed from the packaged recognition templates.
internal sealed class SoloCheck : IGameWindow
{
    private readonly Queue<string> states = new();
    private readonly Queue<string> expectedInput = new();
    private List<Point>? entryClicks;
    private string? prompt;
    private string? repeatedState;
    private List<string>? movementKeys;
    private TaskCompletionSource? movementTimeout;

    internal static async Task VerifyAsync()
    {
        var game = new SoloCheck();
        using var party = new PotParty(game);
        VerifyLoot(party);
        foreach (var state in new[] { "0P", "timeout", "blank", "blank", "blank", "blank", "blank", "blank", "0P", "0P" })
            game.states.Enqueue(state);
        if (await party.VerifySoloAsync(default) || game.states.Count != 0) throw new InvalidDataException();
        game.repeatedState = "0P+1P";
        try
        {
            await party.VerifySoloAsync(default);
            throw new InvalidDataException("未拒绝冲突的队伍标识。");
        }
        catch (NavigationFailure e) when (e.Message.Contains("队伍标识", StringComparison.Ordinal)) { }
        finally { game.repeatedState = null; }
        Console.WriteLine("World stability and ambiguity checks passed without personal UID OCR");
        await VerifyWorldRecoveryAsync();
        await VerifyExitAsync(0, "确认后可加入");
        await VerifyExitAsync(2, "直接加入");
        await VerifyExitAsync(1, "不允许加入");
        await VerifyAssignedExitAsync();
        game.states.Enqueue("leaveTeam");
        game.states.Enqueue("leaveTeam");
        if (await party.ObserveGuestHoldAsync(default) != PotParty.GuestHoldStatus.Holding)
            throw new InvalidDataException("占位状态未通过连续两帧核验。");
        EnqueueBlackout();
        if (await party.ObserveGuestHoldAsync(default) != PotParty.GuestHoldStatus.Solo || game.states.Count != 0)
            throw new InvalidDataException("被房主移出后未等到稳定单人画面。");
        Console.WriteLine("Passive guest removal, a blackout longer than 5 seconds and two fresh solo frames passed.");

        async Task VerifyAssignedExitAsync()
        {
            foreach (var state in new[] { "timeout", "blank", "0P", "0P" }) game.states.Enqueue(state);
            await party.LeaveAssignedHostAsync("100000001", default);
            foreach (bool correct in new[] { false, true })
            {
                foreach (var state in new[] { "leaveTeam", "leaveTeam", "", "" }) game.states.Enqueue(state);
                foreach (var action in new[] { "avatar", "profile", "Escape" }) game.expectedInput.Enqueue(action);
                if (correct)
                {
                    game.expectedInput.Enqueue("exit");
                    game.states.Enqueue("leaveTeam");
                    game.states.Enqueue("leaveTeam");
                    EnqueueBlackout();
                }
                try
                {
                    await party.LeaveAssignedHostAsync(correct ? "100000001" : "100000002", default);
                    if (!correct) throw new InvalidDataException();
                }
                catch (NavigationFailure e) when (!correct && e.Message.Contains("当前房主与本车不符")) { }
                if (game.expectedInput.Count != 0 || game.states.Count != 0) throw new InvalidDataException();
            }
            game.states.Enqueue("lost-focus");
            try
            {
                await party.LeaveAssignedHostAsync("100000001", default);
                throw new InvalidDataException("窗口失去授权时仍等待离队。");
            }
            catch (NavigationFailure e) when (e.Message.Contains("不在前台", StringComparison.Ordinal)) { }
            Console.WriteLine("Assigned host release, mismatched UID rejection and already solo passed.");
        }
        if (PotParty.SoloPrompt("是否确认购买") || !PotParty.SoloPrompt("是否回到单人模式？"))
            throw new InvalidDataException();
        Console.WriteLine("Host and member exit, F2, confirmed-only world access, re-open and single-player recheck passed");

        async Task VerifyExitAsync(int player, string mode)
        {
            void Pair(string state)
            {
                game.states.Enqueue(state);
                game.states.Enqueue(state);
            }
            Pair(player + "P");
            if (player > 0)
            {
                game.expectedInput.Enqueue("F2");
                game.expectedInput.Enqueue("exit");
                Pair(player == 1 ? "kickAll" : "leaveTeam");
                if (player == 1)
                {
                    EnqueueBlackout(resumeSolo: false);
                    Pair("confirmKick");
                    game.expectedInput.Enqueue("confirm");
                    EnqueueBlackout();
                }
                else Pair("0P");
                Pair("0P");
            }
            game.expectedInput.Enqueue("F2");
            if (mode != "确认后可加入")
            {
                Pair(mode);
                game.states.Enqueue(mode + "+设置确认后可加入");
                game.expectedInput.Enqueue("field");
                game.expectedInput.Enqueue("option");
                Pair("确认后可加入");
                game.expectedInput.Enqueue("Escape");
                Pair("0P");
                game.expectedInput.Enqueue("F2");
            }
            Pair("确认后可加入");
            game.expectedInput.Enqueue("Escape");
            Pair("0P");
            var exited = await party.VerifySoloAsync(default, checkControl: true);
            if (exited != (player != 0) || game.states.Count + game.expectedInput.Count != 0)
                throw new InvalidDataException("退出联机或权限复核顺序错误。");
        }

        void EnqueueBlackout(bool resumeSolo = true)
        {
            for (int i = 0; i < 17; i++) game.states.Enqueue(i % 4 == 2 ? "timeout" : "blank");
            // One flashed solo frame separated by a capture timeout must not finish the wait.
            if (resumeSolo)
                foreach (var state in new[] { "0P", "timeout", "0P", "0P" }) game.states.Enqueue(state);
        }
        await VerifyMovementAsync();
        VerifyDoor();
        VerifyScreens();
        var dead = new SoloCheck { entryClicks = [], prompt = "复苏" };
        dead.states.Enqueue("0P");
        dead.states.Enqueue("0P");
        dead.states.Enqueue("0P");
        if (!await Revival.TryAsync(dead, new Point(960, 1018), null, default) ||
            dead.entryClicks.Count != 1 || dead.states.Count != 0 || dead.prompt != "")
            throw new InvalidDataException("复苏后未回到主界面。");
        Console.WriteLine("Revival confirmed twice, one click, world verified twice without healing or teleport.");
    }

    private static async Task VerifyWorldRecoveryAsync()
    {
        using var screens = new GameScreens();
        var game = new SoloCheck { backs = 0 };
        foreach (var state in new[] { "timeout", "0P", "timeout", "blank", "0P", "0P" })
            game.states.Enqueue(state);
        await screens.WaitForWorldAsync(game, null, null, default);
        if (game.states.Count != 0 || game.backs != 0)
            throw new InvalidDataException("间断的主界面识别提前结束或触发了返回。");

        game.prompt = "";
        foreach (var state in new[] { "blank", "blank", "blank", "inventory", "timeout",
                     "inventory", "inventory-no-back", "0P", "0P" })
            game.states.Enqueue(state);
        await screens.WaitForWorldAsync(game, null, null, default);
        if (game.states.Count != 0 || game.backs != 1)
            throw new InvalidDataException("背包稳定后应只按一次返回键。");

        game.backs = 0;
        foreach (var state in new[] { "blank", "blank", "blank", "blank", "blank", "0P", "0P" })
            game.states.Enqueue(state);
        await screens.WaitForWorldAsync(game, null, null, default);
        if (game.states.Count != 0 || game.backs != 0)
            throw new InvalidDataException("未知界面触发了返回或阻止了画面恢复。");

        Console.WriteLine("World wait recovered from stale frames and unknown UI, and closed a stable inventory once.");
    }

    private static void VerifyLoot(PotParty party)
    {
        using var hud = GameVision.Load("RecognitionObject", "MainUI.png");
        using var icon = GameVision.Load("F_Dialogue.png");
        using var wheel = GameVision.Load("RecognitionObject", "拾取滚轮.png");
        using var frame = new Mat(1080, 1920, MatType.CV_8UC3, Scalar.Black);
        void Draw(Mat image, int x, int y)
        {
            using var target = new Mat(frame, new Rect(x, y - image.Height / 2, image.Width, image.Height));
            image.CopyTo(target);
        }
        PotParty.Loot? Show(int y, bool scroll, params (string Name, int Y)[] items)
        {
            frame.SetTo(Scalar.Black);
            Draw(hud, 20, 50);
            if (y > 0) Draw(icon, 1103, y);
            if (scroll) Draw(wheel, 1040, 538);
            foreach (var item in items)
            {
                using var label = GameVision.Load("targetItems", item.Name + ".png");
                Draw(label, 1224, item.Y);
            }
            return party.InspectLoot(frame);
        }
        var scan = new PotParty.PickupScan();
        void Check(int expected, PotParty.Loot? observation)
        {
            if (scan.Next(observation) != expected) throw new InvalidDataException("混合列表拾取判断错误。");
        }
        Check(0, Show(0, true));
        Show(0, true, ("教官", 538));
        Cv2.Rectangle(frame, new Rect(1496, 414, 7, 115), Scalar.All(210), -1);
        Check(0, party.InspectLoot(frame));
        Check(-120, party.InspectLoot(frame));
        scan = new PotParty.PickupScan();
        Check(0, Show(541, false));
        Check(0, Show(541, true));
        Check(-120, Show(541, true));
        Check(0, Show(541, true, ("游医", 693), ("冒险家", 382)));
        Check(-120, Show(541, true, ("游医", 693), ("冒险家", 382)));
        Check(0, Show(541, true, ("幸运儿", 541)));
        Check(0, Show(541, true, ("游医", 541)));
        Check(0, Show(541, true, ("游医", 555)));
        Check(0, Show(541, true, ("游医", 433)));
        Check(120, Show(541, true, ("游医", 433)));
        Check(0, Show(541, true, ("游医", 541), ("游医", 596)));
        Draw(icon, 1103, 596);
        Check(0, party.InspectLoot(frame));
        foreach (string name in PotParty.ArtifactNames)
        {
            Check(0, Show(541, true, (name, 542)));
            Check(1, Show(541, true, (name, 540)));
            Check(0, Show(541, false));
        }
        for (int i = 0; i < 36; i++)
            Check(i >= 24 || i % 2 == 0 ? 0 : i < 8 ? -120 : 120, Show(541, true));
        Console.WriteLine("Mixed rows, hidden rows, wheel-only, duplicate F, changed labels, animation and six artifact templates passed.");
    }

    private int? backs;

    private static async Task VerifyMovementAsync()
    {
        var game = new SoloCheck { movementKeys = [], movementTimeout = new(TaskCreationOptions.RunContinuationsAsynchronously) };
        using (var movement = new SeatMovement(game))
        {
            for (int i = 0; i < 120; i++) movement.Hold("W", null, false);
            movement.Hold("W", "D", false);
            movement.Hold("D", null, false);
            movement.Stop();
            movement.Hold("S", null, false);
        }
        if (!game.movementKeys.SequenceEqual(["+W", "+D", "-W", "-D", "+S", "-S"]))
            throw new InvalidDataException("持续移动时重复按键、换向或退出释放异常。");
        using var frozen = new SeatMovement(game);
        frozen.Hold("W", null, false);
        await game.movementTimeout.Task.WaitAsync(TimeSpan.FromSeconds(3));
        try { frozen.CheckDeadline(); }
        catch (NavigationFailure)
        {
            Console.WriteLine("Continuous movement, diagonal key transitions, release and stalled capture guard passed.");
            return;
        }
        throw new InvalidDataException("移动期间定位超时仍允许继续按键。");
    }

    private static void VerifyScreens()
    {
        var game = new SoloCheck { backs = 0, prompt = "" };
        var recovery = new ScreenRecovery();
        using var screens = new GameScreens();
        using var door = new WorldEntry();
        using var frame = new Mat(1080, 1920, MatType.CV_8UC3, Scalar.Black);
        void Paste(string name, int x, int y)
        {
            using var image = GameVision.Load("RecognitionObject", name + ".png");
            using var roi = new Mat(frame, new Rect(x, y, image.Width, image.Height));
            image.CopyTo(roi);
        }
        void Check(GameScreen expected, string text = "")
        {
            game.prompt = text;
            var found = screens.Detect(game, frame, door);
            if (found != expected)
            {
                Console.Error.WriteLine($"Expected {expected}, got {found}");
                throw new InvalidDataException("界面分类错误。");
            }
            frame.SetTo(Scalar.Black);
        }

        Check(GameScreen.Unknown);
        Check(GameScreen.Login, "账号密码登录");
        Check(GameScreen.Verification, "请完成安全验证");
        Check(GameScreen.Updating, "正在检查更新");
        Check(GameScreen.Updating, "正在下载资源 18%");
        Check(GameScreen.Unknown, "18%");
        Check(GameScreen.Loading, "加载中");
        Check(GameScreen.Profile, "冒险等阶世界等级");
        Paste("enter_game", 908, 1004);
        Check(GameScreen.Door);
        Paste("choose_enter_game", 910, 610);
        Check(GameScreen.Server);
        Paste("MainUI", 20, 20);
        Check(GameScreen.World);
        Paste("MainUI", 38, 37);
        Paste("CharacterHud", 1822, 38);
        Cv2.Circle(frame, new Point(89, 26), 14, new Scalar(40, 30, 255), -1);
        Cv2.Circle(frame, new Point(1874, 26), 11, new Scalar(40, 30, 255), -1);
        game.prompt = null; // ReadText throws if the normal HUD needs OCR.
        if (screens.Detect(game, frame) != GameScreen.World) throw new InvalidDataException("红点遮挡了主界面识别。");
        frame.ConvertTo(frame, frame.Type(), 0.2);
        Check(GameScreen.Fallen, "复苏");
        Paste("CharacterHud", 1822, 38);
        Check(GameScreen.Unknown);
        Paste("revive", 935, 982);
        Check(GameScreen.Fallen);
        Paste("ReviveWide", 943, 967);
        Check(GameScreen.Fallen);
        Check(GameScreen.Unknown, "复苏后返回附近地点");
        Paste("MainUI", 20, 20);
        Paste("prompt_dialog_left_bottom_star", 635, 745);
        Check(GameScreen.Prompt);
        Paste("disabled_ui", 45, 45);
        Check(GameScreen.Dialogue);
        Paste("btn_white_recover", 590, 976);
        Check(GameScreen.Revive);
        Paste("welkin_moon_logo", 900, 785);
        Check(GameScreen.Welkin);
        Paste("bag_food_unchecked", 830, 33);
        Check(GameScreen.Unknown);
        Paste("bag_weapon_unchecked", 750, 33);
        Paste("bag_material_unchecked", 975, 33);
        Check(GameScreen.Inventory);
        Paste("party_btn_choose_view", 50, 984);
        Check(GameScreen.Party);
        Paste("kickButton", 1450, 543);
        Check(GameScreen.Coop);
        Paste("esc_mail_reward", 30, 710);
        Check(GameScreen.PaimonMenu);
        var path = Path.Combine(AppContext.BaseDirectory, "GameTask/QuickTeleport/Assets/1920x1080/MapScaleButton.png");
        using var slider = Cv2.ImDecode(File.ReadAllBytes(path), ImreadModes.Color);
        using (var tile = new Mat(frame, new Rect(35, 520, slider.Width, slider.Height))) slider.CopyTo(tile);
        using (var probe = new GameTemplates(AppContext.BaseDirectory))
        {
            if (probe.Slider(frame) != null) throw new InvalidDataException("仅有滑块不能确认地图。");
            Paste("MapCloseButtonWhite", 1878, 19);
            if (probe.Slider(frame) == null || probe.Slider(frame, canvasOnly: true) != null)
                throw new InvalidDataException("地图侧栏遮挡时不能拖动。");
            Check(GameScreen.MapDetail);
        }
        using (var tile = new Mat(frame, new Rect(35, 520, slider.Width, slider.Height))) slider.CopyTo(tile);
        Paste("MapCompass", 1811, 985);
        Check(GameScreen.Map);

        using var stable = new MapStability();
        if (stable.Observe(frame, 540) || stable.Observe(frame, 533) || stable.Observe(frame, 533))
            throw new InvalidDataException("缩放未稳定。");
        Cv2.Rectangle(frame, new Rect(600, 300, 300, 300), Scalar.White, -1);
        if (stable.Observe(frame, 533) || stable.Observe(frame, 533) || !stable.Observe(frame, 533))
            throw new InvalidDataException("地形变化后应重新确认三帧。");
        stable.Reset();
        if (stable.Observe(frame, 533)) throw new InvalidDataException("地图遮挡后沿用了旧画面。");
        using var maps = new GameTemplates(AppContext.BaseDirectory);
        foreach (var type in new[] { "TeleportWaypoint", "Goddess" })
        {
            var marker = new Point(900, 560);
            frame.SetTo(Scalar.Black);
            if (SeatTeleport.FindMarker(maps, frame, marker, type) != null)
                throw new InvalidDataException("空白地图误识别传送点。");
            var name = type == "Goddess" ? "StatueOfTheSeven.png" : "TeleportWaypoint.png";
            using var icon = Cv2.ImRead(Path.Combine(Path.GetDirectoryName(path)!, name));
            using var patch = new Mat(frame, new Rect(900 - icon.Width / 2, 560 - icon.Height / 2, icon.Width, icon.Height));
            icon.CopyTo(patch);
            if (SeatTeleport.FindMarker(maps, frame, marker, type) != marker)
                throw new InvalidDataException("漏识别已解锁传送点。");
            using var gray = new Mat();
            Cv2.CvtColor(icon, gray, ColorConversionCodes.BGR2GRAY);
            Cv2.CvtColor(gray, patch, ColorConversionCodes.GRAY2BGR);
            if (SeatTeleport.FindMarker(maps, frame, marker, type) != null)
                throw new InvalidDataException("灰色传送点不应点选。");
        }
        using (var locked = GameVision.Load("RecognitionObject", "LockedWaypoint.png"))
        {
            using var tile = new Mat(frame, new Rect(885, 538, locked.Width, locked.Height));
            foreach (var color in new[] { Scalar.Black, new Scalar(55, 140, 84), new Scalar(221, 170, 75), Scalar.White })
            {
                frame.SetTo(color);
                using var mask = new Mat(locked.Size(), MatType.CV_8UC1, Scalar.Black);
                Cv2.FillConvexPoly(mask, [new(15, 0), new(29, 14), new(29, 23),
                    new(15, 43), new(0, 23), new(0, 14)], Scalar.White);
                locked.CopyTo(tile, mask);
                if (SeatTeleport.ProbeMarker(maps, frame, new(893, 573), "TeleportWaypoint") is not { Locked: true } detected ||
                    detected.Center.DistanceTo(new Point(900, 560)) > 2 ||
                    SeatTeleport.FindMarker(maps, frame, new(900, 560), "TeleportWaypoint") != null)
                    throw new InvalidDataException("背景变化影响灰色锚点定位，或灰色点被判为可传送。");
            }
        }
        using var vision = new SeatVision(AppContext.BaseDirectory);
        using var pin = Cv2.ImRead(Path.Combine(Path.GetDirectoryName(path)!, "GoTeleport.png"));
        frame.SetTo(Scalar.Black);
        Paste("TeleportLabel", 1654, 990);
        if (vision.CanTeleport(game, frame)) throw new InvalidDataException("缺少传送图标。");
        using (var tile = new Mat(frame, new Rect(new Point(1452, 988), pin.Size()))) pin.CopyTo(tile);
        game.prompt = null;
        if (!vision.CanTeleport(game, frame)) throw new InvalidDataException("传送按钮未通过模板核验。");
        frame.SetTo(Scalar.Black);
        using (var tile = new Mat(frame, new Rect(new Point(1452, 988), pin.Size()))) pin.CopyTo(tile);
        game.prompt = "追踪";
        if (vision.CanTeleport(game, frame)) throw new InvalidDataException("追踪按钮被误认为传送。");
        using var header = new Mat(frame, new Rect(1430, 0, 435, 151));
        using var first = header.Clone();
        if (!SeatTeleport.SameHeader(first, header)) throw new InvalidDataException("稳定详情核验失败。");
        Cv2.Rectangle(header, new Rect(100, 100, 45, 30), Scalar.White, -1);
        if (SeatTeleport.SameHeader(first, header)) throw new InvalidDataException("详情变化后仍沿用旧位置。");
        Console.WriteLine("HUD notifications, dim overlay, map stability, marker and teleport action tests passed");

        foreach (var state in Enum.GetValues<GameScreen>().Where(state => !ScreenRecovery.CanClose(state)))
            for (int i = 0; i < 3; i++) recovery.ReturnIfStable(game, state, default);
        foreach (var state in new[] { GameScreen.Inventory, GameScreen.Unknown, GameScreen.Map, GameScreen.Inventory })
            recovery.ReturnIfStable(game, state, default);
        if (game.backs != 0 || !recovery.ReturnIfStable(game, GameScreen.Inventory, default))
            throw new InvalidDataException("未拦截不稳定界面。");
        for (int i = 0; i < 16; i++) recovery.ReturnIfStable(game, GameScreen.Map, default);
        if (game.backs != 3) throw new InvalidDataException("自动返回次数异常。");
        long elapsed = 0;
        int calls = 0;
        var delayed = new ScreenRecovery((_, _) => { calls++; return "back"; }, () => elapsed);
        bool Step(GameScreen screen) => delayed.ReturnIfStable(game, screen, default, frame);
        if (Step(GameScreen.Map) || !Step(GameScreen.Map) || !Step(GameScreen.Map)) throw new InvalidDataException();
        elapsed = 11999;
        if (Step(GameScreen.Map) || calls != 0) throw new InvalidDataException();
        elapsed = 12000;
        if (Step(GameScreen.Map) || calls != 1 || !Step(GameScreen.Map) || Step(GameScreen.Map)) throw new InvalidDataException();
        foreach (var state in new[] { GameScreen.Loading, GameScreen.Login, GameScreen.Verification, GameScreen.Server, GameScreen.Door })
        {
            Step(state);
            elapsed += 15000;
            if (Step(state) || calls != 1) throw new InvalidDataException();
        }
        Step(GameScreen.Unknown);
        elapsed += 15000;
        if (Step(GameScreen.Unknown) || Step(GameScreen.Unknown) || calls != 2) throw new InvalidDataException();
        var expiry = new SoloCheck { entryClicks = [], prompt = "确定" };
        GameScreen Expired(string message, bool cancel) => ScreenRules.Detect(
            (name, _, _) => name is "prompt_dialog_left_bottom_star" or "btn_white_confirm" ||
                cancel && name == "btn_black_cancel", () => false, () => false,
            rect => rect.Width == 210 ? "确定" : message, () => false);
        var expired = Expired("以下物品已过期", false);
        var guard = new ScreenRecovery();
        if (expired != GameScreen.ExpiredItems || Expired("以下物品已过期", true) != GameScreen.Prompt ||
            Expired("是否销毁已过期物品", false) != GameScreen.Prompt || Expired("物品即将过期", false) != GameScreen.Prompt ||
            guard.ReturnIfStable(expiry, expired, default, frame) || !guard.ReturnIfStable(expiry, expired, default, frame) ||
            guard.ReturnIfStable(expiry, expired, default, frame) || expiry.entryClicks.Count != 1)
            throw new InvalidDataException("过期物品提示处理错误。");
        var wait = new ResourceUpdateWait();
        if (Expired("检测到游戏资源更新", false) != GameScreen.UpdateNotice ||
            Expired("游戏资源更新，请重新登录", false) != GameScreen.UpdateManual ||
            Expired("游戏资源更新", true) != GameScreen.UpdateManual ||
            !wait.Hold(GameScreen.Updating, 0) || !wait.Hold(GameScreen.World, 1000) ||
            !wait.Hold(GameScreen.Unknown, 2000) || !wait.Hold(GameScreen.World, 3000) ||
            !wait.Active || !wait.Hold(GameScreen.World, 4000) || wait.Active || wait.Hold(GameScreen.World, 5000))
            throw new InvalidDataException("更新中不能误触输入或提前退出保护。");
        Console.WriteLine("Update notices, download wait, OCR gap, manual restart and fresh frame checks passed.");
        Console.WriteLine("Expiry notice simulation, cancel, destruction and ambiguous prompts passed.");
        Console.WriteLine("12 s escalation, local handling, one-shot advice and login exclusions passed.");
        Console.WriteLine("UI template, OCR label, overlay priority, stable recovery and input limit tests passed.");
    }

    private static void VerifyDoor()
    {
        var game = new SoloCheck { entryClicks = [], prompt = "进入游戏" };
        using var screen = new Mat(1080, 1920, MatType.CV_8UC3, Scalar.Black);
        using var door = new WorldEntry();
        bool Open(int seconds) => door.TryOpen(game, screen, TimeSpan.FromSeconds(seconds), default);
        using var image = GameVision.Load("RecognitionObject", "enter_game.png");
        using var wrong = new Mat(screen, new Rect(908, 600, image.Width, image.Height));
        image.CopyTo(wrong);
        if (Open(0) || Open(1)) throw new InvalidDataException("选服界面不应点击。");
        using var button = new Mat(screen, new Rect(907, 1004, image.Width, image.Height));
        image.CopyTo(button);
        if (Open(2)) throw new InvalidDataException("单帧识别不应点击。");
        door.ResetObservation();
        if (Open(3) || !Open(4) || Open(5) || Open(6) || Open(11) || !Open(12) || Open(20) || Open(21) ||
            game.entryClicks.Count != 2 || game.entryClicks.Any(p => p != new Point(959, 1018)))
            throw new InvalidDataException("开门点击位置、冷却或次数不正确。");
        screen.SetTo(Scalar.Black);
        using var fallback = new WorldEntry();
        game.prompt = "点击进入";
        if (fallback.TryOpen(game, screen, TimeSpan.Zero, default)) throw new InvalidDataException();
        try
        {
            fallback.TryOpen(game, screen, TimeSpan.FromSeconds(1), new CancellationToken(true));
            throw new InvalidDataException("取消后不应点击。");
        }
        catch (OperationCanceledException) { }
        Console.WriteLine("door prompt, server picker rejection, stable frames, retry limit and cancellation passed");
    }

    public Mat Capture()
    {
        if (!states.TryDequeue(out var state)) state = repeatedState ?? throw new InvalidDataException();
        if (state == "timeout") throw new TimeoutException("模拟取帧超时");
        if (state == "lost-focus") throw new NavigationFailure("绑定的原神窗口已关闭或不在前台");
        var frame = new Mat(1080, 1920, MatType.CV_8UC3, Scalar.Black);
        void Paste(string name, int x, int y = 20)
        {
            using var image = GameVision.Load("RecognitionObject", name + ".png");
            using var target = new Mat(frame, new Rect(x, y, image.Width, image.Height));
            image.CopyTo(target);
        }
        if (state == "blank") return frame;
        if (state is "inventory" or "inventory-no-back")
        {
            if (state == "inventory-no-back" && backs != 0)
            {
                frame.Dispose();
                throw new InvalidDataException("缺帧后未重新核对稳定的背包界面。");
            }
            Paste("bag_weapon_unchecked", 750, 33);
            Paste("bag_food_unchecked", 830, 33);
            Paste("bag_material_unchecked", 905, 33);
            return frame;
        }
        if (state is "kickAll" or "leaveTeam") { Paste(state, 1490, 990); return frame; }
        if (state == "confirmKick") { Paste(state, 1000, 700); return frame; }
        if (state.Contains("加入"))
        {
            Paste(state.Split('+')[0], 276, 1000);
            if (state.Contains('+')) Paste("设置确认后可加入", 276, 960);
            return frame;
        }
        Paste("MainUI", 20);
        var x = 230;
        foreach (var name in state.Split('+', StringSplitOptions.RemoveEmptyEntries))
        {
            Paste(name, x);
            x += 90;
        }
        return frame;
    }

    public void KeyDown(string key) => (movementKeys ?? throw new NotSupportedException()).Add("+" + key);
    public void KeyUp(string key) => (movementKeys ?? throw new NotSupportedException()).Add("-" + key);
    public void Press(string key)
    {
        if (expectedInput.TryPeek(out var next) && next == key) { expectedInput.Dequeue(); return; }
        if (key != "Escape" || backs == null) throw new NotSupportedException();
        backs++;
    }
    public void Move(int dx, int dy) => throw new NotSupportedException();
    public void Click(int x, int y)
    {
        if (expectedInput.TryDequeue(out var expected))
        {
            if (expected != ((x, y) switch
                {
                    (350, 222) => "avatar", (480, 310) => "profile",
                    (> 1500, > 980) => "exit", (> 1000, > 700 and < 800) => "confirm",
                    (< 500, > 990) => "field", (< 500, > 945 and < 989) => "option", _ => ""
                })) throw new InvalidDataException("意外的联机输入。");
            return;
        }
        (entryClicks ?? throw new NotSupportedException()).Add(new(x, y));
        if (prompt == "复苏") prompt = "";
    }
    public void MouseDown(string button) => throw new NotSupportedException();
    public void MouseUp(string button) => throw new NotSupportedException();
    public void Wheel(int delta) => throw new NotSupportedException();
    public void ReleaseAll()
    {
        if (movementTimeout != null) movementTimeout.TrySetResult();
        else if (prompt != "复苏") throw new NotSupportedException();
    }
    public void MoveTo(int x, int y) => throw new NotSupportedException();
    public void InputText(string value) => throw new NotSupportedException();
    public Task ReturnMainAsync(CancellationToken ct, TimeSpan? limit = null) => throw new NotSupportedException();
    public IReadOnlyList<OcrWord> ReadText(Mat bgr, Rect area) =>
        prompt == null && area.Width == 670 ? [new("查看资料", 430, 300, 100, 20)] :
        prompt == null && area.Width == 840 && area.Height == 685 ? [new("冒险等阶世界等级", 80, 92, 192, 20)] :
        prompt == null && area.Width == 840 && area.Height == 335 ? [new("UID:100000001", 80, 62, 192, 20)] :
        area == new Rect(465, 270, 990, 310) ? [new("回到单人模式", 815, 410, 180, 22)] :
        [new(prompt ?? throw new NotSupportedException(), 908, prompt == "确定" ? 737 : 1004, 104, 29)];
}
