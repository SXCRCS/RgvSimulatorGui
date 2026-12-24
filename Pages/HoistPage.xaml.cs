using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using System.Text.Json.Nodes;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using Button = System.Windows.Controls.Button;

namespace Kean.Tools.RgvSimulatorGui.Pages
{
    /// <summary>
    /// 提升机页。项目里是标准提升机（OPC，PlcElevator）时只列出来看，设备跟项目走；否则是智世提升机（Modbus，协议 V2.3），可以手工起。
    /// </summary>
    public partial class HoistPage : DevicePage
    {
        private readonly ObservableCollection<HoistVm> _hoists = new();
        private readonly ObservableCollection<ElevatorVm> _elevators = new();
        private readonly List<double> _platform = new();   // 选中那台平台位置的走势

        internal HoistPage(PageServices services) : base(services, new NavItemVm("提升机", "未启动"))
        {
            InitializeComponent();
            HoistKpis.ItemsSource = Kpis;
            HoistGrid.ItemsSource = HoistPicker.ItemsSource = _hoists;
            ElevatorGrid.ItemsSource = _elevators;
            ElevatorGrid.SelectionChanged += (_, _) => UpdateOps();
            HoistGrid.SelectionChanged += (_, _) => UpdateOps();
            WirePicker(HoistPicker, HoistGrid);
            HoistShaftPanel.ShaftClicked += tag =>
            {
                if (tag is ElevatorVm ev)
                {
                    Select(ElevatorGrid, ev);
                }
                else if (tag is HoistVm h)
                {
                    Select(HoistGrid, h);
                }
            };
        }

        internal IReadOnlyList<ElevatorVm> Elevators => _elevators;

        internal IReadOnlyList<HoistVm> Hoists => _hoists;

        internal static int MaxLayersOf(ElevatorVm ev)
        {
            var docks = ev.Host.World?.Docks.Where(d => d.Hoist == ev.Device).Select(d => d.Tier).ToList();
            int dockMax = docks is { Count: > 0 } ? docks.Max() : 11;
            return Math.Max(dockMax, Math.Max(ev.Layer, ev.TargetLayer));
        }

        private HoistVm Selected => HoistGrid.SelectedItem as HoistVm;

        private ElevatorVm SelectedElevator => ElevatorGrid.SelectedItem as ElevatorVm;

        internal override bool HasDevices => _elevators.Count > 0 || _hoists.Count > 0;

        internal override string OpsTabTitle => "选中提升机操作";

        internal override void OnFleetChanged()
        {
            SyncRows(_hoists, Fleet.Of<ModbusDeviceHost<ZhishiHoist>>(), h => h.Host, r => new HoistVm(r.Host, Log) { Project = r.Label }, h => h.Device);
            SyncRows(_elevators, Fleet.Of<OpcByteHost<PlcElevator>>(), h => h.Host, r => new ElevatorVm(r.Label, r.Host, () => r.Station.SessionCount), e => e.Device);
            SelectFirst(HoistGrid);
            SelectFirst(ElevatorGrid);
            ApplyLifeCount();
            HoistStartBtn.IsEnabled = _hoists.Count == 0;
            HoistStopBtn.IsEnabled = _hoists.Count > 0;
            HoistEmptyHint.Visibility = VisibleIf(_hoists.Count == 0);
            bool standard = _elevators.Count > 0;
            bool showHoist = !standard || _hoists.Count > 0;
            ElevatorCard.Visibility = VisibleIf(standard);
            HoistButtons.Visibility = HoistCard.Visibility = VisibleIf(showHoist);
            if (!showHoist)
            {
                HoistParams.Visibility = Visibility.Collapsed;
            }
            ElevatorRow.Height = standard ? new GridLength(1, GridUnitType.Star) : new GridLength(0);
            HoistRow.Height = showHoist ? new GridLength(1, GridUnitType.Star) : new GridLength(0);
            ElevatorCard.Margin = standard && showHoist ? new Thickness(0, 0, 0, 8) : new Thickness(0);
            int total = _elevators.Count + _hoists.Count;
            Nav.Badge = total > 0 ? total.ToString() : "";
            HoistSubtitle.Text = standard
                ? "标准提升机 · OPC UA（随项目设备清单自动起停）"
                : "Modbus TCP 从站 · 协议 V2.3 · 设备号从 13001 起";
            UpdateOps();
        }

        private void UpdateOps()
        {
            bool standard = _elevators.Count > 0;
            ElevatorOpsRow.Visibility = VisibleIf(standard);
            ModbusHoistOpsRow.Visibility = VisibleIf(!standard);
            if (standard)
            {
                HoistOpsPanel.IsEnabled = SelectedElevator != null;
                HoistOpsTitle.Text = SelectedElevator is { } ev
                    ? $"提升机 {ev.Device} · {ev.StateText} · {ev.Layer}F → {ev.TargetLayer}F · 轿厢 {ev.CarText}"
                    : "选中提升机操作（先在上表选中一行）";
            }
            else
            {
                HoistOpsPanel.IsEnabled = Selected != null;
                HoistOpsTitle.Text = Selected is { } h
                    ? $"提升机 {h.Device} · {h.Layer}F · {h.SysStatusText}"
                    : "选中提升机操作（先在上表选中一行）";
            }
        }

        internal override void OnTick()
        {
            foreach (var hoist in _hoists)
            {
                hoist.Refresh();
            }
            foreach (var elevator in _elevators)
            {
                elevator.Refresh();
            }
            _platform.Add((Selected ?? _hoists.FirstOrDefault())?.PlatformPos ?? 0);
            if (_platform.Count > 80)
            {
                _platform.RemoveAt(0);
            }
            if (_elevators.Count > 0)
            {
                Nav.Status = $"{_elevators.Count} 台 · {_elevators.Count(h => h.IsConnected)} 已连 · {_elevators.Min(h => h.Device)}-{_elevators.Max(h => h.Device)}";
                Nav.Led = _elevators.Any(h => h.HasFault) ? "bad" : _elevators.Any(h => h.IsRunning) ? "run" : _elevators.Any(h => h.IsConnected) ? "ok" : "warn";
            }
            else if (_hoists.Count > 0)
            {
                int min = _hoists.Min(h => h.Port), max = _hoists.Max(h => h.Port);
                Nav.Status = $"{_hoists.Count} 台 · {_hoists.Count(h => h.IsConnected)} 已连 · {(min == max ? $"{min}" : $"{min}-{max}")}";
                Nav.Led = _hoists.Any(h => h.WarnType != 0) ? "bad" : _hoists.Any(h => h.IsConnected) ? "ok" : "warn";
            }
            else
            {
                Nav.Status = "未启动";
                Nav.Led = "off";
            }
        }

        internal override void Render()
        {
            if (_elevators.Count > 0)
            {
                int count = _elevators.Count, linked = _elevators.Count(h => h.IsConnected), running = _elevators.Count(h => h.IsRunning);
                int cars = _elevators.Count(h => h.HasCar), fault = _elevators.Count(h => h.HasFault);
                ShowKpis(_platform,
                    ("提升机", $"{count}", "台", ""),
                    ("已连接", $"{linked}", $"/ {count}", Tone(linked, "ok")),
                    ("运行中", $"{running}", "", Tone(running, "run")),
                    ("轿厢有车", $"{cars}", "", Tone(cars, "ok")),
                    ("故障", $"{fault}", "", Tone(fault, "bad")));
                HoistShaftInfo.Text = $"{count} 条井道";
                HoistShaftPanel.SetData(_elevators.Select(ev => new ShaftItem(
                    ev, ev.Device, ev.Layer, ev.TargetLayer, MaxLayersOf(ev),
                    ev.IsRunning, ev.HasFault, ev.HasCar, ev.HasCargo, ev.StateText, ReferenceEquals(ev, SelectedElevator))).ToList());
                return;
            }
            int n = _hoists.Count, connected = _hoists.Count(h => h.IsConnected), task = _hoists.Count(h => h.CurrentTaskCode != 0);
            int warn = _hoists.Count(h => h.WarnType != 0), stopped = _hoists.Count(h => h.SysStatus is 2 or 3);
            var shown = Selected ?? _hoists.FirstOrDefault();
            ShowKpis(_platform,
                ("提升机", $"{n}", "台", ""),
                ("已连接", $"{connected}", $"/ {n}", Tone(connected, "ok")),
                ("有任务", $"{task}", "", Tone(task, "run")),
                ("报警", $"{warn}", "", Tone(warn, "bad")),
                ("暂停 / 急停", $"{stopped}", "", Tone(stopped, "bad")),
                (shown == null ? "平台位置" : $"{shown.Device} 平台", shown == null ? "—" : $"{shown.PlatformPos}", "mm", ""));
            HoistShaftInfo.Text = n == 0 ? "" : $"{n} 条井道";
            HoistShaftPanel.SetData(_hoists.Select(h => new ShaftItem(
                h, h.Device, h.Layer, h.Layer, Math.Max(3, h.LayerCount),
                h.CurrentTaskCode != 0, h.HasFault, h.Vehicle == 2, h.Cargo == 2, h.SysStatusText, ReferenceEquals(h, Selected))).ToList());
            UpdateOps();
        }

        private void OnHoistShaftToggleChanged(object sender, RoutedEventArgs e)
        {
            if (HoistShaftCard != null)
            {
                HoistShaftCard.Visibility = VisibleIf(HoistShaftToggle.IsChecked == true);
            }
        }

        private void OnHoistParamsToggleChanged(object sender, RoutedEventArgs e)
        {
            if (HoistParams != null)
            {
                HoistParams.Visibility = VisibleIf(HoistParamsToggle.IsChecked == true);
            }
        }

        private void OnElevatorResetClick(object sender, RoutedEventArgs e)
        {
            if (SelectedElevator is { } elevator)
            {
                elevator.Host.Update(b => b.OnByteWrite(0, 4));
                Log($"提升机{elevator.Device} 已发送复位（头字节 4）");
            }
        }

        private void OnElevatorFaultClick(object sender, RoutedEventArgs e)
        {
            if (SelectedElevator is { } elevator)
            {
                string error = null;
                elevator.Host.Update(b => b.TrySetField("state", 150, out error));
                Log(error == null ? $"提升机{elevator.Device} 置故障 150" : $"提升机{elevator.Device} 置故障失败：{error}");
            }
        }

        private void OnElevatorClearCargoClick(object sender, RoutedEventArgs e)
        {
            if (SelectedElevator is { } elevator)
            {
                string error = null;
                elevator.Host.Update(b => b.TrySetField("cabinOccupied", 0, out error));
                Log(error == null ? $"提升机{elevator.Device} 已清除轿厢有物" : $"提升机{elevator.Device} 清除有物失败：{error}");
            }
        }

        // ===== 智世提升机（Modbus）=====

        private void OnHoistStartClick(object sender, RoutedEventArgs e) => Start();

        private void OnHoistStopClick(object sender, RoutedEventArgs e) => Stop();

        private void Start()
        {
            if (!Shell.TryGetBindAddress(out var ip))
            {
                return;
            }
            Stop();
            int count = ParseInt(HoistCountBox, 2, 1, 8);
            int firstPort = ParseInt(HoistPortBox, 502, 1, 65535);
            int layers = ParseInt(HoistLayerBox, 3, 1, 20);
            int startLayer = ParseInt(HoistStartLayerBox, 1, 1, layers);
            byte unit = (byte)ParseInt(HoistUnitBox, 1, 1, 247);
            var project = ManualProject("ZhishiHoist");
            var context = DeviceContext.For(project, Fleet.Clock, Log);
            for (int i = 0; i < count; i++)
            {
                Fleet.Start(ZhishiHoistFactory.Create(context, 13001 + i, new ModbusAddress(ip, firstPort + i, unit), layers, startLayer), project, manual: true);
            }
            if (project?.Docks.Count > 0)
            {
                Log($"提升机对接口（{project.Name} 的 docks）：{project.DescribeDocks()}");
            }
        }

        private void Stop()
        {
            if (_hoists.Count == 0)
            {
                return;
            }
            int count = _hoists.Count;
            Fleet.Stop(_hoists.Select(h => h.Host));
            Log($"已停止 {count} 台提升机，端口已释放");
        }

        private void OnHoistActionClick(object sender, RoutedEventArgs e)
        {
            var hoist = Selected;
            if (hoist == null)
            {
                Log("先在提升机表里选中一行");
                return;
            }
            switch ((sender as Button)?.Tag as string)
            {
                case "reset":
                    hoist.Host.SetCommand("sysRest", 1);
                    Log($"提升机{hoist.Device} 复位（模拟 WCS 写 sysRest=1：清报警并解除暂停）");
                    break;
                case "pause":
                    hoist.Host.SetCommand("sysStop", 1);
                    Log($"提升机{hoist.Device} 暂停");
                    break;
                case "resume":
                    hoist.Host.SetCommand("sysStop", 2);
                    Log($"提升机{hoist.Device} 启动信号");
                    break;
            }
        }

        private void OnHoistLifeChanged(object sender, RoutedEventArgs e)
        {
            if (_hoists.Count == 0)
            {
                return;   // 没在跑：启动时按开关的状态来
            }
            ApplyLifeCount();
            Log($"提升机生命计数：{(HoistLifeToggle.IsChecked == true ? "开" : "关（RCS 会在 lifeTimeout 之后判为离线）")}");
        }

        private void ApplyLifeCount()
        {
            bool on = HoistLifeToggle.IsChecked == true;
            foreach (var hoist in _hoists)
            {
                hoist.Host.Update(b => b.LifeCountEnabled = on);
            }
        }

        // ===== --scenario / --control =====

        internal override string ScenarioKey => "hoists";

        internal override Task ApplyScenarioAsync(JsonObject hoists)
        {
            HoistCountBox.Text = Text(hoists["count"], 2);
            HoistPortBox.Text = Text(hoists["port"], 502);
            HoistLayerBox.Text = Text(hoists["layers"], 3);
            HoistStartLayerBox.Text = Text(hoists["startLayer"], 1);
            Start();
            return Task.CompletedTask;
        }

        internal override IReadOnlyCollection<string> InjectPrefixes => new[] { "elevator" };

        /// <summary>标准提升机：args.device 指定哪台，args.code 故障码（缺省 150）；清故障由 RCS 复位（头先 0 后 4）</summary>
        internal override string Inject(string name, JsonObject args)
        {
            if (name != "elevator.fault")
            {
                return Unsupported(name);
            }
            int device = (int?)args?["device"] ?? 0;
            if (_elevators.FirstOrDefault(h => h.Device == device) is not { } elevator)
            {
                return $"没有提升机 {device}";
            }
            string error = null;
            elevator.Host.Update(b => b.TrySetField("state", (int?)args?["code"] ?? 150, out error));
            return error;
        }
    }
}
