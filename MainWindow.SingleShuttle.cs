using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Globalization;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using Kean.Tools.RgvSimulatorGui.Protocol;
using Button = System.Windows.Controls.Button;

namespace Kean.Tools.RgvSimulatorGui
{
    /// <summary>
    /// 单工位穿梭车页（OPC UA 16 字节，DB1 下行 / DB2 上行，标准四向车 11001 / 31001）。
    /// 支持两种运行方式：
    /// 1. 随项目配置（如 standard-plc）与输送线/提升机/扫码器共用同一台 PLC OPC UA 服务器（同端口同 S7 connection_1），取/放货自动联动输送线有货位；
    /// 2. 独立在「单工位穿梭车」页点击「启动」单独拉起 OPC UA 服务器自测 11001 / 31001。
    /// </summary>
    public partial class MainWindow
    {
        private readonly ObservableCollection<SingleShuttleVm> _singleShuttles = new();
        private readonly List<ShuttleOpcGroup> _shuttleGroups = new();   // 独立启动的单工位穿梭车 OPC 服务器

        private sealed class ShuttleOpcGroup
        {
            public SimProject Project;
            public string Label;
            public int Port;
            public string Endpoint;
            public int Sessions;
            public OpcUaFrameServer Server;
            public readonly List<OpcDeviceHost<SingleShuttle>> Shuttles = new();
        }

        private static readonly OpcServerIdentity ShuttleIdentity = new(
            "RGV 模拟器-单工位穿梭车 OPC",
            "urn:kean:sim:shuttle:server",
            "RgvSimulatorGuiSingleShuttle",
            "urn:kean:sim:shuttle:device",
            "SingleShuttle");

        private static ProtocolTable SingleShuttleTable => ProtocolCatalog.Current.SingleShuttle;

        private int _shuttleManualTaskNo = 1001;

        private SingleShuttleVm SelectedSingleShuttle => ShuttleGrid.SelectedItem as SingleShuttleVm;

        private void InitSingleShuttle()
        {
            ShuttleGrid.ItemsSource = _singleShuttles;
            ShuttlePicker.ItemsSource = _singleShuttles;
            WirePicker(ShuttlePicker, ShuttleGrid);
            ShuttleGrid.SelectionChanged += (_, __) =>
            {
                if (SelectedSingleShuttle is { } vm)
                {
                    ShuttlePositionBox.Text = vm.PositionText;
                    if (string.IsNullOrWhiteSpace(ShuttleCmdTargetBox.Text))
                    {
                        ShuttleCmdTargetBox.Text = vm.Device == 31001 ? "32004" : "12004";
                    }
                }
                RefreshStatus();
            };
        }

        private void TickSingleShuttle()
        {
            if (_singleShuttles.Count == 0)
            {
                return;
            }
            foreach (var vm in _singleShuttles)
            {
                vm.Refresh();
            }
        }

        private void RefreshSingleShuttleStatus()
        {
            ShuttleStartBtn.IsEnabled = true;
            ShuttleStopBtn.IsEnabled = _shuttleGroups.Count > 0;
            ShuttleOpsPanel.IsEnabled = SelectedSingleShuttle != null;
            ShuttleEmptyHint.Visibility = _singleShuttles.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        }

        private void RefreshSingleShuttleNavStatus()
        {
            if (_singleShuttles.Count == 0)
            {
                ShuttleNavStatus.Text = "未启动";
                ShuttleEndpointText.Text = "单工位穿梭车";
                return;
            }
            int subscribed = _singleShuttles.Count(s => s.IsConnected);
            int running = _singleShuttles.Count(s => s.StateKind == "run");
            ShuttleNavStatus.Text = $"{_singleShuttles.Count} 台 · {subscribed} 已订阅" + (running > 0 ? $" · {running} 执行中" : "");

            var endpoints = new List<string>();
            foreach (var g in _conveyorGroups.Where(g => g.SingleShuttles.Count > 0))
            {
                endpoints.Add($"{g.Label} {g.Endpoint}（共用输送线 PLC）· ns={g.Namespace} · 会话 {g.Server.SessionCount}");
            }
            foreach (var g in _opcGroups.Where(g => g.SingleShuttles.Count > 0))
            {
                endpoints.Add($"{g.Label} {g.Endpoint} · ns={g.Server.NodeManager?.DeviceNamespaceIndex} · 会话 {g.Server.SessionCount}");
            }
            foreach (var g in _shuttleGroups)
            {
                endpoints.Add($"{g.Label} {g.Endpoint} · ns={g.Server.NodeManager?.DeviceNamespaceIndex} · 会话 {g.Server.SessionCount}");
                int sessions = g.Server.SessionCount;
                if (sessions != g.Sessions)
                {
                    int before = g.Sessions;
                    g.Sessions = sessions;
                    Log(sessions switch
                    {
                        0 => $"单工位穿梭车 OPC {g.Endpoint}：会话已全部断开（原有 {before} 个）",
                        var s when s > before => $"单工位穿梭车 OPC {g.Endpoint}：有客户端连上（会话 {s}）",
                        _ => $"单工位穿梭车 OPC {g.Endpoint}：有客户端断开，还剩 {sessions} 个会话"
                    });
                }
            }
            ShuttleEndpointText.Text = endpoints.Count > 0 ? "运行中 · " + string.Join("；", endpoints) : "单工位穿梭车";
        }

        private void RefreshSingleShuttleOpsTitle()
        {
            ShuttleOpsTitle.Text = SelectedSingleShuttle is { } vm
                ? $"穿梭车 {vm.Device} · X={vm.PositionText} mm（站台 {vm.StationText}）· {vm.StateText} · {(vm.Fork1Loaded ? "叉1有货" : "叉1空")}"
                : "选中车操作（先在上表选中一行）";
        }

        // ===== 构造与挂载 =====

        private OpcDeviceHost<SingleShuttle> BuildSingleShuttleHost(SimProject project, ProjectDevice device)
        {
            var parameters = project.ParamsOf("SingleShuttle");
            var stations = SingleShuttle.ParseStations(parameters);
            var shuttle = new SingleShuttle(device.Id, Log, stations)
            {
                World = project.World,
                SpeedMmPerSec = Math.Clamp(ParamInt(parameters, "speedMmPerSec", 1500), 10, 50000),
                ForkMs = Math.Clamp(ParamInt(parameters, "forkMs", 1500), 0, 60000),
                AcceptHoldMs = Math.Clamp(ParamInt(parameters, "acceptHoldMs", 250), 0, 10000),
                ReportStepMm = Math.Clamp(ParamInt(parameters, "reportStepMm", 50), 1, 10000)
            };

            // 初始位置优先级：project.params.SingleShuttle.initialPositions[id] > device.Params.park > 默认 7000
            if (parameters?["initialPositions"] is System.Text.Json.Nodes.JsonObject initMap
                && initMap[device.Id.ToString(CultureInfo.InvariantCulture)] is System.Text.Json.Nodes.JsonValue iv
                && iv.TryGetValue(out long initPos)
                && initPos > 0)
            {
                shuttle.SetPosition((uint)initPos);
            }
            else if (int.TryParse(device.Params?["park"]?.ToString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out int park) && park > 0)
            {
                shuttle.TrySetStation(park);
            }

            var table = TableOf(device) ?? SingleShuttleTable;
            return new OpcDeviceHost<SingleShuttle>(
                device.Id, table, shuttle, device.Server,
                (string)device.Params["readTag"], (string)device.Params["writeTag"],
                SimClock.Shared, Log, project.Name, device.NodeTemplate);
        }

        private void AttachSingleShuttles(IEnumerable<OpcDeviceHost<SingleShuttle>> hosts, IOpcFramePort port, SimProject project, string label)
        {
            foreach (var host in hosts)
            {
                host.World = project?.World;
                host.Behavior.World = project?.World;
                host.Attach(port);
                project?.World?.Register(host);
                _singleShuttles.Add(new SingleShuttleVm(host, Log) { Project = label });
            }
            if (_singleShuttles.Count > 0 && ShuttleGrid.SelectedIndex < 0)
            {
                ShuttleGrid.SelectedIndex = 0;
            }
        }

        private void DetachSingleShuttles(IEnumerable<OpcDeviceHost<SingleShuttle>> hosts)
        {
            var set = new HashSet<OpcDeviceHost<SingleShuttle>>(hosts);
            for (int i = _singleShuttles.Count - 1; i >= 0; i--)
            {
                if (set.Contains(_singleShuttles[i].Host))
                {
                    _singleShuttles.RemoveAt(i);
                }
            }
            foreach (var host in set)
            {
                host.World?.Unregister(host.Device);
                host.Dispose();
            }
        }

        private IEnumerable<SingleShuttleVm> AllSingleShuttles() => _singleShuttles;

        // ===== 独立启停（界面「启动 / 停止」按钮） =====

        private async void OnShuttleStartClick(object sender, RoutedEventArgs e)
        {
            if (_shuttleGroups.Count > 0 &&
                !await ConfirmAsync("按参数重建", $"当前有 {_shuttleGroups.Sum(g => g.Shuttles.Count)} 台独立启动的单工位穿梭车在跑。启动会先停掉这些独立实例再重建，继续？", "重建"))
            {
                return;
            }
            await StartSingleShuttlesAsync();
        }

        private void OnShuttleStopClick(object sender, RoutedEventArgs e) => StopSingleShuttles();

        private async Task StartSingleShuttlesAsync()
        {
            StopSingleShuttles();
            int port = Math.Clamp(ParseInt(ShuttlePortBox.Text, 55101), 1, 65535);
            string serverName = (ShuttleServerBox.Text ?? "").Trim();
            if (serverName.Length == 0)
            {
                Log("单工位穿梭车：连接名不能为空（例如 S7 connection_1）");
                return;
            }
            int speed = Math.Clamp(ParseInt(ShuttleSpeedBox.Text, 1500), 10, 50000);
            int forkMs = Math.Clamp(ParseInt(ShuttleForkMsBox.Text, 1500), 0, 60000);
            int reportStep = Math.Clamp(ParseInt(ShuttleStepMmBox.Text, 50), 1, 10000);

            var project = ManualProject("SingleShuttle");
            // 预设标准四向车两台单工位穿梭车：11001（DB2.0 / DB1.0，1F 避让位 12010）与 31001（DB2.330 / DB1.330，3F 避让位 32006）
            var specs = new (int Id, string ReadTag, string WriteTag, int Park)[]
            {
                (11001, (Shuttle11001ReadBox.Text ?? "DB2.0,b,16").Trim(), (Shuttle11001WriteBox.Text ?? "DB1.0,b,16").Trim(), 12010),
                (31001, (Shuttle31001ReadBox.Text ?? "DB2.330,b,16").Trim(), (Shuttle31001WriteBox.Text ?? "DB1.330,b,16").Trim(), 32006)
            };

            var hosts = new List<OpcDeviceHost<SingleShuttle>>();
            foreach (var item in specs)
            {
                var shuttle = new SingleShuttle(item.Id, Log)
                {
                    World = project?.World,
                    SpeedMmPerSec = speed,
                    ForkMs = forkMs,
                    ReportStepMm = reportStep
                };
                shuttle.TrySetStation(item.Park);
                hosts.Add(new OpcDeviceHost<SingleShuttle>(
                    item.Id, SingleShuttleTable, shuttle, serverName, item.ReadTag, item.WriteTag, SimClock.Shared, Log));
            }

            ShuttleStartBtn.IsEnabled = false;
            var server = await OpcUaFrameServer.StartAsync(ShuttleIdentity, port, hosts.Select(h => h.Endpoint).ToList(), Log);
            if (server == null)
            {
                foreach (var h in hosts)
                {
                    h.Dispose();
                }
                RefreshStatus();
                return;
            }
            string label = ProjectLabel(project, manual: true);
            var group = new ShuttleOpcGroup
            {
                Project = project,
                Label = label,
                Port = port,
                Endpoint = $"opc.tcp://127.0.0.1:{port}",
                Server = server
            };
            group.Shuttles.AddRange(hosts);
            _shuttleGroups.Add(group);
            AttachSingleShuttles(hosts, server.NodeManager, project, label);
            int ns = server.NodeManager.DeviceNamespaceIndex;
            Log($"单工位穿梭车 OPC 已启动（{label}）：{group.Endpoint}，共 {hosts.Count} 台（{string.Join("、", hosts.Select(h => h.Device))}），ns={ns}");
            foreach (var h in hosts)
            {
                Log($"  穿梭车 {h.Device}：读 ns={ns};s={h.ReadNodeId}（16B），写 ns={ns};s={h.WriteNodeId}（16B），初始位置 {h.Behavior.Position} mm");
            }
            RefreshStatus();
        }

        private void StopSingleShuttles()
        {
            bool wasRunning = _shuttleGroups.Count > 0;
            foreach (var group in _shuttleGroups)
            {
                DetachSingleShuttles(group.Shuttles);
                try { group.Server.Stop(); } catch { }
            }
            _shuttleGroups.Clear();
            if (wasRunning)
            {
                Log("独立启动的单工位穿梭车 OPC 服务器已停止");
            }
            RefreshStatus();
        }

        // ===== 参数实时应用 =====

        private void OnShuttleParamCommit(object sender, RoutedEventArgs e) => ApplyShuttleParams();

        private void OnShuttleParamKeyDown(object sender, KeyEventArgs e)
        {
            if (e.Key == Key.Enter)
            {
                ApplyShuttleParams();
            }
        }

        private void ApplyShuttleParams()
        {
            if (_singleShuttles.Count == 0)
            {
                return;
            }
            int speed = Math.Clamp(ParseInt(ShuttleSpeedBox.Text, 1500), 10, 50000);
            int forkMs = Math.Clamp(ParseInt(ShuttleForkMsBox.Text, 1500), 0, 60000);
            int stepMm = Math.Clamp(ParseInt(ShuttleStepMmBox.Text, 50), 1, 10000);
            foreach (var vm in _singleShuttles)
            {
                vm.Host.Update(s =>
                {
                    s.SpeedMmPerSec = speed;
                    s.ForkMs = forkMs;
                    s.ReportStepMm = stepMm;
                });
            }
            Log($"单工位穿梭车参数已生效：车速 {speed} mm/s，叉动作 {forkMs} ms，上报步进 {stepMm} mm");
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
            if (SelectedSingleShuttle is not { } vm)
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
            RefreshSingleShuttleOpsTitle();
        }

        private void OnShuttleSendClick(object sender, RoutedEventArgs e)
        {
            if (SelectedSingleShuttle is not { } vm)
            {
                Log("先选中一台单工位穿梭车");
                return;
            }
            byte cmd = (ShuttleCmdTypeBox.SelectedItem as ComboBoxItem)?.Tag is string t && byte.TryParse(t, out var parsed) ? parsed : (byte)7;
            if (!uint.TryParse((ShuttleCmdTargetBox.Text ?? "").Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out uint target) || target == 0)
            {
                Log("手工命令：目标输送机号要填正整数（例如 1F: 12004/12006/12008/12010/12011/12020；3F: 32004/32006/32008/32010/32011/32013/32020）");
                return;
            }
            ushort taskNo = (ushort)_shuttleManualTaskNo++;
            if (_shuttleManualTaskNo > 30000)
            {
                _shuttleManualTaskNo = 1001;
            }
            var frame = SingleShuttle.BuildCommandFrame(vm.Host.Table, flag: 1, cmd: cmd, taskNo: taskNo, target: target, palletSize: 0, onlineStop: 1);
            vm.Host.ManualCommand(frame);
            Log($"穿梭车{vm.Device} 手工下发：{SingleShuttle.CommandTextOf(cmd)}，任务号 {taskNo}，目标站台 {target}");
        }

        private async void OnShuttleActionClick(object sender, RoutedEventArgs e)
        {
            if (SelectedSingleShuttle is not { } vm)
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
                        var parts = (ShuttleFrameBox.Text ?? "").Split(new[] { ',', ' ', ';', '\t' }, StringSplitOptions.RemoveEmptyEntries);
                        if (parts.Length < 10)
                        {
                            Log("写入反馈帧：至少要填 10～16 个十进制字节（逗号分隔）");
                            return;
                        }
                        var frame = new byte[Math.Max(16, parts.Length)];
                        for (int i = 0; i < parts.Length; i++)
                        {
                            if (!byte.TryParse(parts[i], out frame[i]))
                            {
                                Log($"写入反馈帧：第 {i + 1} 项「{parts[i]}」不是 0–255 字节");
                                return;
                            }
                        }
                        vm.Host.Update(s => s.LoadFeedbackFrame(vm.Host.Table, frame));
                        Log($"穿梭车{vm.Device} 已按原始字节更新 DB2 反馈帧");
                        break;
                    }
            }
            vm.Refresh();
            RefreshSingleShuttleOpsTitle();
        }
    }
}
