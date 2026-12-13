namespace SoulLink.CoopSeat;

internal enum GameScreen
{
    Unknown, World, Login, Verification, Server, Door, Loading, Map, Inventory, Party, Coop, Profile,
    PaimonMenu, Dialogue, Prompt, Revive, Welkin, Fallen, RegionMenu, MapDetail, ExpiredItems, Salvage, Handbook, UpdateNotice, Updating, UpdateManual
}

internal static class ScreenInfo
{
    internal static bool CanClose(GameScreen screen) => screen is GameScreen.Map or GameScreen.RegionMenu or GameScreen.MapDetail or GameScreen.Inventory
        or GameScreen.Salvage or GameScreen.Handbook or GameScreen.Party or GameScreen.Coop or GameScreen.Profile or GameScreen.PaimonMenu;

    internal static string Plan(GameScreen screen) => CanClose(screen) ? "back" :
        screen is GameScreen.Loading or GameScreen.Unknown ? "wait" : "manual";

    internal static string Advice(GameScreen screen) => screen switch
    {
        GameScreen.World => "主界面正常，可以继续任务",
        GameScreen.Door => "开门界面，确认底部「点击进入」后进入世界",
        GameScreen.Loading => "加载中，等待主界面出现",
        GameScreen.Unknown => "未能确定界面，请检查弹窗或切回主界面",
        _ when CanClose(screen) => Describe(screen) + "，按 Esc 返回后确认主界面",
        _ => Describe(screen)
    };

    internal static string Describe(GameScreen screen) => screen switch
    {
        GameScreen.World => "已进入世界",
        GameScreen.Login => "登录界面，请完成登录",
        GameScreen.Verification => "安全验证，请手动完成",
        GameScreen.Server => "选服界面，请确认服务器",
        GameScreen.Door => "已识别开门提示",
        GameScreen.Loading => "游戏加载中",
        GameScreen.UpdateNotice => "游戏资源更新提示，核对确认按钮",
        GameScreen.Updating => "正在更新游戏资源，等待更新完成",
        GameScreen.UpdateManual => "游戏更新需要手动确认，请检查提示",
        GameScreen.Handbook => "冒险之证",
        GameScreen.Salvage => "圣遗物分解",
        GameScreen.Map => "大地图",
        GameScreen.RegionMenu => "地图区域选择",
        GameScreen.MapDetail => "地图点位详情",
        GameScreen.ExpiredItems => "背包物品已过期，确认提示后返回",
        GameScreen.Inventory => "背包",
        GameScreen.Party => "队伍配置",
        GameScreen.Coop => "多人游戏",
        GameScreen.Profile => "角色资料",
        GameScreen.PaimonMenu => "派蒙菜单",
        GameScreen.Dialogue => "对话中，请结束对话",
        GameScreen.Prompt => "确认弹窗，请手动处理",
        GameScreen.Fallen => "死亡界面，点击底部「复苏」后等待主界面",
        GameScreen.Revive => "复苏提示，请手动处理",
        GameScreen.Welkin => "月卡界面，请手动领取",
        _ => "尚未识别当前界面，等待画面稳定"
    };
}
