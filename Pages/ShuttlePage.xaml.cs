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
using System.Globalization;

namespace Kean.Tools.RgvSimulatorGui.Pages
{
    /// <summary>
    /// 单工位穿梭车页（OPC UA 16 字节，DB1 下行 / DB2 上行，标准四向车 11001 / 31001）。两种运行方式：
    /// 1. 随项目配置和输送线、提升机、扫码器共用同一台 PLC（同一个 OPC 服务器），取放货自动联动输送线有货位；
    /// 2. 在本页点「启动」单独起一台 OPC 服务器自测。
    /// </summary>
    public partial class ShuttlePage : DevicePage
    {
        private readonly ObservableCollection<SingleShuttleVm> _shuttles = new();
        private readonly RateHistory _rate = new();
        private double _rateNow;
        private int _manualTaskNo = 1001;

        internal ShuttlePage(PageServices services) : base(services, new NavItemVm("单工位穿梭车", "未启动", "单工位穿梭车（单叉轨道车 RGV，16 字节 OPC UA：DB1 下行 / DB2 上行，11001 / 31001）"))
        {
            InitializeComponent();
            ShuttleKpis.ItemsSource = Kpis;
            ShuttleGrid.ItemsSource = ShuttlePicker.ItemsSource = _shuttles;
            WirePicker(ShuttlePicker, ShuttleGrid);
            ShuttleGrid.SelectionChanged += (_, _) => OnSelected();
            ShuttleRailPanel.ShuttleClicked += tag =>
            {
                if (tag is SingleShuttleVm vm)
                {
                    Select(ShuttleGrid, vm);
                }
            };
        }

        internal IReadOnlyList<SingleShuttleVm> Items => _shuttles;

        private SingleShuttleVm Selected => ShuttleGrid.SelectedItem as SingleShuttleVm;

        private IEnumerable<OpcStation> Stations => Fleet.Of<OpcDeviceHost<SingleShuttle>>().Select(r => r.Station).Distinct();

        /// <summary>本页单独起的那台</summary>
        private OpcStation Own => Fleet.Stations.FirstOrDefault(s => s.Identity == OpcServerIdentities.Shuttle);

        internal override bool HasDevices => _shuttles.Count > 0;

        internal override void OnFleetChanged()
        {
            SyncRows(_shuttles, Fleet.Of<OpcDeviceHost<SingleShuttle>>().OrderBy(r => r.Host.Device), s => s.Host, r => new SingleShuttleVm(r.Host, Log) { Project = r.Label }, s => s.Device);
            Nav.Badge = _shuttles.Count > 0 ? _shuttles.Count.ToString() : "";
            SelectFirst(ShuttleGrid);
            ShuttleStopBtn.IsEnabled = Own != null;
            ShuttleEmptyHint.Visibility = VisibleIf(_shuttles.Count == 0);
            OnSelected();
        }

        private void OnSelected()
        {
            ShuttleOpsPanel.IsEnabled = Selected != null;
            if (Selected is { } vm)
            {
                ShuttlePositionBox.Text = vm.PositionText;
                if (string.IsNullOrWhiteSpace(ShuttleCmdTargetBox.Text))
                {
                    ShuttleCmdTargetBox.Text = vm.Device == 31001 ? "32004" : "12004";
                }
            }
            RefreshOpsTitle();
        }

        internal override void OnTick()
        {
            foreach (var vm in _shuttles)
            {
                vm.Refresh();
            }
            _rateNow = _rate.Sample(_shuttles.Sum(s => (long)s.Writes), TicksPerSecond);
            int running = _shuttles.Count(s => s.StateKind == "run");
            Nav.Status = _shuttles.Count == 0 ? "未启动"
                : $"{_shuttles.Count} 台 · {_shuttles.Count(s => s.IsConnected)} 已订阅" + (running > 0 ? $" · {running} 执行中" : "");
            Nav.Led = _shuttles.Count == 0 ? "off"
                : _shuttles.Any(s => s.HasFault || s.OnlineStop) ? "bad"
                : running > 0 ? "run"
                : _shuttles.Any(s => s.IsConnected) ? "ok" : "warn";
            RefreshOpsTitle();
        }

        internal override void Render()
        {
            var stations = Stations.ToList();
            int n = _shuttles.Count, subscribed = _shuttles.Count(s => s.IsConnected), running = _shuttles.Count(s => s.StateKind == "run");
            int fault = _shuttles.Count(s => s.HasFault || s.OnlineStop), sessions = stations.Sum(s => s.SessionCount);
            ShuttleEndpointText.Text = stations.Count == 0 ? "OPC UA 16B · 未启动"
                : string.Join("；", stations.Select(s => s.Description + (s.Hosts.OfType<ConveyorLine>().Any() ? "（共用输送线 PLC）" : "")));
            ShowKpis(_rate.Values,
                ("穿梭车", $"{n}", "台", ""),
                ("已订阅", $"{subscribed}", $"/ {n}", Tone(subscribed, "ok")),
                ("执行中", $"{running}", "", Tone(running, "run")),
                ("故障 / 停车", $"{fault}", "", Tone(fault, "bad")),
                ("OPC 会话", $"{sessions}", "", Tone(sessions, "ok")),
                ("命令 / 秒", $"{_rateNow:0.#}", "", ""));
            ShuttleRailPanel.SetData(_shuttles.Select(s => new RailShuttleItem(
                s, s.Device, s.Shuttle.Position, s.Shuttle.CurrentStation, s.Shuttle.TargetStation,
                s.StateKind == "run", s.HasFault, s.OnlineStop, s.Fork1Loaded, s.Shuttle.Fork1Middle,
                s.Shuttle.StationPositions, ReferenceEquals(s, Selected))).ToList());
            ShuttleRailPanel.Height = Math.Clamp(_shuttles.Count * 58.0, 64, 174);
        }

        private void OnShuttleRailToggleChanged(object sender, RoutedEventArgs e)
        {
            if (ShuttleRailCard != null)
            {
                ShuttleRailCard.Visibility = VisibleIf(ShuttleRailToggle.IsChecked == true);
            }
        }

        private void OnShuttleParamsToggleChanged(object sender, RoutedEventArgs e)
        {
            if (ShuttleParamsCard != null)
            {
                ShuttleParamsCard.Visibility = VisibleIf(ShuttleParamsToggle.IsChecked == true);
            }
        }

        private void OnShuttleDetailColsChanged(object sender, RoutedEventArgs e)
        {
            if (ShuttleColProject == null)
            {
                return;
            }
            var vis = VisibleIf(ShuttleDetailColsToggle.IsChecked == true);
            ShuttleColProject.Visibility = ShuttleColTag.Visibility = ShuttleColFlag.Visibility =
                ShuttleColWrites.Visibility = ShuttleColLast.Visibility = vis;
        }

        private void RefreshOpsTitle() => ShuttleOpsTitle.Text = Selected is { } vm
            ? $"穿梭车 {vm.Device} · X={vm.PositionText} mm（站台 {vm.StationText}）· {vm.StateText} · {(vm.Fork1Loaded ? "叉1有货" : "叉1空")}"
            : "选中车操作（先在上表选中一行）";

        // ===== 单独启停 =====

        private async void OnShuttleStartClick(object sender, RoutedEventArgs e)
        {
            if (Own is { } own &&
                !await Shell.ConfirmAsync("按参数重建", $"当前有 {own.Hosts.Count} 台独立启动的单工位穿梭车在跑。启动会先停掉这些独立实例再重建，继续？", "重建"))
            {
                return;
            }
            await StartAsync();
        }

        private void OnShuttleStopClick(object sender, RoutedEventArgs e) => Stop();

        private async Task StartAsync()
        {
            Stop();
            string server = (ShuttleServerBox.Text ?? "").Trim();
            if (server.Length == 0)
            {
                Log("单工位穿梭车：连接名不能为空（例如 S7 connection_1）");
                return;
            }
            var project = ManualProject("SingleShuttle");
            var context = ManualContext(project);
            // 预设标准四向车两台：11001（1F 避让位 12010）与 31001（3F 避让位 32006）
            var hosts = new[]
            {
                Create(11001, Tag(Shuttle11001ReadBox, "DB2.0,b,16"), Tag(Shuttle11001WriteBox, "DB1.0,b,16"), 12010),
                Create(31001, Tag(Shuttle31001ReadBox, "DB2.330,b,16"), Tag(Shuttle31001WriteBox, "DB1.330,b,16"), 32006)
            };
            ShuttleStartBtn.IsEnabled = false;
            try
            {
                await Fleet.StartAsync(OpcServerIdentities.Shuttle, project, manual: true, ParseInt(ShuttlePortBox, 55101, 1, 65535), hosts);
            }
            finally
            {
                ShuttleStartBtn.IsEnabled = true;
            }

            OpcDeviceHost<SingleShuttle> Create(int device, string read, string write, int park) =>
                SingleShuttleFactory.Create(context, device, new OpcAddress(server, read, write), Options, park);

            static string Tag(TextBox box, string fallback) => string.IsNullOrWhiteSpace(box.Text) ? fallback : box.Text.Trim();
        }

        private void Stop()
        {
            if (Fleet.Stop(OpcServerIdentities.Shuttle) > 0)
            {
                Log("独立启动的单工位穿梭车 OPC 服务器已停止");
            }
        }

        // ===== 参数实时应用 =====

        private SingleShuttleOptions Options => new(
            ParseInt(ShuttleSpeedBox, 1500, 10, 50000), ParseInt(ShuttleForkMsBox, 1500, 0, 60000), ParseInt(ShuttleStepMmBox, 50, 1, 10000));

        private void OnShuttleParamCommit(object sender, RoutedEventArgs e) => ApplyParams();

        private void OnShuttleParamKeyDown(object sender, KeyEventArgs e)
        {
            if (e.Key == Key.Enter)
            {
                ApplyParams();
            }
        }

        private void ApplyParams()
        {
            if (_shuttles.Count == 0)
            {
                return;
            }
            var options = Options;
            foreach (var vm in _shuttles)
            {
                vm.Host.Update(s =>
                {
                    s.SpeedMmPerSec = options.SpeedMmPerSec;
                    s.ForkMs = options.ForkMs;
                    s.ReportStepMm = options.ReportStepMm;
                });
            }
            Log($"单工位穿梭车参数已生效：车速 {options.SpeedMmPerSec} mm/s，叉动作 {options.ForkMs} ms，上报步进 {options.ReportStepMm} mm");
        }

        // ===== 选中车操作面板 =====

        private void OnShuttlePositionKeyDown(object sender, KeyEventArgs e)
        {
            if (e.Key == Key.Enter)
            {
                OnShuttleSetPositionClick(sender, e);
            }
        }

        private void OnShuttleSetPositionClick(object sender, RoutedEventArgs e)
        {
            if (Selected is not { } vm)
            {
                return;
            }
            string text = (ShuttlePositionBox.Text ?? "").Trim();
            if (!uint.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out uint value))
            {
                Log($"穿梭车{vm.Device}：请输入数字（mm 坐标如 6000，或站台号如 12004）");
                return;
            }
            if (vm.Shuttle.StationPositions.ContainsKey((int)value))
            {
                vm.Host.Update(s => s.TrySetStation((int)value));
                Log($"穿梭车{vm.Device} 已定位到站台 {value}（X={vm.Shuttle.Position} mm）");
            }
            else
            {
                vm.Host.Update(s => s.SetPosition(value));
                Log($"穿梭车{vm.Device} 已设当前 X 坐标 = {value} mm");
            }
            ShuttlePositionBox.Text = vm.PositionText;
            vm.Refresh();
            RefreshOpsTitle();
        }

        private void OnShuttleSendClick(object sender, RoutedEventArgs e)
        {
            if (Selected is not { } vm)
            {
                Log("先选中一台单工位穿梭车");
                return;
            }
            byte cmd = (ShuttleCmdTypeBox.SelectedItem as ComboBoxItem)?.Tag is string t && byte.TryParse(t, out var parsed) ? parsed : (byte)7;
            if (!uint.TryParse((ShuttleCmdTargetBox.Text ?? "").Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out uint target) || target == 0)
            {
                Log("手工命令：目标输送机号要填正整数（例如 1F: 12004/12006/12008/12010/12011/12014；3F: 32004/32006/32008/32010/32011/32013/32015）");
                return;
            }
            ushort taskNo = (ushort)_manualTaskNo++;
            if (_manualTaskNo > 30000)
            {
                _manualTaskNo = 1001;
            }
            var frame = SingleShuttle.BuildCommandFrame(vm.Host.Table, flag: 1, cmd: cmd, taskNo: taskNo, target: target, palletSize: 0, onlineStop: 1);
            vm.Host.ManualCommand(frame);
            Log($"穿梭车{vm.Device} 手工下发：{SingleShuttle.CommandTextOf(cmd)}，任务号 {taskNo}，目标站台 {target}");
        }

        private async void OnShuttleActionClick(object sender, RoutedEventArgs e)
        {
            if (Selected is not { } vm)
            {
                Log("先选中一台单工位穿梭车");
                return;
            }
            string tag = (sender as Button)?.Tag as string;
            switch (tag)
            {
                case "ack":
                    {
                        var frame = SingleShuttle.BuildCommandFrame(vm.Host.Table, flag: 2, cmd: 0, taskNo: 0, target: 0, onlineStop: 1);
                        vm.Host.ManualCommand(frame);
                        break;
                    }
                case "reset":
                    {
                        // 按协议：WCS 发 4 之前先发 0
                        var f0 = SingleShuttle.BuildCommandFrame(vm.Host.Table, flag: 0, cmd: 0, taskNo: 0, target: 0, onlineStop: 1);
                        vm.Host.ManualCommand(f0);
                        await Task.Delay(200);
                        var f4 = SingleShuttle.BuildCommandFrame(vm.Host.Table, flag: 4, cmd: 0, taskNo: 0, target: 0, onlineStop: 1);
                        vm.Host.ManualCommand(f4);
                        break;
                    }
                case "fault":
                    vm.Host.Update(s => s.SetFault(30));
                    break;
                case "clear":
                    vm.Host.Update(s => s.ClearFault());
                    break;
                case "abort":
                    vm.Host.Update(s => s.AbortTask());
                    break;
                case "estop":
                    {
                        byte stopByte = vm.OnlineStop ? (byte)1 : (byte)0;
                        var frame = SingleShuttle.BuildCommandFrame(vm.Host.Table, flag: 0, cmd: 0, taskNo: 0, target: 0, onlineStop: stopByte);
                        vm.Host.ManualCommand(frame);
                        break;
                    }
                case "showfeedback":
                    {
                        var frame = vm.Host.Read(_ => vm.Host.BuildFrame());
                        ShuttleFrameBox.Text = string.Join(",", frame);
                        break;
                    }
                case "showcommand":
                    {
                        var frame = vm.Host.LastCommandFrame;
                        ShuttleFrameBox.Text = frame is { Length: > 0 } ? string.Join(",", frame) : "（尚未收到命令）";
                        break;
                    }
                case "loadfeedback":
                    {
                        if (!TryParseBytes(ShuttleFrameBox.Text, out var bytes) || bytes.Length < 10)
                        {
                            Log("写入反馈帧：要填 10～16 个 0–255 的十进制字节（逗号分隔）");
                            return;
                        }
                        var frame = new byte[Math.Max(16, bytes.Length)];
                        bytes.CopyTo(frame, 0);
                        vm.Host.Update(s => s.LoadFeedbackFrame(vm.Host.Table, frame));
                        Log($"穿梭车{vm.Device} 已按原始字节更新 DB2 反馈帧");
                        break;
                    }
            }
            vm.Refresh();
            RefreshOpsTitle();
        }
    }
}
