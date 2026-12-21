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
    private string? partyFrame;
    private List<string>? movementKeys;
#if SOLO_MAP_REPLAY
    internal static SoloCheck GroundReplay(List<string> keys) =>
        new() { repeatedState = "blank", movementKeys = keys, movementTimeout = new(TaskCreationOptions.RunContinuationsAsynchronously) };
#endif
    private TaskCompletionSource? movementTimeout;

    internal static async Task VerifyAsync()
    {
        VerifyScreens();
        VerifyRemoteLogin();
        using (var search = new PotParty(new SoloCheck { prompt = "100000001" })) search.VerifyRoleImages();
        var game = new SoloCheck();
        using var party = new PotParty(game);
        VerifyLoot(party);
        await VerifyMissingKeyAsync(game, party);
        await VerifyPartyPreparationAsync(game, party);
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
            game.prompt = "";
            foreach (var state in new[] { "search-result", "timeout", "search-result", "search-result", "0P", "0P" })
                game.states.Enqueue(state);
            game.expectedInput.Enqueue("Escape");
            await party.LeaveAssignedHostAsync("100000001", default);
            if (game.expectedInput.Count != 0 || game.states.Count != 0) throw new InvalidDataException();
            game.prompt = null;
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
            if (player == 0) EnqueueBlackout(resumeSolo: false);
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
        foreach (var state in new[] { "search-result", "search-result", "search-result", "search-result", "search-result", "0P", "0P" })
            game.states.Enqueue(state);
        await screens.WaitForWorldAsync(game, null, null, default, TimeSpan.FromSeconds(8));
        if (game.states.Count != 0 || game.backs != 1) throw new InvalidDataException("F2 搜索结果未正常返回。");
        game.backs = 0;
        Console.WriteLine("Filled F2 search returned to two confirmed world frames.");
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
        using (var promptIcon = new Mat(32, 32, MatType.CV_8UC3))
        using (var rewards = new Mat(160, 58, MatType.CV_8UC3, Scalar.Black))
        {
            Cv2.Randu(promptIcon, Scalar.Black, Scalar.White);
            using var top = new Mat(rewards, new Rect(12, 20, 28, 28));
            Cv2.Resize(promptIcon, top, top.Size());
            HashSet<int> used = [];
            int y = PotParty.LiftPickup.FindReceiptRow(rewards, promptIcon, used);
            if (y != 20) throw new InvalidDataException("未命中 28 像素到账图标");
            used.Add(y);
            if (PotParty.LiftPickup.FindReceiptRow(rewards, promptIcon, used) != -1)
                throw new InvalidDataException("到账行被重复使用");
            using var lower = new Mat(rewards, new Rect(13, 69, 26, 26));
            Cv2.Resize(promptIcon, lower, lower.Size());
            if (PotParty.LiftPickup.FindReceiptRow(rewards, promptIcon, used) != 69)
                throw new InvalidDataException("漏记第二件同名圣遗物");
        }
        using (var swatch = new Mat(70, 1420, MatType.CV_8UC3, Scalar.White))
        {
            if (PotParty.PromptStars(swatch, 35) != 1) throw new InvalidDataException("白色拾取行误判");
            using var text = new Mat(swatch, new Rect(1220,20,80,30));
            text.SetTo(new Scalar(55,245,183));
            if (PotParty.PromptStars(swatch, 35) != 2) throw new InvalidDataException("绿色拾取行误判");
            text.SetTo(Scalar.Black);
            if (PotParty.PromptStars(swatch, 35) != 0) throw new InvalidDataException("邻行被误判为拾取颜色");
        }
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
            movement.ContinueStraight(45);
            bool rejectedChange = false;
            try { movement.ContinueStraight(0); }
            catch (InvalidOperationException) { rejectedChange = true; }
            if (!rejectedChange) throw new InvalidDataException("推算时继续了未经验证的方向键。");
            movement.Hold("D", null, false);
            movement.Stop();
            movement.Hold("S", null, false);
        }
        if (!game.movementKeys.SequenceEqual(["+W", "+D", "-W", "-D", "+S", "-S"]))
            throw new InvalidDataException("持续移动时重复按键、换向或退出释放异常。");
        game.movementKeys.Clear();
        using (var running = new SeatMovement(game))
        {
            foreach (long ms in new long[] { 0, 16, 33, 85, 550, 999, 1000, 1085 })
                running.HoldForward("dash", 25, ms);
            running.HoldForward("dash", 15, 2100);
            running.HoldForward("walk", 40, 2400);
            running.HoldForward("run", 20, 2600);
            running.HoldForward("run", 9, 2800);
        }
        if (!game.movementKeys.SequenceEqual(["+W", "+right", "-right", "+right", "-right", "+right", "-right", "-W"]))
            throw new InvalidDataException("连续跑图的冲刺间隔或松键顺序错误。");
        using var frozen = new SeatMovement(game);
        frozen.Hold("W", null, false);
        await game.movementTimeout.Task.WaitAsync(TimeSpan.FromSeconds(3));
        try { frozen.CheckDeadline(); }
        catch (NavigationFailure)
        {
            if (!frozen.RecoverFromStall() || frozen.RecoverFromStall() || frozen.Advancing)
                throw new InvalidDataException("丢帧保护解除后未清空移动状态。");
            frozen.Hold("W", null, false);
            frozen.Stop();
            Console.WriteLine("Continuous movement, diagonal key transitions, release and stalled capture guard passed.");
            return;
        }
        throw new InvalidDataException("移动期间定位超时仍允许继续按键。");
    }

    private sealed class LoginPromptFrame(string message, string button, int center) : IGameFrame
    {
        public Mat Capture() => throw new NotSupportedException();
        public IReadOnlyList<OcrWord> ReadText(Mat bgr, Rect area) => area.Y switch
        {
            205 => [new(message, 820, 537, 280, 28)],
            590 when button == "确认" => [new("确", center - 26, 803, 26, 29), new("认", center + 3, 805, 24, 29)],
            590 => [new(button, center - 26, 803, 52, 29)],
            _ => throw new InvalidDataException()
        };
    }

    internal static void VerifyRemoteLogin()
    {
        const string notice = "连接已断开账号在另一处重复登录";
        using var screens = new GameScreens();
        using var frame = new Mat(1080, 1920, MatType.CV_8UC3, Scalar.Black);
        void Paste(string name, int x, int y)
        {
            using var image = GameVision.Load("RecognitionObject", name + ".png");
            using var roi = new Mat(frame, new Rect(x, y, image.Width, image.Height));
            image.CopyTo(roi);
        }
        void Check(bool detected, bool actionable, string text = notice, string button = "确认", int center = 969)
        {
            var game = new LoginPromptFrame(text, button, center);
            if (screens.ReadRemoteLoginPrompt(game, frame, out var point) != detected ||
                point != (actionable ? new Point(center, 817) : (Point?)null))
                throw new InvalidDataException("重复登录提示或确认按钮识别错误。");
        }

        Paste("btn_white_confirm", 790, 797);
        Check(false, false); // Must have the dialog frame.
        Paste("prompt_dialog_left_bottom_star", 505, 870);
        Check(true, true, "连接已断开 账 号 在 另 一 处 重 复 登 录");
        Check(true, true, "账号在其他设备登录。");
        Check(false, false, "连接已断开");
        Check(false, false, "账号在另一处重复登录");
        Check(false, false, "连接已断开账号未在另一处重复登录");
        Check(false, false, "并非账号在其他设备登录。");
        Check(false, false, "是否" + notice);
        Check(false, false, notice + "请完成安全验证");
        Check(true, false, button: "取消");
        Check(true, false, center: 1060);
        Paste("btn_white_confirm", 1170, 797);
        Check(true, false);
        Paste("btn_black_cancel", 1170, 797);
        Check(true, false);
        frame.SetTo(Scalar.Black);
        Paste("prompt_dialog_left_bottom_star", 505, 870);
        Check(true, false);
        Paste("btn_black_confirm", 790, 797);
        Check(true, true);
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
        Paste("search", 1500, 85);
        Check(GameScreen.Unknown);
        Paste("search", 1500, 85);
        game.prompt = "100000001";
        if (!screens.MatchesQuery(game, frame, "100000001") || screens.MatchesQuery(game, frame, "100000009"))
            throw new InvalidDataException("F2 搜索必须匹配本次输入的 UID。");
        Check(GameScreen.Coop, "100000001");
        Paste("search", 1500, 85);
        Paste("确认后可加入", 165, 997);
        Check(GameScreen.Verification, "请完成安全验证");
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
            using var tile = new Mat(frame, new Rect(35, 520, slider.Width, slider.Height));
            slider.CopyTo(tile);
            Paste("MapCloseButtonWhite", 1878, 19);
            Paste("MapChoose", 1290, 10);
            Check(GameScreen.RegionMenu);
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
        if (vision.FindTeleportAction(game, frame) is not { X: >= 1654 and <= 1730, Y: >= 990 and <= 1028 })
            throw new InvalidDataException("未定位传送按钮文字中心。");
        frame.SetTo(Scalar.Black);
        using (var tile = new Mat(frame, new Rect(new Point(1452, 988), pin.Size()))) pin.CopyTo(tile);
        game.prompt = "追踪";
        if (vision.CanTeleport(game, frame)) throw new InvalidDataException("追踪按钮被误认为传送。");
        game.prompt = "传送";
        if (vision.CanTeleport(game, frame))
            throw new InvalidDataException("空白区域只凭 OCR 返回值就放行了传送。");
        // Simulate two visible, non-template glyphs. OCR supplies the actual
        // text and bounds. An extra glyph on either side must still veto it.
        foreach (int x in new[] { 1667, 1694 })
            Cv2.Rectangle(frame, new Rect(x, 998, 17, 20), Scalar.White, -1);
        if (vision.FindTeleportAction(game, frame) != new Point(1690, 1007))
            throw new InvalidDataException("传送文字识别未返回可点击的中心。");
        Cv2.Rectangle(frame, new Rect(1637, 998, 17, 20), Scalar.White, -1);
        if (vision.CanTeleport(game, frame))
            throw new InvalidDataException("包含前缀的操作被误识别为传送。");
        game.prompt = "追踪";
        using var header = new Mat(frame, new Rect(1430, 0, 435, 151));
        using var first = header.Clone();
        if (!SeatTeleport.SameHeader(first, header)) throw new InvalidDataException("稳定详情核验失败。");
        Cv2.Rectangle(header, new Rect(100, 100, 45, 30), Scalar.White, -1);
        if (SeatTeleport.SameHeader(first, header)) throw new InvalidDataException("详情变化后仍沿用旧位置。");
        Console.WriteLine("HUD notifications, dim overlay, map stability, marker and teleport action tests passed");

        var worldJob = Job.WorldProbe();
        if (!worldJob.IsWorldProbe || !(worldJob with { Diagnostics = true }).IsWorldProbe ||
            ExecutionDiagnostics.Task(worldJob) != Job.EnsureWorld || !ExecutionDiagnostics.KnownTask(Job.EnsureWorld) ||
            worldJob.IsGuestRelease || PotRoutes.ValidJob(worldJob) || GuestDispatch.Accepts(GuestDispatch.V2, worldJob))
            throw new InvalidDataException("主界面检查与执行任务混淆");
        foreach (var invalid in new[]
        {
            worldJob with { GamePath = "game" },
            worldJob with { Routes = ["2P"] },
            worldJob with { FileRoute = [1] },
            worldJob with { ModuleScript = [1] },
            worldJob with { Fight = new([], 60, false) },
            worldJob with { MavuikaTravel = true },
            worldJob with { MapData = new("", new()) },
            worldJob with { RouteData = new() },
            worldJob with { Coordinator = new(1, "probe") }
        })
            if (invalid.IsWorldProbe || invalid.IsGuestRelease || PotRoutes.ValidJob(invalid) ||
                GuestDispatch.Accepts(GuestDispatch.V2, invalid))
                throw new InvalidDataException("主界面检查不得附带其他任务参数");
        var preflight = new WorldPreflight();
        var input = new SoloCheck { backs = 0 };
        string? Inspect(GameScreen screen, int ms = 0) => preflight.Step(input, screen, ms, () => true, default);
        foreach (var screen in new[] { GameScreen.RegionMenu, GameScreen.RegionMenu, GameScreen.Map, GameScreen.Map })
            if (Inspect(screen) != null) throw new InvalidDataException("菜单尚未退出");
        if (input.backs != 2 || Inspect(GameScreen.World) != "ready")
            throw new InvalidDataException("区域菜单和地图应分别返回一次");
        if (Inspect(GameScreen.Loading, 16000) != null || Inspect(GameScreen.Loading, 60000) != "unconfirmed")
            throw new InvalidDataException("加载期间不应中断或重启");
        preflight = new();
        if (Inspect(GameScreen.Unknown) != null || Inspect(GameScreen.Unknown, 15000) != "unconfirmed" ||
            Inspect(GameScreen.Updating) != "updating" || Inspect(GameScreen.Verification) != "manual" ||
            Inspect(GameScreen.Prompt) != "manual" || Inspect(GameScreen.Login) != "manual" ||
            Inspect(GameScreen.Fallen) != "manual" || input.backs != 2)
            throw new InvalidDataException("非菜单界面不应接收按键");
        preflight = new();
        Inspect(GameScreen.Map);
        try
        {
            preflight.Step(input, GameScreen.Map, 450, () => false, default);
            throw new InvalidDataException("失去控制权仍操作游戏");
        }
        catch (NavigationFailure) { }
        try
        {
            preflight.Step(input, GameScreen.Map, 450, () => true, new CancellationToken(true));
            throw new InvalidDataException("取消后继续操作");
        }
        catch (OperationCanceledException) { }
        if (input.backs != 2 || Inspect(GameScreen.Map, 15000) != "menu-timeout")
            throw new InvalidDataException("超时后仍操作游戏");
        Console.WriteLine("World preflight checks passed");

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
            Open(24) || !Open(25) || Open(49) || !Open(50) || Open(80) || !Open(81) || Open(120) || Open(121) ||
            game.entryClicks.Count != 5 || game.entryClicks.Any(p => p != new Point(959, 1018)))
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

    private static async Task VerifyPartyPreparationAsync(SoloCheck game, PotParty party)
    {
        var progress = new List<string>();
        await party.PreparePartyAsync("", "", progress.Add, default);
        if (progress.Count != 0) throw new InvalidDataException("空的队伍和角色配置不应操作游戏。");

        game.Queue(["slot-other", "slot-other", "preset-other", "preset-other", "preset-list", "preset-list",
                "preset-page", "preset-page", "timeout", "preset-page", "preset-page",
                "preset-page-top", "preset-page-top",
                "preset-list", "preset-list", "preset-list", "preset-list", "preset-preview", "preset-preview",
                "blank", "0P", "0P", "avatar-idle", "avatar-idle", "avatar-active", "avatar-active"],
            ["L", "preset-menu", "preset-top", "preset-down", "preset-up", "preset-next",
                "preset-row", "preset-select", "preset-deploy", "2"]);
        await party.PreparePartyAsync("目标队", "行秋", progress.Add, default);
        if (!progress.SequenceEqual(new[] { "pots-avatar", "pots-team", "pots-team-list", "pots-team-select", "pots-team-deploy",
                "pots-team-return", "pots-avatar", "pots-avatar-activate" }))
            throw new InvalidDataException("选择指定队伍和出战角色的进度不完整。");
        game.CheckInputs();

        progress.Clear();
        game.Queue(["slot-other", "slot-other", "preset-deployed", "preset-deployed", "0P", "0P", "avatar-idle", "avatar-idle",
            "avatar-active", "avatar-active"], ["L", "Escape", "2"]);
        await party.PreparePartyAsync("目标队", "行秋", progress.Add, default);
        if (progress.Contains("pots-team-select") || progress.Contains("pots-team-deploy") || !progress.Contains("pots-avatar-activate"))
            throw new InvalidDataException("已出战队伍不应重新选择或部署，仍应切换到指定角色。");
        game.CheckInputs();

        progress.Clear();
        game.Queue(["0P", "0P", "preset-preview", "preset-preview", "preset-deployed", "preset-deployed", "0P", "0P"],
            ["L", "preset-deploy", "Escape"]);
        await party.PreparePartyAsync("目标队", "", progress.Add, default);
        if (progress.Count(stage => stage == "pots-team-deploy") != 1 || progress.Contains("pots-team-select"))
            throw new InvalidDataException("已选中但未出战的队伍必须部署一次。");
        game.CheckInputs();

        progress.Clear();
        game.Queue(["avatar-team", "avatar-team", "avatar-team", "avatar-team"], []);
        var lineup = await party.StrategyPartyAsync(default);
        if (lineup.Active != "迪希雅" || !lineup.Members.SequenceEqual(["迪希雅", "行秋", "枫原万叶", "罗莎莉亚"]))
            throw new InvalidDataException("队伍识别丢失了当前角色或槽位。");
        game.CheckInputs();
        game.Queue(["avatar-team", "avatar-team", "avatar-active", "avatar-active"], ["2"]);
        await party.SelectActiveAvatarAsync("行秋", _ => { }, default, retryBlocked: true);
        game.CheckInputs();
        game.Queue(["avatar-dim", "avatar-dim"], []);
        await party.PreparePartyAsync("", "行秋", progress.Add, default);
        if (!progress.SequenceEqual(new[] { "pots-avatar" })) throw new InvalidDataException("已出战角色不应再次切换。");
        game.CheckInputs();
        game.Queue(["0P", "0P", "preset-other", "preset-other", "preset-list", "preset-list"],
            ["L", "preset-menu", "preset-top", "preset-down", "preset-up", "preset-next", "preset-hover", "preset-scroll"]);
        game.repeatedState = "preset-page-stalled";
        try
        {
            await party.PreparePartyAsync("目标队", "", progress.Add, default);
            throw new InvalidDataException("列表未翻页时不应确认队伍。");
        }
        catch (NavigationFailure e) when (e.Message == "管理队伍列表未翻页") { }
        finally { game.repeatedState = null; }
        game.CheckInputs();
        Console.WriteLine("Optional team and avatar, stable preset deployment, return to world, correct avatar slot and no repeated input passed.");
    }

    private void Queue(IEnumerable<string> frames, IEnumerable<string> inputs)
    {
        foreach (string frame in frames) states.Enqueue(frame);
        foreach (string input in inputs) expectedInput.Enqueue(input);
    }

    private void CheckInputs()
    {
        if (states.Count != 0 || expectedInput.Count != 0)
            throw new InvalidDataException("队伍测试未按指定顺序消费画面和输入。");
    }

    private static async Task VerifyMissingKeyAsync(SoloCheck game, PotParty party)
    {
        // A3: the active first key disappears while the other keys are 91 px apart.
        foreach (string state in new[] { "slot-idle", "slot-idle", "timeout", "slot-other", "slot-other", "slot-missing", "slot-missing" })
            game.states.Enqueue(state);
        game.expectedInput.Enqueue("1");
        await party.PreparePartyAsync("备用队", "万叶", _ => { }, default);
        if (game.states.Count != 0 || game.expectedInput.Count != 0)
            throw new InvalidDataException("切换万叶应只按一次 1，并在缺帧后重新确认两帧。");

        foreach (string state in new[] { "slot-no-arrow", "slot-double", "slot-gap", "slot-bright", "slot-wrong-name" })
        {
            game.states.Enqueue(state);
            game.states.Enqueue(state);
            game.states.Enqueue("slot-missing");
            game.states.Enqueue("slot-missing");
            await party.PreparePartyAsync("备用队", "枫原万叶", _ => { }, default);
            if (game.states.Count != 0) throw new InvalidDataException($"误认出战状态：{state}");
        }
        if (!PotParty.CanRetrySwitch(3,2,2,1,660) ||
            PotParty.CanRetrySwitch(3,2,2,1,450) || PotParty.CanRetrySwitch(3,2,3,1,760) ||
            PotParty.CanRetrySwitch(3,2,0,1,900) || PotParty.CanRetrySwitch(3,2,4,1,900) ||
            PotParty.CanRetrySwitch(3,2,2,4,900))
            throw new InvalidDataException("动作锁切人重试边界错误");
        Console.WriteLine("Missing active key, wrong identity, ambiguous arrows, gaps, blocked switch retry and one-shot switching passed.");
    }

    public Mat Capture()
    {
        if (!states.TryDequeue(out var state)) state = repeatedState ?? throw new InvalidDataException();
        if (state == "timeout") throw new TimeoutException("模拟取帧超时");
        if (state == "lost-focus") throw new NavigationFailure("绑定的原神窗口已关闭或不在前台");
        partyFrame = state.StartsWith("preset-", StringComparison.Ordinal) || state.StartsWith("avatar-", StringComparison.Ordinal) ? state : null;
        var frame = new Mat(1080, 1920, MatType.CV_8UC3, Scalar.Black);
        void Paste(string name, int x, int y = 20)
        {
            using var image = GameVision.Load("RecognitionObject", name + ".png");
            using var target = new Mat(frame, new Rect(x, y, image.Width, image.Height));
            image.CopyTo(target);
        }
        if (state == "blank") return frame;
        if (state == "search-result")
        {
            Paste("search", 1500, 85);
            Paste("确认后可加入", 165, 997);
            return frame;
        }
        if (state.StartsWith("slot-", StringComparison.Ordinal))
        {
            partyFrame = state;
            Paste("0P", 230);
            Paste("MainUI", 20);
            if (state == "slot-idle") Paste("index_1", 1864, 268);
            if (state == "slot-bright") Cv2.Rectangle(frame, new Rect(1859, 266, 26, 20), Scalar.White, -1);
            Paste("index_2", 1864, 359);
            if (state != "slot-gap") Paste("index_3", 1864, 450);
            Paste("index_4", 1864, 541);
            if (state is "slot-idle" or "slot-double") Paste("current_avatar_threshold", 1738, 543);
            if (state is not ("slot-idle" or "slot-no-arrow")) Paste("current_avatar_threshold", 1738, 270);
            return frame;
        }

        if (state is "preset-other" or "preset-preview" or "preset-deployed")
        {
            Paste("party_btn_choose_view", 50, state == "preset-preview" ? 1004 : 984);
            Paste("btn_white_confirm", 1680, 989);
            if (state == "preset-preview") Paste("TeamEdit", 227, 1008);
            if (state != "preset-preview")
            {
                using var disabled = new Mat(frame, new Rect(1680, 989, 42, 42));
                disabled.ConvertTo(disabled, -1, 0.18, 125);
            }
            return frame;
        }
        if (state is "preset-list" or "preset-page" or "preset-page-top" or "preset-page-stalled")
        {
            Paste("party_btn_delete", 520, 981);
            Paste("btn_white_confirm", 150, 989);
            return frame;
        }
        if (state is "avatar-idle" or "avatar-active" or "avatar-dim" or "avatar-team")
        {
            Paste("MainUI", 20);
            if (state == "avatar-dim")
                foreach (int top in new[] { 285, 477, 573 })
                    Cv2.Rectangle(frame, new Rect(1852, top, 26, 21), Scalar.White, -1);
            Paste("index_1", 1857, 287);
            Paste("index_2", 1857, 383);
            if (state == "avatar-dim")
            {
                using var dim = new Mat(frame, new Rect(1857, 383, 16, 17));
                dim.ConvertTo(dim, -1, 0.55);
            }
            Paste("index_3", 1857, 479);
            Paste("index_4", 1857, 575);
            if (state != "avatar-dim")
                Paste("current_avatar_threshold", 1748, state == "avatar-active" ? 385 : 289);
            return frame;
        }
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
        if (key == "SPACE" && movementKeys != null) { movementKeys.Add("tap-SPACE"); return; }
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
                    (67, 1000) => "preset-menu", (600, 265) => "preset-row", (171, 1010) => "preset-select",
                    (1701, 1010) => "preset-deploy",
                    (350, 842) when partyFrame is "preset-page-top" or "preset-page-stalled" => "preset-next",
                    (350, 222) => "avatar", (480, 310) => "profile",
                    (> 1500, > 980) => "exit", (> 1000, > 700 and < 800) => "confirm",
                    (< 500, > 990) => "field", (< 500, > 945 and < 989) => "option", _ => ""
                })) throw new InvalidDataException("意外的联机输入。");
            return;
        }
        (entryClicks ?? throw new NotSupportedException()).Add(new(x, y));
        if (prompt == "复苏") prompt = "";
    }
    public void MouseDown(string button)
    {
        if (button is "right" or "middle" && movementKeys != null) { movementKeys.Add("+" + button); return; }
        if (button != "left" || expectedInput.Dequeue() != "preset-down") throw new NotSupportedException();
    }
    public void MouseUp(string button)
    {
        if (button is "right" or "middle" && movementKeys != null) { movementKeys.Add("-" + button); return; }
        if (button != "left" || expectedInput.Dequeue() != "preset-up") throw new NotSupportedException();
    }
    public void Wheel(int delta)
    {
        if (delta != -240 || !expectedInput.TryDequeue(out var input) || input != "preset-scroll")
            throw new NotSupportedException();
    }
    public void ReleaseAll()
    {
        if (movementTimeout != null) movementTimeout.TrySetResult();
        else if (prompt != "复苏") throw new NotSupportedException();
    }
    public void MoveTo(int x, int y)
    {
        if ((x,y) == (700,125) && expectedInput.Dequeue() == "preset-top") return;
        if ((x, y) != (220, 485) || !expectedInput.TryDequeue(out var input) || input != "preset-hover")
            throw new NotSupportedException();
    }
    public void InputText(string value) => throw new NotSupportedException();
    public Task ReturnMainAsync(CancellationToken ct, TimeSpan? limit = null) => throw new NotSupportedException();
    public IReadOnlyList<OcrWord> ReadText(Mat bgr, Rect area) =>
        partyFrame == "slot-other" && area == new Rect(1490, 140, 315, 630)
            ? [new("芭芭拉", 1650, 266, 84, 20), new("温迪", 1701, 357, 44, 20),
               new("魈", 1701, 448, 22, 20), new("恰斯卡", 1680, 539, 64, 20)] :
        partyFrame?.StartsWith("slot-", StringComparison.Ordinal) == true && area == new Rect(1490, 140, 315, 630)
            ? [new(partyFrame == "slot-wrong-name" ? "温迪" : "枫原万叶", 1650, 266, 84, 20)] :
        partyFrame == "preset-preview" && area.Width == 350
            ? [new("目标队", 120, 1008, 65, 20), new("囝", 227, 1009, 24, 24)] :
        partyFrame is "preset-other" or "preset-deployed" && area.Width == 350
            ? [new(partyFrame == "preset-other" ? "其他队" : "目标队", 100, 991, 63, 18)] :
        partyFrame is "preset-list" && area == new Rect(25, 120, 440, 810) ? [new("目标队", 55, 255, 65, 20)] :
        partyFrame is "preset-page" or "preset-page-top" or "preset-page-stalled" && area == new Rect(25, 120, 440, 810)
            ? [new(partyFrame == "preset-page-top" ? "首页队" : "其他队", 55, 820, 65, 20)] :
        partyFrame == "avatar-team" && area == new Rect(1490, 140, 315, 630)
            ? [new("迪希雅", 1701, 284, 60, 20), new("行秋", 1701, 380, 44, 20),
               new("枫原万叶", 1701, 476, 80, 20), new("罗莎莉亚", 1701, 572, 80, 20)] :
        partyFrame is "avatar-idle" or "avatar-active" or "avatar-dim" && area == new Rect(1490, 140, 315, 630)
            ? [new("行秋", 1701, 380, 44, 20)] :
        prompt == null && area.Width == 670 ? [new("查看资料", 430, 300, 100, 20)] :
        prompt == null && area.Width == 840 && area.Height == 685 ? [new("冒险等阶世界等级", 80, 92, 192, 20)] :
        prompt == null && area.Width == 840 && area.Height == 335 ? [new("UID:100000001", 80, 62, 192, 20)] :
        area == new Rect(1600, 971, 174, 80) && prompt == "传送"
            ? [new("传", 1664, 994, 24, 26), new("送", 1692, 994, 24, 26)] :
        area == new Rect(465, 270, 990, 310) ? [new("回到单人模式", 815, 410, 180, 22)] :
        [new(prompt ?? throw new NotSupportedException(), 908, prompt == "确定" ? 737 : 1004, 104, 29)];
}
