using System;
using System.Linq;

namespace SoulLink.CoopSeat;

internal static class ScreenRules
{
    internal readonly record struct Area(int X, int Y, int Width, int Height);
    internal delegate bool Match(string name, Area area, double threshold = 0.86);

    internal static bool ExpiryNotice(string text) =>
        (text.Contains("物品") || text.Contains("道具")) &&
        (text.Contains("已过期") || text.Contains("已经过期") || text.Contains("过期物品已")) &&
        !new[] { "即将", "是否", "取消", "删除", "销毁", "购买", "消耗", "兑换", "使用", "？", "?" }.Any(text.Contains);

    private static bool UpdateMessage(string text) =>
        new[] { "游戏资源更新", "资源包更新", "资源更新", "资源已更新", "游戏有更新", "检测到更新内容",
            "检测到新的资源", "检测到新资源", "更新游戏资源", "游戏已更新", "游戏版本更新" }.Any(text.Contains);

    private static bool Downloading(string text) =>
        new[] { "正在下载资源", "下载游戏资源", "正在更新资源", "正在更新游戏资源", "正在校验资源",
            "正在验证资源", "中止下载", "停止下载", "正在解压资源", "正在检查更新" }.Any(text.Contains) ||
        text.Contains("下载资源") && (text.Contains('%') || text.Contains('/'));

    internal static GameScreen Detect(Match has, Func<bool> slider, Func<bool> door, Func<Area, string> Text, Func<bool> fallen)
    {
        // Overlays can leave the world HUD or the map slider visible underneath.
        if (has("btn_white_recover", new(565, 935, 130, 130))) return GameScreen.Revive;
        if (has("prompt_dialog_left_bottom_star", new(0, 540, 960, 540), 0.84))
        {
            var buttons = new Area(460, 590, 1000, 335);
            string message = Text(new(430, 205, 1060, 720));
            bool update = UpdateMessage(message);
            bool manual = update && new[] { "取消", "退出", "中止", "终止", "重启", "重新启动", "重新登录",
                "重新登陆", "登录界面", "返回标题", "修复", "删除", "购买", "支付", "是否", "流量" }.Any(message.Contains);
            if (!manual && (ExpiryNotice(message) || update) &&
                !has("btn_white_cancel", buttons) && !has("btn_black_cancel", buttons) &&
                (has("btn_white_confirm", buttons) || has("btn_black_confirm", buttons)) &&
                Text(new(855, 595, 210, 315)) is "确定" or "确认")
                return update ? GameScreen.UpdateNotice : GameScreen.ExpiredItems;
            return update ? GameScreen.UpdateManual : GameScreen.Prompt;
        }
        if (has("disabled_ui", new(0, 0, 640, 135))) return GameScreen.Dialogue;
        if (slider())
        {
            if (!has("MapCloseButtonWhite", new(1840, 5, 70, 70))) return GameScreen.Map;
            return has("MapChoose", new(1280, 0, 135, 80)) ? GameScreen.RegionMenu : GameScreen.MapDetail;
        }
        if (fallen()) return GameScreen.Fallen;
        if (has("MainUI", new(0, 0, 140, 140), 0.82)) return GameScreen.World;
        if (has("choose_enter_game", new(685, 585, 550, 90), 0.8)) return GameScreen.Server;

        var tabs = new Area(260, 0, 1400, 115);
        if (new[] { "bag_weapon_unchecked", "bag_food_unchecked", "bag_material_unchecked" }
            .Count(name => has(name, tabs, 0.84)) >= 2) return GameScreen.Inventory;
        if (has("party_btn_choose_view", new(0, 960, 285, 120))) return GameScreen.Party;
        if (has("search", new(1450, 75, 350, 114)) && has("enterUID", new(90, 70, 1320, 102)) ||
            has("kickButton", new(1350, 225, 550, 835)) || has("leaveTeam", new(1350, 225, 550, 835)))
            return GameScreen.Coop;
        if (has("esc_mail_reward", new(0, 540, 192, 540))) return GameScreen.PaimonMenu;
        if (has("welkin_moon_logo", new(0, 540, 1920, 540))) return GameScreen.Welkin;

        if (Downloading(Text(new(480, 864, 960, 216))) || Downloading(Text(new(1440, 864, 480, 216))))
            return GameScreen.Updating;
        if (door()) return GameScreen.Door;
        var book = Text(new(212, 183, 175, 640));
        int pages = new[] { "见闻", "委托", "秘境", "讨伐", "向导", "备战" }.Count(book.Contains);
        if (pages >= 3 || pages >= 2 && has("MapCloseButtonWhite", new(1625, 184, 95, 100), 0.78))
            return GameScreen.Handbook;
        var title = Text(new(115, 10, 245, 80));
        if (title is "武器" or "圣遗物" or "角色养成素材" or "食物" or "材料" or "小道具" or "任务" or "贵重道具" or "摆设")
        {
            var capacity = Text(new(1440, 0, 380, 100));
            if (capacity.Contains(title) && capacity.Contains('/') && capacity.Any(char.IsDigit))
                return GameScreen.Inventory;
        }
        if (title.Contains("圣遗物分解") || title.Contains("分解") && Text(new(160, 979, 320, 83)).Contains("快速选择"))
            return GameScreen.Salvage;

        // OCR is confined to fallback classification. Never report recognized text.
        var labels = Text(new(500, 155, 920, 740));
        if (Downloading(labels)) return GameScreen.Updating;
        if (UpdateMessage(labels)) return GameScreen.UpdateManual;
        if (labels.Contains("验证码") || labels.Contains("安全验证") || labels.Contains("完成验证"))
            return GameScreen.Verification;
        if (labels.Contains("进入游戏")) return GameScreen.Server;
        if (labels.Contains("登录") || labels.Contains("扫码登入")) return GameScreen.Login;
        if (labels.Contains("加载中") || labels.Contains("检查更新") || labels.Contains("下载资源"))
            return GameScreen.Loading;
        var profile = Text(new(32, 52, 840, 335));
        if (profile.Contains("冒险等阶") && profile.Contains("世界等级"))
        {
            var menu = Text(new(110, 360, 620, 555));
            if (new[] { "商城", "队伍配置", "好友", "成就", "角色", "背包", "任务", "地图" }.Count(menu.Contains) >= 2)
                return GameScreen.PaimonMenu;
        }
        if (profile.Contains("冒险等阶") && profile.Contains("世界等级")) return GameScreen.Profile;
        return GameScreen.Unknown;
    }
}
