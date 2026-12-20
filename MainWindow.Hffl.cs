using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Diagnostics;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using Kean.Tools.RgvSimulatorGui.Protocol;
using Button = System.Windows.Controls.Button;

namespace Kean.Tools.RgvSimulatorGui
{
    /// <summary>
    /// OPC 四向车页（OPC UA 订阅协议，世仓 DB552/DB553 报文）。
    /// 和 Modbus 四向车页互不相干：各自的车、各自的服务器；只共用界面定时器和日志。
    /// 车的行为在 Core（<see cref="ShicangRgv"/>），由 50 ms 全局时钟推进；界面只显示和手改。
    /// </summary>
    public partial class MainWindow
    {
        private readonly ObservableCollection<HfflCarVm> _hfflCars = new();
        private readonly List<OpcGroup> _opcGroups = new();   // 在跑的 OPC 服务器（世仓车 / 被动设备，每个项目 / 端口一台）

        /// <summary>一台 OPC 服务器（一个端口）和它上面的世仓车、被动设备；阶段 6 起按项目 / 端口可以有多台</summary>
        private sealed class OpcGroup
        {
            public SimProject Project;
            public string Label;
            public int Port;
            public string Endpoint;
            public int Sessions;
            public OpcUaFrameServer Server;
            public readonly List<OpcDeviceHost<ShicangRgv>> Cars = new();
            public readonly List<PassiveHost> Passives = new();
            public readonly List<OpcDeviceHost<Handshake>> Handshakes = new();
            public readonly List<OpcByteHost<PlcElevator>> Elevators = new();
            public readonly List<OpcDeviceHost<SingleShuttle>> SingleShuttles = new();
        }

        /// <summary>四向车 OPC 服务器的身份：应用 URI 不能和车命名空间同名（同名会把它顶到 ns=1），也不和输送线服务器重名</summary>
        private static readonly OpcServerIdentity HfflIdentity = new("RGV 模拟器-四向车 OPC", "urn:kean:sim:hffl:server",
            "RgvSimulatorGuiHfflRgv", "urn:kean:sim:hffl:rgv", "HfflRgv");

        private static ProtocolTable ShicangTable => ProtocolCatalog.Current.ShicangRgv;
        private int _hfflStepMs = 1000, _hfflWorkMs = 1500;
        private int _hfflManualId = 60000;                      // 手工命令的序列号（避开 RCS 常用的小号段）

        private HfflCarVm SelectedHfflCar => HfflGrid.SelectedItem as HfflCarVm;

        private void InitHffl()
        {
            HfflGrid.ItemsSource = _hfflCars;
            HfflCarPicker.ItemsSource = _hfflCars;
            WirePicker(HfflCarPicker, HfflGrid);
            HfflGrid.SelectionChanged += (_, __) =>
            {
                if (SelectedHfflCar is HfflCarVm car)
                {
                    HfflPositionBox.Text = car.Position;
                }
                RefreshStatus();
            };
        }

        /// <summary>一个界面周期：车由 Core 时钟推进，这里只刷新显示、同步心跳开关</summary>
        private void TickHffl()
        {
            if (_opcGroups.Count == 0)
            {
                return;
            }
            bool heartbeat = HfflHeartToggle.IsChecked == true;
            foreach (var vm in _hfflCars)
            {
                vm.Car.Heartbeat = heartbeat;
                vm.Refresh();
            }
        }

        private void RefreshHfflStatus()
        {
            HfflStartBtn.IsEnabled = true;
            HfflStopBtn.IsEnabled = _opcGroups.Count > 0;
            HfflOpsPanel.IsEnabled = SelectedHfflCar != null;
            HfflEmptyHint.Visibility = _hfflCars.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        }

        private void RefreshHfflNavStatus()
        {
            if (_opcGroups.Count == 0)
            {
                HfflNavStatus.Text = "未启动";
                return;
            }
            HfflNavStatus.Text = $"{_hfflCars.Count} 台 · {_hfflCars.Count(c => c.IsConnected)} 已订阅 · 会话 {_opcGroups.Sum(g => g.Server.SessionCount)}";
            HfflEndpointText.Text = "运行中 · " + string.Join("；", _opcGroups.Select(g =>
                $"{g.Label} {g.Endpoint} · ns={g.Server.NodeManager?.DeviceNamespaceIndex} · 会话 {g.Server.SessionCount}"));
            foreach (var group in _opcGroups)
            {
                int sessions = group.Server.SessionCount;
                if (sessions != group.Sessions)
                {
                    int before = group.Sessions;
                    group.Sessions = sessions;
                    Log(sessions switch
                    {
                        0 => $"OPC {group.Endpoint}：会话已全部断开（原有 {before} 个）",
                        var s when s > before => $"OPC {group.Endpoint}：有客户端连上（会话 {s}；RCS 每台车一个会话）",
                        _ => $"OPC {group.Endpoint}：有客户端断开，还剩 {sessions} 个会话"
                    });
                }
            }
        }

        private void RefreshHfflOpsTitle()
        {
            HfflOpsTitle.Text = SelectedHfflCar is HfflCarVm car
                ? $"车 {car.Device} · {car.Position} · {car.Server} · {car.StateText}"
                : "选中车操作（先在上表选中一行）";
        }

        // ===== 启停 =====

        private async void OnHfflStartClick(object sender, RoutedEventArgs e)
        {
            if (_opcGroups.Count > 0 &&
                !await ConfirmAsync("按参数重建", $"当前有 {_hfflCars.Count} 台 OPC 四向车在跑。启动会先全部停掉，再按参数重建，继续？", "重建"))
            {
                return;
            }
            await StartHfflAsync();
        }

        private void OnHfflStopClick(object sender, RoutedEventArgs e) => StopHffl();

        /// <summary>界面「启动」：停掉全部 OPC 服务器（世仓车），按参数建车、起一台</summary>
        private async Task StartHfflAsync()
        {
            StopHffl();
            // yzc 手工建的世仓车挂到有世仓车的项目（合肥）上用它的地图；--scenario 只加载重庆时没有项目，不挂地图（同阶段 5）
            var project = ManualProject("ShicangRgv");
            if (!TryBuildHfflCars(project, out var cars))
            {
                return;
            }
            int port = Math.Clamp(ParseInt(HfflPortBox.Text, 55101), 1, 65535);
            HfflStartBtn.IsEnabled = false;
            if (await StartOpcGroupAsync(project, ProjectLabel(project, true), port, cars, null) != null)
            {
                ApplyHfflDurations(force: true);
            }
        }

        /// <summary>
        /// 起一台 OPC 服务器（一个端口），挂上世仓车和被动设备，登记进项目的交互层。失败时把这些宿主释放掉，返回 null
        /// </summary>
        private async Task<OpcGroup> StartOpcGroupAsync(SimProject project, string label, int port,
            IReadOnlyList<OpcDeviceHost<ShicangRgv>> cars, IReadOnlyList<PassiveHost> passives, IReadOnlyList<OpcDeviceHost<Handshake>> handshakes = null,
            IReadOnlyList<OpcByteHost<PlcElevator>> elevators = null,
            IReadOnlyList<OpcDeviceHost<SingleShuttle>> shuttles = null)
        {
            passives ??= Array.Empty<PassiveHost>();
            handshakes ??= Array.Empty<OpcDeviceHost<Handshake>>();
            elevators ??= Array.Empty<OpcByteHost<PlcElevator>>();
            shuttles ??= Array.Empty<OpcDeviceHost<SingleShuttle>>();
            var endpoints = cars.Select(h => h.Endpoint)
                .Concat(passives.SelectMany(p => p.Endpoints))
                .Concat(handshakes.Select(h => h.Endpoint))
                .Concat(elevators.SelectMany(h => h.Endpoints))
                .Concat(shuttles.Select(s => s.Endpoint))
                .ToList();
            var server = await OpcUaFrameServer.StartAsync(HfflIdentity, port, endpoints, Log);
            if (server == null)
            {
                foreach (var host in cars)
                {
                    host.Dispose();
                }
                foreach (var passive in passives)
                {
                    passive.Dispose();
                }
                DetachHandshakes(handshakes);
                foreach (var host in elevators)
                {
                    host.Dispose();
                }
                DetachSingleShuttles(shuttles);
                RefreshStatus();
                return null;
            }
            var group = new OpcGroup { Project = project, Label = label, Port = port, Endpoint = $"opc.tcp://127.0.0.1:{port}", Server = server };
            group.Cars.AddRange(cars);
            group.Passives.AddRange(passives);
            _opcGroups.Add(group);
            foreach (var host in cars)
            {
                host.World = project?.World;
                host.Attach(server.NodeManager);
                project?.World?.Register(host);
                _hfflCars.Add(new HfflCarVm(host, Log) { Project = label });
            }
            AttachPassives(passives, server.NodeManager, project);
            group.Handshakes.AddRange(handshakes);
            AttachHandshakes(handshakes, server.NodeManager, project);
            group.Elevators.AddRange(elevators);
            foreach (var host in elevators)
            {
                host.Attach(server.NodeManager);
                project?.World?.Register(host);
                Log($"PlcElevator {host.Device} 已挂到 OPC 端口 {port}（{host.ReadNodeId}，{host.WriteEndpoints.Count} 个单字节写节点）");
            }
            group.SingleShuttles.AddRange(shuttles);
            AttachSingleShuttles(shuttles, server.NodeManager, project, label);
            int ns = server.NodeManager.DeviceNamespaceIndex;
            if (shuttles.Count > 0)
            {
                Log($"OPC {group.Endpoint}（{label}）：单工位穿梭车 {shuttles.Count} 台（{string.Join("、", shuttles.Select(s => $"{s.Device}({s.ReadTag}, X={s.Behavior.Position}mm)"))}），ns={ns}");
            }
            if (cars.Count > 0)
            {
                var first = cars[0];
                var last = cars[^1];
                Log($"OPC 四向车已启动（{label}）：{group.Endpoint}，{cars.Count} 台（{first.Device}-{last.Device}），命名空间索引 ns={ns}");
                Log($"RCS 的 appsettings.json 要把 Connections:OpcUa 里 {first.Server} … {last.Server} 都指到 {group.Endpoint}（右上角「复制 appsettings」可直接拷）");
                Log($"RCS 订阅：ns={ns};s={first.ReadNodeId}（{first.FrameLength} 字节）；下发写：ns={ns};s={first.WriteNodeId}（{first.Table.Command.FrameBytes} 字节，字段表 {first.Table.Name}）");
            }
            else if (elevators.Count > 0)
            {
                Log($"OPC 提升机已启动（{label}）：{group.Endpoint}，{elevators.Count} 台，命名空间索引 ns={ns}");
            }
            if (passives.Count > 0)
            {
                Log($"OPC {group.Endpoint}（{label}）：被动设备 {passives.Count} 组（{string.Join("、", passives.Select(p => p.Name))}）");
            }
            Log($"命名空间表：{server.NodeManager.DescribeNamespaces()}");
            if (ns != 3)
            {
                Log("注意：命名空间索引不是 3，RCS 取节点会报 BadNodeIdUnknown。点「停止」再「启动」一次通常能落到 3");
            }
            if (_hfflCars.Count > 0 && HfflGrid.SelectedIndex < 0)
            {
                HfflGrid.SelectedIndex = 0;
            }
            RefreshStatus();
            return group;
        }

        /// <summary>按界面参数建车（project 给地图；没有项目就不挂地图）；参数不对记日志返回 false</summary>
        private bool TryBuildHfflCars(SimProject project, out List<OpcDeviceHost<ShicangRgv>> cars)
        {
            cars = new List<OpcDeviceHost<ShicangRgv>>();
            int startId = Math.Clamp(ParseInt(HfflStartIdBox.Text, 1001), 1, 65535);
            int count = Math.Clamp(ParseInt(HfflCountBox.Text, 13), 1, 50);
            int firstIndex = Math.Clamp(ParseInt(HfflServerIndexBox.Text, 1), 0, 99999);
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

            var nodeIds = new HashSet<string>();
            for (int i = 0; i < count; i++)
            {
                var car = new ShicangRgv(startId + i, Log, project?.Map);
                car.SetPosition(positions[i].Tier, positions[i].Bay, positions[i].Row);
                var host = new OpcDeviceHost<ShicangRgv>(car.DeviceId, ShicangTable, car, $"{prefix}{firstIndex + i}", readTag, writeTag, SimClock.Shared, Log);
                if (!nodeIds.Add(host.ReadNodeId) || !nodeIds.Add(host.WriteNodeId))
                {
                    Log($"OPC 四向车：车{car.DeviceId} 的节点和前面的车重复（{host.Server}），检查连接名前缀/起始序号");
                    host.Dispose();
                    foreach (var built in cars)
                    {
                        built.Dispose();
                    }
                    cars.Clear();
                    return false;
                }
                cars.Add(host);
            }
            return true;
        }

        private void StopHffl()
        {
            bool wasRunning = _opcGroups.Count > 0;
            foreach (var group in _opcGroups)
            {
                foreach (var host in group.Cars)
                {
                    host.World?.Unregister(host.Device);
                    host.Dispose();
                }
                DetachPassives(group.Passives);
                DetachHandshakes(group.Handshakes);
                foreach (var host in group.Elevators)
                {
                    host.World?.Unregister(host.Device);
                    host.Dispose();
                }
                DetachSingleShuttles(group.SingleShuttles);
                try { group.Server.Stop(); } catch { }
            }
            _opcGroups.Clear();
            _hfflCars.Clear();
            HfflEndpointText.Text = "车辆状态";
            if (wasRunning)
            {
                Log("OPC 四向车服务器已停止");
            }
            RefreshStatus();
        }

        // ===== 命令 =====

        /// <summary>选中车面板「手工下命令」：拼一帧和 RCS 一样的 110 字节，写进写区节点并按收到命令处理</summary>
        private void OnHfflSendClick(object sender, RoutedEventArgs e)
        {
            var vm = SelectedHfflCar;
            if (vm == null || _opcGroups.Count == 0)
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
            int id = _hfflManualId = _hfflManualId >= 65535 ? 60000 : _hfflManualId + 1;
            var frame = vm.Host.Table.Command.Encode(HfflCommand.Build(id, type, id, car.Tier, car.Bay, car.Row, tier, bay, row));
            Log($"[OPC车{car.DeviceId}] 手工下发（等同 RCS 写 DB552）：");
            vm.Host.ManualCommand(frame);
            vm.Refresh();
            RefreshHfflOpsTitle();
        }

        private void OnHfflActionClick(object sender, RoutedEventArgs e) =>
            HfflAction(SelectedHfflCar, (sender as Button)?.Tag as string);

        /// <summary>选中车面板上的按钮（界面点、控制口注入都走这里）</summary>
        private void HfflAction(HfflCarVm vm, string tag)
        {
            if (vm == null || _opcGroups.Count == 0)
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
                    if (!TryParseByteList(HfflFrameBox.Text, out var bytes) || bytes.Length == 0)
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
            RefreshHfflOpsTitle();
        }

        private void OnHfflSetPositionClick(object sender, RoutedEventArgs e)
        {
            if (SelectedHfflCar is not HfflCarVm vm)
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
            int port = Math.Clamp(ParseInt(HfflPortBox.Text, 55101), 1, 65535);
            int count = Math.Clamp(ParseInt(HfflCountBox.Text, 13), 1, 50);
            int firstIndex = Math.Clamp(ParseInt(HfflServerIndexBox.Text, 1), 0, 99999);
            string prefix = HfflServerPrefixBox.Text ?? "";
            var text = new StringBuilder();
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

        private void OnHfflDurationCommit(object sender, RoutedEventArgs e) => ApplyHfflDurations(false);

        private void OnHfflDurationKeyDown(object sender, KeyEventArgs e)
        {
            if (e.Key == Key.Enter)
            {
                ApplyHfflDurations(false);
            }
        }

        private void ApplyHfflDurations(bool force)
        {
            int step = Math.Clamp(ParseInt(HfflStepBox.Text, 1000), 50, 60000);
            int work = Math.Clamp(ParseInt(HfflWorkBox.Text, 1500), 0, 60000);
            HfflStepBox.Text = step.ToString();
            HfflWorkBox.Text = work.ToString();
            if (step == _hfflStepMs && work == _hfflWorkMs && !force)
            {
                return;
            }
            _hfflStepMs = step;
            _hfflWorkMs = work;
            foreach (var host in _hfflCars.Select(v => v.Host))
            {
                host.Update(c =>
                {
                    c.StepMs = step;
                    c.WorkMs = work;
                });
            }
            if (_opcGroups.Count > 0 && !force)
            {
                Log($"OPC 四向车时长已生效：{step}ms/格，{work}ms/动作（换向、取放货、充电）");
            }
        }

        /// <summary>把 "0,1,2" 解析成字节；空串得到空数组</summary>
        private static bool TryParseByteList(string text, out byte[] bytes)
        {
            bytes = Array.Empty<byte>();
            var parts = (text ?? "").Split(new[] { ',', ' ', ';', '\t', '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries);
            var list = new List<byte>(parts.Length);
            foreach (var part in parts)
            {
                if (!byte.TryParse(part.Trim(), out var b))
                {
                    return false;
                }
                list.Add(b);
            }
            bytes = list.ToArray();
            return true;
        }
    }
}
