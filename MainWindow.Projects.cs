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
    /// 项目（阶段 6）：几个项目同时跑，每个项目一个交互层（规则不跨项目）；地图、设备清单从 RCS 库读（启动时读一次，库连不上用快照）。
    /// 启动后按各项目的设备清单 + behaviors 自动建好车、提升机、输送线、被动设备并开监听；界面参数框只用来手工加一台 / 临时覆盖。
    /// 「重新加载」再读一次库，停掉全部设备后重建。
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
                project.World = new SimWorld(project.Map, project.Docks, project.RuleSet, Log);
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
                ? "没有项目配置"
                : string.Join(Environment.NewLine, Projects.Select(p =>
                    $"{p.Name}：{(p.FromDatabase ? "库" : "快照")}" + (p.SnapshotTime is DateTime time ? $" {time:MM-dd HH:mm}" : "")
                    + $" · {p.Map?.Cells.Count ?? 0} 格 · {p.Devices.Count(d => d.Behavior != null)} 台"));
            ProjectStatusText.ToolTip = string.Join(Environment.NewLine, Projects.Select(p => $"{p.Name}：{p.DataSource}"));
        }

        private async void OnReloadProjectClick(object sender, RoutedEventArgs e)
        {
            if (Projects.Count == 0)
            {
                Log("没有项目配置可重新加载");
                return;
            }
            if (!await ConfirmAsync("重新加载项目", $"重新{(Offline ? "读快照" : "从 RCS 库读")}地图和设备清单（{string.Join("、", Projects.Select(p => p.Name))}）。会先停掉全部设备，继续？", "重新加载"))
            {
                return;
            }
            ReloadProjectBtn.IsEnabled = false;
            try
            {
                // 读库放到后台线程，界面不卡（连不上时最多等连接超时）
                var paths = Projects.Select(p => p.FilePath).ToList();
                var set = await Task.Run(() => ProjectSet.Load(paths, Offline));
                if (!set.Ok)
                {
                    Log("重新加载不通过，仍用原来的配置：");
                    foreach (var error in set.Errors.Take(30))
                    {
                        Log($"  {error}");
                    }
                    return;
                }
                StopAll();
                DropWorlds();
                ProjectSet.Current = set;
                InitWorlds();
                LogProject();
                RefreshProjectStatus();
                if (Scenario == null)
                {
                    await BuildProjectsAsync();
                }
            }
            finally
            {
                ReloadProjectBtn.IsEnabled = true;
            }
        }

        /// <summary>停掉全部设备（各页的停止）</summary>
        private void StopAll()
        {
            StopCars();
            StopHffl();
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
            foreach (var project in Projects)
            {
                var devices = project.Devices.Where(d => d.Behavior != null).ToList();
                int before = _cars.Count + _hoists.Count + _conveyors.Count + _hfflCars.Count + PassiveCount() + AllHandshakes().Count();
                var usedCells = new HashSet<Cell>();
                Cell cursor = null;

                foreach (var device in devices.Where(d => d.Behavior == "ZhishiRgv"))
                {
                    if (TryPort(project, device, out int port) && NextCell(project, device.Id, usedCells, ref cursor) is { } cell)
                    {
                        AddCar(device.Id, address, port, UnitOf(device), (ushort)cell.Code, project, manual: false, TableOf(device));
                    }
                }
                foreach (var device in devices.Where(d => d.Behavior == "ZhishiHoist"))
                {
                    if (TryPort(project, device, out int port))
                    {
                        AddHoist(device.Id, address, port, UnitOf(device), project.Map?.Tiers.DefaultIfEmpty(1).Max() ?? 1, 1, project, manual: false, TableOf(device));
                    }
                }
                if (devices.Any(d => d.Behavior == "ZhishiHoist"))
                {
                    LogDocks(project);
                }
                // 握手型设备走 Modbus 的：各起一个从站（OPC 的在下面按端口挂到服务器上）
                foreach (var device in devices.Where(d => d.Behavior == ProtocolCatalog.HandshakeName && !ProjectSet.IsOpc(d)))
                {
                    if (TryPort(project, device, out int port))
                    {
                        AddModbusHandshake(project, device, address, port);
                    }
                }

                // yzc OPC 设备按端口分组：一个端口一台服务器（同一台 PLC）
                cursor = null;
                foreach (var port in devices.Where(ProjectSet.IsOpc).GroupBy(d => ProjectSet.PortOf(d.Endpoint)).OrderBy(g => g.Key))
                {
                    var passives = BuildPassives(project, port.Where(d => d.Behavior == "Passive"));
                    var handshakes = port.Where(d => d.Behavior == ProtocolCatalog.HandshakeName).Select(d => BuildOpcHandshake(project, d)).Where(h => h != null).ToList();
                    var conveyors = port.Where(d => d.Behavior == "PlcConveyor").ToList();
                    if (conveyors.Count > 0)
                    {
                        var template = conveyors.Select(d => new PlcConveyor
                        {
                            DeviceId = d.Id,
                            Server = d.Server,
                            ReadTag = (string)d.Params["readTag"],
                            WriteTag = (string)d.Params["writeTag"],
                            Table = TableOf(d)
                        }).ToList();
                        int runMs = Math.Clamp(ParamInt(project.ParamsOf("PlcConveyor"), "runMs", ConveyorRunMs()), 250, 60000);
                        var extra = passives.SelectMany(p => p.Endpoints).Concat(handshakes.Select(h => h.Endpoint)).ToList();
                        var group = await StartConveyorGroupAsync(project, project.Name, project.Name, port.Key, template, runMs, extra);
                        if (group == null)
                        {
                            DetachPassives(passives);
                            DetachHandshakes(handshakes);
                            continue;
                        }
                        group.Passives.AddRange(passives);
                        AttachPassives(passives, group.Server.NodeManager, project);
                        group.Handshakes.AddRange(handshakes);
                        AttachHandshakes(handshakes, group.Server.NodeManager, project);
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
                            (string)device.Params["readTag"], (string)device.Params["writeTag"], SimClock.Shared, Log, project.Name));
                    }
                    await StartOpcGroupAsync(project, project.Name, port.Key, cars, passives, handshakes);
                }

                int built = _cars.Count + _hoists.Count + _conveyors.Count + _hfflCars.Count + PassiveCount() + AllHandshakes().Count() - before;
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

        /// <summary>设备的监听端口（appsettings 的 Connections 段）；取不到记日志返回 false</summary>
        private bool TryPort(SimProject project, ProjectDevice device, out int port)
        {
            port = ProjectSet.PortOf(device.Endpoint);
            if (port > 0)
            {
                return true;
            }
            Log($"[{project.Name}] 设备 {device.Id}（{device.Behavior}）的 server「{device.Server}」在 RCS 的 appsettings 里没有监听地址，不建");
            return false;
        }

        private static byte UnitOf(ProjectDevice device) =>
            (byte)Math.Clamp(device.Params["unitId"] is System.Text.Json.Nodes.JsonValue v && v.TryGetValue(out int unit) ? unit : 1, 1, 247);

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
                (string)device.Params["readTag"], (string)device.Params["writeTag"], SimClock.Shared, Log, project.Name);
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
                         .GroupBy(d => (d.Server, ReadTag: (string)d.Params["readTag"])))
            {
                var members = node.Select(d => (d.Id, (string)d.Params["writeTag"])).ToList();
                list.Add(new PassiveHost(project?.Name, node.Key.Server, node.Key.ReadTag, members, Log));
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
