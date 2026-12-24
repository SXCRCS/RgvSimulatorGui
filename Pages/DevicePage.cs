using System;
using System.Collections;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using System.Text.Json.Nodes;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;

namespace Kean.Tools.RgvSimulatorGui.Pages
{
    /// <summary>
    /// 设备页：顶部指标条、设备表、底部面板「选中车操作」里的内容。设备都从 <see cref="DeviceFleet"/> 取，页面自己不存。
    /// 新增一种设备的界面：继承它写一个页面，在 MainWindow 的页面清单里加一行。
    /// </summary>
    public abstract class DevicePage : AppPage
    {
        /// <summary>界面定时器 250 ms 一拍</summary>
        private protected const double TicksPerSecond = 4;

        public static readonly DependencyProperty OpsProperty = DependencyProperty.Register(nameof(Ops), typeof(UIElement), typeof(DevicePage),
            new PropertyMetadata(null, (page, e) => ((DevicePage)page).OnOpsChanged(e)));

        internal DevicePage(PageServices services, NavItemVm nav) : base(services, nav)
        {
        }

        /// <summary>底部面板「选中车操作」页签的内容；没有操作区的页面为 null。写在页面 XAML 里，由主窗口显示</summary>
        public UIElement Ops
        {
            get => (UIElement)GetValue(OpsProperty);
            set => SetValue(OpsProperty, value);
        }

        /// <summary>操作区显示在主窗口里，但仍归本页（按元素名绑定选中行靠这个）</summary>
        private void OnOpsChanged(DependencyPropertyChangedEventArgs e)
        {
            RemoveLogicalChild(e.OldValue);
            AddLogicalChild(e.NewValue);
        }

        protected override IEnumerator LogicalChildren
        {
            get
            {
                for (var children = base.LogicalChildren; children?.MoveNext() == true;)
                {
                    yield return children.Current;
                }
                if (Ops != null)
                {
                    yield return Ops;
                }
            }
        }

        /// <summary>指标条：第 1 格主色强调，最后 1 格带走势曲线</summary>
        private protected ObservableCollection<KpiVm> Kpis { get; } = new();

        private protected void ShowKpis(IReadOnlyList<double> trend, params (string Label, string Value, string Unit, string Tone)[] spec)
        {
            if (Kpis.Count != spec.Length)
            {
                Kpis.Clear();
                for (int i = 0; i < spec.Length; i++)
                {
                    Kpis.Add(new KpiVm { IsAccent = i == 0, IsSpark = i == spec.Length - 1 });
                }
            }
            for (int i = 0; i < spec.Length; i++)
            {
                (Kpis[i].Label, Kpis[i].Value, Kpis[i].Unit, Kpis[i].Tone) = spec[i];
                Kpis[i].Palette = i == 0 ? "blue" : "";
            }
            Kpis[^1].Plot(trend);
        }

        /// <summary>给指标条各格绑定点击动作（null = 不可点）</summary>
        private protected void BindKpiClicks(params (Action Action, string Tip)[] clicks)
        {
            for (int i = 0; i < Kpis.Count; i++)
            {
                if (i < clicks.Length && clicks[i].Action is { } act)
                {
                    Kpis[i].ClickCommand = new SimpleCommand(act);
                    Kpis[i].IsClickable = true;
                    Kpis[i].Tip = clicks[i].Tip;
                }
                else
                {
                    Kpis[i].ClickCommand = null;
                    Kpis[i].IsClickable = false;
                    Kpis[i].Tip = null;
                }
            }
        }

        /// <summary>高亮当前生效的 KPI 筛选格（-1 = 全不高亮）</summary>
        private protected void SetActiveKpi(int index)
        {
            for (int i = 0; i < Kpis.Count; i++)
            {
                Kpis[i].IsActiveFilter = i == index;
            }
        }

        /// <summary>数量大于 0 才着色</summary>
        private protected static string Tone(int count, string tone) => count > 0 ? tone : "";

        // ===== 表格 =====

        /// <summary>让表格行跟着在跑的宿主走：还在的行保留（选中、正在编辑的不丢），停了的去掉，新的按 orderOf（若提供）插入有序位置</summary>
        private protected static void SyncRows<TRow, THost>(ObservableCollection<TRow> rows, IEnumerable<Running<THost>> running,
            Func<TRow, THost> hostOf, Func<Running<THost>, TRow> create, Func<TRow, int> orderOf = null) where THost : class
        {
            var wanted = running.ToList();
            for (int i = rows.Count - 1; i >= 0; i--)
            {
                if (wanted.All(w => w.Host != hostOf(rows[i])))
                {
                    rows.RemoveAt(i);
                }
            }
            var present = rows.Select(hostOf).ToHashSet();
            foreach (var item in wanted.Where(w => !present.Contains(w.Host)))
            {
                var row = create(item);
                if (orderOf == null)
                {
                    rows.Add(row);
                    continue;
                }
                int key = orderOf(row);
                int idx = 0;
                while (idx < rows.Count && orderOf(rows[idx]) <= key)
                {
                    idx++;
                }
                rows.Insert(idx, row);
            }
        }

        private protected static void SelectFirst(DataGrid grid)
        {
            if (grid.SelectedIndex < 0 && grid.Items.Count > 0)
            {
                grid.SelectedIndex = 0;
            }
        }

        private protected static void Select(DataGrid grid, object row)
        {
            grid.SelectedItem = row;
            grid.ScrollIntoView(row);
        }

        /// <summary>标题栏的“选车 / 选设备”下拉：和表格选中行双向同步，选中即滚动定位</summary>
        private protected static void WirePicker(ComboBox picker, DataGrid grid)
        {
            picker.SelectionChanged += (_, _) =>
            {
                if (picker.SelectedItem != null)
                {
                    Select(grid, picker.SelectedItem);
                }
            };
            grid.SelectionChanged += (_, _) => picker.SelectedItem = grid.SelectedItem;
        }

        private protected static Visibility VisibleIf(bool condition) => condition ? Visibility.Visible : Visibility.Collapsed;

        // ===== 手工建设备 =====

        /// <summary>界面参数框手工建的设备归到哪个项目（第一个有这种设备的项目），用它的地图和交互层；没有为 null</summary>
        private protected SimProject ManualProject(string behavior) => Session.ProjectFor(behavior);

        /// <summary>手工建的设备：追踪文件名不带项目名</summary>
        private protected DeviceContext ManualContext(SimProject project) => new(project, Fleet.Clock, Log, null);

        // ===== 不点界面也能用（--scenario / --control）=====

        /// <summary>--scenario 的 sim 段里归本页管的键；null = 没有</summary>
        internal virtual string ScenarioKey => null;

        /// <summary>按用例填参数框再启动，和人手操作一致</summary>
        internal virtual Task ApplyScenarioAsync(JsonObject section) => Task.CompletedTask;

        /// <summary>控制口注入「前缀.动作」里归本页管的前缀</summary>
        internal virtual IReadOnlyCollection<string> InjectPrefixes => Array.Empty<string>();

        /// <summary>控制口注入；返回错误原因，null = 成功</summary>
        internal virtual string Inject(string name, JsonObject args) => Unsupported(name);

        private protected static string Unsupported(string name) => $"注入「{name}」不支持";

        /// <summary>用例里的值；没写用缺省</summary>
        private protected static string Text(JsonNode value, object fallback) => value?.ToString() ?? fallback.ToString();
    }
}
