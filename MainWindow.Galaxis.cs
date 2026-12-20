using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using Kean.Tools.RgvSimulatorGui.Protocol;

namespace Kean.Tools.RgvSimulatorGui
{
    /// <summary>
    /// 穿梭板 TCP 页（GALAXIS 华德穿梭板，自定义 TCP）：车是客户端，连 RCS 的服务端，每 500 ms 推心跳。
    /// RCS 侧驱动还没有时，开“内置测试 RCS”在同一端口监听：自动回心跳，手工任务也经它走真实 TCP 发给车。
    /// </summary>
    public partial class MainWindow
    {
        private readonly ObservableCollection<GalaxisVm> _galaxisCars = new();
        private readonly List<TcpDeviceHost<GalaxisShuttle>> _galaxisHosts = new();
        private readonly Dictionary<int, int> _galaxisTaskNo = new();   // 手工任务的任务序号（每台车 1–255 循环）
        private TestRcsServer _testRcs;
        private ProtocolTable _galaxisTable;

        private GalaxisVm SelectedGalaxis => GalaxisGrid.SelectedItem as GalaxisVm;

        private void InitGalaxis()
        {
            GalaxisGrid.ItemsSource = _galaxisCars;
            GalaxisCarPicker.ItemsSource = _galaxisCars;
            WirePicker(GalaxisCarPicker, GalaxisGrid);
            var tables = ProtocolCatalog.Current?.TablesFor("GalaxisShuttle").Select(t => t.Name).ToList() ?? new List<string>();
            GalaxisTableBox.ItemsSource = tables;
            GalaxisTableBox.SelectedItem = tables.FirstOrDefault(n => n == ProtocolCatalog.GalaxisShuttleName) ?? tables.FirstOrDefault();
            GalaxisErrorBox.ItemsSource = GalaxisShuttle.ErrorBits.Select(e => new ComboBoxItem { Content = e.Text, Tag = e.Name }).ToList();
            GalaxisErrorBox.SelectedIndex = 0;
            GalaxisGrid.SelectionChanged += (_, __) =>
            {
                if (SelectedGalaxis is GalaxisVm vm)
                {
                    GalaxisPositionBox.Text = vm.Position;
                }
                RefreshGalaxisStatus();
            };
        }

        private void TickGalaxis()
        {
            foreach (var vm in _galaxisCars)
            {
                vm.Refresh();
            }
            RefreshGalaxisOpsTitle();
        }

        private void RefreshGalaxisStatus()
        {
            GalaxisStopBtn.IsEnabled = _galaxisHosts.Count > 0;
            GalaxisOpsPanel.IsEnabled = SelectedGalaxis != null;
            GalaxisEmptyHint.Visibility = _galaxisCars.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
            if (SelectedGalaxis is GalaxisVm vm && !GalaxisPositionBox.IsKeyboardFocusWithin)
            {
                GalaxisPositionBox.Text = vm.Position;
            }
            RefreshGalaxisOpsTitle();
        }

        private void RefreshGalaxisNavStatus()
        {
            if (_galaxisHosts.Count == 0)
            {
                GalaxisNavStatus.Text = "未启动";
                GalaxisEndpointText.Text = "车辆状态";
                return;
            }
            int connected = _galaxisCars.Count(c => c.IsConnected), lost = _galaxisCars.Count(c => c.RcsLost);
            GalaxisNavStatus.Text = $"{_galaxisCars.Count} 台 · {connected} 已连" + (lost > 0 ? $" · {lost} 失联" : "");
            var first = _galaxisHosts[0].Client;
            GalaxisEndpointText.Text = $"运行中 · 连 RCS {first.Host}:{first.Port} · 字段表 {_galaxisTable?.Name}"
                + (_testRcs != null ? $" · 内置测试 RCS 已认出 {_testRcs.Devices.Count} 台" : "");
        }

        private void RefreshGalaxisOpsTitle()
        {
            GalaxisOpsTitle.Text = SelectedGalaxis is GalaxisVm vm
                ? $"穿梭板 {vm.Device} · 坐标 {vm.Position} · {vm.LinkText} · {vm.StateText}"
                : "选中车操作（先在上表选中一行）";
        }

        // ===== 启停 =====

        private async void OnGalaxisStartClick(object sender, RoutedEventArgs e)
        {
            if (_galaxisHosts.Count > 0 &&
                !await ConfirmAsync("按参数重建", $"当前有 {_galaxisHosts.Count} 台穿梭板在跑。启动会先全部停掉，再按参数重建，继续？", "重建"))
            {
                return;
            }
            StartGalaxis();
        }

        private void OnGalaxisStopClick(object sender, RoutedEventArgs e) => StopGalaxis();

        private void StartGalaxis()
        {
            string rcsHost = (GalaxisHostBox.Text ?? "").Trim();
            GalaxisShelfStock shelf = null;
            if (GalaxisShelfToggle.IsChecked == true)
            {
                var selected = ProtocolCatalog.Current?.Find(GalaxisTableBox.SelectedItem as string);
                if (rcsHost != "127.0.0.1" || selected?.Name != ProtocolCatalog.GalaxisShuttleName
                    || selected.Command.FrameBytes != 25 || selected.Feedback.FrameBytes != 51
                    || selected.Command.Find("hasRack") == null || selected.Feedback.Find("hasRack") == null)
                {
                    Log("普通货格演练只支持本机 127.0.0.1 的 galaxis-shuttle 工作簿字段表");
                    return;
                }
                shelf = new GalaxisShelfStock();
            }
            StopGalaxis();
            int port = Math.Clamp(ParseInt(GalaxisPortBox.Text, 6100), 1, 65535);
            int startId = Math.Clamp(ParseInt(GalaxisStartIdBox.Text, 1), 1, 999999);
            int count = Math.Clamp(ParseInt(GalaxisCountBox.Text, 3), 1, 50);
            if (rcsHost.Length == 0)
            {
                Log("穿梭板：RCS 地址不能为空");
                return;
            }
            _galaxisTable = ProtocolCatalog.Current?.Find(GalaxisTableBox.SelectedItem as string);
            if (_galaxisTable == null)
            {
                Log("穿梭板：没选字段表");
                return;
            }
            if (GalaxisTestRcsToggle.IsChecked == true)
            {
                StartTestRcs(port);
            }
            var positions = (GalaxisPositionsBox.Text ?? "").Split(new[] { ',', '，', ';', ' ' }, StringSplitOptions.RemoveEmptyEntries);
            if (startId > 255)
            {
                Log($"穿梭板：RCS 车号从 {startId} 起，车上协议设备号从 1 开始分配（报文里只有 1 个字节）");
            }
            for (int i = 0; i < count; i++)
            {
                int device = startId + i;
                int protocolDevice = device <= 255 ? device : i + 1;
                var car = new GalaxisShuttle(device, Log) { ShelfStock = shelf };
                string position = i < positions.Length ? positions[i] : $"1-1-{i + 1}";
                if (!car.TrySetPosition(position))
                {
                    Log($"穿梭板{device}：初始坐标「{position}」不是层-排-列，用 01-01-01");
                    car.TrySetPosition("1-1-1");
                }
                var host = new TcpDeviceHost<GalaxisShuttle>(device, _galaxisTable, car, rcsHost, port, SimClock.Shared, Log,
                    protocolDevice: protocolDevice);
                _galaxisHosts.Add(host);
                _galaxisCars.Add(new GalaxisVm(host, Log) { Project = "（手工）" });
            }
            if (shelf != null) Log("普通货格演练已启用：同组共用空货格，低位停车勾选上方货物可放入模拟托盘；重建后清空");
            ApplyGalaxisDurations();
            foreach (var host in _galaxisHosts)
            {
                host.Start();
            }
            Log($"穿梭板：建了 {_galaxisHosts.Count} 台（{startId}–{startId + _galaxisHosts.Count - 1}），连 RCS {rcsHost}:{port}，字段表 {_galaxisTable.Name}"
                + $"（下发 {_galaxisTable.Command.FrameBytes} 字节 / 心跳 {_galaxisTable.Feedback.FrameBytes} 字节）");
            if (_galaxisCars.Count > 0)
            {
                GalaxisGrid.SelectedIndex = 0;
            }
            RefreshStatus();
        }

        private void StopGalaxis()
        {
            bool wasRunning = _galaxisHosts.Count > 0;
            foreach (var host in _galaxisHosts)
            {
                host.World?.Unregister(host.Device);
                host.Dispose();
            }
            _galaxisHosts.Clear();
            _galaxisCars.Clear();
            StopTestRcs();
            if (wasRunning)
            {
                Log("穿梭板：已全部停止");
            }
            RefreshStatus();
        }

        // ===== 内置测试 RCS =====

        private void StartTestRcs(int port)
        {
            StopTestRcs();
            try
            {
                _testRcs = new TestRcsServer(port, _galaxisTable, Log) { AutoAck = GalaxisAutoAckToggle.IsChecked == true };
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
            if (GalaxisPortBox == null || _galaxisHosts.Count == 0)
            {
                return; // 没在跑：下次启动时生效
            }
            if (GalaxisTestRcsToggle.IsChecked == true)
            {
                StartTestRcs(_galaxisHosts[0].Client.Port);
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

        private void OnGalaxisDurationCommit(object sender, RoutedEventArgs e) => ApplyGalaxisDurations();

        private void OnGalaxisDurationKeyDown(object sender, KeyEventArgs e)
        {
            if (e.Key == Key.Enter)
            {
                ApplyGalaxisDurations();
            }
        }

        /// <summary>每格耗时、动作耗时、心跳周期、失联超时、自恢复容差：回车或离开输入框时应用</summary>
        private void ApplyGalaxisDurations()
        {
            int step = Math.Clamp(ParseInt(GalaxisStepBox.Text, 1000), 10, 60000);
            int action = Math.Clamp(ParseInt(GalaxisActionBox.Text, 1500), 0, 60000);
            int beat = Math.Clamp(ParseInt(GalaxisBeatBox.Text, 500), 100, 10000);
            int lost = Math.Clamp(ParseInt(GalaxisLostBox.Text, 3000), 500, 600000);
            int tolerance = Math.Clamp(ParseInt(GalaxisToleranceBox.Text, 100), 0, 60000);
            GalaxisStepBox.Text = step.ToString();
            GalaxisActionBox.Text = action.ToString();
            foreach (var host in _galaxisHosts)
            {
                host.HeartbeatMs = beat;
                host.LostTimeoutMs = lost;
                host.Update(c =>
                {
                    c.StepMs = step;
                    c.ActionMs = action;
                    c.RecoverToleranceMm = tolerance;
                    // 接收成功（结果 1）至少保持两个心跳
                    c.AcceptHoldMs = Math.Max(2 * beat, 600);
                });
            }
        }

        // ===== 手工任务 =====

        private void OnGalaxisSendClick(object sender, RoutedEventArgs e)
        {
            if (SelectedGalaxis is not GalaxisVm vm)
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
            int no = NextGalaxisTaskNo(vm.Device, car.TaskNo);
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
        private int NextGalaxisTaskNo(int device, int current)
        {
            int next = _galaxisTaskNo.TryGetValue(device, out var last) ? last % 255 + 1 : 1;
            if (next == current)
            {
                next = next % 255 + 1;
            }
            _galaxisTaskNo[device] = next;
            return next;
        }

        // ===== 故障 / 通讯 / 报文 =====

        private void OnGalaxisActionClick(object sender, RoutedEventArgs e)
        {
            if (SelectedGalaxis is not GalaxisVm vm || (sender as FrameworkElement)?.Tag is not string tag)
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
            if (SelectedGalaxis is GalaxisVm vm)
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
