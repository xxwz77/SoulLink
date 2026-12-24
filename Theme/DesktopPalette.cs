using System;
using System.Linq;
using System.Windows.Media;

namespace SoulLink.Theme;

internal sealed record DesktopPalette(string Id, string Name, bool Dark, Color Base, Color Tint,
    Color Surface, Color Text, Color Secondary, Color Accent, Color Motif, Color Highlight,
    double Radius, Color MaterialStart, Color MaterialEnd, byte MaterialStartAlpha, byte MaterialEndAlpha,
    bool IsPlain)
{
    internal string StyleName => Id switch
    {
        "moon-light" or "moon-dark" => "月栖",
        "sea" or "D8" => "山水",
        "berry" or "D2" => "甜美",
        "L3" or "D6" => "科技",
        "L5" or "space" => "光影",
        _ => string.Empty
    };
    // The panoramic editions have no light/dark pairs and no animation layers.
    internal bool IsEdition { get; init; }
    internal bool IsMoon => Id is "moon-light" or "moon-dark";
    internal bool IsDefault => Id is "default-light" or "default-dark";
    internal bool IsBanner => IsDefault || IsEdition && Id != "alpine";
    internal string? Trim => Id switch
    {
        "berry" => "sweet", "D2" or "L5" => "fairy", "D6" => "tech", "L3" => "orbit",
        "space" => "ocean", "sea" or "D8" => "calm",
        _ when IsEdition || (IsPortrait && !IsPoster) => Id,
        _ => null
    };
    internal ImageSource? CornerArt { get; init; }
    internal bool IsFeatured => StyleName.Length != 0;
    internal DesktopPalette? Partner => IsDefault ? Default(!Dark) : IsFeatured
        ? Featured.First(p => p.Dark != Dark && p.StyleName == StyleName) : null;
    internal bool IsPoster => Id is "P6" or "P7" or "P8";
    internal bool IsPortrait => Id.StartsWith('P');
    internal string Label => $"{Id}  {Name}";

    internal static readonly DesktopPalette[] Featured =
    {
        Create("sea", "云海归帆", false, 0xf6f3ed, 0x192f33, 0x425f63, 0x145b65, 0x7aa8a8, 18, 0xfffbf3, 0xcbe5e7, 231, 210),
        Create("D8", "萤火竹径", true, 0x09262d, 0xf5fff9, 0xb1d5d1, 0x91efc6, 0xf6d78a, 18, 0x153e43, 0x133636, 232, 206),
        Create("berry", "莓果甜心", false, 0xfff2ef, 0x401e26, 0x7b4a52, 0x972344, 0xe78386, 25, 0xfff8ef, 0xf8d7da, 234, 213),
        Create("D2", "团熊晚安", true, 0x161833, 0xfff4ec, 0xe1cadd, 0xffd499, 0xffaacc, 25, 0x352547, 0x292547, 233, 218),
        Create("L3", "极昼竞速", false, 0xecf6ff, 0x0a263c, 0x395d74, 0x005f89, 0x5ac8ed, 12, 0xf5fbff, 0xc4e4f4, 227, 215),
        Create("D6", "霓虹雨巷", true, 0x07142a, 0xeef8ff, 0xb3cde3, 0x68dfff, 0xf078d7, 12, 0x102547, 0x1e203e, 235, 215),
        Create("L5", "珠光琉璃", false, 0xfbf4f4, 0x34253f, 0x735771, 0x73438d, 0xc899dc, 22, 0xfffaf6, 0xe4d6f2, 235, 218),
        Create("space", "深空星环", true, 0x0b1028, 0xf4f4ff, 0xbabfe1, 0xb1b5ff, 0x8cb3ff, 22, 0x161e46, 0x29234e, 232, 204),
        Create("moon-light", "月栖晨雾", false, 0xf6f3fd, 0x2c2241, 0x544c6b, 0x724bc3, 0xd7739b, 21, 0xffffff, 0xf8f6fd, 248, 241)
            with { Surface = Rgb(0xfffdff), Tint = Rgb(0xfcfbff) },
        Create("moon-dark", "月栖星夜", true, 0x151428, 0xf7f3ff, 0xd7cfea, 0xc4a5ff, 0xfeb3ce, 21, 0x2a2743, 0x23223b, 246, 238)
            with { Surface = Rgb(0x23223b), Tint = Rgb(0x1c1b32) },
    };

    internal static readonly DesktopPalette[] Editions =
    {
        Edition("sweet", "桃桃糖霜", false, 0xfff0ef, 0x522735, 0x835163, 0xb43660, 0xed7792, 18),
        Edition("cute", "云朵邮局", false, 0xe6f6fb, 0x193957, 0x476478, 0x106c93, 0xff8f9e, 24),
        Edition("fairy", "月光舞会", false, 0xf7effe, 0x402953, 0x74547e, 0x823e9e, 0xd29761, 20),
        Edition("anime", "蓝夏列车", false, 0xedf5ff, 0x162f55, 0x466187, 0x2159b6, 0xf685ac, 17),
        Edition("tech", "量子中枢", true, 0x071525, 0xe0f7ff, 0x9dbed4, 0x50e5f9, 0xffb556, 2),
        Edition("orbit", "轨道实验室", false, 0xeaf0f8, 0x182b47, 0x455977, 0x1455ab, 0xff8037, 4),
        Edition("speed", "落日超频", true, 0x160f2c, 0xfff0fb, 0xcdb7e3, 0xff87be, 0x82d8ff, 7),
        Edition("ocean", "鲸落星海", true, 0x092b41, 0xe0fffb, 0xa2d6e1, 0x70ebdb, 0x9fc7ff, 26),
        Edition("calm", "鹤隐松间", false, 0xedf3eb, 0x203f35, 0x486658, 0x256851, 0xca6546, 14),
        Edition("alpine", "晴雪林湖", false, 0xf2f0ed, 0x283736, 0x5b6665, 0x226562, 0xac7141, 10),
    };

    private static DesktopPalette Edition(string id, string name, bool dark, int basis, int text,
        int secondary, int accent, int motif, double radius)
    {
        var paper = Mix(Rgb(basis), Colors.White, dark ? .072 : .46);
        return new(id, name, dark, Rgb(basis), Mix(paper, Rgb(basis), .26), paper,
            Rgb(text), Rgb(secondary), Rgb(accent), Rgb(motif), Mix(Rgb(motif), Colors.White, .64),
            radius, paper, Mix(paper, Rgb(accent), .09), 252, 238, false) { IsEdition = true };
    }

    internal static readonly DesktopPalette[] Light =
    {
        Plain("L9", "雪白", false, 0xf7f8fa, 0x222831, 0x536070, 0x45617f, 0xafbdca, 9),
        Plain("L10", "燕麦", false, 0xf4efe5, 0x322a22, 0x655747, 0x78583c, 0xc6ad8e, 9),
        Plain("L11", "雾青", false, 0xeaf3f0, 0x283e39, 0x4f6860, 0x416d60, 0xa1bdb4, 9),
    };

    internal static readonly DesktopPalette[] DarkThemes =
    {
        Plain("D9", "炭黑", true, 0x1c1e22, 0xf0f2f6, 0xb5bfca, 0xaec3d9, 0x596575, 9),
        Plain("D10", "午夜蓝", true, 0x182332, 0xeef4fc, 0xb5c7db, 0x9ecaf0, 0x567697, 9),
        Plain("D11", "深松绿", true, 0x192924, 0xedf6ef, 0xb5cdbd, 0x9bd5b5, 0x5b8774, 9),
    };

    internal static readonly DesktopPalette[] Portraits =
    {
        Create("P1", "星羽来信", true, 0x151122, 0xf3f1f9, 0xbbb5cf, 0xb2a0f3, 0xe6a8c2, 22, 0x302740, 0x41354e, 234, 202),
        Create("P2", "莓糖月牙", false, 0xfaf0f1, 0x381a1f, 0x784f56, 0x861d2f, 0xeb9ca9, 22, 0xfff6f4, 0xf3cbd6, 238, 222),
        Create("P3", "光绫回声", true, 0x111a22, 0xf1f5f9, 0xb5c3cf, 0xa0ccf3, 0xf4bccd, 22, 0x203650, 0x2e4c68, 231, 202),
        Create("P4", "鎏金花序", true, 0x221a11, 0xf9f5f1, 0xcfc3b5, 0xf3cca0, 0xed9c94, 22, 0x34292e, 0x41312d, 235, 209),
        Create("P5", "羽音唱片", false, 0xfaf0f5, 0x381a2b, 0x784f66, 0x861d59, 0xbf95af, 22, 0xf8f1f5, 0xe8dbe4, 239, 214),
        Create("P6", "青春誓言", true, 0x95190e, 0xfff9eb, 0xffd9b1, 0xffdc62, 0xf9ae45, 16, 0x851608, 0x650e0b, 228, 214),
        Create("P7", "晨曦仪仗", true, 0x26151a, 0xfff6ec, 0xeac9b0, 0xffd290, 0xe08b54, 16, 0x3f2021, 0x29191e, 236, 225),
        Create("P8", "信仰之光", true, 0x95190e, 0xfff9eb, 0xffd9b1, 0xffdc62, 0xf9ae45, 16, 0x851608, 0x650e0b, 228, 214),
    };

    private static readonly DesktopPalette[] All = Editions.Concat(Featured).Concat(Light).Concat(DarkThemes).Concat(Portraits).ToArray();

    internal static DesktopPalette Default(bool dark) => dark
        ? Create("default-dark", "默认设计", true, 0x0b1725, 0xe5f0fa, 0xb7cadc, 0x76cefc, 0x58d8b8, 12, 0x15283b, 0x15283b, 255, 255)
        : Create("default-light", "默认设计", false, 0xeef4f9, 0x142e44, 0x425d73, 0x086dab, 0x159875, 12, 0xffffff, 0xffffff, 255, 255);

    internal static DesktopPalette? Find(string? id)
    {
        if (id is "default-light" or "default-dark") return Default(id == "default-dark");
        string? current = id?.ToLowerInvariant() switch
        {
            // Migrate discontinued illustrations without resetting the display mode.
            "rose" or "apricot" or "l1" or "l2" or "l8" => "berry",
            "l4" or "l7" => "sea", "porcelain" or "l6" => "L3",
            "graphite" or "d3" or "d7" => "D6", "d5" => "D8",
            "prism" or "d1" or "d4" or "satin" => "space", "amber" => "D2",
            _ => id
        };
        return All.FirstOrDefault(choice => string.Equals(choice.Id, current, StringComparison.OrdinalIgnoreCase));
    }

    internal static DesktopPalette Resolve(bool dark, string? id)
    {
        DesktopPalette? selected = Find(id);
        return selected?.Dark == dark ? selected : (dark ? Featured[1] : Featured[0]);
    }

    internal static Color WithAlpha(Color color, byte alpha) => Color.FromArgb(alpha, color.R, color.G, color.B);

    internal static Color Mix(Color first, Color second, double amount)
    {
        byte Channel(byte a, byte b) => (byte)Math.Round(a + (b - a) * amount);
        return Color.FromRgb(Channel(first.R, second.R), Channel(first.G, second.G), Channel(first.B, second.B));
    }

    private static Color Rgb(int color) => Color.FromRgb((byte)(color >> 16), (byte)(color >> 8), (byte)color);

    private static DesktopPalette Create(string id, string name, bool dark, int basis, int text, int secondary,
        int accent, int motif, double radius, int coat, int trim, byte coatAlpha, byte trimAlpha)
    {
        Color bg = Rgb(basis);
        Color tint = Mix(bg, Rgb(motif), dark ? .074 : .097);
        Color surface = Mix(bg, Colors.White, dark ? .072 : .46);
        return new(id, name, dark, bg, tint, surface, Rgb(text), Rgb(secondary), Rgb(accent), Rgb(motif),
            Mix(Rgb(motif), Colors.White, .64), radius, Rgb(coat), Rgb(trim), coatAlpha, trimAlpha, false);
    }

    private static DesktopPalette Plain(string id, string name, bool dark, int basis, int text, int secondary,
        int accent, int motif, double radius)
    {
        Color bg = Rgb(basis);
        Color surface = Mix(bg, Colors.White, dark ? .066 : .76);
        Color chrome = Mix(bg, dark ? Colors.Black : Rgb(motif), dark ? .07 : .068);
        return new(id, name, dark, bg, chrome, surface, Rgb(text), Rgb(secondary), Rgb(accent), Rgb(motif),
            Mix(Rgb(motif), Colors.White, .64), radius, surface, surface, 255, 255, true);
    }
}
