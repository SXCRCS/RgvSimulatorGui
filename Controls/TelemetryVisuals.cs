using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;

namespace Kean.Tools.RgvSimulatorGui
{
    /// <summary>
    /// 输送线微缩滚筒轨道视图：替换普通 ProgressBar，浅色主题下为清透淡蓝灰凹槽 + 宝石色滑块。
    /// </summary>
    public sealed class ConveyorTrackView : FrameworkElement
    {
        public static readonly DependencyProperty ProgressProperty = DependencyProperty.Register(
            nameof(Progress), typeof(double), typeof(ConveyorTrackView),
            new FrameworkPropertyMetadata(0.0, FrameworkPropertyMetadataOptions.AffectsRender));

        public static readonly DependencyProperty HasCargoProperty = DependencyProperty.Register(
            nameof(HasCargo), typeof(bool), typeof(ConveyorTrackView),
            new FrameworkPropertyMetadata(false, FrameworkPropertyMetadataOptions.AffectsRender));

        public static readonly DependencyProperty StateKindProperty = DependencyProperty.Register(
            nameof(StateKind), typeof(string), typeof(ConveyorTrackView),
            new FrameworkPropertyMetadata("idle", FrameworkPropertyMetadataOptions.AffectsRender));

        public static readonly DependencyProperty DirectionProperty = DependencyProperty.Register(
            nameof(Direction), typeof(byte), typeof(ConveyorTrackView),
            new FrameworkPropertyMetadata((byte)0, FrameworkPropertyMetadataOptions.AffectsRender));

        private static readonly Brush DarkTrack = Frozen(Color.FromRgb(0x28, 0x2A, 0x2C));
        private static readonly Brush LightTrack = Frozen(Color.FromRgb(0xF1, 0xF3, 0xF4));
        private static readonly Pen DarkBorder = FrozenPen(Color.FromRgb(0x3C, 0x40, 0x43), 1.0);
        private static readonly Pen LightBorder = FrozenPen(Color.FromRgb(0xDA, 0xDC, 0xE0), 1.0);
        private static readonly Pen DarkTick = FrozenPen(Color.FromRgb(0x35, 0x37, 0x3A), 1.0);
        private static readonly Pen LightTick = FrozenPen(Color.FromRgb(0xE8, 0xEA, 0xED), 1.0);

        private static readonly Brush CargoBrush = Frozen(Color.FromRgb(0x1E, 0x8E, 0x3E));
        private static readonly Brush CargoGlow = Frozen(Color.FromArgb(0x24, 0x1E, 0x8E, 0x3E));
        private static readonly Brush RunBrush = Frozen(Color.FromRgb(0x1A, 0x73, 0xE8));
        private static readonly Brush RunGlow = Frozen(Color.FromArgb(0x24, 0x1A, 0x73, 0xE8));
        private static readonly Brush WaitBrush = Frozen(Color.FromRgb(0xF9, 0xAB, 0x00));
        private static readonly Brush WaitGlow = Frozen(Color.FromArgb(0x28, 0xF9, 0xAB, 0x00));
        private static readonly Brush FaultBrush = Frozen(Color.FromRgb(0xD9, 0x30, 0x25));
        private static readonly Brush FaultGlow = Frozen(Color.FromArgb(0x2A, 0xD9, 0x30, 0x25));
        private static readonly Pen DarkRunArrow = FrozenPen(Color.FromArgb(0xCC, 0x8A, 0xB4, 0xF8), 1.2);
        private static readonly Pen LightRunArrow = FrozenPen(Color.FromArgb(0xCC, 0x1A, 0x73, 0xE8), 1.2);
        private static readonly Pen HighlightPen = FrozenPen(Color.FromArgb(0x88, 0xFF, 0xFF, 0xFF), 1.0);

        public double Progress { get => (double)GetValue(ProgressProperty); set => SetValue(ProgressProperty, value); }
        public bool HasCargo { get => (bool)GetValue(HasCargoProperty); set => SetValue(HasCargoProperty, value); }
        public string StateKind { get => (string)GetValue(StateKindProperty); set => SetValue(StateKindProperty, value); }
        public byte Direction { get => (byte)GetValue(DirectionProperty); set => SetValue(DirectionProperty, value); }

        public ConveyorTrackView()
        {
            Height = 16;
            MinWidth = 68;
            SnapsToDevicePixels = true;
            Loaded += (_, _) => AppearanceSettings.ThemeApplied += OnThemeChanged;
            Unloaded += (_, _) => AppearanceSettings.ThemeApplied -= OnThemeChanged;
        }

        private void OnThemeChanged() => InvalidateVisual();

        protected override void OnRender(DrawingContext dc)
        {
            double w = ActualWidth, h = ActualHeight;
            if (w < 16 || h < 8)
            {
                return;
            }
            bool dark = AppearanceSettings.CurrentIsDark;
            var trackRect = new Rect(0.5, 2.5, w - 1, h - 5);
            dc.DrawRoundedRectangle(dark ? DarkTrack : LightTrack, dark ? DarkBorder : LightBorder, trackRect, 4, 4);

            var tickPen = dark ? DarkTick : LightTick;
            double step = Math.Max(7, (w - 8) / 8.0);
            for (double x = 7; x < w - 5; x += step)
            {
                dc.DrawLine(tickPen, new Point(x, trackRect.Top + 2), new Point(x, trackRect.Bottom - 2));
            }

            string kind = StateKind ?? "idle";
            if (kind == "run")
            {
                var arrowPen = dark ? DarkRunArrow : LightRunArrow;
                bool reverse = Direction == 2;
                double cy = h / 2.0;
                for (double x = w * 0.28; x < w * 0.78; x += w * 0.24)
                {
                    if (reverse)
                    {
                        dc.DrawLine(arrowPen, new Point(x + 3, cy - 2.6), new Point(x, cy));
                        dc.DrawLine(arrowPen, new Point(x, cy), new Point(x + 3, cy + 2.6));
                    }
                    else
                    {
                        dc.DrawLine(arrowPen, new Point(x - 3, cy - 2.6), new Point(x, cy));
                        dc.DrawLine(arrowPen, new Point(x, cy), new Point(x - 3, cy + 2.6));
                    }
                }
            }

            if (!HasCargo && Progress <= 0.5)
            {
                return;
            }
            double pct = Math.Clamp(Progress, 0, 100) / 100.0;
            double boxW = Math.Clamp(w * 0.19, 10, 18);
            double boxH = h - 4;
            double usable = Math.Max(0, w - 4 - boxW);
            var box = new Rect(2 + usable * pct, (h - boxH) / 2.0, boxW, boxH);

            var (fill, glow) = kind switch
            {
                "fault" => (FaultBrush, FaultGlow),
                "wait" => (WaitBrush, WaitGlow),
                "run" => (RunBrush, RunGlow),
                _ => (CargoBrush, CargoGlow)
            };

            var glowRect = box;
            glowRect.Inflate(2.5, 2.0);
            dc.DrawRoundedRectangle(glow, null, glowRect, 4, 4);
            dc.DrawRoundedRectangle(fill, null, box, 3, 3);
            dc.DrawLine(HighlightPen, new Point(box.Left + 2, box.Top + 1.5), new Point(box.Right - 2, box.Top + 1.5));
        }

        private static Brush Frozen(Color c) { var b = new SolidColorBrush(c); b.Freeze(); return b; }
        private static Pen FrozenPen(Color c, double t) { var p = new Pen(Frozen(c), t); p.Freeze(); return p; }
    }

    /// <summary>提升机竖井视图数据项</summary>
    internal sealed record ShaftItem(
        object Tag, int Device, int Layer, int TargetLayer, int MaxLayers,
        bool IsRunning, bool HasFault, bool HasCar, bool HasCargo, string StateText, bool Selected);

    /// <summary>
    /// 提升机实时竖井立面图：浅色主题下采用清爽工程蓝图底 + 鲜明彩色轿厢与虚线目标框。
    /// </summary>
    public sealed class ElevatorShaftView : FrameworkElement
    {
        private static readonly Brush IdleCarLight = Frozen(Color.FromRgb(0x74, 0x77, 0x75));
        private static readonly Brush IdleCarDark = Frozen(Color.FromRgb(0x8E, 0x91, 0x8F));
        private static readonly Brush RunCar = Frozen(Color.FromRgb(0x1A, 0x73, 0xE8));
        private static readonly Brush RunCarDark = Frozen(Color.FromRgb(0x8A, 0xB4, 0xF8));
        private static readonly Brush RunGlow = Frozen(Color.FromArgb(0x28, 0x1A, 0x73, 0xE8));
        private static readonly Brush CargoCar = Frozen(Color.FromRgb(0x1E, 0x8E, 0x3E));
        private static readonly Brush CargoCarDark = Frozen(Color.FromRgb(0x81, 0xC9, 0x95));
        private static readonly Brush CargoGlow = Frozen(Color.FromArgb(0x26, 0x1E, 0x8E, 0x3E));
        private static readonly Brush FaultCar = Frozen(Color.FromRgb(0xD9, 0x30, 0x25));
        private static readonly Brush FaultCarDark = Frozen(Color.FromRgb(0xF2, 0x8B, 0x82));
        private static readonly Brush FaultGlow = Frozen(Color.FromArgb(0x2C, 0xD9, 0x30, 0x25));
        private static readonly Pen SelectedDarkPen = FrozenPen(Colors.White, 1.6);
        private static readonly Pen SelectedLightPen = FrozenPen(Color.FromRgb(0x20, 0x21, 0x24), 1.6);
        private static readonly Pen TargetDashPen = CreateDashPen(Color.FromRgb(0x1A, 0x73, 0xE8));
        private static readonly Brush VehicleDot = Frozen(Colors.White);
        private static readonly Brush PalletDot = Frozen(Color.FromRgb(0xCE, 0xEA, 0xD6));

        private IReadOnlyList<ShaftItem> _items = Array.Empty<ShaftItem>();
        private string _key = "";
        private readonly List<(Rect Box, ShaftItem Item)> _hits = new();
        private object _hoverTag;

        internal event Action<object> ShaftClicked;

        public ElevatorShaftView()
        {
            ClipToBounds = true;
            Cursor = Cursors.Hand;
            Loaded += (_, _) => AppearanceSettings.ThemeApplied += OnThemeChanged;
            Unloaded += (_, _) => AppearanceSettings.ThemeApplied -= OnThemeChanged;
        }

        private void OnThemeChanged() => InvalidateVisual();

        internal void SetData(IReadOnlyList<ShaftItem> items)
        {
            string key = string.Join(";", items.Select(i =>
                $"{i.Device}:{i.Layer}:{i.TargetLayer}:{i.MaxLayers}:{i.IsRunning}:{i.HasFault}:{i.HasCar}:{i.HasCargo}:{i.Selected}"));
            if (key == _key)
            {
                return;
            }
            _key = key;
            _items = items;
            InvalidateVisual();
        }

        protected override void OnRender(DrawingContext dc)
        {
            double w = ActualWidth, h = ActualHeight;
            if (w < 60 || h < 60)
            {
                return;
            }
            bool dark = AppearanceSettings.CurrentIsDark;
            var bgBrush = Frozen(AppearanceSettings.CurrentBlueprintBg);
            var bgBorder = FrozenPen(AppearanceSettings.CurrentBlueprintBorder, 1.0);
            var gridLine = FrozenPen(AppearanceSettings.CurrentBlueprintGrid, 0.8);
            var railBg = Frozen(dark ? Color.FromRgb(0x23, 0x25, 0x27) : Colors.White);
            var railPen = FrozenPen(AppearanceSettings.CurrentBlueprintBorder, 1.0);
            var textMain = Frozen(dark ? Color.FromRgb(0xE3, 0xE3, 0xE3) : Color.FromRgb(0x20, 0x21, 0x24));
            var textSub = Frozen(dark ? Color.FromRgb(0x9A, 0xA0, 0xA6) : Color.FromRgb(0x5F, 0x63, 0x68));
            var selectedPen = dark ? SelectedDarkPen : SelectedLightPen;

            dc.DrawRoundedRectangle(bgBrush, bgBorder, new Rect(0.5, 0.5, w - 1, h - 1), 8, 8);
            _hits.Clear();

            double dpi = VisualTreeHelper.GetDpi(this).PixelsPerDip;
            var mono = new Typeface("Cascadia Mono, Consolas, Microsoft YaHei UI");
            if (_items.Count == 0)
            {
                var empty = new FormattedText("暂无运行中的提升机", CultureInfo.CurrentUICulture, FlowDirection.LeftToRight, mono, 11.5, textSub, dpi);
                dc.DrawText(empty, new Point((w - empty.Width) / 2, (h - empty.Height) / 2));
                return;
            }

            int maxLayers = Math.Max(2, _items.Max(i => Math.Max(i.MaxLayers, Math.Max(i.Layer, i.TargetLayer))));
            const double leftMargin = 32, rightMargin = 12, topMargin = 26, bottomMargin = 28;
            double plotH = Math.Max(24, h - topMargin - bottomMargin);
            double plotW = Math.Max(40, w - leftMargin - rightMargin);
            double stepY = plotH / maxLayers;
            double CenterY(int layer) => topMargin + (maxLayers - Math.Clamp(layer, 1, maxLayers) + 0.5) * stepY;

            int labelStep = maxLayers > 8 ? 2 : 1;
            for (int lv = 1; lv <= maxLayers; lv++)
            {
                double y = CenterY(lv);
                dc.DrawLine(gridLine, new Point(leftMargin, y), new Point(w - rightMargin, y));
                if (lv == 1 || lv == maxLayers || lv % labelStep == 0)
                {
                    var lbl = new FormattedText($"{lv}F", CultureInfo.CurrentUICulture, FlowDirection.LeftToRight, mono, 9.5, textSub, dpi);
                    dc.DrawText(lbl, new Point(leftMargin - lbl.Width - 6, y - lbl.Height / 2));
                }
            }

            double colW = plotW / _items.Count;
            double shaftW = Math.Clamp(colW * 0.56, 20, 44);
            for (int idx = 0; idx < _items.Count; idx++)
            {
                var item = _items[idx];
                double cx = leftMargin + (idx + 0.5) * colW;
                dc.DrawRoundedRectangle(railBg, railPen, new Rect(cx - shaftW / 2, topMargin, shaftW, plotH), 4, 4);

                var idTxt = new FormattedText(item.Device.ToString(), CultureInfo.CurrentUICulture, FlowDirection.LeftToRight, mono, 10,
                    item.Selected ? RunCar : textMain, dpi);
                dc.DrawText(idTxt, new Point(cx - idTxt.Width / 2, 7));

                if (item.TargetLayer > 0 && item.TargetLayer != item.Layer)
                {
                    double ty = CenterY(item.TargetLayer);
                    double ly = CenterY(item.Layer);
                    dc.DrawLine(TargetDashPen, new Point(cx, ly), new Point(cx, ty));
                    double ch = Math.Clamp(stepY * 0.72, 10, 22);
                    dc.DrawRoundedRectangle(null, TargetDashPen, new Rect(cx - (shaftW - 6) / 2, ty - ch / 2, shaftW - 6, ch), 3, 3);
                }

                double carH = Math.Clamp(stepY * 0.78, 11, 24);
                double carW = shaftW - 5;
                double cy = CenterY(item.Layer);
                var carRect = new Rect(cx - carW / 2, cy - carH / 2, carW, carH);
                var (fill, glow) = item.HasFault ? (dark ? FaultCarDark : FaultCar, FaultGlow)
                    : item.IsRunning ? (dark ? RunCarDark : RunCar, RunGlow)
                    : (item.HasCargo || item.HasCar) ? (dark ? CargoCarDark : CargoCar, CargoGlow)
                    : (dark ? IdleCarDark : IdleCarLight, null);
                if (glow != null)
                {
                    var g = carRect;
                    g.Inflate(3.5, 2.5);
                    dc.DrawRoundedRectangle(glow, null, g, 5, 5);
                }
                dc.DrawRoundedRectangle(fill, item.Selected ? selectedPen : null, carRect, 3, 3);

                if (item.HasCar)
                {
                    double dw = Math.Min(carW - 8, 12), dh = Math.Min(carH - 6, 8);
                    dc.DrawRoundedRectangle(VehicleDot, null, new Rect(cx - dw / 2, cy - dh / 2, dw, dh), 2, 2);
                }
                else if (item.HasCargo)
                {
                    double dw = Math.Min(carW - 8, 10), dh = Math.Min(carH - 6, 8);
                    dc.DrawRoundedRectangle(PalletDot, null, new Rect(cx - dw / 2, cy - dh / 2, dw, dh), 1.5, 1.5);
                }

                string foot = item.HasFault ? "故障" : $"{item.Layer}F";
                var footTxt = new FormattedText(foot, CultureInfo.CurrentUICulture, FlowDirection.LeftToRight, mono, 9.5,
                    item.HasFault ? FaultCar : textSub, dpi);
                dc.DrawText(footTxt, new Point(cx - footTxt.Width / 2, h - bottomMargin + 7));

                _hits.Add((new Rect(cx - colW / 2, topMargin - 16, colW, plotH + 38), item));
            }
        }

        protected override void OnMouseMove(MouseEventArgs e)
        {
            var p = e.GetPosition(this);
            var hit = _hits.FirstOrDefault(h => h.Box.Contains(p));
            if (!ReferenceEquals(hit.Item?.Tag, _hoverTag))
            {
                _hoverTag = hit.Item?.Tag;
                ToolTip = hit.Item == null
                    ? "点击竖井选中对应提升机"
                    : $"提升机 {hit.Item.Device} · {hit.Item.Layer}F → {hit.Item.TargetLayer}F · {hit.Item.StateText}"
                      + (hit.Item.HasCar ? " · 轿厢有车" : hit.Item.HasCargo ? " · 轿厢有托盘" : "");
            }
            base.OnMouseMove(e);
        }

        protected override void OnMouseLeftButtonDown(MouseButtonEventArgs e)
        {
            var p = e.GetPosition(this);
            var hit = _hits.FirstOrDefault(h => h.Box.Contains(p));
            if (hit.Item?.Tag != null)
            {
                ShaftClicked?.Invoke(hit.Item.Tag);
                e.Handled = true;
            }
            base.OnMouseLeftButtonDown(e);
        }

        private static Pen CreateDashPen(Color c)
        {
            var p = new Pen(Frozen(c), 1.2) { DashStyle = new DashStyle(new[] { 3.0, 2.5 }, 0) };
            p.Freeze();
            return p;
        }

        private static Brush Frozen(Color c) { var b = new SolidColorBrush(c); b.Freeze(); return b; }
        private static Pen FrozenPen(Color c, double t) { var p = new Pen(Frozen(c), t); p.Freeze(); return p; }
    }

    /// <summary>单工位穿梭车横向轨道视图数据项</summary>
    internal sealed record RailShuttleItem(
        object Tag, int Device, uint PositionMm, int CurrentStation, int TargetStation,
        bool IsRunning, bool HasFault, bool OnlineStop, bool Loaded, bool ForkMiddle,
        IReadOnlyDictionary<int, uint> Stations, bool Selected);

    /// <summary>
    /// 单工位穿梭车实时双轨视图：浅色蓝图底 + 鲜明靛紫/钴蓝车身 + 琥珀伸出货叉 + 翠绿货箱。
    /// </summary>
    public sealed class ShuttleRailView : FrameworkElement
    {
        private static readonly Brush TargetTick = Frozen(Color.FromRgb(0x1A, 0x73, 0xE8));
        private static readonly Brush CarIdleLight = Frozen(Color.FromRgb(0x5F, 0x63, 0x68));
        private static readonly Brush CarIdleDark = Frozen(Color.FromRgb(0x9A, 0xA0, 0xA6));
        private static readonly Brush CarRun = Frozen(Color.FromRgb(0x1A, 0x73, 0xE8));
        private static readonly Brush CarRunDark = Frozen(Color.FromRgb(0x8A, 0xB4, 0xF8));
        private static readonly Brush CarRunGlow = Frozen(Color.FromArgb(0x28, 0x1A, 0x73, 0xE8));
        private static readonly Brush CarCargo = Frozen(Color.FromRgb(0x1E, 0x8E, 0x3E));
        private static readonly Brush CarCargoDark = Frozen(Color.FromRgb(0x81, 0xC9, 0x95));
        private static readonly Brush CarCargoGlow = Frozen(Color.FromArgb(0x26, 0x1E, 0x8E, 0x3E));
        private static readonly Brush CarFault = Frozen(Color.FromRgb(0xD9, 0x30, 0x25));
        private static readonly Brush CarFaultDark = Frozen(Color.FromRgb(0xF2, 0x8B, 0x82));
        private static readonly Brush CarFaultGlow = Frozen(Color.FromArgb(0x2C, 0xD9, 0x30, 0x25));
        private static readonly Brush ForkArm = Frozen(Color.FromRgb(0xF9, 0xAB, 0x00));
        private static readonly Pen SelectedDarkPen = FrozenPen(Colors.White, 1.6);
        private static readonly Pen SelectedLightPen = FrozenPen(Color.FromRgb(0x20, 0x21, 0x24), 1.6);

        private IReadOnlyList<RailShuttleItem> _items = Array.Empty<RailShuttleItem>();
        private string _key = "";
        private readonly List<(Rect Box, RailShuttleItem Item)> _hits = new();

        internal event Action<object> ShuttleClicked;

        public ShuttleRailView()
        {
            ClipToBounds = true;
            Cursor = Cursors.Hand;
            Loaded += (_, _) => AppearanceSettings.ThemeApplied += OnThemeChanged;
            Unloaded += (_, _) => AppearanceSettings.ThemeApplied -= OnThemeChanged;
        }

        private void OnThemeChanged() => InvalidateVisual();

        internal void SetData(IReadOnlyList<RailShuttleItem> items)
        {
            string key = string.Join(";", items.Select(i =>
                $"{i.Device}:{i.PositionMm}:{i.CurrentStation}:{i.TargetStation}:{i.IsRunning}:{i.HasFault}:{i.OnlineStop}:{i.Loaded}:{i.ForkMiddle}:{i.Selected}"));
            if (key == _key)
            {
                return;
            }
            _key = key;
            _items = items;
            InvalidateVisual();
        }

        protected override void OnRender(DrawingContext dc)
        {
            double w = ActualWidth, h = ActualHeight;
            if (w < 120 || h < 44)
            {
                return;
            }
            bool dark = AppearanceSettings.CurrentIsDark;
            var bgBrush = Frozen(AppearanceSettings.CurrentBlueprintBg);
            var bgBorder = FrozenPen(AppearanceSettings.CurrentBlueprintBorder, 1.0);
            var railLine = FrozenPen(dark ? Color.FromRgb(0x5F, 0x63, 0x68) : Color.FromRgb(0xBD, 0xC1, 0xC6), 2.5);
            var tickPen = FrozenPen(dark ? Color.FromRgb(0x9A, 0xA0, 0xA6) : Color.FromRgb(0x80, 0x86, 0x8B), 1.2);
            var textMain = Frozen(dark ? Color.FromRgb(0xE3, 0xE3, 0xE3) : Color.FromRgb(0x20, 0x21, 0x24));
            var textSub = Frozen(dark ? Color.FromRgb(0x9A, 0xA0, 0xA6) : Color.FromRgb(0x5F, 0x63, 0x68));
            var selectedPen = dark ? SelectedDarkPen : SelectedLightPen;

            dc.DrawRoundedRectangle(bgBrush, bgBorder, new Rect(0.5, 0.5, w - 1, h - 1), 8, 8);
            _hits.Clear();

            double dpi = VisualTreeHelper.GetDpi(this).PixelsPerDip;
            var mono = new Typeface("Cascadia Mono, Consolas, Microsoft YaHei UI");
            if (_items.Count == 0)
            {
                var empty = new FormattedText("暂无运行中的单工位穿梭车", CultureInfo.CurrentUICulture, FlowDirection.LeftToRight, mono, 11.5, textSub, dpi);
                dc.DrawText(empty, new Point((w - empty.Width) / 2, (h - empty.Height) / 2));
                return;
            }

            const double leftPad = 76, rightPad = 104, trackInset = 18;
            double trackX0 = leftPad + trackInset;
            double trackX1 = Math.Max(trackX0 + 60, w - rightPad - trackInset);
            double trackW = trackX1 - trackX0;
            double rowH = h / _items.Count;

            for (int i = 0; i < _items.Count; i++)
            {
                var item = _items[i];
                double y0 = i * rowH;
                double cy = y0 + rowH * 0.52;
                int floorPrefix = item.Device / 10000;

                var lbl = new FormattedText($"{item.Device}", CultureInfo.CurrentUICulture, FlowDirection.LeftToRight, mono, 11,
                    item.Selected ? (dark ? CarRunDark : CarRun) : textMain, dpi);
                var flTxt = new FormattedText($"{floorPrefix}F 轨道", CultureInfo.CurrentUICulture, FlowDirection.LeftToRight, mono, 9.5, textSub, dpi);
                dc.DrawText(lbl, new Point(12, cy - lbl.Height + 1));
                dc.DrawText(flTxt, new Point(12, cy + 2));

                var floorStations = (item.Stations ?? new Dictionary<int, uint>())
                    .Where(kv => kv.Key / 10000 == floorPrefix && kv.Value > 0)
                    .GroupBy(kv => kv.Value)
                    .OrderBy(g => g.Key)
                    .ToList();

                uint minMm = floorStations.Count > 0 ? Math.Min(item.PositionMm, floorStations.Min(g => g.Key)) : 0;
                uint maxMm = floorStations.Count > 0 ? Math.Max(item.PositionMm, floorStations.Max(g => g.Key)) : 10000;
                double span = Math.Max(1000.0, maxMm - minMm);
                double PosX(uint mm) => trackX0 + (mm - minMm) / span * trackW;

                dc.DrawLine(railLine, new Point(trackX0 - 4, cy), new Point(trackX1 + 4, cy));

                double lastLabelRight = double.NegativeInfinity;
                foreach (var group in floorStations)
                {
                    double sx = PosX(group.Key);
                    bool isTarget = item.TargetStation > 0 && group.Any(kv => kv.Key == item.TargetStation);
                    dc.DrawLine(tickPen, new Point(sx, cy - 5), new Point(sx, cy + 5));
                    if (isTarget)
                    {
                        dc.DrawEllipse(TargetTick, null, new Point(sx, cy), 4, 4);
                    }
                    string shortSt = group.OrderBy(kv => kv.Key).First().Key.ToString();
                    if (shortSt.Length >= 2)
                    {
                        var stTxt = new FormattedText(shortSt, CultureInfo.CurrentUICulture, FlowDirection.LeftToRight, mono, 8.5,
                            isTarget ? (dark ? CarRunDark : CarRun) : textSub, dpi);
                        double tx = sx - stTxt.Width / 2;
                        if (tx >= lastLabelRight + 5 || isTarget)
                        {
                            dc.DrawText(stTxt, new Point(tx, cy + 8));
                            lastLabelRight = tx + stTxt.Width;
                        }
                    }
                }

                double carX = PosX(item.PositionMm);
                const double carW = 24, carH = 14;
                var carRect = new Rect(carX - carW / 2, cy - carH / 2, carW, carH);
                var (fill, glow) = (item.HasFault || item.OnlineStop) ? (dark ? CarFaultDark : CarFault, CarFaultGlow)
                    : item.IsRunning ? (dark ? CarRunDark : CarRun, CarRunGlow)
                    : item.Loaded ? (dark ? CarCargoDark : CarCargo, CarCargoGlow)
                    : (dark ? CarIdleDark : CarIdleLight, null);

                if (!item.ForkMiddle)
                {
                    dc.DrawRoundedRectangle(ForkArm, null, new Rect(carX - 5, carRect.Top - 8, 10, 8), 1.5, 1.5);
                }
                if (glow != null)
                {
                    var g = carRect;
                    g.Inflate(3.5, 3.0);
                    dc.DrawRoundedRectangle(glow, null, g, 5, 5);
                }
                dc.DrawRoundedRectangle(fill, item.Selected ? selectedPen : null, carRect, 3.5, 3.5);
                if (item.Loaded)
                {
                    double ly = item.ForkMiddle ? cy - 3.5 : carRect.Top - 7;
                    dc.DrawRoundedRectangle(dark ? CarCargoDark : CarCargo, FrozenPen(Colors.White, 0.9), new Rect(carX - 5.5, ly, 11, 7), 1.5, 1.5);
                }

                var mmTxt = new FormattedText($"{item.PositionMm} mm", CultureInfo.CurrentUICulture, FlowDirection.LeftToRight, mono, 10.5,
                    item.IsRunning ? (dark ? CarRunDark : CarRun) : textMain, dpi);
                var stSummary = new FormattedText(item.CurrentStation > 0 ? $"停 {item.CurrentStation}" : (item.TargetStation > 0 ? $"→ {item.TargetStation}" : "行驶/空闲"),
                    CultureInfo.CurrentUICulture, FlowDirection.LeftToRight, mono, 9.2, textSub, dpi);
                dc.DrawText(mmTxt, new Point(w - rightPad + 14, cy - mmTxt.Height + 1));
                dc.DrawText(stSummary, new Point(w - rightPad + 14, cy + 2));

                _hits.Add((new Rect(0, y0, w, rowH), item));
            }
        }

        protected override void OnMouseLeftButtonDown(MouseButtonEventArgs e)
        {
            var p = e.GetPosition(this);
            var hit = _hits.FirstOrDefault(h => h.Box.Contains(p));
            if (hit.Item?.Tag != null)
            {
                ShuttleClicked?.Invoke(hit.Item.Tag);
                e.Handled = true;
            }
            base.OnMouseLeftButtonDown(e);
        }

        private static Brush Frozen(Color c) { var b = new SolidColorBrush(c); b.Freeze(); return b; }
        private static Pen FrozenPen(Color c, double t) { var p = new Pen(Frozen(c), t); p.Freeze(); return p; }
    }
}
