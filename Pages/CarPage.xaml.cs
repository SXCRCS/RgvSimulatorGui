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
    /// <summary>四向车 Modbus 页（智世 RGV，协议 V1.1）：每台车一个 Modbus 从站</summary>
    public partial class CarPage : DevicePage
    {
        private readonly ObservableCollection<CarVm> _cars = new();
        private readonly RateHistory _rate = new();
        private readonly FloorMap _map;
        private readonly bool _ready;
        private double _rateNow;
        private int _appliedStep = 1000, _appliedWorkDur = 1500;
        private int _busyHoldMs = 600;

        internal CarPage(PageServices services) : base(services, new NavItemVm("四向车 Modbus", "未启动"))
        {
            InitializeComponent();
            CarKpis.ItemsSource = Kpis;
            CarGrid.ItemsSource = CarPicker.ItemsSource = _cars;
            WirePicker(CarPicker, CarGrid);
            CarGrid.SelectionChanged += (_, _) => OnSelected();
            _map = new FloorMap(CarMiniMap, CarMapTitle, CarMapInfo, CarGrid);
            _ready = true;
        }

        internal IReadOnlyList<CarVm> Items => _cars;

        private CarVm Selected => CarGrid.SelectedItem as CarVm;

        internal override bool HasDevices => _cars.Count > 0;

        internal override void OnFleetChanged()
        {
            SyncRows(_cars, Fleet.Of<ModbusDeviceHost<ZhishiRgv>>(), c => c.Host, r => new CarVm(r.Host, Log) { Project = r.Label }, c => c.Device);
            Nav.Badge = _cars.Count > 0 ? _cars.Count.ToString() : "";
            SelectFirst(CarGrid);
            StopBtn.IsEnabled = _cars.Count > 0;
            CarEmptyHint.Visibility = VisibleIf(_cars.Count == 0);
            OnSelected();
        }

        /// <summary>project.json 的 start 作“初始码值”</summary>
        internal override void OnProjectsChanged()
        {
            if (ManualProject("ZhishiRgv")?.Start is { Count: > 0 } start)
            {
                LocationsBox.Text = string.Join(",", start.Values);
            }
        }

        private void OnSelected()
        {
            RemoveCarBtn.IsEnabled = OpsPanel.IsEnabled = Selected != null;
            if (Selected is { } car)
            {
                PositionBox.Text = car.Location.ToString();
            }
            RefreshOpsTitle();
        }

        internal override void OnTick()
        {
            foreach (var car in _cars)
            {
                car.Refresh();
            }
            _rateNow = _rate.Sample(_cars.Sum(c => (long)c.Writes), TicksPerSecond);
            Nav.Status = _cars.Count == 0 ? "未启动" : $"{_cars.Count} 台 · {_cars.Count(c => c.IsConnected)} 已连 · {PortsText}";
            Nav.Led = _cars.Count == 0 ? "off" : _cars.Any(c => c.HasFault) ? "bad" : _cars.Any(c => c.IsConnected) ? "ok" : "warn";
            RefreshOpsTitle();
        }

        private string PortsText
        {
            get
            {
                if (_cars.Count == 0)
                {
                    return "—";
                }
                int min = _cars.Min(c => c.Port), max = _cars.Max(c => c.Port);
                return min == max ? $"{min}" : $"{min}-{max}";
            }
        }

        internal override void Render()
        {
            int n = _cars.Count, connected = _cars.Count(c => c.IsConnected), work = _cars.Count(c => c.Work), fault = _cars.Count(c => c.HasFault);
            ShowKpis(_rate.Values,
                ("车辆", $"{n}", "台", ""),
                ("已连接", $"{connected}", $"/ {n}", Tone(connected, "ok")),
                ("work 中", $"{work}", "", Tone(work, "run")),
                ("告警", $"{fault}", "", Tone(fault, "bad")),
                ("端口", PortsText, "", ""),
                ("写入 / 秒", $"{_rateNow:0.#}", "", ""));
            _map.Show(_cars.Select(c => new FloorMap.Car(c, c.Host.World?.Map, c.CellCode, c.HasFault, c.Pallet, c.Device.ToString())), Selected);
        }

        private void OnCarParamsToggleChanged(object sender, RoutedEventArgs e)
        {
            if (CarParamsCard != null)
            {
                CarParamsCard.Visibility = VisibleIf(CarParamsToggle.IsChecked == true);
            }
        }

        private void OnCarDetailColsChanged(object sender, RoutedEventArgs e)
        {
            if (CarColProject == null)
            {
                return;
            }
            var vis = VisibleIf(CarDetailColsToggle.IsChecked == true);
            CarColProject.Visibility = CarColIp.Visibility = CarColLocation.Visibility = CarColMiddle.Visibility =
                CarColLift.Visibility = CarColTurn.Visibility = CarColChargeOn.Visibility = CarColChargeOk.Visibility =
                CarColWrites.Visibility = CarColLast.Visibility = vis;
        }

        private void OnCarMapToggleChanged(object sender, RoutedEventArgs e)
        {
            if (CarMapCard != null)
            {
                CarMapCard.Visibility = VisibleIf(CarMapToggle.IsChecked == true);
            }
        }

        private void RefreshOpsTitle() => OpsTitle.Text = Selected is { } car
            ? $"车 {car.Device} · 货位 {car.CellCode} · 码值 {car.Location} · {car.Ip}:{car.Port}"
            : "选中车操作（先在上表选中一行）";

        // ===== 启停 =====

        private async void OnStartClick(object sender, RoutedEventArgs e)
        {
            if (_cars.Count > 0 &&
                !await Shell.ConfirmAsync("按参数重建", $"当前有 {_cars.Count} 台车在跑。启动会先全部停掉，再按参数重建，继续？", "重建"))
            {
                return;
            }
            Start();
        }

        private void OnStopClick(object sender, RoutedEventArgs e) => Stop();

        private void Start()
        {
            if (!Shell.TryGetBindAddress(out var ip))
            {
                return;
            }
            Stop();
            int count = ParseInt(CountBox, 3, 1, 13);
            int firstPort = ParseInt(PortBox, 504, 1, 65535);
            var locations = EnsureLocations(ParseLocationList(LocationsBox.Text), count);
            for (int i = 0; i < count && i < locations.Count; i++)
            {
                Add(1001 + i, new ModbusAddress(ip, firstPort + i, Unit), locations[i]);
            }
        }

        private void Stop()
        {
            if (_cars.Count == 0)
            {
                return;
            }
            int count = _cars.Count;
            Fleet.Stop(_cars.Select(c => c.Host));
            Log($"已停止 {count} 台车，端口已释放");
        }

        private byte Unit => (byte)ParseInt(UnitBox, 1, 1, 247);

        /// <summary>按参数框起一台车；起不来写日志，已启动的车不受影响</summary>
        private bool Add(int device, ModbusAddress address, int location)
        {
            var project = ManualProject("ZhishiRgv");
            var options = new ZhishiRgvOptions(ParseInt(StepBox, 1000, 10, 60000), ParseInt(WorkDurBox, 1500, 0, 60000), _busyHoldMs);
            try
            {
                return Fleet.Start(ZhishiRgvFactory.Create(DeviceContext.For(project, Fleet.Clock, Log), device, address, options, location), project, manual: true);
            }
            catch (System.IO.InvalidDataException ex)
            {
                Log($"车{device} 拒绝启动：{ex.Message}");
                return false;
            }
        }

        /// <summary>单独加一台：车号取最大值 +1，端口按车号顺延，不动已在跑的车</summary>
        private void OnAddCarClick(object sender, RoutedEventArgs e)
        {
            if (!Shell.TryGetBindAddress(out var ip))
            {
                return;
            }
            int device = _cars.Count == 0 ? 1001 : _cars.Max(c => c.Device) + 1;
            // 端口跟车号走：以已在跑的最小车号为基准，保持“车号差 = 端口差”；没有车时才用起始端口
            var anchor = _cars.MinBy(c => c.Device);
            int port = anchor == null ? ParseInt(PortBox, 504, 1, 65535) : anchor.Port + (device - anchor.Device);
            if (_cars.Any(c => c.Port == port))
            {
                int taken = port;
                port = _cars.Max(c => c.Port) + 1;
                Log($"端口 {taken} 已被占用，车{device} 改用 {port}");
            }
            var locations = EnsureLocations(ParseLocationList(LocationsBox.Text), _cars.Count + 1);
            if (Add(device, new ModbusAddress(ip, port, Unit), locations[Math.Min(_cars.Count, locations.Count - 1)]))
            {
                Select(CarGrid, _cars.First(c => c.Device == device));
            }
        }

        /// <summary>停掉并移除选中那台，端口立即释放，其余车照旧</summary>
        private void OnRemoveCarClick(object sender, RoutedEventArgs e)
        {
            if (Selected is not { } car)
            {
                Log("先在车辆状态里选中一行");
                return;
            }
            int index = _cars.IndexOf(car);
            Fleet.Stop(new[] { car.Host });
            Log($"车{car.Device} 已移除，端口 {car.Port} 已释放");
            CarGrid.SelectedIndex = Math.Min(index, _cars.Count - 1);
        }

        // ===== 选中车操作 =====

        private void OnSetPositionClick(object sender, RoutedEventArgs e)
        {
            if (Selected is not { } car)
            {
                Log("先在车辆状态里选中一行");
                return;
            }
            if (!int.TryParse(PositionBox.Text.Trim(), out int value))
            {
                Log("位置码值要填数字");
                return;
            }
            if (car.Host.World?.Map?.TryLocate(value, 0, out _) != true)
            {
                Log($"码值 {value} 不在货位地图上（货位会显示为 ?），仍按要求写入");
            }
            car.Location = value;
        }

        private void OnPositionKeyDown(object sender, KeyEventArgs e)
        {
            if (e.Key == Key.Enter)
            {
                OnSetPositionClick(sender, e);
            }
        }

        private void OnCarActionClick(object sender, RoutedEventArgs e)
        {
            if (Selected is not { } car)
            {
                Log("先在车辆状态里选中一行");
                return;
            }
            Act(car, (sender as Button)?.Tag as string);
        }

        /// <summary>选中车面板上的按钮（界面点、控制口注入都走这里）</summary>
        private void Act(CarVm car, string tag)
        {
            switch (tag)
            {
                case "work1":
                    car.Work = true;
                    break;
                case "work0":
                    car.Work = false;
                    break;
                case "fault":
                    car.WarnType = 1;
                    car.WarnCode = 101;
                    break;
                case "clear":
                    car.WarnType = 0;
                    car.WarnCode = 0;
                    break;
                case "drop":
                    car.Slave.DropClients();
                    Log($"车{car.Device} 已断开全部连接（模拟 PLC 主动断开）");
                    break;
                case "mute":
                    car.Slave.Mute = true;
                    Log($"车{car.Device} 静默：收到请求不应答");
                    break;
                case "resume":
                    car.Slave.Mute = false;
                    Log($"车{car.Device} 恢复正常应答");
                    break;
                case "dropresp":
                    car.Slave.DropResponses = 1;
                    Log($"车{car.Device} 下一个请求不应答（模拟丢包）");
                    break;
                case "delayresp":
                    car.Slave.DelayNextResponse = 1000;
                    Log($"车{car.Device} 下一个响应延迟 1000ms");
                    break;
            }
        }

        /// <summary>每格 / work 时长：回车或离开输入框时才应用，避免边打字边生效、刷一串日志</summary>
        private void OnDurationCommit(object sender, RoutedEventArgs e) => ApplyDurations();

        private void OnDurationKeyDown(object sender, KeyEventArgs e)
        {
            if (e.Key == Key.Enter)
            {
                ApplyDurations();
            }
        }

        private void ApplyDurations()
        {
            int step = ParseInt(StepBox, 1000, 10, 60000);
            int workDuration = ParseInt(WorkDurBox, 1500, 0, 60000);
            StepBox.Text = step.ToString();
            WorkDurBox.Text = workDuration.ToString();
            if (_cars.Count == 0 || (step == _appliedStep && workDuration == _appliedWorkDur))
            {
                return;
            }
            foreach (var car in _cars)
            {
                car.Host.Update(c =>
                {
                    c.StepMs = step;
                    c.WorkMs = workDuration;
                });
            }
            _appliedStep = step;
            _appliedWorkDur = workDuration;
            Log($"时长已应用到 {_cars.Count} 台车：{step}ms/格，{workDuration}ms/work");
        }

        // ===== 初始码值 =====

        /// <summary>解析"初始码值"输入框：逗号/空格/分号/Tab 分隔，空则默认 8267</summary>
        private static List<ushort> ParseLocationList(string text)
        {
            var values = new List<ushort>();
            foreach (var part in (text ?? "").Split(new[] { ',', '，', ' ', ';', '\t', '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries))
            {
                if (ushort.TryParse(part.Trim(), out var value))
                {
                    values.Add(value);
                }
            }
            if (values.Count == 0)
            {
                values.Add(8267);
            }
            return values;
        }

        /// <summary>
        /// 码值列表不足 count 个时自动补齐：从最后一个码值往后 +1，跳过轨道上不存在的码；
        /// 补过就把新列表回写到输入框并记日志（车数改大、点"增加一台" 都走这里）。
        /// </summary>
        private List<ushort> EnsureLocations(List<ushort> values, int count)
        {
            var map = ManualProject("ZhishiRgv")?.Map;
            var added = new List<ushort>();
            while (values.Count < count)
            {
                int next = values[^1] + 1;
                while (next <= ushort.MaxValue && map?.TryLocate(next, 0, out _) == false)
                {
                    next++;
                }
                if (next > ushort.MaxValue)
                {
                    break;
                }
                values.Add((ushort)next);
                added.Add((ushort)next);
            }
            if (added.Count > 0)
            {
                LocationsBox.Text = string.Join(",", values);
                Log($"码值不够 {count} 个，已自动补：{string.Join("、", added)}");
            }
            return values;
        }

        /// <summary>车数改大时立刻把码值补齐（运行中不动，避免打乱在跑的车）</summary>
        private void OnCountChanged(object sender, TextChangedEventArgs e)
        {
            if (_ready && _cars.Count == 0)   // InitializeComponent 期间别的框还没建好
            {
                EnsureLocations(ParseLocationList(LocationsBox.Text), ParseInt(CountBox, 3, 1, 13));
            }
        }

        // ===== --scenario / --control =====

        internal override string ScenarioKey => "cars";

        internal override Task ApplyScenarioAsync(JsonObject cars)
        {
            PortBox.Text = Text(cars["port"], 504);
            UnitBox.Text = Text(cars["unit"], 1);
            LocationsBox.Text = Text(cars["locations"], "8267");
            CountBox.Text = Text(cars["count"], 1);
            StepBox.Text = Text(cars["stepMs"], 1000);
            WorkDurBox.Text = Text(cars["workMs"], 1500);
            // 可选：work=1 最短保持（缺省 600，验证“改”的规则时可以临时调回 300 和老模拟器逐帧比）
            _busyHoldMs = (int?)cars["busyHoldMs"] ?? 600;
            Start();
            return Task.CompletedTask;
        }

        internal override IReadOnlyCollection<string> InjectPrefixes => new[] { "car" };

        /// <summary>作用于表里选中的车（启动后默认选中第一台）</summary>
        internal override string Inject(string name, JsonObject args)
        {
            if ((Selected ?? _cars.FirstOrDefault()) is not { } car)
            {
                return "没有智世车";
            }
            bool on = (bool?)args?["on"] ?? true;
            switch (name)
            {
                case "car.emptyLift": car.EmptyLift = on; break;
                case "car.chargeNotConnected": car.ChargeNotConnected = on; break;
                case "car.split": car.Split = on; break;
                case "car.fault": Act(car, "fault"); break;
                case "car.clearFault": Act(car, "clear"); break;
                case "car.dropConnection": Act(car, "drop"); break;
                case "car.mute": Act(car, "mute"); break;
                case "car.resume": Act(car, "resume"); break;
                case "car.dropResponse": Act(car, "dropresp"); break;
                case "car.delayResponse": Act(car, "delayresp"); break;
                default: return Unsupported(name);
            }
            return null;
        }
    }
}
