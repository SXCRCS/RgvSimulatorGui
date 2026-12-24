using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Threading.Tasks;
using System.Windows;
using Kean.Tools.RgvSimulatorGui.Protocol;

namespace Kean.Tools.RgvSimulatorGui
{
    /// <summary>
    /// 项目（阶段 6）：几个项目同时跑，每个项目一个交互层（规则不跨项目）；地图、设备清单按项目配置读库或快照。
    /// 启动后按各项目的设备清单 + behaviors 自动建好车、提升机、输送线、被动设备并开监听；界面参数框只用来手工加一台 / 临时覆盖。
    /// 直接启动先不加载，「选择项目」勾选要跑的（可多选，都不勾 = 全部停掉）；「重新加载」按各项目配置重读。两者都先停掉全部设备再重建。
    /// </summary>
    public partial class MainWindow
    {
        /// <summary>--offline：只用快照、不连库</summary>
        internal bool Offline { get; init; }

        private static IReadOnlyList<SimProject> Projects => ProjectSet.Current?.Projects ?? Array.Empty<SimProject>();

        /// <summary>各项目的交互层</summary>
        private static IEnumerable<SimWorld> Worlds() => Projects.Where(p => p.World != null).Select(p => p.World);

        /// <summary>每个项目建一个交互层，挂到全局时钟上（换项目数据前先 <see cref="DropWorlds"/>）</summary>
        private void InitWorlds()
        {
            foreach (var project in Projects)
            {
                project.World = new SimWorld(project.Map, project.Docks, project.RuleSet, Log) { Routes = project.Routes };
                SimClock.Shared.Add(project.World.Engine.Advance);
            }
        }

        private static void DropWorlds()
        {
            foreach (var world in Worlds())
            {
                SimClock.Shared.Remove(world.Engine.Advance);
            }
        }

        /// <summary>左下角“项目”卡片：每个项目一行，写明数据来自库还是快照（快照带时间）</summary>
        private void RefreshProjectStatus()
        {
            ProjectStatusText.Text = Projects.Count == 0
                ? "还没加载项目：点「选择项目」勾选要跑的项目"
                : string.Join(Environment.NewLine, Projects.Select(p =>
                    $"{p.Name}：{(p.FromDatabase ? "库" : "快照")}" + (p.SnapshotTime is DateTime time ? $" {time:MM-dd HH:mm}" : "")
                    + $" · {p.Map?.Cells.Count ?? 0} 格 · {p.Devices.Count(d => d.Behavior != null)} 台"));
            ProjectStatusText.ToolTip = string.Join(Environment.NewLine, Projects.Select(p => $"{p.Name}：{p.DataSource}"));
        }

        private async void OnReloadProjectClick(object sender, RoutedEventArgs e)
        {
            if (Projects.Count == 0)
            {
                await ChooseProjectsAsync();
                return;
            }
            if (!await ConfirmAsync("重新加载项目", $"重新加载地图和设备清单（{string.Join("、", Projects.Select(p => p.Name))}）。快照优先的项目不会连 RCS 库；会先停掉全部设备，继续？", "重新加载"))
            {
                return;
            }
            await SwitchProjectsAsync(Projects.Select(p => p.FilePath).ToList());
        }

        private async void OnPickProjectClick(object sender, RoutedEventArgs e) => await ChooseProjectsAsync();

        /// <summary>弹框勾选项目（可多选，都不勾 = 全部停掉），确定后切过去；选择记到 data/projects.txt，下次弹框默认勾上</summary>
        private async Task ChooseProjectsAsync()
        {
            var available = ProjectSet.Available();
            if (available.Count == 0)
            {
                Log($"config 下没有项目（没有带 project.json 的子目录）：{System.IO.Path.Combine(AppContext.BaseDirectory, "config")}");
                return;
            }
            // 已加载的项目默认勾上；一个都没加载时用上次的选择
            var loaded = new HashSet<string>(Projects.Select(p => FullPath(p.FilePath)), StringComparer.OrdinalIgnoreCase);
            var remembered = Projects.Count == 0 ? LoadRememberedProjects() : null;

            var panel = new System.Windows.Controls.StackPanel { MinWidth = 420 };
            panel.Children.Add(new System.Windows.Controls.TextBlock
            {
                Text = "勾选要加载的项目，可以同时选几个；都不勾就是全部停掉。切换会先停掉当前全部设备（含手工建的）再按新项目重建。",
                TextWrapping = TextWrapping.Wrap,
                Margin = new Thickness(0, 0, 0, 10)
            });
            var boxes = new List<(System.Windows.Controls.CheckBox Box, string Name, string Path)>();
            foreach (var (name, path) in available)
            {
                var box = new System.Windows.Controls.CheckBox
                {
                    Content = DescribeProject(name, path),
                    ToolTip = path,
                    Margin = new Thickness(0, 3, 0, 3),
                    IsChecked = remembered != null ? remembered.Contains(name) : loaded.Contains(FullPath(path))
                };
                panel.Children.Add(box);
                boxes.Add((box, name, path));
            }
            var dialog = new Wpf.Ui.Controls.MessageBox
            {
                Owner = this,
                Title = "选择项目",
                Content = panel,
                PrimaryButtonText = "加载",
                CloseButtonText = "取消"
            };
            if (await dialog.ShowDialogAsync() != Wpf.Ui.Controls.MessageBoxResult.Primary)
            {
                return;
            }
            var chosen = boxes.Where(b => b.Box.IsChecked == true).ToList();
            if (await SwitchProjectsAsync(chosen.Select(b => b.Path).ToList()))
            {
                RememberProjects(chosen.Select(b => b.Name));
            }
        }

        /// <summary>
        /// 换成这几个项目（空 = 全部停掉）：先在后台读配置和库，校验不通过就保留原来的；通过了停掉全部设备、换交互层、按新项目重建。
        /// </summary>
        private async Task<bool> SwitchProjectsAsync(IReadOnlyList<string> paths)
        {
            ReloadProjectBtn.IsEnabled = false;
            PickProjectBtn.IsEnabled = false;
            try
            {
                // 读库放到后台线程，界面不卡（连不上时最多等连接超时）
                var set = paths.Count == 0 ? ProjectSet.Empty() : await Task.Run(() => ProjectSet.Load(paths, Offline));
                if (!set.Ok)
                {
                    Log("项目配置校验不通过，仍用原来的项目：");
                    foreach (var error in set.Errors.Take(30))
                    {
                        Log($"  {error}");
                    }
                    await new Wpf.Ui.Controls.MessageBox
                    {
                        Owner = this,
                        Title = "项目没有加载",
                        Content = "校验不通过（含跨项目冲突），仍用原来的项目：" + Environment.NewLine + Environment.NewLine
                                  + string.Join(Environment.NewLine, set.Errors.Take(15)),
                        CloseButtonText = "知道了"
                    }.ShowDialogAsync();
                    return false;
                }
                StopAll();
                DropWorlds();
                ProjectSet.Current = set;
                InitWorlds();
                Log(set.Projects.Count == 0 ? "已停掉全部项目" : $"加载项目：{string.Join("、", set.Projects.Select(p => p.Name))}");
                LogProject();
                RefreshProjectStatus();
                ApplyProjectDefaults();
                if (Scenario == null)
                {
                    await BuildProjectsAsync();
                }
                return true;
            }
            finally
            {
                ReloadProjectBtn.IsEnabled = true;
                PickProjectBtn.IsEnabled = true;
            }
        }

        /// <summary>界面参数框跟着项目走的默认值：project.json 的 start 作四向车“初始码值”</summary>
        private void ApplyProjectDefaults()
        {
            if (ManualProject("ZhishiRgv")?.Start is { Count: > 0 } start)
            {
                LocationsBox.Text = string.Join(",", start.Values);
            }
        }

        /// <summary>选择框里一行：目录名 + project.json 的 description（没有时写项目名）+ 连的 RCS（appsettings 上两级目录名）；读不了只写目录名</summary>
        private static string DescribeProject(string folder, string path)
        {
            try
            {
                var root = System.Text.Json.Nodes.JsonNode.Parse(System.IO.File.ReadAllText(path), documentOptions: new System.Text.Json.JsonDocumentOptions
                {
                    CommentHandling = System.Text.Json.JsonCommentHandling.Skip,
                    AllowTrailingCommas = true
                });
                string name = (string)root?["project"];
                string description = (string)root?["description"];
                string rcs = ((string)root?["rcsAppsettings"])?.Replace('\\', '/').Split('/').Reverse().Skip(2).FirstOrDefault();
                var parts = new List<string>();
                if (!string.IsNullOrWhiteSpace(description))
                {
                    parts.Add(description);
                }
                else if (!string.IsNullOrWhiteSpace(name) && !string.Equals(name, folder, StringComparison.OrdinalIgnoreCase))
                {
                    parts.Add($"项目名 {name}");
                }
                if (!string.IsNullOrWhiteSpace(rcs) && rcs != "..")
                {
                    parts.Add($"RCS {rcs}");
                }
                return parts.Count == 0 ? folder : $"{folder}（{string.Join("，", parts)}）";
            }
            catch
            {
                return folder;
            }
        }

        private static string FullPath(string path)
        {
            try
            {
                return System.IO.Path.GetFullPath(path);
            }
            catch
            {
                return path;
            }
        }

        private static HashSet<string> LoadRememberedProjects()
        {
            var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            try
            {
                if (System.IO.File.Exists(AppPaths.ProjectsFile))
                {
                    names.UnionWith(System.IO.File.ReadAllLines(AppPaths.ProjectsFile).Select(l => l.Trim()).Where(l => l.Length > 0));
                }
            }
            catch
            {
                // 记不住不影响使用
            }
            return names;
        }

        private static void RememberProjects(IEnumerable<string> names)
        {
            try
            {
                System.IO.Directory.CreateDirectory(System.IO.Path.GetDirectoryName(AppPaths.ProjectsFile));
                System.IO.File.WriteAllLines(AppPaths.ProjectsFile, names);
            }
            catch
            {
                // 记不住不影响使用
            }
        }

        /// <summary>停掉全部设备（各页的停止）</summary>
        private void StopAll()
        {
            StopCars();
            StopHffl();
            StopGalaxis();
            StopSingleShuttles();
            StopHoists();
            StopConveyors();
            StopModbusHandshakes();
        }

        // ===== 按 project.json 建设备 =====

        /// <summary>
        /// 按各项目的设备清单 + behaviors 建设备、开监听：智世车、提升机各一个 Modbus 从站；OPC 设备按端口分组，
        /// 有输送线的端口起输送线服务器（被动设备的节点挂在同一台上），其余起通用 OPC 服务器（世仓车 + 被动设备）。
        /// </summary>
        private async Task BuildProjectsAsync()
        {
            if (!TryGetBindAddress(out var address))
            {
                return;
            }
            // 现场多个 Modbus 设备常在不同 IP 上共用 502。模拟器在本机无法同时占用同一个端口，
            // 因此按设备分配独立的本机端口；OPC 端口先整体预留，避免 Modbus 顺延时撞上。
            var usedPorts = new HashSet<int>(Projects
                .SelectMany(p => p.Devices.Where(ProjectSet.IsOpc))
                .Select(d => ProjectSet.PortOf(d.Endpoint))
                .Where(port => port > 0));
            foreach (var project in Projects)
            {
                var devices = project.Devices.Where(d => d.Behavior != null).ToList();
                int before = _cars.Count + _hoists.Count + _conveyors.Count + _hfflCars.Count + _galaxisCars.Count + _singleShuttles.Count + ElevatorCount() + PassiveCount() + AllHandshakes().Count();
                var usedCells = new HashSet<Cell>();
                var modbusMappings = new List<string>();
                Cell cursor = null;

                foreach (var device in devices.Where(d => d.Behavior == "ZhishiRgv"))
                {
                    if (NextCell(project, device.Id, usedCells, ref cursor) is { } cell
                        && TryPort(project, device, address, usedPorts, out int port))
                    {
                        if (AddCar(device.Id, address, port, UnitOf(device), (ushort)cell.Code, project, manual: false, TableOf(device)) != null)
                        {
                            modbusMappings.Add($"{device.Server}={RcsHost(address)}:{port}");
                        }
                    }
                }
                foreach (var device in devices.Where(d => d.Behavior == "ZhishiHoist"))
                {
                    if (TryPort(project, device, address, usedPorts, out int port))
                    {
                        if (AddHoist(device.Id, address, port, UnitOf(device), project.Map?.Tiers.DefaultIfEmpty(1).Max() ?? 1, 1, project, manual: false, TableOf(device)))
                        {
                            modbusMappings.Add($"{device.Server}={RcsHost(address)}:{port}");
                        }
                    }
                }
                if (devices.Any(d => d.Behavior == "ZhishiHoist"))
                {
                    LogDocks(project);
                }
                // 握手型设备走 Modbus 的：各起一个从站（OPC 的在下面按端口挂到服务器上）
                foreach (var device in devices.Where(d => d.Behavior == ProtocolCatalog.HandshakeName && !ProjectSet.IsOpc(d)))
                {
                    if (TryPort(project, device, address, usedPorts, out int port))
                    {
                        AddModbusHandshake(project, device, address, port);
                    }
                }
                if (modbusMappings.Count > 0)
                {
                    Log($"[{project.Name}] RCS 的 Connections:Modbus 改连模拟器：{string.Join("、", modbusMappings)}");
                }

                // yzc OPC 设备按端口分组：一个端口一台服务器（同一台 PLC）
                cursor = null;
                foreach (var port in devices.Where(ProjectSet.IsOpc).GroupBy(d => ProjectSet.PortOf(d.Endpoint)).OrderBy(g => g.Key))
                {
                    var passives = BuildPassives(project, port.Where(d => d.Behavior == "Passive"));
                    var handshakes = port.Where(d => d.Behavior == ProtocolCatalog.HandshakeName).Select(d => BuildOpcHandshake(project, d)).Where(h => h != null).ToList();
                    var shuttles = port.Where(d => d.Behavior == "SingleShuttle").Select(d => BuildSingleShuttleHost(project, d)).ToList();
                    var conveyors = port.Where(d => d.Behavior == "PlcConveyor").ToList();
                    var elevators = ElevatorHosts.Build(project, port, Log);
                    if (conveyors.Count > 0)
                    {
                        var template = conveyors.Select(d => new PlcConveyor
                        {
                            DeviceId = d.Id,
                            Server = d.Server,
                            ReadTag = (string)d.Params["readTag"],
                            WriteTag = (string)d.Params["writeTag"],
                            NodeTemplate = d.NodeTemplate ?? OpcNodeName.Legacy,
                            TakeAwayMs = ParamInt(project.ParamsOf("PlcConveyor")?["takeAwayMs"] as System.Text.Json.Nodes.JsonObject, d.Id.ToString(), 0),
                            Table = TableOf(d)
                        }).ToList();
                        // 同一个 S7 连接上的 16 字节穿梭车也挂到这台输送线 OPC 服务器上（与命令行入口一致）
                        var rgvs = BuildPlcRgvs(project, port.Where(d => d.Behavior == "PlcRgv"));
                        foreach (var host in rgvs)
                        {
                            project.World?.Register(host);
                        }
                        int runMs = Math.Clamp(ParamInt(project.ParamsOf("PlcConveyor"), "runMs", ConveyorRunMs()), 250, 60000);
                        var extra = passives.SelectMany(p => p.Endpoints)
                            .Concat(handshakes.Select(h => h.Endpoint))
                            .Concat(rgvs.Select(h => h.Endpoint))
                            .Concat(elevators.SelectMany(h => h.Endpoints))
                            .Concat(shuttles.Select(s => s.Endpoint))
                            .ToList();
                        var group = await StartConveyorGroupAsync(project, project.Name, project.Name, port.Key, template, runMs, extra);
                        if (group == null)
                        {
                            DetachPassives(passives);
                            DetachHandshakes(handshakes);
                            foreach (var host in rgvs)
                            {
                                host.World?.Unregister(host.Device);
                                host.Dispose();
                            }
                            foreach (var host in elevators)
                            {
                                host.Dispose();
                            }
                            DetachSingleShuttles(shuttles);
                            continue;
                        }
                        group.Passives.AddRange(passives);
                        AttachPassives(passives, group.Server.NodeManager, project);
                        group.Handshakes.AddRange(handshakes);
                        AttachHandshakes(handshakes, group.Server.NodeManager, project);
                        group.Rgvs.AddRange(rgvs);
                        foreach (var host in rgvs)
                        {
                            host.Attach(group.Server.NodeManager);
                            Log($"[{project.Name}] PlcRgv {host.Device} 已挂到输送线 OPC 端口 {port.Key}（{host.ReadNodeId}）");
                        }
                        group.Elevators.AddRange(elevators);
                        foreach (var host in elevators)
                        {
                            host.Attach(group.Server.NodeManager);
                            project.World?.Register(host);
                            Log($"[{project.Name}] PlcElevator {host.Device} 已挂到输送线 OPC 端口 {port.Key}（{host.ReadNodeId}，{host.WriteEndpoints.Count} 个单字节写节点）");
                        }
                        group.SingleShuttles.AddRange(shuttles);
                        AttachSingleShuttles(shuttles, group.Server.NodeManager, project, project.Name);
                        if (shuttles.Count > 0)
                        {
                            Log($"[{project.Name}] 单工位穿梭车已挂载到输送线 PLC（{group.Endpoint}，ns={group.Namespace}）："
                                + string.Join("、", shuttles.Select(s => $"{s.Device}({s.ReadTag}, X={s.Behavior.Position}mm)")));
                        }
                        continue;
                    }
                    var cars = new List<OpcDeviceHost<ShicangRgv>>();
                    var parameters = project.ParamsOf("ShicangRgv");
                    foreach (var device in port.Where(d => d.Behavior == "ShicangRgv"))
                    {
                        if (NextCell(project, device.Id, usedCells, ref cursor) is not { } cell)
                        {
                            continue;
                        }
                        var car = new ShicangRgv(device.Id, Log, project.Map)
                        {
                            StepMs = Math.Clamp(ParamInt(parameters, "stepMs", 1000), 50, 60000),
                            WorkMs = Math.Clamp(ParamInt(parameters, "workMs", 1500), 0, 60000),
                            AcceptHoldMs = ParamInt(parameters, "acceptHoldMs", 300),
                            BufferHoldMs = ParamInt(parameters, "bufferHoldMs", 500)
                        };
                        car.SetPosition(cell.Tier, cell.Bay, cell.Row);
                        cars.Add(new OpcDeviceHost<ShicangRgv>(device.Id, TableOf(device) ?? ShicangTable, car, device.Server,
                            (string)device.Params["readTag"], (string)device.Params["writeTag"], SimClock.Shared, Log, project.Name, device.NodeTemplate));
                    }
                    await StartOpcGroupAsync(project, project.Name, port.Key, cars, passives, handshakes, elevators, shuttles);
                }

                // GALAXIS 穿梭板：TCP 设备不走监听，车是客户端去连 RCS；初始坐标优先取 start（货位编码 层-列-排）
                Cell galaxisCursor = null;
                int galaxisProjectCount = 0;
                var galaxisWireDevices = new HashSet<int>();
                foreach (var device in devices.Where(d => d.Behavior == "GalaxisShuttle"))
                {
                    if (!TryTcpEndpoint(project, device, out string rcsHost, out int rcsPort))
                    {
                        continue;
                    }
                    // RCS 车号（devices.json 的 id）可以大于 255；GALAXIS 报文里的设备号只有 1 字节，
                    // 用设备参数 tcpNo 指定车上设备号，和 RCS 侧 GalaxisTcpConnection 的映射保持一致。
                    int wireDevice = ParamInt(device.Params, "tcpNo", device.Id);
                    if (wireDevice is < 1 or > 255)
                    {
                        Log($"[{project.Name}] 车 {device.Id} 的 tcpNo={wireDevice} 超出 1–255，不建（GALAXIS 报文设备号只有 1 字节）");
                        continue;
                    }
                    if (galaxisWireDevices.Contains(wireDevice))
                    {
                        Log($"[{project.Name}] 车 {device.Id} 的 tcpNo={wireDevice} 和前面的车重复，不建");
                        continue;
                    }
                    if (NextCell(project, device.Id, usedCells, ref galaxisCursor) is not { } cell)
                    {
                        continue;
                    }
                    galaxisWireDevices.Add(wireDevice);
                    var parameters = project.ParamsOf("GalaxisShuttle");
                    int heartbeatMs = Math.Clamp(ParamInt(parameters, "heartbeatMs", 500), 100, 10000);
                    int mmPerCell = Math.Clamp(ParamInt(parameters, "mmPerCell", 1000), 1, 60000);
                    // 旧项目仅配置了速度，按一格的标称长度折算一次。
                    int speed = Math.Clamp(ParamInt(parameters, "speedMmPerSec", 1000), 50, 10000);
                    int defaultStep = parameters?["speedMmPerSec"] == null ? 1000 : (int)Math.Round(mmPerCell * 1000.0 / speed);
                    var car = new GalaxisShuttle(device.Id, Log)
                    {
                        StepMs = Math.Clamp(ParamInt(parameters, "stepMs", defaultStep), 10, 60000),
                        ActionMs = Math.Clamp(ParamInt(parameters, "actionMs", ParamInt(parameters, "workMs", 1500)), 0, 60000),
                        AcceptHoldMs = Math.Max(2 * heartbeatMs, 600),
                        MmPerCell = mmPerCell,
                        RecoverToleranceMm = Math.Clamp(ParamInt(parameters, "recoverToleranceMm", 100), 0, 60000)
                    };
                    car.TrySetPosition($"{cell.Tier}-{cell.Row}-{cell.Bay}");
                    var host = new TcpDeviceHost<GalaxisShuttle>(device.Id, TableOf(device) ?? ProtocolCatalog.Current.GalaxisShuttle,
                        car, rcsHost, rcsPort, SimClock.Shared, Log, project.Name, wireDevice)
                    {
                        HeartbeatMs = heartbeatMs,
                        LostTimeoutMs = Math.Clamp(ParamInt(parameters, "lostTimeoutMs", 3000), 500, 600000),
                        World = project.World
                    };
                    _galaxisHosts.Add(host);
                    _galaxisCars.Add(new GalaxisVm(host, Log) { Project = project.Name });
                    if (galaxisProjectCount++ == 0)
                    {
                        GalaxisHostBox.Text = rcsHost;
                        GalaxisPortBox.Text = rcsPort.ToString();
                        GalaxisStartIdBox.Text = device.Id.ToString();
                        GalaxisStepBox.Text = car.StepMs.ToString();
                        GalaxisActionBox.Text = car.ActionMs.ToString();
                        GalaxisBeatBox.Text = heartbeatMs.ToString();
                        GalaxisLostBox.Text = host.LostTimeoutMs.ToString();
                        GalaxisToleranceBox.Text = car.RecoverToleranceMm.ToString();
                    }
                    host.Start();
                    project.World?.Register(host);
                }
                if (galaxisProjectCount > 0)
                {
                    GalaxisCountBox.Text = galaxisProjectCount.ToString();
                }

                int built = _cars.Count + _hoists.Count + _conveyors.Count + _hfflCars.Count + _galaxisCars.Count + _singleShuttles.Count + ElevatorCount() + PassiveCount() + AllHandshakes().Count() - before;
                Log($"[{project.Name}] 已按配置建好 {built} 台（设备清单里要模拟的 {devices.Count} 台；被动设备按读节点合并）");
            }
            if (_cars.Count > 0 && CarGrid.SelectedIndex < 0)
            {
                CarGrid.SelectedIndex = 0;
            }
            if (_hoists.Count > 0 && HoistGrid.SelectedIndex < 0)
            {
                HoistGrid.SelectedIndex = 0;
            }
            RefreshStatus();
        }

        /// <summary>设备用的字段表：project.json behaviors 里的 protocol（加载时已校验过）；没写用行为类的缺省表</summary>
        private static ProtocolTable TableOf(ProjectDevice device) => ProtocolCatalog.Current?.Find(device.Protocol);

        /// <summary>
        /// 设备的监听端口（appsettings 的 Connections 段）：现场 IP 不参与本机绑定，端口冲突时从原端口向后顺延。
        /// 取不到记日志返回 false。
        /// </summary>
        private bool TryPort(SimProject project, ProjectDevice device, IPAddress address, ISet<int> usedPorts, out int port)
        {
            int configured = ProjectSet.PortOf(device.Endpoint);
            if (configured <= 0)
            {
                port = 0;
                Log($"[{project.Name}] 设备 {device.Id}（{device.Behavior}）的 server「{device.Server}」在 RCS 的 appsettings 里没有监听地址，不建");
                return false;
            }
            port = ReservePort(configured, usedPorts);
            if (port <= 0)
            {
                Log($"[{project.Name}] 设备 {device.Id}（{device.Behavior}）从端口 {configured} 起找不到空闲的本机端口，不建");
                return false;
            }
            Log($"[{project.Name}] {device.Server}：现场 {device.Endpoint} → 本机 {address}:{port}"
                + (port != configured ? $"（{configured} 已被其他模拟设备占用，顺延）" : ""));
            return true;
        }

        private static int ReservePort(int preferred, ISet<int> usedPorts)
        {
            for (int port = Math.Clamp(preferred, 1, 65535); port <= 65535; port++)
            {
                if (usedPorts.Add(port))
                {
                    return port;
                }
            }
            return 0;
        }

        private static string RcsHost(IPAddress address) =>
            address.Equals(IPAddress.Any) || address.Equals(IPAddress.Loopback) ? "127.0.0.1" : address.ToString();

        /// <summary>TCP 设备连的是 RCS 服务端：从 Connections:Tcp 的地址拆出主机和端口（host:port 或 tcp://host:port）</summary>
        private bool TryTcpEndpoint(SimProject project, ProjectDevice device, out string host, out int port)
        {
            host = null;
            port = ProjectSet.PortOf(device.Endpoint);
            string endpoint = device.Endpoint;
            if (port <= 0 || string.IsNullOrWhiteSpace(endpoint))
            {
                Log($"[{project.Name}] 设备 {device.Id}（{device.Behavior}）的 TCP 地址「{device.Endpoint ?? ""}」取不到端口，不建");
                return false;
            }
            if (Uri.TryCreate(endpoint, UriKind.Absolute, out var uri) && !string.IsNullOrWhiteSpace(uri.Host))
            {
                host = uri.Host;
                port = uri.Port;
            }
            else
            {
                string trimmed = endpoint.Trim().Trim('/');
                int colon = trimmed.LastIndexOf(':');
                host = colon > 0 ? trimmed[..colon] : trimmed;
            }
            if (string.IsNullOrWhiteSpace(host))
            {
                Log($"[{project.Name}] 设备 {device.Id}（{device.Behavior}）的 TCP 地址「{endpoint}」没有主机名，不建");
                return false;
            }
            return true;
        }

        private static byte UnitOf(ProjectDevice device) =>
            (byte)Math.Clamp(device.Params["unitId"] is System.Text.Json.Nodes.JsonValue v && v.TryGetValue(out int unit) ? unit : 1, 1, 247);

        /// <summary>同一 OPC 端口上的 16 字节穿梭车（PlcRgv），由输送线服务器一起带节点</summary>
        private List<OpcDeviceHost<PlcRgv>> BuildPlcRgvs(SimProject project, IEnumerable<ProjectDevice> devices)
        {
            var hosts = new List<OpcDeviceHost<PlcRgv>>();
            int runMs = Math.Clamp(ParamInt(project.ParamsOf("PlcRgv"), "runMs", 800), 50, 60000);
            foreach (var device in devices)
            {
                if (ProtocolCatalog.Current?.Find(device.Protocol) is not { } table)
                {
                    Log($"[{project.Name}] PlcRgv {device.Id} 的字段表「{device.Protocol}」不存在，不建");
                    continue;
                }
                string readTag = (string)device.Params["readTag"];
                string writeTag = (string)device.Params["writeTag"];
                if (string.IsNullOrWhiteSpace(readTag) || string.IsNullOrWhiteSpace(writeTag))
                {
                    Log($"[{project.Name}] PlcRgv {device.Id} 缺少 readTag / writeTag，不建");
                    continue;
                }
                var behavior = new PlcRgv
                {
                    DeviceId = device.Id,
                    Table = table,
                    Project = project.Name,
                    RunMs = runMs,
                    Log = Log,
                    World = project.World
                };
                hosts.Add(new OpcDeviceHost<PlcRgv>(device.Id, table, behavior, device.Server,
                    readTag, writeTag, SimClock.Shared, Log, project.Name, device.NodeTemplate)
                {
                    World = project.World
                });
            }
            return hosts;
        }

        /// <summary>
        /// 车的初始位置：project.json 的 start 里有就用它；没有就从上一台往后找图上的空货位（不占提升机车位、输送线口）。
        /// </summary>
        private Cell NextCell(SimProject project, int device, HashSet<Cell> used, ref Cell cursor)
        {
            var map = project.Map;
            if (map == null)
            {
                Log($"[{project.Name}] 没有货位地图，车 {device} 不建");
                return null;
            }
            Cell cell = null;
            if (project.Start.TryGetValue(device, out int code) && map.TryGetCell(code, 0, out var given))
            {
                cell = given;
            }
            else
            {
                int from = cursor == null ? 0 : IndexOf(map, cursor) + 1;
                cell = map.Cells.Skip(from).FirstOrDefault(c => c.Device == null && !used.Contains(c))
                       ?? map.Cells.FirstOrDefault(c => c.Device == null && !used.Contains(c));
            }
            if (cell == null || !used.Add(cell))
            {
                Log($"[{project.Name}] 车 {device} 找不到空的初始货位{(cell != null ? $"（{cell.Name} 已被占用）" : "")}，不建");
                return null;
            }
            cursor = cell;
            return cell;

            static int IndexOf(CellMap map, Cell target)
            {
                for (int i = 0; i < map.Cells.Count; i++)
                {
                    if (ReferenceEquals(map.Cells[i], target))
                    {
                        return i;
                    }
                }
                return -1;
            }
        }

        // ===== 通用握手型设备（行为由 config/behaviors 描述，如合肥提升机）=====

        private readonly List<(string Label, ModbusDeviceHost<Handshake> Host, ModbusTcpSlave Slave)> _modbusHandshakes = new();

        private OpcDeviceHost<Handshake> BuildOpcHandshake(SimProject project, ProjectDevice device)
        {
            if (!HandshakeSpec.Current.TryGetValue(device.Spec ?? "", out var spec) || ProtocolCatalog.Current.Find(spec.Protocol) is not { } table)
            {
                Log($"[{project.Name}] 设备 {device.Id} 的行为配置「{device.Spec}」没有，不建");
                return null;
            }
            var behavior = new Handshake(device.Id, spec, table, device.Params, project.ParamsOf(spec.Name), Log);
            return new OpcDeviceHost<Handshake>(device.Id, table, behavior, device.Server,
                (string)device.Params["readTag"], (string)device.Params["writeTag"], SimClock.Shared, Log, project.Name, device.NodeTemplate);
        }

        private void AddModbusHandshake(SimProject project, ProjectDevice device, IPAddress address, int port)
        {
            if (!HandshakeSpec.Current.TryGetValue(device.Spec ?? "", out var spec) || ProtocolCatalog.Current.Find(spec.Protocol) is not { } table)
            {
                Log($"[{project.Name}] 设备 {device.Id} 的行为配置「{device.Spec}」没有，不建");
                return;
            }
            var slave = new ModbusTcpSlave(port, UnitOf(device), address);
            slave.AttachTrace(Trace.DeviceTracer.Create(device.Id, table, project.Name));
            var behavior = new Handshake(device.Id, spec, table, device.Params, project.ParamsOf(spec.Name), Log);
            // yzc 握手型 Modbus 设备：写入覆盖行为配置的 trigger 字段才算新命令
            var host = new ModbusDeviceHost<Handshake>(device.Id, table, behavior, slave, spec.Trigger, SimClock.Shared, Log, project.Name) { World = project.World };
            try
            {
                host.Start();
            }
            catch (Exception ex)
            {
                Log($"设备{device.Id}（{spec.Name}）绑定 {address}:{port} 失败：{ex.Message}（端口被占用？）");
                host.Dispose();
                slave.Dispose();
                return;
            }
            project.World?.Register(host);
            _modbusHandshakes.Add((project.Name, host, slave));
            Log($"设备{device.Id} 已启动（{project.Name}，握手型 {spec.Name}）：{address}:{port}");
        }

        private static void AttachHandshakes(IEnumerable<OpcDeviceHost<Handshake>> hosts, IOpcFramePort port, SimProject project)
        {
            foreach (var host in hosts)
            {
                host.World = project?.World;
                host.Attach(port);
                project?.World?.Register(host);
            }
        }

        private static void DetachHandshakes(IEnumerable<OpcDeviceHost<Handshake>> hosts)
        {
            foreach (var host in hosts)
            {
                host.World?.Unregister(host.Device);
                host.Dispose();
            }
        }

        private void StopModbusHandshakes()
        {
            foreach (var (_, host, slave) in _modbusHandshakes)
            {
                host.World?.Unregister(host.Device);
                host.Dispose();
                slave.Dispose();
            }
            _modbusHandshakes.Clear();
        }

        /// <summary>全部在跑的握手型设备（项目、宿主）</summary>
        private IEnumerable<(string Label, DeviceHost<Handshake> Host)> AllHandshakes() =>
            _conveyorGroups.SelectMany(g => g.Handshakes.Select(h => (g.Label, (DeviceHost<Handshake>)h)))
                .Concat(_opcGroups.SelectMany(g => g.Handshakes.Select(h => (g.Label, (DeviceHost<Handshake>)h))))
                .Concat(_modbusHandshakes.Select(m => (m.Label, (DeviceHost<Handshake>)m.Host)));

        /// <summary>字段表页：握手型设备按它的字段表列出，配置里 editable 的字段可改</summary>
        private void AddHandshakeFieldSources(List<FieldSource> list)
        {
            foreach (var (label, host) in AllHandshakes())
            {
                list.Add(new FieldSource
                {
                    Label = $"{label} · {host.Behavior.Spec.Name} {host.Device}",
                    Table = host.Table,
                    Read = () => host.Read(b => (b.FeedbackFields(), (Fields)null)),
                    Editable = host.Behavior.EditableFields,
                    Set = (field, value) => SetField(host, host.Behavior, field, value)
                });
            }
        }

        // ===== 被动设备（扫码器、安全门）=====

        /// <summary>同一个读节点的被动设备合成一个宿主（几台安全门共用一个读标签）</summary>
        private List<PassiveHost> BuildPassives(SimProject project, IEnumerable<ProjectDevice> devices)
        {
            var list = new List<PassiveHost>();
            foreach (var node in devices.Where(d => !string.IsNullOrWhiteSpace((string)d.Params["readTag"]))
                         .GroupBy(d => (d.Server, ReadTag: (string)d.Params["readTag"], d.NodeTemplate)))
            {
                var members = node.Select(d => (d.Id, (string)d.Params["writeTag"])).ToList();
                list.Add(new PassiveHost(project?.Name, node.Key.Server, node.Key.ReadTag, members, Log, node.Key.NodeTemplate));
            }
            return list;
        }

        /// <summary>服务器起来后挂上被动设备：推一次初值，登记进项目的交互层</summary>
        private static void AttachPassives(IEnumerable<PassiveHost> passives, IOpcFramePort port, SimProject project)
        {
            foreach (var passive in passives)
            {
                passive.World = project?.World;
                passive.Attach(port);
                project?.World?.Register(passive);
            }
        }

        private static void DetachPassives(IEnumerable<PassiveHost> passives)
        {
            foreach (var passive in passives)
            {
                passive.World?.Unregister(passive.Device);
                passive.Dispose();
            }
        }

        private IEnumerable<(string Label, PassiveHost Host)> AllPassives() =>
            _conveyorGroups.SelectMany(g => g.Passives.Select(p => (g.Label, p)))
                .Concat(_opcGroups.SelectMany(g => g.Passives.Select(p => (g.Label, p))));

        private int PassiveCount() => AllPassives().Count();

        /// <summary>在跑的标准提升机（OPC）数量</summary>
        private int ElevatorCount() => _conveyorGroups.Sum(g => g.Elevators.Count) + _opcGroups.Sum(g => g.Elevators.Count);

        private IEnumerable<(string Label, OpcByteHost<PlcElevator> Host, Func<int> Sessions)> AllElevators() =>
            _conveyorGroups.SelectMany(g => g.Elevators.Select(h => (g.Label, h, (Func<int>)(() => g.Server.SessionCount))))
                .Concat(_opcGroups.SelectMany(g => g.Elevators.Select(h => (g.Label, h, (Func<int>)(() => g.Server.SessionCount)))));

        /// <summary>字段表页：标准提升机的反馈字段（可手改 state / 开关位，用于注入故障等）</summary>
        private void AddElevatorFieldSources(List<FieldSource> list)
        {
            foreach (var (label, host, _) in AllElevators())
            {
                list.Add(new FieldSource
                {
                    Label = $"{label} · 标准提升机 {host.Device}",
                    Table = host.Table,
                    Read = () => host.Read(b =>
                    {
                        var fields = new Fields();
                        b.Fill(fields);
                        return (fields, (Fields)null);
                    }),
                    Editable = ((IFieldEditable)host.Behavior).EditableFields,
                    Set = (field, value) => SetField(host, host.Behavior, field, value)
                });
            }
        }

        /// <summary>字段表页：每个被动设备一项，字节 b0… 都能改</summary>
        private void AddPassiveFieldSources(List<FieldSource> list)
        {
            foreach (var (label, host) in AllPassives())
            {
                list.Add(new FieldSource
                {
                    Label = $"{label} · 被动设备 {string.Join("/", host.Behavior.Devices)}（{host.Name}）",
                    Table = host.Table,
                    Read = () => host.Read(b => (b.FeedbackFields(), (Fields)null)),
                    Editable = host.Behavior.EditableFields,
                    Set = (field, value) =>
                    {
                        string error = null;
                        host.Update(b => b.TrySetField(field, value, out error));
                        if (error == null)
                        {
                            Log($"被动设备 {host.Name} {field} 手改 → {value}");
                        }
                        return error;
                    }
                });
            }
        }
    }
}
