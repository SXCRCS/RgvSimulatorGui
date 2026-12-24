using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using System.Windows;
using System.Windows.Data;
using Wpf.Ui.Controls;

namespace Kean.Tools.RgvSimulatorGui.Pages
{
    /// <summary>全仓总览驾驶舱：一屏聚合活跃输送线、单工位穿梭车轨道、提升机竖井、电子库图、自动放货与联动规则</summary>
    public partial class OverviewPage : AppPage
    {
        private readonly ConveyorPage _conveyor;
        private readonly GalaxisPage _galaxis;
        private readonly ShuttlePage _shuttle;
        private readonly HoistPage _hoist;
        private readonly CarPage _car;
        private readonly HfflPage _hffl;
        private readonly ScannerPage _scanner;
        private readonly RulePage _rule;
        private readonly ObservableCollection<KpiVm> _kpis = new();
        private readonly ObservableCollection<ConveyorVm> _activeConveyors = new();
        private readonly List<double> _activeTrend = new();
        private readonly FloorMap _floorMap;
        private bool _kpiClicksBound;
        private string _lastRuleKey = "";
        private string _lastConvIds = "";
        private AppPage _vehicleTarget;

        internal OverviewPage(
            PageServices services,
            ConveyorPage conveyor,
            GalaxisPage galaxis,
            ShuttlePage shuttle,
            HoistPage hoist,
            CarPage car,
            HfflPage hffl,
            ScannerPage scanner,
            RulePage rule)
            : base(services, new NavItemVm("全仓总览", "驾驶舱", "一屏总览全仓运行态势", SymbolRegular.AppsList24))
        {
            _conveyor = conveyor;
            _galaxis = galaxis;
            _shuttle = shuttle;
            _hoist = hoist;
            _car = car;
            _hffl = hffl;
            _scanner = scanner;
            _rule = rule;
            _vehicleTarget = galaxis;

            InitializeComponent();
            OverviewKpis.ItemsSource = _kpis;
            ActiveConveyorGrid.ItemsSource = _activeConveyors;
            OverviewAutoFeedChips.ItemsSource = _conveyor.AutoFeeder.Rules;
            OverviewAutoFeedToggle.SetBinding(System.Windows.Controls.Primitives.ToggleButton.IsCheckedProperty,
                new Binding(nameof(AutoCargoFeeder.MasterEnabled)) { Source = _conveyor.AutoFeeder, Mode = BindingMode.TwoWay });

            // MiniMap 复用 FloorMap 计算逻辑（只读展示，点击跳到车辆页）
            _floorMap = new FloorMap(OverviewMiniMap, OverviewMapTitle, OverviewMapInfo, new System.Windows.Controls.DataGrid());
            OverviewMiniMap.CarClicked += _ => Shell.NavigateTo(_vehicleTarget);
            OverviewShuttleRail.ShuttleClicked += _ => Shell.NavigateTo(_shuttle);
            OverviewElevatorShaft.ShaftClicked += _ => Shell.NavigateTo(_hoist);
        }

        internal override void OnTick()
        {
            int activeCount = _conveyor.Items.Count(c => c.HasCargo || c.StateKind is "run" or "wait" or "fault")
                              + _galaxis.Items.Count(g => g.StateKind == "run")
                              + _shuttle.Items.Count(s => s.StateKind == "run")
                              + _hoist.Elevators.Count(e => e.IsRunning)
                              + _car.Items.Count(c => c.Work)
                              + _hffl.Items.Count(h => h.StateKind == "run");
            _activeTrend.Add(activeCount);
            if (_activeTrend.Count > 80)
            {
                _activeTrend.RemoveAt(0);
            }
        }

        internal override void Render()
        {
            // 1. 聚合 KPI
            int totalDevices = _conveyor.Items.Count + _galaxis.Items.Count + _shuttle.Items.Count
                               + _hoist.Elevators.Count + _hoist.Hoists.Count + _car.Items.Count
                               + _hffl.Items.Count + _scanner.Items.Count;
            int online = _galaxis.Items.Count(g => g.IsConnected) + _shuttle.Items.Count(s => s.IsConnected)
                         + _hoist.Elevators.Count(e => e.IsConnected) + _hoist.Hoists.Count(h => h.IsConnected)
                         + _car.Items.Count(c => c.IsConnected) + _hffl.Items.Count(h => h.IsConnected)
                         + _scanner.Items.Count(s => s.IsConnected)
                         + (Fleet.Of<ConveyorLine>().Any() && Fleet.Of<ConveyorLine>().Any(r => r.Station.SessionCount > 0) ? _conveyor.Items.Count : 0);
            int cargo = _conveyor.Items.Count(c => c.HasCargo) + _galaxis.Items.Count(g => g.Cargo)
                        + _shuttle.Items.Count(s => s.Fork1Loaded) + _hoist.Elevators.Count(e => e.HasCargo)
                        + _car.Items.Count(c => c.Pallet) + _hffl.Items.Count(h => h.Pallet);
            int running = _conveyor.Items.Count(c => c.State == 1) + _galaxis.Items.Count(g => g.StateKind == "run")
                          + _shuttle.Items.Count(s => s.StateKind == "run") + _hoist.Elevators.Count(e => e.IsRunning)
                          + _car.Items.Count(c => c.Work) + _hffl.Items.Count(h => h.StateKind == "run");
            int fault = _conveyor.Items.Count(c => c.HasFault) + _galaxis.Items.Count(g => g.HasFault || g.RcsLost)
                        + _shuttle.Items.Count(s => s.HasFault || s.OnlineStop) + _hoist.Elevators.Count(e => e.HasFault)
                        + _hoist.Hoists.Count(h => h.HasFault) + _car.Items.Count(c => c.HasFault)
                        + _hffl.Items.Count(h => h.HasFault);

            var engines = Session.Projects.Where(p => p.World != null).Select(p => p.World.Engine).ToList();
            var instances = engines.SelectMany(e => e.Instances).ToList();
            var alarms = engines.SelectMany(e => e.RecentAlarms).ToList();

            var specs = new[]
            {
                ("运行设备", $"{totalDevices}", "台", "", "blue", false),
                ("在线连接", $"{online}", $"/ {totalDevices}", online > 0 ? "ok" : "", "", false),
                ("在途有货", $"{cargo}", "处", cargo > 0 ? "ok" : "", "", false),
                ("执行中", $"{running}", "台", running > 0 ? "run" : "", "", false),
                ("异常 / 失联", $"{fault}", "项", fault > 0 ? "bad" : "", "", false),
                ("联动规则", $"{instances.Count}", "实例", instances.Count > 0 ? "run" : "", "", true)
            };
            if (_kpis.Count != specs.Length)
            {
                _kpis.Clear();
                foreach (var s in specs)
                {
                    _kpis.Add(new KpiVm { Palette = s.Item5, IsSpark = s.Item6 });
                }
            }
            for (int i = 0; i < specs.Length; i++)
            {
                (_kpis[i].Label, _kpis[i].Value, _kpis[i].Unit, _kpis[i].Tone, _kpis[i].Palette) = (specs[i].Item1, specs[i].Item2, specs[i].Item3, specs[i].Item4, specs[i].Item5);
            }
            _kpis[^1].Plot(_activeTrend);
            if (!_kpiClicksBound)
            {
                BindKpi(0, () => Shell.NavigateTo(_conveyor), "打开输送线总表");
                BindKpi(1, () => Shell.NavigateTo(_vehicleTarget), "查看车辆连接状态");
                BindKpi(2, () => Shell.NavigateTo(_conveyor), "查看输送线有货点位");
                BindKpi(3, () => Shell.NavigateTo(_shuttle.HasDevices ? _shuttle : _conveyor), "查看执行中设备");
                BindKpi(4, () => Shell.NavigateTo(fault > 0 && _hoist.Elevators.Any(e => e.HasFault) ? _hoist : _conveyor), "查看异常设备");
                BindKpi(5, () => Shell.NavigateTo(_rule), "查看联动规则详情");
                _kpiClicksBound = true;
            }

            // 2. 自动放货条
            var feeder = _conveyor.AutoFeeder;
            OverviewAutoFeedSummary.Text = feeder.SummaryText;
            OverviewAutoFeedChips.Visibility = feeder.Rules.Count > 0 ? Visibility.Visible : Visibility.Collapsed;

            // 3. 活跃输送线（刷新属性 + 仅成员变更时重填，避免闪烁）
            foreach (var c in _conveyor.Items)
            {
                c.Refresh();
            }
            var active = _conveyor.Items
                .Where(c => c.HasCargo || c.StateKind is "run" or "wait" or "fault" || c.IsAutoFeed)
                .OrderBy(c => c.SortPriority)
                .ThenBy(c => c.DeviceId)
                .ToList();
            string idsKey = string.Join(",", active.Select(c => c.DeviceId));
            if (idsKey != _lastConvIds)
            {
                _lastConvIds = idsKey;
                _activeConveyors.Clear();
                foreach (var c in active)
                {
                    _activeConveyors.Add(c);
                }
            }
            ActiveConvInfo.Text = $"{active.Count} / {_conveyor.Items.Count} 节";
            GoConveyorBtn.Content = $"全部 {_conveyor.Items.Count} 节 →";
            ActiveConvEmptyHint.Visibility = active.Count == 0 ? Visibility.Visible : Visibility.Collapsed;

            // 4. 穿梭车双轨视图
            foreach (var s in _shuttle.Items)
            {
                s.Refresh();
            }
            OverviewShuttleInfo.Text = $"{_shuttle.Items.Count} 台";
            OverviewShuttleRail.SetData(_shuttle.Items
                .OrderBy(s => s.Device)
                .Select(s => new RailShuttleItem(
                    s, s.Device, s.Shuttle.Position, s.Shuttle.CurrentStation, s.Shuttle.TargetStation,
                    s.StateKind == "run", s.HasFault, s.OnlineStop, s.Fork1Loaded, s.Shuttle.Fork1Middle,
                    s.Shuttle.StationPositions, false)).ToList());

            // 5. 提升机竖井视图
            if (_hoist.Elevators.Count > 0)
            {
                foreach (var ev in _hoist.Elevators)
                {
                    ev.Refresh();
                }
                OverviewHoistInfo.Text = $"{_hoist.Elevators.Count} 台";
                OverviewElevatorShaft.SetData(_hoist.Elevators
                    .OrderBy(ev => ev.Device)
                    .Select(ev => new ShaftItem(
                        ev, ev.Device, ev.Layer, ev.TargetLayer, HoistPage.MaxLayersOf(ev),
                        ev.IsRunning, ev.HasFault, ev.HasCar, ev.HasCargo, ev.StateText, false)).ToList());
            }
            else
            {
                foreach (var h in _hoist.Hoists)
                {
                    h.Refresh();
                }
                OverviewHoistInfo.Text = $"{_hoist.Hoists.Count} 台";
                OverviewElevatorShaft.SetData(_hoist.Hoists
                    .OrderBy(h => h.Device)
                    .Select(h => new ShaftItem(
                        h, h.Device, h.Layer, h.Layer, Math.Max(3, h.LayerCount),
                        h.CurrentTaskCode != 0, h.HasFault, h.Vehicle == 2, h.Cargo == 2, h.SysStatusText, false)).ToList());
            }

            // 6. 电子库图（优先穿梭板 > 世仓 OPC > 智世 Modbus）
            if (_galaxis.Items.Count > 0)
            {
                _vehicleTarget = _galaxis;
                _floorMap.Show(_galaxis.Items.Select(c => new FloorMap.Car(c, c.Host.World?.Map, c.CellCode, c.HasFault || c.RcsLost, c.Cargo, c.Device.ToString())), null);
            }
            else if (_hffl.Items.Count > 0)
            {
                _vehicleTarget = _hffl;
                _floorMap.Show(_hffl.Items.Select(c => new FloorMap.Car(c, c.Host.World?.Map, c.Position, c.HasFault, c.Pallet, c.Device.ToString())), null);
            }
            else if (_car.Items.Count > 0)
            {
                _vehicleTarget = _car;
                _floorMap.Show(_car.Items.Select(c => new FloorMap.Car(c, c.Host.World?.Map, c.CellCode, c.HasFault, c.Pallet, c.Device.ToString())), null);
            }
            else
            {
                _floorMap.Show(Array.Empty<FloorMap.Car>(), null);
            }

            // 7. 联动规则与最新告警
            string ruleKey = string.Join("|", instances.Select(i => $"{i.Id}:{i.Step}:{i.Waiting}")) + "#" + (alarms.LastOrDefault() ?? "");
            if (ruleKey != _lastRuleKey)
            {
                _lastRuleKey = ruleKey;
                OverviewRuleList.ItemsSource = instances.OrderBy(i => i.Id).Take(10).ToList();
                OverviewRuleEmpty.Visibility = instances.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
                OverviewRuleInfo.Text = $"{instances.Count} 运行 · {alarms.Count} 告警";
                OverviewAlarmStrip.Visibility = alarms.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
                OverviewAlarmText.Text = alarms.LastOrDefault() ?? "";
            }
        }

        private void BindKpi(int index, Action action, string tip)
        {
            _kpis[index].ClickCommand = new SimpleCommand(action);
            _kpis[index].IsClickable = true;
            _kpis[index].Tip = tip;
        }

        private void OnTriggerAutoFeedClick(object sender, RoutedEventArgs e) => _conveyor.AutoFeeder.TriggerNow();
        private void OnGoConveyorClick(object sender, RoutedEventArgs e) => Shell.NavigateTo(_conveyor);
        private void OnGoShuttleClick(object sender, RoutedEventArgs e) => Shell.NavigateTo(_shuttle);
        private void OnGoHoistClick(object sender, RoutedEventArgs e) => Shell.NavigateTo(_hoist);
        private void OnGoVehiclesClick(object sender, RoutedEventArgs e) => Shell.NavigateTo(_vehicleTarget);
        private void OnGoRuleClick(object sender, RoutedEventArgs e) => Shell.NavigateTo(_rule);
    }
}
