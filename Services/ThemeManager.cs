using System;
using System.Windows;
using System.Windows.Media;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media.Effects;
using Microsoft.Win32;
using SoulLink.Theme;

namespace SoulLink.Services
{
    /// <summary>解析显示模式、保存的主题和 WPF 主题资源。</summary>
    public static class ThemeManager
    {
        public static bool IsDark { get; private set; } = true;
        internal static DesktopPalette Palette { get; private set; } = DesktopPalette.DarkThemes[0];
        internal static event Action? AppearanceChanged;
        // The performance tier controls scene animation. Pointer feedback has its own opt-in.
        private static bool MotionSuppressed =>
            App.Config?.Settings.DesktopLightweight == true ||
            Environment.GetEnvironmentVariable("SOULLINK_NOANIM") == "1" || !SystemParameters.ClientAreaAnimation;

        internal static bool ClickParticlesEnabled =>
            App.Config?.Settings.DesktopClickParticles == true && !MotionSuppressed;

        internal static bool AnimationsDisabled => MotionSuppressed ||
            App.Config?.Settings.EffectTier >= Models.AppSettings.EffectTierLevel.Low;

        /// <summary>档位切换后让所有背景元素重新计算动画开关（无需重启程序）。</summary>
        public static void RefreshEffects()
        {
            try
            {
                if (System.Windows.Application.Current == null) return;
                foreach (System.Windows.Window w in System.Windows.Application.Current.Windows)
                {
                    if (w == null) continue;
                    // ★ 档位切换会让焦点短暂移出主窗口（点 ComboBox 时），
                    //   而失焦会把 DWM 边框色恢复成系统默认灰边，看起来像"多了一圈灰框"。
                    //   这里显式重设一次，避免用户以为档位改变了窗口外观。
                    try { SoulLink.Views.MainWindow.RefreshWindowBorder(); } catch { }
                    if (w.Content is not System.Windows.DependencyObject root) continue;
                    RefreshEffectsIn(root);
                }
            }
            catch { }
        }

        private static void RefreshEffectsIn(System.Windows.DependencyObject node)
        {
            try
            {
                if (node is SoulLink.Controls.GlowDot dot) dot.RefreshPulse();
                int n = System.Windows.Media.VisualTreeHelper.GetChildrenCount(node);
                for (int i = 0; i < n; i++)
                    RefreshEffectsIn(System.Windows.Media.VisualTreeHelper.GetChild(node, i));
            }
            catch { }
        }

        public static void Apply() => ApplyPalette(null);

        // Preview changes resources only. ConfigStore must never persist a temporary selection.
        internal static void PreviewPalette(DesktopPalette preview, bool? cards = null) => ApplyPalette(preview, cards);

        private static void ApplyPalette(DesktopPalette? preview, bool? cards = null)
        {
            var settings = App.Config?.Settings;
            int mode = settings?.ThemeMode ?? 0;
            IsDark = preview?.Dark ?? (mode == 2 || (mode == 0 && !SystemUsesLightTheme()));
            Palette = preview ?? DesktopPalette.Resolve(IsDark, IsDark ? settings?.DarkThemeId : settings?.LightThemeId);
            if (settings?.DesktopLightweight == true)
                Palette = Palette with { IsPlain = true };
            else if ((cards ?? settings?.DesktopThemeCards) != false && Palette.Trim is { } trim)
                Palette = Palette with { CornerArt = DesktopThemeArt.Still(trim + "-corner") };
            var palette = Palette;
            Color Accent(byte alpha) => DesktopPalette.WithAlpha(palette.Accent, alpha);
            Color Surface(byte alpha) => DesktopPalette.WithAlpha(palette.Surface, alpha);
            var resources = Application.Current?.Resources;
            if (resources == null) return;
            ResourceDictionary styles = resources;
            foreach (var merged in resources.MergedDictionaries)
                if (merged.Contains("TextPrimary")) styles = merged;

            resources["Bg0"] = palette.Base;
            resources["Bg1"] = palette.Tint;
            resources["Cyan"] = palette.Accent;
            resources["Violet"] = palette.Motif;
            resources["Magenta"] = IsDark ? Color.FromRgb(255, 132, 211) : Color.FromRgb(164, 42, 111);
            resources["Mint"] = IsDark ? Color.FromRgb(74, 224, 136) : Color.FromRgb(0, 125, 61);
            resources["Amber"] = IsDark ? Color.FromRgb(255, 196, 107) : Color.FromRgb(156, 93, 0);
            resources["Rose"] = IsDark ? Color.FromRgb(255, 137, 163) : Color.FromRgb(177, 34, 70);

            Color moduleDisable = IsDark ? Color.FromRgb(255, 214, 93) : Color.FromRgb(133, 96, 0);
            Color moduleDelete = IsDark ? Color.FromRgb(255, 129, 120) : Color.FromRgb(178, 37, 33);

            SetBrush(styles, "TextPrimary", palette.Text);
            SetBrush(styles, "TextSecondary", palette.Secondary);
            SetBrush(styles, "TextMuted", palette.Secondary);
            SetBrush(styles, "StrokeSoft", Accent(42));
            SetBrush(styles, "StrokeMid", Accent(77));
            SetBrush(styles, "CyanBrush", palette.Accent);
            SetBrush(styles, "VioletBrush", palette.Motif);
            SetBrush(styles, "MintBrush", (Color)resources["Mint"]);
            SetBrush(styles, "ModuleUpdateTint", DesktopPalette.WithAlpha((Color)resources["Mint"], 33));
            SetBrush(styles, "ModuleDisableBrush", moduleDisable);
            SetBrush(styles, "ModuleDisableTint", DesktopPalette.WithAlpha(moduleDisable, 33));
            SetBrush(styles, "ModuleDeleteBrush", moduleDelete);
            SetBrush(styles, "ModuleDeleteTint", DesktopPalette.WithAlpha(moduleDelete, 33));
            SetBrush(styles, "AmberBrush", (Color)resources["Amber"]);
            SetBrush(styles, "RoseBrush", (Color)resources["Rose"]);
            SetBrush(styles, "MagentaBrush", (Color)resources["Magenta"]);
            SetBrush(styles, "LogDebugBrush", IsDark ? Color.FromRgb(198, 182, 255) : Color.FromRgb(99, 67, 161));
            SetBrush(styles, "LogInfoBrush", IsDark ? Color.FromRgb(139, 210, 255) : Color.FromRgb(0, 88, 149));
            SetBrush(styles, "LogStartBrush", IsDark ? Color.FromRgb(104, 230, 228) : Color.FromRgb(0, 103, 104));
            SetBrush(styles, "DesktopAccent", palette.Accent);
            styles["DesktopChrome"] = palette.IsPlain ? Ink(palette.Tint) :
                Gradient(new Point(0, 0), new Point(1, 1), (Surface(IsDark ? (byte)214 : (byte)222), 0),
                    (DesktopPalette.WithAlpha(palette.Tint, IsDark ? (byte)170 : (byte)151), 1));
            styles["DesktopBackdropWash"] = palette.IsPlain ? Ink(Colors.Transparent) :
                Gradient(new Point(0, .15), new Point(1, .87),
                    (DesktopPalette.WithAlpha(palette.Base, IsDark ? (byte)116 : (byte)147), 0),
                    (DesktopPalette.WithAlpha(palette.Base, IsDark ? (byte)28 : (byte)36), .62),
                    (DesktopPalette.WithAlpha(palette.Base, 0), 1));
            styles["DesktopGlassEdge"] = palette.IsPlain ? Ink(Accent(76)) :
                Gradient(new Point(0, 0), new Point(1, 1),
                    (DesktopPalette.WithAlpha(Colors.White, IsDark ? (byte)99 : (byte)209), 0),
                    (DesktopPalette.WithAlpha(Colors.White, IsDark ? (byte)58 : (byte)131), .48),
                    (DesktopPalette.WithAlpha(Colors.White, IsDark ? (byte)36 : (byte)102), .83), (Accent(52), 1));
            var motif = Geometry.Parse(palette.Id switch
            {
                "moon-light" or "moon-dark" => "M15,2 A10,10 0 1 0 22,15 A9,9 0 0 1 15,2 Z M19,3 L20,6 23,7 20,8 19,11 18,8 15,7 18,6 Z",
                "P1" => "M12,2 V4 M5,16 C8,11 4,5 12,5 C20,5 16,11 19,16 Q12,19 5,16 Z M10,19 Q12,23 14,19 M7,13 H17",
                "D3" or "L4" => "M2,22 L15,9 M5,19 L5,11 L13,3 A6,6 0 0 1 21,11 L17,15 L12,15 M16,16 L13,19 Z",
                "sea" or "P3" or "D4" or "L5" => "M1,7 Q4,3 8,7 T16,7 Q20,3 23,7 M1,13 Q4,9 8,13 T16,13 Q20,9 23,13 M1,19 Q4,15 8,19 T16,19 Q20,15 23,19",
                "berry" or "P2" or "L1" or "P5" => "M12,21 L3,12 C-3,4 6,-1 12,6 C18,-1 27,4 21,12 Z",
                "P4" or "L2" or "L6" or "D7" => "M12,12 C-1,8 7,-3 12,7 C17,-3 25,8 12,12 C25,16 17,27 12,17 C7,27 -1,16 12,12 Z",
                _ => "M10,2 Q11,12 20,13 Q11,14 10,23 Q9,14 1,13 Q9,12 10,2 Z M19,1 L19,7 M16,4 L22,4"
            });
            motif.Freeze();
            styles["ThemeGlyph"] = motif;
            // Small, low-detail marks remain readable in the compact sidebar. All thumbs share one
            // frozen drawing per active theme, independent of scroll position and track length.
            var scrollGlyph = palette.Id switch
            {
                "sea" => Geometry.Parse("M2,16 L12,3 L12,16 Z M1,20 Q12,24 23,19"),
                "D8" => Geometry.Parse("M2,22 Q1,4 22,2 Q20,22 2,22 Z M3,21 L14,10"),
                "berry" => motif,
                "D2" => Geometry.Parse("M4,11 C-3,4 6,-2 9,5 Q12,4 15,5 C19,-2 27,4 20,11 C25,26 -1,26 4,11 Z"),
                "L3" => Geometry.Parse("M2,20 L10,4 M12,20 L20,4"),
                "D6" => Geometry.Parse("M14,1 L3,14 H11 L9,23 L21,9 H13 Z"),
                "L5" => Geometry.Parse("M12,1 L22,12 L12,23 L2,12 Z M9,12 L12,8"),
                "space" => Geometry.Parse("M4,11 A8,8 0 1 1 20,13 A8,8 0 1 1 4,11 M1,17 L23,7"),
                "L9" => Geometry.Parse("M2,11 H22 V13 H2 Z"),
                "L10" => Geometry.Parse("M2,8 H22 M2,16 H22"),
                "L11" => Geometry.Parse("M2,16 Q12,1 22,16"),
                "D9" => Geometry.Parse("M4,4 H20 V20 H4 Z"),
                "D10" => Geometry.Parse("M13,1 A11,11 0 1 0 23,16 Q5,21 13,1 Z"),
                "D11" => Geometry.Parse("M1,18 L12,6 L23,18"),
                "P1" or "P4" => motif,
                "P2" => Geometry.Parse("M4,4 Q12,13 20,4 A10,10 0 1 1 4,4 Z"),
                "P3" => Geometry.Parse("M1,8 Q6,1 12,8 T23,8 M1,16 Q6,9 12,16 T23,16"),
                "P5" => Geometry.Parse("M7,18 V5 L21,2 V15 M7,18 A3,3 0 1 1 1,18 A3,3 0 1 1 7,18 M21,15 A3,3 0 1 1 15,15 A3,3 0 1 1 21,15"),
                "P6" => Geometry.Parse("M1,10 L12,1 L23,10 L12,23 Z M1,10 H23"),
                "P7" => Geometry.Parse("M1,5 L7,11 L12,2 L17,11 L23,5 L20,20 H4 Z"),
                "P8" => Geometry.Parse("M12,1 V23 M2,9 H22 M5,16 L12,23 L19,16"),
                _ => motif,
            };
            if (!scrollGlyph.IsFrozen) scrollGlyph.Freeze();
            styles["ScrollGlyph"] = scrollGlyph;
            styles["GlassControlRadius"] = new CornerRadius(palette.IsPlain ? 7 : Math.Clamp(palette.Radius * .68, 10, 18));
            styles["GlassControlFill"] = Gradient(new Point(.1,0),new Point(.85,1),
                (DesktopPalette.WithAlpha(palette.Highlight, IsDark ? (byte)39 : (byte)122), 0),
                (Surface(IsDark ? (byte)100 : (byte)140),.36), (Accent(21),1));
            ApplyDesktopSurfaces(styles, palette);
            SetBrush(styles, "DesktopRow", Accent(IsDark ? (byte)29 : (byte)18));
            SetBrush(styles, "DesktopSelection", Accent(IsDark ? (byte)48 : (byte)34));
            styles["DesktopPopupAnimation"] = AnimationsDisabled ? PopupAnimation.None : PopupAnimation.Fade;
            SetBrush(styles, "PanelBackground", Surface(130));
            SetBrush(styles, "FieldBackground", Surface(palette.IsPlain ? (byte)225 : (byte)112));
            SetBrush(styles, "ModuleSettingsSurface", Surface(160));
            SetBrush(styles, "ModuleSettingsHeaderSurface", Colors.Transparent);
            SetBrush(styles, "WindowBackground", palette.Base);
            SetBrush(styles, "ThemeGalleryFill", Surface(221));
            styles["DialogUnderlay"] = palette.IsPlain ? Ink(palette.Base) : Gradient(new Point(0, 0), new Point(1, 1),
                (palette.Base, 0), (palette.Tint, .57), (DesktopPalette.Mix(palette.Surface, palette.Motif, .22), 1));
            SetBrush(styles, "DialogSurface", palette.Surface);
            SetBrush(styles, "PopupBackground", palette.Surface);
            SetBrush(styles, "HoverFill", Accent(29));
            SetBrush(styles, "PressedFill", Accent(51));
            SetBrush(styles, "SelectedFill", Accent(48));
            SetBrush(styles, "ButtonBackground", Surface(104));
            SetBrush(styles, "ButtonBorder", Accent(43));
            SetBrush(styles, "DisabledFill", DesktopPalette.WithAlpha(palette.Secondary, 55));
            SetBrush(styles, "DisabledStroke", DesktopPalette.WithAlpha(palette.Secondary, 85));
            SetBrush(styles, "ControlAccentText", IsDark ? palette.Base : Colors.White);
            SetBrush(styles, "SubtleSurface", Accent(18));
            SetBrush(styles, "ScrollThumb", DesktopPalette.WithAlpha(palette.Secondary, 105));
            SetBrush(styles, "InputBg", palette.IsPlain ? palette.Surface : Surface(213));
            styles["GlassFill"] = palette.IsPlain ? Ink(palette.Surface) : Gradient(new Point(0, 0), new Point(.7, 1),
                (DesktopPalette.WithAlpha(palette.MaterialStart, 213), 0), (DesktopPalette.WithAlpha(palette.MaterialEnd, 180), 1));
            styles["GlassFillStrong"] = palette.IsPlain ? Ink(palette.Surface) : Gradient(new Point(0, 0), new Point(.7, 1),
                (DesktopPalette.WithAlpha(palette.MaterialStart, 230), 0), (DesktopPalette.WithAlpha(palette.MaterialEnd, 182), 1));
            styles["GlassStroke"] = palette.IsPlain ? Ink(Accent(81)) : Gradient(new Point(0, 0), new Point(1, 1),
                (DesktopPalette.WithAlpha(palette.Highlight, 132), 0), (Accent(65), .45), (Accent(38), 1));
            styles["FieldFill"] = palette.IsPlain ? Ink(palette.Surface) : Gradient(new Point(0, 0), new Point(0, 1),
                (Surface(239), 0), (Surface(196), 1));
            styles["AccentGradientSoft"] = palette.IsPlain ? Ink(Accent(36)) : Gradient(new Point(0, 0), new Point(1, 1),
                (DesktopPalette.WithAlpha(palette.Highlight, 53), 0), (Accent(37), .55), (Accent(20), 1));
            styles["RingGradient"] = palette.IsPlain ? Ink(Accent(69)) : Gradient(new Point(0, 0), new Point(1, 1),
                (Accent(0), 0), (DesktopPalette.WithAlpha(palette.Highlight, 105), .47), (Accent(0), 1));
            Color danger = (Color)resources["Rose"];
            styles["DangerGradient"] = palette.IsPlain ? Ink(danger) : Gradient(new Point(0, 0), new Point(1, 1),
                (danger, 0), (DesktopPalette.Mix(danger, palette.Motif, .16), .72),
                (DesktopPalette.Mix(danger, (Color)resources["Amber"], .24), 1));
            bool glowOn = !palette.IsPlain && !AnimationsDisabled;
            styles["GlowCyan"] = Glow(palette.Accent, glowOn ? .56 : 0, 19);
            styles["GlowViolet"] = Glow(palette.Motif, glowOn ? .51 : 0, 18);
            styles["SoftGlow"] = Glow(palette.Highlight, glowOn ? .39 : 0, 13);
            int shadowTier = App.Config?.Settings?.EffectTier ?? 1;
            bool shadowOn = shadowTier <= Models.AppSettings.EffectTierLevel.Medium && !IsDark && !palette.IsPlain;

            styles["CardShadow"] = shadowOn
                ? new DropShadowEffect
                {
                    Color = Color.FromRgb(102, 80, 140),
                    Opacity = .20,
                    ShadowDepth = 5,
                    // 34 → 20：模糊半径决定 CPU 光栅化面积（半径² 量级）。
                    // 亮色下 20 与 34 视觉几乎无差（阴影本就只有 20% 不透明度）。
                    BlurRadius = 20,
                    Direction = 270
                }
                : new DropShadowEffect
                {
                    // 等效于「没有阴影」：不参与任何光栅化预算
                    Color = Colors.Transparent,
                    Opacity = 0,
                    ShadowDepth = 0,
                    BlurRadius = 0,
                    Direction = 270
                };
            styles["AccentGradient"] = palette.IsPlain ? Ink(palette.Accent) : Gradient(new Point(0, 0), new Point(1, 1),
                (palette.Accent, 0), (palette.Accent, .68), (palette.Motif, 1));
            DesktopDecoration.Apply(styles, palette, settings?.DesktopCompact == true,
                settings?.DesktopLightweight == true || (cards ?? settings?.DesktopThemeCards) == false);
            MoonArt.Apply(styles, palette, (cards ?? settings?.DesktopThemeCards) != false);
            MoonDialogArt.Apply(styles, palette);
            if (Application.Current?.MainWindow is SoulLink.Views.MainWindow mainWindow)
            {
                mainWindow.ApplyMainPageCardTheme();
                mainWindow.RefreshGlassAppearance();
                mainWindow.NavRail.SetResourceReference(System.Windows.Controls.Border.BackgroundProperty, "NavBackground");
                mainWindow.NavRail.SetResourceReference(Border.BorderBrushProperty, "StrokeMid");
                mainWindow.UpdateNavSurfaceShape(mainWindow.IsNavCollapsedForTheme);
            }
            AppearanceChanged?.Invoke();
        }

        public static void ApplyWindow(Window window)
        {
            if (DependencyPropertyHelper.GetValueSource(window, Window.BackgroundProperty).BaseValueSource == BaseValueSource.Default)
                window.SetResourceReference(Window.BackgroundProperty, "WindowBackground");
            MoonDialogArt.Attach(window);
        }

        public static bool SystemUsesLightTheme()
        {
            try
            {
                object? value = Registry.GetValue(@"HKEY_CURRENT_USER\Software\Microsoft\Windows\CurrentVersion\Themes\Personalize", "AppsUseLightTheme", 0);
                return value is int i && i != 0;
            }
            catch { return false; }
        }

        private static void ApplyDesktopSurfaces(ResourceDictionary styles, DesktopPalette palette)
        {
            styles["DesktopCardRadius"] = new CornerRadius(palette.IsPlain ? palette.Radius : Math.Clamp(palette.Radius, 13, 25));
            if (palette.IsPlain)
            {
                SetBrush(styles, "DesktopPanel", palette.Surface);
                SetBrush(styles, "OverviewAccountsCard", palette.Surface);
                SetBrush(styles, "OverviewActionsCard", palette.Surface);
                SetBrush(styles, "OverviewAutomationCard", palette.Surface);
                SetBrush(styles, "OverviewLogCard", palette.Surface);
                SetBrush(styles, "NavBackground", palette.Tint);
                return;
            }

            Color Top(byte alpha) => DesktopPalette.WithAlpha(palette.MaterialStart, alpha);
            Color End(byte alpha) => DesktopPalette.WithAlpha(palette.MaterialEnd, alpha);
            Color Nav(byte alpha) => DesktopPalette.WithAlpha(palette.Tint, alpha);
            Color Surface(byte alpha) => DesktopPalette.WithAlpha(palette.Surface, alpha);
            Brush defaultCoat = palette.Id is "L2" or "L5" or "L8" or "D2" or "D4"
                ? Radial(new Point(.83, .02), .92, 1.2, (Top(palette.MaterialStartAlpha), 0),
                    (Surface(234), .54), (End(palette.MaterialEndAlpha), 1))
                : Gradient(new Point(0, .2), new Point(1, .86), (Top(palette.MaterialStartAlpha), 0),
                    (Surface(234), .54), (End(palette.MaterialEndAlpha), 1));
            styles["DesktopPanel"] = Gradient(new Point(0, 0), new Point(1, 1),
                (Top(227), 0), (Surface(208), .48), (End(168), 1));
            styles["OverviewAccountsCard"] = palette.Id switch
            {
                "P2" => Radial(new Point(.56, .12), .69, .89, (Top(73), 0), (Top(136), .61), (Top(238), 1)),
                "P3" => Radial(new Point(.77, .84), .63, 1.02, (Top(81), 0), (Top(169), .57), (End(232), 1)),
                "P4" => Radial(new Point(.39, .92), .61, .96, (Top(73), 0), (End(146), .56), (Top(231), 1)),
                "P5" => Radial(new Point(.03, .45), .73, .89, (Top(88), 0), (Top(164), .59), (End(229), 1)),
                _ => defaultCoat,
            };
            styles["OverviewActionsCard"] = palette.Id == "P1"
                ? Radial(new Point(.60, 1), .67, 1.01, (Top(57), 0), (Top(132), .58), (End(218), 1))
                : defaultCoat;
            styles["OverviewAutomationCard"] = palette.Id switch
            {
                "P1" => Radial(new Point(.65, .08), .71, 1.05, (Top(57), 0), (Top(124), .60), (End(216), 1)),
                "P3" => Radial(new Point(.36, .40), .69, .76, (Top(128), 0), (Surface(161), .56), (End(224), 1)),
                _ => defaultCoat,
            };
            styles["OverviewLogCard"] = palette.Id == "P4"
                ? Radial(new Point(.33, .51), .70, 1.18, (Top(13), 0), (Top(78), .58), (End(216), 1))
                : Gradient(new Point(0, .25), new Point(1, .61), (Top(243), 0),
                    (Surface(palette.Id is "P1" or "P3" ? (byte)145 : (byte)212), .43), (End(43), .84), (End(22), 1));
            styles["NavBackground"] = Gradient(new Point(0,0), new Point(1,1),
                (DesktopPalette.WithAlpha(Colors.White, palette.Dark ? (byte)18 : (byte)142),0),
                (Nav(palette.Dark ? (byte)94 : (byte)65),.53), (Nav(92),1));
        }

        private static RadialGradientBrush Radial(Point center, double radiusX, double radiusY, params (Color Color, double Offset)[] stops)
        {
            var brush = new RadialGradientBrush { Center = center, GradientOrigin = center, RadiusX = radiusX, RadiusY = radiusY };
            foreach (var stop in stops) brush.GradientStops.Add(new GradientStop(stop.Color, stop.Offset));
            brush.Freeze();
            return brush;
        }

        private static SolidColorBrush Ink(Color color)
        {
            var brush = new SolidColorBrush(color);
            brush.Freeze();
            return brush;
        }

        private static DropShadowEffect Glow(Color color, double opacity, double blur)
        {
            var effect = new DropShadowEffect { Color = color, Opacity = opacity, ShadowDepth = 0, BlurRadius = blur };
            effect.Freeze();
            return effect;
        }
        private static LinearGradientBrush Gradient(Point start, Point end, params (Color Color,double Offset)[] stops)
        {
            var brush=new LinearGradientBrush{StartPoint=start,EndPoint=end};
            foreach(var stop in stops)brush.GradientStops.Add(new GradientStop(stop.Color,stop.Offset));
            brush.Freeze();return brush;
        }

        private static void SetBrush(ResourceDictionary resources, string key, Color color)
        {
            if (resources[key] is SolidColorBrush { IsFrozen: false } brush) brush.Color = color;
            else resources[key] = new SolidColorBrush(color);
        }
    }
}
