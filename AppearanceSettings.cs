using System;
using System.IO;
using System.Linq;
using System.Windows;
using System.Windows.Media;
using Wpf.Ui.Appearance;
using Wpf.Ui.Controls;

namespace Kean.Tools.RgvSimulatorGui
{
    /// <summary>强调色微调方案：Color 为 null 表示跟随 Windows 系统强调色</summary>
    internal sealed record AccentScheme(string Key, string Name, Color? Color);

    /// <summary>Google Material Design 3 中性色阶 + 克制强调色主题预设</summary>
    internal sealed record ThemePreset(
        string Key, string Name, string Subtitle, bool IsDark,
        Color Accent, Color PillBg, Color PillFg,
        Color CanvasBg, Color ChromeBg, Color CardBg, Color CardBorder,
        Color PlotBg, Color PlotGrid, Color PlotBorder);

    /// <summary>外观：5 套 Google Material Design 3 主题预设（默认浅色「谷歌清雅」）+ 强调色微调，记在 data/appearance.txt</summary>
    internal sealed class AppearanceSettings
    {
        public static readonly ThemePreset[] Presets =
        {
            new("google", "谷歌清雅", "Google Workspace 浅灰白 + 谷歌蓝胶囊", false,
                Rgb(0x1A, 0x73, 0xE8), Rgb(0xD3, 0xE3, 0xFD), Rgb(0x0B, 0x57, 0xD0),
                Rgb(0xF8, 0xF9, 0xFA), Rgb(0xF0, 0xF4, 0xF9), Rgb(0xFF, 0xFF, 0xFF), Rgb(0xE0, 0xE3, 0xE7),
                Rgb(0xF8, 0xF9, 0xFA), Rgb(0xE8, 0xEA, 0xED), Rgb(0xDA, 0xDC, 0xE0)),
            new("cloud", "云端净白", "Google Cloud 极净纯白 + 钴蓝强调", false,
                Rgb(0x0B, 0x57, 0xD0), Rgb(0xE8, 0xF0, 0xFE), Rgb(0x0B, 0x57, 0xD0),
                Rgb(0xF4, 0xF6, 0xF9), Rgb(0xFF, 0xFF, 0xFF), Rgb(0xFF, 0xFF, 0xFF), Rgb(0xDF, 0xE3, 0xE8),
                Rgb(0xF8, 0xF9, 0xFA), Rgb(0xE8, 0xEA, 0xED), Rgb(0xDA, 0xDC, 0xE0)),
            new("sage", "青瓷浅雾", "Material 3 浅灰青 + 谷歌绿强调", false,
                Rgb(0x13, 0x73, 0x33), Rgb(0xD4, 0xED, 0xDA), Rgb(0x0D, 0x52, 0x25),
                Rgb(0xF6, 0xF8, 0xF6), Rgb(0xED, 0xF3, 0xEE), Rgb(0xFF, 0xFF, 0xFF), Rgb(0xDC, 0xE4, 0xDD),
                Rgb(0xF7, 0xF9, 0xF7), Rgb(0xE4, 0xEC, 0xE5), Rgb(0xD4, 0xDF, 0xD6)),
            new("porcelain", "暖瓷浅砂", "Google Pixel 暖白中性色 + 琥珀强调", false,
                Rgb(0xB0, 0x60, 0x00), Rgb(0xFC, 0xEC, 0xC9), Rgb(0x7A, 0x41, 0x00),
                Rgb(0xFA, 0xF9, 0xF6), Rgb(0xF2, 0xEF, 0xEA), Rgb(0xFF, 0xFF, 0xFF), Rgb(0xE5, 0xE0, 0xD8),
                Rgb(0xFA, 0xF9, 0xF6), Rgb(0xEC, 0xE7, 0xDF), Rgb(0xDF, 0xD8, 0xCE)),
            new("dark", "谷歌深岩", "Google Material 3 深岩灰 + 浅蓝强调", true,
                Rgb(0x8A, 0xB4, 0xF8), Rgb(0x00, 0x4A, 0x77), Rgb(0xC2, 0xE7, 0xFF),
                Rgb(0x13, 0x13, 0x14), Rgb(0x1B, 0x1C, 0x1E), Rgb(0x1E, 0x1F, 0x20), Rgb(0x3C, 0x40, 0x43),
                Rgb(0x18, 0x19, 0x1B), Rgb(0x2D, 0x2F, 0x31), Rgb(0x3C, 0x40, 0x43))
        };

        public static readonly AccentScheme[] Schemes =
        {
            new("blue", "谷歌蓝", Rgb(0x1A, 0x73, 0xE8)),
            new("cobalt", "钴蓝", Rgb(0x0B, 0x57, 0xD0)),
            new("green", "谷歌绿", Rgb(0x1E, 0x8E, 0x3E)),
            new("teal", "湖青", Rgb(0x00, 0x7B, 0x83)),
            new("amber", "谷歌橙", Rgb(0xE3, 0x74, 0x00)),
            new("purple", "谷歌紫", Rgb(0x93, 0x34, 0xE6)),
            new("red", "谷歌红", Rgb(0xD9, 0x30, 0x25)),
            new("system", "跟随系统", null)
        };

        /// <summary>供自定义矢量控件在 OnRender 读取的当前色板</summary>
        public static bool CurrentIsDark { get; private set; }
        public static Color CurrentBlueprintBg { get; private set; } = Rgb(0xF8, 0xF9, 0xFA);
        public static Color CurrentBlueprintGrid { get; private set; } = Rgb(0xE8, 0xEA, 0xED);
        public static Color CurrentBlueprintBorder { get; private set; } = Rgb(0xDA, 0xDC, 0xE0);
        public static Color CurrentPrimaryColor { get; private set; } = Rgb(0x1A, 0x73, 0xE8);

        public static event Action ThemeApplied;

        private readonly Action<string> _log;
        private bool _accentOverridden;

        public AppearanceSettings(Action<string> log)
        {
            _log = log;
            Load();
        }

        public event Action Changed;

        public ThemePreset Preset { get; private set; } = Presets[0];

        public AccentScheme Scheme { get; private set; } = Schemes[0];

        public bool IsDark => Preset.IsDark;

        public void SelectPreset(ThemePreset preset)
        {
            if (preset == null || preset == Preset)
            {
                return;
            }
            Preset = preset;
            _accentOverridden = false;
            Scheme = Schemes.FirstOrDefault(s => s.Color == preset.Accent) ?? Scheme;
            Apply();
            Save();
        }

        public void ToggleTheme()
        {
            SelectPreset(IsDark ? Presets[0] : Presets.First(p => p.IsDark));
        }

        public void SetTheme(bool dark)
        {
            if (dark && !IsDark)
            {
                SelectPreset(Presets.First(p => p.IsDark));
            }
            else if (!dark && IsDark)
            {
                SelectPreset(Presets[0]);
            }
        }

        public void Select(AccentScheme scheme)
        {
            if (scheme != Scheme)
            {
                Scheme = scheme;
                _accentOverridden = true;
                Apply();
                Save();
            }
        }

        public void Apply()
        {
            var preset = Preset;
            bool dark = preset.IsDark;
            var theme = dark ? ApplicationTheme.Dark : ApplicationTheme.Light;
            var tint = _accentOverridden ? (Scheme.Color ?? ApplicationAccentColorManager.SystemAccent) : preset.Accent;
            var bright = Mix(tint, Colors.White, 0.36);
            var deep = Mix(tint, Rgb(0x0F, 0x17, 0x2A), 0.25);

            CurrentIsDark = dark;
            CurrentBlueprintBg = preset.PlotBg;
            CurrentBlueprintGrid = preset.PlotGrid;
            CurrentBlueprintBorder = preset.PlotBorder;
            CurrentPrimaryColor = tint;

            ApplicationThemeManager.Apply(theme, WindowBackdropType.None, _accentOverridden && Scheme.Color == null);
            ApplicationAccentColorManager.Apply(tint, theme, false, false);

            var res = Application.Current.Resources;

            // ===== 1. Google Material Design 3 中性色阶与一体化顶栏 =====
            res["AppCanvasBrush"] = Solid(preset.CanvasBg);
            res["TopChromeBrush"] = Solid(preset.ChromeBg);
            res["NavBarBrush"] = Solid(preset.ChromeBg);

            res["CommandBarBgBrush"] = Solid(preset.ChromeBg);
            res["CommandBarBorderBrush"] = Solid(preset.CardBorder);
            res["CommandBarFgBrush"] = Solid(dark ? Rgb(0xE3, 0xE3, 0xE3) : Rgb(0x20, 0x21, 0x24));
            res["CommandBarMutedFgBrush"] = Solid(dark ? Rgb(0xC4, 0xC7, 0xC5) : Rgb(0x44, 0x47, 0x46));
            res["CommandBarHoverBgBrush"] = Solid(dark ? Rgb(0x2B, 0x2D, 0x30) : Mix(preset.ChromeBg, Rgb(0x20, 0x21, 0x24), 0.06));
            res["CommandBarChipBgBrush"] = Solid(dark ? Rgb(0x28, 0x2A, 0x2C) : Colors.White);
            res["CommandBarChipBorderBrush"] = Solid(dark ? Rgb(0x3C, 0x40, 0x43) : Rgb(0xDA, 0xDC, 0xE0));
            res["CommandBarBadgeBgBrush"] = Solid(dark ? Rgb(0x2E, 0x31, 0x34) : Rgb(0xE8, 0xEA, 0xED));
            res["CommandBarBadgeFgBrush"] = Solid(dark ? Rgb(0xC4, 0xC7, 0xC5) : Rgb(0x3C, 0x40, 0x43));

            var selectedPillBg = _accentOverridden
                ? (dark ? Color.FromArgb(0x40, tint.R, tint.G, tint.B) : Mix(tint, Colors.White, 0.82))
                : preset.PillBg;
            var selectedPillFg = _accentOverridden
                ? (dark ? Mix(tint, Colors.White, 0.45) : deep)
                : preset.PillFg;
            res["CommandBarSelectedBgBrush"] = Solid(selectedPillBg);
            res["CommandBarSelectedFgBrush"] = Solid(selectedPillFg);
            res["CommandBarSelectedBadgeBgBrush"] = Solid(dark
                ? Color.FromArgb(0x45, 0xFF, 0xFF, 0xFF)
                : Color.FromArgb(0x22, tint.R, tint.G, tint.B));
            res["CommandBarSelectedBadgeFgBrush"] = Solid(selectedPillFg);

            if (dark)
            {
                res["SurfaceCardBrush"] = Solid(preset.CardBg);
                res["SurfaceCardBorderBrush"] = Solid(preset.CardBorder);
                res["SurfaceCardHoverBrush"] = Solid(Rgb(0x28, 0x2A, 0x2C));
                res["SurfaceWellBrush"] = Solid(Rgb(0x16, 0x17, 0x19));
                res["GridHeaderBgBrush"] = Solid(Rgb(0x23, 0x25, 0x27));
                res["HairlineBrush"] = Solid(Rgb(0x35, 0x37, 0x3A));
                res["TextPrimaryBrush"] = Solid(Rgb(0xE3, 0xE3, 0xE3));
                res["TextSecondaryBrush"] = Solid(Rgb(0xC4, 0xC7, 0xC5));
                res["TextMutedBrush"] = Solid(Rgb(0x8E, 0x91, 0x8F));
                res["ScrollThumbBrush"] = Solid(Color.FromArgb(0x65, 0x8E, 0x91, 0x8F));
                res["ScrollThumbHoverBrush"] = Solid(Color.FromArgb(0xB0, 0xC4, 0xC7, 0xC5));
                res["TopNavHoverBgBrush"] = Solid(Rgb(0x2B, 0x2D, 0x30));
                res["TopNavSelectedBgBrush"] = Solid(selectedPillBg);
                res["TopNavSelectedBorderBrush"] = Solid(Color.FromArgb(0x88, tint.R, tint.G, tint.B));
                res["TopNavSelectedFgBrush"] = Solid(selectedPillFg);
                res["TopNavBadgeBgBrush"] = Solid(Rgb(0x2E, 0x31, 0x34));
                res["TopNavBadgeFgBrush"] = Solid(Rgb(0xC4, 0xC7, 0xC5));
                res["TrackBgBrush"] = Solid(Rgb(0x28, 0x2A, 0x2C));
                res["TrackTickBrush"] = Solid(Rgb(0x35, 0x37, 0x3A));

                res["KpiDotBlueBrush"] = Solid(Rgb(0x8A, 0xB4, 0xF8));
                res["KpiDotOkBrush"] = Solid(Rgb(0x81, 0xC9, 0x95));
                res["KpiDotRunBrush"] = Solid(tint);
                res["KpiDotWarnBrush"] = Solid(Rgb(0xFD, 0xD6, 0x63));
                res["KpiDotBadBrush"] = Solid(Rgb(0xF2, 0x8B, 0x82));
                res["KpiOkTextBrush"] = Solid(Rgb(0x81, 0xC9, 0x95));
                res["KpiRunTextBrush"] = Solid(tint);
                res["KpiBadTextBrush"] = Solid(Rgb(0xF2, 0x8B, 0x82));
                res["KpiBadBgBrush"] = Solid(Rgb(0x34, 0x20, 0x22));
                res["KpiBadBorderBrush"] = Solid(Rgb(0x7A, 0x36, 0x38));
                res["KpiActiveBgBrush"] = Solid(selectedPillBg);
                res["KpiActiveBorderBrush"] = Solid(tint);
                res["AutoFeedActiveBgBrush"] = Solid(Rgb(0x1A, 0x2B, 0x42));
                res["AutoFeedActiveBorderBrush"] = Solid(Rgb(0x4A, 0x78, 0xB8));

                res["RowSelectedBrush"] = Solid(Color.FromArgb(0x32, tint.R, tint.G, tint.B));
                res["RowCargoBrush"] = Solid(Color.FromArgb(0x24, 0x81, 0xC9, 0x95));
                res["RowRunBrush"] = Solid(Color.FromArgb(0x26, 0x8A, 0xB4, 0xF8));
                res["RowWaitBrush"] = Solid(Color.FromArgb(0x26, 0xFD, 0xD6, 0x63));
                res["RowFaultBrush"] = Solid(Color.FromArgb(0x2E, 0xF2, 0x8B, 0x82));
                res["StripeCargoBrush"] = Solid(Rgb(0x81, 0xC9, 0x95));
                res["StripeRunBrush"] = Solid(tint);
                res["StripeWaitBrush"] = Solid(Rgb(0xFD, 0xD6, 0x63));
                res["StripeFaultBrush"] = Solid(Rgb(0xF2, 0x8B, 0x82));

                res["CargoOnBgBrush"] = Solid(Rgb(0x1F, 0x3A, 0x2B));
                res["CargoOnFgBrush"] = Solid(Rgb(0x81, 0xC9, 0x95));
                res["CargoOnDotBrush"] = Solid(Rgb(0x81, 0xC9, 0x95));
                res["CargoOffBgBrush"] = Solid(Rgb(0x28, 0x2A, 0x2C));
                res["AutoFeedBgBrush"] = Solid(Rgb(0x1D, 0x31, 0x4A));
                res["AutoFeedFgBrush"] = Solid(Rgb(0x8A, 0xB4, 0xF8));

                res["PillNeutralBgBrush"] = Solid(Rgb(0x28, 0x2A, 0x2C));
                res["PillOkBgBrush"] = Solid(Rgb(0x1F, 0x3A, 0x2B));
                res["PillOkFgBrush"] = Solid(Rgb(0x81, 0xC9, 0x95));
                res["PillOkDotBrush"] = Solid(Rgb(0x81, 0xC9, 0x95));
                res["PillRunBgBrush"] = Solid(Rgb(0x1D, 0x31, 0x4A));
                res["PillRunFgBrush"] = Solid(Rgb(0x8A, 0xB4, 0xF8));
                res["PillRunDotBrush"] = Solid(Rgb(0x8A, 0xB4, 0xF8));
                res["PillWaitBgBrush"] = Solid(Rgb(0x3B, 0x31, 0x1B));
                res["PillWaitFgBrush"] = Solid(Rgb(0xFD, 0xD6, 0x63));
                res["PillWaitDotBrush"] = Solid(Rgb(0xFD, 0xD6, 0x63));
                res["PillBadBgBrush"] = Solid(Rgb(0x3C, 0x22, 0x24));
                res["PillBadFgBrush"] = Solid(Rgb(0xF2, 0x8B, 0x82));
                res["PillBadDotBrush"] = Solid(Rgb(0xF2, 0x8B, 0x82));
            }
            else
            {
                res["SurfaceCardBrush"] = Solid(preset.CardBg);
                res["SurfaceCardBorderBrush"] = Solid(preset.CardBorder);
                res["SurfaceCardHoverBrush"] = Solid(Rgb(0xF8, 0xFA, 0xFD));
                res["SurfaceWellBrush"] = Solid(Rgb(0xF8, 0xF9, 0xFA));
                res["GridHeaderBgBrush"] = Solid(Rgb(0xF8, 0xF9, 0xFA));
                res["HairlineBrush"] = Solid(Rgb(0xE8, 0xEA, 0xED));
                res["TextPrimaryBrush"] = Solid(Rgb(0x20, 0x21, 0x24));
                res["TextSecondaryBrush"] = Solid(Rgb(0x5F, 0x63, 0x68));
                res["TextMutedBrush"] = Solid(Rgb(0x80, 0x86, 0x8B));
                res["ScrollThumbBrush"] = Solid(Color.FromArgb(0x50, 0x5F, 0x63, 0x68));
                res["ScrollThumbHoverBrush"] = Solid(Color.FromArgb(0x90, 0x5F, 0x63, 0x68));
                res["TopNavHoverBgBrush"] = Solid(Mix(preset.ChromeBg, Rgb(0x20, 0x21, 0x24), 0.05));
                res["TopNavSelectedBgBrush"] = Solid(selectedPillBg);
                res["TopNavSelectedBorderBrush"] = Solid(Color.FromArgb(0x66, tint.R, tint.G, tint.B));
                res["TopNavSelectedFgBrush"] = Solid(selectedPillFg);
                res["TopNavBadgeBgBrush"] = Solid(Rgb(0xE8, 0xEA, 0xED));
                res["TopNavBadgeFgBrush"] = Solid(Rgb(0x3C, 0x40, 0x43));
                res["TrackBgBrush"] = Solid(Rgb(0xF1, 0xF3, 0xF4));
                res["TrackTickBrush"] = Solid(Rgb(0xE8, 0xEA, 0xED));

                res["KpiDotBlueBrush"] = Solid(tint);
                res["KpiDotOkBrush"] = Solid(Rgb(0x1E, 0x8E, 0x3E));
                res["KpiDotRunBrush"] = Solid(tint);
                res["KpiDotWarnBrush"] = Solid(Rgb(0xF9, 0xAB, 0x00));
                res["KpiDotBadBrush"] = Solid(Rgb(0xD9, 0x30, 0x25));
                res["KpiOkTextBrush"] = Solid(Rgb(0x13, 0x73, 0x33));
                res["KpiRunTextBrush"] = Solid(tint);
                res["KpiBadTextBrush"] = Solid(Rgb(0xC5, 0x22, 0x1F));
                res["KpiBadBgBrush"] = Solid(Rgb(0xFC, 0xE8, 0xE6));
                res["KpiBadBorderBrush"] = Solid(Rgb(0xF6, 0xAE, 0xA9));
                res["KpiActiveBgBrush"] = Solid(selectedPillBg);
                res["KpiActiveBorderBrush"] = Solid(tint);
                res["AutoFeedActiveBgBrush"] = Solid(Rgb(0xE8, 0xF0, 0xFE));
                res["AutoFeedActiveBorderBrush"] = Solid(Rgb(0xA8, 0xC7, 0xFA));

                res["RowSelectedBrush"] = Solid(Color.FromArgb(0x20, tint.R, tint.G, tint.B));
                res["RowCargoBrush"] = Solid(Color.FromArgb(0x16, 0x1E, 0x8E, 0x3E));
                res["RowRunBrush"] = Solid(Color.FromArgb(0x16, 0x1A, 0x73, 0xE8));
                res["RowWaitBrush"] = Solid(Color.FromArgb(0x1C, 0xF9, 0xAB, 0x00));
                res["RowFaultBrush"] = Solid(Color.FromArgb(0x1C, 0xD9, 0x30, 0x25));
                res["StripeCargoBrush"] = Solid(Rgb(0x1E, 0x8E, 0x3E));
                res["StripeRunBrush"] = Solid(tint);
                res["StripeWaitBrush"] = Solid(Rgb(0xF9, 0xAB, 0x00));
                res["StripeFaultBrush"] = Solid(Rgb(0xD9, 0x30, 0x25));

                res["CargoOnBgBrush"] = Solid(Rgb(0xE6, 0xF4, 0xEA));
                res["CargoOnFgBrush"] = Solid(Rgb(0x13, 0x73, 0x33));
                res["CargoOnDotBrush"] = Solid(Rgb(0x1E, 0x8E, 0x3E));
                res["CargoOffBgBrush"] = Solid(Rgb(0xF1, 0xF3, 0xF4));
                res["AutoFeedBgBrush"] = Solid(Rgb(0xE8, 0xF0, 0xFE));
                res["AutoFeedFgBrush"] = Solid(Rgb(0x19, 0x67, 0xD2));

                res["PillNeutralBgBrush"] = Solid(Rgb(0xF1, 0xF3, 0xF4));
                res["PillOkBgBrush"] = Solid(Rgb(0xE6, 0xF4, 0xEA));
                res["PillOkFgBrush"] = Solid(Rgb(0x13, 0x73, 0x33));
                res["PillOkDotBrush"] = Solid(Rgb(0x1E, 0x8E, 0x3E));
                res["PillRunBgBrush"] = Solid(Rgb(0xE8, 0xF0, 0xFE));
                res["PillRunFgBrush"] = Solid(Rgb(0x19, 0x67, 0xD2));
                res["PillRunDotBrush"] = Solid(Rgb(0x1A, 0x73, 0xE8));
                res["PillWaitBgBrush"] = Solid(Rgb(0xFE, 0xF7, 0xE0));
                res["PillWaitFgBrush"] = Solid(Rgb(0xB0, 0x60, 0x00));
                res["PillWaitDotBrush"] = Solid(Rgb(0xF9, 0xAB, 0x00));
                res["PillBadBgBrush"] = Solid(Rgb(0xFC, 0xE8, 0xE6));
                res["PillBadFgBrush"] = Solid(Rgb(0xC5, 0x22, 0x1F));
                res["PillBadDotBrush"] = Solid(Rgb(0xD9, 0x30, 0x25));
            }

            // ===== 2. KPI 通用顶部细条与旧引用兼容 =====
            res["KpiTopDefaultBrush"] = Solid(dark ? Rgb(0x3C, 0x40, 0x43) : Rgb(0xDA, 0xDC, 0xE0));
            res["KpiTopAccentBrush"] = Solid(tint);
            res["KpiTopOkBrush"] = Solid(dark ? Rgb(0x81, 0xC9, 0x95) : Rgb(0x1E, 0x8E, 0x3E));
            res["KpiTopRunBrush"] = Solid(tint);
            res["KpiTopBadBrush"] = Solid(dark ? Rgb(0xF2, 0x8B, 0x82) : Rgb(0xD9, 0x30, 0x25));
            res["NavAccentBrush"] = Solid(dark ? bright : tint);
            res["NavSelectedBrush"] = Solid(selectedPillBg);
            res["KpiAccentBrush"] = Solid(tint);

            Changed?.Invoke();
            ThemeApplied?.Invoke();
        }

        private static Color Rgb(byte r, byte g, byte b) => Color.FromRgb(r, g, b);

        private static Color Mix(Color a, Color b, double t) => Color.FromRgb(
            (byte)(a.R + (b.R - a.R) * t),
            (byte)(a.G + (b.G - a.G) * t),
            (byte)(a.B + (b.B - a.B) * t));

        private static SolidColorBrush Solid(Color c)
        {
            var b = new SolidColorBrush(c);
            b.Freeze();
            return b;
        }

        private void Load()
        {
            try
            {
                if (!File.Exists(AppPaths.AppearanceFile))
                {
                    return;
                }
                var lines = File.ReadAllLines(AppPaths.AppearanceFile)
                    .Select(l => l.Split('=', 2))
                    .Where(p => p.Length == 2)
                    .ToDictionary(p => p[0].Trim(), p => p[1].Trim(), StringComparer.OrdinalIgnoreCase);

                // 升级到 style=v4 后，首次默认进入「谷歌清雅」Google Material Design 3 主题，此后记忆用户选择
                if (lines.TryGetValue("style", out string style) && style == "v4")
                {
                    if (lines.TryGetValue("preset", out string presetKey))
                    {
                        Preset = Presets.FirstOrDefault(p => p.Key == presetKey) ?? Preset;
                    }
                    if (lines.TryGetValue("accent", out string accentKey))
                    {
                        var found = Schemes.FirstOrDefault(s => s.Key == accentKey);
                        if (found != null)
                        {
                            Scheme = found;
                            _accentOverridden = lines.TryGetValue("accentCustom", out string c) && c == "1";
                        }
                    }
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                _log($"外观设置读不了，用默认外观：{ex.Message}");
            }
        }

        private void Save()
        {
            try
            {
                Directory.CreateDirectory(AppPaths.DataRoot);
                File.WriteAllLines(AppPaths.AppearanceFile, new[]
                {
                    "style=v4",
                    $"preset={Preset.Key}",
                    $"accent={Scheme.Key}",
                    $"accentCustom={(_accentOverridden ? "1" : "0")}"
                });
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                _log($"外观设置没记住：{ex.Message}");
            }
        }
    }
}
