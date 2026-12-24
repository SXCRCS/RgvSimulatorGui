using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using System.Text.Json.Nodes;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Input;
using Button = System.Windows.Controls.Button;
using Kean.Tools.RgvSimulatorGui.Protocol;

namespace Kean.Tools.RgvSimulatorGui.Pages
{
    /// <summary>
    /// 穿梭板 TCP 页（GALAXIS 华德穿梭板，自定义 TCP）：车是客户端，连 RCS 的服务端，每 500 ms 推心跳。
    /// 没有真 RCS 时开“内置测试 RCS”在同一端口监听：自动回心跳，手工任务也经它走真实 TCP 发给车。
    /// </summary>
    public partial class GalaxisPage : DevicePage
    {
        private readonly ObservableCollection<GalaxisVm> _cars = new();
        private readonly ListCollectionView _view;
        private readonly Dictionary<int, int> _taskNo = new();   // 手工任务的任务序号（每台车 1–255 循环）
        private readonly RateHistory _rate = new();
        private readonly FloorMap _map;
        private double _rateNow;
        private TestRcsServer _testRcs;
        private string _stateFilter = "all";
        private bool _updatingFilterUi;
        private bool _kpiClicksBound;

        internal GalaxisPage(PageServices services) : base(services, new NavItemVm("穿梭板 TCP", "未启动", "GALAXIS（华德）穿梭板，自定义 TCP：车是客户端连 RCS，500 ms 推心跳"))
        {
            InitializeComponent();
            GalaxisKpis.ItemsSource = Kpis;
            _view = (ListCollectionView)CollectionViewSource.GetDefaultView(_cars);
            _view.Filter = item => item is GalaxisVm vm && vm.Matches((GalaxisSearchBox?.Text ?? "").Trim(), _stateFilter);
            GalaxisGrid.ItemsSource = _view;
            GalaxisCarPicker.ItemsSource = _cars;
            WirePicker(GalaxisCarPicker, GalaxisGrid);
            var tables = ProtocolCatalog.Current.TablesFor("GalaxisShuttle").Select(t => t.Name).ToList();
            GalaxisTableBox.ItemsSource = tables;
            GalaxisTableBox.SelectedItem = tables.FirstOrDefault(n => n == ProtocolCatalog.GalaxisShuttleName) ?? tables.FirstOrDefault();
            GalaxisErrorBox.ItemsSource = GalaxisShuttle.ErrorBits.Select(e => new ComboBoxItem { Content = e.Text, Tag = e.Name }).ToList();
            GalaxisErrorBox.SelectedIndex = 0;
            GalaxisGrid.SelectionChanged += (_, _) => OnSelected();
            _map = new FloorMap(GalaxisMiniMap, GalaxisMapTitle, GalaxisMapInfo, GalaxisGrid);
        }

        internal IReadOnlyList<GalaxisVm> Items => _cars;

        private GalaxisVm Selected => GalaxisGrid.SelectedItem as GalaxisVm;

        internal override bool HasDevices => _cars.Count > 0;

        internal override void OnFleetChanged()
        {
            bool wasEmpty = _cars.Count == 0;
            var running = Fleet.Of<TcpDeviceHost<GalaxisShuttle>>().ToList();
            SyncRows(_cars, running, c => c.Host, r => new GalaxisVm(r.Host, Log) { Project = r.Label }, c => c.Device);
            if (wasEmpty && running.FirstOrDefault() is { Manual: false } first)
            {
                ShowParameters(first.Host);
            }
            if (running.Any(r => !r.Manual))
            {
                GalaxisCountBox.Text = running.Count.ToString();
            }
            if (!wasEmpty && _cars.Count == 0)
            {
                StopTestRcs();   // 车全停了，对端也不用留着
            }
            Nav.Badge = _cars.Count > 0 ? _cars.Count.ToString() : "";
            SelectFirst(GalaxisGrid);
            GalaxisStopBtn.IsEnabled = _cars.Count > 0;
            GalaxisEmptyHint.Visibility = VisibleIf(_cars.Count == 0);
            OnSelected();
        }

        /// <summary>按项目配置建的车：参数框显示实际在用的值</summary>
        private void ShowParameters(TcpDeviceHost<GalaxisShuttle> host)
        {
            GalaxisHostBox.Text = host.Client.Host;
            GalaxisPortBox.Text = host.Client.Port.ToString();
            GalaxisStartIdBox.Text = host.Device.ToString();
            GalaxisStepBox.Text = host.Behavior.StepMs.ToString();
            GalaxisActionBox.Text = host.Behavior.ActionMs.ToString();
            GalaxisBeatBox.Text = host.HeartbeatMs.ToString();
            GalaxisLostBox.Text = host.LostTimeoutMs.ToString();
            GalaxisToleranceBox.Text = host.Behavior.RecoverToleranceMm.ToString();
        }

        private void OnSelected()
        {
            GalaxisOpsPanel.IsEnabled = Selected != null;
            if (Selected is { } car && !GalaxisPositionBox.IsKeyboardFocusWithin)
            {
                GalaxisPositionBox.Text = car.Position;
            }
            RefreshOpsTitle();
        }

        internal override void OnTick()
        {
            foreach (var car in _cars)
            {
                car.Refresh();
            }
            _rateNow = _rate.Sample(_cars.Sum(c => (long)c.Host.AcksReceived), TicksPerSecond);
            int connected = _cars.Count(c => c.IsConnected), lost = _cars.Count(c => c.RcsLost);
            Nav.Status = _cars.Count == 0 ? "未启动" : $"{_cars.Count} 台 · {connected} 已连" + (lost > 0 ? $" · {lost} 失联" : "");
            Nav.Led = _cars.Count == 0 ? "off"
                : _cars.Any(c => c.HasFault || c.RcsLost) ? "bad"
                : _cars.Any(c => c.StateKind == "run") ? "run"
                : _cars.All(c => c.IsConnected) ? "ok" : "warn";
            RefreshOpsTitle();
        }

        internal override void Render()
        {
            int n = _cars.Count, connected = _cars.Count(c => c.IsConnected), running = _cars.Count(c => c.StateKind == "run");
            int fault = _cars.Count(c => c.HasFault), lost = _cars.Count(c => c.RcsLost);
            GalaxisEndpointText.Text = n == 0 ? "GALAXIS 穿梭板 · 未启动"
                : $"RCS {_cars[0].Host.Client.Host}:{_cars[0].Host.Client.Port} · {_cars[0].Host.Table.Name}"
                  + (_testRcs != null ? $" · 测试 RCS {_testRcs.Devices.Count} 台" : "");
            ShowKpis(_rate.Values,
                ("穿梭板", $"{n}", "台", ""),
                ("已连接", $"{connected}", $"/ {n}", Tone(connected, "ok")),
                ("执行中", $"{running}", "", Tone(running, "run")),
                ("异常", $"{fault}", "", Tone(fault, "bad")),
                ("失联", $"{lost}", "", Tone(lost, "bad")),
                ("心跳回复 / 秒", $"{_rateNow:0.#}", "", ""));
            if (!_kpiClicksBound)
            {
                BindKpiClicks(
                    (() => SetStateFilter("all"), "显示全部穿梭板"),
                    (null, null),
                    (() => SetStateFilter("run"), "只看执行中的穿梭板"),
                    (() => SetStateFilter("fault"), "只看异常或失联穿梭板"),
                    (() => SetStateFilter("fault"), "只看异常或失联穿梭板"),
                    (null, null));
                _kpiClicksBound = true;
            }
            SetActiveKpi(_stateFilter switch
            {
                "run" => 2,
                "fault" => 3,
                _ => -1
            });
            _map.Show(_cars.Select(c => new FloorMap.Car(c, c.Host.World?.Map, c.CellCode, c.HasFault || c.RcsLost, c.Cargo, c.Device.ToString())), Selected);
        }

        private void SetStateFilter(string filter)
        {
            _stateFilter = filter;
            _updatingFilterUi = true;
            GalaxisFilterAll.IsChecked = filter == "all";
            GalaxisFilterRun.IsChecked = filter == "run";
            GalaxisFilterCargo.IsChecked = filter == "cargo";
            GalaxisFilterFault.IsChecked = filter == "fault";
            _updatingFilterUi = false;
            _view?.Refresh();
        }

        private void OnGalaxisStateFilterChecked(object sender, RoutedEventArgs e)
        {
            if (_updatingFilterUi || sender is not RadioButton { Tag: string tag })
            {
                return;
            }
            _stateFilter = tag;
            _view?.Refresh();
        }

        private void OnGalaxisFilterChanged(object sender, TextChangedEventArgs e) => _view?.Refresh();

        private void OnGalaxisParamsToggleChanged(object sender, RoutedEventArgs e)
        {
            if (GalaxisParamsCard != null)
            {
                GalaxisParamsCard.Visibility = VisibleIf(GalaxisParamsToggle.IsChecked == true);
            }
        }

        private void OnGalaxisDetailColsChanged(object sender, RoutedEventArgs e)
        {
            if (GalaxisColBarcode == null)
            {
                return;
            }
            var vis = VisibleIf(GalaxisDetailColsToggle.IsChecked == true);
            GalaxisColBarcode.Visibility = GalaxisColReported.Visibility = GalaxisColPallet.Visibility =
                GalaxisColAxis.Visibility = GalaxisColDir.Visibility = GalaxisColBeat.Visibility =
                GalaxisColLast.Visibility = GalaxisColProject.Visibility = vis;
        }

        private void OnGalaxisMapToggleChanged(object sender, RoutedEventArgs e)
        {
            if (GalaxisMapCard != null)
            {
                GalaxisMapCard.Visibility = VisibleIf(GalaxisMapToggle.IsChecked == true);
            }
        }

        private void RefreshOpsTitle() => GalaxisOpsTitle.Text = Selected is { } vm
            ? $"穿梭板 {vm.Device} · 坐标 {vm.Position} · {vm.LinkText} · {vm.StateText}"
            : "选中车操作（先在上表选中一行）";

        // ===== 启停 =====

        private async void OnGalaxisStartClick(object sender, RoutedEventArgs e)
        {
            if (_cars.Count > 0 &&
                !await Shell.ConfirmAsync("按参数重建", $"当前有 {_cars.Count} 台穿梭板在跑。启动会先全部停掉，再按参数重建，继续？", "重建"))
            {
                return;
            }
            Start();
        }

        private void OnGalaxisStopClick(object sender, RoutedEventArgs e) => Stop();

        private void Start()
        {
            string rcsHost = (GalaxisHostBox.Text ?? "").Trim();
            if (rcsHost.Length == 0)
            {
                Log("穿梭板：RCS 地址不能为空");
                return;
            }
            if (ProtocolCatalog.Current.Find(GalaxisTableBox.SelectedItem as string) is not { } table)
            {
                Log("穿梭板：没选字段表");
                return;
            }
            GalaxisShelfStock shelf = null;
            if (GalaxisShelfToggle.IsChecked == true)
            {
                if (rcsHost != "127.0.0.1" || table.Name != ProtocolCatalog.GalaxisShuttleName
                    || table.Command.FrameBytes != 25 || table.Feedback.FrameBytes != 51
                    || table.Command.Find("hasRack") == null || table.Feedback.Find("hasRack") == null)
                {
                    Log("普通货格演练只支持本机 127.0.0.1 的 galaxis-shuttle 工作簿字段表");
                    return;
                }
                shelf = new GalaxisShelfStock();
            }
            Stop();
            int port = ParseInt(GalaxisPortBox, 6100, 1, 65535);
            int startId = ParseInt(GalaxisStartIdBox, 1, 1, 999999);
            int count = ParseInt(GalaxisCountBox, 3, 1, 50);
            if (GalaxisTestRcsToggle.IsChecked == true)
            {
                StartTestRcs(port, table);
            }
            if (startId > 255)
            {
                Log($"穿梭板：RCS 车号从 {startId} 起，车上协议设备号从 1 开始分配（报文里只有 1 个字节）");
            }
            var positions = (GalaxisPositionsBox.Text ?? "").Split(new[] { ',', '，', ';', ' ' }, StringSplitOptions.RemoveEmptyEntries);
            var context = ManualContext(null);
            var options = Options;
            for (int i = 0; i < count; i++)
            {
                int device = startId + i;
                string position = i < positions.Length ? positions[i] : $"1-1-{i + 1}";
                Fleet.Start(Create(position), null, manual: true);

                TcpDeviceHost<GalaxisShuttle> Create(string at)
                {
                    try
                    {
                        return GalaxisShuttleFactory.Create(context, device, device <= 255 ? device : i + 1, (rcsHost, port), options, at, shelf, table);
                    }
                    catch (System.IO.InvalidDataException ex) when (at != "1-1-1")
                    {
                        Log($"穿梭板{device}：{ex.Message}，用 01-01-01");
                        return Create("1-1-1");
                    }
                }
            }
            if (shelf != null)
            {
                Log("普通货格演练已启用：同组共用空货格，低位停车勾选上方货物可放入模拟托盘；重建后清空");
            }
            Log($"穿梭板：建了 {count} 台（{startId}–{startId + count - 1}），连 RCS {rcsHost}:{port}，字段表 {table.Name}"
                + $"（下发 {table.Command.FrameBytes} 字节 / 心跳 {table.Feedback.FrameBytes} 字节）");
        }

        private void Stop()
        {
            if (_cars.Count > 0)
            {
                Fleet.Stop(_cars.Select(c => c.Host));
                Log("穿梭板：已全部停止");
            }
        }

        // ===== 内置测试 RCS =====

        private void StartTestRcs(int port, ProtocolTable table)
        {
            StopTestRcs();
            try
            {
                _testRcs = new TestRcsServer(port, table, Log) { AutoAck = GalaxisAutoAckToggle.IsChecked == true };
                _testRcs.Start();
            }
            catch (Exception ex)
            {
                Log($"内置测试 RCS 起不来（端口 {port}：{ex.Message}）。如果真 RCS 已经在这个端口监听，把“内置测试 RCS”关掉即可");
                _testRcs?.Dispose();
                _testRcs = null;
            }
        }

        private void StopTestRcs()
        {
            if (_testRcs == null)
            {
                return;
            }
            _testRcs.Dispose();
            _testRcs = null;
            Log("内置测试 RCS：已停止");
        }

        private void OnGalaxisTestRcsChanged(object sender, RoutedEventArgs e)
        {
            if (_cars.Count == 0)
            {
                return; // 没在跑：下次启动时生效
            }
            if (GalaxisTestRcsToggle.IsChecked == true)
            {
                StartTestRcs(_cars[0].Host.Client.Port, _cars[0].Host.Table);
            }
            else
            {
                StopTestRcs();
            }
        }

        private void OnGalaxisAutoAckChanged(object sender, RoutedEventArgs e)
        {
            if (_testRcs == null)
            {
                return;
            }
            _testRcs.AutoAck = GalaxisAutoAckToggle.IsChecked == true;
            Log($"内置测试 RCS：{(_testRcs.AutoAck ? "恢复自动回心跳" : "停止回心跳（车端应在超时后报失联）")}");
        }

        // ===== 参数 =====

        private GalaxisOptions Options => new(
            ParseInt(GalaxisStepBox, 1000, 10, 60000),
            ParseInt(GalaxisActionBox, 1500, 0, 60000),
            ParseInt(GalaxisBeatBox, 500, 100, 10000),
            ParseInt(GalaxisLostBox, 3000, 500, 600000),
            ParseInt(GalaxisToleranceBox, 100, 0, 60000));

        private void OnGalaxisDurationCommit(object sender, RoutedEventArgs e) => ApplyDurations();

        private void OnGalaxisDurationKeyDown(object sender, KeyEventArgs e)
        {
            if (e.Key == Key.Enter)
            {
                ApplyDurations();
            }
        }

        /// <summary>每格耗时、动作耗时、心跳周期、失联超时、自恢复容差：回车或离开输入框时应用</summary>
        private void ApplyDurations()
        {
            var options = Options;
            GalaxisStepBox.Text = options.StepMs.ToString();
            GalaxisActionBox.Text = options.ActionMs.ToString();
            foreach (var car in _cars)
            {
                (options with { MmPerCell = car.Car.MmPerCell }).Apply(car.Host);   // 格距不在界面上，保持车自己的
            }
        }

        // ===== 手工任务 =====

        private void OnGalaxisSendClick(object sender, RoutedEventArgs e)
        {
            if (Selected is not { } vm)
            {
                return;
            }
            int type = int.TryParse((GalaxisCmdTypeBox.SelectedItem as ComboBoxItem)?.Tag as string, out var t) ? t : 1;
            int node = int.TryParse((GalaxisCmdNodeBox.SelectedItem as ComboBoxItem)?.Tag as string, out var n) ? n : 0;
            var car = vm.Car;
            var (x, y, z) = vm.Host.Read(c => c.ActualCell);
            int ex = 0, ey = 0, ez = 0;
            string target = (GalaxisCmdTargetBox.Text ?? "").Trim();
            bool hasTarget = target.Length > 0;
            if (hasTarget)
            {
                var parts = target.Split(new[] { '-', ',', ' ' }, StringSplitOptions.RemoveEmptyEntries);
                if (parts.Length != 3
                    || !byte.TryParse(parts[0], out var tier)
                    || !byte.TryParse(parts[1], out var row)
                    || !byte.TryParse(parts[2], out var bay))
                {
                    Log("穿梭板：终点 / 坐标要填「层-排-列」，例如 01-05-01");
                    return;
                }
                (ex, ey, ez) = (row, bay, tier);
            }
            long distance = long.TryParse((GalaxisCmdDistanceBox.Text ?? "").Trim(), out var d) ? d : 0;
            var fields = new Fields { ["taskType"] = (long)type, ["hasRack"] = GalaxisCmdRackToggle.IsChecked == true ? 1L : 0L, ["taskEndNodeType"] = (long)node };
            switch (type)
            {
                case GalaxisShuttle.MoveXMinus or GalaxisShuttle.MoveXPlus or GalaxisShuttle.MoveYMinus or GalaxisShuttle.MoveYPlus:
                    if (!hasTarget)
                    {
                        Log("穿梭板：运动任务要填终点 层-排-列");
                        return;
                    }
                    if (distance <= 0)
                    {
                        distance = (Math.Abs(ex - x) + Math.Abs(ey - y)) * (long)car.MmPerCell;
                    }
                    Set(x, y, z, ex, ey, ez);
                    break;
                case GalaxisShuttle.SetCoordTask:
                case GalaxisShuttle.RecoverTask:
                    // 设置坐标 / 自恢复：起点 = 填的坐标（自恢复不填时全 0，车用出事那条任务的起点）
                    if (type == GalaxisShuttle.SetCoordTask && !hasTarget)
                    {
                        Log("穿梭板：设置坐标要填坐标 层-排-列（填在“终点”框里）");
                        return;
                    }
                    if (type == GalaxisShuttle.RecoverTask && distance <= 0)
                    {
                        Log("穿梭板：自恢复要填回退距离 mm");
                        return;
                    }
                    Set(ex, ey, ez, 0, 0, 0);
                    break;
                default:
                    distance = 0;
                    Set(0, 0, 0, 0, 0, 0);
                    break;
            }
            fields["distance"] = distance;
            int no = NextTaskNo(vm.Device, car.TaskNo);
            fields["taskNo"] = (long)no;
            if (_testRcs != null && _testRcs.SendTask(vm.Device, fields))
            {
                Log($"内置测试 RCS → 穿梭板{vm.Device}：任务 #{no} {GalaxisShuttle.TypeText(type)}");
            }
            else
            {
                if (_testRcs != null)
                {
                    Log($"内置测试 RCS 上还没认出穿梭板{vm.Device}（没连上或还没发心跳），改为直接注入");
                }
                vm.Host.InjectTask(fields);
                Log($"穿梭板{vm.Device} 手工任务 #{no} {GalaxisShuttle.TypeText(type)}（直接注入，不经 TCP）");
            }

            void Set(int sx, int sy, int sz, int tx, int ty, int tz)
            {
                fields["startX"] = (long)sx;
                fields["startY"] = (long)sy;
                fields["startZ"] = (long)sz;
                fields["endX"] = (long)tx;
                fields["endY"] = (long)ty;
                fields["endZ"] = (long)tz;
            }
        }

        /// <summary>任务序号 1–255 循环，和车当前的不一样</summary>
        private int NextTaskNo(int device, int current)
        {
            int next = _taskNo.TryGetValue(device, out int last) ? last % 255 + 1 : 1;
            if (next == current)
            {
                next = next % 255 + 1;
            }
            _taskNo[device] = next;
            return next;
        }

        // ===== 故障 / 通讯 / 报文 =====

        private void OnGalaxisActionClick(object sender, RoutedEventArgs e)
        {
            if (Selected is not { } vm || (sender as FrameworkElement)?.Tag is not string tag)
            {
                return;
            }
            var host = vm.Host;
            switch (tag)
            {
                case "failnext":
                    host.Update(c => c.FailNextTask = true);
                    Log($"穿梭板{vm.Device} 下一条任务回 3（任务异常）");
                    break;
                case "locate":
                    host.Update(c => c.LocateFaultNext = true);
                    Log($"穿梭板{vm.Device} 下一条运动任务走到 60% 定位异常，回 4 申请自恢复；之后用任务 20 自恢复");
                    break;
                case "abort":
                    host.Update(c => c.Abort());
                    break;
                case "seterror":
                    if (GalaxisErrorBox.SelectedItem is ComboBoxItem { Tag: string name })
                    {
                        host.Update(c => c.SetError(name, true));
                    }
                    break;
                case "clear":
                    host.Update(c => c.ClearErrors());
                    break;
                case "drop":
                    host.Client.Drop();
                    Log($"穿梭板{vm.Device} 主动断开连接（{host.Client.ReconnectMs / 1000.0:0.#} 秒后重连）");
                    break;
                case "crc":
                    host.Client.CorruptNext();
                    Log($"穿梭板{vm.Device} 下一帧心跳 CRC 写坏");
                    break;
                case "showfb":
                    GalaxisFrameBox.Text = vm.FeedbackHex;
                    break;
                case "showcmd":
                    GalaxisFrameBox.Text = vm.CommandHex;
                    break;
            }
            vm.Refresh();
        }

        private void OnGalaxisSetPositionClick(object sender, RoutedEventArgs e)
        {
            if (Selected is { } vm)
            {
                vm.Position = GalaxisPositionBox.Text;
            }
        }

        private void OnGalaxisPositionKeyDown(object sender, KeyEventArgs e)
        {
            if (e.Key == Key.Enter)
            {
                OnGalaxisSetPositionClick(sender, e);
            }
        }
    }
}
