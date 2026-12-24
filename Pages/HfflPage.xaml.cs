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
    /// 四向车 OPC 页（世仓 DB552 / DB553 报文，RCS 订阅）。和 Modbus 四向车页互不相干。
    /// 车的行为在 Core（<see cref="ShicangRgv"/>），由 50 ms 时钟推进；界面只显示和手改。
    /// </summary>
    public partial class HfflPage : DevicePage
    {
        private readonly ObservableCollection<HfflCarVm> _cars = new();
        private readonly RateHistory _rate = new();
        private readonly FloorMap _map;
        private double _rateNow;
        private int _manualId = 60000;          // 手工命令的序列号（避开 RCS 常用的小号段）
        private ShicangRgvOptions _applied = new();

        internal HfflPage(PageServices services) : base(services, new NavItemVm("四向车 OPC", "未启动", "OPC UA 订阅协议的四向车（世仓 DB552 / DB553 报文），和 Modbus 四向车互不影响"))
        {
            InitializeComponent();
            HfflKpis.ItemsSource = Kpis;
            HfflGrid.ItemsSource = HfflCarPicker.ItemsSource = _cars;
            WirePicker(HfflCarPicker, HfflGrid);
            HfflGrid.SelectionChanged += (_, _) => OnSelected();
            _map = new FloorMap(HfflMiniMap, HfflMapTitle, HfflMapInfo, HfflGrid);
        }

        internal IReadOnlyList<HfflCarVm> Items => _cars;

        private HfflCarVm Selected => HfflGrid.SelectedItem as HfflCarVm;

        /// <summary>带世仓车的服务器，加上本页单独起的</summary>
        private List<OpcStation> Stations => Fleet.Stations
            .Where(s => s.Identity == OpcServerIdentities.Vehicle || s.Hosts.OfType<OpcDeviceHost<ShicangRgv>>().Any()).ToList();

        internal override bool HasDevices => _cars.Count > 0;

        internal override void OnFleetChanged()
        {
            SyncRows(_cars, Fleet.Of<OpcDeviceHost<ShicangRgv>>(), c => c.Host, r => new HfflCarVm(r.Host, Log) { Project = r.Label }, c => c.Device);
            Nav.Badge = _cars.Count > 0 ? _cars.Count.ToString() : "";
            SelectFirst(HfflGrid);
            HfflStopBtn.IsEnabled = Fleet.Stations.Any(s => s.Identity == OpcServerIdentities.Vehicle);
            HfflEmptyHint.Visibility = VisibleIf(_cars.Count == 0);
            OnSelected();
        }

        private void OnSelected()
        {
            HfflOpsPanel.IsEnabled = Selected != null;
            if (Selected is { } car)
            {
                HfflPositionBox.Text = car.Position;
            }
            RefreshOpsTitle();
        }

        internal override void OnTick()
        {
            bool heartbeat = HfflHeartToggle.IsChecked == true;
            foreach (var vm in _cars)
            {
                vm.Car.Heartbeat = heartbeat;
                vm.Refresh();
            }
            _rateNow = _rate.Sample(_cars.Sum(c => (long)c.Writes), TicksPerSecond);
            var stations = Stations;
            Nav.Status = stations.Count == 0 ? "未启动"
                : $"{_cars.Count} 台 · {_cars.Count(c => c.IsConnected)} 已订阅 · 会话 {stations.Sum(s => s.SessionCount)}";
            Nav.Led = _cars.Count == 0 ? "off"
                : _cars.Any(c => c.HasFault) ? "bad"
                : _cars.Any(c => c.StateKind == "run") ? "run"
                : _cars.Any(c => c.IsConnected) ? "ok" : "warn";
            RefreshOpsTitle();
        }

        internal override void Render()
        {
            var stations = Stations;
            int n = _cars.Count, subscribed = _cars.Count(c => c.IsConnected), running = _cars.Count(c => c.StateKind == "run"), fault = _cars.Count(c => c.HasFault);
            int sessions = stations.Sum(s => s.SessionCount);
            HfflEndpointText.Text = stations.Count == 0 ? "世仓 DB552/DB553 · 未启动" : string.Join("；", stations.Select(s => s.Description));
            ShowKpis(_rate.Values,
                ("车辆", $"{n}", "台", ""),
                ("已订阅", $"{subscribed}", $"/ {n}", Tone(subscribed, "ok")),
                ("执行中", $"{running}", "", Tone(running, "run")),
                ("故障", $"{fault}", "", Tone(fault, "bad")),
                ("OPC 会话", $"{sessions}", "", Tone(sessions, "ok")),
                ("命令 / 秒", $"{_rateNow:0.#}", "", ""));
            _map.Show(_cars.Select(c => new FloorMap.Car(c, c.Host.World?.Map, c.Position, c.HasFault, c.Pallet, c.Device.ToString())), Selected);
        }

        private void OnHfflParamsToggleChanged(object sender, RoutedEventArgs e)
        {
            if (HfflParamsCard != null)
            {
                HfflParamsCard.Visibility = VisibleIf(HfflParamsToggle.IsChecked == true);
            }
        }

        private void OnHfflDetailColsChanged(object sender, RoutedEventArgs e)
        {
            if (HfflColCmdState == null)
            {
                return;
            }
            var vis = VisibleIf(HfflDetailColsToggle.IsChecked == true);
            HfflColCmdState.Visibility = HfflColBuffered.Visibility = HfflColTowardX.Visibility =
                HfflColCharging.Visibility = HfflColAuto.Visibility = HfflColWrites.Visibility =
                HfflColLast.Visibility = HfflColServer.Visibility = HfflColProject.Visibility = vis;
        }

        private void OnHfflMapToggleChanged(object sender, RoutedEventArgs e)
        {
            if (HfflMapCard != null)
            {
                HfflMapCard.Visibility = VisibleIf(HfflMapToggle.IsChecked == true);
            }
        }

        private void RefreshOpsTitle() => HfflOpsTitle.Text = Selected is { } car
            ? $"车 {car.Device} · {car.Position} · {car.Server} · {car.StateText}"
            : "选中车操作（先在上表选中一行）";

        // ===== 启停 =====

        private async void OnHfflStartClick(object sender, RoutedEventArgs e)
        {
            if (_cars.Count > 0 &&
                !await Shell.ConfirmAsync("按参数重建", $"当前有 {_cars.Count} 台 OPC 四向车在跑。启动会先全部停掉，再按参数重建，继续？", "重建"))
            {
                return;
            }
            await StartAsync();
        }

        private void OnHfflStopClick(object sender, RoutedEventArgs e) => Stop();

        private async Task StartAsync()
        {
            Stop();
            // yzc 手工建的世仓车挂到有世仓车的项目（合肥）上用它的地图；没有就不挂地图
            var project = ManualProject("ShicangRgv");
            if (!TryBuildCars(project, out var cars))
            {
                return;
            }
            HfflStartBtn.IsEnabled = false;
            try
            {
                await Fleet.StartAsync(OpcServerIdentities.Vehicle, project, manual: true, ParseInt(HfflPortBox, 55101, 1, 65535), cars);
            }
            finally
            {
                HfflStartBtn.IsEnabled = true;
            }
        }

        private void Stop()
        {
            if (Fleet.Stop(OpcServerIdentities.Vehicle) > 0)
            {
                Log("OPC 四向车服务器已停止");
            }
        }

        private ShicangRgvOptions Options => new(ParseInt(HfflStepBox, 1000, 50, 60000), ParseInt(HfflWorkBox, 1500, 0, 60000));

        /// <summary>按界面参数建车（没有项目就不挂地图）；参数不对记日志返回 false</summary>
        private bool TryBuildCars(SimProject project, out List<OpcDeviceHost<ShicangRgv>> cars)
        {
            cars = new List<OpcDeviceHost<ShicangRgv>>();
            int startId = ParseInt(HfflStartIdBox, 1001, 1, 65535);
            int count = ParseInt(HfflCountBox, 13, 1, 50);
            int firstIndex = ParseInt(HfflServerIndexBox, 1, 0, 99999);
            string prefix = HfflServerPrefixBox.Text ?? "";
            string readTag = (HfflReadTagBox.Text ?? "").Trim();
            string writeTag = (HfflWriteTagBox.Text ?? "").Trim();
            if (prefix.Trim().Length == 0 || readTag.Length == 0 || writeTag.Length == 0)
            {
                Log("OPC 四向车：连接名前缀、读标签、写标签都不能为空");
                return false;
            }
            if (readTag == writeTag)
            {
                Log("OPC 四向车：读标签和写标签不能相同（DB553 是反馈、DB552 是命令）");
                return false;
            }

            var positions = new List<(int Tier, int Bay, int Row)>();
            foreach (var part in (HfflPositionsBox.Text ?? "").Split(new[] { ',', '，', ';', ' ', '\t', '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries))
            {
                if (ShicangRgv.TryParseCell(part, out int tier, out int bay, out int row))
                {
                    positions.Add((tier, bay, row));
                }
                else
                {
                    Log($"OPC 四向车：初始位置「{part}」不是「层-列-排」格式，跳过");
                }
            }
            if (positions.Count == 0)
            {
                positions.Add((1, 1, 1));
            }
            var added = new List<string>();
            while (positions.Count < count)
            {
                // 不够就沿最后一个位置往后顺延一列（真实货位不一定存在，RCS 会在日志里提示"当前车位置不存在"）
                var (tier, bay, row) = positions[^1];
                positions.Add((tier, bay + 1, row));
                added.Add(ShicangRgv.CellText(tier, bay + 1, row));
            }
            if (added.Count > 0)
            {
                Log($"OPC 四向车：初始位置不够 {count} 个，按最后一个往后顺延补了：{string.Join("、", added)}（最好填 RCS 车表里的真实位置）");
            }

            var context = ManualContext(project);
            for (int i = 0; i < count; i++)
            {
                cars.Add(ShicangRgvFactory.Create(context, startId + i, new OpcAddress($"{prefix}{firstIndex + i}", readTag, writeTag), Options, positions[i]));
            }
            return true;
        }

        // ===== 命令 =====

        /// <summary>选中车面板「手工下命令」：拼一帧和 RCS 一样的 110 字节，写进写区节点并按收到命令处理</summary>
        private void OnHfflSendClick(object sender, RoutedEventArgs e)
        {
            if (Selected is not { } vm)
            {
                Log("先启动 OPC 四向车，并在表里选中一行");
                return;
            }
            int type = (HfflCmdTypeBox.SelectedItem as ComboBoxItem)?.Tag is string tag && int.TryParse(tag, out var t) ? t : 1;
            var car = vm.Car;
            int tier = car.Tier, bay = car.Bay, row = car.Row;
            if (type is 1 or 2 && !ShicangRgv.TryParseCell(HfflCmdTargetBox.Text, out tier, out bay, out row))
            {
                Log("手工命令：终点要填「层-列-排」，例如 01-10-13");
                return;
            }
            int id = _manualId = _manualId >= 65535 ? 60000 : _manualId + 1;
            var frame = vm.Host.Table.Command.Encode(HfflCommand.Build(id, type, id, car.Tier, car.Bay, car.Row, tier, bay, row));
            Log($"[OPC车{car.DeviceId}] 手工下发（等同 RCS 写 DB552）：");
            vm.Host.ManualCommand(frame);
            vm.Refresh();
            RefreshOpsTitle();
        }

        private void OnHfflActionClick(object sender, RoutedEventArgs e) => Act(Selected, (sender as Button)?.Tag as string);

        /// <summary>选中车面板上的按钮（界面点、控制口注入都走这里）</summary>
        private void Act(HfflCarVm vm, string tag)
        {
            if (vm == null)
            {
                Log("先启动 OPC 四向车，并在表里选中一行");
                return;
            }
            var car = vm.Car;
            var host = vm.Host;
            switch (tag)
            {
                case "checkfail":
                    host.Update(c => c.FailNextCheck = true);
                    Log($"OPC车{car.DeviceId}：下一条命令将校验失败（状态 5）");
                    break;
                case "execfail":
                    host.Update(c => c.FailNextExec = true);
                    Log($"OPC车{car.DeviceId}：下一条执行完的命令将报执行失败（状态 6）");
                    break;
                case "abort":
                    host.Update(c => c.Abort());
                    break;
                case "fault":
                    host.Update(c =>
                    {
                        c.Normal = false;
                        c.FaultCode1 |= 1;
                    });
                    Log($"OPC车{car.DeviceId} 置故障：工作状态位清 0（RCS 判为故障 30），故障码1 bit0 = 1（RCS 报警编号 1）");
                    break;
                case "clear":
                    host.Update(c =>
                    {
                        c.Normal = true;
                        c.FaultCode1 = 0;
                        c.FaultCode2 = 0;
                    });
                    Log($"OPC车{car.DeviceId} 清故障：工作状态位置 1，故障码清零");
                    break;
                case "showfeedback":
                    HfflFrameBox.Text = string.Join(",", host.Read(_ => host.BuildFrame()));
                    return;
                case "showcommand":
                    HfflFrameBox.Text = host.LastCommandFrame is { Length: > 0 } frame ? string.Join(",", frame) : "";
                    if (HfflFrameBox.Text.Length == 0)
                    {
                        Log($"OPC车{car.DeviceId} 还没收到过命令");
                    }
                    return;
                case "loadfeedback":
                    if (!TryParseBytes(HfflFrameBox.Text, out var bytes) || bytes.Length == 0)
                    {
                        Log("反馈帧要填逗号分隔的十进制字节（0-255），可以先点「看反馈帧」再改");
                        return;
                    }
                    var padded = new byte[host.FrameLength];
                    Array.Copy(bytes, padded, Math.Min(bytes.Length, padded.Length));
                    host.Update(c => c.LoadFeedback(host.Table.Feedback.Decode(padded)));
                    Log($"OPC车{car.DeviceId} 反馈帧（DB553）手工改成 {bytes.Length} 字节：命令 #{car.CommandId} 状态 {car.CommandState}，位置 {car.Position}，托盘 {(car.Pallet ? 1 : 0)}，自动 {(car.Auto ? 1 : 0)}，正常 {(car.Normal ? 1 : 0)}");
                    break;
            }
            vm.Refresh();
            RefreshOpsTitle();
        }

        private void OnHfflSetPositionClick(object sender, RoutedEventArgs e)
        {
            if (Selected is not { } vm)
            {
                Log("先在 OPC 四向车表里选中一行");
                return;
            }
            vm.Position = HfflPositionBox.Text;
        }

        private void OnHfflPositionKeyDown(object sender, KeyEventArgs e)
        {
            if (e.Key == Key.Enter)
            {
                OnHfflSetPositionClick(sender, e);
            }
        }

        /// <summary>按当前参数生成 appsettings 的 Connections:OpcUa 条目，复制到剪贴板</summary>
        private void OnHfflCopySettingsClick(object sender, RoutedEventArgs e)
        {
            int port = ParseInt(HfflPortBox, 55101, 1, 65535);
            int count = ParseInt(HfflCountBox, 13, 1, 50);
            int firstIndex = ParseInt(HfflServerIndexBox, 1, 0, 99999);
            string prefix = HfflServerPrefixBox.Text ?? "";
            var text = new System.Text.StringBuilder();
            for (int i = 0; i < count; i++)
            {
                text.Append($"      \"{prefix}{firstIndex + i}\": \"opc.tcp://127.0.0.1:{port}\"");
                text.AppendLine(i + 1 < count ? "," : "");
            }
            try
            {
                Clipboard.SetText(text.ToString());
                Log($"已复制 {count} 行 appsettings 配置（{prefix}{firstIndex} … {prefix}{firstIndex + count - 1} → opc.tcp://127.0.0.1:{port}），粘到 Connections:OpcUa 里替换原来的车连接");
            }
            catch (Exception ex)
            {
                Log($"复制失败：{ex.Message}");
            }
        }

        // ===== 时长 =====

        private void OnHfflDurationCommit(object sender, RoutedEventArgs e) => ApplyDurations();

        private void OnHfflDurationKeyDown(object sender, KeyEventArgs e)
        {
            if (e.Key == Key.Enter)
            {
                ApplyDurations();
            }
        }

        private void ApplyDurations()
        {
            var options = Options;
            HfflStepBox.Text = options.StepMs.ToString();
            HfflWorkBox.Text = options.WorkMs.ToString();
            if (options == _applied)
            {
                return;
            }
            _applied = options;
            foreach (var car in _cars)
            {
                car.Host.Update(c =>
                {
                    c.StepMs = options.StepMs;
                    c.WorkMs = options.WorkMs;
                });
            }
            if (_cars.Count > 0)
            {
                Log($"OPC 四向车时长已生效：{options.StepMs}ms/格，{options.WorkMs}ms/动作（换向、取放货、充电）");
            }
        }

        // ===== --scenario / --control =====

        internal override string ScenarioKey => "hffl";

        internal override Task ApplyScenarioAsync(JsonObject hffl)
        {
            HfflPortBox.Text = Text(hffl["port"], 55101);
            HfflStartIdBox.Text = Text(hffl["startId"], 1001);
            HfflCountBox.Text = Text(hffl["count"], 1);
            HfflServerPrefixBox.Text = Text(hffl["serverPrefix"], "S7 connection_");
            HfflServerIndexBox.Text = Text(hffl["serverIndex"], 1);
            HfflPositionsBox.Text = Text(hffl["positions"], "01-01-01");
            HfflStepBox.Text = Text(hffl["stepMs"], 1000);
            HfflWorkBox.Text = Text(hffl["workMs"], 1500);
            return StartAsync();
        }

        internal override IReadOnlyCollection<string> InjectPrefixes => new[] { "hffl" };

        /// <summary>作用于选中的车</summary>
        internal override string Inject(string name, JsonObject args)
        {
            if ((Selected ?? _cars.FirstOrDefault()) is not { } car)
            {
                return "没有世仓车";
            }
            bool on = (bool?)args?["on"] ?? true;
            switch (name)
            {
                case "hffl.emptyPick": car.EmptyPick = on; break;
                case "hffl.chargeNotConnected": car.ChargeNotConnected = on; break;
                case "hffl.strictStart": car.StrictStart = on; break;
                case "hffl.estop": car.EStop = on; break;
                case "hffl.failNextCheck": Act(car, "checkfail"); break;
                case "hffl.failNextExec": Act(car, "execfail"); break;
                case "hffl.abort": Act(car, "abort"); break;
                case "hffl.fault": Act(car, "fault"); break;
                case "hffl.clearFault": Act(car, "clear"); break;
                default: return Unsupported(name);
            }
            return null;
        }
    }
}
