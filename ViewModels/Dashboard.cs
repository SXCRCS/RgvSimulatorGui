using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Globalization;
using System.Linq;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Effects;
using System.Windows.Input;
using System.Windows.Shapes;

namespace Kean.Tools.RgvSimulatorGui
{
    /// <summary>轻量化命令（KPI 卡片点击筛选用）</summary>
    public sealed class SimpleCommand : ICommand
    {
        private readonly Action _execute;

        public SimpleCommand(Action execute) => _execute = execute;

        public event EventHandler CanExecuteChanged
        {
            add { }
            remove { }
        }

        public bool CanExecute(object parameter) => _execute != null;

        public void Execute(object parameter) => _execute?.Invoke();
    }

    /// <summary>页面顶部实时指标条的一格（数字格或曲线格，可选点击筛选）</summary>
    public sealed class KpiVm : INotifyPropertyChanged
    {
        private string _label = "", _value = "", _unit = "", _tone = "", _tip, _palette = "";
        private bool _isActiveFilter, _isClickable;
        private ICommand _clickCommand;
        private PointCollection _points = new(), _area = new();

        public event PropertyChangedEventHandler PropertyChanged;

        public string Label { get => _label; set => Set(ref _label, value, nameof(Label)); }
        public string Value { get => _value; set => Set(ref _value, value, nameof(Value)); }
        public string Unit { get => _unit; set => Set(ref _unit, value, nameof(Unit)); }
        public string Tip { get => _tip; set => Set(ref _tip, value, nameof(Tip)); }

        /// <summary>柔和渐层色盘：blue / green / cyan / rose / violet / amber / ""</summary>
        public string Palette { get => _palette; set => Set(ref _palette, value, nameof(Palette)); }

        /// <summary>数字颜色：""（默认）/ run（主色）/ ok（绿）/ bad（红）</summary>
        public string Tone { get => _tone; set => Set(ref _tone, value, nameof(Tone)); }

        /// <summary>第一格用主色渐变底强调</summary>
        public bool IsAccent { get; init; }

        /// <summary>曲线格：数字右边画最近一段的走势</summary>
        public bool IsSpark { get; init; }

        public bool IsClickable { get => _isClickable; set { if (_isClickable != value) { _isClickable = value; Raise(nameof(IsClickable)); } } }

        public bool IsActiveFilter { get => _isActiveFilter; set { if (_isActiveFilter != value) { _isActiveFilter = value; Raise(nameof(IsActiveFilter)); } } }

        public ICommand ClickCommand { get => _clickCommand; set { if (!ReferenceEquals(_clickCommand, value)) { _clickCommand = value; Raise(nameof(ClickCommand)); } } }

        public PointCollection Points { get => _points; private set { _points = value; Raise(nameof(Points)); } }
        public PointCollection Area { get => _area; private set { _area = value; Raise(nameof(Area)); } }

        /// <summary>按历史值重画曲线（画布 200 × 32，越大越靠上）</summary>
        public void Plot(IReadOnlyList<double> history)
        {
            var line = new PointCollection();
            var area = new PointCollection();
            if (history.Count >= 2)
            {
                double max = Math.Max(history.Max(), 1);
                double step = 200.0 / (history.Count - 1);
                area.Add(new Point(0, 32));
                for (int i = 0; i < history.Count; i++)
                {
                    var p = new Point(i * step, 30 - history[i] / max * 26);
                    line.Add(p);
                    area.Add(p);
                }
                area.Add(new Point(200, 32));
            }
            line.Freeze();
            area.Freeze();
            Points = line;
            Area = area;
        }

        private void Set(ref string field, string value, string name)
        {
            if (field == value)
            {
                return;
            }
            field = value;
            Raise(name);
        }

        private void Raise(string name) => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
    }

    /// <summary>一个计数器的速率历史（每拍取一次差值，换算成每秒）</summary>
    internal sealed class RateHistory
    {
        private const int Keep = 80;
        private long? _last;
        private readonly List<double> _raw = new();

        /// <summary>画曲线用：每拍取最近 1 秒的平均（成批到达的计数一拍多一拍少，直接画会像条形码）</summary>
        public List<double> Values { get; } = new();

        public double Sample(long total, double ticksPerSecond)
        {
            double rate = _last is long last ? Math.Max(0, total - last) * ticksPerSecond : 0;
            _last = total;
            _raw.Add(rate);
            if (_raw.Count > Keep)
            {
                _raw.RemoveAt(0);
            }
            int n = Math.Min(_raw.Count, (int)Math.Max(1, ticksPerSecond));
            double smooth = _raw.Skip(_raw.Count - n).Average();
            Values.Add(smooth);
            if (Values.Count > Keep)
            {
                Values.RemoveAt(0);
            }
            return smooth;
        }

        public void Reset()
        {
            _last = null;
            _raw.Clear();
            Values.Clear();
        }
    }

    /// <summary>小地图上的一台车</summary>
    internal sealed record MapCar(object Tag, int Bay, int Row, bool Fault, bool Selected, bool HasCargo = false, string Label = "");

    /// <summary>
    /// 一层的货位小地图：深色屏，灰点是货位，发光小方块是车（红 = 故障，白框 = 选中，角标 = 有货）。
    /// 点车触发 <see cref="CarClicked"/>（参数是 <see cref="MapCar.Tag"/>）。
    /// </summary>
    public sealed class MiniMap : FrameworkElement
    {
        private static readonly Brush DarkScreen = Frozen(Color.FromRgb(0x18, 0x19, 0x1B));
        private static readonly Brush DarkCellDot = Frozen(Color.FromRgb(0x3C, 0x40, 0x43));
        private static readonly Brush LightCellDot = Frozen(Color.FromRgb(0xDA, 0xDC, 0xE0));
        private static readonly Brush CarDark = Frozen(Color.FromRgb(0x8A, 0xB4, 0xF8));
        private static readonly Brush CarLight = Frozen(Color.FromRgb(0x1A, 0x73, 0xE8));
        private static readonly Brush CarGlowDark = Frozen(Color.FromArgb(0x30, 0x8A, 0xB4, 0xF8));
        private static readonly Brush CarGlowLight = Frozen(Color.FromArgb(0x26, 0x1A, 0x73, 0xE8));
        private static readonly Brush Bad = Frozen(Color.FromRgb(0xD9, 0x30, 0x25));
        private static readonly Brush BadGlow = Frozen(Color.FromArgb(0x2C, 0xD9, 0x30, 0x25));
        private static readonly Brush CargoDot = Frozen(Color.FromRgb(0x1E, 0x8E, 0x3E));
        private static readonly Brush LabelDark = Frozen(Color.FromRgb(0xE3, 0xE3, 0xE3));
        private static readonly Brush LabelLight = Frozen(Color.FromRgb(0x20, 0x21, 0x24));
        private static readonly Brush HintDark = Frozen(Color.FromRgb(0x9A, 0xA0, 0xA6));
        private static readonly Brush HintLight = Frozen(Color.FromRgb(0x5F, 0x63, 0x68));
        private static readonly Pen SelectedDarkPen = FrozenPen(Colors.White, 1.5);
        private static readonly Pen SelectedLightPen = FrozenPen(Color.FromRgb(0x20, 0x21, 0x24), 1.6);
        private static readonly Pen CargoPen = FrozenPen(Colors.White, 1.0);

        private IReadOnlyList<(int Bay, int Row)> _cells = Array.Empty<(int, int)>();
        private IReadOnlyList<MapCar> _cars = Array.Empty<MapCar>();
        private string _key = "";
        private readonly List<(Rect Box, MapCar Car)> _hits = new();
        private object _hoverTag;

        internal event Action<object> CarClicked;

        public MiniMap()
        {
            ClipToBounds = true;
            Cursor = System.Windows.Input.Cursors.Hand;
            Loaded += (_, _) => AppearanceSettings.ThemeApplied += OnThemeChanged;
            Unloaded += (_, _) => AppearanceSettings.ThemeApplied -= OnThemeChanged;
        }

        private void OnThemeChanged() => InvalidateVisual();

        /// <summary>换数据；内容没变不重画</summary>
        internal void SetData(IReadOnlyList<(int Bay, int Row)> cells, IReadOnlyList<MapCar> cars)
        {
            string key = cells.Count + "|" + string.Join(";", cars.Select(c => $"{c.Bay},{c.Row},{c.Fault},{c.Selected},{c.HasCargo},{c.Label}"));
            if (key == _key && ReferenceEquals(cells, _cells))
            {
                return;
            }
            _key = key;
            _cells = cells;
            _cars = cars;
            InvalidateVisual();
        }

        protected override void OnRender(DrawingContext dc)
        {
            var bounds = new Rect(RenderSize);
            bool dark = AppearanceSettings.CurrentIsDark;
            var screenBrush = dark ? DarkScreen : Frozen(AppearanceSettings.CurrentBlueprintBg);
            var borderPen = FrozenPen(AppearanceSettings.CurrentBlueprintBorder, 1.0);
            var gridPen = FrozenPen(Color.FromArgb(dark ? (byte)0x40 : (byte)0x90, AppearanceSettings.CurrentBlueprintGrid.R, AppearanceSettings.CurrentBlueprintGrid.G, AppearanceSettings.CurrentBlueprintGrid.B), 0.75);
            var cellDot = dark ? DarkCellDot : LightCellDot;
            var carBrush = dark ? CarDark : CarLight;
            var carGlow = dark ? CarGlowDark : CarGlowLight;
            var labelBrush = dark ? LabelDark : LabelLight;
            var hintBrush = dark ? HintDark : HintLight;
            var selectedPen = dark ? SelectedDarkPen : SelectedLightPen;

            dc.DrawRoundedRectangle(screenBrush, borderPen, new Rect(0.5, 0.5, Math.Max(0, bounds.Width - 1), Math.Max(0, bounds.Height - 1)), 8, 8);
            _hits.Clear();
            var all = _cells.Concat(_cars.Select(c => (c.Bay, c.Row))).ToList();
            double dpi = VisualTreeHelper.GetDpi(this).PixelsPerDip;
            var labelFace = new Typeface("Cascadia Mono, Consolas, Microsoft YaHei UI");
            if (all.Count == 0)
            {
                var text = new FormattedText("没有车在跑", CultureInfo.CurrentUICulture, FlowDirection.LeftToRight,
                    new Typeface("Microsoft YaHei UI"), 12, hintBrush, dpi);
                dc.DrawText(text, new Point((bounds.Width - text.Width) / 2, (bounds.Height - text.Height) / 2));
                return;
            }
            const double legendH = 22;
            double mapH = Math.Max(24, bounds.Height - legendH);
            int minBay = all.Min(c => c.Bay), maxBay = all.Max(c => c.Bay);
            int minRow = all.Min(c => c.Row), maxRow = all.Max(c => c.Row);
            const double pad = 12;
            double cell = Math.Min((bounds.Width - 2 * pad) / (maxBay - minBay + 1), (mapH - 2 * pad) / (maxRow - minRow + 1));
            cell = Math.Max(2, Math.Min(cell, 22));
            double ox = (bounds.Width - cell * (maxBay - minBay + 1)) / 2;
            double oy = (mapH - cell * (maxRow - minRow + 1)) / 2;
            Point Center(int bay, int row) => new(ox + (bay - minBay + 0.5) * cell, oy + (row - minRow + 0.5) * cell);

            // 清爽工程蓝图细网格
            double gw = cell * (maxBay - minBay + 1), gh = cell * (maxRow - minRow + 1);
            for (int i = 0; i <= 4; i++)
            {
                double gx = ox + gw * i / 4.0;
                double gy = oy + gh * i / 4.0;
                dc.DrawLine(gridPen, new Point(gx, oy), new Point(gx, oy + gh));
                dc.DrawLine(gridPen, new Point(ox, gy), new Point(ox + gw, gy));
            }

            double dot = Math.Max(1.8, cell * 0.28);
            foreach (var (bay, row) in _cells)
            {
                var c = Center(bay, row);
                dc.DrawRectangle(cellDot, null, new Rect(c.X - dot / 2, c.Y - dot / 2, dot, dot));
            }
            double size = Math.Max(5.5, Math.Min(cell * 0.8, 12.5));
            foreach (var car in _cars.OrderBy(c => c.Selected))
            {
                var c = Center(car.Bay, car.Row);
                var box = new Rect(c.X - size / 2, c.Y - size / 2, size, size);
                var glow = box;
                glow.Inflate(size * 0.42, size * 0.42);
                dc.DrawRoundedRectangle(car.Fault ? BadGlow : carGlow, null, glow, size * 0.6, size * 0.6);
                dc.DrawRoundedRectangle(car.Fault ? Bad : carBrush, null, box, 2.5, 2.5);
                if (car.HasCargo)
                {
                    double r = Math.Max(2.3, size * 0.26);
                    dc.DrawEllipse(CargoDot, CargoPen, new Point(box.Right - 0.5, box.Top + 0.5), r, r);
                }
                if (car.Selected)
                {
                    var ring = box;
                    ring.Inflate(3, 3);
                    dc.DrawRoundedRectangle(null, selectedPen, ring, 3.5, 3.5);
                }
                if (cell >= 12 && !string.IsNullOrEmpty(car.Label))
                {
                    var ft = new FormattedText(car.Label, CultureInfo.CurrentUICulture, FlowDirection.LeftToRight, labelFace, 8.5, labelBrush, dpi);
                    double lx = Math.Clamp(c.X - ft.Width / 2, 3, Math.Max(3, bounds.Width - ft.Width - 3));
                    double ly = box.Bottom + 2 + ft.Height <= mapH - 2 ? box.Bottom + 2 : Math.Max(2, box.Top - ft.Height - 2);
                    dc.DrawText(ft, new Point(lx, ly));
                }
                var hit = box;
                hit.Inflate(4, 4);
                _hits.Add((hit, car));
            }

            // 底部精致图例
            double lyBar = bounds.Height - legendH;
            dc.DrawLine(gridPen, new Point(10, lyBar), new Point(bounds.Width - 10, lyBar));
            double lxPos = 12;
            double itemCy = lyBar + legendH / 2;
            DrawLegend(carBrush, "空车");
            DrawLegend(CargoDot, "有货");
            DrawLegend(Bad, "故障");

            void DrawLegend(Brush color, string name)
            {
                dc.DrawEllipse(color, null, new Point(lxPos + 3, itemCy), 3, 3);
                var ft = new FormattedText(name, CultureInfo.CurrentUICulture, FlowDirection.LeftToRight, labelFace, 9.5, hintBrush, dpi);
                dc.DrawText(ft, new Point(lxPos + 9, itemCy - ft.Height / 2));
                lxPos += 9 + ft.Width + 12;
            }
        }

        protected override void OnMouseMove(System.Windows.Input.MouseEventArgs e)
        {
            var p = e.GetPosition(this);
            var hit = _hits.LastOrDefault(h => h.Box.Contains(p));
            if (!ReferenceEquals(hit.Car?.Tag, _hoverTag))
            {
                _hoverTag = hit.Car?.Tag;
                ToolTip = hit.Car == null
                    ? "点车选中表格里那一行"
                    : $"{(string.IsNullOrEmpty(hit.Car.Label) ? "车" : hit.Car.Label)}（列 {hit.Car.Bay}, 排 {hit.Car.Row}）{(hit.Car.HasCargo ? " · 有货" : "")}{(hit.Car.Fault ? " · 故障" : "")}";
            }
            base.OnMouseMove(e);
        }

        protected override void OnMouseLeftButtonDown(System.Windows.Input.MouseButtonEventArgs e)
        {
            var p = e.GetPosition(this);
            var hit = _hits.LastOrDefault(h => h.Box.Contains(p));
            if (hit.Car?.Tag != null)
            {
                CarClicked?.Invoke(hit.Car.Tag);
                e.Handled = true;
            }
            base.OnMouseLeftButtonDown(e);
        }

        private static Brush Frozen(Color color)
        {
            var brush = new SolidColorBrush(color);
            brush.Freeze();
            return brush;
        }

        private static Pen FrozenPen(Color color, double thickness)
        {
            var pen = new Pen(Frozen(color), thickness);
            pen.Freeze();
            return pen;
        }
    }

    /// <summary>百分数 → 宽度：值（0–100）× 参数（满格宽度）/ 100</summary>
    public sealed class PercentWidthConverter : System.Windows.Data.IValueConverter
    {
        public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
        {
            double full = double.TryParse(parameter as string, NumberStyles.Float, CultureInfo.InvariantCulture, out var w) ? w : 60;
            double percent = value is IConvertible c ? c.ToDouble(CultureInfo.InvariantCulture) : 0;
            return Math.Clamp(percent, 0, 100) * full / 100;
        }

        public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) => System.Windows.Data.Binding.DoNothing;
    }

    /// <summary>导航状态灯：Google 4 色 crisp 无光晕圆点（off 灰 / ok 绿 / run 蓝 / warn 黄 / bad 红）</summary>
    public static class NavLed
    {
        private static readonly Dictionary<string, Color> Colors = new()
        {
            ["off"] = Color.FromRgb(0x9A, 0xA0, 0xA6),
            ["ok"] = Color.FromRgb(0x1E, 0x8E, 0x3E),
            ["run"] = Color.FromRgb(0x1A, 0x73, 0xE8),
            ["warn"] = Color.FromRgb(0xF9, 0xAB, 0x00),
            ["bad"] = Color.FromRgb(0xD9, 0x30, 0x25)
        };

        public static readonly DependencyProperty StateProperty = DependencyProperty.RegisterAttached("State", typeof(string), typeof(NavLed),
            new PropertyMetadata("off", (led, e) => Set((Ellipse)led, (string)e.NewValue)));

        public static string GetState(DependencyObject led) => (string)led.GetValue(StateProperty);

        public static void SetState(DependencyObject led, string value) => led.SetValue(StateProperty, value);

        private static void Set(Ellipse led, string state)
        {
            var color = Colors.TryGetValue(state, out var c) ? c : Colors["off"];
            led.Fill = new SolidColorBrush(color);
            led.Effect = null;
        }
    }
}
