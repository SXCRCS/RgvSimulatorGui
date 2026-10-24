using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Globalization;
using System.Linq;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Effects;
using System.Windows.Shapes;

namespace Kean.Tools.RgvSimulatorGui
{
    /// <summary>页面顶部实时指标条的一格（数字格或曲线格）</summary>
    public sealed class KpiVm : INotifyPropertyChanged
    {
        private string _label = "", _value = "", _unit = "", _tone = "";
        private PointCollection _points = new(), _area = new();

        public event PropertyChangedEventHandler PropertyChanged;

        public string Label { get => _label; set => Set(ref _label, value, nameof(Label)); }
        public string Value { get => _value; set => Set(ref _value, value, nameof(Value)); }
        public string Unit { get => _unit; set => Set(ref _unit, value, nameof(Unit)); }

        /// <summary>数字颜色：""（默认）/ run（主色）/ ok（绿）/ bad（红）</summary>
        public string Tone { get => _tone; set => Set(ref _tone, value, nameof(Tone)); }

        /// <summary>第一格用主色渐变底强调</summary>
        public bool IsAccent { get; init; }

        /// <summary>曲线格：数字右边画最近一段的走势</summary>
        public bool IsSpark { get; init; }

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
    internal sealed record MapCar(object Tag, int Bay, int Row, bool Fault, bool Selected);

    /// <summary>
    /// 一层的货位小地图：深色屏，灰点是货位，发光小方块是车（红 = 故障，白框 = 选中）。
    /// 点车触发 <see cref="CarClicked"/>（参数是 <see cref="MapCar.Tag"/>）。
    /// </summary>
    public sealed class MiniMap : FrameworkElement
    {
        private static readonly Brush Screen = Frozen(Color.FromRgb(0x0D, 0x15, 0x26));
        private static readonly Brush CellDot = Frozen(Color.FromRgb(0x24, 0x33, 0x52));
        private static readonly Brush Car = Frozen(Color.FromRgb(0x22, 0xD3, 0xEE));
        private static readonly Brush CarGlow = Frozen(Color.FromArgb(0x40, 0x22, 0xD3, 0xEE));
        private static readonly Brush Bad = Frozen(Color.FromRgb(0xF4, 0x3F, 0x5E));
        private static readonly Brush BadGlow = Frozen(Color.FromArgb(0x48, 0xF4, 0x3F, 0x5E));
        private static readonly Brush Hint = Frozen(Color.FromRgb(0x61, 0x71, 0x9A));
        private static readonly Pen SelectedPen = FrozenPen(Colors.White, 1.5);

        private IReadOnlyList<(int Bay, int Row)> _cells = Array.Empty<(int, int)>();
        private IReadOnlyList<MapCar> _cars = Array.Empty<MapCar>();
        private string _key = "";
        private readonly List<(Rect Box, object Tag)> _hits = new();

        internal event Action<object> CarClicked;

        public MiniMap()
        {
            ClipToBounds = true;
            Cursor = System.Windows.Input.Cursors.Hand;
        }

        /// <summary>换数据；内容没变不重画</summary>
        internal void SetData(IReadOnlyList<(int Bay, int Row)> cells, IReadOnlyList<MapCar> cars)
        {
            string key = cells.Count + "|" + string.Join(";", cars.Select(c => $"{c.Bay},{c.Row},{c.Fault},{c.Selected}"));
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
            dc.DrawRoundedRectangle(Screen, null, bounds, 8, 8);
            _hits.Clear();
            var all = _cells.Concat(_cars.Select(c => (c.Bay, c.Row))).ToList();
            if (all.Count == 0)
            {
                var text = new FormattedText("没有车在跑", CultureInfo.CurrentUICulture, FlowDirection.LeftToRight,
                    new Typeface("Microsoft YaHei UI"), 12, Hint, VisualTreeHelper.GetDpi(this).PixelsPerDip);
                dc.DrawText(text, new Point((bounds.Width - text.Width) / 2, (bounds.Height - text.Height) / 2));
                return;
            }
            int minBay = all.Min(c => c.Bay), maxBay = all.Max(c => c.Bay);
            int minRow = all.Min(c => c.Row), maxRow = all.Max(c => c.Row);
            const double pad = 14;
            double cell = Math.Min((bounds.Width - 2 * pad) / (maxBay - minBay + 1), (bounds.Height - 2 * pad) / (maxRow - minRow + 1));
            cell = Math.Max(2, Math.Min(cell, 22));
            double ox = (bounds.Width - cell * (maxBay - minBay + 1)) / 2;
            double oy = (bounds.Height - cell * (maxRow - minRow + 1)) / 2;
            Point Center(int bay, int row) => new(ox + (bay - minBay + 0.5) * cell, oy + (row - minRow + 0.5) * cell);

            double dot = Math.Max(1.5, cell * 0.28);
            foreach (var (bay, row) in _cells)
            {
                var c = Center(bay, row);
                dc.DrawRectangle(CellDot, null, new Rect(c.X - dot / 2, c.Y - dot / 2, dot, dot));
            }
            double size = Math.Max(5, Math.Min(cell * 0.8, 12));
            foreach (var car in _cars.OrderBy(c => c.Selected))
            {
                var c = Center(car.Bay, car.Row);
                var box = new Rect(c.X - size / 2, c.Y - size / 2, size, size);
                var glow = box;
                glow.Inflate(size * 0.45, size * 0.45);
                dc.DrawRoundedRectangle(car.Fault ? BadGlow : CarGlow, null, glow, size * 0.6, size * 0.6);
                dc.DrawRoundedRectangle(car.Fault ? Bad : Car, null, box, 2.5, 2.5);
                if (car.Selected)
                {
                    var ring = box;
                    ring.Inflate(3, 3);
                    dc.DrawRoundedRectangle(null, SelectedPen, ring, 3.5, 3.5);
                }
                var hit = box;
                hit.Inflate(4, 4);
                _hits.Add((hit, car.Tag));
            }
        }

        protected override void OnMouseLeftButtonDown(System.Windows.Input.MouseButtonEventArgs e)
        {
            var p = e.GetPosition(this);
            var hit = _hits.LastOrDefault(h => h.Box.Contains(p));
            if (hit.Tag != null)
            {
                CarClicked?.Invoke(hit.Tag);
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

    /// <summary>深色导航上的状态灯：off 灰 / ok 绿 / run 青 / warn 黄 / bad 红，亮着的带光晕</summary>
    internal static class NavLed
    {
        private static readonly Dictionary<string, Color> Colors = new()
        {
            ["off"] = Color.FromRgb(0x3B, 0x4A, 0x66),
            ["ok"] = Color.FromRgb(0x10, 0xB9, 0x81),
            ["run"] = Color.FromRgb(0x22, 0xD3, 0xEE),
            ["warn"] = Color.FromRgb(0xF5, 0x9E, 0x0B),
            ["bad"] = Color.FromRgb(0xF4, 0x3F, 0x5E)
        };

        public static void Set(Ellipse led, string state)
        {
            if (led == null || Equals(led.Tag, state))
            {
                return;
            }
            led.Tag = state;
            var color = Colors.TryGetValue(state, out var c) ? c : Colors["off"];
            led.Fill = new SolidColorBrush(color);
            led.Effect = state == "off" ? null : new DropShadowEffect { Color = color, BlurRadius = 9, ShadowDepth = 0, Opacity = 0.95 };
        }
    }
}
